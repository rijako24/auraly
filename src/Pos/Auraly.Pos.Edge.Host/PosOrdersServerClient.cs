using System.Net.Http.Json;
using System.Text.Json;
using Auraly.Pos.Edge.Infrastructure;
using Auraly.Contracts.Orders;
using Microsoft.AspNetCore.Mvc;

namespace Auraly.Pos.Edge.Host;

public sealed class PosOrdersServerClient(HttpClient http, PosDeviceCredentials credentials,
    PosEdgeRuntimeContext runtime, PosWorkSessionOpenUploader workSessionOpenings)
{
    public Task<JsonElement> SendAsync(HttpMethod method, string path, JsonElement? body,
        PosLocalUserSession user, CancellationToken token, string? idempotencyKey = null) =>
        SendCoreAsync(method, path, body, user, token, idempotencyKey, "Pedidos");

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
