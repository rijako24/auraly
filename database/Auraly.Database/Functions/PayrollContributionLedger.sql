CREATE FUNCTION payroll.ContributionLedger(
    @TenantId uniqueidentifier, @BusinessId uniqueidentifier, @From date, @To date
)
RETURNS TABLE
AS RETURN
(
    SELECT entry.EntryId,posted.LineNumber,run.PeriodStart,run.PeriodEnd,
        fact.Category,posted.PartyId,employee.PartyId EmployeePartyId,posted.AccountId,posted.CostCenterId,
        COALESCE(posted.PartyNameSnapshot,beneficiary.DisplayName,beneficiary.LegalName) PartyName,
        COALESCE(posted.PartyIdentificationSnapshot,beneficiary.Identification) Identification,
        beneficiary.PartyType,posted.CostCenterNameSnapshot,
        JSON_VALUE(employee.EmployeeSnapshotJson,'$.EmployeeName') EmployeeName,
        COALESCE(JSON_VALUE(source.PayloadJson,CASE WHEN fact.ConceptIndex>=0
            THEN CONCAT('$.concepts[',fact.ConceptIndex,'].description') ELSE '$' END),posted.Description) ConceptName,
        CONVERT(decimal(19,4),posted.Credit-posted.Debit) Amount
    FROM payroll.Runs run
    JOIN dbo.AccountingSourceDocuments source ON source.TenantId=run.TenantId AND source.BusinessId=run.BusinessId
      AND source.SourceDocumentId=run.PayrollRunId
      AND source.SourceDocumentType=CASE WHEN run.RunKind=N'Adjustment' THEN N'PayrollAdjustment' ELSE N'PayrollAccrual' END
    JOIN dbo.AccountingPostingJobs job ON job.TenantId=source.TenantId AND job.BusinessId=source.BusinessId
      AND job.SourceDocumentId=source.SourceDocumentId AND job.SourceDocumentType=source.SourceDocumentType
      AND job.Status=N'Posted' AND job.SourcePayloadHash=source.PayloadHash
    JOIN dbo.AccountingEntries entry ON entry.TenantId=source.TenantId AND entry.BusinessId=source.BusinessId
      AND entry.SourceDocumentId=source.SourceDocumentId AND entry.SourceDocumentType=source.SourceDocumentType
      AND entry.SourcePayloadHash=source.PayloadHash
    CROSS APPLY OPENJSON(source.PayloadJson,'$.lines') ordinal
    CROSS APPLY OPENJSON(ordinal.value) WITH(Category nvarchar(64) '$.category',
      EmployeeIndex int '$.employeeIndex',ConceptIndex int '$.conceptIndex') fact
    JOIN dbo.AccountingEntryLines posted ON posted.EntryId=entry.EntryId
      AND posted.LineNumber=CONVERT(int,ordinal.[key])+1
    JOIN payroll.RunEmployees employee ON employee.PayrollRunId=run.PayrollRunId AND employee.TenantId=run.TenantId
      AND employee.EmploymentId=TRY_CONVERT(uniqueidentifier,JSON_VALUE(source.PayloadJson,
        CASE WHEN fact.EmployeeIndex>=0 THEN CONCAT('$.employees[',fact.EmployeeIndex,'].employmentId') ELSE '$' END))
    LEFT JOIN dbo.Parties beneficiary ON beneficiary.PartyId=posted.PartyId AND beneficiary.TenantId=run.TenantId
    WHERE run.TenantId=@TenantId AND run.BusinessId=@BusinessId AND run.Status=N'Approved'
      AND run.PeriodEnd>=@From AND run.PeriodStart<=@To
      AND fact.Category IN(N'EmployeeContributionsPayable',N'EmployerHealthPayable',N'EmployerPensionPayable',
                           N'OccupationalRiskPayable',N'ParafiscalContributionsPayable',N'PayrollWithholdingPayable')
);
GO
