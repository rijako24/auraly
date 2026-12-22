CREATE FUNCTION payroll.ContributionBalances(
    @TenantId uniqueidentifier, @BusinessId uniqueidentifier, @Period date
)
RETURNS TABLE
AS RETURN
(
    WITH Ledger AS
    (
        SELECT PartyId,AccountId,CostCenterId,Amount Accrued,
               CONVERT(decimal(19,4),0) Reserved,CONVERT(decimal(19,4),0) Paid
        FROM payroll.ContributionLedger(@TenantId,@BusinessId,@Period,EOMONTH(@Period))
        WHERE PeriodEnd<=EOMONTH(@Period) AND Category<>N'PayrollWithholdingPayable'
          AND PartyType=N'Organization' AND PartyId<>EmployeePartyId
        UNION ALL
        SELECT liability.PartyId,liability.AccountId,liability.CostCenterId,0,
               liability.Amount,CASE WHEN job.Status=N'Posted' THEN liability.Amount ELSE 0 END
        FROM payroll.PaymentBatches batch
        JOIN dbo.AccountingSourceDocuments source ON source.TenantId=batch.TenantId AND source.BusinessId=batch.BusinessId
          AND source.SourceDocumentId=batch.PaymentBatchId AND source.SourceDocumentType=N'PayrollContributionPayment'
        JOIN dbo.AccountingPostingJobs job ON job.TenantId=source.TenantId AND job.BusinessId=source.BusinessId
          AND job.SourceDocumentId=source.SourceDocumentId AND job.SourceDocumentType=source.SourceDocumentType
          AND job.SourcePayloadHash=source.PayloadHash
        CROSS APPLY OPENJSON(source.PayloadJson,'$.liabilities') WITH(PartyId uniqueidentifier '$.partyId',
            AccountId uniqueidentifier '$.accountId',CostCenterId uniqueidentifier '$.costCenterId',Amount decimal(19,4) '$.amount') liability
        WHERE batch.TenantId=@TenantId AND batch.BusinessId=@BusinessId
          AND batch.ContributionPeriod=@Period AND batch.Status=N'Confirmed'
    )
    SELECT PartyId,AccountId,CostCenterId,SUM(Accrued) Accrued,SUM(Reserved)-SUM(Paid) InProcess,
           SUM(Paid) Paid,SUM(Accrued)-SUM(Reserved) Available
    FROM Ledger GROUP BY PartyId,AccountId,CostCenterId
);
GO
