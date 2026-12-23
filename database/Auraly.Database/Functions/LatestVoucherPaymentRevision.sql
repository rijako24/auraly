CREATE FUNCTION accounting.LatestVoucherPaymentRevision
(
    @TenantId uniqueidentifier,
    @BusinessId uniqueidentifier,
    @RootId uniqueidentifier
)
RETURNS TABLE
AS RETURN
(
    SELECT TOP (1) revision.SourceDocumentId,revision.AccountingPostingJobId
    FROM dbo.AccountingSourceDocuments revision
    WHERE revision.TenantId=@TenantId AND revision.BusinessId=@BusinessId
      AND revision.VoucherRevisionRootId=@RootId AND revision.VoucherRevisionRootId IS NOT NULL
    ORDER BY revision.VoucherRevisionNumber DESC
);
GO
