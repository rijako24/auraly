CREATE FUNCTION [purchasing].[LatestReceiptPriceCosts]
(
    @TenantId UNIQUEIDENTIFIER,
    @BusinessId UNIQUEIDENTIFIER,
    @SharesPrices BIT,
    @ProductId UNIQUEIDENTIFIER,
    @SupplierId UNIQUEIDENTIFIER
)
RETURNS TABLE AS RETURN
(
    SELECT TOP (1) receipt.GoodsReceiptId, line.LineNumber, receipt.ReceivedAt,
        CONVERT(DECIMAL(19,6), amounts.SupplierAmount / NULLIF(line.Quantity,0)) SupplierUnitCost,
        CONVERT(DECIMAL(19,6), amounts.LandedAmount / NULLIF(line.Quantity,0)) LandedUnitCost
    FROM dbo.GoodsReceiptLines line
    JOIN dbo.GoodsReceipts receipt ON receipt.GoodsReceiptId=line.GoodsReceiptId
    JOIN dbo.Businesses business ON business.BusinessId=receipt.BusinessId
    CROSS APPLY (VALUES(CASE WHEN receipt.FunctionalGrandTotal=0 AND receipt.GrandTotal>0 THEN 1 ELSE 0 END)) legacy(UseOriginalAmounts)
    CROSS APPLY (VALUES(
        CASE WHEN legacy.UseOriginalAmounts=1 THEN line.NetAmount ELSE line.FunctionalNetAmount END
        + CASE WHEN line.TaxTreatment=N'CapitalizedCost' THEN
            CASE WHEN legacy.UseOriginalAmounts=1 THEN line.TaxAmount ELSE line.FunctionalTaxAmount END ELSE 0 END,
        CASE WHEN legacy.UseOriginalAmounts=1 THEN line.NetAmount
            + CASE WHEN line.TaxTreatment=N'CapitalizedCost' THEN line.TaxAmount ELSE 0 END
            ELSE line.RecognizedInventoryCostAmount END
    )) amounts(SupplierAmount,LandedAmount)
    WHERE line.ProductId=@ProductId AND line.IsRemoved=0 AND receipt.Status=N'Processed'
        AND business.TenantId=@TenantId
        AND (receipt.BusinessId=@BusinessId OR (@SharesPrices=1 AND business.SharesProductPrices=1 AND business.IsActive=1))
        AND (@SupplierId IS NULL OR receipt.SupplierId=@SupplierId)
        AND (line.UnitCost<>0 OR line.TaxAmount=0)
    ORDER BY receipt.ReceivedAt DESC,receipt.GoodsReceiptId DESC,line.LineNumber DESC
);
