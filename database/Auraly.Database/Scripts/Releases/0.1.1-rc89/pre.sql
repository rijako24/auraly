-- The release owns the transaction and stops writers. Keep an audit snapshot
-- before removing the previous assignment model. Never infer a center by name.
IF OBJECT_ID(N'dbo.AccountingCostCenterAssignments') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.AccountingCostCenterAssignments WHERE IsActive=1 AND OperationKind<>N'All')
        THROW 51321,N'Revisa las asignaciones específicas de operación antes de migrar los centros.',1;
    SELECT b.BusinessId,b.TenantId,COALESCE(configured.CostCenterId,singleton.CostCenterId) CostCenterId
    INTO #CenterCutover
    FROM dbo.Businesses b
    LEFT JOIN (
        SELECT a.BusinessId,a.TenantId,a.CostCenterId FROM dbo.AccountingCostCenterAssignments a
        JOIN dbo.AccountingCostCenters c ON c.TenantId=a.TenantId AND c.CostCenterId=a.CostCenterId AND c.IsActive=1
        WHERE a.IsActive=1 AND a.OperationKind=N'All'
    ) configured ON configured.BusinessId=b.BusinessId AND configured.TenantId=b.TenantId
    LEFT JOIN (
        SELECT TenantId,MIN(CostCenterId) CostCenterId FROM dbo.AccountingCostCenters
        WHERE IsActive=1 GROUP BY TenantId HAVING COUNT(*)=1
    ) singleton ON singleton.TenantId=b.TenantId;
    CREATE UNIQUE CLUSTERED INDEX IX_CenterCutover ON #CenterCutover(BusinessId);
    IF EXISTS (SELECT 1 FROM #CenterCutover m JOIN dbo.Businesses b ON b.BusinessId=m.BusinessId
        WHERE m.CostCenterId IS NULL AND (b.IsActive=1 OR EXISTS (
             SELECT 1 FROM dbo.WorkSessions s WHERE s.BusinessId=b.BusinessId AND s.Status=N'Open')))
        THROW 51322,N'Hay sedes sin centro de costo inequívoco. Revisa las asignaciones antes de continuar.',1;

    INSERT dbo.AuditLogs(TenantId,Action,EntityType,EntityId,OldValues)
    SELECT t.TenantId,N'CostCenters.ExplicitCutover',N'AccountingCostCenter',N'0.1.1-rc89',
        (SELECT
          (SELECT c.* FROM dbo.AccountingCostCenters c WHERE c.TenantId=t.TenantId FOR JSON PATH) centers,
          (SELECT a.* FROM dbo.AccountingCostCenterAssignments a WHERE a.TenantId=t.TenantId FOR JSON PATH) assignments,
          (SELECT m.BusinessId,m.CostCenterId FROM #CenterCutover m WHERE m.TenantId=t.TenantId FOR JSON PATH) selected,
          (SELECT r.* FROM dbo.BusinessReasons r JOIN dbo.Businesses b ON b.BusinessId=r.BusinessId
             WHERE b.TenantId=t.TenantId AND (r.DefaultCostCenterId IS NOT NULL OR r.ReasonType IN(N'CashIn',N'CashOut')) FOR JSON PATH) reasons,
          (SELECT e.* FROM dbo.ExpenseConcepts e JOIN dbo.Businesses b ON b.BusinessId=e.BusinessId WHERE b.TenantId=t.TenantId AND e.DefaultCostCenterId IS NOT NULL FOR JSON PATH) expenses
         FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)
    FROM (SELECT DISTINCT TenantId FROM #CenterCutover) t;

    IF COL_LENGTH(N'dbo.Businesses',N'OrderCostCenterId') IS NULL ALTER TABLE dbo.Businesses ADD OrderCostCenterId uniqueidentifier NULL;
    IF COL_LENGTH(N'dbo.WorkSessions',N'CostCenterId') IS NULL ALTER TABLE dbo.WorkSessions ADD CostCenterId uniqueidentifier NULL;
    IF COL_LENGTH(N'sales.RestaurantCommandRounds',N'CostCenterId') IS NULL
        ALTER TABLE sales.RestaurantCommandRounds ADD CostCenterId uniqueidentifier NULL;
    IF COL_LENGTH(N'dbo.Orders',N'CostCenterId') IS NULL ALTER TABLE dbo.Orders ADD CostCenterId uniqueidentifier NULL;
    EXEC sys.sp_executesql N'
        UPDATE b SET OrderCostCenterId=m.CostCenterId
          FROM dbo.Businesses b JOIN #CenterCutover m ON m.BusinessId=b.BusinessId WHERE b.OrderCostCenterId IS NULL AND m.CostCenterId IS NOT NULL;
        UPDATE s SET CostCenterId=m.CostCenterId
          FROM dbo.WorkSessions s JOIN #CenterCutover m ON m.BusinessId=s.BusinessId AND s.TenantId=m.TenantId
          WHERE s.Status=N''Open'' AND s.CostCenterId IS NULL;
        UPDATE r SET CostCenterId=m.CostCenterId
          FROM sales.RestaurantCommandRounds r
          JOIN #CenterCutover m ON m.BusinessId=r.BusinessId AND m.TenantId=r.TenantId
          JOIN sales.RestaurantAccounts a ON a.AccountId=r.AccountId AND a.BusinessId=r.BusinessId
          WHERE a.Status=N''Open'' AND r.CostCenterId IS NULL AND m.CostCenterId IS NOT NULL;
        UPDATE o SET CostCenterId=m.CostCenterId FROM dbo.Orders o
          JOIN #CenterCutover m ON m.BusinessId=o.BusinessId
          WHERE o.CostCenterId IS NULL AND m.CostCenterId IS NOT NULL
            AND (o.Status NOT IN (6,91) OR (o.Status=6 AND o.Source=3 AND EXISTS (
                SELECT 1 FROM sales.RestaurantCancellationRequests c
                WHERE c.OrderId=o.OrderId AND c.Status IN (N''Requested'',N''Confirmed''))))
            AND NOT EXISTS(SELECT 1 FROM dbo.OrderInvoiceLinks l WHERE l.OrderId=o.OrderId);';
    DROP TABLE #CenterCutover;
    DROP TABLE IF EXISTS dbo.AccountingCostCenterAssignments;
    DROP INDEX IF EXISTS UX_AccountingCostCenters_Tenant_Default ON dbo.AccountingCostCenters;
    DROP INDEX IF EXISTS IX_BusinessReasons_Business_Type_Active ON dbo.BusinessReasons;
    IF OBJECT_ID(N'dbo.CashMovementReasons') IS NOT NULL DROP INDEX IF EXISTS IX_CashMovementReasons_Business_Direction ON dbo.CashMovementReasons;
    ALTER TABLE dbo.BusinessReasons DROP CONSTRAINT IF EXISTS FK_BusinessReasons_CostCenters;
    IF OBJECT_ID(N'dbo.CashMovementReasons') IS NOT NULL ALTER TABLE dbo.CashMovementReasons DROP CONSTRAINT IF EXISTS FK_CashMovementReasons_CostCenters;
    ALTER TABLE dbo.ExpenseConcepts DROP CONSTRAINT IF EXISTS FK_ExpenseConcepts_CostCenters;
    ALTER TABLE dbo.AccountingCostCenters DROP CONSTRAINT IF EXISTS FK_AccountingCostCenters_Parent;
    DECLARE @Default sysname = (SELECT name FROM sys.default_constraints
      WHERE parent_object_id=OBJECT_ID(N'dbo.AccountingCostCenters')
        AND COL_NAME(parent_object_id,parent_column_id)=N'IsDefault');
    IF @Default IS NOT NULL
    BEGIN
        DECLARE @Drop nvarchar(512)=N'ALTER TABLE dbo.AccountingCostCenters DROP CONSTRAINT '+QUOTENAME(@Default);
        EXEC sys.sp_executesql @Drop;
    END;
    ALTER TABLE dbo.BusinessReasons DROP COLUMN IF EXISTS DefaultCostCenterId;
    IF OBJECT_ID(N'dbo.CashMovementReasons') IS NOT NULL ALTER TABLE dbo.CashMovementReasons DROP COLUMN IF EXISTS DefaultCostCenterId;
    ALTER TABLE dbo.ExpenseConcepts DROP COLUMN IF EXISTS DefaultCostCenterId;
    ALTER TABLE dbo.AccountingCostCenters DROP COLUMN IF EXISTS IsDefault,ParentCostCenterId;
END;
GO
IF OBJECT_ID(N'dbo.CashMovementReasons') IS NOT NULL
BEGIN
    IF EXISTS(SELECT 1 FROM dbo.CashMovementDocuments d WITH(TABLOCKX,HOLDLOCK)
        WHERE d.Status<>N'Processed' AND NOT EXISTS (
          SELECT 1 FROM dbo.DocumentProcessingJobs j WHERE j.BusinessId=d.BusinessId
            AND j.DocumentId=d.DocumentId AND j.DocumentType=d.DocumentType AND j.Status=N'Completed'))
        THROW 51331,N'Finaliza los movimientos de caja antes de migrar los conceptos.',1;
    IF EXISTS(SELECT 1 FROM dbo.CashMovementReasons old WHERE NOT EXISTS(
        SELECT 1 FROM dbo.BusinessReasons r WHERE r.BusinessId=old.BusinessId AND r.ReasonId=old.ReasonId
          AND r.Direction=old.Direction AND r.ReasonType IN (N'CashIn',N'CashOut')))
        THROW 51332,N'Revisa los movimientos sin correspondencia en el catálogo de la sede.',1;

    DECLARE @Now datetimeoffset(7)=SYSUTCDATETIME();
    SELECT b.TenantId,r.BusinessId,r.ReasonId,r.Name,r.Code,r.IsActive,r.RequiresReference,
           r.DisplayOrder,r.CreatedAt,r.UpdatedAt,side.OptionId,
           COALESCE(r.CounterpartAccountId,m.AccountId) AccountId,
           ROW_NUMBER() OVER(PARTITION BY b.TenantId,r.Code ORDER BY r.BusinessId,r.ReasonId) Position
    INTO #CashUpgrade
    FROM dbo.BusinessReasons r
    JOIN dbo.Businesses b ON b.BusinessId=r.BusinessId
    LEFT JOIN reference.Options side ON side.CatalogCode=N'accounting-balance-side'
      AND side.Code=CASE r.Direction WHEN N'In' THEN N'Credit' WHEN N'Out' THEN N'Debit' END
    OUTER APPLY accounting.ConfiguredPostingAccountIdentity(b.TenantId,b.BusinessId,
        r.CounterpartAccountingCategory,CONVERT(date,SWITCHOFFSET(@Now,'-05:00'))) m
    WHERE r.ReasonType IN(N'CashIn',N'CashOut');
    IF EXISTS(SELECT 1 FROM #CashUpgrade c LEFT JOIN dbo.AccountingAccounts a
        ON a.AccountId=c.AccountId AND a.TenantId=c.TenantId
        WHERE a.AccountId IS NULL OR c.OptionId IS NULL OR c.IsActive=1 AND (
          a.IsActive=0 OR a.AllowsPosting=0 OR a.RequiresParty=1 OR
          (a.FinancialFunction IS NOT NULL AND a.FinancialFunction<>N'General' AND NOT
            (a.FinancialFunction=N'Bank' AND EXISTS(SELECT 1 FROM reference.Options side
              WHERE side.OptionId=c.OptionId AND side.Code=N'Debit')))))
        THROW 51333,N'Revisa los auxiliares de caja sin cuenta válida antes del corte.',1;

    ALTER TABLE reference.FinancialConcepts ADD
        UseForCashMovements bit NOT NULL CONSTRAINT DF_FinancialConcepts_Cash DEFAULT(0),
        CashRequiresReference bit NOT NULL CONSTRAINT DF_FinancialConcepts_Reference DEFAULT(0),
        CashBusinessId uniqueidentifier NULL REFERENCES dbo.Businesses(BusinessId);
    ALTER TABLE dbo.CashMovementDocuments ADD CounterpartAccountId uniqueidentifier NULL,ConceptName nvarchar(160) NULL;

    EXEC sys.sp_executesql N'
        INSERT reference.FinancialConcepts(FinancialConceptId,TenantId,Code,Name,AccountId,SideOptionId,
          UseForReceipts,UseForSupplierPayments,UseForVouchers,IsActive,SortOrder,CreatedAt,UpdatedAt,
          UseForCashMovements,CashRequiresReference,CashBusinessId)
        SELECT c.ReasonId,c.TenantId,
          CASE WHEN c.Position=1 AND NOT EXISTS(SELECT 1 FROM reference.FinancialConcepts other
            WHERE other.TenantId=c.TenantId AND other.Code=c.Code) THEN c.Code
            ELSE CONCAT(LEFT(c.Code,31),N''-'',REPLACE(CONVERT(nvarchar(36),c.ReasonId),N''-'',N'''')) END,
          c.Name,c.AccountId,c.OptionId,0,0,0,c.IsActive,c.DisplayOrder,c.CreatedAt,c.UpdatedAt,
          1,c.RequiresReference,c.BusinessId
        FROM #CashUpgrade c;

        UPDATE d SET ConceptName=c.Name, CounterpartAccountId=COALESCE(posted.AccountId,c.AccountId)
        FROM dbo.CashMovementDocuments d
        JOIN #CashUpgrade c ON c.ReasonId=d.ReasonId AND c.BusinessId=d.BusinessId
        OUTER APPLY (
          SELECT l.AccountId
          FROM dbo.AccountingEntries e JOIN dbo.AccountingEntryLines l ON l.EntryId=e.EntryId
          WHERE e.SourceDocumentId=d.DocumentId AND e.SourceDocumentType=d.DocumentType
            AND e.TenantId=c.TenantId AND e.BusinessId=d.BusinessId
            AND (d.Direction=N''In'' AND l.Credit>0 OR d.Direction=N''Out'' AND l.Debit>0)
        ) posted;
        ALTER TABLE dbo.CashMovementDocuments ALTER COLUMN CounterpartAccountId uniqueidentifier NOT NULL;
        ALTER TABLE dbo.CashMovementDocuments ALTER COLUMN ConceptName nvarchar(160) NOT NULL;';
    ALTER TABLE dbo.CashMovementDocuments DROP CONSTRAINT FK_CashMovementDocuments_Reasons;
    ALTER TABLE dbo.CashMovementDocuments ADD CONSTRAINT FK_CashMovementDocuments_Concept
        FOREIGN KEY(ReasonId) REFERENCES reference.FinancialConcepts(FinancialConceptId);
    DROP TABLE dbo.CashMovementReasons;
    DELETE dbo.BusinessReasons WHERE ReasonType IN(N'CashIn',N'CashOut');
    DELETE dbo.ReasonTemplates WHERE ReasonType IN(N'CashIn',N'CashOut');
    UPDATE reference.Options SET IsActive=0 WHERE CatalogCode=N'business-reason-operation' AND Code IN(N'CashIn',N'CashOut');
    INSERT dbo.PosSynchronizationOutboxMessages(NotificationId,BusinessId,Stream,AvailableThroughCursor,OccurredAt)
    SELECT NEWID(),s.BusinessId,N'Configuration',ISNULL(MAX(m.AvailableThroughCursor),0)+1,@Now
    FROM (SELECT DISTINCT BusinessId FROM #CashUpgrade) s
    LEFT JOIN dbo.PosSynchronizationOutboxMessages m WITH(UPDLOCK,HOLDLOCK)
      ON m.BusinessId=s.BusinessId AND m.Stream=N'Configuration'
    GROUP BY s.BusinessId;
    DROP TABLE #CashUpgrade;
END;
GO
