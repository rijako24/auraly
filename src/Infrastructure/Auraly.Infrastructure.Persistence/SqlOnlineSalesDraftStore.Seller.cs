using System.Data;
using Auraly.Application.Sales;
using Auraly.Contracts.Sales;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlOnlineSalesDraftStore
{
    public async Task<IReadOnlyList<RestaurantPriceChannelOption>> PriceChannelsAsync(
        OnlineSalesUserIdentity user, Guid draftId, string? search, int skip, int take, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT channel.PriceChannelId,channel.Name
            FROM dbo.SalesDrafts draft
            JOIN dbo.Businesses business ON business.BusinessId=draft.BusinessId
            JOIN dbo.EffectivePriceChannelBusinesses scope ON scope.BusinessId=draft.BusinessId AND scope.TenantId=@Tenant
            JOIN dbo.PriceChannels channel ON channel.PriceChannelId=scope.PriceChannelId AND channel.TenantId=@Tenant
            WHERE draft.SalesDraftId=@Draft AND draft.UserId=@User AND draft.BusinessId=@Business AND draft.Status=N'Active'
              AND business.TenantId=@Tenant AND business.PointOfSaleMode IN (N'Store',N'DirectSale')
              AND channel.IsActive=1
              AND (@Search IS NULL OR CHARINDEX(@Search,channel.Name)>0 OR CHARINDEX(@Search,channel.Code)>0)
            ORDER BY channel.Name,channel.PriceChannelId
            OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;
            """, connection);
        command.Parameters.AddRange([P("@Tenant",user.TenantId),P("@Draft",draftId),P("@User",user.UserId),
            P("@Business", user.SelectedBusinessId),P("@Search",search),P("@Skip",skip),P("@Take",take)]);
        var result = new List<RestaurantPriceChannelOption>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetGuid(0), reader.GetString(1)));
        return result;
    }

    public Task<OnlineSalesDraft> SelectPriceChannelAsync(OnlineSalesUserIdentity user, Guid draftId,
        SelectSalesPriceChannelRequest request, string idempotencyKey, CancellationToken ct) =>
        ChangeHeaderAsync(user, draftId, request.ExpectedVersion, idempotencyKey, "SelectPriceChannel",
            request.PriceChannelId?.ToString("D") ?? "Automatic", async (connection, transaction, state) =>
            {
                var updated = await ExecuteAsync(connection, transaction, """
                    UPDATE draft SET SelectedPriceChannelId=@Channel
                    FROM dbo.SalesDrafts draft
                    JOIN dbo.Businesses b ON b.BusinessId=draft.BusinessId AND b.TenantId=@Tenant
                    WHERE draft.SalesDraftId=@Draft AND b.PointOfSaleMode IN (N'DirectSale',N'Store')
                      AND (@Channel IS NULL OR EXISTS (
                          SELECT 1 FROM dbo.EffectivePriceChannelBusinesses scope
                          JOIN dbo.PriceChannels c ON c.PriceChannelId=scope.PriceChannelId AND c.TenantId=@Tenant
                          WHERE scope.BusinessId=b.BusinessId AND scope.TenantId=@Tenant
                            AND c.PriceChannelId=@Channel AND c.IsActive=1));
                    """, [P("@Draft",draftId),P("@Tenant",user.TenantId),P("@Channel",request.PriceChannelId)], ct);
                if (updated != 1)
                    throw new OnlineSalesDraftValidationException("El canal de precios no está disponible en esta sede.");
                await RepriceDraftAsync(connection, transaction, state with { SelectedPriceChannelId=request.PriceChannelId },
                    draftId, state.CustomerId, ct, resetManualPrices:true);
            }, ct);

    public Task<OnlineSalesDraft> SetObservationAsync(OnlineSalesUserIdentity user, Guid draftId,
        SetOrderObservationRequest request, string idempotencyKey, CancellationToken ct)
    {
        var note = string.IsNullOrWhiteSpace(request.Observation) ? null : request.Observation.Trim();
        return ChangeHeaderAsync(user, draftId, request.ExpectedVersion, idempotencyKey, "SetObservation", note,
            (connection, transaction, _) => ExecuteAsync(connection, transaction,
                "UPDATE dbo.SalesDrafts SET Observation=@Note WHERE SalesDraftId=@Draft;",
                [P("@Draft",draftId),P("@Note",note)], ct), ct);
    }

    public Task<OnlineSalesDraft> SelectSellerAsync(OnlineSalesUserIdentity user, Guid draftId,
        Guid? sellerId, long expectedVersion, string idempotencyKey, CancellationToken ct) =>
        ChangeHeaderAsync(user, draftId, expectedVersion, idempotencyKey, "SelectSeller",
            sellerId?.ToString("D") ?? "Automatic", async (connection, transaction, _) =>
            {
                var updated = await ExecuteAsync(connection, transaction, """
                    UPDATE dbo.SalesDrafts SET SellerId=@Seller WHERE SalesDraftId=@Draft
                      AND (@Seller IS NULL OR EXISTS(
                        SELECT 1 FROM dbo.CommerceSellers seller JOIN dbo.Parties party
                          ON party.PartyId=seller.PartyId AND party.TenantId=seller.TenantId
                        WHERE seller.SellerId=@Seller AND seller.TenantId=@Tenant AND seller.IsActive=1 AND party.IsActive=1));
                    """, [P("@Seller", sellerId), P("@Draft", draftId), P("@Tenant", user.TenantId)], ct);
                if (updated != 1)
                    throw new OnlineSalesDraftValidationException("El vendedor no está activo en esta empresa.");
            }, ct);

    private async Task<OnlineSalesDraft> ChangeHeaderAsync(OnlineSalesUserIdentity user, Guid draftId,
        long expectedVersion, string idempotencyKey, string operation, string? value,
        Func<SqlConnection, SqlTransaction, DraftState, Task> apply, CancellationToken ct)
    {
        var hash = Hash($"{operation}|{draftId:D}|{value}");
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var state = await LockDraftAsync(connection, transaction, user, draftId, ct);
        if (operation != "SelectSeller" && state.BusinessId != user.SelectedBusinessId)
            throw new OnlineSalesDraftForbiddenException("La venta no pertenece a la sede seleccionada.");
        var replay = await ReplayAsync(connection, transaction, state.BusinessId, idempotencyKey, operation, hash, ct);
        if (replay is not null)
        {
            await transaction.CommitAsync(ct);
            return replay;
        }
        DemandActiveVersion(state, expectedVersion);
        await apply(connection, transaction, state);
        var version = await AdvanceVersionAsync(connection, transaction, draftId, expectedVersion, ct);
        await SaveReceiptAsync(connection, transaction, state.BusinessId, draftId, idempotencyKey, operation, hash, version, ct);
        var result = await ReadDraftAsync(connection, transaction, draftId, ct);
        await transaction.CommitAsync(ct);
        return result;
    }
}
