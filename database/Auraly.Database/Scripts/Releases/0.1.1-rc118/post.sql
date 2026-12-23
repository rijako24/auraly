IF COL_LENGTH(N'dbo.AccountingSourceDocuments', N'VoucherRevisionRootId') IS NULL
    OR COL_LENGTH(N'dbo.AccountingSourceDocuments', N'VoucherRevisionNumber') IS NULL
    OR NOT EXISTS (
        SELECT 1
        FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.AccountingSourceDocuments')
          AND name = N'UX_AccountingSourceDocuments_VoucherRevision'
          AND is_unique = 1
          AND is_disabled = 0
    )
    THROW 51000, N'El esquema publicado no contiene el control de revisiones de comprobantes.', 1;
