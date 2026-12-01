using System.Net.Http.Headers;
using System.Net.Http.Json;
using Auraly.Contracts.WorkSessions;
using Auraly.Pos.Edge.Infrastructure;

namespace Auraly.Pos.Edge.Host;

internal sealed class PosInteractivePeripherals(
    PosDesktopSessions sessions, IHttpContextAccessor context)
    : IWindowsRenderedPrintJob, IReceiptPreviewLauncher
{
    public Task PrintAsync(string printerName, string documentName, string html,
        string outputDirectory, int? paperWidthMillimeters, CancellationToken cancellationToken) =>
        SendAsync(new(PosDesktopAction.RenderedPrint, documentName, html, printerName, paperWidthMillimeters),
            cancellationToken);

    public async Task OpenAsync(string absolutePath, CancellationToken cancellationToken = default) =>
        await SendAsync(new(PosDesktopAction.Preview,
            Html: await File.ReadAllTextAsync(absolutePath, cancellationToken)), cancellationToken);

    private async Task SendAsync(PosDesktopRequest request, CancellationToken cancellationToken)
    {
        var http = context.HttpContext
            ?? throw new InvalidOperationException("La impresión gráfica requiere una sesión de escritorio.");
        PosDesktopReply reply;
        try
        {
            reply = await sessions.RequestAsync(
                http.Request.Headers["X-Auraly-Edge-Session"].ToString(), request, cancellationToken);
        }
        catch (InvalidDataException error)
        {
            throw new IOException("El documento excede el tamaño admitido para la impresión local.", error);
        }
        if (!reply.Succeeded)
            throw new IOException("La aplicación de escritorio no pudo completar la impresión.");
    }
}

internal sealed record OnlineCashDrawerScope(Guid? TenantId, Guid BusinessId, Guid WorkSessionId);

internal sealed class PosOnlineDrawerAuthorization(PosDesktopSessions sessions, HttpClient api)
{
    public async Task<bool> AllowsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (!context.Request.HasJsonContentType()) return false;
        OnlineCashDrawerScope? scope;
        try
        {
            scope = await context.Request.ReadFromJsonAsync<OnlineCashDrawerScope>(cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
        if (scope is null || scope.TenantId == Guid.Empty || scope.BusinessId == Guid.Empty ||
            scope.WorkSessionId == Guid.Empty)
            return false;

        var session = await sessions.RequestAsync(context.Request.Headers["X-Auraly-Edge-Session"].ToString(),
            new(PosDesktopAction.OnlineUserSession), cancellationToken);
        if (!session.Succeeded || string.IsNullOrWhiteSpace(session.AccessToken) ||
            !Guid.TryParse(session.ClientId, out var clientId))
            return false;

        var access = await GetAsync<OnlineDrawerAccess>(
            "/api/v1/execution-context/access", scope, session.AccessToken, clientId, cancellationToken);
        if (access is null || access.TenantId == Guid.Empty ||
            (scope.TenantId is { } tenantId && access.TenantId != tenantId) ||
            access.BusinessId != scope.BusinessId ||
            access.Permissions?.Contains(WorkSessionPermissionCodes.OpenCashDrawer) != true)
            return false;

        var shift = await GetAsync<OnlineDrawerShift>(
            "/api/commerce/v1/work-sessions/current", scope with { TenantId = access.TenantId },
            session.AccessToken, clientId, cancellationToken);
        return shift?.WorkSessionId == scope.WorkSessionId;
    }

    private async Task<T?> GetAsync<T>(string path, OnlineCashDrawerScope scope,
        string token, Guid clientId, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Auraly-Client-Id", clientId.ToString("D"));
        if (scope.TenantId is { } tenantId)
            request.Headers.Add("X-Tenant-Id", tenantId.ToString("D"));
        request.Headers.Add("X-Business-Id", scope.BusinessId.ToString("D"));
        using var response = await api.SendAsync(request, cancellationToken);
        return response.StatusCode == System.Net.HttpStatusCode.OK
            ? await response.Content.ReadFromJsonAsync<T>(cancellationToken)
            : null;
    }

    private sealed record OnlineDrawerAccess(Guid TenantId, Guid? BusinessId, string[]? Permissions);
    private sealed record OnlineDrawerShift(Guid WorkSessionId);
}
