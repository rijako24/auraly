CREATE FUNCTION accounting.PostedVoucherPaymentReplacement
(
    @TenantId uniqueidentifier,
    @BusinessId uniqueidentifier,
    @SourceDocumentId uniqueidentifier
)
RETURNS TABLE
AS RETURN
(
    SELECT replacement.SourceDocumentId
    FROM dbo.AccountingSourceDocuments replacement
    JOIN dbo.AccountingPostingJobs job ON job.AccountingPostingJobId=replacement.AccountingPostingJobId AND job.Status=N'Posted'
    WHERE replacement.TenantId=@TenantId AND replacement.BusinessId=@BusinessId
      AND replacement.ReversesDocumentId=@SourceDocumentId AND replacement.ReversesDocumentId IS NOT NULL
      AND JSON_QUERY(replacement.PayloadJson,'$.DisbursementReversal') IS NOT NULL
);
GO
