using System.Data;
using System.Security.Claims;
using System.Text.Json;
using Auraly.Application.Inventory;
using Auraly.BuildingBlocks.Domain.Money;
using Auraly.Contracts.Inventory;
using Auraly.Contracts.Orders;
using Auraly.Domain.Inventory;
using Auraly.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;

namespace Auraly.Api;

public static class SellerOrdersApi
{
    public sealed record SellerOrderLineInput(
        Guid ProductId,
        decimal Quantity,
        decimal? UnitPrice = null,
        decimal DiscountAmount = 0m,
        string? PriceSource = null,
        decimal? DocumentUnitCost = null,
        string? Description = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Guid? SourceOrderItemId = null);
    public sealed record UpdateSellerOrderRequest(Guid? CustomerId, Guid? PartySiteId, string? Notes, string IdempotencyKey, IReadOnlyCollection<SellerOrderLineInput> Lines,
        Guid? WorkSessionId = null, Guid? SellerId = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Guid? OrderRecoveryClaimId = null);
    public sealed record CreateSellerOrderRequest(Guid BusinessId, Guid WarehouseId, Guid CustomerId,
        Guid PartySiteId, Guid? RouteId, Guid? RouteStopId, bool CapturedOffline, string? Notes,
        string IdempotencyKey, IReadOnlyCollection<SellerOrderLineInput> Lines, Guid? SellerId = null,
        bool UseConfiguredOrderWarehouse = false);
    public sealed record SellerCatalogRequest(Guid BusinessId, Guid WarehouseId, Guid CustomerId,
        string? Search, int Skip = 0, int Take = 10);
    public sealed record SellerCatalogItem(Guid ProductId, string ProductCode, string? Reference, string Name, string UnitCode,
        decimal UnitPrice, string PriceSource, decimal QuantityOnHand, bool ManageStock, decimal DocumentUnitCost);
    public sealed record SellerCatalogPage(IReadOnlyList<SellerCatalogItem> Items, bool HasMore, int? NextOffset);
    public sealed record SellerOrderResult(Guid OrderId, string OrderNumber, string Status,
        decimal Total, bool RequiresReview, IReadOnlyList<string> Warnings);

    public static IEndpointRouteBuilder MapSellerOrdersApi(this IEndpointRouteBuilder endpoints)
    {
        var group=endpoints.MapGroup("/api/commerce/v1/seller-orders").RequireAuthorization();
        group.MapPost("/catalog", async (HttpContext context, SellerCatalogRequest request,
            SellerOrderWriter writer, CancellationToken token) =>
            await Execute(() => writer.CatalogAsync(Actor(context), request, token)));
        group.MapPost("", async (HttpContext context, CreateSellerOrderRequest request,
            SellerOrderWriter writer, CancellationToken token) =>
            await Execute(() => writer.CreateAsync(Actor(context), request, token)));
        group.MapPut("/{orderId:guid}", async (HttpContext context, Guid orderId, UpdateSellerOrderRequest request,
            SellerOrderWriter writer, CancellationToken token) =>
            await Execute(() => writer.UpdateReviewAsync(Actor(context), orderId, request, token)));
        return endpoints;
    }

    private static async Task<IResult> Execute<T>(Func<Task<T>> action)
    {
        try { return Results.Ok(await action()); }
        catch (SellerOrderForbiddenException error) { return Results.Problem(error.Message,statusCode:403); }
        catch (SellerOrderValidationException error) { return Results.Problem(error.Message,statusCode:400); }
        catch (SellerOrderConflictException error) { return Results.Problem(error.Message,statusCode:409); }
        catch (OrderRecoveryLostException error) { return Results.Problem(error.Message,statusCode:409,title:OrderRecoveryLostException.Code); }
        catch (SqlException error) when (error.Number is >= 51300 and <= 51304)
        { return Results.Problem(error.Message,statusCode:error.Number==51300?400:409); }
    }

    private static SellerOrderActor Actor(HttpContext context)
    {
        var principal = context.User;
        if (principal.HasClaim(claim => claim.Type == PosAuthenticationDefaults.DeviceIdClaim))
            return new SellerOrderActor(
                RequiredHeader(context, "X-Auraly-User-Id"),
                Required(principal, PosAuthenticationDefaults.TenantIdClaim),
                RequiredHeader(context, "X-Auraly-Business-Id"),
                new HashSet<string>(
                    ["orders.create", "orders.update", "orders.review"],
                    StringComparer.Ordinal));
        return new SellerOrderActor(
            Required(principal,ClaimTypes.NameIdentifier),Required(principal,"tenant_id"),Required(principal,"business_id"),
            principal.FindAll("permission").Select(value=>value.Value).ToHashSet(StringComparer.Ordinal));
    }
    private static Guid RequiredHeader(HttpContext context,string name)=>Guid.TryParse(context.Request.Headers[name],out var value)&&value!=Guid.Empty
        ?value:throw new SellerOrderForbiddenException($"El dispositivo no envió el encabezado requerido '{name}'.");
    private static Guid Required(ClaimsPrincipal principal,string type)=>Guid.TryParse(principal.FindFirstValue(type),out var value)
        ?value:throw new SellerOrderForbiddenException($"La identidad autenticada no contiene el dato requerido '{type}'.");
}

public sealed record SellerOrderActor(Guid UserId,Guid TenantId,Guid BusinessId,IReadOnlySet<string> Permissions);

public sealed class SellerOrderWriter(SqlServerConnectionFactory connections,SqlInventoryOperationStore inventory,
    ILogger<SellerOrderWriter> logger)
{
    public async Task<SellerOrdersApi.SellerOrderResult> UpdateReviewAsync(SellerOrderActor actor, Guid orderId,
        SellerOrdersApi.UpdateSellerOrderRequest request,CancellationToken token)
    {
        const string editRequired = "Para guardar un pedido recuperado necesitas el permiso Editar pedidos en esta sede.";
        var canFullyEdit = actor.Permissions.Contains(OrderPermissionCodes.Update);
        if (!canFullyEdit && !actor.Permissions.Contains(OrderPermissionCodes.Review))
            throw new SellerOrderForbiddenException(request.WorkSessionId.HasValue
                ? editRequired
                : "Se requiere permiso para editar pedidos o resolver su revisión.");
        if(orderId==Guid.Empty||request.CustomerId==Guid.Empty||(string.IsNullOrWhiteSpace(request.IdempotencyKey)||request.IdempotencyKey.Trim().Length>160)||request.Lines.Count is <1 or >500||request.Lines.Any(line=>line.ProductId==Guid.Empty||line.Quantity<=0||line.UnitPrice is null or <0||line.DiscountAmount<0||line.DocumentUnitCost<0||line.Description?.Length>250)||request.Notes?.Length>1000)
            throw new SellerOrderValidationException("El pedido requiere productos, cantidades y una clave de actualización válidos.");
        var timing=System.Diagnostics.Stopwatch.StartNew();
        await using var connection=connections.Create();
        await connection.OpenAsync(token);
        var openedAt=timing.ElapsedMilliseconds;
        await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable,token);
        var mutationKey=request.IdempotencyKey.Trim();
        var mutationHash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { OrderId=orderId, actor.UserId, Request=request with { IdempotencyKey=mutationKey } }))));
        string? replayJson;
        try { replayJson=await SellerOrderReviewPersistence.ReadMutationReceiptAsync(connection,transaction,
            actor.BusinessId,orderId,actor.UserId,mutationKey,mutationHash,token); }
        catch(InvalidOperationException error) { throw new SellerOrderConflictException(error.Message); }
        if(replayJson is not null)
        {
            var replay=JsonSerializer.Deserialize<SellerOrdersApi.SellerOrderResult>(replayJson)
                ?? throw new InvalidDataException("El resultado guardado del pedido no es válido.");
            await transaction.CommitAsync(token);
            return replay;
        }
        async Task<SellerOrdersApi.SellerOrderResult> CompleteAsync(SellerOrdersApi.SellerOrderResult result)
        {
            await SellerOrderReviewPersistence.SaveMutationReceiptAsync(connection,transaction,actor.BusinessId,
                orderId,actor.UserId,mutationKey,mutationHash,JsonSerializer.Serialize(result),token);
            await transaction.CommitAsync(token);
            return result;
        }
        if (request.WorkSessionId is Guid sessionId)
            await SellerOrderReviewPersistence.DemandRecoveryClaimAsync(connection, transaction, orderId,
                actor.TenantId, actor.BusinessId, actor.UserId, sessionId, request.OrderRecoveryClaimId, token);
        var editable=await SellerOrderReviewPersistence.FindEditableAsync(connection,transaction,orderId,actor.BusinessId,actor.UserId,request.WorkSessionId,token)
            ?? throw new SellerOrderConflictException("El pedido no existe, no te pertenece, ya fue facturado o no conserva su configuración de bodega.");
        var editableAt=timing.ElapsedMilliseconds;
        // A POS save must not become a review-only acknowledgement that discards edits.
        if (request.WorkSessionId.HasValue && !canFullyEdit && editable.Status != 5)
            throw new SellerOrderForbiddenException(editRequired);
        var isPublicRestaurantOrder = editable.IsPublicRestaurantOrder;
        if (isPublicRestaurantOrder && editable.Lines.Any(line => line.ReservedRecipeVersionId.HasValue))
            throw new SellerOrderConflictException("Este pedido tiene ingredientes reservados. Edita sus cantidades desde el detalle en Pedidos.");
        if (isPublicRestaurantOrder && (!request.WorkSessionId.HasValue || !request.OrderRecoveryClaimId.HasValue))
            throw new OrderRecoveryLostException();
        if(request.SellerId==Guid.Empty || !canFullyEdit && request.SellerId is not null && request.SellerId!=editable.SellerId)
            throw new SellerOrderForbiddenException("El permiso de revisión no permite cambiar el vendedor del pedido.");
        if(editable.Status is not (2 or 5) && !(isPublicRestaurantOrder && editable.Status == 4))
            throw new SellerOrderConflictException("Solo se puede editar un pedido disponible o en revisión que todavía no haya sido facturado.");
        var number=editable.Number;var customerId=request.CustomerId;var warehouseId=editable.WarehouseId;var ordersWarehouseId=editable.OrdersWarehouseId;
        var selectedPartySiteId=request.PartySiteId;
        if(selectedPartySiteId==Guid.Empty || customerId.HasValue != selectedPartySiteId.HasValue ||
            (!isPublicRestaurantOrder && !selectedPartySiteId.HasValue))
            throw new SellerOrderValidationException("Selecciona la sede del cliente para actualizar el pedido.");
        var requested=NormalizeOrderLines(request.Lines);
        var originalsById = editable.Lines.ToDictionary(line => line.OrderItemId);
        var submittedOriginals = requested.Where(line => line.SourceOrderItemId.HasValue).ToArray();
        if (isPublicRestaurantOrder && (submittedOriginals.Select(line => line.SourceOrderItemId).Distinct().Count() != submittedOriginals.Length ||
            submittedOriginals.Any(line => !originalsById.TryGetValue(line.SourceOrderItemId!.Value, out var original) || original.ProductId != line.ProductId)))
            throw new SellerOrderValidationException("Los renglones recuperados deben corresponder a los productos del pedido.");
        Dictionary<int,int> retainedPositions = isPublicRestaurantOrder ? submittedOriginals.ToDictionary(
            line => originalsById[line.SourceOrderItemId!.Value].Position, line => line.Position) : [];
        EditableSellerOrderLine? OriginalFor(NormalizedOrderLine input) => isPublicRestaurantOrder
            ? input.SourceOrderItemId is Guid id ? originalsById.GetValueOrDefault(id) : null
            : editable.Lines.SingleOrDefault(original => original.Position == input.Position);
        if(!canFullyEdit)
        {
            if(customerId!=editable.CustomerId||selectedPartySiteId!=editable.PartySiteId)
                throw new SellerOrderConflictException("El permiso de revisión no permite cambiar el cliente ni su sede.");
            if(editable.Status!=5)
            {
                var unchanged=requested.Length==editable.Lines.Count&&requested.All(input=>
                    OriginalFor(input) is { } original
                    && input.ProductId==original.ProductId && input.Quantity==original.Quantity);
                if(!unchanged)
                    throw new SellerOrderConflictException("El permiso de revisión solo permite resolver pedidos con faltantes de inventario.");
                var replayTotal=editable.Lines.Sum(line=>decimal.Round(line.Quantity*line.UnitPrice-line.DiscountAmount,2,MidpointRounding.AwayFromZero));
                return await CompleteAsync(new(orderId,editable.Number,"Confirmed",replayTotal,false,[]));
            }
            if(requested.Any(input=>editable.Lines.All(original=>original.Position!=input.Position||original.ProductId!=input.ProductId)))
                throw new SellerOrderConflictException("Durante la revisión no se pueden agregar productos nuevos.");
            foreach(var original in editable.Lines)
            {
                var submitted=requested.SingleOrDefault(input=>input.Position==original.Position);
                var hasShortage=(original.ManageStock||original.HasComposition)&&original.ReservedQuantity<original.Quantity;
                if(!hasShortage&&(submitted is null||submitted.Quantity!=original.Quantity))
                    throw new SellerOrderConflictException("Solo se pueden ajustar o eliminar los productos con existencia pendiente.");
                if(hasShortage&&submitted is not null&&submitted.Quantity>original.Quantity)
                    throw new SellerOrderConflictException("La revisión permite reducir la cantidad pendiente, no aumentarla.");
            }
        }
        var lines=new List<OrderLine>();var position=0;
        try
        {
            var metadataOnly=(editable.Status==2 || isPublicRestaurantOrder && editable.Status==4)
                && editable.Lines.All(original=>!original.ManageStock&&!original.ReservedRecipeVersionId.HasValue||original.ReservedQuantity==original.Quantity)
                && customerId==editable.CustomerId
                && selectedPartySiteId==editable.PartySiteId
                && requested.Length==editable.Lines.Count
                && requested.All(input=>OriginalFor(input) is { } original && input.Position == original.Position
                    && input.ProductId==original.ProductId
                    && input.Quantity==original.Quantity
                    && input.UnitPrice==original.UnitPrice
                    && input.DiscountAmount==original.DiscountAmount
                    && input.PriceSource==original.PriceSource
                    && (input.DocumentUnitCost??original.DocumentUnitCost)==original.DocumentUnitCost
                    && (string.IsNullOrWhiteSpace(input.Description)?original.Description:input.Description.Trim())==original.Description);
            if(metadataOnly)
            {
                await SellerOrderReviewPersistence.UpdateMetadataAsync(connection,transaction,orderId,actor.BusinessId,request.Notes,actor.UserId,request.WorkSessionId,token,request.SellerId);
                var metadataUpdatedAt=timing.ElapsedMilliseconds;
                var metadataTotal=editable.Lines.Sum(line=>decimal.Round(line.Quantity*line.UnitPrice-line.DiscountAmount,2,MidpointRounding.AwayFromZero));
                var metadataResult=await CompleteAsync(new(orderId,number,editable.Status==5?"InReview":"Confirmed",metadataTotal,editable.Status==5,editable.Status==5?["Requiere revisión de inventario."]:[]));
                var metadataCommittedAt=timing.ElapsedMilliseconds;
                logger.LogInformation(
                    "Seller order {OrderId} metadata updated in {ElapsedMs} ms (open {OpenMs}, editable {EditableMs}, update {UpdateMs}, commit {CommitMs}).",
                    orderId,timing.ElapsedMilliseconds,openedAt,editableAt-openedAt,metadataUpdatedAt-editableAt,metadataCommittedAt-metadataUpdatedAt);
                return metadataResult;
            }
            var context = customerId is Guid linkedCustomerId && selectedPartySiteId is Guid linkedSiteId
                ? await LoadContextAsync(connection, transaction, actor, actor.BusinessId, warehouseId, linkedCustomerId, linkedSiteId, token)
                : null;
            var contextAt=timing.ElapsedMilliseconds;
            if(context is not null && context.OrdersWarehouseId!=ordersWarehouseId)throw new SellerOrderConflictException("El cliente seleccionado no comparte la bodega de pedidos configurada para este pedido.");
            var factsInput=requested.Concat(editable.Lines
                .Where(original=>requested.All(input=>input.ProductId!=original.ProductId))
                .Select(original=>new NormalizedOrderLine(
                    DeterministicGuid($"seller-order-edit-original:{original.Position}:{original.ProductId:N}"),
                    original.Position,original.ProductId,original.Quantity,original.UnitPrice,
                    original.DiscountAmount,original.PriceSource,original.Description,
                    original.DocumentUnitCost)))
                .ToArray();
            var resolvedLines=await ResolveProductFactsAsync(connection,transaction,actor.BusinessId,warehouseId,customerId,factsInput,token,orderId);
            var factsAt=timing.ElapsedMilliseconds;
            foreach(var input in requested)
            {
                var line=resolvedLines[input.ProductId];
                var original=OriginalFor(input);
                var preserveCommercialValues=!canFullyEdit&&original is not null;
                var unitPrice=preserveCommercialValues?original!.UnitPrice:input.UnitPrice!.Value;
                var isGenericProduct=original?.IsGenericProductSnapshot??line.IsGenericProductSnapshot;
                var discountAmount=preserveCommercialValues?original!.DiscountAmount:input.DiscountAmount;
                if(!preserveCommercialValues && (original is null || original.ProductId != input.ProductId || unitPrice != original.UnitPrice))
                    unitPrice=MonetaryRounding.CeilingLineUnitPrice(unitPrice);
                var priceSource=preserveCommercialValues?original!.PriceSource:NormalizePriceSource(input.PriceSource);
                var gross=MonetaryRounding.RoundLineAmount(unitPrice*input.Quantity);
                if(discountAmount>gross)throw new SellerOrderValidationException($"El descuento de {line.Code} supera el valor bruto de la línea.");
                var documentUnitCost=preserveCommercialValues
                    ? original!.DocumentUnitCost
                    : input.DocumentUnitCost??original?.DocumentUnitCost??line.DocumentUnitCost;
                var description=preserveCommercialValues
                    ? original!.Description
                    : string.IsNullOrWhiteSpace(input.Description)?line.Name:input.Description.Trim();
                if(unitPrice<=0)
                    throw new SellerOrderValidationException(
                        $"{description}: define un precio de venta mayor que cero antes de guardar el pedido.");
                lines.Add(line with{Quantity=input.Quantity,UnitPrice=unitPrice,PriceSource=priceSource,DiscountAmount=discountAmount,Position=++position,DocumentUnitCost=documentUnitCost,Name=description,IsGenericProductSnapshot=isGenericProduct});
            }
            var previous = editable.Lines.Where(line=>line.ReservedQuantity>0 &&
                    (line.ReservedRecipeVersionId.HasValue || resolvedLines[line.ProductId].ManageStock))
                .Select(line=>resolvedLines[line.ProductId] with { Quantity = line.ReservedQuantity }).ToArray();
            var previousDemand=InventoryDemandResolver.Resolve(previous.SelectMany(line=>line.InventoryDemands(Guid.Empty, line.Quantity)));
            var allowsNegativeStock = isPublicRestaurantOrder ? editable.SourceAllowsNegativeStock : context!.SourceWarehouseAllowsNegativeStock;
            var allocations=AllocateOrderStock(requested,resolvedLines,previousDemand);
            var warnings=new List<string>();
            lines=lines.Select(line=>
            {
                return ApplyOrderStockAllocation(line,allocations[requested[line.Position-1].LineId],allowsNegativeStock,warnings);
            }).ToList();
            var review=warnings.Count>0;
            if (review && isPublicRestaurantOrder)
                throw new SellerOrderConflictException("El pedido conserva su reserva anterior. " + string.Join(" ", warnings));
            var total=lines.Sum(line=>line.LineTotal);
            var desiredReservations=GroupOrderTransfers(lines.Where(line=>line.ReservedQuantity>0));
            var previousReservations=GroupOrderTransfers(previous);
            var changedProducts=desiredReservations.Keys.Concat(previousReservations.Keys).Distinct().ToArray();
            var releases=changedProducts
                .Select(productId=>(Key:productId,Quantity:previousReservations.GetValueOrDefault(productId)-desiredReservations.GetValueOrDefault(productId)))
                .Where(line=>line.Quantity>0)
                .ToArray();
            var reservations=changedProducts
                .Select(productId=>(Key:productId,Quantity:desiredReservations.GetValueOrDefault(productId)-previousReservations.GetValueOrDefault(productId)))
                .Where(line=>line.Quantity>0)
                .ToArray();
            var identity=new InventoryUserIdentity(actor.UserId,actor.TenantId,actor.BusinessId,new HashSet<string>{InventoryPermissionCodes.DispatchTransfer,"inventory.system-warehouses.use"});
            var key=request.IdempotencyKey.Trim();
            if(releases.Length>0)await TransferAsync(identity,$"seller-order-edit-release:{orderId:N}:{key}",DeterministicGuid($"seller-order-edit-release:{orderId:N}:{key}"),ordersWarehouseId,warehouseId,$"Liberación de reserva del pedido {number}",releases,connection,transaction,token);
            if(reservations.Length>0)await TransferAsync(identity,$"seller-order-edit-reserve:{orderId:N}:{key}",DeterministicGuid($"seller-order-edit-reserve:{orderId:N}:{key}"),warehouseId,ordersWarehouseId,$"Nueva reserva del pedido {number}",reservations,connection,transaction,token);
            await SellerOrderReviewPersistence.ReplaceAsync(connection,transaction,orderId,actor.BusinessId,customerId,context?.PartySiteId,context?.Name,context?.Identification,context?.Email,context?.Phone,context?.Address,request.Notes,total,DeterministicGuid($"seller-order-edit:{orderId:N}:{key}"),
                review?5:isPublicRestaurantOrder?editable.Status:2,review?"StockReview":"InventoryTransferAccepted",review,
                lines.Select((line, index) =>
                {
                    var original = isPublicRestaurantOrder ? OriginalFor(requested[index]) : null;
                    int? parentPosition = original?.ParentPosition is int parent && retainedPositions.TryGetValue(parent, out var retained)
                        ? retained : null;
                    return new SellerOrderReplacementLine(line.ProductId,line.Code,line.Name,line.UnitCode,line.Quantity,
                        line.UnitPrice,line.DocumentUnitCost,line.DiscountAmount,line.LineTotal,line.TaxAmount,
                        line.SerializeReservation(),
                        line.IsGenericProductSnapshot,original?.OrderItemId,parentPosition);
                }).ToArray(),
                actor.UserId,request.WorkSessionId,token,request.SellerId);
            var replacedAt=timing.ElapsedMilliseconds;
            var result=await CompleteAsync(new(orderId,number,review?"InReview":"Confirmed",total,review,warnings));
            var committedAt=timing.ElapsedMilliseconds;
            logger.LogInformation(
                "Seller order {OrderId} updated in {ElapsedMs} ms (open {OpenMs}, editable {EditableMs}, context {ContextMs}, facts {FactsMs}, replace {ReplaceMs}, commit {CommitMs}).",
                orderId,timing.ElapsedMilliseconds,openedAt,editableAt-openedAt,contextAt-editableAt,factsAt-contextAt,replacedAt-factsAt,committedAt-replacedAt);
            return result;
        }
        catch(Exception error)
        {
            if(transaction.Connection is not null)await transaction.RollbackAsync(CancellationToken.None);
            throw new SellerOrderConflictException($"No fue posible editar el pedido: {error.Message}");
        }
    }

    private async Task TransferAsync(InventoryUserIdentity identity,string idempotencyKey,Guid transferId,Guid source,Guid destination,string notes,IReadOnlyList<(Guid ProductId,decimal Quantity)> values,SqlConnection connection,SqlTransaction transaction,CancellationToken token)
    {var transferLines=values.Select((line,index)=>new WarehouseTransferLineRequest(index+1,line.ProductId,line.Quantity)).ToArray();await inventory.ConfirmSystemTransferAtomicallyAsync(identity,idempotencyKey,new DispatchWarehouseTransferRequest(transferId,identity.BusinessId,source,destination,DateTimeOffset.UtcNow,"WAREHOUSE_TRANSFER",notes,transferLines),connection,transaction,token);}

    public async Task<SellerOrdersApi.SellerCatalogPage> CatalogAsync(SellerOrderActor actor,
        SellerOrdersApi.SellerCatalogRequest request,CancellationToken token)
    {
        Demand(actor,"orders.create");
        if(request.BusinessId!=actor.BusinessId||request.WarehouseId==Guid.Empty||request.CustomerId==Guid.Empty)
            throw new SellerOrderValidationException("Sede, bodega y cliente son obligatorios.");
        var take=Math.Clamp(request.Take,1,500);var search=request.Search?.Trim()??string.Empty;
        await using var connection=connections.Create();await connection.OpenAsync(token);
        await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,token);
        await using var command=Procedure("dbo.SellerOrderCatalogGet",connection,transaction);
        command.Parameters.AddRange([P("@TenantId",actor.TenantId),P("@BusinessId",request.BusinessId),P("@WarehouseId",request.WarehouseId),P("@CustomerId",request.CustomerId),
            P("@Search",search),P("@Contains",$"%{search}%"),P("@Prefix",$"{search}%"),P("@Skip",request.Skip),P("@Take",take+1)]);
        var candidates=new List<SellerCatalogCandidate>();
        await using var reader=await command.ExecuteReaderAsync(token);
        while(await reader.ReadAsync(token))candidates.Add(new(
            reader.GetGuid(0),reader.GetString(1),reader.IsDBNull(2)?null:reader.GetString(2),reader.GetString(3),reader.GetString(4),
            reader.GetDecimal(5),reader.GetBoolean(6),reader.GetDecimal(7)));
        await reader.DisposeAsync();
        var more=candidates.Count>take;
        if(more)candidates.RemoveAt(candidates.Count-1);
        var prices=await SqlOnlineSalesDraftStore.ResolveCommercePricesAsync(
            connection,transaction,request.BusinessId,request.WarehouseId,request.CustomerId,
            candidates.Select(value=>new CommercePriceRequest(
                value.ProductId.ToString("D"),value.ProductId,1m)).ToArray(),token,
            independentLines:true);
        await transaction.CommitAsync(token);
        var values=candidates.Select(value=>
        {
            var price=prices[value.ProductId.ToString("D")];
            return new SellerOrdersApi.SellerCatalogItem(
                value.ProductId,value.ProductCode,value.Reference,value.Name,value.UnitCode,price.UnitPrice,
                price.PriceSource,value.QuantityOnHand,value.ManageStock,value.DocumentUnitCost);
        }).ToList();
        return new(values,more,more?request.Skip+values.Count:null);
    }

    public async Task<SellerOrdersApi.SellerOrderResult> CreateAsync(SellerOrderActor actor,
        SellerOrdersApi.CreateSellerOrderRequest request,CancellationToken token)
    {
        Demand(actor,"orders.create");
        Validate(actor,request);
        var orderId=DeterministicGuid($"seller-order:{actor.BusinessId:N}:{request.IdempotencyKey.Trim()}");
        await using var connection=connections.Create();await connection.OpenAsync(token);
        await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable,token);
        try
        {
            var replay=await ReplayAsync(connection,transaction,actor.BusinessId,request.IdempotencyKey,token);
            if(replay is not null){await transaction.CommitAsync(token);return replay;}
            var context=await LoadContextAsync(connection,transaction,actor,request,token);
            if (request.UseConfiguredOrderWarehouse && !request.CapturedOffline && !context.IsConfiguredOrderWarehouse)
                throw new SellerOrderConflictException(
                    "La bodega de pedidos de la sede cambió o ya no está disponible. Vuelve a abrir Mis rutas.");
            var requested=NormalizeOrderLines(request.Lines);
            var lines=new List<OrderLine>();var warnings=new List<string>();var position=0;
            var resolvedLines=await ResolveProductFactsAsync(connection,transaction,request.BusinessId,request.WarehouseId,request.CustomerId,requested,token);
            var allocations=AllocateOrderStock(requested,resolvedLines,[]);
            var missingPrices=requested.Where(line=>line.UnitPrice is null).ToArray();
            var legacyPrices=missingPrices.Length==0
                ? new Dictionary<string,CommercePriceResolution>()
                : await SqlOnlineSalesDraftStore.ResolveCommercePricesAsync(
                    connection,transaction,request.BusinessId,request.WarehouseId,request.CustomerId,
                    missingPrices.Select(input=>new CommercePriceRequest(
                        input.LineId.ToString("D"),input.ProductId,input.Quantity)).ToArray(),token,
                    independentLines:true);
            foreach(var input in requested)
            {
                var line=resolvedLines[input.ProductId];
                var legacyPrice=input.UnitPrice is null
                    ? legacyPrices[input.LineId.ToString("D")]
                    : null;
                var unitPrice=input.UnitPrice??legacyPrice!.UnitPrice;
                var discountAmount=input.DiscountAmount;
                unitPrice=MonetaryRounding.CeilingLineUnitPrice(unitPrice);
                var priceSource=input.UnitPrice is null
                    ? legacyPrice!.PriceSource
                    : NormalizePriceSource(input.PriceSource);
                var gross=MonetaryRounding.RoundLineAmount(unitPrice*input.Quantity);
                if(discountAmount>gross)
                    throw new SellerOrderValidationException($"El descuento de {line.Code} supera el valor bruto de la línea.");
                if(input.UnitPrice is null)
                    warnings.Add($"{line.Code}: el cliente anterior no envió el precio capturado; revisa el valor antes de confirmar.");
                var priced = line with { Quantity=input.Quantity,UnitPrice=unitPrice,PriceSource=priceSource,DiscountAmount=discountAmount,Position=++position,
                    Name=string.IsNullOrWhiteSpace(input.Description)?line.Name:input.Description.Trim(),DocumentUnitCost=input.DocumentUnitCost??line.DocumentUnitCost };
                lines.Add(ApplyOrderStockAllocation(priced,allocations[input.LineId],context.SourceWarehouseAllowsNegativeStock,warnings));
            }
            var review=warnings.Count>0;
            var total=lines.Sum(line=>line.LineTotal);
            var reservationTransferId=DeterministicGuid($"seller-order-transfer:{orderId:N}");
            var stockLines=GroupOrderTransfers(lines.Where(line=>line.ReservedQuantity>0)).OrderBy(stock=>stock.Key)
                .Select((stock,index)=>new WarehouseTransferLineRequest(index+1,stock.Key,stock.Value)).ToArray();
            var confirmedExternalStatus=stockLines.Length>0?"InventoryTransferProcessed":"Confirmed";
            var persistedLines=lines.Select(line=>new{productId=line.ProductId,code=line.Code,name=line.Name,unitCode=line.UnitCode,
                quantity=line.Quantity,unitPrice=line.UnitPrice,documentUnitCost=line.DocumentUnitCost,isGenericProductSnapshot=line.IsGenericProductSnapshot,
                discountAmount=line.DiscountAmount,taxAmount=line.TaxAmount,lineTotal=line.LineTotal,rawPayloadJson=line.SerializeReservation()});
            if(stockLines.Length>0)
            {
                var identity=new InventoryUserIdentity(actor.UserId,actor.TenantId,actor.BusinessId,new HashSet<string>{InventoryPermissionCodes.DispatchTransfer,"inventory.system-warehouses.use"});
                await inventory.ConfirmSystemTransferAtomicallyAsync(identity,$"seller-order-reservation:{orderId:N}",new DispatchWarehouseTransferRequest(
                    reservationTransferId,request.BusinessId,request.WarehouseId,context.OrdersWarehouseId,
                    DateTimeOffset.UtcNow,"WAREHOUSE_TRANSFER",$"Reserva del pedido {orderId:D}",stockLines),connection,transaction,token);
            }
            string number;
            try
            {
                number = (await SqlOperationalDocumentAllocator.AllocateOrderNumberAsync(connection, transaction,
                    actor.TenantId, actor.BusinessId, DateTimeOffset.UtcNow, token)).FullNumber;
            }
            catch (SqlException error) when (error.Number is 51730 or 51731)
            {
                throw new SellerOrderConflictException(error.Message);
            }
            await using(var insert=Procedure("dbo.SellerOrderCreate",connection,transaction))
            {insert.Parameters.AddRange([P("@OrderId",orderId),P("@BusinessId",request.BusinessId),P("@CustomerId",request.CustomerId),P("@WarehouseId",request.WarehouseId),P("@OrdersWarehouseId",context.OrdersWarehouseId),P("@ReservationTransferId",reservationTransferId),P("@RouteId",request.RouteId),P("@RouteStopId",request.RouteStopId),P("@PartySiteId",context.PartySiteId),P("@CapturedByUserId",actor.UserId),P("@RequestedSellerId",request.SellerId),P("@CapturedOffline",request.CapturedOffline),P("@RequiresStockReview",review),P("@Status",review?5:2),P("@CustomerName",context.Name),P("@Email",context.Email),P("@Phone",context.Phone),P("@Identification",context.Identification),P("@Address",context.Address),P("@Notes",request.Notes),Money("@Total",total),P("@Number",number),P("@ExternalStatus",review?"StockReview":confirmedExternalStatus),P("@IdempotencyKey",request.IdempotencyKey.Trim()),P("@LinesJson",JsonSerializer.Serialize(persistedLines))]);await insert.ExecuteNonQueryAsync(token);}
            if(review)
            {
                await transaction.CommitAsync(token);
                return new(orderId,number,"InReview",total,true,warnings);
            }

            await transaction.CommitAsync(token);
            return new(orderId,number,"Confirmed",total,false,[]);
        }
        catch{if(transaction.Connection is not null)await transaction.RollbackAsync(token);throw;}
    }

    private static async Task<SellerOrdersApi.SellerOrderResult?> ReplayAsync(SqlConnection connection,SqlTransaction transaction,Guid businessId,string key,CancellationToken token)
    {
        var replay = await SqlOrderStore.ReadSellerCaptureReplayAsync(connection, transaction, businessId, key, token);
        if (replay is not { } saved) return null;
        var review = saved.Status == 5;
        return new(saved.OrderId, saved.OrderNumber, review ? "InReview" : "Confirmed",
            saved.Total, review, review ? [saved.ExternalStatus ?? "Requiere revisión."] : []);
    }

    private static Task<CustomerContext> LoadContextAsync(SqlConnection connection,SqlTransaction transaction,SellerOrderActor actor,SellerOrdersApi.CreateSellerOrderRequest request,CancellationToken token)
        =>LoadContextAsync(connection,transaction,actor,request.BusinessId,request.WarehouseId,request.CustomerId,request.PartySiteId,token);
    private static async Task<CustomerContext> LoadContextAsync(SqlConnection connection,SqlTransaction transaction,SellerOrderActor actor,Guid businessId,Guid warehouseId,Guid customerId,Guid partySiteId,CancellationToken token)
    {
        await using var command = Procedure("dbo.SellerOrderContextGet", connection, transaction);
        command.Parameters.AddRange([
            P("@SiteId",partySiteId), P("@BusinessId",businessId), P("@TenantId",actor.TenantId),
            P("@CustomerId",customerId), P("@WarehouseId",warehouseId)
        ]);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new SellerOrderValidationException("El cliente, su sede o la bodega de pedidos no están disponibles.");
        return new(reader.GetString(0),reader.IsDBNull(1)?null:reader.GetString(1),
            reader.IsDBNull(2)?null:reader.GetString(2),reader.IsDBNull(3)?null:reader.GetString(3),
            reader.GetString(4),reader.GetGuid(5),reader.GetGuid(6),reader.GetBoolean(7),reader.GetBoolean(8));
    }

    private static async Task<IReadOnlyDictionary<Guid,OrderLine>> ResolveProductFactsAsync(
        SqlConnection connection,SqlTransaction transaction,Guid businessId,Guid warehouseId,
        Guid? customerId,IReadOnlyCollection<NormalizedOrderLine> inputs,
        CancellationToken token,Guid? orderId = null)
    {
        var lines=new Dictionary<Guid,OrderLine>();
        var inputByProductId=inputs.GroupBy(input=>input.ProductId)
            .ToDictionary(group=>group.Key,group=>group.First());
        await using(var command=Procedure("dbo.SellerOrderProductResolve",connection,transaction))
        {
            command.Parameters.AddRange([
                P("@BusinessId",businessId),P("@WarehouseId",warehouseId),P("@CustomerId",customerId),
                P("@OrderId",orderId),
                P("@LinesJson",JsonSerializer.Serialize(inputs.GroupBy(input=>input.ProductId).Select(group=>new{productId=group.Key,quantity=group.Sum(input=>input.Quantity)}))) ]);
            await using var reader=await command.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
            {
                var productId=reader.GetGuid(0);
                var input=inputByProductId[productId];
                if (!lines.TryGetValue(productId, out var line))
                {
                    line = new OrderLine(
                        productId,reader.GetString(1),string.IsNullOrWhiteSpace(input.Description)?reader.GetString(2):input.Description.Trim(),reader.GetString(3),input.Quantity,0,
                        "Captured",reader.GetDecimal(4),reader.GetBoolean(5),reader.GetDecimal(6),0,
                        reader.GetDecimal(9),0m,reader.GetGuid(7),reader.GetDecimal(8),reader.GetString(10),false,reader.GetBoolean(11),
                        reader.IsDBNull(12) ? null : reader.GetGuid(12), []);
                    lines.Add(productId,line);
                }
                if (reader.GetBoolean(16) || (line.RecipeVersionId.HasValue && (reader.IsDBNull(13) || !reader.GetBoolean(17))))
                    throw new SellerOrderConflictException($"{line.Name}: la composición o el control de inventario cambió. Revisa la receta antes de guardar el pedido.");
                if (line.RecipeVersionId is null) continue;
                line.Components!.Add(new(reader.GetGuid(13),reader.GetDecimal(14),reader.GetDecimal(15)));
            }
        }
        var unresolved=inputs.Where(input=>!lines.ContainsKey(input.ProductId)).Select(input=>input.ProductId).ToArray();
        if(unresolved.Length>0)
            throw new SellerOrderValidationException(
                $"Los productos {string.Join(", ",unresolved.Select(value=>value.ToString("D")))} no están activos o no tienen precio publicado.");
        return lines;
    }

    private static ILookup<Guid,InventoryDemandAllocation> AllocateOrderStock(
        IReadOnlyList<NormalizedOrderLine> requested,IReadOnlyDictionary<Guid,OrderLine> facts,
        IReadOnlyList<InventoryDemand> previous)
    {
        var available = new Dictionary<Guid,decimal>();
        foreach (var line in facts.Values)
        {
            if (line.Components is { Count: > 0 })
                foreach (var component in line.Components)
                    available.TryAdd(component.ProductId, component.Available);
            else
                available.TryAdd(line.InventoryProductId,line.Available);
        }
        foreach (var demand in previous)
            available[demand.InventoryProductId] = available.GetValueOrDefault(demand.InventoryProductId) + demand.RequiredInventoryQuantity;
        return InventoryDemandResolver.AllocateWholeLines(requested.SelectMany(input =>
            facts[input.ProductId].InventoryDemands(input.LineId,input.Quantity)),available).ToLookup(value=>value.Line.LineId);
    }

    private static OrderLine ApplyOrderStockAllocation(OrderLine line,IEnumerable<InventoryDemandAllocation> allocations,
        bool allowsNegativeStock,List<string> warnings)
    {
        var canReserve = true;
        var available = decimal.MaxValue;
        foreach (var allocation in allocations)
        {
            canReserve &= allocation.CanReserve;
            var sellable = !allocation.Line.ManagesStock ? 0m : line.RecipeVersionId.HasValue
                ? allocation.AvailableInventoryQuantity * line.Quantity / allocation.RequiredInventoryQuantity
                : InventoryDemandResolver.InProductUnits(allocation.AvailableInventoryQuantity,line.InventoryFactor);
            available = Math.Min(available,sellable);
        }
        canReserve |= allowsNegativeStock;
        if (line.RequiresReservation && !canReserve)
            warnings.Add($"{line.Name} ({line.Code}): solicitadas {line.Quantity:N3}, disponibles {Math.Max(0m,available):N3}.");
        return line with { Available=available,CanReserve=canReserve };
    }

    private static Dictionary<Guid,decimal> GroupOrderTransfers(IEnumerable<OrderLine> lines) => lines
        .SelectMany(line=>line.RecipeVersionId is null
            ? [(ProductId:line.ProductId,Quantity:line.Quantity)]
            : line.InventoryDemands(Guid.Empty,line.Quantity).Select(component=>(ProductId:component.InventoryProductId,Quantity:component.Quantity)))
        .GroupBy(line=>line.ProductId)
        .ToDictionary(group=>group.Key,group=>group.Sum(line=>line.Quantity));
    private static NormalizedOrderLine[] NormalizeOrderLines(IReadOnlyCollection<SellerOrdersApi.SellerOrderLineInput> lines)
    {
        return lines.Select((line,index)=>new NormalizedOrderLine(
            DeterministicGuid($"seller-order-line:{index+1}:{line.ProductId:N}"),
            index+1,line.ProductId,line.Quantity,line.UnitPrice,line.DiscountAmount,
            NormalizePriceSource(line.PriceSource),line.Description,
            line.DocumentUnitCost,line.SourceOrderItemId)).ToArray();
    }
    private static string NormalizePriceSource(string? value)=>value switch
    {
        "Base" or "Public" or "PriceChannel" or "Promotion" or "Promotion+PriceChannel" or "Manual"=>value,
        _=>"Captured"
    };
    private static void Validate(SellerOrderActor actor,SellerOrdersApi.CreateSellerOrderRequest request){if(request.BusinessId!=actor.BusinessId||request.WarehouseId==Guid.Empty||request.CustomerId==Guid.Empty||request.PartySiteId==Guid.Empty)throw new SellerOrderValidationException("Sede del cliente, bodega y cliente son obligatorios.");if(string.IsNullOrWhiteSpace(request.IdempotencyKey)||request.IdempotencyKey.Trim().Length>160)throw new SellerOrderValidationException("La clave idempotente es obligatoria.");if(request.Lines.Count is <1 or >500||request.Lines.Any(line=>line.ProductId==Guid.Empty||line.Quantity<=0||line.DocumentUnitCost<0||line.Description?.Length>250))throw new SellerOrderValidationException("El pedido requiere productos, cantidades y descripciones válidas.");if(request.Notes?.Length>1000)throw new SellerOrderValidationException("Las notas superan 1000 caracteres.");}
    private static void Demand(SellerOrderActor actor,string permission){if(!actor.Permissions.Contains(permission))throw new SellerOrderForbiddenException("No tienes permiso para realizar esta operación de pedidos.");}
    public static Guid DeterministicDocumentId(string value)=>DeterministicGuid(value);
    private static Guid DeterministicGuid(string value){var hash=System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));return new Guid(hash.AsSpan(0,16));}
    private static SqlParameter P(string name,object? value)=>new(name,value??DBNull.Value);
    private static SqlParameter Money(string name,decimal value)=>new(name,SqlDbType.Decimal){Precision=19,Scale=4,Value=value};
    private static SqlCommand Procedure(string name,SqlConnection connection,SqlTransaction? transaction=null)=>new(name,connection,transaction){CommandType=CommandType.StoredProcedure};
    private sealed record CustomerContext(string Name,string? Identification,string? Email,string? Phone,string Address,Guid OrdersWarehouseId,Guid PartySiteId,bool SourceWarehouseAllowsNegativeStock,bool IsConfiguredOrderWarehouse);
    private sealed record OrderLine(Guid ProductId,string Code,string Name,string UnitCode,decimal Quantity,decimal UnitPrice,string PriceSource,decimal Available,bool ManageStock,decimal TaxRate,int Position,decimal DocumentUnitCost,decimal DiscountAmount=0m,Guid InventoryProductId=default,decimal InventoryFactor=1m,string TaxCode="01",bool CanReserve=false,bool IsGenericProductSnapshot=false,Guid? RecipeVersionId=null,List<OrderStockComponent>? Components=null)
    {
        public decimal LineTotal=>MonetaryRounding.RoundLineAmount(UnitPrice*Quantity-DiscountAmount);
        public decimal TaxAmount=>TaxRate<=0?0:decimal.Round(LineTotal*TaxRate/(100+TaxRate),2,MidpointRounding.AwayFromZero);
        public bool RequiresReservation=>ManageStock||RecipeVersionId.HasValue;
        public decimal ReservedQuantity=>RequiresReservation&&CanReserve?Quantity:0m;

        public IEnumerable<InventoryDemandLine> InventoryDemands(Guid lineId,decimal quantity)
        {
            if (Components is not { Count: > 0 })
            {
                yield return new(lineId,ProductId,InventoryProductId,InventoryFactor,quantity,ManageStock);
                yield break;
            }
            foreach (var component in Components)
            {
                var required = InventoryDemandResolver.RoundReservationQuantity(component.Factor,quantity);
                if (required <= 0m || required > 9999999999999.999999m)
                    throw new SellerOrderValidationException($"{Name}: la cantidad de los componentes no es válida para inventario.");
                yield return new(lineId,ProductId,component.ProductId,1m,required,true);
            }
        }

        public string SerializeReservation()=>JsonSerializer.Serialize(new { PriceSource,TaxCode,TaxRate, Available,
            ReservedQuantity,LinePosition=Position,ReservedRecipeVersionId=ReservedQuantity>0?RecipeVersionId:null });
    }
    private sealed record OrderStockComponent(Guid ProductId,decimal Factor,decimal Available);
    private sealed record NormalizedOrderLine(
        Guid LineId,int Position,Guid ProductId,decimal Quantity,decimal? UnitPrice,
        decimal DiscountAmount,string PriceSource,string? Description,
        decimal? DocumentUnitCost,Guid? SourceOrderItemId = null);
    private sealed record SellerCatalogCandidate(
        Guid ProductId,string ProductCode,string? Reference,string Name,string UnitCode,
        decimal QuantityOnHand,bool ManageStock,decimal DocumentUnitCost);

}

public sealed class SellerOrderForbiddenException(string message):Exception(message);
public sealed class SellerOrderValidationException(string message):Exception(message);
public sealed class SellerOrderConflictException(string message):Exception(message);
