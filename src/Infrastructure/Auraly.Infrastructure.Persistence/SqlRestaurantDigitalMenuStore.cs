using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Sales;
using Auraly.Platform.Application.Services;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlRestaurantDigitalMenuStore(
    SqlServerConnectionFactory connections, TimeProvider time, IAuralyIdGenerator ids,
    IMediaUrlResolver mediaUrls) : IRestaurantDigitalMenuStore
{
    private const string ConfiguredOptionProductsSql = """

        SELECT DISTINCT product.ProductId,product.Name
        FROM sales.RestaurantDigitalMenuSites menu
        JOIN sales.RestaurantDigitalMenuProducts selected
          ON selected.BusinessId=menu.ContentBusinessId AND selected.TenantId=menu.TenantId
        CROSS APPLY OPENJSON(selected.OptionGroupsJson) WITH (ProductIds nvarchar(max) AS JSON) groupRow
        CROSS APPLY OPENJSON(groupRow.ProductIds) optionId
        JOIN dbo.Products product ON product.ProductId=TRY_CONVERT(uniqueidentifier,optionId.[value])
          AND product.TenantId=menu.TenantId
        WHERE menu.BusinessId=@BusinessId AND menu.TenantId=@TenantId AND menu.IsAssigned=1;
        """;

    public async Task<RestaurantDigitalMenuConfiguration?> GetConfigurationAsync(
        Guid tenantId, Guid businessId, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT menu.PublicCode,menu.Title,menu.Introduction,
                   menu.IsPublished,menu.RowVersion,menu.AcceptPickupOrders,menu.AcceptDeliveryOrders,menu.CoverMediaRef,
                   menu.ContentBusinessId
            FROM sales.RestaurantDigitalMenuSites menu
            JOIN dbo.Businesses business
              ON business.BusinessId=menu.BusinessId
             AND business.TenantId=menu.TenantId
             AND business.PointOfSaleMode=N'RestaurantBar'
            WHERE menu.TenantId=@TenantId
              AND menu.BusinessId=@BusinessId AND menu.IsAssigned=1;

            SELECT selected.ProductId,product.Name,
                   COALESCE(product.ProductCode,product.Sku,N''),
                   selected.PublicDescription,selected.OptionGroupsJson
            FROM sales.RestaurantDigitalMenuSites menu
            JOIN sales.RestaurantDigitalMenuProducts selected ON selected.BusinessId=menu.ContentBusinessId
              AND selected.TenantId=menu.TenantId
            JOIN dbo.Products product
              ON product.TenantId=selected.TenantId
             AND product.ProductId=selected.ProductId
            WHERE menu.TenantId=@TenantId AND menu.BusinessId=@BusinessId AND menu.IsAssigned=1
            ORDER BY selected.SortOrder,selected.ProductId;

            SELECT sibling.BusinessId FROM sales.RestaurantDigitalMenuSites currentSite
            JOIN sales.RestaurantDigitalMenuSites sibling ON sibling.ContentBusinessId=currentSite.ContentBusinessId
              AND sibling.TenantId=currentSite.TenantId AND sibling.IsAssigned=1
            WHERE currentSite.BusinessId=@BusinessId AND currentSite.TenantId=@TenantId AND currentSite.IsAssigned=1;
            """ + ConfiguredOptionProductsSql, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var configuration = ReadConfiguration(reader, []);
        return await ReadConfiguredProductsAsync(reader, configuration, ct);
    }

    public async Task<RestaurantDigitalMenuConfiguration> SaveConfigurationAsync(
        Guid tenantId, Guid businessId, Guid userId,
        SaveRestaurantDigitalMenuRequest request, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using var command = new SqlCommand("""
            SET NOCOUNT ON;
            IF NOT EXISTS (SELECT 1 FROM dbo.Businesses WITH(UPDLOCK,HOLDLOCK)
              WHERE BusinessId=@BusinessId AND TenantId=@TenantId
                AND IsActive=1 AND PointOfSaleMode=N'RestaurantBar')
              THROW 51110,N'La sede no opera como restaurante y bar.',1;

            DECLARE @PriorVersion binary(8), @SourceId uniqueidentifier, @CurrentAssigned bit;
            SELECT @PriorVersion=RowVersion,@SourceId=MenuSourceBusinessId,@CurrentAssigned=IsPublished
            FROM sales.RestaurantDigitalMenus WITH(UPDLOCK,HOLDLOCK)
            WHERE BusinessId=@BusinessId AND TenantId=@TenantId;
            IF @SourceId IS NOT NULL AND @CurrentAssigned=1
              THROW 51111,N'Esta carta se administra desde su sede principal.',1;
            IF @SourceId IS NOT NULL AND @ExpectedVersion IS NOT NULL
              THROW 51111,N'El menú cambió. Vuelve a abrirlo.',1;

            DECLARE @Sites TABLE (BusinessId uniqueidentifier NOT NULL PRIMARY KEY);
            INSERT @Sites VALUES (@BusinessId);
            IF @SitesJson IS NOT NULL
              INSERT @Sites SELECT input.BusinessId FROM OPENJSON(@SitesJson) WITH(BusinessId uniqueidentifier '$') input
              WHERE input.BusinessId<>@BusinessId;
            ELSE
              INSERT @Sites SELECT BusinessId FROM sales.RestaurantDigitalMenus WITH(UPDLOCK,HOLDLOCK)
              WHERE TenantId=@TenantId AND MenuSourceBusinessId=@BusinessId AND IsPublished=1;

            IF @SitesJson IS NOT NULL AND EXISTS (SELECT 1 FROM @Sites selected
              LEFT JOIN dbo.Businesses site WITH(UPDLOCK,HOLDLOCK) ON site.BusinessId=selected.BusinessId
                AND site.TenantId=@TenantId AND site.IsActive=1 AND site.PointOfSaleMode=N'RestaurantBar'
              WHERE site.BusinessId IS NULL)
              THROW 51110,N'Solo se pueden elegir sedes activas que operen como restaurante y bar.',1;

            DECLARE @ScopedSites TABLE (BusinessId uniqueidentifier NOT NULL PRIMARY KEY);
            INSERT @ScopedSites
            SELECT BusinessId FROM @Sites WHERE BusinessId<>@BusinessId
            UNION
            SELECT menu.BusinessId FROM sales.RestaurantDigitalMenus menu WITH(UPDLOCK,HOLDLOCK)
              JOIN dbo.Businesses site ON site.BusinessId=menu.BusinessId AND site.IsActive=1
              WHERE menu.TenantId=@TenantId AND menu.MenuSourceBusinessId=@BusinessId AND menu.IsPublished=1;
            DECLARE @ScopedCount int = (SELECT COUNT(*) FROM @ScopedSites);
            IF @ScopedCount>0
            BEGIN
              DECLARE @ScopedJson nvarchar(max) = N'[' +
                (SELECT STRING_AGG(CONCAT(N'"',CONVERT(nvarchar(36),BusinessId),N'"'),N',') FROM @ScopedSites) + N']';
              DECLARE @PermissionCount TABLE (Matches int);
              INSERT @PermissionCount EXEC dbo.ExecutionBusinessesPermissionCheck @UserId,@TenantId,@ScopedJson,N'businesses.update';
              IF NOT EXISTS (SELECT 1 FROM @PermissionCount WHERE Matches=@ScopedCount)
                THROW 51116,N'No tienes permiso para administrar la carta en todas las sedes vinculadas.',1;
            END;

            IF EXISTS (SELECT 1 FROM @Sites selected
              JOIN sales.RestaurantDigitalMenus other WITH(UPDLOCK,HOLDLOCK) ON other.BusinessId=selected.BusinessId
                AND other.TenantId=@TenantId
              WHERE selected.BusinessId<>@BusinessId AND (other.MenuSourceBusinessId IS NULL OR
                (other.IsPublished=1 AND other.MenuSourceBusinessId<>@BusinessId)))
              THROW 51111,N'Una de las sedes seleccionadas ya tiene otra carta.',1;

            IF @PriorVersion IS NULL
            BEGIN
              IF @ExpectedVersion IS NOT NULL
                THROW 51111,N'El menú cambió. Vuelve a abrirlo.',1;
              INSERT sales.RestaurantDigitalMenus
                (BusinessId,TenantId,PublicCode,Title,Introduction,CoverMediaRef,
                 IsPublished,CreatedAt,UpdatedAt,AcceptPickupOrders,AcceptDeliveryOrders)
              VALUES(@BusinessId,@TenantId,@PublicCode,@Title,
                     @Introduction,@CoverMediaRef,@Published,@Now,@Now,
                     IIF(@Published=1,COALESCE(@AcceptPickup,0),0),
                     IIF(@Published=1,COALESCE(@AcceptDelivery,0),0));
            END
            ELSE
            BEGIN
              IF @SourceId IS NULL AND (@ExpectedVersion IS NULL OR @PriorVersion<>@ExpectedVersion)
                THROW 51111,N'El menú cambió. Vuelve a abrirlo.',1;
              UPDATE sales.RestaurantDigitalMenus
              SET MenuSourceBusinessId=NULL,Title=@Title,Introduction=@Introduction,
                  CoverMediaRef=CASE WHEN @ClearCover=1 THEN NULL ELSE COALESCE(@CoverMediaRef,CoverMediaRef) END,
                  IsPublished=@Published,UpdatedAt=@Now,
                  AcceptPickupOrders=IIF(@Published=1,COALESCE(@AcceptPickup,AcceptPickupOrders),0),
                  AcceptDeliveryOrders=IIF(@Published=1,COALESCE(@AcceptDelivery,AcceptDeliveryOrders),0)
              WHERE BusinessId=@BusinessId AND TenantId=@TenantId;
            END;

            IF @SitesJson IS NOT NULL
            BEGIN
              UPDATE menu SET IsPublished=0,UpdatedAt=@Now
              FROM sales.RestaurantDigitalMenus menu
              WHERE menu.TenantId=@TenantId AND menu.MenuSourceBusinessId=@BusinessId AND menu.IsPublished=1
                AND NOT EXISTS(SELECT 1 FROM @Sites selected WHERE selected.BusinessId=menu.BusinessId);

              UPDATE menu SET MenuSourceBusinessId=@BusinessId,IsPublished=1,UpdatedAt=@Now
              FROM sales.RestaurantDigitalMenus menu
              JOIN @Sites selected ON selected.BusinessId=menu.BusinessId
              WHERE menu.TenantId=@TenantId AND menu.MenuSourceBusinessId IS NOT NULL AND menu.IsPublished=0;

              INSERT sales.RestaurantDigitalMenus
                (BusinessId,TenantId,MenuSourceBusinessId,PublicCode,IsPublished,CreatedAt,UpdatedAt)
              SELECT selected.BusinessId,@TenantId,@BusinessId,
                     LOWER(CONVERT(varchar(32),CRYPT_GEN_RANDOM(16),2)),1,@Now,@Now
              FROM @Sites selected WHERE NOT EXISTS (SELECT 1 FROM sales.RestaurantDigitalMenus menu
                WHERE menu.BusinessId=selected.BusinessId);
            END;

            IF @ProductsJson IS NOT NULL
            BEGIN
              DECLARE @Selected TABLE
              (
                ProductId uniqueidentifier NOT NULL PRIMARY KEY,
                PublicDescription nvarchar(400) NULL,
                OptionGroupsJson nvarchar(max) NULL,
                SortOrder int NOT NULL
              );
              INSERT @Selected(ProductId,PublicDescription,OptionGroupsJson,SortOrder)
              SELECT input.ProductId,input.PublicDescription,COALESCE(input.OptionGroups,previous.OptionGroupsJson),CONVERT(int,entry.[key])+1
              FROM OPENJSON(@ProductsJson) entry
              CROSS APPLY OPENJSON(entry.[value]) WITH (ProductId uniqueidentifier,PublicDescription nvarchar(400),OptionGroups nvarchar(max) AS JSON) input
              LEFT JOIN sales.RestaurantDigitalMenuProducts previous
                ON previous.BusinessId=@BusinessId AND previous.TenantId=@TenantId AND previous.ProductId=input.ProductId;

              IF EXISTS(
                SELECT 1 FROM @Selected selected
                LEFT JOIN dbo.Products product
                  ON product.TenantId=@TenantId
                 AND product.ProductId=selected.ProductId
                 AND product.IsActive=1 AND product.IsIngredient=0
                LEFT JOIN dbo.ProductCategories category
                  ON category.TenantId=@TenantId
                 AND category.ProductCategoryId=product.ProductCategoryId
                 AND category.IsActive=1 AND category.IsBrowsable=1
                WHERE product.ProductId IS NULL OR category.ProductCategoryId IS NULL
                   OR NOT EXISTS(
                     SELECT 1 FROM dbo.ProductPrices price
                     WHERE price.BusinessId=@BusinessId
                       AND price.ProductId=selected.ProductId
                       AND price.IsActive=1 AND (price.Amount>0 OR product.IsGenericProduct=1)
                       AND price.ValidFrom<=SYSDATETIMEOFFSET()
                       AND (price.ValidUntil IS NULL OR
                            price.ValidUntil>SYSDATETIMEOFFSET())))
                THROW 51112,N'Hay productos sin precio vigente o no aptos para el menú digital.',1;

              IF EXISTS(
                SELECT 1 FROM @Selected selected
                CROSS APPLY OPENJSON(selected.OptionGroupsJson) WITH (ProductIds nvarchar(max) AS JSON) groupRow
                CROSS APPLY OPENJSON(groupRow.ProductIds) optionId
                LEFT JOIN dbo.Products product ON product.ProductId=TRY_CONVERT(uniqueidentifier,optionId.[value])
                  AND product.TenantId=@TenantId AND product.IsActive=1 AND product.IsIngredient=0
                  AND product.IsWeighable=0 AND product.IsGenericProduct=0
                LEFT JOIN @Selected choice ON choice.ProductId=product.ProductId
                OUTER APPLY(SELECT TOP(1) price.Amount FROM dbo.ProductPrices price
                  WHERE price.BusinessId=@BusinessId AND price.ProductId=product.ProductId
                    AND price.IsActive=1 AND price.ValidFrom<=SYSDATETIMEOFFSET()
                    AND (price.ValidUntil IS NULL OR price.ValidUntil>SYSDATETIMEOFFSET())
                  ORDER BY price.ValidFrom DESC,price.ProductPriceId) choicePrice
                WHERE choicePrice.Amount IS NULL OR choicePrice.Amount<=0 OR EXISTS(
                  SELECT 1 FROM OPENJSON(choice.OptionGroupsJson) WITH (Minimum int) nested WHERE nested.Minimum>0))
                THROW 51115,N'Los adicionales deben ser productos activos con precio fijo vigente y sin opciones obligatorias propias.',1;

              DELETE FROM sales.RestaurantDigitalMenuProducts
              WHERE BusinessId=@BusinessId AND TenantId=@TenantId;
              INSERT sales.RestaurantDigitalMenuProducts
                (BusinessId,TenantId,ProductId,PublicDescription,OptionGroupsJson,SortOrder,CreatedAt)
              SELECT @BusinessId,@TenantId,ProductId,PublicDescription,NULLIF(OptionGroupsJson,N'[]'),SortOrder,@Now
              FROM @Selected;
            END;

            IF @Published=1 AND NOT EXISTS(
              SELECT 1 FROM sales.RestaurantDigitalMenuProducts selected
              JOIN dbo.Products product
                ON product.TenantId=selected.TenantId
               AND product.ProductId=selected.ProductId
               AND product.IsActive=1 AND product.IsIngredient=0
              JOIN dbo.ProductCategories category
                ON category.TenantId=selected.TenantId
               AND category.ProductCategoryId=product.ProductCategoryId
               AND category.IsActive=1 AND category.IsBrowsable=1
              WHERE selected.BusinessId=@BusinessId
                AND selected.TenantId=@TenantId
                AND EXISTS(SELECT 1 FROM dbo.ProductPrices price
                  WHERE price.BusinessId=@BusinessId
                    AND price.ProductId=selected.ProductId
                    AND price.IsActive=1 AND (price.Amount>0 OR product.IsGenericProduct=1)
                    AND price.ValidFrom<=SYSDATETIMEOFFSET()
                    AND (price.ValidUntil IS NULL OR
                         price.ValidUntil>SYSDATETIMEOFFSET())))
              THROW 51113,N'Selecciona al menos un producto antes de publicar el menú.',1;

            IF COALESCE(@AcceptPickup,0)=1 OR COALESCE(@AcceptDelivery,0)=1
            BEGIN
              IF @Published=0 OR NOT EXISTS(
                SELECT 1 FROM sales.RestaurantDigitalMenuOrderWarehouses
                WHERE BusinessId=@BusinessId AND TenantId=@TenantId)
                THROW 51114,N'Publica el menú y configura el WhatsApp y la bodega de pedidos de la sede antes de recibir pedidos.',1;
            END;

            INSERT dbo.AuditLogs
              (AuditLogId,UserId,TenantId,BusinessId,Action,EntityType,
               EntityId,NewValues,Timestamp)
            VALUES(NEWID(),@UserId,@TenantId,@BusinessId,
                   N'RestaurantDigitalMenuSaved',N'RestaurantDigitalMenu',
                   CONVERT(nvarchar(100),@BusinessId),@Audit,@AuditTime);
            SELECT PublicCode,Title,Introduction,IsPublished,RowVersion,
                   AcceptPickupOrders,AcceptDeliveryOrders,CoverMediaRef,BusinessId
            FROM sales.RestaurantDigitalMenus
            WHERE BusinessId=@BusinessId AND TenantId=@TenantId;

            SELECT selected.ProductId,product.Name,
                   COALESCE(product.ProductCode,product.Sku,N''),
                   selected.PublicDescription,selected.OptionGroupsJson
            FROM sales.RestaurantDigitalMenuProducts selected
            JOIN dbo.Products product
              ON product.TenantId=selected.TenantId
             AND product.ProductId=selected.ProductId
            WHERE selected.BusinessId=@BusinessId
              AND selected.TenantId=@TenantId
            ORDER BY selected.SortOrder,selected.ProductId;

            SELECT BusinessId FROM @Sites;
            """ + ConfiguredOptionProductsSql, connection, transaction);
        var expected = DecodeVersion(request.RowVersion);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@UserId", userId);
        command.Parameters.AddWithValue("@Title", request.Title);
        command.Parameters.Add("@Introduction", SqlDbType.NVarChar, 500)
            .Value = (object?)request.Introduction ?? DBNull.Value;
        command.Parameters.Add("@CoverMediaRef", SqlDbType.NVarChar, 128)
            .Value = (object?)request.CoverMediaRef ?? DBNull.Value;
        command.Parameters.AddWithValue("@ClearCover", request.ClearCover);
        command.Parameters.AddWithValue("@Published", request.IsPublished);
        command.Parameters.Add("@AcceptPickup", SqlDbType.Bit).Value =
            (object?)request.AcceptPickupOrders ?? DBNull.Value;
        command.Parameters.Add("@AcceptDelivery", SqlDbType.Bit).Value =
            (object?)request.AcceptDeliveryOrders ?? DBNull.Value;
        command.Parameters.AddWithValue("@PublicCode",
            Convert.ToHexString(RandomNumberGenerator.GetBytes(16))
                .ToLowerInvariant());
        command.Parameters.Add("@ExpectedVersion", SqlDbType.Binary, 8)
            .Value = (object?)expected ?? DBNull.Value;
        var now = time.GetUtcNow();
        command.Parameters.AddWithValue("@Now", now);
        command.Parameters.AddWithValue("@AuditTime", now.UtcDateTime);
        command.Parameters.Add("@Audit", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(new { request.Title,
                request.IsPublished, request.AcceptPickupOrders, request.AcceptDeliveryOrders, request.CoverMediaRef, request.ClearCover });
        command.Parameters.Add("@ProductsJson", SqlDbType.NVarChar, -1).Value =
            request.Products is null ? DBNull.Value :
            JsonSerializer.Serialize(request.Products);
        command.Parameters.Add("@SitesJson", SqlDbType.NVarChar, -1).Value =
            request.SiteBusinessIds is null ? DBNull.Value : JsonSerializer.Serialize(request.SiteBusinessIds);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                throw new InvalidOperationException("El menú no pudo guardarse.");
            var result = ReadConfiguration(reader, []);
            result = await ReadConfiguredProductsAsync(reader, result, ct);
            await reader.DisposeAsync();
            await transaction.CommitAsync(ct);
            return result;
        }
        catch (SqlException error) when (error.Number is 51110 or 51112 or 51113 or 51114 or 51115)
        {
            throw new RestaurantAccountValidationException(error.Message);
        }
        catch (SqlException error) when (error.Number == 51111)
        {
            throw new RestaurantAccountConflictException(error.Message);
        }
        catch (SqlException error) when (error.Number == 51116)
        {
            throw new RestaurantAccountForbiddenException(error.Message);
        }
    }

    public async Task<RestaurantDigitalMenuView?> GetPublicAsync(
        string publicCode, CancellationToken ct, bool includeSites = false)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT menu.Title,menu.Introduction,
                   CAST(CASE WHEN ordering.BusinessId IS NOT NULL THEN menu.AcceptPickupOrders ELSE 0 END AS bit),
                   CAST(CASE WHEN ordering.BusinessId IS NOT NULL THEN menu.AcceptDeliveryOrders ELSE 0 END AS bit),
                   menu.ContentBusinessId,menu.CoverMediaRef,profile.PrimaryBusinessId,profile.LogoMediaRef
            FROM sales.RestaurantDigitalMenuSites menu
            JOIN dbo.Businesses business
              ON business.BusinessId=menu.BusinessId
             AND business.TenantId=menu.TenantId
             AND business.IsActive=1
             AND business.PointOfSaleMode=N'RestaurantBar'
            LEFT JOIN sales.RestaurantDigitalMenuOrderWarehouses ordering
              ON ordering.BusinessId=menu.BusinessId AND ordering.TenantId=menu.TenantId
            LEFT JOIN dbo.TenantLegalProfiles profile ON profile.TenantId=menu.TenantId
            WHERE menu.PublicCode=@Code AND menu.IsPublished=1;

            SELECT category.ProductCategoryId,category.Name,
                   COUNT(product.ProductId)
            FROM sales.RestaurantDigitalMenuSites menu
            JOIN dbo.ProductCategories category
              ON category.TenantId=menu.TenantId
             AND category.IsActive=1 AND category.IsBrowsable=1
            JOIN dbo.Products product
              ON product.TenantId=category.TenantId
             AND product.ProductCategoryId=category.ProductCategoryId
             AND product.IsActive=1 AND product.IsIngredient=0
            JOIN sales.RestaurantDigitalMenuProducts selected
              ON selected.TenantId=menu.TenantId
             AND selected.BusinessId=menu.ContentBusinessId
             AND selected.ProductId=product.ProductId
            WHERE menu.PublicCode=@Code AND menu.IsPublished=1
              AND EXISTS(SELECT 1 FROM dbo.ProductPrices price
                WHERE price.BusinessId=menu.BusinessId
                  AND price.ProductId=product.ProductId
                  AND price.IsActive=1 AND (price.Amount>0 OR product.IsGenericProduct=1)
                  AND price.ValidFrom<=SYSDATETIMEOFFSET()
                  AND (price.ValidUntil IS NULL OR
                       price.ValidUntil>SYSDATETIMEOFFSET()))
            GROUP BY category.ProductCategoryId,category.Name,
                     category.DisplayOrder
            ORDER BY category.DisplayOrder,category.Name;

            IF @IncludeSites=1
              SELECT sibling.PublicCode,site.Name,NULLIF(TRIM(site.Address),N'')
              FROM sales.RestaurantDigitalMenuSites requested
              JOIN sales.RestaurantDigitalMenuSites sibling
                ON sibling.TenantId=requested.TenantId
               AND sibling.ContentBusinessId=requested.ContentBusinessId AND sibling.IsPublished=1
              JOIN dbo.Businesses site
                ON site.BusinessId=sibling.BusinessId AND site.TenantId=sibling.TenantId
               AND site.IsActive=1 AND site.PointOfSaleMode=N'RestaurantBar'
              WHERE requested.PublicCode=@Code AND requested.IsPublished=1
              ORDER BY site.Name,site.BusinessId;
            """, connection);
        command.Parameters.AddWithValue("@Code", publicCode);
        command.Parameters.Add("@IncludeSites", SqlDbType.Bit).Value = includeSites;
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return await ReadMenuAsync(reader, ct, includeSites);
    }

    public async Task<RestaurantDigitalMenuProductPage?> GetPublicProductsAsync(
        string publicCode, Guid? categoryId, string? search, int page, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT menu.TenantId
            FROM sales.RestaurantDigitalMenuSites menu
            JOIN dbo.Businesses business
              ON business.BusinessId=menu.BusinessId
             AND business.TenantId=menu.TenantId
             AND business.IsActive=1
             AND business.PointOfSaleMode=N'RestaurantBar'
            WHERE menu.PublicCode=@Code AND menu.IsPublished=1
              AND (@CategoryId IS NULL OR EXISTS(
                SELECT 1 FROM dbo.ProductCategories category
                WHERE category.TenantId=menu.TenantId
                  AND category.ProductCategoryId=@CategoryId
                  AND category.IsActive=1 AND category.IsBrowsable=1));

            WITH page AS (
            SELECT product.ProductId,product.Name,
                   selected.PublicDescription,price.Amount,
                   price.CurrencyCode,
                   CAST(CASE WHEN product.IsGenericProduct=0 AND product.IsWeighable=0 THEN 1 ELSE 0 END AS bit) CanOrder,
                   selected.OptionGroupsJson,selected.SortOrder,menu.BusinessId,menu.ContentBusinessId,menu.TenantId,product.AllowsFractionalSale
            FROM sales.RestaurantDigitalMenuSites menu
            JOIN sales.RestaurantDigitalMenuProducts selected
              ON selected.TenantId=menu.TenantId
             AND selected.BusinessId=menu.ContentBusinessId
            JOIN dbo.Products product
              ON product.TenantId=menu.TenantId
             AND product.ProductId=selected.ProductId
             AND product.IsActive=1 AND product.IsIngredient=0
            JOIN dbo.ProductCategories category
              ON category.TenantId=product.TenantId
             AND category.ProductCategoryId=product.ProductCategoryId
             AND category.IsActive=1 AND category.IsBrowsable=1
            CROSS APPLY(
              SELECT TOP(1) Amount,CurrencyCode
              FROM dbo.ProductPrices price
              WHERE price.BusinessId=menu.BusinessId
                AND price.ProductId=product.ProductId
                AND price.IsActive=1 AND (price.Amount>0 OR product.IsGenericProduct=1)
                AND price.ValidFrom<=SYSDATETIMEOFFSET()
                AND (price.ValidUntil IS NULL OR
                     price.ValidUntil>SYSDATETIMEOFFSET())
              ORDER BY price.ValidFrom DESC,price.ProductPriceId
            ) price
            WHERE menu.PublicCode=@Code AND menu.IsPublished=1
              AND (@CategoryId IS NULL OR category.ProductCategoryId=@CategoryId)
              AND (@Search IS NULL OR CHARINDEX(@Search,
                CONCAT(product.Name,N' ',selected.PublicDescription) COLLATE Latin1_General_100_CI_AI)>0)
            ORDER BY selected.SortOrder,product.Name,product.ProductId
            OFFSET @Skip ROWS FETCH NEXT 25 ROWS ONLY
            )
            SELECT page.ProductId,page.Name,page.PublicDescription,page.Amount,page.CurrencyCode,image.MediaUrl,page.CanOrder,
                   CASE WHEN page.OptionGroupsJson IS NOT NULL THEN (
                     SELECT groupRow.GroupId,groupRow.Name,groupRow.Minimum,groupRow.Maximum,
                       JSON_QUERY((SELECT choice.ProductId,choice.Name,choicePrice.Amount ReferencePrice,choicePrice.CurrencyCode
                         FROM OPENJSON(groupRow.ProductIds) optionId
                         JOIN dbo.Products choice ON choice.ProductId=TRY_CONVERT(uniqueidentifier,optionId.[value]) AND choice.TenantId=page.TenantId
                           AND choice.IsActive=1 AND choice.IsIngredient=0 AND choice.IsGenericProduct=0 AND choice.IsWeighable=0
                         LEFT JOIN sales.RestaurantDigitalMenuProducts selected
                           ON selected.BusinessId=page.ContentBusinessId AND selected.TenantId=page.TenantId
                          AND selected.ProductId=choice.ProductId
                         CROSS APPLY(SELECT TOP(1) price.Amount,price.CurrencyCode FROM dbo.ProductPrices price
                           WHERE price.BusinessId=page.BusinessId AND price.ProductId=choice.ProductId
                             AND price.IsActive=1 AND price.ValidFrom<=SYSDATETIMEOFFSET()
                             AND (price.ValidUntil IS NULL OR price.ValidUntil>SYSDATETIMEOFFSET())
                           ORDER BY price.ValidFrom DESC,price.ProductPriceId) choicePrice
                         WHERE NOT EXISTS(SELECT 1 FROM OPENJSON(selected.OptionGroupsJson) WITH (Minimum int) nested WHERE nested.Minimum>0)
                           AND choicePrice.Amount>0
                         ORDER BY CONVERT(int,optionId.[key]) FOR JSON PATH)) [Options]
                     FROM OPENJSON(page.OptionGroupsJson) sourceGroup
                     CROSS APPLY OPENJSON(sourceGroup.[value]) WITH (
                       GroupId uniqueidentifier,Name nvarchar(80),Minimum int,Maximum int,ProductIds nvarchar(max) AS JSON) groupRow
                     ORDER BY CONVERT(int,sourceGroup.[key]) FOR JSON PATH) END,page.AllowsFractionalSale
            FROM page
            OUTER APPLY(
              SELECT TOP(1) MediaUrl
              FROM dbo.ProductImages image
              WHERE image.TenantId=page.TenantId
                AND image.ProductId=page.ProductId
                AND image.ProductOfferId IS NULL
                AND image.IsActive=1
              ORDER BY image.IsPrimary DESC,image.DisplayOrder,image.ProductImageId
            ) image
            ORDER BY page.SortOrder,page.Name,page.ProductId;
            """, connection);
        command.Parameters.AddWithValue("@Code", publicCode);
        command.Parameters.Add("@CategoryId", SqlDbType.UniqueIdentifier).Value = (object?)categoryId ?? DBNull.Value;
        command.Parameters.Add("@Search", SqlDbType.NVarChar, 120).Value = (object?)search ?? DBNull.Value;
        command.Parameters.AddWithValue("@Skip", (page - 1) * 24);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var tenantId = reader.GetGuid(0);
        await reader.NextResultAsync(ct);
        var items = new List<RestaurantDigitalMenuProduct>(25);
        while (await reader.ReadAsync(ct))
            items.Add(new(reader.GetGuid(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetDecimal(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<PublicRestaurantMenuOptionGroup[]>(reader.GetString(7)),
                reader.GetBoolean(8)));
        await reader.CloseAsync();
        return await ResolveProductPageAsync(tenantId, items, ct);
    }

    public async Task<RestaurantDigitalMenuView?> GetPreviewAsync(
        Guid tenantId, Guid businessId, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT COALESCE(menu.Title,business.Name),menu.Introduction,CAST(0 AS bit),CAST(0 AS bit),
                   COALESCE(menu.ContentBusinessId,business.BusinessId),menu.CoverMediaRef,profile.PrimaryBusinessId,profile.LogoMediaRef
            FROM dbo.Businesses business
            LEFT JOIN sales.RestaurantDigitalMenuSites menu
              ON menu.TenantId=business.TenantId
             AND menu.BusinessId=business.BusinessId
             AND menu.IsAssigned=1
            LEFT JOIN dbo.TenantLegalProfiles profile ON profile.TenantId=business.TenantId
            WHERE business.TenantId=@TenantId
              AND business.BusinessId=@BusinessId
              AND business.IsActive=1
              AND business.PointOfSaleMode=N'RestaurantBar';

            SELECT category.ProductCategoryId,category.Name,
                   COUNT(product.ProductId)
            FROM dbo.ProductCategories category
            JOIN dbo.Products product
              ON product.TenantId=category.TenantId
             AND product.ProductCategoryId=category.ProductCategoryId
             AND product.IsActive=1 AND product.IsIngredient=0
            JOIN sales.RestaurantDigitalMenuProducts selected
              ON selected.TenantId=@TenantId
             AND selected.ProductId=product.ProductId
            JOIN sales.RestaurantDigitalMenuSites menu ON menu.BusinessId=@BusinessId AND menu.TenantId=@TenantId
             AND menu.ContentBusinessId=selected.BusinessId AND menu.IsAssigned=1
            WHERE category.TenantId=@TenantId
              AND category.IsActive=1 AND category.IsBrowsable=1
              AND EXISTS(SELECT 1 FROM dbo.ProductPrices price
                WHERE price.BusinessId=@BusinessId
                  AND price.ProductId=product.ProductId
                  AND price.IsActive=1 AND (price.Amount>0 OR product.IsGenericProduct=1)
                  AND price.ValidFrom<=SYSDATETIMEOFFSET()
                  AND (price.ValidUntil IS NULL OR
                       price.ValidUntil>SYSDATETIMEOFFSET()))
            GROUP BY category.ProductCategoryId,category.Name,
                     category.DisplayOrder
            ORDER BY category.DisplayOrder,category.Name;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return await ReadMenuAsync(reader, ct);
    }

    private async Task<RestaurantDigitalMenuView> ReadMenuAsync(SqlDataReader reader, CancellationToken ct, bool includeSites = false)
    {
        var title = reader.GetString(0);
        var introduction = reader.IsDBNull(1) ? null : reader.GetString(1);
        var acceptsPickup = reader.GetBoolean(2);
        var acceptsDelivery = reader.GetBoolean(3);
        var businessId = reader.GetGuid(4);
        var coverRef = reader.IsDBNull(5) ? null : reader.GetString(5);
        var logoBusiness = reader.IsDBNull(6) ? (Guid?)null : reader.GetGuid(6);
        var logoRef = reader.IsDBNull(7) ? null : reader.GetString(7);
        await reader.NextResultAsync(ct);
        var categories = new List<RestaurantDigitalMenuCategory>();
        while (await reader.ReadAsync(ct))
            categories.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2)));
        List<RestaurantDigitalMenuSite>? sites = null;
        if (includeSites)
        {
            sites = [];
            await reader.NextResultAsync(ct);
            while (await reader.ReadAsync(ct))
                sites.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }
        await reader.DisposeAsync();

        if (logoBusiness == businessId && coverRef is not null && logoRef is not null)
        {
            var urls = await mediaUrls.ResolveBusinessBatchAsync(businessId, [coverRef, logoRef], ct);
            return new(title, introduction, categories, acceptsPickup, acceptsDelivery, urls[coverRef], urls[logoRef], sites);
        }
        var coverUrl = coverRef is null ? null : await mediaUrls.ResolveAsync(businessId, coverRef, ct);
        var logoUrl = logoBusiness is { } owner && logoRef is not null ? await mediaUrls.ResolveAsync(owner, logoRef, ct) : null;
        return new(title, introduction, categories, acceptsPickup, acceptsDelivery, coverUrl, logoUrl, sites);
    }

    public async Task<RestaurantDigitalMenuProductPage?> GetPreviewProductsAsync(
        Guid tenantId, Guid businessId, Guid? categoryId, string? search, int page,
        CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT business.BusinessId
            FROM dbo.Businesses business
            WHERE business.TenantId=@TenantId
              AND business.BusinessId=@BusinessId
              AND business.IsActive=1
              AND business.PointOfSaleMode=N'RestaurantBar'
              AND (@CategoryId IS NULL OR EXISTS(
                SELECT 1 FROM dbo.ProductCategories category
                WHERE category.TenantId=business.TenantId
                  AND category.ProductCategoryId=@CategoryId
                  AND category.IsActive=1 AND category.IsBrowsable=1));

            WITH page AS (
            SELECT product.ProductId,product.Name,selected.SortOrder,
                   selected.PublicDescription,price.Amount,
                   price.CurrencyCode
            FROM sales.RestaurantDigitalMenuSites menu
            JOIN sales.RestaurantDigitalMenuProducts selected ON selected.BusinessId=menu.ContentBusinessId
              AND selected.TenantId=menu.TenantId
            JOIN dbo.Products product
              ON product.TenantId=selected.TenantId
             AND product.ProductId=selected.ProductId
            JOIN dbo.ProductCategories category
              ON category.TenantId=product.TenantId
             AND category.ProductCategoryId=product.ProductCategoryId
             AND category.IsActive=1 AND category.IsBrowsable=1
            CROSS APPLY(
              SELECT TOP(1) Amount,CurrencyCode
              FROM dbo.ProductPrices price
              WHERE price.BusinessId=@BusinessId
                AND price.ProductId=product.ProductId
                AND price.IsActive=1 AND (price.Amount>0 OR product.IsGenericProduct=1)
                AND price.ValidFrom<=SYSDATETIMEOFFSET()
                AND (price.ValidUntil IS NULL OR
                     price.ValidUntil>SYSDATETIMEOFFSET())
              ORDER BY price.ValidFrom DESC,price.ProductPriceId
            ) price
            WHERE product.TenantId=@TenantId
              AND menu.BusinessId=@BusinessId AND menu.IsAssigned=1
              AND (@CategoryId IS NULL OR category.ProductCategoryId=@CategoryId)
              AND (@Search IS NULL OR CHARINDEX(@Search,
                CONCAT(product.Name,N' ',selected.PublicDescription) COLLATE Latin1_General_100_CI_AI)>0)
              AND product.IsActive=1 AND product.IsIngredient=0
            ORDER BY selected.SortOrder,product.Name,product.ProductId
            OFFSET @Skip ROWS FETCH NEXT 25 ROWS ONLY
            )
            SELECT page.ProductId,page.Name,page.PublicDescription,page.Amount,page.CurrencyCode,image.MediaUrl
            FROM page
            OUTER APPLY(
              SELECT TOP(1) MediaUrl
              FROM dbo.ProductImages image
              WHERE image.TenantId=@TenantId
                AND image.ProductId=page.ProductId
                AND image.ProductOfferId IS NULL
                AND image.IsActive=1
              ORDER BY image.IsPrimary DESC,image.DisplayOrder,image.ProductImageId
            ) image
            ORDER BY page.SortOrder,page.Name,page.ProductId;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.Add("@CategoryId", SqlDbType.UniqueIdentifier).Value = (object?)categoryId ?? DBNull.Value;
        command.Parameters.Add("@Search", SqlDbType.NVarChar, 120).Value = (object?)search ?? DBNull.Value;
        command.Parameters.AddWithValue("@Skip", (page - 1) * 24);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        await reader.NextResultAsync(ct);
        var items = new List<RestaurantDigitalMenuProduct>(25);
        while (await reader.ReadAsync(ct))
            items.Add(new(reader.GetGuid(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetDecimal(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        await reader.CloseAsync();
        return await ResolveProductPageAsync(tenantId, items, ct);
    }

    private async Task<RestaurantDigitalMenuProductPage> ResolveProductPageAsync(
        Guid tenantId, List<RestaurantDigitalMenuProduct> items, CancellationToken ct)
    {
        var hasMore = items.Count > 24;
        if (hasMore) items.RemoveAt(24);

        // Catalog uploads live in the tenant container, including products used by several sites.
        var references = items.Select(item => item.ImageUrl).OfType<string>()
            .Where(reference => !string.IsNullOrWhiteSpace(reference) && !reference.StartsWith('/') &&
                !Uri.TryCreate(reference, UriKind.Absolute, out _))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (references.Length == 0) return new(items, hasMore);

        var urls = await mediaUrls.ResolveTenantBatchAsync(tenantId, references, ct);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (item.ImageUrl is { } reference && urls.TryGetValue(reference, out var url))
                items[index] = item with { ImageUrl = url };
        }
        return new(items, hasMore);
    }

    private static async Task<IReadOnlyList<RestaurantDigitalMenuSelectedProduct>>
        ReadSelectedProductsAsync(SqlDataReader reader, CancellationToken ct)
    {
        var products = new List<RestaurantDigitalMenuSelectedProduct>();
        while (await reader.ReadAsync(ct))
            products.Add(new(reader.GetGuid(0), reader.GetString(1),
                reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<RestaurantMenuOptionGroup[]>(reader.GetString(4))));
        return products;
    }

    private static RestaurantDigitalMenuConfiguration ReadConfiguration(
        SqlDataReader reader,
        IReadOnlyList<RestaurantDigitalMenuSelectedProduct> products) =>
        new(reader.GetString(0),reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),reader.GetBoolean(3),
            Convert.ToBase64String((byte[])reader[4]), products,
              reader.GetBoolean(5), reader.GetBoolean(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetGuid(8));

    private static async Task<RestaurantDigitalMenuConfiguration> ReadConfiguredProductsAsync(
        SqlDataReader reader, RestaurantDigitalMenuConfiguration configuration, CancellationToken ct)
    {
        await reader.NextResultAsync(ct);
        var products = await ReadSelectedProductsAsync(reader, ct);
        var sites = new List<Guid>();
        await reader.NextResultAsync(ct);
        while (await reader.ReadAsync(ct)) sites.Add(reader.GetGuid(0));
        var options = new List<PublicRestaurantMenuOption>();
        await reader.NextResultAsync(ct);
        while (await reader.ReadAsync(ct)) options.Add(new(reader.GetGuid(0), reader.GetString(1)));
        return configuration with { Products = products, SiteBusinessIds = sites, OptionProducts = options };
    }

    private static byte[]? DecodeVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var bytes = Convert.FromBase64String(value);
            if (bytes.Length == 8) return bytes;
        }
        catch (FormatException) { }
        throw new RestaurantAccountValidationException(
            "La versión del menú no es válida.");
    }
}
