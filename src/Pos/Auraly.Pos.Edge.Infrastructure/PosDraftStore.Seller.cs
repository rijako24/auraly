using Auraly.BuildingBlocks.Domain.Identifiers;
using Microsoft.Data.Sqlite;

namespace Auraly.Pos.Edge.Infrastructure;

public sealed partial class PosDraftStore
{
    public Task<PosDraft> SelectSellerAsync(PosDraftScope scope, DraftId draftId, Guid? sellerId,
        string? sellerName, CancellationToken ct = default) =>
        UpdateHeaderAsync(scope, draftId, draft => draft with { SellerId=sellerId, SellerName=sellerName }, ct);

    public Task<PosDraft> SetObservationAsync(PosDraftScope scope, DraftId draftId, string? observation, CancellationToken ct = default)
    {
        if (observation?.Length > 1000)
            throw new ArgumentException("La observación admite hasta 1000 caracteres.");
        return UpdateHeaderAsync(scope, draftId, draft => draft with { Observation=Normalize(observation) }, ct);
    }

    private async Task<PosDraft> UpdateHeaderAsync(PosDraftScope scope, DraftId draftId,
        Func<PosDraft, PosDraft> change, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction();
        var stored = (await ReadStoredDraftsAsync(connection, transaction, [draftId], ct)).SingleOrDefault()
            ?? throw new InvalidOperationException("La venta no existe en esta caja.");
        if (stored.Draft.Scope != scope) throw new UnauthorizedAccessException("La venta no pertenece a esta sesión.");
        await RequireActiveAsync(connection, transaction, draftId, ct);
        var updated = change(stored.Draft) with { UpdatedAt=_timeProvider.GetUtcNow() };
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE PosDrafts SET SellerId=@Seller,SellerName=@Name,Observation=@Note,UpdatedAt=@Now WHERE DraftId=@Draft;";
        command.Parameters.AddRange([P("@Seller",updated.SellerId),P("@Name",updated.SellerName),
            P("@Note",updated.Observation),P("@Now",updated.UpdatedAt),P("@Draft",draftId.Value)]);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return updated;
    }
}
