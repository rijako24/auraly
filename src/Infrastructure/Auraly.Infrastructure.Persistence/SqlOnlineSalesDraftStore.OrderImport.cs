using System.Data;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Money;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Sales;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlOnlineSalesDraftStore : IOnlineSalesOrderImportStore
{
    public async Task<OnlineSalesDraft> ImportOrderAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        ImportOnlineSalesOrderRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        const string operation = "ImportOrder";
        var payload = string.Join(
            "|",
            request.Lines.Select(line =>
                $"{line.ProductId:D}:{Invariant(line.Quantity)}:{Invariant(line.PublicUnitPrice)}:{Invariant(line.DiscountAmount)}:{Invariant(line.PublicLineTotal)}:{NormalizePriceSource(line.PriceSource)}:{Invariant(line.DocumentUnitCost)}:{line.IsGenericProductSnapshot}"
                + (line.SourceOrderItemId is { } itemId ? $":{itemId:D}" : string.Empty)));
        var requestHash = Hash(
            $"{operation}|{draftId:D}|{request.SourceOrderId:D}|{request.CustomerId:D}|{request.PartySiteId:D}|{request.ExpectedVersion}|{payload}");

        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction =
            (SqlTransaction)await connection.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken);
        var state = await LockDraftAsync(
            connection, transaction, user, draftId, cancellationToken);
        var replay = await ReplayAsync(
            connection, transaction, state.BusinessId, idempotencyKey,
            operation, requestHash, cancellationToken);
        if (replay is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return replay;
        }

        DemandActiveVersion(state, request.ExpectedVersion);
        var draftLineCount = await CountDraftLinesAsync(
            connection, transaction, draftId, cancellationToken);
        if (draftLineCount != 0)
            throw new OnlineSalesDraftValidationException(
                "Termina o reinicia la captura actual antes de recuperar un pedido.");

        if (state.SourceOrderId is not null)
            await ExecuteAsync(
                connection,
                transaction,
                "DELETE sales.InvoiceChargeDraftSelections WHERE DraftId=@DraftId;",
                [P("@DraftId", draftId)],
                cancellationToken);

        var (claimId, _) = await DemandOrderAsync(
            connection,
            transaction,
            user,
            state.BusinessId,
            request.SourceOrderId,
            state.WorkSessionId,
            request.OrderRecoveryClaimId,
            cancellationToken);
        if (request.CustomerId is not null)
        {
            await ReadCustomerAsync(
                connection,
                transaction,
                state.BusinessId,
                request.CustomerId.Value,
                request.PartySiteId,
                cancellationToken);
        }

        var importedLines = request.Lines.Select((line, index) =>
        {
            var unitPrice = Money(TaxExclusive(line.PublicUnitPrice, line.TaxRate));
            return new
            {
                LineId = ids.NewId(),
                line.ProductId,
                ProductCode = line.ProductCode ?? string.Empty,
                line.Description,
                line.UnitCode,
                line.TaxCode,
                line.TaxRate,
                line.Quantity,
                BaseUnitPrice = unitPrice,
                UnitPrice = unitPrice,
                PublicUnitPrice = Money(line.PublicUnitPrice),
                DiscountAmount = NormalizePriceSource(line.PriceSource) == "Promotion"
                    ? 0m
                    : Money(line.DiscountAmount),
                PromotionDiscountAmount = NormalizePriceSource(line.PriceSource) == "Promotion"
                    ? Money(line.DiscountAmount)
                    : 0m,
                PublicLineTotal = Money(line.PublicLineTotal),
                DocumentUnitCost = line.DocumentUnitCost,
                line.IsGenericProductSnapshot,
                line.SourceOrderItemId,
                CurrencyCode = request.Currency,
                PriceSource = NormalizePriceSource(line.PriceSource),
                Position = index + 1
            };
        }).ToArray();
        // A confirmed order already owns these quantities in the system
        // warehouse "Pedidos". Recovery imports the complete snapshot in one
        // statement and must not demand the same stock again from sales.
        await ExecuteAsync(connection, transaction, """
            INSERT dbo.SalesDraftLines(
              SalesDraftLineId,SalesDraftId,ProductId,ProductCode,Description,
              UnitCode,TaxCode,TaxRate,Quantity,BaseUnitPrice,UnitPrice,PublicUnitPrice,PublicLineTotal,DocumentUnitCost,
              CurrencyCode,PriceSource,IsGenericProductSnapshot,DiscountAmount,PromotionDiscountAmount,Position,SourceOrderItemId)
            SELECT input.LineId,@DraftId,input.ProductId,input.ProductCode,input.Description,
                   input.UnitCode,input.TaxCode,input.TaxRate,input.Quantity,input.BaseUnitPrice,
                   input.UnitPrice,input.PublicUnitPrice,input.PublicLineTotal,input.DocumentUnitCost,input.CurrencyCode,input.PriceSource,
                   input.IsGenericProductSnapshot,
                   input.DiscountAmount,input.PromotionDiscountAmount,input.Position,input.SourceOrderItemId
            FROM OPENJSON(@LinesJson) WITH(
              LineId uniqueidentifier '$.LineId',ProductId uniqueidentifier '$.ProductId',
              ProductCode nvarchar(64) '$.ProductCode',Description nvarchar(250) '$.Description',
              UnitCode nvarchar(24) '$.UnitCode',TaxCode nvarchar(16) '$.TaxCode',
              TaxRate decimal(9,4) '$.TaxRate',Quantity decimal(18,4) '$.Quantity',
              BaseUnitPrice decimal(18,2) '$.BaseUnitPrice',UnitPrice decimal(18,2) '$.UnitPrice',
              PublicUnitPrice decimal(18,2) '$.PublicUnitPrice',
              PublicLineTotal decimal(18,2) '$.PublicLineTotal',
              DocumentUnitCost decimal(19,6) '$.DocumentUnitCost',CurrencyCode nvarchar(3) '$.CurrencyCode',
              IsGenericProductSnapshot bit '$.IsGenericProductSnapshot',
              PriceSource nvarchar(64) '$.PriceSource',DiscountAmount decimal(18,2) '$.DiscountAmount',
              PromotionDiscountAmount decimal(18,2) '$.PromotionDiscountAmount',
              Position int '$.Position',SourceOrderItemId uniqueidentifier '$.SourceOrderItemId') input;
            """,
            [P("@DraftId", draftId), P("@LinesJson", System.Text.Json.JsonSerializer.Serialize(importedLines))],
            cancellationToken);

        await ExecuteAsync(connection, transaction, """
            UPDATE staleDraft
            SET Status=N'Deleted',SourceOrderId=NULL,DeletedAt=@Now,
                UpdatedAt=@Now,Version=Version+1
            FROM dbo.SalesDrafts staleDraft
            INNER JOIN dbo.WorkSessions staleSession
              ON staleSession.WorkSessionId=staleDraft.WorkSessionId
            WHERE staleDraft.SourceOrderId=@OrderId
              AND staleDraft.BusinessId=@BusinessId
              AND staleDraft.SalesDraftId<>@DraftId
              AND staleDraft.Status IN(N'Active',N'Temporary')
              AND (staleSession.Status<>N'Open' OR NOT EXISTS (
                  SELECT 1 FROM dbo.OrderClaims ownerClaim
                  WHERE ownerClaim.OrderId=@OrderId AND ownerClaim.ReleasedAt IS NULL
                    AND ownerClaim.WorkSessionId=staleDraft.WorkSessionId AND ownerClaim.UserId=staleDraft.UserId
                    AND (staleDraft.OrderRecoveryClaimId IS NULL OR ownerClaim.OrderClaimId=staleDraft.OrderRecoveryClaimId)));

            UPDATE draft
            SET CustomerId=@CustomerId,CustomerPartySiteId=@PartySiteId,SourceOrderId=@OrderId,
                OrderRecoveryClaimId=@ClaimId,
                SellerId=source.SellerId,Observation=source.Notes,SelectedPriceChannelId=NULL,
                Reference=@Reference,UpdatedAt=@Now
            FROM dbo.SalesDrafts draft
            JOIN dbo.Orders source ON source.OrderId=@OrderId AND source.BusinessId=draft.BusinessId
            WHERE draft.SalesDraftId=@DraftId AND draft.BusinessId=@BusinessId;
            """,
            [
                P("@CustomerId", request.CustomerId),
                P("@PartySiteId", request.PartySiteId),
                P("@OrderId", request.SourceOrderId), P("@BusinessId", state.BusinessId), P("@ClaimId", claimId),
                P("@Reference", request.OrderNumber.Trim()),
                P("@Now", time.GetUtcNow()),
                P("@DraftId", draftId)
            ],
            cancellationToken);
        var version = await AdvanceVersionAsync(
            connection,
            transaction,
            draftId,
            request.ExpectedVersion,
            cancellationToken);
        await SqlOrderStore.ReleaseOtherClaimsAsync(connection, transaction,
            state.BusinessId, state.WorkSessionId, user.UserId, request.SourceOrderId,
            time.GetUtcNow(), cancellationToken);
        await SaveReceiptAsync(
            connection,
            transaction,
            state.BusinessId,
            draftId,
            idempotencyKey,
            operation,
            requestHash,
            version,
            cancellationToken);
        var result = await ReadDraftAsync(
            connection, transaction, draftId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<int> CountDraftLinesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid draftId,
        CancellationToken ct)
    {
        await using var command = new SqlCommand(
            "SELECT COUNT(1) FROM dbo.SalesDraftLines WITH(UPDLOCK,HOLDLOCK) WHERE SalesDraftId=@DraftId;",
            connection,
            transaction);
        command.Parameters.Add(P("@DraftId", draftId));
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    }

    private static string NormalizePriceSource(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "Order" : value.Trim();

    private static decimal Money(decimal value) =>
        MonetaryRounding.RoundLineAmount(value);

    private static async Task<(Guid ClaimId, Guid CostCenterId)> DemandOrderAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        OnlineSalesUserIdentity user,
        Guid businessId,
        Guid orderId,
        Guid workSessionId,
        Guid? expectedClaimId,
        CancellationToken ct)
    {
        const string sql = $"""
            DECLARE @PreviousDraft uniqueidentifier;
            SELECT @PreviousDraft=SalesDraftId FROM dbo.SalesDrafts WITH(UPDLOCK,HOLDLOCK)
            WHERE SourceOrderId=@OrderId AND BusinessId=@BusinessId;
            SELECT orders.Status,orders.CustomerConfirmed,link.DocumentId,claim.OrderClaimId,orders.CostCenterId
            FROM dbo.Orders orders WITH(UPDLOCK,HOLDLOCK)
            LEFT JOIN dbo.OrderInvoiceLinks link ON link.OrderId=orders.OrderId
            {SqlOrderStore.OwnedRecoveryClaimJoin}
            WHERE orders.OrderId=@OrderId AND orders.BusinessId=@BusinessId;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddRange([
            P("@OrderId", orderId), P("@BusinessId", businessId), P("@SessionId", workSessionId),
            P("@UserId", user.UserId), P("@ClaimId", expectedClaimId)
        ]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new OnlineSalesDraftValidationException(
                "El pedido no pertenece a esta sede.");
        var status = reader.GetInt32(0);
        var canEditReview = status == 5 &&
            (user.Permissions.Contains(OrderPermissionCodes.Update) ||
             user.Permissions.Contains(OrderPermissionCodes.Review));
        if (reader.IsDBNull(3) || !reader.GetBoolean(1) ||
            (status is not (2 or 4) && !canEditReview) ||
            !reader.IsDBNull(2))
            throw new OrderRecoveryLostException();
        return (reader.GetGuid(3), ReadOrderCostCenter(reader, 4));
    }
}
