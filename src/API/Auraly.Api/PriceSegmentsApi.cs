using System.Text.Json;
using Auraly.Contracts.Pricing;
using Auraly.Application.Pricing;
using Auraly.Domain.Pricing;
using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.Infrastructure.Persistence;
using Auraly.Platform.Application.Identity.Interfaces;
using Microsoft.Data.SqlClient;

namespace Auraly.Api;

public static class PriceSegmentsApi
{
    public static IEndpointRouteBuilder MapPriceSegmentsApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/commerce/v1/pricing/segments")
            .RequireAuthorization("pricing.user");

        group.MapGet("/", ListAsync);
        group.MapPost("/", SaveAsync);
        group.MapGet("/{id:guid}/items", ItemsAsync);
        group.MapGet("/products/{productId:guid}/cost", ProductCostAsync);
        group.MapGet("/tier-options", TierOptionsAsync);
        group.MapGet("/products/{productId:guid}/tiers", ProductTiersAsync);
        group.MapGet("/{id:guid}/product-price-report", ProductPriceReportAsync);
        group.MapPut("/{id:guid}/items/{productId:guid}", SaveItemAsync);
        group.MapDelete("/{id:guid}/items/{productId:guid}", DeleteItemAsync);
        group.MapPut("/{id:guid}/settings", SaveChannelSettingsAsync);
        group.MapGet("/{id:guid}/exclusions", ExclusionsAsync);
        group.MapPost("/{id:guid}/exclusions", SaveExclusionAsync);
        group.MapDelete("/{id:guid}/exclusions/{exclusionId:guid}", DeleteExclusionAsync);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(
        HttpContext context, SqlServerConnectionFactory connections, CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains("pricing.segments.read")) return Results.Forbid();
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = Procedure("dbo.PriceSegmentsList", connection);
        command.Parameters.AddWithValue("@BusinessId", identity.BusinessId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var items = new List<PriceSegmentSummary>();
        while (await reader.ReadAsync(ct))
            items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.GetBoolean(3), reader.GetFieldValue<DateTimeOffset>(4),
                reader.GetInt32(5), reader.GetInt32(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetDecimal(8), reader.GetString(9),
                reader.GetString(10).Split(',').Select(Guid.Parse).ToArray(), (byte[])reader[11]));
        return Results.Ok(items);
    }

    private static async Task<IResult> SaveAsync(
        HttpContext context, SavePriceSegmentRequest request,
        SqlServerConnectionFactory connections,
        TimeProvider timeProvider,
        IExecutionAccessResolver access,
        IPosSynchronizationOutboxDispatcher synchronization,
        CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains("pricing.segments.manage")) return Results.Forbid();
        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120)
            return Results.Problem("El nombre es obligatorio.", statusCode: 400);
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var id = Guid.NewGuid();
        var code = $"CNL-{id:N}".ToUpperInvariant()[..12];
        var requestedItems = request.Items ?? [];
        if (requestedItems.Count > 500) return Results.Problem("Agrega hasta 500 escalas por operación.", statusCode: 400);
        var requestedExclusions = request.Exclusions ?? [];
        if (!TryNormalizeChannelStrategy(request.ChannelStrategy, out var strategy) ||
            !TryValidateChannelValue(strategy, request.ChannelValue, out var channelValue))
            return InvalidChannelSettings();
        var scope = await ResolveScopeAsync(connection, transaction, strategy!, identity.BusinessId, request.BusinessIds, ct);
        if (scope is null) return InvalidScope();
        var businessIds = scope.BusinessIds;
        if (!await access.HasPermissionForBusinessesAsync(
                identity.UserId, identity.TenantId, businessIds, "pricing.segments.manage", ct))
            return Results.Forbid();
        if (strategy == PriceChannelStrategies.TieredProductPrice &&
            requestedItems.Any(item => item.ProductId == Guid.Empty ||
                item.InputMode != PriceInputModes.Margin && item.Amount <= 0 ||
                item.MinimumQuantity <= 0))
            return Results.Problem("Cada producto necesita un precio y una cantidad mínima válidos.", statusCode: 400);
        var normalizedItems = strategy == PriceChannelStrategies.TieredProductPrice
            ? await SqlPriceSegmentCostStore.NormalizeTierItemsAsync(connection, transaction,
                scope.BusinessIds.Contains(identity.BusinessId) ? identity.BusinessId : scope.BusinessIds[0],
                requestedItems.Select(item => new PriceChannelTierInput(item.ProductId, item.Amount,
                    item.MinimumQuantity, item.TargetMarginPercent, item.AutoUpdatePrice,
                    item.InputMode)).ToArray(), timeProvider.GetUtcNow(), ct)
            : [];
        if (normalizedItems is null)
            return Results.Problem("El precio final debe cubrir el costo más impuestos; para actualizar por margen se requiere un costo positivo y un margen entre 0 % y menos de 100 %.", statusCode: 400);
        if (requestedExclusions.Any(exclusion =>
                !TryNormalizeExclusionScope(exclusion.ScopeType, out _) || exclusion.ScopeId == Guid.Empty)
            || requestedExclusions.GroupBy(exclusion =>
                    $"{exclusion.ScopeType.Trim().ToUpperInvariant()}:{exclusion.ScopeId:D}")
                .Any(group => group.Count() > 1))
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["exclusions"] = ["Cada exclusión debe tener un alcance válido y no puede repetirse."]
            });
        await using var command = Procedure("dbo.PriceSegmentCreate", connection, transaction);
        AddScopeParameters(command, scope);
        var savedVersion = AddVersionOutput(command);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@BusinessId", identity.BusinessId);
        command.Parameters.AddWithValue("@Code", code);
        command.Parameters.AddWithValue("@Name", name);
        command.Parameters.AddWithValue("@Strategy", (object?)strategy ?? DBNull.Value);
        command.Parameters.AddWithValue("@Value", (object?)channelValue ?? DBNull.Value);
        command.Parameters.AddWithValue("@ItemsJson", JsonSerializer.Serialize(
            normalizedItems));
        command.Parameters.AddWithValue("@ExclusionsJson", JsonSerializer.Serialize(requestedExclusions));
        try
        {
            await command.ExecuteNonQueryAsync(ct);
            await EnqueueAndCommitAsync(connection, transaction, businessIds, ct);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            await transaction.RollbackAsync(ct);
            return Results.Problem("Ya existe una condición igual para ese producto.", statusCode: 409);
        }
        catch (SqlException exception) when (exception.Number is 51004 or 51005)
        {
            await transaction.RollbackAsync(ct);
            return Results.Problem(exception.Message, statusCode: 400);
        }
        await synchronization.DispatchTenantPendingAsync(identity.TenantId, CancellationToken.None);
        return Results.Ok(new PriceSegmentSummary(id, code, name, true,
            DateTimeOffset.UtcNow, strategy == PriceChannelStrategies.TieredProductPrice ? requestedItems.Count : 0, 0,
            strategy!, channelValue, scope.Kind, businessIds, (byte[])savedVersion.Value));
    }

    private static async Task<IResult> ItemsAsync(
        HttpContext context, Guid id, SqlServerConnectionFactory connections,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains("pricing.segments.read")) return Results.Forbid();
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = Procedure("dbo.PriceSegmentItemsList", connection);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@BusinessId", identity.BusinessId);
        var rows = new List<(Guid ProductId, string ProductCode, string ProductName,
            decimal Amount, string CurrencyCode, decimal MinimumQuantity,
            decimal? TargetMarginPercent, bool AutoUpdatePrice)>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetGuid(0), reader.IsDBNull(1) ? "" : reader.GetString(1),
                    reader.GetString(2), reader.GetDecimal(3), reader.GetString(4),
                    reader.GetDecimal(5), reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                    reader.GetBoolean(7)));
        var costs = identity.Permissions.Contains(PricingPermissionCodes.ReadCostBasis)
            ? await SqlPriceSegmentCostStore.LoadAsync(connection, null, identity.BusinessId,
                rows.Select(row => row.ProductId).Distinct().ToArray(), timeProvider.GetUtcNow(), ct)
            : [];
        return Results.Ok(rows.Select(row =>
        {
            costs.TryGetValue(row.ProductId, out var basis);
            var margin = row.TargetMarginPercent ??
                (basis?.Amount is > 0 &&
                    row.Amount >= basis.Amount * (1 + basis.SalesTaxRate / 100)
                    ? PriceMargin.CalculateMarginPercentFromGross(basis.Amount,
                        row.Amount, basis.SalesTaxRate) : null);
            return new PriceSegmentItem(row.ProductId, row.ProductCode, row.ProductName,
                row.Amount, row.CurrencyCode, row.MinimumQuantity, margin,
                row.AutoUpdatePrice, basis?.Amount, basis?.SalesTaxRate ?? 0);
        }).ToArray());
    }

    private static async Task<IResult> ProductPriceReportAsync(
        HttpContext context, Guid id, PricingService service, CancellationToken ct)
    {
        try
        {
            return Results.Ok(await service.ChannelProductReportAsync(
                context.User.ToPricingIdentity(), id, ct));
        }
        catch (PricingNotFoundException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (PricingValidationException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (PricingForbiddenException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status403Forbidden);
        }
    }

    private static async Task<IResult> TierOptionsAsync(HttpContext context, string? search, int? skip,
        SqlServerConnectionFactory connections, CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains(PricingPermissionCodes.ManageSegments)) return Results.Forbid();
        if (skip is < 0 || search?.Length > 120) return Results.BadRequest();
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var cmd = new SqlCommand("""
            SELECT c.PriceChannelId,c.Name,COUNT(*) OVER() FROM dbo.EffectivePriceChannelBusinesses s
            JOIN dbo.PriceChannels c ON c.PriceChannelId=s.PriceChannelId
            WHERE s.BusinessId=@BusinessId AND s.TenantId=@TenantId AND c.Strategy=N'TieredProductPrice'
              AND c.IsActive=1 AND (@Search=N'' OR CHARINDEX(@Search,c.Name)>0)
            ORDER BY c.Name,c.PriceChannelId OFFSET @Skip ROWS FETCH NEXT 25 ROWS ONLY;
            """, connection);
        cmd.Parameters.AddWithValue("@TenantId",identity.TenantId);
        cmd.Parameters.AddWithValue("@BusinessId",identity.BusinessId);
        cmd.Parameters.AddWithValue("@Skip",skip ?? 0);
        cmd.Parameters.Add("@Search",System.Data.SqlDbType.NVarChar,120).Value=search?.Trim() ?? "";
        var rows = new List<object>();
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        var totalCount=0;
        while (await reader.ReadAsync(ct))
        {
            totalCount=reader.GetInt32(2);
            rows.Add(new { id=reader.GetGuid(0),name=reader.GetString(1) });
        }
        return Results.Ok(new {items=rows,page=(skip ?? 0)/25+1,totalCount,totalPages=(totalCount+24)/25});
    }

    private static async Task<IResult> ProductTiersAsync(HttpContext context, Guid productId,
        SqlServerConnectionFactory connections, TimeProvider timeProvider, CancellationToken ct)
    {
        var identity=context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains(PricingPermissionCodes.ManageSegments)) return Results.Forbid();
        var canReadCost=identity.Permissions.Contains(PricingPermissionCodes.ReadCostBasis);
        await using var connection=connections.Create();
        await connection.OpenAsync(ct);
        var summary = await SqlCatalogStore.ReadProductChannelTiersAsync(connection, null, identity.TenantId,
            identity.BusinessId, productId, canReadCost, timeProvider.GetUtcNow(), ct);
        return Results.Ok(summary);
    }

    private static async Task<IResult> ProductCostAsync(
        HttpContext context, Guid productId,
        SqlServerConnectionFactory connections, TimeProvider timeProvider, CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains(PricingPermissionCodes.ReadCostBasis) ||
            !identity.Permissions.Contains("pricing.segments.manage")) return Results.Forbid();
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        var costs = await SqlPriceSegmentCostStore.LoadAsync(connection, null, identity.BusinessId,
            [productId], timeProvider.GetUtcNow(), ct);
        return costs.TryGetValue(productId, out var cost)
            ? Results.Ok(new { costBasisAmount = cost.Amount,
                salesTaxRate = cost.SalesTaxRate,
                currentMarginPercent = cost.CurrentMarginPercent }) : Results.NotFound();
    }

    private static async Task<IResult> SaveItemAsync(
        HttpContext context, Guid id, Guid productId,
        SavePriceSegmentItemRequest request, SqlServerConnectionFactory connections,
        TimeProvider timeProvider,
        IExecutionAccessResolver access,
        IPosSynchronizationOutboxDispatcher synchronization,
        CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains("pricing.segments.manage")) return Results.Forbid();
        if (request.InputMode != PriceInputModes.Margin && request.Amount <= 0 ||
            request.MinimumQuantity <= 0)
            return Results.Problem("Precio y cantidad mínima deben ser mayores que cero.", statusCode: 400);
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var businessIds = await GetChannelBusinessIdsAsync(connection, id, identity.BusinessId, ct, transaction);
        if (businessIds.Length == 0) return Results.NotFound();
        if (!await access.HasPermissionForBusinessesAsync(identity.UserId, identity.TenantId,
                businessIds, "pricing.segments.manage", ct)) return Results.Forbid();
        var normalized = await SqlPriceSegmentCostStore.NormalizeTierItemsAsync(connection, transaction,
            identity.BusinessId, [new PriceChannelTierInput(productId, request.Amount,
                request.MinimumQuantity, request.TargetMarginPercent,
                request.AutoUpdatePrice, request.InputMode)], timeProvider.GetUtcNow(), ct);
        if (normalized is null)
            return Results.Problem("El precio final debe cubrir el costo más impuestos; para actualizar por margen se requiere un costo positivo y un margen entre 0 % y menos de 100 %.", statusCode: 400);
        await using var command = Procedure("dbo.PriceSegmentItemSave", connection, transaction);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@BusinessId", identity.BusinessId);
        command.Parameters.AddWithValue("@ProductId", productId);
        command.Parameters.AddWithValue("@MinimumQuantity", request.MinimumQuantity);
        command.Parameters.AddWithValue("@Amount", normalized[0].Amount);
        command.Parameters.AddWithValue("@TargetMarginPercent", (object?)normalized[0].TargetMarginPercent ?? DBNull.Value);
        command.Parameters.AddWithValue("@AutoUpdatePrice", normalized[0].AutoUpdatePrice);
        try { await command.ExecuteNonQueryAsync(ct); await EnqueueAndCommitAsync(connection, transaction, businessIds, ct); }
        catch (SqlException exception) when (exception.Number == 51004)
        { await transaction.RollbackAsync(ct); return Results.NotFound(); }
        await synchronization.DispatchTenantPendingAsync(identity.TenantId, CancellationToken.None);
        return Results.NoContent();
    }

    private static async Task<IResult> ExclusionsAsync(
        HttpContext context, Guid id, SqlServerConnectionFactory connections,
        CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains("pricing.segments.read")) return Results.Forbid();
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = Procedure("dbo.PriceChannelExclusionsList", connection);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@BusinessId", identity.BusinessId);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            var items = new List<PriceChannelExclusion>();
            while (await reader.ReadAsync(ct))
                items.Add(new(
                    reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2),
                    reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5)));
            return Results.Ok(items);
        }
        catch (SqlException exception) when (exception.Number == 51004)
        {
            return Results.NotFound();
        }
    }

    private static async Task<IResult> SaveExclusionAsync(
        HttpContext context, Guid id, SavePriceChannelExclusionRequest request,
        SqlServerConnectionFactory connections,
        IExecutionAccessResolver access,
        IPosSynchronizationOutboxDispatcher synchronization,
        CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains("pricing.segments.manage")) return Results.Forbid();
        if (!TryNormalizeExclusionScope(request.ScopeType, out var scopeType)
            || request.ScopeId == Guid.Empty)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["scope"] = ["Selecciona un alcance válido para la exclusión."]
            });
        var exclusionId = Guid.NewGuid();
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var businessIds = await GetChannelBusinessIdsAsync(connection, id, identity.BusinessId, ct, transaction);
        if (businessIds.Length == 0) return Results.NotFound();
        if (!await access.HasPermissionForBusinessesAsync(identity.UserId, identity.TenantId,
                businessIds, "pricing.segments.manage", ct)) return Results.Forbid();
        await using var command = Procedure("dbo.PriceChannelExclusionSave", connection, transaction);
        command.Parameters.AddWithValue("@ExclusionId", exclusionId);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@BusinessId", identity.BusinessId);
        command.Parameters.AddWithValue("@ScopeType", scopeType);
        command.Parameters.AddWithValue("@ScopeId", request.ScopeId);
        try
        {
            await command.ExecuteNonQueryAsync(ct);
            await EnqueueAndCommitAsync(connection, transaction, businessIds, ct);
            await synchronization.DispatchTenantPendingAsync(identity.TenantId, CancellationToken.None);
            return Results.Created($"/api/commerce/v1/pricing/segments/{id:D}/exclusions/{exclusionId:D}",
                new { exclusionId });
        }
        catch (SqlException exception) when (exception.Number == 51004)
        {
            return Results.NotFound();
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            return Results.Conflict(new { message = "Ese alcance ya está excluido del canal." });
        }
    }

    private static async Task<IResult> DeleteExclusionAsync(
        HttpContext context, Guid id, Guid exclusionId,
        SqlServerConnectionFactory connections,
        IExecutionAccessResolver access,
        IPosSynchronizationOutboxDispatcher synchronization,
        CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains("pricing.segments.manage")) return Results.Forbid();
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var businessIds = await GetChannelBusinessIdsAsync(connection, id, identity.BusinessId, ct, transaction);
        if (businessIds.Length == 0) return Results.NotFound();
        if (!await access.HasPermissionForBusinessesAsync(identity.UserId, identity.TenantId,
                businessIds, "pricing.segments.manage", ct)) return Results.Forbid();
        await using var command = Procedure("dbo.PriceChannelExclusionDelete", connection, transaction);
        command.Parameters.AddWithValue("@ExclusionId", exclusionId);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@BusinessId", identity.BusinessId);
        try
        {
            if (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) > 0)
            {
                await EnqueueAndCommitAsync(connection, transaction, businessIds, ct);
                await synchronization.DispatchTenantPendingAsync(identity.TenantId, CancellationToken.None);
            }
            else await transaction.CommitAsync(ct);
            return Results.NoContent();
        }
        catch (SqlException exception) when (exception.Number == 51004)
        {
            return Results.NotFound();
        }
    }

    private static async Task<IResult> SaveChannelSettingsAsync(
        HttpContext context, Guid id, SavePriceChannelSettingsRequest request,
        SqlServerConnectionFactory connections,
        TimeProvider timeProvider,
        IExecutionAccessResolver access,
        IPosSynchronizationOutboxDispatcher synchronization,
        CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains("pricing.segments.manage")) return Results.Forbid();
        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["El nombre es obligatorio y admite máximo 120 caracteres."] });
        if (!TryNormalizeChannelStrategy(request.ChannelStrategy, out var strategy) ||
            !TryValidateChannelValue(strategy, request.ChannelValue, out var value))
            return InvalidChannelSettings();
        var itemSync = request.ItemSync ?? [];
        if (itemSync.Count > 500 || itemSync.Any(item => item.ProductId == Guid.Empty || item.MinimumQuantity <= 0 || item.MinimumQuantity > 9999999999999.999999m ||
                decimal.Round(item.MinimumQuantity, 6) != item.MinimumQuantity) ||
            itemSync.GroupBy(item => (item.ProductId, item.MinimumQuantity)).Any(group => group.Count() > 1))
            return Results.Problem("La selección de sincronización no es válida; guarda como máximo 500 excepciones por vez.", statusCode: 400);
        var newItems = request.NewItems ?? [];
        if (newItems.Count > 500 || newItems.Any(item => item.ProductId == Guid.Empty || item.MinimumQuantity <= 0 ||
                item.MinimumQuantity > 9999999999999.999999m || decimal.Round(item.MinimumQuantity, 6) != item.MinimumQuantity) ||
            newItems.GroupBy(item => (item.ProductId, item.MinimumQuantity)).Any(group => group.Count() > 1))
            return Results.Problem("Agrega hasta 500 escalas con cantidades mayores que cero y sin repetir por producto.", statusCode: 400);
        var retiredItems = request.RetiredItems ?? [];
        if (retiredItems.Count > 500 || retiredItems.Any(item => item.ProductId == Guid.Empty || item.MinimumQuantity <= 0 ||
                item.MinimumQuantity > 9999999999999.999999m || decimal.Round(item.MinimumQuantity, 6) != item.MinimumQuantity) ||
            retiredItems.Distinct().Count() != retiredItems.Count)
            return Results.Problem("Selecciona hasta 500 escalas vigentes y sin repetir para editar o retirar.", statusCode: 400);
        var changesTiers = newItems.Count > 0 || retiredItems.Count > 0;
        if (changesTiers && strategy != PriceChannelStrategies.TieredProductPrice)
            return Results.Problem("Las escalas requieren el modo por producto y cantidad.", statusCode: 400);
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var oldBusinessIds = await GetChannelBusinessIdsAsync(connection, id, identity.BusinessId, ct, transaction);
        if (oldBusinessIds.Length == 0) return Results.NotFound();
        PriceChannelScope? scope = null;
        if (request.UpdateScope || request.BusinessIds is not null)
        {
            scope = await ResolveScopeAsync(connection, transaction, strategy!, identity.BusinessId, request.BusinessIds, ct);
            if (scope is null) return InvalidScope();
        }
        var businessIds = oldBusinessIds.Union(scope?.BusinessIds ?? []).ToArray();
        if (!await access.HasPermissionForBusinessesAsync(
                identity.UserId, identity.TenantId, businessIds, "pricing.segments.manage", ct))
            return Results.Forbid();
        var costBusinessId = scope is not null && !scope.BusinessIds.Contains(identity.BusinessId)
            ? scope.BusinessIds[0] : identity.BusinessId;
        var addedItems = await SqlPriceSegmentCostStore.NormalizeTierItemsAsync(connection, transaction, costBusinessId,
            newItems.Select(item => new PriceChannelTierInput(item.ProductId, item.Amount, item.MinimumQuantity,
                item.TargetMarginPercent, item.AutoUpdatePrice, item.InputMode)).ToArray(), timeProvider.GetUtcNow(), ct);
        if (addedItems is null)
            return Results.Problem("Verifica el producto, el costo más IVA y el margen de cada escala antes de guardar.", statusCode: 400);
        await using var command = Procedure("dbo.PriceChannelSettingsUpdate", connection, transaction);
        if (scope is not null) AddScopeParameters(command, scope);
        var savedVersion = AddVersionOutput(command);
        command.Parameters.AddWithValue("@BusinessId", identity.BusinessId);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@Name", name);
        command.Parameters.AddWithValue("@Strategy", strategy);
        command.Parameters.AddWithValue("@Value", (object?)value ?? DBNull.Value);
        if (request.Version is { Length: not 8 }) return Results.BadRequest();
        command.Parameters.Add("@ExpectedVersion", System.Data.SqlDbType.Binary, 8).Value = (object?)request.Version ?? DBNull.Value;
        command.Parameters.AddWithValue("@AutoUpdatePrice", (object?)request.AutoUpdatePrice ?? DBNull.Value);
        command.Parameters.Add("@ItemSyncJson", System.Data.SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(itemSync);
        int? productCount = null;
        try
        {
            if (changesTiers)
            {
                command.Parameters.Add("@NewItemsJson", System.Data.SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(addedItems);
                if (retiredItems.Count > 0)
                    command.Parameters.Add("@RetiredItemsJson", System.Data.SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(retiredItems);
                productCount = (int)(await command.ExecuteScalarAsync(ct))!;
            }
            else await command.ExecuteNonQueryAsync(ct);
            await EnqueueAndCommitAsync(connection, transaction, businessIds, ct);
        }
        catch (SqlException exception) when (exception.Number == 51004)
        {
            await transaction.RollbackAsync(ct);
            return Results.NotFound();
        }
        catch (SqlException exception) when (exception.Number == 51005)
        {
            await transaction.RollbackAsync(ct);
            return Results.Problem(exception.Message, statusCode: 400);
        }
        catch (SqlException exception) when (exception.Number == 51007)
        {
            await transaction.RollbackAsync(ct);
            return Results.Problem(exception.Message, statusCode: 409);
        }
        catch (SqlException exception) when (exception.Number is 51006 or 2601 or 2627)
        {
            await transaction.RollbackAsync(ct);
            return Results.Problem("El canal ya tiene un precio para una de las cantidades seleccionadas. Revisa sus escalas antes de guardar.", statusCode: 409);
        }
        await synchronization.DispatchTenantPendingAsync(identity.TenantId, CancellationToken.None);
        var visibleItems = identity.Permissions.Contains(PricingPermissionCodes.ReadCostBasis)
            ? addedItems
            : addedItems.Select(item => item with { CostBasisAmount = null, SalesTaxRate = 0 }).ToArray();
        return request.AutoUpdatePrice.HasValue || itemSync.Count > 0 || changesTiers || request.UpdateScope || request.Version is not null
            ? Results.Ok(new { autoUpdatePrice = request.AutoUpdatePrice, itemSync, addedItems = visibleItems, productCount, scopeKind=scope?.Kind, businessIds=scope?.BusinessIds, version=(byte[])savedVersion.Value })
            : Results.NoContent();
    }

    private static async Task<IResult> DeleteItemAsync(
        HttpContext context, Guid id, Guid productId, decimal? minimumQuantity,
        SqlServerConnectionFactory connections,
        IExecutionAccessResolver access,
        IPosSynchronizationOutboxDispatcher synchronization,
        CancellationToken ct)
    {
        var identity = context.User.ToPricingIdentity();
        if (!identity.Permissions.Contains("pricing.segments.manage")) return Results.Forbid();
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var businessIds = await GetChannelBusinessIdsAsync(connection, id, identity.BusinessId, ct, transaction);
        if (businessIds.Length == 0) return Results.NotFound();
        if (!await access.HasPermissionForBusinessesAsync(identity.UserId, identity.TenantId,
                businessIds, "pricing.segments.manage", ct)) return Results.Forbid();
        await using var command = Procedure("dbo.PriceSegmentItemDelete", connection, transaction);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@ProductId", productId);
        command.Parameters.AddWithValue("@BusinessId", identity.BusinessId);
        command.Parameters.AddWithValue("@MinimumQuantity", minimumQuantity ?? 1m);
        try
        {
            if (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) > 0)
            {
                await EnqueueAndCommitAsync(connection, transaction, businessIds, ct);
                await synchronization.DispatchTenantPendingAsync(identity.TenantId, CancellationToken.None);
            }
            else await transaction.CommitAsync(ct);
            return Results.NoContent();
        }
        catch (SqlException exception) when (exception.Number == 51004)
        {
            return Results.NotFound();
        }
    }

    private static async Task<Guid[]> GetChannelBusinessIdsAsync(
        SqlConnection connection, Guid channelId, Guid currentBusinessId, CancellationToken ct,
        SqlTransaction? transaction = null)
    {
        await using var command = Procedure("dbo.PriceChannelBusinessIdsList", connection, transaction);
        command.Parameters.AddWithValue("@Id", channelId);
        command.Parameters.AddWithValue("@BusinessId", currentBusinessId);
        var result = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetGuid(0));
        return result.ToArray();
    }

    private static IResult InvalidScope() => Results.Problem(
        "Selecciona sedes activas. Para precios por cantidad elige una sede con precios propios o el grupo completo de precios compartidos.",
        statusCode: 400);

    private static async Task<PriceChannelScope?> ResolveScopeAsync(
        SqlConnection connection, SqlTransaction transaction, string strategy, Guid currentBusinessId,
        IReadOnlyList<Guid>? selectedIds, CancellationToken ct)
    {
        await using var command = Procedure("dbo.PriceChannelDefaultBusinessesList", connection, transaction);
        command.Parameters.AddWithValue("@BusinessId", currentBusinessId);
        var sites = new List<PriceChannelSite>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) sites.Add(new(reader.GetGuid(0), reader.GetBoolean(1)));
        return PriceChannelScope.Resolve(strategy == PriceChannelStrategies.TieredProductPrice, currentBusinessId, sites, selectedIds);
    }

    private static SqlParameter AddVersionOutput(SqlCommand command)
    {
        var version = command.Parameters.Add("@SavedVersion", System.Data.SqlDbType.Binary, 8);
        version.Direction = System.Data.ParameterDirection.Output;
        return version;
    }

    private static void AddScopeParameters(SqlCommand command, PriceChannelScope scope)
    {
        command.Parameters.Add("@ScopeKind", System.Data.SqlDbType.VarChar, 12).Value = scope.Kind;
        command.Parameters.Add("@IndependentBusinessId", System.Data.SqlDbType.UniqueIdentifier).Value =
            (object?)scope.IndependentBusinessId ?? DBNull.Value;
        command.Parameters.Add("@SelectedBusinessIds", System.Data.SqlDbType.NVarChar, -1).Value =
            scope.Kind == "Selected" ? JsonSerializer.Serialize(scope.BusinessIds) : DBNull.Value;
    }

    private static async Task EnqueueAndCommitAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyCollection<Guid> businessIds, CancellationToken ct)
    {
        await using var command = Procedure("dbo.PosPricingConfigurationEnqueue", connection, transaction);
        command.Parameters.Add("@BusinessIdsJson", System.Data.SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(businessIds);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private static bool TryNormalizeChannelStrategy(string? strategy, out string normalized)
    {
        normalized = strategy?.Trim() ?? string.Empty;
        return PriceChannelStrategies.IsSupported(normalized);
    }

    private static bool TryNormalizeExclusionScope(string? scopeType, out string normalized)
    {
        normalized = scopeType?.Trim() switch
        {
            "Category" => "Category",
            "Brand" => "Brand",
            "Product" => "Product",
            _ => string.Empty
        };
        return normalized.Length > 0;
    }

    private static bool TryValidateChannelValue(
        string strategy,
        decimal? value,
        out decimal? normalized)
    {
        switch (strategy)
        {
            case PriceChannelStrategies.PercentageOverBasePrice when value is >= -100 and <= 1000:
            case PriceChannelStrategies.MarginOverLatestCost when value is >= 0 and < 100:
            case PriceChannelStrategies.FixedMarginOverAverageCost when value is >= 0 and < 100:
            case PriceChannelStrategies.ProductMarginAdjustment when value is >= -99.999999m and <= 99.999999m:
                normalized = value;
                return true;
            case PriceChannelStrategies.TieredProductPrice:
            case PriceChannelStrategies.SellAtAverageCost:
                normalized = null;
                return true;
            default:
                normalized = null;
                return false;
        }
    }

    private static IResult InvalidChannelSettings() => Results.ValidationProblem(
        new Dictionary<string, string[]>
        {
            ["channelStrategy"] = ["Selecciona un modo y un valor válidos para el canal."]
        });

    private static SqlCommand Procedure(string name, SqlConnection connection, SqlTransaction? transaction = null) =>
        new(name, connection, transaction) { CommandType = System.Data.CommandType.StoredProcedure };


}

public sealed record PriceSegmentSummary(Guid Id, string Code, string Name, bool IsActive, DateTimeOffset CreatedAt, int ProductCount, int CustomerCount, string Strategy, decimal? Value,
    string? ScopeKind = null, IReadOnlyList<Guid>? BusinessIds = null, byte[]? Version = null);
public sealed record PriceSegmentItem(Guid ProductId, string ProductCode, string ProductName, decimal Amount, string CurrencyCode, decimal MinimumQuantity, decimal? TargetMarginPercent, bool AutoUpdatePrice, decimal? CostBasisAmount, decimal SalesTaxRate);
public sealed record SavePriceSegmentRequest(string Name,
    string ChannelStrategy, decimal? ChannelValue, IReadOnlyList<CreatePriceSegmentItemRequest>? Items,
    IReadOnlyList<CreatePriceChannelExclusionRequest>? Exclusions = null, IReadOnlyList<Guid>? BusinessIds = null);
public sealed record CreatePriceSegmentItemRequest(Guid ProductId, decimal Amount, decimal MinimumQuantity,
    decimal? TargetMarginPercent = null, bool AutoUpdatePrice = false, string? InputMode = null);
public sealed record CreatePriceChannelExclusionRequest(string ScopeType, Guid ScopeId);
public sealed record SavePriceSegmentItemRequest(decimal Amount, decimal MinimumQuantity,
    decimal? TargetMarginPercent = null, bool AutoUpdatePrice = false, string? InputMode = null);
public sealed record SavePriceChannelSettingsRequest(string Name, string ChannelStrategy, decimal? ChannelValue,
    bool? AutoUpdatePrice = null, IReadOnlyList<PriceChannelItemSyncSelection>? ItemSync = null,
    IReadOnlyList<CreatePriceSegmentItemRequest>? NewItems = null,
    IReadOnlyList<PriceChannelTierKey>? RetiredItems = null, IReadOnlyList<Guid>? BusinessIds = null, bool UpdateScope = false, byte[]? Version = null);
public sealed record PriceChannelTierKey(Guid ProductId, decimal MinimumQuantity);
public sealed record PriceChannelExclusion(Guid ExclusionId, string ScopeType, Guid ScopeId,
    string ScopeName, int? CategoryDepth, string? ProductCode);
public sealed record SavePriceChannelExclusionRequest(string ScopeType, Guid ScopeId);

public sealed record PriceChannelItemSyncSelection(Guid ProductId, decimal MinimumQuantity,
    [property: System.Text.Json.Serialization.JsonRequired] bool AutoUpdatePrice);
