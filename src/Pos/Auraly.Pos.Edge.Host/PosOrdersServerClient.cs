using System.Net.Http.Json;
using System.Text.Json;
using Auraly.Pos.Edge.Infrastructure;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Sales;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Auraly.Pos.Edge.Host;

public sealed class PosOrdersServerClient(HttpClient http, PosDeviceCredentials credentials,
    PosEdgeRuntimeContext runtime, PosWorkSessionOpenUploader workSessionOpenings)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal async Task<InvoiceOrdersResponse?> InvoiceAsync(
        InvoiceOrdersRequest? request, PosLocalUserSession user, string? idempotencyKey,
        PosEdgeSaleStore sales, PosLocalWorkSessionStore workSessions, TimeProvider time,
        ILogger<PosOrdersServerClient> logger, CancellationToken ct)
    {
        if (request is not null && (request.WorkSessionId != user.WorkSessionId || request.UserId != user.UserId ||
            request.WarehouseId != runtime.WarehouseId.Value ||
            string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100))
            throw new PosOrdersServerException(400, "OrderValidation",
                "La facturación requiere el turno, el usuario, la bodega y la clave de esta operación.");

        var gate = workSessions.OrderInvoiceAndClosureGate;
        if (!await gate.WaitAsync(0, ct))
            throw new PosOrdersServerException(409, "OrderInvoiceBusy",
                "La caja está confirmando un pedido o cerrando el turno. Reintenta al terminar.");
        try
        {
            await workSessionOpenings.EnsureUploadedAsync(user.WorkSessionId, ct);
            var attempt = await sales.PrepareOrderInvoiceAsync(
                user.WorkSessionId, idempotencyKey?.Trim(),
                request is null ? null : JsonSerializer.Serialize(request, Json), time.GetUtcNow(), ct);
            if (attempt is null) return null;
            var body = JsonSerializer.Deserialize<JsonElement>(attempt.Request);
            request ??= body.Deserialize<InvoiceOrdersRequest>(Json)
                ?? throw new InvalidDataException("La solicitud de facturación pendiente está vacía.");
            InvoiceOrdersResponse response;
            try
            {
                var raw = await SendAsync(HttpMethod.Post, "api/commerce/v1/orders/invoice",
                    body, user, ct, attempt.IdempotencyKey);
                response = raw.Deserialize<InvoiceOrdersResponse>(Json)
                    ?? throw new InvalidDataException("La confirmación de pedidos está vacía.");
            }
            catch (PosOrdersServerException error) when (attempt.Created && error.StatusCode is 400 or 401 or 403 or 404)
            {
                await sales.FinishOrderInvoiceAsync(user.WorkSessionId, attempt.Id, [], time.GetUtcNow(), CancellationToken.None);
                throw;
            }
            catch (PosOrdersServerException error) when (error.StatusCode >= 500)
            {
                throw new PosOrdersServerException(503, OrderInvoiceConfirmationPending,
                    "No fue posible confirmar la facturación en la caja. Reintenta confirmar el pedido cuando vuelva la conexión.");
            }

            var accepted = new List<PosAcceptedOrderSale>();
            foreach (var result in response.Results)
            {
                if (result.LocalSale is not { } confirmation)
                {
                    if (result.Status == "Invoiced")
                        throw new InvalidDataException("La confirmación no incluye la factura para guardar en caja.");
                    continue;
                }
                var sale = confirmation.Snapshot;
                if (result.Status is not ("Invoiced" or "AlreadyInvoiced") ||
                    sale.DocumentId != result.DocumentId || sale.SourceOrderId != result.OrderId ||
                    !request.OrderIds.Contains(result.OrderId) || string.IsNullOrWhiteSpace(result.OrderNumber) ||
                    sale.SourceMode != SaleSourceModes.Online || sale.WorkSessionId != user.WorkSessionId ||
                    sale.TenantId != runtime.TenantId.Value || sale.BusinessId != runtime.BusinessId.Value ||
                    sale.WarehouseId != runtime.WarehouseId.Value || sale.SoldByUserId != user.UserId)
                    throw new InvalidDataException("La factura confirmada no corresponde al pedido o al turno de esta caja.");
                accepted.Add(new(sale, result.OrderNumber, confirmation.FiscalStatus));
            }

            // Persist even if the browser disconnects after the server accepted the sale.
            await sales.FinishOrderInvoiceAsync(
                user.WorkSessionId, attempt.Id, accepted, time.GetUtcNow(), CancellationToken.None);
            return response with { Results = response.Results.Select(result => result with { LocalSale = null }).ToArray() };
        }
        catch (InvalidOperationException error)
        {
            throw new PosOrdersServerException(409, "OrderConflict", error.Message);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or SqliteException or DbUpdateException)
        {
            logger.LogWarning(error, "Could not persist the server order confirmation for work session {WorkSessionId}.",
                user.WorkSessionId);
            throw new PosOrdersServerException(503, OrderInvoiceConfirmationPending,
                "No fue posible confirmar y guardar la facturación en la caja. Reintenta confirmar el pedido antes de cerrar el turno.");
        }
        finally
        {
            gate.Release();
        }
    }

    internal const string OrderInvoiceConfirmationPending = "OrderInvoiceConfirmationPending";

    public Task<JsonElement> SendAsync(HttpMethod method, string path, JsonElement? body,
        PosLocalUserSession user, CancellationToken token, string? idempotencyKey = null) =>
        SendCoreAsync(method, path, body, user, token, idempotencyKey, "Pedidos");

    public async Task<EdgePreparedOrderRecovery> PrepareRecoveryAsync(
        Guid orderId, PosLocalUserSession user, CancellationToken ct)
    {
        await workSessionOpenings.EnsureUploadedAsync(user.WorkSessionId, ct);
        var response = await SendAsync(HttpMethod.Post, $"api/commerce/v1/orders/{orderId:D}/prepare-edge-recovery",
            JsonSerializer.SerializeToElement(new ClaimOrderRequest(user.WorkSessionId, user.UserId,
                GuardedCheckout: true), Json), user, ct);
        return response.Deserialize<EdgePreparedOrderRecovery>(Json)
            ?? throw new PosOrdersServerException(502, "InvalidOrderResponse", "El servidor devolvió un pedido inválido.");
    }

    public Task<JsonElement> PrepareRecoveredCheckoutAsync(PosDraft draft, Guid documentId,
        PosLocalUserSession user, CancellationToken ct) => SendCheckoutAsync(draft.SourceOrderId!.Value, "prepare-checkout",
        new PrepareRecoveredOrderCheckoutRequest(user.WorkSessionId, user.UserId, draft.OrderRecoveryClaimId, documentId), user, ct);

    public Task<JsonElement> ReleaseUnissuedCheckoutAsync(PosDraft draft, Guid documentId,
        PosLocalUserSession user, CancellationToken ct) => SendCheckoutAsync(draft.SourceOrderId!.Value, "release",
        new ReleaseOrderClaimRequest(user.WorkSessionId, user.UserId, draft.OrderRecoveryClaimId, documentId), user, ct);

    private async Task<JsonElement> SendCheckoutAsync<T>(Guid orderId, string action, T request,
        PosLocalUserSession user, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The caller is holding the local transaction that owns the document number.
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await SendAsync(HttpMethod.Post, $"api/commerce/v1/orders/{orderId:D}/claim/{action}",
                JsonSerializer.SerializeToElement(request, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                user, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new PosOrdersServerException(503, "OrdersUnavailable",
                "Auraly no confirmó el estado del pedido. Reintenta la misma operación.");
        }
    }

    public async Task<JsonElement> SendConfigurationAsync(HttpMethod method, string path, JsonElement? body,
        PosLocalUserSession user, CancellationToken token)
    {
        await workSessionOpenings.EnsureUploadedAsync(user.WorkSessionId, token);
        return await SendCoreAsync(method, path, body, user, token, null, "Configuración");
    }

    public async Task<JsonElement> SendPortfolioAsync(HttpMethod method, string path, JsonElement? body,
        PosLocalUserSession user, CancellationToken token, string? idempotencyKey = null)
    {
        if (method == HttpMethod.Post)
            await workSessionOpenings.EnsureUploadedAsync(user.WorkSessionId, token);
        return await SendCoreAsync(method, path, body, user, token, idempotencyKey, "Cartera");
    }

    private async Task<JsonElement> SendCoreAsync(HttpMethod method, string path, JsonElement? body,
        PosLocalUserSession user, CancellationToken token, string? idempotencyKey,
        string capability)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body.HasValue) request.Content = JsonContent.Create(body.Value);
        request.Headers.Add("X-Auraly-Device-Id", credentials.DeviceId.ToString("D"));
        request.Headers.Add("X-Auraly-Device-Secret", credentials.Secret);
        request.Headers.Add("X-Auraly-User-Id", user.UserId.ToString("D"));
        request.Headers.Add("X-Auraly-Business-Id", runtime.BusinessId.Value.ToString("D"));
        request.Headers.Add("X-Auraly-Work-Session-Id", user.WorkSessionId.ToString("D"));
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, token);
        }
        catch (Exception error) when (
            error is HttpRequestException ||
            error is TaskCanceledException && !token.IsCancellationRequested)
        {
            throw new PosOrdersServerException(503, capability=="Pedidos"?"OrdersUnavailable":"ServerUnavailable",
                $"No hay conexión con Auraly. {capability} requiere conexión con el servidor.");
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var problem = await ReadProblemAsync(response, token);
                throw new PosOrdersServerException((int)response.StatusCode,
                    problem?.Title?.StartsWith("Order", StringComparison.Ordinal) == true
                        ? problem.Title : capability=="Pedidos"?"OrdersUnavailable":"ServerRequestFailed",
                    problem?.Detail ?? (capability=="Pedidos"
                        ? "No fue posible procesar los pedidos."
                        : "No fue posible procesar " + capability.ToLowerInvariant() + "."));
            }
            return await response.Content.ReadFromJsonAsync<JsonElement>(token);
        }
    }

    private static async Task<ProblemDetails?> ReadProblemAsync(
        HttpResponseMessage response,
        CancellationToken token)
    {
        try
        {
            var json = await response.Content.ReadAsStringAsync(token);
            return JsonSerializer.Deserialize<ProblemDetails>(json,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed class PosOrdersServerException(int statusCode, string code, string message)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public sealed record EdgePreparedOrderRecovery(
    Auraly.Contracts.Orders.OrderDetail Order,
    bool ClaimAcquiredByThisAttempt);
