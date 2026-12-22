using Auraly.Application.Inventory;
using Auraly.Contracts.Inventory;
using Auraly.BuildingBlocks.Domain.RestaurantDemand;
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed class SqlInventoryQueryStore(SqlServerConnectionFactory connections, Auraly.BuildingBlocks.Domain.Identifiers.IAuralyIdGenerator ids) : IInventoryQueryStore
{
    public async Task<InventoryProductPage> GetProductsAsync(InventoryUserIdentity user, InventoryProductQuery query, bool includeCosts, CancellationToken token)
    {
        const string sql = """
            SET NOCOUNT ON;
            IF NOT EXISTS(SELECT 1 FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND IsActive=1 AND IsSystem=0
              AND (@ForPurchaseReturn=0 OR UseForGoodsReceipts=1))
              THROW 51201,'Selecciona una bodega de inventario activa.',1;

            DECLARE @TenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId);
            SELECT COUNT(*) FROM dbo.Products p
            WHERE p.TenantId=@TenantId
              AND p.IsActive=1 AND p.ManageStock=1
              AND NOT EXISTS(SELECT 1 FROM dbo.ProductLinks link WHERE link.TenantId=p.TenantId AND link.ChildProductId=p.ProductId AND link.SharesInventory=1 AND link.IsActive=1)
              AND (@ProductCategoryId IS NULL OR p.ProductCategoryId=@ProductCategoryId)
              AND (@Search IS NULL OR p.ProductCode LIKE @Pattern OR p.Reference LIKE @Pattern OR p.Name LIKE @Pattern OR EXISTS (SELECT 1 FROM dbo.ProductBarcodes barcode WHERE barcode.TenantId=p.TenantId AND barcode.ProductId=p.ProductId AND barcode.Barcode LIKE @Pattern AND barcode.IsActive=1))
            OPTION(RECOMPILE);

            CREATE TABLE #RequestedProducts(ProductId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY);
            INSERT #RequestedProducts(ProductId)
            SELECT p.ProductId
            FROM dbo.Products p
            WHERE p.TenantId=@TenantId
              AND p.IsActive=1 AND p.ManageStock=1
              AND NOT EXISTS(SELECT 1 FROM dbo.ProductLinks link WHERE link.TenantId=p.TenantId AND link.ChildProductId=p.ProductId AND link.SharesInventory=1 AND link.IsActive=1)
              AND (@ProductCategoryId IS NULL OR p.ProductCategoryId=@ProductCategoryId)
              AND (@Search IS NULL OR p.ProductCode LIKE @Pattern OR p.Reference LIKE @Pattern OR p.Name LIKE @Pattern OR EXISTS (SELECT 1 FROM dbo.ProductBarcodes barcode WHERE barcode.TenantId=p.TenantId AND barcode.ProductId=p.ProductId AND barcode.Barcode LIKE @Pattern AND barcode.IsActive=1))
            ORDER BY p.Name,p.ProductId OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY
            OPTION(RECOMPILE);

            SELECT p.ProductId,COALESCE(p.ProductCode,N''),p.Reference,p.Name,COALESCE(p.BaseUnitCode,N'UN'),
                   COALESCE(b.QuantityOnHand,0),
                   CASE WHEN @IncludeCosts=1
                        THEN COALESCE(NULLIF(b.AverageUnitCost,0),price.CostBasisAmount,0)
                   END,
                   price.Amount,p.ProductCategoryId,p.CategoryName
            FROM #RequestedProducts requested
            JOIN dbo.Products p ON p.ProductId=requested.ProductId
            LEFT JOIN dbo.InventoryBalances b ON b.BusinessId=@BusinessId AND b.ProductId=p.ProductId AND b.WarehouseId=@WarehouseId
            LEFT JOIN dbo.ProductPrices price ON price.BusinessId=@BusinessId AND price.ProductId=p.ProductId
              AND price.IsActive=1 AND price.ValidFrom<=SYSUTCDATETIME() AND (price.ValidUntil IS NULL OR price.ValidUntil>SYSUTCDATETIME())
            ORDER BY p.Name,p.ProductId
            OPTION(RECOMPILE);
            """;
        await using var connection=connections.Create(); await connection.OpenAsync(token); await using var command=new SqlCommand(sql,connection);
        AddCommon(command,user.BusinessId,query.WarehouseId,query.Search,query.Page,query.PageSize); command.Parameters.AddWithValue("@IncludeCosts",includeCosts); command.Parameters.AddWithValue("@ProductCategoryId",(object?)query.ProductCategoryId??DBNull.Value);
        command.Parameters.AddWithValue("@ForPurchaseReturn", query.ForPurchaseReturn);
        await using var reader=await command.ExecuteReaderAsync(token); await reader.ReadAsync(token); var total=reader.GetInt32(0); await reader.NextResultAsync(token); var items=new List<InventoryProductItem>();
        while(await reader.ReadAsync(token)) items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.IsDBNull(2)?null:reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetDecimal(5),reader.IsDBNull(6)?null:reader.GetDecimal(6),reader.IsDBNull(7)?null:reader.GetDecimal(7),reader.IsDBNull(8)?null:reader.GetGuid(8),reader.IsDBNull(9)?null:reader.GetString(9)));
        return new(items,query.Page,query.PageSize,total,Pages(total,query.PageSize));
    }

    public async Task<ProductConversionProductPage> GetConversionProductsAsync(InventoryUserIdentity user, ProductConversionProductQuery query, CancellationToken token)
    {
        const string eligible = """
            SELECT p.ProductId ProductId,COALESCE(p.ProductCode,p.Sku,N'') ProductCode,p.Reference Reference,
                   p.Name ProductName,COALESCE(p.BaseUnitCode,N'UN') UnitCode,
                   COALESCE(b.QuantityOnHand,0) QuantityOnHand,root.ProductId FamilyRootProductId,
                   CAST(CASE WHEN childLink.ProductLinkId IS NULL THEN 1 ELSE childLink.ConversionFactor END AS DECIMAL(19,6)) ConversionFactor,
                   root.ConversionMaximumLossPercent MaximumLossPercent
            FROM dbo.Products p
            LEFT JOIN dbo.ProductLinks childLink
              ON childLink.TenantId=p.TenantId AND childLink.ChildProductId=p.ProductId
             AND childLink.AllowsConversion=1 AND childLink.IsActive=1
            INNER JOIN dbo.Products root
              ON root.TenantId=p.TenantId AND root.ProductId=COALESCE(childLink.ParentProductId,p.ProductId)
             AND root.IsActive=1 AND root.ManageStock=1 AND root.ConversionMaximumLossPercent IS NOT NULL
            LEFT JOIN dbo.InventoryBalances b
              ON b.BusinessId=@BusinessId AND b.ProductId=p.ProductId AND b.WarehouseId=@WarehouseId
            WHERE p.TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId) AND p.IsActive=1 AND p.ManageStock=1
              AND (childLink.ProductLinkId IS NOT NULL OR EXISTS(
                    SELECT 1 FROM dbo.ProductLinks familyLink
                    WHERE familyLink.TenantId=p.TenantId AND familyLink.ParentProductId=p.ProductId
                      AND familyLink.AllowsConversion=1 AND familyLink.IsActive=1))
              AND (@FamilyRootProductId IS NULL OR root.ProductId=@FamilyRootProductId)
              AND (@Search IS NULL OR p.ProductCode LIKE @Pattern OR p.Sku LIKE @Pattern OR p.Reference LIKE @Pattern OR p.Name LIKE @Pattern OR EXISTS(
                    SELECT 1 FROM dbo.ProductBarcodes barcode
                    WHERE barcode.TenantId=p.TenantId AND barcode.ProductId=p.ProductId
                      AND barcode.Barcode LIKE @Pattern AND barcode.IsActive=1))
            """;
        var sql = $"""
            IF NOT EXISTS(SELECT 1 FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND IsActive=1 AND IsSystem=0)
              THROW 51201,'Selecciona una bodega de inventario activa.',1;
            SELECT COUNT(*) FROM ({eligible}) eligible;
            SELECT * FROM ({eligible}) eligible
            ORDER BY ProductName,ProductId OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        await using var command = new SqlCommand(sql, connection);
        AddCommon(command, user.BusinessId, query.WarehouseId, query.Search, query.Page, query.PageSize);
        command.Parameters.AddWithValue("@FamilyRootProductId", (object?)query.FamilyRootProductId ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        var total = reader.GetInt32(0);
        await reader.NextResultAsync(token);
        var items = new List<ProductConversionProductItem>();
        while (await reader.ReadAsync(token))
            items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetDecimal(5), reader.GetGuid(6),
                reader.GetDecimal(7), reader.GetDecimal(8)));
        return new(items, query.Page, query.PageSize, total, Pages(total, query.PageSize));
    }

    public async Task<ProductionProductPage> GetProductionProductsAsync(InventoryUserIdentity user, ProductionProductQuery query, CancellationToken token)
    {
        const string sql = """
            IF NOT EXISTS(SELECT 1 FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND IsActive=1 AND IsSystem=0)
                THROW 51201,'Selecciona una bodega de inventario activa.',1;
            DECLARE @TenantId uniqueidentifier=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId);
            SELECT version.ProductId,version.[Version]
            INTO #ActiveRecipes
            FROM catalog.ProductCompositionVersions version
            WHERE version.TenantId=@TenantId AND version.IsEnabled=1
              AND NOT EXISTS (SELECT 1 FROM catalog.ProductCompositionVersions newer
                  WHERE newer.TenantId=version.TenantId AND newer.ProductId=version.ProductId
                    AND newer.[Version]>version.[Version]);
            CREATE UNIQUE CLUSTERED INDEX IX_ActiveRecipes_Product ON #ActiveRecipes(ProductId);
            SELECT COUNT(*) FROM dbo.Products p
            JOIN #ActiveRecipes recipe ON recipe.ProductId=p.ProductId
            WHERE p.TenantId=@TenantId AND p.IsActive=1 AND p.ManageStock=1
              AND NOT EXISTS (SELECT 1 FROM dbo.ProductLinks link WHERE link.TenantId=@TenantId AND link.ChildProductId=p.ProductId AND link.IsActive=1 AND link.SharesInventory=1)
              AND (@Search IS NULL OR p.Name LIKE @Pattern OR p.ProductCode LIKE @Pattern);
            SELECT p.ProductId,COALESCE(p.ProductCode,N''),p.Name,p.BaseUnitCode,
                   recipe.[Version],
                   COALESCE(balance.QuantityOnHand,0)
            FROM #ActiveRecipes recipe
            JOIN dbo.Products p ON p.TenantId=@TenantId AND p.ProductId=recipe.ProductId
            LEFT JOIN dbo.InventoryBalances balance ON balance.BusinessId=@BusinessId AND balance.WarehouseId=@WarehouseId AND balance.ProductId=p.ProductId
            WHERE p.IsActive=1 AND p.ManageStock=1
              AND NOT EXISTS (SELECT 1 FROM dbo.ProductLinks link WHERE link.TenantId=@TenantId AND link.ChildProductId=p.ProductId AND link.IsActive=1 AND link.SharesInventory=1)
              AND (@Search IS NULL OR p.Name LIKE @Pattern OR p.ProductCode LIKE @Pattern)
            ORDER BY p.Name,p.ProductId OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        await using var command = new SqlCommand(sql, connection);
        AddCommon(command, user.BusinessId, query.WarehouseId, query.Search, query.Page, query.PageSize);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        var total = reader.GetInt32(0);
        await reader.NextResultAsync(token);
        var items = new List<ProductionProductItem>();
        while (await reader.ReadAsync(token))
            items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetDecimal(5)));
        return new(items, query.Page, query.PageSize, total, Pages(total, query.PageSize));
    }

    public async Task<ProductionDemandSnapshot> GetProductionDemandInputsAsync(
        InventoryUserIdentity user, Guid warehouseId, Guid productId,
        DateOnly startDate, CancellationToken token)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        await using var command = new SqlCommand("purchasing.RestaurantDemandInputsGet", connection)
        { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddWithValue("@BusinessId", user.BusinessId);
        command.Parameters.AddWithValue("@WarehouseId", warehouseId);
        command.Parameters.Add("@ProductIdsJson", SqlDbType.NVarChar, -1).Value =
            System.Text.Json.JsonSerializer.Serialize(new[] { productId });
        command.Parameters.Add("@StartDate", SqlDbType.Date).Value =
            startDate.ToDateTime(TimeOnly.MinValue);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            var recipes = new List<RestaurantRecipeComponent>();
            while (await reader.ReadAsync(token))
                recipes.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2)));
            await reader.NextResultAsync(token);
            var sales = new List<RestaurantDemandSale>();
            while (await reader.ReadAsync(token))
                sales.Add(new(reader.GetGuid(0), DateOnly.FromDateTime(reader.GetDateTime(1)), reader.GetDecimal(2)));
            await reader.NextResultAsync(token);
            var openDates = new List<DateOnly>();
            while (await reader.ReadAsync(token))
                openDates.Add(DateOnly.FromDateTime(reader.GetDateTime(0)));
            await reader.NextResultAsync(token);
            var stocks = new List<RestaurantDemandStock>();
            while (await reader.ReadAsync(token))
                stocks.Add(new(reader.GetGuid(0), reader.GetBoolean(1), reader.GetDecimal(2), reader.GetDecimal(3)));
            return new(recipes, sales, openDates, stocks);
        }
        catch (SqlException exception) when (exception.Number == 51220)
        {
            throw new InventoryValidationException(exception.Message);
        }
    }

    public async Task<ProductionPreview?> GetProductionPreviewAsync(InventoryUserIdentity user,
        Guid warehouseId, Guid productId, decimal quantity, bool includeCosts, CancellationToken token)
    {
        const string sql = """
            IF NOT EXISTS(SELECT 1 FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND IsActive=1 AND IsSystem=0)
                THROW 51201,'Selecciona una bodega de inventario activa.',1;
            SELECT finished.ProductId,COALESCE(finished.ProductCode,N''),finished.Name,finished.BaseUnitCode,
                   recipe.[Version],COALESCE(finishedBalance.QuantityOnHand,0),
                   ingredient.ProductId,COALESCE(ingredient.ProductCode,N''),ingredient.Name,
                   line.BaseUnitCodeSnapshot,line.QuantityPerUnit,COALESCE(ingredientBalance.QuantityOnHand,0),
                   CASE WHEN @IncludeCosts=1 THEN ingredientBalance.AverageUnitCost END
            FROM dbo.Products finished
            CROSS APPLY (SELECT TOP(1) v.ProductRecipeVersionId,v.[Version],v.IsEnabled
                FROM catalog.ProductCompositionVersions v WHERE v.TenantId=finished.TenantId AND v.ProductId=finished.ProductId
                ORDER BY v.[Version] DESC) recipe
            JOIN catalog.ProductCompositionComponents line ON line.ProductRecipeVersionId=recipe.ProductRecipeVersionId
            JOIN dbo.Products ingredient ON ingredient.TenantId=finished.TenantId AND ingredient.ProductId=line.IngredientProductId
            LEFT JOIN dbo.InventoryBalances finishedBalance ON finishedBalance.BusinessId=@BusinessId AND finishedBalance.WarehouseId=@WarehouseId AND finishedBalance.ProductId=finished.ProductId
            LEFT JOIN dbo.InventoryBalances ingredientBalance ON ingredientBalance.BusinessId=@BusinessId AND ingredientBalance.WarehouseId=@WarehouseId AND ingredientBalance.ProductId=ingredient.ProductId
            WHERE finished.TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId)
              AND finished.ProductId=@ProductId AND finished.IsActive=1 AND finished.ManageStock=1
              AND recipe.IsEnabled=1
            ORDER BY line.LineNumber;
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@BusinessId", user.BusinessId);
        command.Parameters.AddWithValue("@WarehouseId", warehouseId);
        command.Parameters.AddWithValue("@ProductId", productId);
        command.Parameters.AddWithValue("@IncludeCosts", includeCosts);
        await using var reader = await command.ExecuteReaderAsync(token);
        ProductionPreview? preview = null;
        var lines = new List<ProductionIngredientPreview>();
        while (await reader.ReadAsync(token))
        {
            decimal required;
            try { required = decimal.Round(reader.GetDecimal(10) * quantity, 6, MidpointRounding.AwayFromZero); }
            catch (OverflowException) { throw new InventoryValidationException("La cantidad producida excede el límite del inventario."); }
            if (required <= 0 || required > 9999999999999.999999m)
                throw new InventoryValidationException("La cantidad requerida de un ingrediente no es válida.");
            lines.Add(new(reader.GetGuid(6), reader.GetString(7), reader.GetString(8), reader.GetString(9),
                reader.GetDecimal(10), required, reader.GetDecimal(11), reader.IsDBNull(12) ? null : reader.GetDecimal(12)));
            preview ??= new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt32(4), quantity, reader.GetDecimal(5), lines);
        }
        return preview;
    }
    public async Task<IReadOnlyList<InventoryWarehouseOption>> GetWarehousesAsync(InventoryUserIdentity user, CancellationToken token)
    {
        const string sql = "SELECT WarehouseId,Code,Name FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND IsActive=1 AND IsSystem=0 ORDER BY Name;";
        await using var connection=connections.Create(); await connection.OpenAsync(token); await using var command=new SqlCommand(sql,connection); command.Parameters.AddWithValue("@BusinessId",user.BusinessId);
        await using var reader=await command.ExecuteReaderAsync(token); var items=new List<InventoryWarehouseOption>(); while(await reader.ReadAsync(token)) items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2))); return items;
    }

    public async Task<IReadOnlyList<WarehouseMasterItem>> GetWarehouseMastersAsync(InventoryUserIdentity user, CancellationToken token)
    {
        const string sql = "SELECT WarehouseId,Code,Name,AllowNegativeStockSales,PriceFormationCostBasis,IsSystem,UseForSales,UseForGoodsReceipts,IsInventoryVisible,IsActive FROM dbo.Warehouses WHERE BusinessId=@BusinessId ORDER BY IsSystem,Name;";
        await using var connection=connections.Create(); await connection.OpenAsync(token); await using var command=new SqlCommand(sql,connection); command.Parameters.AddWithValue("@BusinessId",user.BusinessId);
        await using var reader=await command.ExecuteReaderAsync(token); var items=new List<WarehouseMasterItem>(); while(await reader.ReadAsync(token)) items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetBoolean(3),reader.GetString(4),reader.GetBoolean(5),reader.GetBoolean(6),reader.GetBoolean(7),reader.GetBoolean(8),reader.GetBoolean(9))); return items;
    }

    public async Task<WarehouseMasterItem> SaveWarehouseAsync(InventoryUserIdentity user, Guid? warehouseId, SaveWarehouseRequest request, CancellationToken token)
    {
        var id=warehouseId??ids.NewId(); var code=$"BOD-{id.ToString("N")[^12..].ToUpperInvariant()}";
        const string sql="""
            IF NOT EXISTS(SELECT 1 FROM dbo.Businesses WHERE BusinessId=@BusinessId AND TenantId=@TenantId AND IsActive=1)
              THROW 51201,N'La sede no pertenece a la empresa autorizada.',1;
            IF @IsNew=1
              INSERT dbo.Warehouses(WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,PriceFormationCostBasis,IsSystem,UseForSales,UseForGoodsReceipts,IsInventoryVisible,IsActive,CreatedAt)
              VALUES(@WarehouseId,@BusinessId,@Code,@Name,@AllowNegative,@CostBasis,0,@UseForSales,@IsActive,@IsActive,@IsActive,SYSUTCDATETIME());
            ELSE
            BEGIN
              UPDATE dbo.Warehouses SET Name=@Name,AllowNegativeStockSales=@AllowNegative,PriceFormationCostBasis=@CostBasis,
                UseForSales=@UseForSales,UseForGoodsReceipts=@IsActive,IsInventoryVisible=@IsActive,IsActive=@IsActive
              WHERE WarehouseId=@WarehouseId AND BusinessId=@BusinessId AND IsSystem=0;
              IF @@ROWCOUNT=0 THROW 51201,N'La bodega no existe en la sede autorizada.',1;
            END;
            ;WITH KnownCosts AS (
              SELECT balance.ProductId,MAX(balance.AverageUnitCost) AverageUnitCost
              FROM dbo.InventoryBalances balance
              INNER JOIN dbo.Businesses poolBusiness ON poolBusiness.BusinessId=balance.BusinessId
              INNER JOIN dbo.Businesses ownerBusiness ON ownerBusiness.BusinessId=@BusinessId
              WHERE poolBusiness.TenantId=@TenantId AND balance.AverageUnitCost>0
                AND (balance.BusinessId=@BusinessId OR
                  (ownerBusiness.SharesProductPrices=1 AND poolBusiness.SharesProductPrices=1))
              GROUP BY balance.ProductId
            )
            INSERT dbo.InventoryBalances
              (BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,
               InventoryValue,LastProcessingSequence,UpdatedAt)
            SELECT @BusinessId,@WarehouseId,product.ProductId,0,
                   COALESCE(known.AverageUnitCost,price.CostBasisAmount,0),0,
                   COALESCE((SELECT LastCompletedSequence FROM dbo.BusinessProcessingCursors WHERE BusinessId=@BusinessId),0),
                   SYSUTCDATETIME()
            FROM dbo.Products product
            LEFT JOIN KnownCosts known ON known.ProductId=product.ProductId
            LEFT JOIN dbo.ProductPrices price ON price.BusinessId=@BusinessId
              AND price.ProductId=product.ProductId AND price.IsActive=1
            WHERE product.TenantId=@TenantId
              AND NOT EXISTS (
                SELECT 1 FROM dbo.InventoryBalances balance
                WHERE balance.BusinessId=@BusinessId AND balance.WarehouseId=@WarehouseId
                  AND balance.ProductId=product.ProductId);

            DECLARE @ConfigurationCursor BIGINT;
            SELECT @ConfigurationCursor=ISNULL(MAX(AvailableThroughCursor),0)+1
            FROM dbo.PosSynchronizationOutboxMessages WITH(UPDLOCK,HOLDLOCK)
            WHERE BusinessId=@BusinessId AND Stream=N'Configuration';
            INSERT dbo.PosSynchronizationOutboxMessages
              (NotificationId,BusinessId,Stream,AvailableThroughCursor,OccurredAt)
            VALUES(@NotificationId,@BusinessId,N'Configuration',@ConfigurationCursor,SYSUTCDATETIME());

            SELECT WarehouseId,Code,Name,AllowNegativeStockSales,PriceFormationCostBasis,IsSystem,UseForSales,UseForGoodsReceipts,IsInventoryVisible,IsActive FROM dbo.Warehouses WHERE WarehouseId=@WarehouseId;
            """;
        await using var connection=connections.Create();await connection.OpenAsync(token);await using var command=new SqlCommand(sql,connection);command.Parameters.AddWithValue("@WarehouseId",id);command.Parameters.AddWithValue("@BusinessId",user.BusinessId);command.Parameters.AddWithValue("@TenantId",user.TenantId);command.Parameters.AddWithValue("@Code",code);command.Parameters.AddWithValue("@Name",request.Name);command.Parameters.AddWithValue("@AllowNegative",request.AllowNegativeStockSales);command.Parameters.AddWithValue("@CostBasis",request.PriceFormationCostBasis);command.Parameters.AddWithValue("@UseForSales",request.UseForSales);command.Parameters.AddWithValue("@IsActive",request.IsActive);command.Parameters.AddWithValue("@IsNew",warehouseId is null);command.Parameters.AddWithValue("@NotificationId",ids.NewId());
        await using var reader=await command.ExecuteReaderAsync(token);await reader.ReadAsync(token);return new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetBoolean(3),reader.GetString(4),reader.GetBoolean(5),reader.GetBoolean(6),reader.GetBoolean(7),reader.GetBoolean(8),reader.GetBoolean(9));
    }
    public async Task<IReadOnlyList<InventoryReasonItem>> GetReasonsAsync(InventoryUserIdentity user, string? operationType, bool includeInactive, string? search, CancellationToken token)
    {
        const string sql = """
            SELECT ReasonId,ReasonType,Code,Name,IsSystem,IsActive,DisplayOrder,
                   CounterpartAccountingCategory,RequiresReference
            FROM dbo.BusinessReasons
            WHERE BusinessId=@BusinessId AND (@OperationType IS NULL OR ReasonType=@OperationType)
              AND ReasonType NOT IN (N'CashIn',N'CashOut')
              AND (@IncludeInactive=1 OR IsActive=1)
              AND (@Search IS NULL OR Name LIKE @Pattern OR Code LIKE @Pattern)
            ORDER BY ReasonType,DisplayOrder,Name;
            """;
        await using var connection=connections.Create(); await connection.OpenAsync(token); await using var command=new SqlCommand(sql,connection);
        command.Parameters.AddWithValue("@BusinessId",user.BusinessId); command.Parameters.AddWithValue("@OperationType",(object?)operationType??DBNull.Value); command.Parameters.AddWithValue("@IncludeInactive",includeInactive); command.Parameters.AddWithValue("@Search",(object?)search??DBNull.Value); command.Parameters.AddWithValue("@Pattern",search is null?DBNull.Value:$"%{search}%");
        await using var reader=await command.ExecuteReaderAsync(token); var items=new List<InventoryReasonItem>();
        while(await reader.ReadAsync(token)) items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetBoolean(4),reader.GetBoolean(5),reader.GetInt32(6),reader.IsDBNull(7)?null:reader.GetString(7),reader.GetBoolean(8)));
        return items;
    }

    public async Task<InventoryReasonItem> SaveReasonAsync(InventoryUserIdentity user, Guid? inventoryReasonId, SaveInventoryReasonRequest request, CancellationToken token)
    {
        var id=inventoryReasonId??ids.NewId(); var code=$"MOT-{id.ToString("N")[^12..].ToUpperInvariant()}";
        const string sql="""
            IF @OperationType IN (N'CashIn',N'CashOut') OR NOT EXISTS(
              SELECT 1 FROM dbo.ReasonTemplates WHERE ReasonType=@OperationType AND IsActive=1)
              THROW 51220,N'El tipo de motivo no está configurado en el catálogo activo.',1;
            IF @CounterpartCategory IS NULL AND @IsNew=1
              SELECT @CounterpartCategory=CASE WHEN COUNT(*)=COUNT(t.CounterpartAccountingCategory)
                  AND MIN(t.CounterpartAccountingCategory)=MAX(t.CounterpartAccountingCategory)
                  THEN MIN(t.CounterpartAccountingCategory) END
              FROM dbo.ReasonTemplates t JOIN dbo.AccountingConfigurationProfiles p ON p.ProfileCode=t.ProfileCode
              WHERE t.ReasonType=@OperationType AND t.IsActive=1 AND p.IsDefault=1 AND p.IsActive=1;
            IF @IsNew=1 AND @OperationType IN(N'StockCount',N'InventoryAdjustment',N'Damage',N'ProductConversion')
               AND @CounterpartCategory IS NULL
              THROW 51220,N'Falta configurar la contrapartida de la operación en el perfil contable.',1;
            IF @CounterpartCategory IS NOT NULL AND NOT EXISTS
            (
              SELECT 1 FROM dbo.AccountingConfigurationProfileAccounts accountCategory
              INNER JOIN dbo.AccountingConfigurationProfiles profile ON profile.ProfileCode=accountCategory.ProfileCode
              WHERE accountCategory.Category=@CounterpartCategory AND profile.IsDefault=1 AND profile.IsActive=1
            )
              THROW 51220,N'La categoría contable de contrapartida no está configurada en el perfil activo.',1;
            IF @IsNew=1
              INSERT dbo.BusinessReasons(ReasonId,BusinessId,ReasonType,Code,Name,Direction,CounterpartAccountingCategory,RequiresReference,IsSystem,IsActive,DisplayOrder,CreatedAt,UpdatedAt)
              VALUES(@Id,@BusinessId,@OperationType,@Code,@Name,NULL,@CounterpartCategory,@RequiresReference,0,@IsActive,@DisplayOrder,SYSUTCDATETIME(),SYSUTCDATETIME());
            ELSE
            BEGIN
              UPDATE dbo.BusinessReasons SET Name=@Name,
                CounterpartAccountingCategory=COALESCE(@CounterpartCategory,CounterpartAccountingCategory),
                RequiresReference=@RequiresReference,IsActive=@IsActive,DisplayOrder=@DisplayOrder,UpdatedAt=SYSUTCDATETIME()
              WHERE ReasonId=@Id AND BusinessId=@BusinessId AND ReasonType=@OperationType;
              IF @@ROWCOUNT=0 THROW 51220,N'El motivo de inventario no existe en la sede autorizada.',1;
            END;
            SELECT ReasonId,ReasonType,Code,Name,IsSystem,IsActive,DisplayOrder,
                   CounterpartAccountingCategory,RequiresReference
            FROM dbo.BusinessReasons WHERE ReasonId=@Id;
            """;
        await using var connection=connections.Create(); await connection.OpenAsync(token); await using var command=new SqlCommand(sql,connection);
        command.Parameters.AddWithValue("@Id",id); command.Parameters.AddWithValue("@BusinessId",user.BusinessId); command.Parameters.AddWithValue("@OperationType",request.OperationType); command.Parameters.AddWithValue("@Code",code); command.Parameters.AddWithValue("@Name",request.Name); command.Parameters.AddWithValue("@IsActive",request.IsActive); command.Parameters.AddWithValue("@DisplayOrder",request.DisplayOrder); command.Parameters.Add("@CounterpartCategory",SqlDbType.NVarChar,64).Value=(object?)request.CounterpartAccountingCategory??DBNull.Value; command.Parameters.AddWithValue("@RequiresReference",request.RequiresReference); command.Parameters.AddWithValue("@IsNew",inventoryReasonId is null);
        command.Parameters.AddWithValue("@TenantId",user.TenantId);
        try { await using var reader=await command.ExecuteReaderAsync(token); await reader.ReadAsync(token); return new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetBoolean(4),reader.GetBoolean(5),reader.GetInt32(6),reader.IsDBNull(7)?null:reader.GetString(7),reader.GetBoolean(8)); }
        catch(SqlException exception) when(exception.Number==51220) { throw new InventoryValidationException(exception.Message); }
        catch(SqlException exception) when(exception.Number is 2601 or 2627) { throw new InventoryConflictException("Ya existe un motivo de inventario con ese nombre para esta operación."); }
    }

    public async Task<InventoryBalancePage> GetBalancesAsync(InventoryUserIdentity user, InventoryBalanceQuery query, bool includeCosts, CancellationToken token)
    {
        await using var connection=connections.Create(); await connection.OpenAsync(token); await using var command=new SqlCommand("dbo.InventoryBalancesSearch",connection){CommandType=CommandType.StoredProcedure};
        AddCommon(command,user.BusinessId,query.WarehouseId,query.Search,query.Page,query.PageSize); command.Parameters.AddWithValue("@ProductId",(object?)query.ProductId??DBNull.Value); command.Parameters.AddWithValue("@OnlyWithStock",query.OnlyWithStock); command.Parameters.AddWithValue("@IncludeCosts",includeCosts);
        await using var reader=await command.ExecuteReaderAsync(token); await reader.ReadAsync(token); var total=reader.GetInt32(0); await reader.NextResultAsync(token); var items=new List<InventoryBalanceItem>();
        while(await reader.ReadAsync(token)) items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetGuid(3),reader.GetString(4),reader.GetString(5),reader.GetBoolean(6),reader.GetDecimal(7),reader.IsDBNull(8)?null:reader.GetDecimal(8),reader.IsDBNull(9)?null:reader.GetDecimal(9),reader.IsDBNull(10)?null:reader.GetDecimal(10),reader.IsDBNull(11)?null:reader.GetFieldValue<DateTimeOffset>(11)));
        return new(items,query.Page,query.PageSize,total,Pages(total,query.PageSize));
    }

    public async Task<InventoryMovementPage> GetMovementsAsync(InventoryUserIdentity user, InventoryMovementQuery query, bool includeCosts, CancellationToken token)
    {
        await using var connection=connections.Create(); await connection.OpenAsync(token); await using var command=new SqlCommand("dbo.InventoryMovementsSearch",connection){CommandType=CommandType.StoredProcedure}; AddCommon(command,user.BusinessId,query.WarehouseId,query.Search,query.Page,query.PageSize); command.Parameters.AddWithValue("@ProductId",(object?)query.ProductId??DBNull.Value); command.Parameters.AddWithValue("@DocumentType",(object?)query.DocumentType??DBNull.Value); command.Parameters.AddWithValue("@MovementType",(object?)query.MovementType??DBNull.Value); command.Parameters.AddWithValue("@From",(object?)query.From??DBNull.Value); command.Parameters.AddWithValue("@To",(object?)query.To??DBNull.Value); command.Parameters.AddWithValue("@IncludeCosts",includeCosts);
        await using var reader=await command.ExecuteReaderAsync(token); await reader.ReadAsync(token); var total=reader.GetInt32(0); await reader.NextResultAsync(token); var items=new List<InventoryMovementItem>(); while(await reader.ReadAsync(token)) items.Add(new(reader.GetGuid(0),reader.GetGuid(1),reader.GetString(2),reader.GetGuid(3),reader.GetString(4),reader.GetString(5),reader.GetGuid(6),reader.GetString(7),reader.IsDBNull(8)?null:reader.GetString(8),reader.GetString(9),reader.GetDecimal(10),reader.GetDecimal(11),reader.GetDecimal(12),reader.IsDBNull(13)?null:reader.GetDecimal(13),reader.IsDBNull(14)?null:reader.GetDecimal(14),reader.GetFieldValue<DateTimeOffset>(15),reader.IsDBNull(16)?null:reader.GetFieldValue<DateTimeOffset>(16),ReadInventoryLabel(reader,17),ReadInventoryLabel(reader,18)));
        return new(items,query.Page,query.PageSize,total,Pages(total,query.PageSize));
    }

    public async Task<InventoryMovementFilterOptions> GetMovementFilterOptionsAsync(InventoryUserIdentity user, CancellationToken token)
    {
        const string sql = """
            WITH used AS (
                SELECT DISTINCT movement.DocumentType,movement.MovementType
                FROM dbo.InventoryMovements movement
                INNER JOIN dbo.Warehouses warehouse ON warehouse.WarehouseId=movement.WarehouseId
                  AND warehouse.BusinessId=movement.BusinessId AND warehouse.IsSystem=0
                WHERE movement.BusinessId=@BusinessId
            )
            SELECT used.DocumentType,used.MovementType,document.Label,document.IsActive,document.SortOrder,
              movement.Label,movement.IsActive,movement.SortOrder
            FROM used
            LEFT JOIN reference.Options document ON document.CatalogCode=N'accounting-document-type' AND document.Code=used.DocumentType
            LEFT JOIN reference.Options movement ON movement.CatalogCode=N'inventory-movement-type' AND movement.Code=used.MovementType;
            """;
        await using var connection=connections.Create();
        await connection.OpenAsync(token);
        await using var command=new SqlCommand(sql,connection);
        command.Parameters.AddWithValue("@BusinessId",user.BusinessId);
        await using var reader=await command.ExecuteReaderAsync(token);
        var documents=new Dictionary<string,InventoryCatalogOption>(StringComparer.Ordinal);
        var movements=new Dictionary<string,InventoryCatalogOption>(StringComparer.Ordinal);
        while(await reader.ReadAsync(token))
        {
            var document=reader.GetString(0); var movement=reader.GetString(1);
            documents[document]=new(document,ReadInventoryLabel(reader,2),reader.GetBoolean(3),reader.GetInt32(4));
            movements[movement]=new(movement,ReadInventoryLabel(reader,5),reader.GetBoolean(6),reader.GetInt32(7));
        }
        return new(documents.Keys.Order(StringComparer.Ordinal).ToArray(),movements.Keys.Order(StringComparer.Ordinal).ToArray(),
            documents.Values.OrderBy(item=>item.SortOrder).ThenBy(item=>item.Code,StringComparer.Ordinal).ToArray(),
            movements.Values.OrderBy(item=>item.SortOrder).ThenBy(item=>item.Code,StringComparer.Ordinal).ToArray());
    }

    private static string ReadInventoryLabel(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal)
        ? throw new InvalidOperationException("Falta configurar una etiqueta del catálogo de inventario en español.")
        : reader.GetString(ordinal);

    public async Task<InventoryOperationPage> GetOperationsAsync(InventoryUserIdentity user, InventoryOperationQuery query, IReadOnlyList<string> allowedDocumentTypes, bool includeCosts, CancellationToken token)
    {
        await using var connection=connections.Create(); await connection.OpenAsync(token); await using var command=new SqlCommand("dbo.InventoryOperationsSearch",connection){CommandType=CommandType.StoredProcedure}; AddCommon(command,user.BusinessId,query.WarehouseId,query.Search,query.Page,query.PageSize); command.Parameters.AddWithValue("@DocumentType",(object?)query.DocumentType??DBNull.Value); command.Parameters.AddWithValue("@Status",(object?)query.Status??DBNull.Value); command.Parameters.AddWithValue("@From",(object?)query.From??DBNull.Value); command.Parameters.AddWithValue("@To",(object?)query.To??DBNull.Value); command.Parameters.AddWithValue("@ReasonCode",(object?)query.ReasonCode??DBNull.Value); command.Parameters.AddWithValue("@DestinationWarehouseId",(object?)query.DestinationWarehouseId??DBNull.Value); command.Parameters.AddWithValue("@SupplierId",(object?)query.SupplierId??DBNull.Value); command.Parameters.AddWithValue("@PurchaseEvidenceType",(object?)query.PurchaseEvidenceType??DBNull.Value); command.Parameters.AddWithValue("@IncludeCosts",includeCosts);
        command.Parameters.Add("@AllowedDocumentTypesJson", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(allowedDocumentTypes);
        await using var reader=await command.ExecuteReaderAsync(token); await reader.ReadAsync(token); var total=reader.GetInt32(0); await reader.NextResultAsync(token); var items=new List<InventoryOperationItem>(); while(await reader.ReadAsync(token)) items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.IsDBNull(2)?null:reader.GetString(2),reader.GetGuid(3),reader.GetString(4),reader.IsDBNull(5)?null:reader.GetGuid(5),reader.IsDBNull(6)?null:reader.GetString(6),reader.GetString(7),reader.GetString(8),reader.GetFieldValue<DateTimeOffset>(9),reader.GetInt32(10),reader.IsDBNull(11)?null:reader.GetDecimal(11),reader.IsDBNull(12)?null:reader.GetDecimal(12),reader.IsDBNull(13)?null:reader.GetDecimal(13),reader.IsDBNull(14)?null:reader.GetDecimal(14),reader.IsDBNull(15)?null:reader.GetDecimal(15),reader.IsDBNull(16)?null:reader.GetDecimal(16),ReadInventoryLabel(reader,17),ReadInventoryLabel(reader,18),reader.IsDBNull(19)?null:reader.GetString(19)));
        return new(items,query.Page,query.PageSize,total,Pages(total,query.PageSize));
    }

    public async Task<WarehouseTransferPendingPage> GetPendingTransfersAsync(
        InventoryUserIdentity user, WarehouseTransferPendingQuery query, CancellationToken token)
    {
        const string sql = """
            SELECT COUNT(*)
            FROM dbo.InventoryOperations o
            INNER JOIN dbo.Warehouses source ON source.WarehouseId=o.WarehouseId
            INNER JOIN dbo.Warehouses destination ON destination.WarehouseId=o.DestinationWarehouseId
            WHERE o.BusinessId=@BusinessId AND o.DocumentType=N'WarehouseTransfer'
              AND o.TransferMode=N'DispatchAndReceive' AND o.Status IN(N'Dispatched',N'PartiallyReceived')
              AND (@Destination IS NULL OR o.DestinationWarehouseId=@Destination)
              AND (@Search IS NULL OR o.DocumentNumber LIKE @Pattern OR source.Name LIKE @Pattern OR destination.Name LIKE @Pattern);

            SELECT o.InventoryOperationId,o.DocumentNumber,o.WarehouseId,source.Name,o.DestinationWarehouseId,destination.Name,
                   o.Status,o.DispatchedAt,COUNT(l.LineNumber),SUM(l.DispatchedQuantity),SUM(l.ReceivedQuantity),
                   SUM(COALESCE(l.LostQuantity,0)),SUM(l.DispatchedQuantity-l.ReceivedQuantity-COALESCE(l.LostQuantity,0)),o.RowVersion
            FROM dbo.InventoryOperations o
            INNER JOIN dbo.Warehouses source ON source.WarehouseId=o.WarehouseId
            INNER JOIN dbo.Warehouses destination ON destination.WarehouseId=o.DestinationWarehouseId
            INNER JOIN dbo.InventoryOperationLines l ON l.InventoryOperationId=o.InventoryOperationId
            WHERE o.BusinessId=@BusinessId AND o.DocumentType=N'WarehouseTransfer'
              AND o.TransferMode=N'DispatchAndReceive' AND o.Status IN(N'Dispatched',N'PartiallyReceived')
              AND (@Destination IS NULL OR o.DestinationWarehouseId=@Destination)
              AND (@Search IS NULL OR o.DocumentNumber LIKE @Pattern OR source.Name LIKE @Pattern OR destination.Name LIKE @Pattern)
            GROUP BY o.InventoryOperationId,o.DocumentNumber,o.WarehouseId,source.Name,o.DestinationWarehouseId,destination.Name,
                     o.Status,o.DispatchedAt,o.RowVersion
            ORDER BY o.DispatchedAt,o.InventoryOperationId
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        await using var command = new SqlCommand(sql, connection);
        AddCommon(command, user.BusinessId, query.DestinationWarehouseId, query.Search, query.Page, query.PageSize);
        command.Parameters.AddWithValue("@Destination", (object?)query.DestinationWarehouseId ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        var total = reader.GetInt32(0);
        await reader.NextResultAsync(token);
        var items = new List<WarehouseTransferPendingItem>();
        while (await reader.ReadAsync(token))
            items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3),
                reader.GetGuid(4), reader.GetString(5), reader.GetString(6), reader.GetDateTimeOffset(7),
                reader.GetInt32(8), reader.GetDecimal(9), reader.GetDecimal(10), reader.GetDecimal(11),
                reader.GetDecimal(12), Convert.ToBase64String(reader.GetFieldValue<byte[]>(13))));
        return new(items, query.Page, query.PageSize, total, Pages(total, query.PageSize));
    }

    public async Task<WarehouseTransferDetail?> GetTransferAsync(
        InventoryUserIdentity user, Guid transferId, CancellationToken token)
    {
        const string sql = """
            SELECT o.DocumentNumber,o.WarehouseId,source.Name,o.DestinationWarehouseId,destination.Name,o.ReasonCode,
                   o.Notes,o.Status,o.DispatchedAt,o.ReceivedAt,o.RowVersion
            FROM dbo.InventoryOperations o
            INNER JOIN dbo.Warehouses source ON source.WarehouseId=o.WarehouseId
            INNER JOIN dbo.Warehouses destination ON destination.WarehouseId=o.DestinationWarehouseId
            WHERE o.InventoryOperationId=@Id AND o.BusinessId=@BusinessId AND o.DocumentType=N'WarehouseTransfer'
              AND o.TransferMode=N'DispatchAndReceive';
            SELECT l.LineNumber,l.ProductId,l.ProductCodeSnapshot,l.DescriptionSnapshot,l.DispatchedQuantity,
                   l.ReceivedQuantity,COALESCE(l.LostQuantity,0),l.DispatchedQuantity-l.ReceivedQuantity-COALESCE(l.LostQuantity,0)
            FROM dbo.InventoryOperationLines l
            INNER JOIN dbo.InventoryOperations o ON o.InventoryOperationId=l.InventoryOperationId
            WHERE l.InventoryOperationId=@Id AND o.BusinessId=@BusinessId
              AND o.DocumentType=N'WarehouseTransfer' AND o.TransferMode=N'DispatchAndReceive'
            ORDER BY l.LineNumber;
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Id", transferId);
        command.Parameters.AddWithValue("@BusinessId", user.BusinessId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var number = reader.GetString(0); var sourceId = reader.GetGuid(1); var sourceName = reader.GetString(2);
        var destinationId = reader.GetGuid(3); var destinationName = reader.GetString(4); var reason = reader.GetString(5);
        var notes = reader.IsDBNull(6) ? null : reader.GetString(6); var status = reader.GetString(7);
        var dispatchedAt = reader.GetDateTimeOffset(8); DateTimeOffset? receivedAt = reader.IsDBNull(9) ? null : reader.GetDateTimeOffset(9);
        var version = Convert.ToBase64String(reader.GetFieldValue<byte[]>(10));
        await reader.NextResultAsync(token);
        var lines = new List<WarehouseTransferDetailLine>();
        while (await reader.ReadAsync(token))
            lines.Add(new(reader.GetInt32(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.GetDecimal(4), reader.GetDecimal(5), reader.GetDecimal(6), reader.GetDecimal(7)));
        return new(transferId, number, sourceId, sourceName, destinationId, destinationName, reason, notes,
            status, dispatchedAt, receivedAt, version, lines);
    }

    public async Task<InventoryOperationDetail?> GetOperationDetailAsync(
        InventoryUserIdentity user, Guid documentId, IReadOnlyList<string> allowedDocumentTypes, bool includeCosts, CancellationToken token)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        const string sql = """
            SELECT TOP(1) d.DocumentType,d.DocumentNumber,d.WarehouseId,d.WarehouseName,
                   d.DestinationWarehouseId,d.DestinationWarehouseName,d.ReasonCode,
                   d.ReasonDescription,d.ConversionType,d.BaseInventorySequence,d.Notes,
                   d.Status,d.OccurredAt,d.CreatedAt,d.AcceptedAt,d.ProcessedAt,
                   CASE WHEN @IncludeCosts=1 THEN d.TotalValueChange END,
                   d.ConversionFamilyRootProductId,d.ConversionInputEquivalent,
                   d.ConversionOutputEquivalent,d.ConversionLossQuantity,
                   d.ConversionLossPercent,d.ConversionMaximumLossPercent,d.RecipeVersionId,d.RecipeVersion,
                   document.Label DocumentTypeLabel,status.Label StatusLabel
            FROM (
              SELECT o.InventoryOperationId DocumentId,o.DocumentType,o.DocumentNumber,
                     o.WarehouseId,w.Name WarehouseName,o.DestinationWarehouseId,
                     dw.Name DestinationWarehouseName,o.ReasonCode,o.ReasonDescription,
                     o.ConversionType,o.BaseInventorySequence,o.Notes,o.Status,o.OccurredAt,
                     o.CreatedAt,o.AcceptedAt,o.ProcessedAt,o.TotalValueChange,
                     o.ConversionFamilyRootProductId,o.ConversionInputEquivalent,
                     o.ConversionOutputEquivalent,o.ConversionLossQuantity,
                     o.ConversionLossPercent,o.ConversionMaximumLossPercent,o.RecipeVersionId,
                     recipe.[Version] RecipeVersion
              FROM dbo.InventoryOperations o
              INNER JOIN dbo.Warehouses w ON w.WarehouseId=o.WarehouseId AND w.IsSystem=0
              LEFT JOIN dbo.Warehouses dw ON dw.WarehouseId=o.DestinationWarehouseId
              LEFT JOIN catalog.ProductCompositionVersions recipe ON recipe.ProductRecipeVersionId=o.RecipeVersionId
              WHERE o.BusinessId=@BusinessId AND o.InventoryOperationId=@DocumentId
                AND o.DocumentType IN (SELECT [value] FROM OPENJSON(@AllowedDocumentTypesJson))
              UNION ALL
              SELECT g.GoodsReceiptId,N'GoodsReceipt',g.DocumentNumber,g.WarehouseId,w.Name,
                     NULL,NULL,N'GOODS_RECEIPT',N'Recepción de mercancía',NULL,NULL,g.Notes,
                     g.Status,g.ReceivedAt,g.AcceptedAt,g.AcceptedAt,g.ProcessedAt,
                     COALESCE((SELECT SUM(m.ValueChange) FROM dbo.InventoryMovements m
                               WHERE m.DocumentId=g.GoodsReceiptId),0),
                     NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL
              FROM dbo.GoodsReceipts g
              INNER JOIN dbo.Warehouses w ON w.WarehouseId=g.WarehouseId AND w.IsSystem=0
              WHERE g.BusinessId=@BusinessId AND g.GoodsReceiptId=@DocumentId
                AND N'GoodsReceipt' IN (SELECT [value] FROM OPENJSON(@AllowedDocumentTypesJson))
            ) d
            LEFT JOIN reference.Options document ON document.CatalogCode=N'accounting-document-type' AND document.Code=d.DocumentType
            LEFT JOIN reference.Options status ON status.CatalogCode=N'inventory-operation-status' AND status.Code=d.Status
            WHERE d.DocumentId=@DocumentId;

            SELECT l.LineNumber,l.Direction,l.ProductId,l.ProductCode,l.ProductName,
                   l.Quantity,l.PreCountQuantity,l.SystemQuantityAtBase,
                   CASE WHEN @IncludeCosts=1 THEN l.ExplicitUnitCost END,
                   l.AllocationWeight,
                   CASE WHEN @IncludeCosts=1 THEN l.ProcessedUnitCost END,
                   CASE WHEN @IncludeCosts=1 THEN l.ProcessedValue END,
                   l.ConversionFactor,l.ConversionEquivalentQuantity,l.DispatchedQuantity,l.ReceivedQuantity
            FROM (
              SELECT l.InventoryOperationId DocumentId,l.LineNumber,l.Direction,l.ProductId,
                     l.ProductCodeSnapshot ProductCode,l.DescriptionSnapshot ProductName,
                     l.Quantity,l.PreCountQuantity,l.SystemQuantityAtBase,l.ExplicitUnitCost,l.AllocationWeight,
                     l.ProcessedUnitCost,l.ProcessedValue,l.ConversionFactor,l.ConversionEquivalentQuantity,
                     l.DispatchedQuantity,l.ReceivedQuantity
              FROM dbo.InventoryOperationLines l
              JOIN dbo.InventoryOperations operation ON operation.InventoryOperationId=l.InventoryOperationId
                AND operation.BusinessId=@BusinessId
                AND operation.DocumentType IN (SELECT [value] FROM OPENJSON(@AllowedDocumentTypesJson))
              WHERE l.InventoryOperationId=@DocumentId
              UNION ALL
              SELECT l.GoodsReceiptId,l.LineNumber,N'RECEIPT',l.ProductId,
                     COALESCE(p.ProductCode,p.Sku),l.DescriptionSnapshot,l.Quantity,
                     NULL,NULL,l.UnitCost,NULL,l.UnitCost,l.LineTotal,NULL,NULL,NULL,NULL
              FROM dbo.GoodsReceiptLines l
              INNER JOIN dbo.Products p ON p.ProductId=l.ProductId
              JOIN dbo.GoodsReceipts receipt ON receipt.GoodsReceiptId=l.GoodsReceiptId AND receipt.BusinessId=@BusinessId
              WHERE l.GoodsReceiptId=@DocumentId AND l.IsRemoved=0
                AND N'GoodsReceipt' IN (SELECT [value] FROM OPENJSON(@AllowedDocumentTypesJson))
            ) l
            WHERE l.DocumentId=@DocumentId
            ORDER BY l.LineNumber;
            """;
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@BusinessId", user.BusinessId);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@IncludeCosts", includeCosts);
        command.Parameters.Add("@AllowedDocumentTypesJson", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(allowedDocumentTypes);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;

        var detail = new InventoryOperationDetail(
            documentId, reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetGuid(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetGuid(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetString(6), reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetInt64(9),
            reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetString(11),
            reader.GetDateTimeOffset(12), reader.GetDateTimeOffset(13),
            reader.IsDBNull(14) ? null : reader.GetDateTimeOffset(14),
            reader.IsDBNull(15) ? null : reader.GetDateTimeOffset(15),
            reader.IsDBNull(16) ? null : reader.GetDecimal(16),
            Array.Empty<InventoryOperationDetailLine>(),
            reader.IsDBNull(17) ? null : reader.GetGuid(17),
            reader.IsDBNull(18) ? null : reader.GetDecimal(18),
            reader.IsDBNull(19) ? null : reader.GetDecimal(19),
            reader.IsDBNull(20) ? null : reader.GetDecimal(20),
            reader.IsDBNull(21) ? null : reader.GetDecimal(21),
            reader.IsDBNull(22) ? null : reader.GetDecimal(22),
            reader.IsDBNull(23) ? null : reader.GetGuid(23),
            reader.IsDBNull(24) ? null : reader.GetInt32(24),ReadInventoryLabel(reader,25),ReadInventoryLabel(reader,26));

        await reader.NextResultAsync(token);
        var lines = new List<InventoryOperationDetailLine>();
        while (await reader.ReadAsync(token))
            lines.Add(new(
                reader.GetInt32(0), reader.GetString(1), reader.GetGuid(2),
                reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                reader.IsDBNull(7) ? null : reader.GetDecimal(7),
                reader.IsDBNull(8) ? null : reader.GetDecimal(8),
                reader.IsDBNull(9) ? null : reader.GetDecimal(9),
                reader.IsDBNull(10) ? null : reader.GetDecimal(10),
                reader.IsDBNull(11) ? null : reader.GetDecimal(11),
                reader.IsDBNull(12) ? null : reader.GetDecimal(12),
                reader.IsDBNull(13) ? null : reader.GetDecimal(13),
                reader.IsDBNull(14) ? null : reader.GetDecimal(14),
                reader.IsDBNull(15) ? null : reader.GetDecimal(15)));
        return detail with { Lines = lines };
    }

    private static void AddCommon(SqlCommand command,Guid businessId,Guid? warehouseId,string? search,int page,int pageSize){command.Parameters.AddWithValue("@BusinessId",businessId);command.Parameters.AddWithValue("@WarehouseId",(object?)warehouseId??DBNull.Value);command.Parameters.AddWithValue("@Search",(object?)search??DBNull.Value);command.Parameters.AddWithValue("@Pattern",search is null?DBNull.Value:$"%{search}%");command.Parameters.AddWithValue("@Offset",(page-1)*pageSize);command.Parameters.AddWithValue("@PageSize",pageSize);}
    private static int Pages(int total,int pageSize)=>total==0?0:(int)Math.Ceiling(total/(double)pageSize);
}
