INSERT [reference].[Options]
    (OptionId,CatalogCode,Code,Label,IsActive,SortOrder,CreatedAt,UpdatedAt)
SELECT '74500000-0000-0000-0000-00000000001A',N'inventory-movement-type',
    N'GoodsReceiptQuantityCorrection',N'Corrección de cantidad de compra',1,25,SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET()
WHERE NOT EXISTS (SELECT 1 FROM [reference].[Options]
    WHERE CatalogCode=N'inventory-movement-type' AND Code=N'GoodsReceiptQuantityCorrection');
GO
