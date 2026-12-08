using System.Security.Claims;
using Auraly.Application.Orders;
using Auraly.Application.Sales;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Sales;
using Auraly.Pos.Printing;

namespace Auraly.Api;

public static class OrdersApi
{
    public static IEndpointRouteBuilder MapOrdersApi(
        this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/commerce/v1/orders")
            .RequireAuthorization("orders.transport");

        group.MapGet("/", async (
            HttpContext context,
            OrderService service,
            int? page,
            int? pageSize,
            string? orderNumber,
            string? customer,
            Guid? customerId,
            string? product,
            string? status,
            string? statuses,
            int? source,
            DateTimeOffset? createdFrom,
            DateTimeOffset? createdTo,
            bool? hasPendingBalance,
            bool? includeClaimedByOthers,
            Guid? warehouseId,
            Guid? routeId,
            Guid? sellerId,
            Guid? createdByUserId,
            bool? onlyMine,
            CancellationToken ct) =>
            await Handle(() => service.PageAsync(
                context.ToOrderUserActor(),
                new OrderPageRequest(
                    page ?? 1,
                    pageSize ?? 50,
                    orderNumber,
                    customer,
                    product,
                    status,
                    source,
                    createdFrom,
                    createdTo,
                    hasPendingBalance,
                    includeClaimedByOthers ?? true,
                    WarehouseId: warehouseId,
                    RouteId: routeId,
                    OnlyCreatedByActor: onlyMine ?? false,
                    SellerId: sellerId,
                    CustomerId: customerId,
                    CreatedByUserId: createdByUserId,
                    Statuses: statuses),
                ct)));

        group.MapGet("/{orderId:guid}", async (
            HttpContext context,
            Guid orderId,
            OrderService service,
            CancellationToken ct) =>
            await Handle(() => service.GetAsync(
                context.ToOrderUserActor(), orderId, ct)));

        group.MapPost("/{orderId:guid}/accept-restaurant", async (
            HttpContext context, Guid orderId, AcceptRestaurantOrderRequest request,
            OrderService service, CancellationToken ct) => await Handle(() =>
                service.AcceptRestaurantOrderAsync(context.ToOrderUserActor(), orderId, request, ct)));

        group.MapPut("/{orderId:guid}/restaurant-quantities", async (
            HttpContext context, Guid orderId, UpdateRestaurantOrderQuantitiesRequest request,
            OrderService service, CancellationToken ct) => await Handle(() =>
                service.UpdateRestaurantOrderQuantitiesAsync(context.ToOrderUserActor(), orderId, request, ct)));

        group.MapPost("/print-batch", async (
            HttpContext context,
            OrderPrintBatchRequest request,
            OrderService service,
            CancellationToken ct) =>
            await Handle(() => service.GetPrintBatchAsync(
                context.ToOrderUserActor(), request, ct)));

        group.MapPost("/print-batch/render", async (HttpContext context,
            OrderPrintRenderRequest request, OrderService service, CancellationToken ct) =>
            await Handle(async () =>
            {
                if (request.Format is not ("Receipt" or "HalfLetter" or "HalfLegal" or "Letter") ||
                    request.PaperWidthMillimeters is not (58 or 80))
                    throw new OrderValidationException("Selecciona un formato de impresión válido.");
                var orders = await service.GetPrintBatchAsync(context.ToOrderUserActor(),
                    new(request.OrderIds), ct);
                var documents = orders.Select(order => new OnlineSalesReceipt(
                    order.OrderId, "Order", order.OrderNumber, null, order.CreatedAt,
                    order.CustomerIdentification ?? "", order.Lines.Select(line => new OnlineSalesReceiptLine(
                        line.ProductCode ?? "", line.ProductName, line.Quantity, line.UnitPrice,
                        line.DiscountAmount, 0, line.LineTotal)).ToArray(), [], order.Total, 0, order.Total,
                    null, null, "NotApplicable", order.CustomerName ?? "Cliente", request.CompanyName,
                    request.CompanyLogoSource, CustomerPhone: order.CustomerPhone,
                    CustomerAddress: order.DeliveryAddress)).ToArray();
                var html = request.Format == "Receipt"
                    ? new SalesReceiptHtmlRenderer().RenderBatch(documents, request.PaperWidthMillimeters,
                        request.BusinessName, autoPrint: false)
                    : new HalfLetterDocumentRenderer().Render(documents, request.Format, autoPrint: false);
                return new { html, printedCount = documents.Length };
            }));

        group.MapPost("/{orderId:guid}/claim", async (
            HttpContext context,
            Guid orderId,
            ClaimOrderRequest request,
            OrderService service,
            CancellationToken ct) =>
            await Handle(() => service.ClaimAsync(
                context.ToOrderUserActor(request.WorkSessionId), orderId, request, ct)));

        group.MapPost("/{orderId:guid}/claim/release", async (
            HttpContext context,
            Guid orderId,
            ReleaseOrderClaimRequest request,
            OrderService service,
            CancellationToken ct) =>
            await Handle(async () =>
            {
                await service.ReleaseClaimAsync(
                    context.ToOrderUserActor(request.WorkSessionId), orderId, request, ct);
                return new { released = true };
            }));

        group.MapPost("/{orderId:guid}/claim/revoke", async (
            HttpContext context, Guid orderId, ReleaseOccupiedOrderRequest request,
            OrderService service, CancellationToken ct) =>
            await Handle(() => service.ReleaseOccupiedOrderAsync(context.ToOrderUserActor(), orderId, request, ct)));

        group.MapPost("/{orderId:guid}/claim/prepare-checkout", async (
            HttpContext context, Guid orderId, PrepareRecoveredOrderCheckoutRequest request,
            OrderService service, CancellationToken ct) => await Handle(async () =>
            {
                await service.PrepareRecoveredOrderCheckoutAsync(context.ToOrderUserActor(request.WorkSessionId),
                    orderId, request, ct);
                return new { prepared = true };
            }));

        group.MapPost("/{orderId:guid}/recover", async (
            HttpContext context,
            Guid orderId,
            RecoverOrderIntoSaleRequest request,
            OrderRecoveryService service,
            CancellationToken ct) =>
            await Handle(() => service.RecoverAsync(
                context.ToOrderUserActor(request.WorkSessionId),
                orderId,
                request,
                context.Request.Headers["Idempotency-Key"].ToString(),
                ct)));

        group.MapPost("/invoice", async (
            HttpContext context,
            InvoiceOrdersRequest request,
            OrderBatchService service,
            CancellationToken ct) =>
            await Handle(async () =>
            {
                var actor = context.ToOrderUserActor(request.WorkSessionId);
                return await service.InvoiceAsync(
                    actor,
                    request,
                    context.Request.Headers["Idempotency-Key"].ToString(),
                    ct);
            }));

        group.MapPost("/invoice/credit-validation", async (
            HttpContext context,
            InvoiceOrdersRequest request,
            OrderBatchService service,
            CancellationToken ct) =>
            await Handle(() => service.ValidateCreditAsync(
                context.ToOrderUserActor(request.WorkSessionId),
                request,
                ct)));

        group.MapPost("/{orderId:guid}/cancel", async (
            HttpContext context,
            Guid orderId,
            CancelOrderRequest request,
            OrderCancellationService service,
            CancellationToken ct) =>
            await Handle(() => service.CancelAsync(
                context.ToOrderUserActor(request.WorkSessionId),
                orderId,
                request,
                context.Request.Headers["Idempotency-Key"].ToString(),
                ct)));

        group.MapPost("/{orderId:guid}/prepare-edge-recovery", async (
            HttpContext context,
            Guid orderId,
            ClaimOrderRequest request,
            OrderRecoveryService service,
            CancellationToken ct) =>
            await Handle(() => service.PrepareAsync(
                context.ToOrderUserActor(request.WorkSessionId),
                orderId,
                request.WorkSessionId,
                request.UserId,
                ct, request.GuardedCheckout)));

        group.MapPost("/{orderId:guid}/emission/retry", async (
            HttpContext context,
            Guid orderId,
            OrderService service,
            CancellationToken ct) =>
            await Handle(() => service.RetryEmissionAsync(
                context.ToOrderUserActor(), orderId, ct)));


        return endpoints;
    }

    private static async Task<IResult> Handle<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (OrderForbiddenException exception)
        {
            return Results.Problem(
                exception.Message, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (OrderNotFoundException exception)
        {
            return Results.Problem(
                exception.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (OrderValidationException exception)
        {
            return Results.Problem(
                exception.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (OrderConflictException exception)
        {
            return Results.Problem(
                exception.Message,
                statusCode: StatusCodes.Status409Conflict,
                title: "OrderConflict");
        }
        catch (OrderRecoveryLostException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status409Conflict, title: OrderRecoveryLostException.Code);
        }
        catch (OnlineSalesDraftForbiddenException exception)
        {
            return Results.Problem(
                exception.Message, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (OnlineSalesDraftValidationException exception)
        {
            return Results.Problem(
                exception.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (OnlineSalesDraftConcurrencyException exception)
        {
            return Results.Problem(
                exception.Message,
                statusCode: StatusCodes.Status409Conflict,
                title: "OrderInventoryConflict");
        }
    }
}

public static class OrdersClaimsPrincipalExtensions
{
    public static OrderActor ToOrderUserActor(
        this HttpContext context,
        Guid? workSessionId = null)
    {
        var principal = context.User;
        if (principal.HasClaim(claim => claim.Type == PosAuthenticationDefaults.DeviceIdClaim))
        {
            var headerSession = OptionalHeaderGuid(context, "X-Auraly-Work-Session-Id");
            if (workSessionId.HasValue && headerSession.HasValue && workSessionId != headerSession)
                throw new OrderForbiddenException(
                    "La sesión solicitada no coincide con el dispositivo autenticado.");
            return new OrderActor(
                RequiredHeaderGuid(context, "X-Auraly-User-Id"),
                RequiredGuid(principal, PosAuthenticationDefaults.TenantIdClaim),
                RequiredHeaderGuid(context, "X-Auraly-Business-Id"),
                workSessionId ?? headerSession,
                RequiredGuid(principal, PosAuthenticationDefaults.DeviceIdClaim),
                new HashSet<string>(
                [
                    OrderPermissionCodes.Read,
                    OrderPermissionCodes.Create,
                    OrderPermissionCodes.Update,
                    OrderPermissionCodes.Review,
                    OrderPermissionCodes.Recover,
                    OrderPermissionCodes.Invoice,
                    OrderPermissionCodes.Cancel,
                    CommercePermissionCodes.SalesCreate
                ], StringComparer.Ordinal));
        }
        return new OrderActor(
            RequiredGuid(principal, ClaimTypes.NameIdentifier),
            RequiredGuid(principal, "tenant_id"),
            RequiredGuid(principal, "business_id"),
            workSessionId,
            null,
            principal.FindAll("permission")
                .Select(claim => claim.Value)
                .ToHashSet(StringComparer.Ordinal));
    }

    private static Guid RequiredHeaderGuid(HttpContext context, string name) =>
        Guid.TryParse(context.Request.Headers[name], out var value) && value != Guid.Empty
            ? value
            : throw new OrderForbiddenException(
                $"El dispositivo no envió el encabezado requerido '{name}'.");

    private static Guid? OptionalHeaderGuid(HttpContext context, string name) =>
        Guid.TryParse(context.Request.Headers[name], out var value) && value != Guid.Empty
            ? value
            : null;

    private static Guid RequiredGuid(
        ClaimsPrincipal principal,
        string claimType) =>
        Guid.TryParse(principal.FindFirstValue(claimType), out var value)
            ? value
            : throw new OrderForbiddenException(
                $"The authenticated identity lacks claim '{claimType}'.");
}
