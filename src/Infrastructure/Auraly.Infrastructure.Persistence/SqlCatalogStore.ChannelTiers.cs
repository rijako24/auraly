using System.Text.Json;
using Auraly.Application.Catalog;
using Auraly.Contracts.Catalog;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlCatalogStore
{
    public static async Task<ProductChannelTierSummary> ReadProductChannelTiersAsync(SqlConnection connection,
        SqlTransaction? transaction, Guid tenantId, Guid businessId, Guid productId, bool includeCosts,
        DateTimeOffset asOf, CancellationToken ct)
    {
        decimal? cost = null;
        if (includeCosts)
        {
            var costs = await SqlPriceSegmentCostStore.LoadAsync(connection, transaction, businessId, [productId], asOf, ct);
            cost = costs.GetValueOrDefault(productId)?.Amount;
        }
        await using var command = new SqlCommand("""
            SELECT c.PriceChannelId,c.Name,i.PriceChannelItemId,i.RowVersion,
                   i.MinimumQuantity,i.Amount,i.TargetMarginPercent,i.AutoUpdatePrice
            FROM dbo.PriceChannelItems i
            JOIN dbo.PriceChannels c ON c.PriceChannelId=i.PriceChannelId AND c.IsActive=1 AND c.Strategy=N'TieredProductPrice'
            JOIN dbo.EffectivePriceChannelBusinesses s ON s.PriceChannelId=c.PriceChannelId
            WHERE i.ProductId=@ProductId AND i.IsActive=1 AND s.BusinessId=@BusinessId AND s.TenantId=@TenantId
            ORDER BY c.Name,c.PriceChannelId,i.MinimumQuantity;
            """, connection, transaction);
        command.Parameters.AddRange([P("@ProductId", productId), P("@BusinessId", businessId), P("@TenantId", tenantId)]);
        var rows = new List<SavedProductChannelTier>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), Convert.ToHexString((byte[])reader[3]),
                reader.GetDecimal(4), reader.GetDecimal(5), includeCosts && !reader.IsDBNull(6) ? reader.GetDecimal(6) : null,
                reader.GetBoolean(7)));
        }
        return new(cost, rows);
    }

    private static void ValidateChannelChanges(CatalogUserIdentity user, ProductChannelChanges changes)
    {
        if (!user.Permissions.Contains("pricing.segments.manage"))
            throw new CatalogForbiddenException("Necesitas permiso para administrar los canales de precios.");
        if (!user.Permissions.Contains(Auraly.Contracts.Pricing.PricingPermissionCodes.ReadCostBasis) &&
            changes.Rows?.Any(row => !row.Remove && row.InputMode == Auraly.Contracts.Pricing.PriceInputModes.Margin) == true)
            throw new CatalogForbiddenException("Necesitas permiso para consultar el costo y fijar el precio por margen.");
        if (changes.OperationId == Guid.Empty || changes.Rows is not { Count: > 0 and <= 500 } ||
            changes.Rows.Any(row => row.ChannelId == Guid.Empty ||
                (row.ChannelId is null) == string.IsNullOrWhiteSpace(row.NewChannelName) ||
                row.NewChannelName?.Trim().Length > 120 || row.Remove && row.OriginalItemId is null ||
                (row.OriginalItemId is null) != (row.OriginalVersion is null) ||
                row.OriginalVersion is { } version && (version.Length != 16 || !version.All(Uri.IsHexDigit))) ||
            changes.Rows.Where(row => row.OriginalItemId is not null).GroupBy(row => row.OriginalItemId).Any(group => group.Count()>1))
            throw new CatalogValidationException("Revisa las escalas agregadas o retiradas antes de guardar.");
    }

    private static async Task<ProductDetail?> ReadChannelSaveReceiptAsync(SqlConnection connection, SqlTransaction transaction,
        CatalogUserIdentity user, Guid operationId, byte[] hash, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("""
            SELECT UserId,RequestHash,ResultJson FROM catalog.ProductChannelSaveReceipts WITH(UPDLOCK,HOLDLOCK)
            WHERE BusinessId=@BusinessId AND OperationId=@OperationId;
            """,connection,transaction);
        cmd.Parameters.AddRange([P("@BusinessId",user.BusinessId),P("@OperationId",operationId)]);
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        if (reader.GetGuid(0)!=user.UserId || !hash.AsSpan().SequenceEqual((byte[])reader[1]))
            throw new CatalogConflictException("La operación ya fue usada para otro cambio.");
        var result = JsonSerializer.Deserialize<ProductDetail>(reader.GetString(2))
            ?? throw new InvalidOperationException("Falta el resultado del guardado del producto.");
        if (result.ChannelTiers is not { } tiers ||
            user.Permissions.Contains(Auraly.Contracts.Pricing.PricingPermissionCodes.ReadCostBasis))
            return result;
        return result with { ChannelTiers = new(null,
            tiers.Rows.Select(row => row with { TargetMarginPercent = null }).ToArray()) };
    }

    private static async Task SaveProductChannelTiersAsync(SqlConnection connection, SqlTransaction transaction,
        CatalogUserIdentity user, Guid productId, ProductChannelChanges changes, decimal? initialCost,
        DateTimeOffset now, CancellationToken ct)
    {
        var additions = changes.Rows.Where(row => !row.Remove).ToArray();
        var costs = await SqlPriceSegmentCostStore.LoadAsync(connection, transaction, user.BusinessId, [productId], now, ct);
        if (!costs.TryGetValue(productId,out var cost))
            throw new CatalogValidationException("El producto no está disponible para este canal.");
        if (cost.Amount == 0 && initialCost is > 0) costs[productId] = cost with { Amount=initialCost.Value };
        var normalized = SqlPriceSegmentCostStore.Normalize(additions.Select(row => new PriceChannelTierInput(productId,
            row.Amount,row.MinimumQuantity,row.TargetMarginPercent,row.AutoUpdatePrice,row.InputMode)).ToArray(),costs)
            ?? throw new CatalogValidationException("Revisa la cantidad, el precio, el margen y el costo vigente de las escalas.");
        var kept = additions.Select((row,index) => row with {
            Amount=normalized[index].Amount, TargetMarginPercent=normalized[index].TargetMarginPercent });
        await ExecuteAsync(connection,transaction,"EXEC dbo.ProductChannelTiersSave @TenantId,@BusinessId,@UserId,@ProductId,@Rows;",
            [P("@TenantId",user.TenantId),P("@BusinessId",user.BusinessId),P("@UserId",user.UserId),
             P("@ProductId",productId),P("@Rows",JsonSerializer.Serialize(kept.Concat(changes.Rows.Where(row => row.Remove))))],ct);
    }
}
