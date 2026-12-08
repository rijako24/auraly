using System.Data;
using Auraly.Application.Orders;
using Auraly.Contracts.Orders;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlOrderStore
{
    internal const string OwnedRecoveryClaimJoin = """
        LEFT JOIN dbo.OrderClaims claim WITH(UPDLOCK,HOLDLOCK) ON claim.OrderId=orders.OrderId
          AND claim.BusinessId=orders.BusinessId AND claim.WorkSessionId=@SessionId AND claim.UserId=@UserId
          AND claim.ReleasedAt IS NULL AND (@ClaimId IS NULL OR claim.OrderClaimId=@ClaimId)
        """;

    public async Task PrepareRecoveredOrderCheckoutAsync(OrderActor actor, Guid orderId,
        PrepareRecoveredOrderCheckoutRequest request, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using var command = new SqlCommand($"""
            DECLARE @Status int,@Confirmed bit,@OwnerClaim uniqueidentifier,@Document uniqueidentifier;
            SELECT @Status=orders.Status,@Confirmed=orders.CustomerConfirmed,
                   @OwnerClaim=claim.OrderClaimId,@Document=claim.CheckoutDocumentId
            FROM dbo.Orders orders WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.Businesses site ON site.BusinessId=orders.BusinessId AND site.TenantId=@TenantId
            JOIN dbo.WorkSessions sessionRow ON sessionRow.WorkSessionId=@SessionId AND sessionRow.BusinessId=orders.BusinessId
                 AND sessionRow.UserId=@UserId AND sessionRow.DeviceId=@DeviceId AND sessionRow.Status=N'Open'
            {OwnedRecoveryClaimJoin}
              AND claim.DeviceId=@DeviceId AND (claim.GuardedCheckout=0 OR @ClaimId IS NOT NULL)
            WHERE orders.OrderId=@OrderId AND orders.BusinessId=@BusinessId;
            IF @OwnerClaim IS NULL BEGIN SELECT 1; RETURN; END;

            IF @Status NOT IN(2,4) OR @Confirmed=0 OR
               EXISTS(SELECT 1 FROM dbo.OrderInvoiceLinks WHERE OrderId=@OrderId AND DocumentId<>@DocumentId) OR
               EXISTS(SELECT 1 FROM dbo.OnlineSalesCheckoutReceipts WHERE SourceOrderId=@OrderId
                      AND BusinessId=@BusinessId AND Status=N'Prepared') OR
               (@Document IS NOT NULL AND @Document<>@DocumentId)
            BEGIN SELECT 2; RETURN; END;

            IF @Document IS NULL
                UPDATE dbo.OrderClaims SET CheckoutDocumentId=@DocumentId WHERE OrderClaimId=@OwnerClaim;
            SELECT 0;
            """, connection, transaction);
        command.Parameters.AddRange([
            P("@OrderId", orderId), P("@BusinessId", actor.BusinessId), P("@TenantId", actor.TenantId),
            P("@DeviceId", actor.DeviceId), P("@UserId", actor.UserId), P("@SessionId", request.WorkSessionId),
            P("@ClaimId", request.ClaimId), P("@DocumentId", request.DocumentId)
        ]);
        switch (await command.ExecuteScalarAsync(ct))
        {
            case 0: break;
            case 1: throw new OrderRecoveryLostException();
            case 2: throw new OrderConflictException("El pedido ya está en emisión o no está disponible para facturar.");
            default: throw new InvalidOperationException("La preparación de la emisión no devolvió un resultado.");
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<ReleasedOccupiedOrder> ReleaseOccupiedOrderAsync(
        OrderActor actor, Guid orderId, ReleaseOccupiedOrderRequest request, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using var command = new SqlCommand("""
            DECLARE @DraftId uniqueidentifier,@DraftState nvarchar(24);
            SELECT @DraftId=SalesDraftId,@DraftState=Status
            FROM dbo.SalesDrafts WITH(UPDLOCK,HOLDLOCK)
            WHERE SourceOrderId=@OrderId AND BusinessId=@BusinessId;

            DECLARE @Status int;
            SELECT @Status=orders.Status
            FROM dbo.Orders orders WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.Businesses site ON site.BusinessId=orders.BusinessId AND site.TenantId=@TenantId
            WHERE orders.OrderId=@OrderId AND orders.BusinessId=@BusinessId;
            IF @Status IS NULL
            BEGIN SELECT 1; RETURN; END;

            IF EXISTS (SELECT 1 FROM dbo.AuditLogs WHERE CorrelationId=@AuditKey
                       AND TenantId=@TenantId AND BusinessId=@BusinessId AND EntityId=CONVERT(nvarchar(100),@OrderId))
            BEGIN SELECT 0; RETURN; END;

            DECLARE @Owner uniqueidentifier,@OwnerSession uniqueidentifier,@Device uniqueidentifier,
                    @Guarded bit,@PreparedDocument uniqueidentifier;
            SELECT @Owner=UserId,@OwnerSession=WorkSessionId,@Device=DeviceId,
                   @Guarded=GuardedCheckout,@PreparedDocument=CheckoutDocumentId
            FROM dbo.OrderClaims WITH(UPDLOCK,HOLDLOCK)
            WHERE OrderClaimId=@ClaimId AND BusinessId=@BusinessId AND OrderId=@OrderId AND ReleasedAt IS NULL;
            IF @Owner IS NULL
            BEGIN SELECT 2; RETURN; END;

            IF @Status NOT IN(2,4,5) OR @DraftState IN(N'Issuing',N'Consumed') OR @PreparedDocument IS NOT NULL OR
               EXISTS(SELECT 1 FROM dbo.OrderInvoiceLinks WHERE OrderId=@OrderId AND BusinessId=@BusinessId) OR
               EXISTS(SELECT 1 FROM dbo.OnlineSalesCheckoutReceipts
                      WHERE BusinessId=@BusinessId AND SourceOrderId=@OrderId AND Status=N'Prepared')
            BEGIN SELECT 3; RETURN; END;

            -- A legacy enrolled client can still emit locally without consulting the server.
            IF @Device IS NOT NULL AND @Guarded=0
            BEGIN SELECT 4; RETURN; END;

            UPDATE dbo.OrderClaims SET ReleasedAt=@Now WHERE OrderClaimId=@ClaimId;
            UPDATE dbo.SalesDrafts
            SET Status=N'Deleted',SourceOrderId=NULL,OrderRecoveryClaimId=@ClaimId,
                DeletedAt=@Now,UpdatedAt=@Now,Version=Version+1
            WHERE SalesDraftId=@DraftId AND UserId=@Owner AND WorkSessionId=@OwnerSession
              AND Status IN(N'Active',N'Temporary')
              AND (OrderRecoveryClaimId IS NULL OR OrderRecoveryClaimId=@ClaimId);

            INSERT dbo.AuditLogs (AuditLogId,UserId,TenantId,BusinessId,Action,EntityType,EntityId,
                NewValues,CorrelationId,Timestamp)
            VALUES(@AuditId,@ActorId,@TenantId,@BusinessId,N'Order.RecoveryReleased',N'Order',
                CONVERT(nvarchar(100),@OrderId),
                (SELECT @ClaimId AS claimId,@Owner AS previousOwner,@OwnerSession AS previousWorkSession,
                        @Note AS note FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
                @AuditKey,@Now);

            DECLARE @Cursor bigint;
            SELECT @Cursor=COALESCE(MAX(AvailableThroughCursor),0)+1
            FROM dbo.PosSynchronizationOutboxMessages WITH(UPDLOCK,HOLDLOCK)
            WHERE BusinessId=@BusinessId AND Stream=N'OrderClaims';
            INSERT dbo.PosSynchronizationOutboxMessages
                (NotificationId,BusinessId,Stream,AvailableThroughCursor,OccurredAt,EntityType,EntityId,ChangeKind,TargetDeviceId)
            VALUES(@NotificationId,@BusinessId,N'OrderClaims',@Cursor,@Now,N'OrderClaim',@ClaimId,N'Tombstone',@Device);
            SELECT 0;
            """, connection, transaction);
        command.Parameters.AddRange([
            P("@OrderId", orderId), P("@BusinessId", actor.BusinessId), P("@TenantId", actor.TenantId),
            P("@ClaimId", request.ClaimId), P("@ActorId", actor.UserId), P("@Note", request.Note),
            P("@Now", time.GetUtcNow()), P("@AuditId", ids.NewId()), P("@NotificationId", ids.NewId()),
            P("@AuditKey", $"order-recovery-release:{request.ClaimId:N}")
        ]);
        switch (await command.ExecuteScalarAsync(ct))
        {
            case 0: break;
            case 1: throw new OrderNotFoundException("El pedido no existe en esta sede.");
            case 2: throw new OrderConflictException("La recuperación cambió. Abre nuevamente el detalle.");
            case 3: throw new OrderConflictException("El pedido está en emisión o su estado ya cambió.");
            case 4: throw new OrderConflictException("La caja instalada debe liberar este pedido desde su propia sesión.");
            default: throw new InvalidOperationException("La liberación no devolvió un resultado.");
        }
        await transaction.CommitAsync(ct);
        await synchronization.DispatchPendingAsync(actor.TenantId, actor.BusinessId, CancellationToken.None);
        return new(orderId, request.ClaimId);
    }
}
