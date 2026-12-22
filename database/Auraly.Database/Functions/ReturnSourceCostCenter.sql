CREATE FUNCTION accounting.ReturnSourceCostCenter
    (@TenantId uniqueidentifier,@BusinessId uniqueidentifier,@DocumentId uniqueidentifier,@DocumentType nvarchar(64))
RETURNS TABLE
AS RETURN
(
    SELECT center.CostCenterId,center.Code,center.Name
    FROM dbo.Businesses business
    OUTER APPLY (
      SELECT sale.CostCenterId FROM dbo.SalesDocuments sale
      WHERE sale.DocumentId=@DocumentId AND sale.BusinessId=business.BusinessId
        AND sale.DocumentType=@DocumentType AND @DocumentType IN(N'SalesInvoice',N'SalesReceipt')
      UNION ALL
      SELECT receipt.CostCenterId FROM dbo.GoodsReceipts receipt
      WHERE receipt.GoodsReceiptId=@DocumentId AND receipt.BusinessId=business.BusinessId AND @DocumentType=N'GoodsReceipt'
    ) source
    OUTER APPLY (
      SELECT CONVERT(uniqueidentifier,MIN(CONVERT(char(36),line.CostCenterId))) CostCenterId
      FROM dbo.AccountingEntries entry
      JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId
      WHERE entry.TenantId=@TenantId AND entry.BusinessId=business.BusinessId
        AND entry.SourceDocumentId=@DocumentId AND entry.SourceDocumentType=@DocumentType
        AND source.CostCenterId IS NULL
      HAVING COUNT(DISTINCT line.CostCenterId)=1 AND COUNT_BIG(line.CostCenterId)=COUNT_BIG(*)
    ) historical
    JOIN dbo.AccountingCostCenters center ON center.TenantId=business.TenantId
      AND center.CostCenterId=COALESCE(source.CostCenterId,historical.CostCenterId)
    WHERE business.TenantId=@TenantId AND business.BusinessId=@BusinessId
);
GO
