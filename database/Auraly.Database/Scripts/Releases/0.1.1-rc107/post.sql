-- El publicador de actualizaciones omite las semillas de aprovisionamiento.
INSERT [reference].[Options]
    (OptionId,CatalogCode,Code,Label,IsActive,SortOrder,CreatedAt,UpdatedAt)
SELECT source.OptionId,N'counterparty-withholding-mode',source.Code,source.Label,1,
       source.SortOrder,SYSUTCDATETIME(),SYSUTCDATETIME()
FROM (VALUES
    ('65B00000-0000-0000-0000-000000000001',N'AboveBase',N'Supera la base',10),
    ('65B00000-0000-0000-0000-000000000002',N'Always',N'Permanente',20),
    ('65B00000-0000-0000-0000-000000000003',N'SelfWithholding',N'Autorretenedor',30),
    ('65B00000-0000-0000-0000-000000000004',N'NotApplicable',N'No aplica',40)
) source(OptionId,Code,Label,SortOrder)
WHERE NOT EXISTS (
    SELECT 1 FROM [reference].[Options] existing WITH (UPDLOCK,HOLDLOCK)
    WHERE existing.CatalogCode=N'counterparty-withholding-mode' AND existing.Code=source.Code
);
