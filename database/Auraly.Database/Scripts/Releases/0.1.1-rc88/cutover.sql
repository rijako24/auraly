-- Read-only gate, including reruns after the column has been removed.
IF COL_LENGTH(N'dbo.AccountingAccounts', N'ParentAccountId') IS NOT NULL
BEGIN
    DECLARE @Difference bit = 0;
    ;WITH Catalog AS (
        SELECT a.TenantId,a.AccountId,a.Code,
          CONVERT(uniqueidentifier,JSON_VALUE((SELECT a.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),'$.ParentAccountId')) ParentId
        FROM dbo.AccountingAccounts a
    ), Paths AS (
        SELECT a.TenantId,a.AccountId Origin,a.Code LeafCode,a.Code,a.ParentId
        FROM Catalog a WHERE EXISTS(SELECT 1 FROM dbo.AccountingEntryLines l WHERE l.AccountId=a.AccountId)
        UNION ALL
        SELECT p.TenantId,p.Origin,p.LeafCode,a.Code,a.ParentId
        FROM Paths p JOIN Catalog a ON a.TenantId=p.TenantId AND a.AccountId=p.ParentId
    ), Changes AS (
        SELECT Origin FROM Paths WHERE LEFT(LeafCode,LEN(Code))<>Code
        UNION ALL
        SELECT leaf.Origin FROM Paths leaf
        CROSS JOIN (VALUES(7),(8),(9),(10),(11),(12),(13),(14),(15),(16),(17),(18),(19),
                          (20),(21),(22),(23),(24),(25),(26),(27),(28),(29),(30),(31)) levels(n)
        JOIN dbo.AccountingAccounts prefix ON prefix.TenantId=leaf.TenantId AND prefix.Code=LEFT(leaf.Code,levels.n)
        WHERE leaf.Code=leaf.LeafCode AND levels.n<LEN(leaf.Code)
          AND NOT EXISTS(SELECT 1 FROM Paths old WHERE old.Origin=leaf.Origin AND old.Code=prefix.Code)
    )
    SELECT TOP(1) @Difference=1 FROM Changes OPTION(MAXRECURSION 32);
    IF @Difference=1 THROW 51411,N'Hay movimientos con una ruta contable diferente. Revisa el PUC antes del corte.',1;
END;
GO
