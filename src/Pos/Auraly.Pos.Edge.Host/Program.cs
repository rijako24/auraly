using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.BuildingBlocks.Infrastructure.Identifiers;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Parties;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Auraly.Application.Sales;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Auraly.Pos.Edge.Host;

public sealed record PosCostCenterConfiguration(Guid? CostCenterId, string? CostCenterName);

public sealed class PosEdgeRuntimeContext(
    TenantId tenantId,
    BusinessId businessId,
    WarehouseId warehouseId,
    DeviceId deviceId,
    bool warehouseAllowsNegativeStock,
    Guid? costCenterId = null, string? costCenterName = null)
{
    private PosCostCenterConfiguration costCenter = new(costCenterId, costCenterName);
    public PosCostCenterConfiguration CostCenter => Volatile.Read(ref costCenter);
    public void ApplyCostCenter(PosCostCenterConfiguration value) => Volatile.Write(ref costCenter, value);
    private int allowsNegativeStock = warehouseAllowsNegativeStock ? 1 : 0;
    public TenantId TenantId { get; } = tenantId;
    public BusinessId BusinessId { get; } = businessId;
    public WarehouseId WarehouseId { get; } = warehouseId;
    public DeviceId DeviceId { get; } = deviceId;
    public bool WarehouseAllowsNegativeStock => Volatile.Read(ref allowsNegativeStock) == 1;

    public void ApplyWarehousePolicy(bool value) =>
        Volatile.Write(ref allowsNegativeStock, value ? 1 : 0);

    public PosDraftScope ScopeFor(PosLocalUserSession session) => new(
        BusinessId,
        WarehouseId,
        DeviceId,
        new WorkSessionId(session.WorkSessionId),
        new UserId(session.UserId));
}

public sealed record PosWorkstationIdentity(
    string DeviceSeriesCode,
    string BusinessName,
    string WarehouseName,
    string UserDisplayName,
    string CompanyName,
    string? CompanyLogoSource,
    string? CompanyLegalName = null,
    string? CompanyNit = null,
    string? CompanyVerificationDigit = null,
    string? BusinessAddress = null,
    string? BusinessPhone = null)
{
    private string? currentPrintLogoSource = CompanyLogoSource;

    public string? PrintLogoSource => Volatile.Read(ref currentPrintLogoSource);

    public void UpdatePrintLogoSource(string? source) =>
        Volatile.Write(ref currentPrintLogoSource, source);
}

public sealed record CaptureRequest(string Value, Guid? CustomerId, decimal? Quantity = null);
public sealed record QuantityRequest(decimal Quantity);
public sealed record DiscountRequest(decimal Discount);
public sealed record UpdateDraftLinesRequest(
    IReadOnlyList<UpdateSalesDraftLineRequest> Lines,
    bool IncludesProratedDiscount = false);
public sealed record SelectSellerRequest(Guid? SellerId);
public sealed record SelectPosCostCenterRequest(Guid? CostCenterId);
public sealed record SelectCustomerRequest(Guid? CustomerId, Guid? PartySiteId = null);
public sealed record SaveTemporaryRequest(string Name, string? Reference, string? Observation);
public sealed record DirectPrintReceiptRequest(
    Guid DocumentId,
    string DocumentType,
    string DocumentNumber,
    string? FiscalNumber,
    DateTimeOffset IssuedAt,
    string CustomerIdentification,
    IReadOnlyCollection<PosReceiptLine> Lines,
    IReadOnlyCollection<OfflineSalePayment> Payments,
    decimal UntaxedAmount,
    decimal TaxAmount,
    decimal PayableAmount,
    string? Cufe,
    string? QrPayload,
    string? CompanyName = null,
    string? CompanyLogoSource = null,
    string? CustomerName = null,
    string? BusinessName = null,
    string? WarehouseName = null,
    CreditSaleAcknowledgement? CreditAcknowledgement = null,
    SalesInvoicePrintDetails? InvoicePrintDetails = null,
    decimal PayableRoundingAmount = 0m,
    string? FiscalStatus = null,
    SalesReturnPrintDetails? SalesReturnPrintDetails = null);

public static class PosEdgeHostApplication
{
    public static WebApplication Build(string[] args) => Build(args, null);

    internal static WebApplication Build(string[] args, PosDesktopSessions? desktopSessions,
        PosResumeSignal? resume = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = desktopSessions is null ? null : AppContext.BaseDirectory
        });
        if (desktopSessions is not null && OperatingSystem.IsWindows())
            PosWindowsService.ConfigureLogging(builder.Logging);
        builder.Services.AddSingleton(resume ?? new PosResumeSignal());
        builder.Services.AddSingleton<PosEdgeHostRestart>();
        builder.WebHost.UseUrls(
            builder.Configuration["PosEdge:Url"] ?? "http://127.0.0.1:47831");

        var databasePath = builder.Configuration["PosEdge:DatabasePath"];
        if (string.IsNullOrWhiteSpace(databasePath))
            databasePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Auraly",
                "PosEdge",
                "auraly-pos.db");
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var connectionString = $"Data Source={databasePath}";

        Func<string, PosDesktopAccess> authorizeDesktop;
        if (desktopSessions is null)
        {
            var sessionToken = Required(builder.Configuration, "PosEdge:SessionToken");
            if (Encoding.UTF8.GetByteCount(sessionToken) < 32)
                throw new InvalidOperationException("PosEdge:SessionToken must contain at least 32 bytes.");
            authorizeDesktop = presented => FixedEquals(sessionToken, presented)
                ? PosDesktopAccess.Desktop : PosDesktopAccess.None;
        }
        else
        {
            authorizeDesktop = desktopSessions.Access;
            builder.Services.AddSingleton(desktopSessions);
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddSingleton<PosOnlineDrawerAuthorization>();
        }
        var allowedOrigin = Required(builder.Configuration, "PosEdge:AllowedOrigin");
        var serverUrl = Required(builder.Configuration, "PosEdge:ServerUrl");
        var keyDirectory = builder.Configuration["PosEdge:SecretKeyDirectory"];
        if (string.IsNullOrWhiteSpace(keyDirectory))
            keyDirectory = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "keys");
        var packagePath = builder.Configuration["PosEdge:EnrollmentPackagePath"];
        if (string.IsNullOrWhiteSpace(packagePath))
            packagePath = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(databasePath))!,
                "enrollment.protected");
        var enrollmentStore = new PosEdgeEnrollmentStore(packagePath, keyDirectory, databasePath);
        enrollmentStore.ResetLocalStorageIfRequired(databasePath);
        var identityRecovery = new PosLocalDeviceIdentityRecovery(databasePath);
        var enrollment = enrollmentStore.Load();
        if (enrollment is null &&
            string.IsNullOrWhiteSpace(builder.Configuration["PosEdge:DeviceId"]))
            return BuildEnrollmentRequired(
                builder,
                authorizeDesktop,
                allowedOrigin,
                serverUrl,
                enrollmentStore,
                identityRecovery,
                databasePath);
        if (enrollment is not null)
            builder.Configuration.AddInMemoryCollection(
                PosEdgeEnrollmentStore.ToConfiguration(
                    enrollment,
                    keyDirectory,
                    databasePath));
        var credentials = new PosDeviceCredentials(
            RequiredGuid(builder.Configuration, "PosEdge:DeviceId"),
            Required(builder.Configuration, "PosEdge:DeviceSecret"));
        var tenantId = RequiredGuid(builder.Configuration, "PosEdge:TenantId");
        var runtime = new PosEdgeRuntimeContext(
            new TenantId(tenantId),
            new BusinessId(RequiredGuid(builder.Configuration, "PosEdge:BusinessId")),
            new WarehouseId(RequiredGuid(builder.Configuration, "PosEdge:WarehouseId")),
            new DeviceId(RequiredGuid(builder.Configuration, "PosEdge:DeviceId")),
            builder.Configuration.GetValue<bool>("PosEdge:WarehouseAllowsNegativeStock"),
            enrollment?.CostCenterId, enrollment?.CostCenterName);

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IAuralyIdGenerator, Uuid7AuralyIdGenerator>();
        builder.Services.AddSingleton(runtime);
        builder.Services.AddSingleton(new PosOperationalScope(
            runtime.BusinessId.Value,
            runtime.WarehouseId.Value));
        builder.Services.AddSingleton<PosLocalSessionAccessor>();
        builder.Services.AddSingleton(enrollmentStore);
        builder.Services.AddSingleton(identityRecovery);
        builder.Services.AddSingleton<PosEdgeEnrollmentClient>();
        builder.Services.AddSingleton(sp => new PosLocalIdentityStore(
            connectionString,
            keyDirectory,
            sp.GetRequiredService<IAuralyIdGenerator>(),
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.Configure<PosOfflineLeaseTrustOptions>(
            builder.Configuration.GetSection(PosOfflineLeaseTrustOptions.SectionName));
        builder.Services.AddSingleton<PosOfflineLeaseVerifier>();
        builder.Services.AddSingleton(sp => new PosOfflineLeaseStore(
            connectionString,
            tenantId,
            credentials.DeviceId,
            sp.GetRequiredService<PosOfflineLeaseVerifier>(),
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<PosEdgeAuthenticationService>();
        builder.Services.AddSingleton<PosEnrollmentSessionCompleter>();
        builder.Services.AddSingleton<PosEnrollmentRevocationHandler>();
        builder.Services.AddSingleton(new PosWorkstationIdentity(
            Required(builder.Configuration, "PosEdge:Documents:SalesInvoice:SeriesCode"),
            OptionalLabel(builder.Configuration, "PosEdge:BusinessName", "Negocio sin nombre"),
            OptionalLabel(builder.Configuration, "PosEdge:WarehouseName", "Bodega sin nombre"),
            OptionalLabel(builder.Configuration, "PosEdge:UserDisplayName", "Usuario sin nombre"),
            OptionalLabel(builder.Configuration, "PosEdge:CompanyName",
                OptionalLabel(builder.Configuration, "PosEdge:BusinessName", "Negocio sin nombre")),
            builder.Configuration["PosEdge:CompanyLogoSource"],
            builder.Configuration["PosEdge:CompanyLegalName"],
            builder.Configuration["PosEdge:CompanyNit"] ?? builder.Configuration["PosEdge:SupplierTaxId"],
            builder.Configuration["PosEdge:CompanyVerificationDigit"],
            builder.Configuration["PosEdge:BusinessAddress"],
            builder.Configuration["PosEdge:BusinessPhone"]));
        builder.Services.AddSingleton(new PosCatalogStore(connectionString));
        builder.Services.AddSingleton(sp => new PosDraftStore(
            connectionString,
            sp.GetRequiredService<IAuralyIdGenerator>(),
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<PosServerConnectionState>();
        builder.Services.AddSingleton<PosPushConnectionState>();
        builder.Services.AddSingleton(sp => new HttpClient(
            new PosServerConnectionHandler(
                new HttpClientHandler(),
                sp.GetRequiredService<PosServerConnectionState>(),
                sp.GetRequiredService<PosUiStateSignal>()))
        {
            BaseAddress = new Uri(serverUrl)
        });
        builder.Services.AddSingleton(credentials);
        builder.Services.AddSingleton<PosSynchronizationEventLog>();
        builder.Services.AddSingleton<IPosSynchronizationEventSink>(sp =>
            sp.GetRequiredService<PosSynchronizationEventLog>());
        builder.Services.AddSingleton<PosWarehousePolicySink>();
        builder.Services.AddSingleton<IPosWarehousePolicySink>(sp =>
            sp.GetRequiredService<PosWarehousePolicySink>());
        builder.Services.AddSingleton<PosCatalogSynchronizer>();
        builder.Services.AddSingleton<PosIdentitySynchronizer>();
        builder.Services.AddSingleton(new PosCustomerGeographyStore(connectionString));
        builder.Services.AddSingleton<PosCustomerServerClient>();
        builder.Services.AddSingleton(sp => new PosCustomerOutboxStore(
            connectionString,
            sp.GetRequiredService<IAuralyIdGenerator>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<PosOperationalScope>()));
        builder.Services.AddSingleton<PosCustomerOutboxUploader>();
        builder.Services.AddSingleton<PosProductAvailabilityServerClient>();
        builder.Services.AddSingleton<PosCreditServerClient>();
        builder.Services.AddSingleton<PosRemoteApprovalClient>();
        builder.Services.AddSingleton<PosSalesHistoryServerClient>();
        builder.Services.AddSingleton<PosSalesReturnServerClient>();
        builder.Services.AddSingleton<PosOrdersServerClient>();
        builder.Services.AddSingleton<PosSensitiveActionAuthorizer>();
        builder.Services.AddSingleton<IPosInventoryAvailabilityClient>(
            sp => sp.GetRequiredService<PosCatalogSynchronizer>());
        builder.Services.AddSingleton<PosCaptureService>();
        builder.Services.AddSingleton<PosDraftPricingService>();
        builder.Services.AddSingleton<PosCustomerSelectionService>();
        builder.Services.AddPosSaleCompletion(
            builder.Configuration,
            connectionString,
            databasePath,
            runtime,
            credentials);
        // The unified Outbox schema must exist before document-specific local
        // stores begin accepting cash movements or work-session closures.
        builder.Services.AddHostedService<PosEdgeStorageInitializer>();
        builder.Services.AddSingleton(sp => new PosCashMovementStore(
            connectionString,
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<PosCashMovementServerClient>();
        builder.Services.AddSingleton<PosWorkSessionClosureServerClient>();
        builder.Services.AddSingleton(sp => new PosOfflineWorkSessionClosureStore(
            connectionString,
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<PosOfflineWorkSessionClosureService>();
        builder.Services.AddSingleton<PosWorkSessionClosureUploader>();
        builder.Services.AddSingleton(sp => new PosLocalWorkSessionStore(
            connectionString,
            sp.GetRequiredService<IAuralyIdGenerator>(),
            sp.GetRequiredService<TimeProvider>(),
            runtime));
        builder.Services.AddSingleton(sp => new PosWorkSessionOpenUploader(
            connectionString,
            sp.GetRequiredService<HttpClient>(),
            credentials,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<PosSynchronizationEventLog>()));
        builder.Services.AddSingleton(sp => new PosUnifiedOutboxDispatcher(
            connectionString,
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<PosPendingClosureAuthorizationStore>();
        builder.Services.AddHostedService<PosCashMovementStorageInitializer>();
        builder.Services.AddHostedService<PosWorkSessionClosureStorageInitializer>();
        builder.Services.AddSingleton<IPosSaleUploadClient>(sp =>
            new HttpPosSaleUploadClient(
                sp.GetRequiredService<HttpClient>(),
                credentials.Secret));
        builder.Services.AddSingleton<PosEdgeOutboxUploader>();
        builder.Services.AddSingleton<IPosFiscalStatusClient, HttpPosFiscalStatusClient>();
        builder.Services.AddSingleton<PosFiscalStatusSynchronizer>();
        builder.Services.AddSingleton<PosFiscalProvisioningSynchronizer>();
        builder.Services.AddSingleton<PosPreparedPrintBrandingSync>();
        builder.Services.AddSingleton<PosSynchronizationSignal>();
        builder.Services.AddSingleton<PosUiStateSignal>();
        builder.Services.AddSingleton<IPosSynchronizationProgressSink>(sp =>
            sp.GetRequiredService<PosUiStateSignal>());
        builder.Services.AddSingleton<PosSynchronizationState>();
        builder.Services.AddSingleton<PosSynchronizationLaneExecutor>();
        builder.Services.AddSingleton<PosSynchronizationWork>();
        builder.Services.AddSingleton(sp => new PosWebPubSubConnection(
            sp.GetRequiredService<HttpClient>(),
            credentials,
            sp.GetRequiredService<PosSynchronizationSignal>(),
            sp.GetRequiredService<RestaurantCommandPrintSignal>(),
            sp.GetRequiredService<PosServerConnectionState>(),
            sp.GetRequiredService<PosPushConnectionState>(),
            sp.GetRequiredService<PosUiStateSignal>(),
            sp.GetRequiredService<PosSynchronizationEventLog>(),
            sp.GetRequiredService<PosEnrollmentRevocationHandler>(),
            tenantId,
            runtime.BusinessId.Value,
            sp.GetRequiredService<PosDraftStore>()));
        builder.Services.AddHostedService<PosEventDrivenSynchronizationHostedService>();
        builder.Services.AddSingleton(sp => new RestaurantCommandPrintReceiver(
            sp.GetRequiredService<HttpClient>(), credentials,
            sp.GetRequiredService<RestaurantCommandPrintSignal>(),
            sp.GetRequiredService<PosPrinterConfigurationStore>(),
            sp.GetRequiredService<RestaurantCommandTicketPrinter>(),
            sp.GetRequiredService<PosSynchronizationEventLog>(),
            sp.GetRequiredService<ILogger<RestaurantCommandPrintReceiver>>()));
        builder.Services.AddHostedService(sp =>
            sp.GetRequiredService<RestaurantCommandPrintReceiver>());
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (!IsLoopback(context.Connection.RemoteIpAddress))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var origin = context.Request.Headers.Origin.ToString();
            if (!string.IsNullOrEmpty(origin) &&
                !string.Equals(origin, allowedOrigin, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                if (string.IsNullOrEmpty(origin))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                SetCorsHeaders(context.Response, allowedOrigin);
                context.Response.Headers.AccessControlAllowMethods = "GET,POST,PUT,DELETE,OPTIONS";
                context.Response.Headers.AccessControlAllowHeaders = "Content-Type,Idempotency-Key,X-Auraly-Edge-Session,X-Auraly-User-Session,X-Auraly-Supervisor-Secret,X-Auraly-Approval-Id,X-Auraly-Operation-Id";
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            if (!AuthorizeDesktopRequest(context, authorizeDesktop)) return;
            if (!string.IsNullOrEmpty(origin))
            {
                SetCorsHeaders(context.Response, allowedOrigin);
            }
            PosLocalSessionAccessor? localSessions = null;
            if (!IsMonitorRequest(context) && RequiresLocalUserSession(context.Request.Path))
            {
                var userToken = context.Request.Headers["X-Auraly-User-Session"].ToString();
                var identities = context.RequestServices
                    .GetRequiredService<PosLocalIdentityStore>();
                var userSession = await identities.ResolveAsync(
                    userToken, context.RequestAborted);
                if (userSession is null)
                {
                    var endReason = await identities.SessionEndReasonAsync(
                        userToken, context.RequestAborted);
                    var replaced = string.Equals(
                        endReason, "ReplacedByNewLogin", StringComparison.Ordinal);
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        code = replaced ? "LoginReplaced" : "LocalLoginRequired",
                        detail = replaced
                            ? "Tu usuario inició sesión en otro navegador o caja. Esta sesión se cerrará."
                            : "Inicia sesión en este dispositivo para continuar."
                    });
                    return;
                }
                if (userSession.WorkSessionId == Guid.Empty &&
                    RequiresOperationalWorkSession(context.Request.Path))
                {
                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        code = "WorkSessionRequired",
                        detail = "Entra nuevamente al punto de venta para abrir la sesión de caja local."
                    });
                    return;
                }
                localSessions = context.RequestServices
                    .GetRequiredService<PosLocalSessionAccessor>();
                localSessions.Current = userSession;
            }
            try
            {
                await next(context);
            }
            catch (PosLocalApprovalException error)
            {
                context.Response.StatusCode = error.Code == "ApprovalRequired"
                    ? StatusCodes.Status428PreconditionRequired
                    : StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    code = error.Code,
                    detail = error.Message,
                    permissionResource = error.PermissionResource
                });
            }
            catch (InvalidOperationException error)
                when (string.Equals(
                    error.Message,
                    "The sale was already issued and is locked until its receipt is printed.",
                    StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(new
                {
                    code = "IssuedPendingPrint",
                    detail = "La factura ya fue emitida y está pendiente de imprimir la tirilla. Presiona F1 para reintentar la impresión."
        });
            }
            finally
            {
                if (localSessions is not null) localSessions.Current = null;
            }
        });

        var edge = app.MapGroup("/edge/v1");
        edge.MapPosPeripheralEndpoints();
        MapEnrollmentAndEvents(edge, app.Logger, enrolled: true);
        edge.MapPost("/enrollment/restart", (
            HttpContext context,
            PosEdgeEnrollmentStore enrollments,
            PosEdgeHostRestart restart) =>
        {
            enrollments.Clear();
            RestartAfterResponse(context, restart);
            return Results.Accepted();
        });
        edge.MapPost("/auth/login", async (
            PosLocalLoginRequest request,
            PosEdgeAuthenticationService authentication,
            CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await authentication.LoginAsync(request, ct));
            }
            catch (PosLocalLoginException error)
            {
                var status = error.Code == "Locked"
                    ? StatusCodes.Status423Locked
                    : error.Code == "IdentityUnavailable"
                        ? StatusCodes.Status503ServiceUnavailable
                        : StatusCodes.Status401Unauthorized;
                return Results.Json(
                    new { code = error.Code, detail = error.Message },
                    statusCode: status);
            }
        });
        edge.MapGet("/cash-movement-reasons", async (
            string? direction,
            PosCashMovementStore store,
            PosEdgeRuntimeContext context,
            CancellationToken ct) =>
        {
            if (!CashMovementDirections.IsSupported(direction ?? string.Empty))
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    [nameof(direction)] = ["La direccion debe ser In u Out."]
                });
            return Results.Ok(await store.ListReasonsAsync(
                context.BusinessId.Value, direction!, ct));
        });
        edge.MapPost("/cash-movements", async (
            QueueLocalCashMovementRequest request,
            PosCashMovementStore store,
            PosSynchronizationSignal synchronization,
            PosEdgeRuntimeContext context,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            try
            {
                var user = sessions.Required();
                var acceptance = await store.QueueAsync(
                    context.BusinessId.Value,
                    user.WorkSessionId,
                    user.UserId,
                    request,
                    ct);
                synchronization.Signal(PosSynchronizationTrigger.LocalOutbox);
                return Results.Accepted(
                    "/edge/v1/cash-movements/" + request.DocumentId.ToString("D"),
                    acceptance);
            }
            catch (ArgumentException exception)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    [nameof(request)] = [exception.Message]
                });
            }
        });

        edge.MapPost("/approvals", async (
            CreatePosApprovalRequest request,
            PosRemoteApprovalClient approvals,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            var user=sessions.Required();
            if(request.BusinessId!=runtime.BusinessId.Value || request.DeviceId!=runtime.DeviceId.Value ||
               request.WorkSessionId!=user.WorkSessionId)
                return Results.BadRequest(new { code="InvalidScope", detail="La solicitud no coincide con el contexto local." });
            try
            {
                return Results.Ok(await approvals.CreateAsync(
                    user, request.DraftId, request.LineId, request.PermissionResource, request.ContextJson, ct));
            }
            catch (PosRemoteApprovalException exception)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status409Conflict,
                    title: exception.Code);
            }
        });
        edge.MapPost("/work-sessions/current", async (
            PosLocalSessionAccessor sessions,
            PosLocalIdentityStore identities,
            PosLocalWorkSessionStore workSessions,
            PosEnrollmentSessionCompleter enrollmentCompletion,
            PosSynchronizationSignal synchronization,
            CancellationToken ct) =>
        {
            var authenticated = sessions.Required();
            var active = await workSessions.OpenOrResumeAsync(
                authenticated.UserId, ct);
            if (authenticated.WorkSessionId != active.WorkSessionId)
                await identities.AssignWorkSessionAsync(
                    authenticated.SessionId, active.WorkSessionId, ct);
            await enrollmentCompletion.AcknowledgeAsync(
                authenticated.UserId, ct);
            if (active.CreatedNow)
                synchronization.Signal(PosSynchronizationTrigger.LocalOutbox);
            return Results.Ok(authenticated with
            {
                WorkSessionId = active.WorkSessionId
            });
        });
        edge.MapGet("/approvals/{approvalRequestId:guid}", async (
            Guid approvalRequestId,
            PosRemoteApprovalClient approvals,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await approvals.GetAsync(
                    approvalRequestId, sessions.Required(), ct));
            }
            catch (PosRemoteApprovalException exception)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status409Conflict,
                    title: exception.Code);
            }
        });
        edge.MapGet("/auth/session", (
            PosLocalSessionAccessor sessions) =>
            Results.Ok(sessions.Required()));
        edge.MapPost("/auth/logout", async (
            HttpContext http,
            PosEdgeAuthenticationService authentication,
            CancellationToken ct) =>
        {
            await authentication.LogoutAsync(
                http.Request.Headers["X-Auraly-User-Session"].ToString(), ct);
            return Results.NoContent();
        });
        edge.MapPost("/synchronization/refresh", async (
            PosSynchronizationSignal synchronization,
            PosCatalogStore catalog,
            CancellationToken ct) =>
        {
            await catalog.SetPreparationPausedAsync(false, ct);
            synchronization.Signal(PosSynchronizationTrigger.All | PosSynchronizationTrigger.Manual);
            return Results.Accepted();
        });
        edge.MapPost(PosDesktopChannel.RetryConnectionRoute, (
            HttpContext context, PosSynchronizationSignal synchronization, PosPushConnectionState push) =>
        {
            if (!IsMonitorRequest(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            synchronization.OnConnectivityAvailable(push.IsConnected, manual: true);
            return Results.Accepted();
        });
        edge.MapGet("/synchronization/events", async (
            int? take,
            PosSynchronizationEventLog events,
            PosLocalIdentityStore identities,
            HttpContext http,
            CancellationToken ct) =>
        {
            var user = await identities.ResolveAsync(
                http.Request.Headers["X-Auraly-User-Session"].ToString(), ct);
            if (user is null)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(events.Read(take ?? 100));
        });
        edge.MapPost("/auth/complete-enrollment", async (
            PosEnrollmentSessionCompleter completer,
            PosUiStateSignal uiState,
            CancellationToken ct) =>
        {
            try
            {
                var session = await completer.CompleteAsync(ct);
                uiState.Publish();
                return Results.Ok(session);
            }
            catch (PosLocalLoginException error)
            {
                var status = error.Code == "IdentityUnavailable"
                    ? StatusCodes.Status409Conflict
                    : StatusCodes.Status401Unauthorized;
                return Results.Json(
                    new { code = error.Code, detail = error.Message },
                    statusCode: status);
            }
        });
        edge.MapGet("/health", async (
            HttpContext http,
            PosServerConnectionState server,
            PosPushConnectionState push,
            PosWorkstationIdentity workstation,
            PosEdgeEnrollmentStore enrollments,
            PosCatalogStore catalog,
            PosLocalIdentityStore identities,
            PosEdgeSaleStore sales,
            PosCashMovementStore cashMovements,
            PosOfflineWorkSessionClosureStore closures,
            PosCustomerOutboxStore customers,
            PosFiscalRuntimeSettings fiscalRuntime,
            PosSynchronizationState synchronizationState,
            TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            var catalogStatus = await catalog.StatusAsync(ct);
            var identitySnapshotReady = await identities.HasIdentitySnapshotAsync(ct);
            var syncStatus = synchronizationState.Current;
            var saleOutbox = await sales.ReadOutboxStatusAsync(ct);
            var cashOutbox = await cashMovements.ReadOutboxStatusAsync(ct);
            var closureOutbox = await closures.ReadStatusAsync(ct);
            var customerOutbox = await customers.ReadStatusAsync(ct);
            var pendingSynchronizationCount =
                saleOutbox.PendingCount + cashOutbox.PendingCount + closureOutbox.PendingCount +
                customerOutbox.PendingCount;
            var oldestPendingSynchronizationAt = new[]
                {
                    saleOutbox.OldestPendingAt,
                    cashOutbox.OldestPendingAt,
                    closureOutbox.OldestPendingAt,
                    customerOutbox.OldestPendingAt
                }
                .Where(value => value is not null)
                .Min();
            var storedSynchronizationError = closureOutbox.LastError
                ?? cashOutbox.LastError
                ?? customerOutbox.LastError
                ?? saleOutbox.LastError
                ?? syncStatus.LastError;
            var lastSynchronizationError = syncStatus.LastError
                ?? PosSynchronizationFailurePresenter.StoredError(storedSynchronizationError);
            var user = await identities.ResolveAsync(
                http.Request.Headers["X-Auraly-User-Session"].ToString(), ct);
            // The enrollment handoff may open the initial local session, but the
            // workstation is not prepared until every authorized offline identity
            // and permission has been committed to the durable projection.
            var identityReady = identitySnapshotReady;
            var fiscalWarnings = await sales.GetFiscalWarningsAsync(
                runtime.DeviceId, timeProvider.GetUtcNow(), ct);
            var fiscalPreview = await sales.PreviewNextFiscalNumberAsync(
                runtime.DeviceId, timeProvider.GetUtcNow(), ct);
            var status = !identityReady
                ? "IdentitySynchronizing"
                : catalogStatus.Status != "Ready"
                    ? "Synchronizing"
                    : user is null
                        ? "LoginRequired"
                        : "Ready";
            var workspaceConfiguration = await catalog.WorkspaceConfigurationAsync(ct);
            var costCenter = runtime.CostCenter;
            return Results.Ok(new
            {
                status,
                serverConnected = server.IsConnected,
                pushConnected = push.IsConnected,
                deviceSeriesCode = workstation.DeviceSeriesCode,
                businessId = runtime.BusinessId.Value,
                warehouseId = runtime.WarehouseId.Value,
                costCenterId = costCenter.CostCenterId,
                costCenterName = costCenter.CostCenterName,
                pointOfSaleMode = workspaceConfiguration.Mode,
                timeZone = workspaceConfiguration.TimeZone,
                businessName = workstation.BusinessName,
                warehouseName = workstation.WarehouseName,
                warehouseAllowsNegativeStockSales = runtime.WarehouseAllowsNegativeStock,
                userDisplayName = user?.DisplayName ?? string.Empty,
                userId = user?.UserId,
                workSessionId = user is null || user.WorkSessionId == Guid.Empty
                    ? (Guid?)null
                    : user.WorkSessionId,
                deviceId = runtime.DeviceId.Value,
                fiscalReady = fiscalPreview.IsAvailable && fiscalRuntime.Current?.Series.SeriesId == fiscalPreview.SeriesId,
                fiscalWarnings,
                permissions = user?.Permissions ?? Array.Empty<string>(),
                identityReady,
                sellerSelectionAvailable = true,
                orderHeaderAvailable = true,
                initialEnrollmentSessionAvailable =
                    enrollments.Load()?.InitialOfflineAccess is not null,
                catalogStatus = catalogStatus.Status,
                catalogCursor = catalogStatus.Cursor,
                catalogUpdatedAt = catalogStatus.UpdatedAt,
                catalogProcessedProducts = catalogStatus.ProcessedProducts,
                catalogTotalProducts = catalogStatus.TotalProducts,
                catalogProgressPercent = catalogStatus.TotalProducts > 0
                    ? Math.Min(100, (int)Math.Floor(
                        catalogStatus.ProcessedProducts * 100d / catalogStatus.TotalProducts))
                    : catalogStatus.Status == "Ready" ? 100 : (int?)null,
                preparationStage = !identityReady
                    ? "Identity"
                    : catalogStatus.Status == "Bootstrapping"
                        ? "Catalog"
                        : catalogStatus.Status != "Ready"
                            ? "CatalogStarting"
                            : "Finalizing",
                preparationCompletedSteps = (identityReady ? 1 : 0) +
                    (catalogStatus.Status == "Ready" ? 1 : 0) +
                    (user is not null ? 1 : 0),
                preparationTotalSteps = 3,
                preparationCanResume = catalogStatus.Status == "Bootstrapping",
                synchronizationStages = syncStatus.ActiveStages,
                failedSynchronizationStage = syncStatus.FailedStage,
                synchronizationInProgress = syncStatus.IsSynchronizing,
                automaticRetryScheduled = syncStatus.AutomaticRetryScheduled,
                automaticRetryAttempt = syncStatus.AutomaticRetryAttempt,
                lastSynchronizationAt = syncStatus.LastSuccessfulAt ?? catalogStatus.UpdatedAt,
                lastSynchronizationFailed = syncStatus.LastAttemptFailed,
                pendingSynchronizationCount,
                oldestPendingSynchronizationAt,
                lastSynchronizationError
            });
        });
        edge.MapGet("/cost-centers", async (HttpContext http, PosOrdersServerClient server,
            PosLocalSessionAccessor sessions, CancellationToken ct) =>
        {
            var user = sessions.Required();
            if (!user.Permissions.Contains(CommercePermissionCodes.SalesCreate)) return Results.Forbid();
            return await ServerOrderResult(() => server.SendConfigurationAsync(HttpMethod.Get,
                $"api/pos/v1/accounting/cost-centers{http.Request.QueryString}", null, user, ct));
        });
        edge.MapPut("/configuration/cost-center", async (SelectPosCostCenterRequest request,
            PosOrdersServerClient server, PosEdgeEnrollmentStore enrollment, PosEdgeRuntimeContext runtime,
            PosLocalSessionAccessor sessions, CancellationToken ct) =>
        {
            var user = sessions.Required();
            if (!user.Permissions.Contains(CommercePermissionCodes.SalesCreate)) return Results.Forbid();
            return await ServerOrderResult(async () =>
            {
                // A new explicit choice must be active in the canonical tenant catalog.
                // The protected choice, rather than browser state, is used for offline issuance.
                string? label=null;
                if (request.CostCenterId is { } id)
                {
                    var selected = await server.SendConfigurationAsync(HttpMethod.Get,
                        $"api/pos/v1/accounting/cost-centers?ids={id:D}&pageSize=1&isActive=true", null, user, ct);
                    var items=selected.GetProperty("items");
                    if (items.GetArrayLength()!=1 || items[0].GetProperty("costCenterId").GetGuid()!=id)
                        throw new PosOrdersServerException(400,"InvalidCostCenter","El centro de costo no está activo en esta empresa.");
                    label=items[0].GetProperty("code").GetString()+" · "+items[0].GetProperty("name").GetString();
                }
                var center = new PosCostCenterConfiguration(request.CostCenterId,label);
                if (!enrollment.TryUpdatePackage(package => package.DeviceId==runtime.DeviceId.Value && package.TenantId==runtime.TenantId.Value &&
                    package.BusinessId==runtime.BusinessId.Value && package.WarehouseId==runtime.WarehouseId.Value
                    ? package with { CostCenterId=center.CostCenterId, CostCenterName=center.CostCenterName } : null,
                    package=>runtime.ApplyCostCenter(new(package.CostCenterId,package.CostCenterName))))
                    throw new PosOrdersServerException(409,"ProtectedConfigurationUnavailable","No fue posible guardar el centro de costo en la configuración protegida de esta caja.");
                return JsonSerializer.SerializeToElement(center, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            });
        });
        edge.MapGet("/drafts/active", async (
            PosDraftStore drafts,
            PosEdgeRuntimeContext context,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
            Results.Ok(await drafts.GetOrCreateActiveAsync(
                context.ScopeFor(sessions.Required()), ct)));
        edge.MapGet("/invoice-charges", async (int? page, PosCatalogStore catalog,
            PosEdgeRuntimeContext context, PosLocalSessionAccessor sessions, CancellationToken ct) =>
        {
            if (!sessions.Required().Permissions.Contains(CommercePermissionCodes.SalesCreate)) return Results.Forbid();
            if (page is < 1 or > 1000000) return Results.BadRequest(new { detail = "Página no válida." });
            return Results.Ok(await catalog.InvoiceChargesAsync(context.BusinessId.Value, page ?? 1, ct));
        });
        edge.MapPut("/drafts/{draftId:guid}/charges/{appliedChargeId:guid}", async (
            Guid draftId, Guid appliedChargeId, InvoiceChargeDraftRequest request, PosDraftStore drafts,
            PosEdgeRuntimeContext context, PosLocalSessionAccessor sessions, CancellationToken ct) =>
        {
            var session = sessions.Required();
            if (!session.Permissions.Contains(CommercePermissionCodes.SalesCreate)) return Results.Forbid();
            if (appliedChargeId != request.AppliedChargeId) return Results.BadRequest();
            try { return Results.Ok(await drafts.SaveChargeAsync(context.ScopeFor(session), new(draftId), request, ct)); }
            catch (InvoiceChargeValidationException error) { return Results.BadRequest(new { detail = error.Message }); }
            catch (InvoiceChargeConflictException error) { return Results.Conflict(new { detail = error.Message }); }
        });
        edge.MapDelete("/drafts/{draftId:guid}/charges/{appliedChargeId:guid}", async (
            Guid draftId, Guid appliedChargeId, PosDraftStore drafts, PosEdgeRuntimeContext context,
            PosLocalSessionAccessor sessions, CancellationToken ct) =>
        {
            var session = sessions.Required();
            if (!session.Permissions.Contains(CommercePermissionCodes.SalesCreate)) return Results.Forbid();
            return Results.Ok(await drafts.RemoveChargeAsync(context.ScopeFor(session), new(draftId), appliedChargeId, ct));
        });
        edge.MapGet("/catalog/categories", async (PosCatalogStore catalog, CancellationToken ct) =>
            Results.Ok(await catalog.CategoriesAsync(ct)));
        edge.MapGet("/catalog/products", async (
            string? search, Guid? categoryId, Guid? familyProductId,
            int? skip,
            int? take,
            Guid? customerId,
            bool? publicPriceOnly,
            PosDraftStore drafts, PosEdgeRuntimeContext context, PosLocalSessionAccessor sessions,
            PosCatalogStore catalog,
            CancellationToken ct) =>
        {
            var pageSize = Math.Clamp(take ?? 50, 1, 50);
            var offset = Math.Max(skip ?? 0, 0);
            var values = (await catalog.SearchAsync(
                search ?? string.Empty,
                offset,
                pageSize + 1,
                ct, categoryId, familyProductId)).ToArray();
            var hasMore = values.Length > pageSize;
            var visible = values.Take(pageSize).ToArray();
            if (publicPriceOnly == true)
            {
                return Results.Ok(new
                {
                    items = visible.Select(value => new
                    {
                        value.ProductId, value.ProductCode, value.Reference, value.Name,
                        value.BaseUnitCode, value.TaxCode, value.TaxRate,
                        unitPrice = value.UnitPrice, value.CurrencyCode, value.IsActive,
                        value.IsWeighable, value.AllowsFractionalSale,
                        priceSource = "Base", promotionDiscount = 0m, value.ProductCategoryId,value.CategoryName,
                        value.Presentation,imageUrl=value.Presentation?.ImageUrl
                    }).ToArray(),
                    hasMore,
                    nextOffset = hasMore ? offset + pageSize : (int?)null
                });
            }
            var resolutions = await catalog.ResolvePricesAsync(
                visible.Select(value => new PosPriceLineRequest(
                    value.ProductId.ToString("D"), value.ProductId, 1m)).ToArray(),
                customerId,
                ct,
                independentLines: true, selectedChannelId: await drafts.ActivePriceChannelAsync(context.ScopeFor(sessions.Required()), ct));
            var priced = new List<object>(visible.Length);
            foreach (var value in visible)
            {
                var resolved = resolutions[value.ProductId.ToString("D")];
                priced.Add(new {
                    value.ProductId,value.ProductCode,value.Reference,value.Name,value.BaseUnitCode,
                    value.TaxCode,value.TaxRate,unitPrice=resolved.Amount,resolved.CurrencyCode,
                    value.IsActive,value.IsWeighable,value.AllowsFractionalSale,priceSource=resolved.Source,
                    promotionDiscount=resolved.PromotionDiscount,value.ProductCategoryId,value.CategoryName,
                    value.Presentation,imageUrl=value.Presentation?.ImageUrl
                });
            }
            return Results.Ok(new
            {
                items = priced,
                hasMore,
                nextOffset = hasMore ? offset + pageSize : (int?)null
            });
        });
        edge.MapGet("/catalog/products/{productId:guid}/warehouse-availability", async (
            Guid productId,
            PosProductAvailabilityServerClient availability,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            const string inventoryAvailabilityRead = "pos.inventory.availability.read";
            const string businessesRead = "businesses.read";
            var user = sessions.Required();
            if (!user.Permissions.Contains(inventoryAvailabilityRead)) return Results.Forbid();
            try
            {
                return Results.Ok(await availability.GetAsync(
                    productId, user.Permissions.Contains(businessesRead), ct));
            }
            catch (HttpRequestException exception)
            {
                return Results.Problem(
                    "No fue posible consultar las existencias del servidor.",
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    extensions: new Dictionary<string, object?> { ["remoteStatus"] = exception.StatusCode });
            }
        });
        edge.MapGet("/reference-options/{catalogCode}", async (
            string catalogCode,
            PosCatalogStore catalog,
            CancellationToken ct) =>
            Results.Ok(await catalog.ReferenceOptionsAsync(catalogCode, ct)));
        edge.MapGet("/settlement-configuration", async (
            PosCatalogStore catalog,
            CancellationToken ct) =>
            Results.Ok(await catalog.SettlementConfigurationAsync(ct)));
        edge.MapGet("/payment-methods", async (int? page,int? pageSize,string? search,string? methodCode,string? excludeMethodCode,
            PosCatalogStore catalog,CancellationToken ct) =>
        {
            try { return Results.Ok(await catalog.PaymentMethodsPageAsync(
                new Auraly.Contracts.Catalog.PaymentMethodQuery(page??1,pageSize??10,search,Usage:"Sales",MethodCode:methodCode,ExcludeMethodCode:excludeMethodCode),ct)); }
            catch(ArgumentException error) { return Results.Problem(error.Message,statusCode:400); }
            catch(InvalidDataException error) { return Results.Problem(error.Message,statusCode:409); }
        });
        edge.MapGet("/sellers", async (string? search, int? skip, int? take,
            PosCatalogStore catalog, PosLocalSessionAccessor sessions, CancellationToken ct) =>
        {
            if (!sessions.Required().Permissions.Contains(CommercePermissionCodes.SalesCreate)) return Results.Forbid();
            try { return Results.Ok(await catalog.SearchSellersAsync(search, skip ?? 0, take ?? 20, ct)); }
            catch(ArgumentException) { return Results.Problem("La página solicitada de vendedores no es válida.",statusCode:400); }
            catch(InvalidOperationException error) { return Results.Problem(error.Message,statusCode:409); }
        });
        edge.MapGet("/price-channels", async (string? search, int skip, int take,
            PosCatalogStore catalog, PosLocalSessionAccessor sessions, CancellationToken ct) =>
        {
            var user = sessions.Required();
            if (!user.Permissions.Contains(CommercePermissionCodes.SalesCreate) ||
                !user.Permissions.Contains(CommercePermissionCodes.SalesSelectPriceChannel)) return Results.Forbid();
            try { return Results.Ok(await catalog.SearchPriceChannelsAsync(search, skip, take, ct)); }
            catch (ArgumentException error) { return Results.Problem(error.Message,statusCode:400); }
        });
        edge.MapPut("/drafts/{draftId:guid}/price-channel", async (Guid draftId, SelectSalesPriceChannelRequest request,
            PosDraftPricingService pricing, PosEdgeRuntimeContext context, PosLocalSessionAccessor sessions, CancellationToken ct) =>
        {
            var user = sessions.Required();
            if (!user.Permissions.Contains(CommercePermissionCodes.SalesCreate) ||
                !user.Permissions.Contains(CommercePermissionCodes.SalesSelectPriceChannel)) return Results.Forbid();
            try { return Results.Ok(await pricing.SelectPriceChannelAsync(context.ScopeFor(user), new(draftId), request.PriceChannelId, ct)); }
            catch (UnauthorizedAccessException error) { return Results.Problem(error.Message,statusCode:403); }
            catch (InvalidOperationException error) { return Results.Problem(error.Message,statusCode:409); }
        });
        edge.MapPut("/drafts/{draftId:guid}/observation", async (Guid draftId, SetOrderObservationRequest request,
            PosDraftStore drafts, PosEdgeRuntimeContext context, PosLocalSessionAccessor sessions, CancellationToken ct) =>
        {
            var user = sessions.Required();
            if (!user.Permissions.Contains(CommercePermissionCodes.SalesCreate)) return Results.Forbid();
            try { return Results.Ok(await drafts.SetObservationAsync(context.ScopeFor(user),new(draftId),request.Observation,ct)); }
            catch (ArgumentException error) { return Results.Problem(error.Message,statusCode:400); }
            catch (UnauthorizedAccessException error) { return Results.Problem(error.Message,statusCode:403); }
            catch (InvalidOperationException error) { return Results.Problem(error.Message,statusCode:409); }
        });
        edge.MapPut("/drafts/{draftId:guid}/seller", async (Guid draftId, SelectSellerRequest request,
            PosCatalogStore catalog, PosDraftStore drafts, PosEdgeRuntimeContext context,
            PosLocalSessionAccessor sessions, CancellationToken ct) =>
        {
            var user = sessions.Required();
            if (!user.Permissions.Contains(CommercePermissionCodes.SalesCreate)) return Results.Forbid();
            var seller = request.SellerId is { } id ? await catalog.GetSellerAsync(id, ct) : null;
            if (request.SellerId.HasValue && seller is not { IsActive:true })
                return Results.BadRequest(new { detail="El vendedor no está activo en los datos de esta caja. Actualiza los datos." });
            try { return Results.Ok(await drafts.SelectSellerAsync(context.ScopeFor(user), new DraftId(draftId),
                seller?.SellerId, seller?.Name, ct)); }
            catch(UnauthorizedAccessException error) { return Results.Problem(error.Message,statusCode:403); }
            catch(InvalidOperationException error) { return Results.Problem(error.Message,statusCode:409); }
        });
        edge.MapGet("/customers", async (
            string? search,
            int? skip,
            int? take,
            PosCatalogStore catalog,
            CancellationToken ct) =>
        {
            var pageSize = Math.Clamp(take ?? 50, 1, 50);
            var offset = Math.Max(skip ?? 0, 0);
            var values = (await catalog.SearchCustomersAsync(
                search ?? string.Empty,
                offset,
                pageSize + 1,
                ct)).ToArray();
            var hasMore = values.Length > pageSize;
            return Results.Ok(new
            {
                items = values.Take(pageSize).Select(PosCustomerView.From),
                hasMore,
                nextOffset = hasMore ? offset + pageSize : (int?)null
            });
        });
        edge.MapGet("/customers/geography/countries", async (
            PosCustomerServerClient server,
            CancellationToken ct) => Results.Ok(await server.CountriesAsync(ct)));
        edge.MapGet("/customers/geography/countries/{countryId:guid}/divisions", async (
            Guid countryId,
            PosCustomerServerClient server,
            CancellationToken ct) => Results.Ok(await server.DivisionsAsync(countryId, ct)));
        edge.MapGet("/customers/geography/divisions/{divisionId:guid}/cities", async (
            Guid divisionId,
            PosCustomerServerClient server,
            CancellationToken ct) => Results.Ok(await server.CitiesAsync(divisionId, ct)));
        edge.MapPost("/customers", async (
            PosCreateCustomerInput request,
            PosCustomerOutboxStore customers,
            PosLocalSessionAccessor sessions,
            PosSynchronizationSignal synchronization,
            PosSynchronizationEventLog events,
            CancellationToken ct) =>
        {
            var user = sessions.Required();
            if (!user.Permissions.Contains(PartyPermissionCodes.PosCustomerCreate))
                return Results.Forbid();
            var customer = await customers.QueueAsync(request, user.WorkSessionId, ct);
            events.Record("Success", "Cliente", $"Cliente creado localmente: {customer.Name}",
                customer.Identification);
            synchronization.Signal(PosSynchronizationTrigger.LocalOutbox);
            return Results.Accepted(
                $"/edge/v1/customers/{customer.CustomerId:D}",
                PosCustomerView.From(customer));
        });
        edge.MapGet("/customers/{customerId:guid}", async (
            Guid customerId,
            Guid? partySiteId,
            PosCatalogStore catalog,
            CancellationToken ct) =>
        {
            var customer = await catalog.GetCustomerAsync(customerId, ct);
            if (customer is null) return Results.NotFound();
            var site = partySiteId is { } selectedSiteId
                ? customer.Sites?.SingleOrDefault(value => value.PartySiteId == selectedSiteId)
                : customer.Sites?.FirstOrDefault(value => value.IsPrimary) ?? customer.Sites?.FirstOrDefault();
            return site is null
                ? Results.NotFound()
                : Results.Ok(PosCustomerView.From(customer with
                {
                    PartySiteId = site.PartySiteId,
                    SiteName = site.Name,
                    SiteAddress = site.AddressLine
                }));
        });
        edge.MapGet("/sales", async (
            string? search,
            int? skip,
            int? take,
            PosEdgeSaleStore sales,
            CancellationToken ct) =>
        {
            var pageSize = Math.Clamp(take ?? 50, 1, 50);
            var offset = Math.Max(skip ?? 0, 0);
            var values = (await sales.SearchIssuedSalesAsync(
                search ?? string.Empty,
                offset,
                pageSize + 1,
                ct)).ToArray();
            var hasMore = values.Length > pageSize;
            return Results.Ok(new
            {
                items = values.Take(pageSize),
                hasMore,
                nextOffset = hasMore ? offset + pageSize : (int?)null
            });
        });

        edge.MapPost("/server-history/parties/role-options", (SearchOnlineSalesHistoryRoleOptionsRequest request,
            PosSalesHistoryServerClient server, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            ServerHistoryResult(() => server.SearchRoleOptionsAsync(request,RequiredSalesHistoryUser(sessions),ct)));
        edge.MapPost("/server-history/customers/search", async (
            SearchOnlineSalesHistoryOptionsRequest request,
            PosSalesHistoryServerClient server,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
            await ServerHistoryResult(() => server.SearchCustomersAsync(
                request,
                RequiredSalesHistoryUser(sessions),
                ct)));
        edge.MapPost("/server-history/products/search", async (
            SearchOnlineSalesHistoryOptionsRequest request,
            PosSalesHistoryServerClient server,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
            await ServerHistoryResult(() => server.SearchProductsAsync(
                request,
                RequiredSalesHistoryUser(sessions),
                ct)));
        edge.MapPost("/server-history/sales/search", async (
            SearchOnlineSalesIssuedSalesRequest request,
            PosSalesHistoryServerClient server,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
            await ServerHistoryResult(() => server.SearchSalesAsync(
                request,
                RequiredSalesHistoryUser(sessions),
                ct)));
        edge.MapPost("/server-history/sales/{documentId:guid}/receipt", async (
            Guid documentId,
            OnlineSalesHistoryContext request,
            PosSalesHistoryServerClient server,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
            await ServerHistoryResult(() => server.GetReceiptAsync(
                documentId,
                request,
                RequiredSalesHistoryUser(sessions),
                ct)));
        edge.MapPost("/server-history/sales/{documentId:guid}/reprint-audit", async (
            Guid documentId,
            OnlineSalesHistoryContext request,
            PosSalesHistoryServerClient server,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
            await ServerHistoryResult(async () =>
            {
                await server.RecordReprintAsync(
                    documentId, request, RequiredSalesHistoryUser(sessions), ct);
                return Results.NoContent();
            }));

        edge.MapPost("/server-returns/search", async (JsonElement request,
            PosSalesReturnServerClient server, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerReturnResult(() => server.SearchAsync(request,
                RequiredSalesReturnUser(sessions), ct)));
        edge.MapPost("/server-returns/sales/{documentId:guid}", async (Guid documentId,
            JsonElement request, PosSalesReturnServerClient server,
            PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerReturnResult(() => server.GetAsync(documentId, request,
                RequiredSalesReturnUser(sessions), ct)));
        edge.MapPost("/server-returns/history", async (JsonElement request,
            PosSalesReturnServerClient server, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerReturnResult(() => server.HistoryAsync(request, sessions.Required(), ct)));
        edge.MapPost("/server-returns/history/{returnId:guid}", async (Guid returnId, JsonElement request,
            PosSalesReturnServerClient server, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerReturnResult(() => server.DetailAsync(returnId, request, sessions.Required(), ct)));
        edge.MapPost("/server-returns/customers", async (JsonElement request,
            PosSalesReturnServerClient server, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerReturnResult(() => server.CustomersAsync(request, sessions.Required(), ct)));
        edge.MapPost("/server-returns/bootstrap", async (JsonElement request,
            PosSalesReturnServerClient server, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerReturnResult(() => server.BootstrapAsync(request,
                RequiredSalesReturnUser(sessions), ct)));
        edge.MapPost("/server-returns/confirm", async (JsonElement request,
            PosSalesReturnServerClient server, PosLocalSessionAccessor sessions,
            PosOfflineWorkSessionClosureStore closureStore, CancellationToken ct) =>
            await ServerReturnResult(async () =>
            {
                var user = RequiredSalesReturnUser(sessions);
                if (!request.TryGetProperty("returnId", out var returnValue) ||
                    !Guid.TryParse(returnValue.GetString(), out var returnId) || returnId == Guid.Empty)
                    throw new PosSalesReturnServerException(400, "InvalidReturnId",
                        "La devolución requiere un identificador válido.");
                var isRefund = request.TryGetProperty("economicResolution", out var resolution) &&
                    resolution.GetString() == "Refund";
                decimal localAmount = 0;
                if (isRefund && (!request.TryGetProperty("localRefundAmount", out var amountValue) ||
                    !amountValue.TryGetDecimal(out localAmount) || localAmount <= 0))
                    throw new PosSalesReturnServerException(400, "MissingLocalRefundAmount",
                        "La devolución requiere el valor de reintegro para guardarse primero en la caja local.");
                if (!isRefund) return await server.ConfirmAsync(request, user, ct);
                var method = request.GetProperty("refundMethodCode").GetString() ?? "";
                var inserted = await closureStore.PrepareRefundAsync(new PosLocalWorkSessionRefund(
                    returnId, user.WorkSessionId, method, localAmount), ct);
                try { return await server.ConfirmAsync(request, user, ct); }
                catch (Exception error) when (inserted &&
                    (error is HttpRequestException or OperationCanceledException ||
                     error is PosSalesReturnServerException { Code: not "InvalidReturnAcceptance" }))
                {
                    await closureStore.RemoveRefundAsync(
                        returnId, user.WorkSessionId, CancellationToken.None);
                    throw;
                }
            }));

        edge.MapGet("/orders", async (HttpContext http, PosOrdersServerClient server,
            PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerOrderResult(() => server.SendAsync(HttpMethod.Get,
                $"api/commerce/v1/orders{http.Request.QueryString}", null,
                RequiredOrderUser(sessions, OrderPermissionCodes.Read), ct)));
        edge.MapGet("/orders/{orderId:guid}", async (Guid orderId,
            PosOrdersServerClient server, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerOrderResult(() => server.SendAsync(HttpMethod.Get,
                $"api/commerce/v1/orders/{orderId:D}", null,
                RequiredOrderUser(sessions, OrderPermissionCodes.Read), ct)));
        edge.MapPost("/orders/print-batch", async (JsonElement request,
            PosOrdersServerClient server, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerOrderResult(() => server.SendAsync(HttpMethod.Post,
                "api/commerce/v1/orders/print-batch", request,
                RequiredOrderUser(sessions, OrderPermissionCodes.Read), ct)));
        edge.MapPost("/orders/invoice/credit-validation", async (JsonElement request,
            PosOrdersServerClient server, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerOrderResult(() => server.SendAsync(HttpMethod.Post,
                "api/commerce/v1/orders/invoice/credit-validation", request,
                RequiredOrderInvoiceUser(sessions), ct)));
        edge.MapPost("/orders/invoice", async (HttpContext http, InvoiceOrdersRequest request,
            PosOrdersServerClient server, PosEdgeRuntimeContext runtime,
            PosLocalSessionAccessor sessions, PosEdgeSaleStore sales,
            PosLocalWorkSessionStore workSessions, TimeProvider time,
            ILogger<PosOrdersServerClient> logger, CancellationToken ct) =>
            await ServerOrderResult(() => server.InvoiceAsync(
                request with { CostCenterId = runtime.CostCenter.CostCenterId },
                RequiredOrderInvoiceUser(sessions), http.Request.Headers["Idempotency-Key"],
                sales, workSessions, time, logger, ct)));
        edge.MapPost("/orders/invoice/retry", async (
            PosOrdersServerClient server, PosLocalSessionAccessor sessions, PosEdgeSaleStore sales,
            PosLocalWorkSessionStore workSessions, TimeProvider time,
            ILogger<PosOrdersServerClient> logger, CancellationToken ct) =>
            await ServerOrderResult(async () =>
            {
                var response = await server.InvoiceAsync(null, RequiredOrderInvoiceUser(sessions), null,
                    sales, workSessions, time, logger, ct);
                return new
                {
                    failedCount = response?.Status == "CreditRejected" ? response.RequestedCount : response?.FailedCount ?? 0
                };
            }));
        edge.MapPost("/orders", async (JsonElement request,
            PosOrdersServerClient server, PosCustomerOutboxUploader customers,
            PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerOrderResult(async () =>
            {
                var user = RequiredOrderUser(sessions, OrderPermissionCodes.Create);
                await EnsureOrderCustomerUploadedAsync(request, customers, ct);
                return await server.SendAsync(HttpMethod.Post,
                    "api/commerce/v1/seller-orders", request, user, ct);
            }));
        edge.MapPut("/orders/{orderId:guid}", async (Guid orderId, JsonElement request,
            PosOrdersServerClient server, PosCustomerOutboxUploader customers,
            PosDraftStore drafts, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerOrderResult(async () =>
            {
                var user = RequiredOrderUser(sessions, OrderPermissionCodes.Update, OrderPermissionCodes.Review);
                await EnsureOrderCustomerUploadedAsync(request, customers, ct);
                try
                {
                    return await server.SendAsync(HttpMethod.Put,
                        $"api/commerce/v1/seller-orders/{orderId:D}", request, user, ct);
                }
                catch (PosOrdersServerException error) when (error.Code == OrderRecoveryLostException.Code)
                {
                    if (request.TryGetProperty("orderRecoveryClaimId", out var claim) &&
                        claim.ValueKind == JsonValueKind.String && claim.TryGetGuid(out var claimId))
                        await drafts.DiscardReleasedOrderAsync(claimId, ct, user.WorkSessionId, user.UserId);
                    throw;
                }
            }));
        edge.MapPost("/orders/{orderId:guid}/recover", async (Guid orderId,
            PosOrdersServerClient server, PosDraftStore drafts,
            PosEdgeRuntimeContext context, PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerOrderResult(async () =>
            {
                var user = RequiredOrderUser(sessions, OrderPermissionCodes.Recover);
                var json = await server.SendAsync(HttpMethod.Post,
                    $"api/commerce/v1/orders/{orderId:D}/prepare-edge-recovery",
                    JsonSerializer.SerializeToElement(new { workSessionId = user.WorkSessionId,
                        userId = user.UserId, guardedCheckout = true }),
                    user, ct);
                var prepared = JsonSerializer.Deserialize<EdgePreparedOrderRecovery>(json.GetRawText(),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    ?? throw new PosOrdersServerException(502, "InvalidOrderResponse",
                        "El servidor devolvió un pedido inválido.");
                var order = prepared.Order;
                try
                {
                    if ((!order.CustomerId.HasValue || !order.PartySiteId.HasValue) && order.Source != 3 ||
                        order.Lines.Any(line => !line.ProductId.HasValue))
                        throw new PosOrdersServerException(409, "InvalidOrderSnapshot",
                            "El pedido no conserva cliente, sede o productos válidos.");
                    return await drafts.ImportOrderAsync(context.ScopeFor(user), order.OrderId,
                        order.OrderNumber, order.CustomerId, order.PartySiteId, order.Notes,
                        order.Lines.Select(line =>
                        {
                            var promotion = string.Equals(line.PriceSource, "Promotion",
                                StringComparison.OrdinalIgnoreCase);
                            return new PosDraftLineInput(
                                new ProductId(line.ProductId!.Value), line.ProductCode ?? string.Empty,
                                line.ProductName, line.UnitCode, line.TaxCode, line.TaxRate,
                                line.Quantity, line.UnitPrice, line.UnitPrice, order.Currency,
                                line.PriceSource,
                                Discount: promotion ? 0m : line.DiscountAmount,
                                AllowsFractionalSale: line.Quantity != decimal.Truncate(line.Quantity),
                                DocumentUnitCost: line.DocumentUnitCost,
                                AllowsDocumentCostOverride: line.IsGenericProductSnapshot,
                                PromotionDiscount: promotion ? line.DiscountAmount : 0m,
                                PublicLineTotal: line.LineTotal,
                                SourceOrderItemId: order.Source == 3 ? line.OrderItemId : null);
                        }).ToArray(), ct, order.SellerId, order.SellerName,
                        order.Claim is { GuardedCheckout: true } claim ? claim.ClaimId : null);
                }
                catch (Exception importError)
                {
                    if (prepared.ClaimAcquiredByThisAttempt)
                    {
                        var release = JsonSerializer.SerializeToElement(new
                            { workSessionId = user.WorkSessionId, userId = user.UserId });
                        try
                        {
                            await server.SendAsync(HttpMethod.Post,
                                $"api/commerce/v1/orders/{orderId:D}/claim/release", release,
                                user, ct);
                        }
                        catch (Exception releaseError)
                        {
                            throw new AggregateException(
                                "No fue posible importar el pedido ni liberar su ocupación.",
                                importError, releaseError);
                        }
                    }
                    throw;
                }
            }));
        edge.MapPost("/orders/{orderId:guid}/claim", async (Guid orderId,
            JsonElement request, PosOrdersServerClient server,
            PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerOrderResult(() => server.SendAsync(HttpMethod.Post,
                $"api/commerce/v1/orders/{orderId:D}/claim", request,
                RequiredOrderUser(sessions, OrderPermissionCodes.Recover), ct)));
        edge.MapPost("/orders/{orderId:guid}/claim/release", async (Guid orderId,
            JsonElement request, PosOrdersServerClient server,
            PosLocalSessionAccessor sessions, CancellationToken ct) =>
            await ServerOrderResult(() => server.SendAsync(HttpMethod.Post,
                $"api/commerce/v1/orders/{orderId:D}/claim/release", request,
                RequiredOrderUser(sessions, OrderPermissionCodes.Recover), ct)));

        edge.MapGet("/portfolio/parties",async(HttpContext http,PosOrdersServerClient server,
            PosLocalSessionAccessor sessions,CancellationToken ct)=>await ServerOrderResult(()=>server.SendPortfolioAsync(
                HttpMethod.Get,$"api/pos/v1/portfolio/parties/role-options{http.Request.QueryString}",null,
                RequiredPortfolioUser(sessions,http.Request.Query["role"]=="Customer"?"pos.receivables.payments.create":"pos.payables.payments.create"),ct)));
        edge.MapGet("/portfolio/receivables",async(HttpContext http,PosOrdersServerClient server,
            PosLocalSessionAccessor sessions,CancellationToken ct)=>await ServerOrderResult(()=>server.SendPortfolioAsync(
                HttpMethod.Get,$"api/pos/v1/receivables{http.Request.QueryString}",null,
                RequiredPortfolioUser(sessions,"pos.receivables.payments.create"),ct)));
        edge.MapGet("/portfolio/payables",async(HttpContext http,PosOrdersServerClient server,
            PosLocalSessionAccessor sessions,CancellationToken ct)=>await ServerOrderResult(()=>server.SendPortfolioAsync(
                HttpMethod.Get,$"api/pos/v1/payables{http.Request.QueryString}",null,
                RequiredPortfolioUser(sessions,"pos.payables.payments.create"),ct)));
        edge.MapGet("/portfolio/settlement-configuration",async(PosOrdersServerClient server,
            PosLocalSessionAccessor sessions,CancellationToken ct)=>await ServerOrderResult(()=>server.SendPortfolioAsync(
                HttpMethod.Get,"api/pos/v1/accounting/settlement-configuration",null,
                RequiredPortfolioUser(sessions,"pos.receivables.payments.create","pos.payables.payments.create"),ct)));
        edge.MapPost("/portfolio/receivable-payments",async(HttpContext http,JsonElement request,
            PosOrdersServerClient server,PosLocalSessionAccessor sessions,
            PosOfflineWorkSessionClosureStore closureStore,CancellationToken ct)=>
            await ServerOrderResult(async()=>
            {
                var user=RequiredPortfolioUser(sessions,"pos.receivables.payments.create");
                var paymentId=request.GetProperty("paymentId").GetGuid();
                var inserted=await PreparePortfolioPaymentAsync(closureStore,request,user,"Receivable",ct);
                JsonElement accepted;
                try { accepted=await server.SendPortfolioAsync(HttpMethod.Post,"api/pos/v1/receivable-payments/confirm",request,
                    user,ct,http.Request.Headers["Idempotency-Key"]); }
                catch
                {
                    if(inserted)
                        await closureStore.RemovePortfolioPaymentAsync(
                            paymentId,user.WorkSessionId,CancellationToken.None);
                    throw;
                }
                await RecordAcceptedPortfolioPaymentAsync(closureStore,request,accepted,user,"Receivable",CancellationToken.None);
                return accepted;
            }));
        edge.MapPost("/portfolio/payable-payments",async(HttpContext http,JsonElement request,
            PosOrdersServerClient server,PosLocalSessionAccessor sessions,
            PosOfflineWorkSessionClosureStore closureStore,CancellationToken ct)=>
            await ServerOrderResult(async()=>
            {
                var user=RequiredPortfolioUser(sessions,"pos.payables.payments.create");
                var paymentId=request.GetProperty("paymentId").GetGuid();
                var inserted=await PreparePortfolioPaymentAsync(closureStore,request,user,"Payable",ct);
                JsonElement accepted;
                try { accepted=await server.SendPortfolioAsync(HttpMethod.Post,"api/pos/v1/payable-payments/confirm",request,
                    user,ct,http.Request.Headers["Idempotency-Key"]); }
                catch
                {
                    if(inserted)
                        await closureStore.RemovePortfolioPaymentAsync(
                            paymentId,user.WorkSessionId,CancellationToken.None);
                    throw;
                }
                await RecordAcceptedPortfolioPaymentAsync(closureStore,request,accepted,user,"Payable",CancellationToken.None);
                return accepted;
            }));

        edge.MapPost("/capture", async (
            CaptureRequest request,
            PosCaptureService capture,
            PosEdgeRuntimeContext context,
            PosServerConnectionState connection,
            IAuralyIdGenerator ids,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            var result = await capture.CaptureAsync(
                request.Value,
                context.ScopeFor(sessions.Required()),
                null,
                context.WarehouseAllowsNegativeStock || !connection.IsConnected,
                ids.NewId(),
                ct,
                request.Quantity);
            return result.Status switch
            {
                PosCaptureStatus.Added => Results.Ok(result),
                PosCaptureStatus.NotFound => Results.NotFound(result),
                PosCaptureStatus.InsufficientInventory => Results.Conflict(result),
                _ => Results.Problem("Unknown POS capture result.")
            };
        });
        edge.MapPut("/drafts/{draftId:guid}/lines/{lineId:guid}/quantity", async (
            Guid draftId,
            Guid lineId,
            QuantityRequest request,
            PosCaptureService capture,
            PosEdgeRuntimeContext context,
            PosServerConnectionState connection,
            IAuralyIdGenerator ids,
            CancellationToken ct) =>
        {
            try
            {
                var result = await capture.ChangeQuantityAsync(
                    new DraftId(draftId), lineId, request.Quantity,
                    context.WarehouseAllowsNegativeStock || !connection.IsConnected, ids.NewId(), ct);
                return result.Status == PosCaptureStatus.Added ? Results.Ok(result) : Results.Conflict(result);
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { detail = error.Message });
            }
        });
        edge.MapGet("/drafts/{draftId:guid}/inventory-validation", async (
            Guid draftId,
            PosCaptureService capture,
            PosEdgeRuntimeContext context,
            PosServerConnectionState connection,
            IAuralyIdGenerator ids,
            CancellationToken ct) => Results.Ok(await capture.ValidateDraftInventoryAsync(
                new DraftId(draftId),
                context.WarehouseAllowsNegativeStock || !connection.IsConnected,
                ids.NewId(), ct)));
        edge.MapPut("/drafts/{draftId:guid}/lines/{lineId:guid}/discount", async (
            Guid draftId,
            Guid lineId,
            DiscountRequest request,
            HttpContext http,
            PosDraftStore drafts,
            PosSensitiveActionAuthorizer authorizer,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            var authorization = await authorizer.AuthorizeAsync(
                sessions.Required(), CommercePermissionCodes.SalesChangePrice, draftId, lineId,
                http.Request.Headers["X-Auraly-Approval-Id"],
                http.Request.Headers["X-Auraly-Operation-Id"],
                http.Request.Headers["X-Auraly-Supervisor-Secret"], ct);
            var result = await drafts.SetDiscountAsync(
                new DraftId(draftId), lineId, request.Discount, ct);
            await authorizer.CompleteAsync(authorization, ct);
            return Results.Ok(result);
        });
        edge.MapPut("/drafts/{draftId:guid}/lines", async (
            Guid draftId,
            UpdateDraftLinesRequest request,
            PosDraftStore drafts,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            var session = sessions.Required();
            var current = await drafts.GetAsync(new DraftId(draftId), ct)
                ?? throw new KeyNotFoundException("The active sale does not exist.");
            var currentByLine = current.Lines.ToDictionary(line => line.LineId);
            if (request.Lines.Count != current.Lines.Count ||
                request.Lines.Select(line => line.LineId).Distinct().Count() != request.Lines.Count ||
                request.Lines.Any(line => !currentByLine.ContainsKey(line.LineId)))
                return Results.BadRequest("Debes enviar exactamente todas las líneas de la venta activa.");
            if (!session.Permissions.Contains(CommercePermissionCodes.SalesChangeDescription) &&
                request.Lines.Any(line => !string.Equals(
                    line.Description.Trim(),
                    currentByLine[line.LineId].Description,
                    StringComparison.Ordinal)))
                return Results.Forbid();
            if (!session.Permissions.Contains(CommercePermissionCodes.SalesChangePrice) &&
                request.Lines.Any(line =>
                    !currentByLine[line.LineId].AllowsDocumentCostOverride &&
                    (line.PublicUnitPrice != currentByLine[line.LineId].PublicUnitPrice ||
                     line.Discount != currentByLine[line.LineId].Discount ||
                     line.DocumentUnitCost != currentByLine[line.LineId].DocumentUnitCost)))
                return Results.Forbid();
            if (!session.Permissions.Contains(CommercePermissionCodes.SalesReadCostAndMargin) &&
                request.Lines.Any(line =>
                    !currentByLine[line.LineId].AllowsDocumentCostOverride &&
                    line.DocumentUnitCost != currentByLine[line.LineId].DocumentUnitCost))
                return Results.Forbid();
            if (request.IncludesProratedDiscount &&
                !session.Permissions.Contains(CommercePermissionCodes.SalesProratedDiscount))
                return Results.Forbid();
            var result = await drafts.UpdateLinesAsync(
                new DraftId(draftId),
                request.Lines.Select(line => new PosDraftLineDocumentUpdate(
                    line.LineId, line.Description, line.PublicUnitPrice, line.Discount,
                    line.DocumentUnitCost)).ToArray(),
                ct);
            return Results.Ok(result);
        });
        edge.MapPut("/drafts/{draftId:guid}/customer", async (
            Guid draftId,
            SelectCustomerRequest request,
            PosCustomerSelectionService customers,
            CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(PosCustomerSelectionView.From(
                    await customers.SelectAsync(
                        new DraftId(draftId),
                        request.CustomerId,
                        request.PartySiteId,
                        ct)));
            }
            catch (KeyNotFoundException error)
            {
                return Results.NotFound(new { detail = error.Message });
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { detail = error.Message });
            }
        });
        edge.MapPost("/drafts/{draftId:guid}/lines/{lineId:guid}/discard-unpriced-generic", async (
            Guid draftId,
            Guid lineId,
            PosDraftStore drafts,
            PosDraftPricingService pricing,
            CancellationToken ct) =>
        {
            PosDraft result;
            try
            {
                result = await drafts.DiscardUnpricedGenericLineAsync(new DraftId(draftId), lineId, ct);
            }
            catch (InvalidOperationException error)
            {
                return Results.BadRequest(new { detail = error.Message });
            }
            if (result.Lines.Count > 0)
                result = await pricing.RepriceAsync(result.DraftId, result.CustomerId, result.CustomerPartySiteId, ct);
            return Results.Ok(result);
        });
        edge.MapDelete("/drafts/{draftId:guid}/lines/{lineId:guid}", async (
            Guid draftId,
            Guid lineId,
            HttpContext http,
            PosDraftStore drafts,
            PosDraftPricingService pricing,
            PosSensitiveActionAuthorizer authorizer,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            var authorization = await authorizer.AuthorizeAsync(
                sessions.Required(), CommercePermissionCodes.SalesRemoveLine, draftId, lineId,
                http.Request.Headers["X-Auraly-Approval-Id"],
                http.Request.Headers["X-Auraly-Operation-Id"],
                http.Request.Headers["X-Auraly-Supervisor-Secret"], ct);
            var result = await drafts.RemoveLineAsync(new DraftId(draftId), lineId, ct);
            if (result.Lines.Count > 0)
                result = await pricing.RepriceAsync(result.DraftId, result.CustomerId, result.CustomerPartySiteId, ct);
            await authorizer.CompleteAsync(authorization, ct);
            return Results.Ok(result);
        });
        edge.MapDelete("/drafts/{draftId:guid}", async (
            Guid draftId,
            HttpContext http,
            PosDraftStore drafts,
            PosOrdersServerClient ordersServer,
            PosEdgeRuntimeContext context,
            PosSensitiveActionAuthorizer authorizer,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            var user = sessions.Required();
            var authorization = await authorizer.AuthorizeAsync(
                user, CommercePermissionCodes.SalesRestartDraft, draftId, null,
                http.Request.Headers["X-Auraly-Approval-Id"],
                http.Request.Headers["X-Auraly-Operation-Id"],
                http.Request.Headers["X-Auraly-Supervisor-Secret"], ct);
            try
            {
                var active = await drafts.GetAsync(new DraftId(draftId), ct);
                if (active?.Scope != context.ScopeFor(user)) return Results.Forbid();
                await drafts.CancelAsync(new DraftId(draftId), ct, async (recovered, documentId, token) =>
                    await ordersServer.ReleaseUnissuedCheckoutAsync(recovered, documentId, user, token));
            }
            catch (PosOrdersServerException error)
            {
                return Results.Problem(error.Message, statusCode: error.StatusCode, title: error.Code);
            }
            var result = await drafts.GetOrCreateActiveAsync(context.ScopeFor(user), ct);
            await authorizer.CompleteAsync(authorization, ct);
            return Results.Ok(result);
        });
        edge.MapPost("/drafts/{draftId:guid}/clear-after-online-commit", async (
            Guid draftId,
            PosDraftStore drafts,
            PosEdgeRuntimeContext context,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            var user = sessions.Required();
            var draft = await drafts.GetAsync(new DraftId(draftId), ct)
                ?? throw new KeyNotFoundException("La venta activa no existe.");
            if (draft.Scope.UserId.Value != user.UserId ||
                draft.Scope.WorkSessionId.Value != user.WorkSessionId)
                throw new InvalidOperationException(
                    "La venta no pertenece a la sesión local activa.");
            await drafts.CancelAsync(draft.DraftId, ct);
            return Results.Ok(await drafts.GetOrCreateActiveAsync(
                context.ScopeFor(user), ct));
        });
        edge.MapPost("/drafts/{draftId:guid}/temporary", async (
            Guid draftId,
            SaveTemporaryRequest request,
            PosDraftStore drafts,
            CancellationToken ct) =>
            Results.Ok(await drafts.SaveTemporaryAsync(
                new DraftId(draftId),
                request.Name,
                request.Reference,
                request.Observation,
                ct)));
        edge.MapGet("/temporaries", async (
            string? search,
            PosDraftStore drafts,
            PosEdgeRuntimeContext context,
            CancellationToken ct) =>
            Results.Ok(await drafts.ListTemporariesAsync(
                context.BusinessId,
                new PosTemporaryFilter(Search: search),
                ct)));
        edge.MapPost("/temporaries/{draftId:guid}/recover", async (
            Guid draftId,
            PosDraftStore drafts,
            PosEdgeRuntimeContext context,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
            Results.Ok(await drafts.RecoverTemporaryAsync(
                new DraftId(draftId),
                context.ScopeFor(sessions.Required()),
                ct)));
        edge.MapDelete("/temporaries/{draftId:guid}", async (
            Guid draftId,
            HttpContext http,
            PosDraftStore drafts,
            PosEdgeRuntimeContext context,
            PosSensitiveActionAuthorizer authorizer,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            var authorization = await authorizer.AuthorizeAsync(
                sessions.Required(), CommercePermissionCodes.SalesDeletePausedDraft,
                draftId, null,
                http.Request.Headers["X-Auraly-Approval-Id"],
                http.Request.Headers["X-Auraly-Operation-Id"],
                http.Request.Headers["X-Auraly-Supervisor-Secret"], ct);
            await drafts.DeleteTemporaryAsync(
                new DraftId(draftId),
                context.BusinessId,
                ct);
            await authorizer.CompleteAsync(authorization, ct);
            return Results.NoContent();
        });
        edge.MapPosSaleCompletion();
        edge.MapPosWorkSessionClosure();
        return app;
    }

    private static async Task<IResult> ServerHistoryResult<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (PosSalesHistoryServerException exception)
        {
            return Results.Problem(
                exception.Message,
                statusCode: exception.StatusCode,
                title: exception.Code);
        }
    }

    private static PosLocalUserSession RequiredSalesHistoryUser(
        PosLocalSessionAccessor sessions)
    {
        var user = sessions.Required();
        if (!user.Permissions.Contains(
                CommercePermissionCodes.SalesReprint,
                StringComparer.Ordinal))
            throw new PosSalesHistoryServerException(
                StatusCodes.Status403Forbidden,
                "Forbidden",
                "El usuario local no tiene permiso para consultar ventas.");
        return user;
    }

    private static async Task<IResult> ServerReturnResult<T>(Func<Task<T>> action)
    {
        try { return Results.Ok(await action()); }
        catch (PosSalesReturnServerException exception)
        {
            return Results.Problem(exception.Message,
                statusCode: exception.StatusCode, title: exception.Code);
        }
        catch (HttpRequestException)
        {
            return Results.Problem("No hay conexión con Auraly. Reintenta la devolución con los mismos datos.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static PosLocalUserSession RequiredSalesReturnUser(
        PosLocalSessionAccessor sessions)
    {
        var user = sessions.Required();
        if (!user.Permissions.Contains("sales.returns.create", StringComparer.Ordinal))
            throw new PosSalesReturnServerException(403, "Forbidden",
                "El usuario local no tiene permiso para procesar devoluciones.");
        return user;
    }

    private static async Task EnsureOrderCustomerUploadedAsync(JsonElement request,
        PosCustomerOutboxUploader customers, CancellationToken cancellationToken)
    {
        if (request.TryGetProperty("customerId", out var property) &&
            Guid.TryParse(property.GetString(), out var customerId) && customerId != Guid.Empty)
            await customers.EnsureUploadedForOrderAsync(customerId, cancellationToken);
    }

    private static async Task<IResult> ServerOrderResult<T>(Func<Task<T>> action)
    {
        try { return Results.Ok(await action()); }
        catch (PosOrdersServerException exception)
        {
            return Results.Problem(exception.Message,
                statusCode: exception.StatusCode, title: exception.Code);
        }
    }

    private static Task<bool> PreparePortfolioPaymentAsync(
        PosOfflineWorkSessionClosureStore closureStore, JsonElement request,
        PosLocalUserSession user, string direction, CancellationToken cancellationToken) =>
        closureStore.PreparePortfolioPaymentAsync(
            ReadLocalPortfolioPayment(request, user, direction, "Pendiente de confirmación"),
            cancellationToken);

    private static PosLocalPortfolioPayment ReadLocalPortfolioPayment(
        JsonElement request, PosLocalUserSession user, string direction,
        string documentNumber)
    {
        var paymentId=request.GetProperty("paymentId").GetGuid();
        var workSessionId=request.GetProperty("workSessionId").GetGuid();
        if(workSessionId!=user.WorkSessionId)
            throw new PosOrdersServerException(400,"InvalidWorkSession",
                "El pago no corresponde a la sesión de caja local.");
        var paidAt=request.GetProperty("paidAt").GetDateTimeOffset();
        var tenders=request.GetProperty("payments").EnumerateArray()
            .Select(value=>new PosLocalPortfolioTender(
                value.GetProperty("methodCode").GetString()??"",
                value.GetProperty("amount").GetDecimal())).ToArray();
        return new PosLocalPortfolioPayment(paymentId,user.WorkSessionId,direction,
            documentNumber,paidAt,tenders);
    }

    private static async Task RecordAcceptedPortfolioPaymentAsync(
        PosOfflineWorkSessionClosureStore closureStore, JsonElement request,
        JsonElement accepted, PosLocalUserSession user, string direction,
        CancellationToken cancellationToken)
    {
        var paymentId=request.GetProperty("paymentId").GetGuid();
        if(!accepted.TryGetProperty("paymentId",out var acceptedId)||
           !Guid.TryParse(acceptedId.GetString(),out var authoritativeId)||
           authoritativeId!=paymentId||
           !accepted.TryGetProperty("documentNumber",out var number))
            throw new PosOrdersServerException(502,"InvalidPortfolioPayment",
                "El pago fue aceptado, pero su respuesta no coincide con la sesión local. Reintenta sin cambiar los valores.");
        try
        {
            await closureStore.RecordPortfolioPaymentAsync(ReadLocalPortfolioPayment(
                request,user,direction,number.GetString()??""),cancellationToken);
        }
        catch(SqliteException)
        {
            throw new PosOrdersServerException(503,"PortfolioProjectionPending",
                "El pago fue aceptado, pero no se guardó aún en el cierre local. Reintenta sin cambiar los valores.");
        }
    }

    private static PosLocalUserSession RequiredOrderUser(
        PosLocalSessionAccessor sessions, params string[] permissions)
    {
        var user = sessions.Required();
        if (!permissions.Any(permission =>
                user.Permissions.Contains(permission, StringComparer.Ordinal)))
            throw new PosOrdersServerException(403, "Forbidden",
                "El usuario local no tiene permiso para trabajar con pedidos.");
        return user;
    }

    private static PosLocalUserSession RequiredOrderInvoiceUser(PosLocalSessionAccessor sessions)
    {
        var user = RequiredOrderUser(sessions, OrderPermissionCodes.Invoice);
        if (!user.Permissions.Contains(CommercePermissionCodes.SalesCreate, StringComparer.Ordinal))
            throw new PosOrdersServerException(403, "Forbidden",
                "El usuario local no tiene permiso para facturar ventas.");
        return user;
    }

    private static PosLocalUserSession RequiredPortfolioUser(
        PosLocalSessionAccessor sessions,params string[] permissions)
    {
        var user=sessions.Required();
        if(!permissions.Any(permission=>user.Permissions.Contains(permission,StringComparer.Ordinal)))
            throw new PosOrdersServerException(403,"Forbidden","El usuario local no tiene permiso para gestionar cartera.");
        return user;
    }

    private static WebApplication BuildEnrollmentRequired(
        WebApplicationBuilder builder,
        Func<string, PosDesktopAccess> authorizeDesktop,
        string allowedOrigin,
        string serverUrl,
        PosEdgeEnrollmentStore store,
        PosLocalDeviceIdentityRecovery identityRecovery,
        string databasePath)
    {
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var serverUri) ||
            (serverUri.Scheme != Uri.UriSchemeHttps && !serverUri.IsLoopback))
            throw new InvalidOperationException(
                "PosEdge:ServerUrl must use HTTPS except for a loopback development server.");
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(identityRecovery);
        builder.Services.AddSingleton(new HttpClient { BaseAddress = serverUri });
        builder.Services.AddSingleton<PosEdgeEnrollmentClient>();
        builder.Services.AddSingleton<PosUiStateSignal>();
        builder.Services.AddPosPeripherals(builder.Configuration, databasePath);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (!IsLoopback(context.Connection.RemoteIpAddress))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var origin = context.Request.Headers.Origin.ToString();
            if (!string.IsNullOrEmpty(origin) &&
                !string.Equals(origin, allowedOrigin, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                if (string.IsNullOrEmpty(origin))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                SetCorsHeaders(context.Response, allowedOrigin);
                context.Response.Headers.AccessControlAllowMethods = "GET,POST,PUT,OPTIONS";
                context.Response.Headers.AccessControlAllowHeaders =
                    "Content-Type,X-Auraly-Edge-Session,X-Auraly-User-Session";
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            if (!AuthorizeDesktopRequest(context, authorizeDesktop)) return;
            if (!string.IsNullOrEmpty(origin)) SetCorsHeaders(context.Response, allowedOrigin);
            await next(context);
        });
        var edge = app.MapGroup("/edge/v1");
        var onlineDrawerAuthorization = app.Services.GetService<PosOnlineDrawerAuthorization>();
        edge.MapPosPeripheralEndpoints(allowLegacyImport: onlineDrawerAuthorization is not null);
        MapEnrollmentAndEvents(edge, app.Logger, enrolled: false);
        edge.MapGet("/health", () => Results.Ok(new
        {
            status = "EnrollmentRequired",
            recoverableLocalNumbering = identityRecovery.ReadActiveDeviceIds().Count > 0,
            serverConnected = false,
            pushConnected = false,
            deviceSeriesCode = "",
            businessId = "",
            businessName = "",
            warehouseName = "",
            warehouseAllowsNegativeStockSales = false,
            userDisplayName = "",
            fiscalReady = false
        }));
        return app;
    }

    private static void MapEnrollmentAndEvents(RouteGroupBuilder edge, ILogger logger, bool enrolled)
    {
        edge.MapGet(PosDesktopChannel.StateEventsRoute, async (
            HttpContext context,
            PosUiStateSignal uiState,
            IHostApplicationLifetime lifetime,
            CancellationToken requestAborted) =>
        {
            using var stream = CancellationTokenSource.CreateLinkedTokenSource(
                requestAborted, lifetime.ApplicationStopping);
            var ct = stream.Token;
            context.Response.Headers.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            var (subscriptionId, reader) = uiState.Subscribe();
            var monitor = IsMonitorRequest(context);
            try
            {
                var last = monitor ? ReadDesktopServiceStatus(context.RequestServices, enrolled) : "ready";
                var orderRecoveryRevision = uiState.OrderRecoveryRevision;
                await context.Response.WriteAsync($"event: state\ndata: {last}\n\n", ct);
                await context.Response.Body.FlushAsync(ct);
                await foreach (var _ in reader.ReadAllAsync(ct))
                {
                    var revision = uiState.OrderRecoveryRevision;
                    if (!monitor && revision != orderRecoveryRevision)
                    {
                        orderRecoveryRevision = revision;
                        await context.Response.WriteAsync("event: order-recovery\ndata: order-recovery\n\n", ct);
                    }
                    var next = monitor ? ReadDesktopServiceStatus(context.RequestServices, enrolled) : "changed";
                    if (monitor && next == last) continue;
                    last = next;
                    await context.Response.WriteAsync($"event: state\ndata: {next}\n\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            finally
            {
                uiState.Unsubscribe(subscriptionId);
            }
        });
        edge.MapPost("/enrollment/redeem", async (
            HttpContext context,
            LocalPosEnrollmentRequest request,
            PosEdgeEnrollmentClient client,
            PosEdgeHostRestart restart,
            CancellationToken ct) =>
        {
            try
            {
                var result = await client.RedeemAsync(request, ct);
                if (result.RestartRequired) RestartAfterResponse(context, restart);
                return Results.Ok(result);
            }
            catch (PosEnrollmentServerException exception)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: exception.StatusCode,
                    title: exception.Title);
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "POS enrollment server is unavailable.");
                return Results.Problem(
                    "No fue posible conectar con Auraly para completar el enrolamiento. Comprueba la red y vuelve a intentarlo.",
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "EnrollmentServerUnavailable");
            }
        });
    }

    private static void RestartAfterResponse(HttpContext context, PosEdgeHostRestart restart) =>
        context.Response.OnCompleted(() =>
        {
            restart.Request();
            return Task.CompletedTask;
        });

    private static string OptionalLabel(IConfiguration configuration, string key, string fallback)
    {
        var value = configuration[key];
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private static string Required(IConfiguration configuration, string key) =>
        string.IsNullOrWhiteSpace(configuration[key])
            ? throw new InvalidOperationException($"{key} is required.")
            : configuration[key]!;

    private static Guid RequiredGuid(IConfiguration configuration, string key) =>
        Guid.TryParse(Required(configuration, key), out var value) && value != Guid.Empty
            ? value
            : throw new InvalidOperationException($"{key} must be a non-empty GUID.");

    private static bool FixedEquals(string expected, string actual)
    {
        var left = Encoding.UTF8.GetBytes(expected);
        var right = Encoding.UTF8.GetBytes(actual);
        return left.Length == right.Length &&
               CryptographicOperations.FixedTimeEquals(left, right);
    }
    private static void SetCorsHeaders(HttpResponse response, string allowedOrigin)
    {
        response.Headers.AccessControlAllowOrigin = allowedOrigin;
        response.Headers.Vary = "Origin";
    }

    private static bool AuthorizeDesktopRequest(HttpContext context, Func<string, PosDesktopAccess> authorize)
    {
        var access = authorize(context.Request.Headers["X-Auraly-Edge-Session"].ToString());
        if (access == PosDesktopAccess.None)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return false;
        }
        if (access != PosDesktopAccess.Monitor) return true;

        var request = context.Request;
        if (!(request.Path == PosDesktopChannel.StateEventsPath && HttpMethods.IsGet(request.Method)) &&
            !(request.Path == PosDesktopChannel.RetryConnectionPath && HttpMethods.IsPost(request.Method)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return false;
        }
        context.Items[typeof(PosDesktopAccess)] = access;
        return true;
    }

    private static bool IsMonitorRequest(HttpContext context) =>
        context.Items.TryGetValue(typeof(PosDesktopAccess), out var access) && access is PosDesktopAccess.Monitor;

    private static string ReadDesktopServiceStatus(IServiceProvider services, bool enrolled)
    {
        if (!enrolled) return JsonSerializer.Serialize(new PosDesktopServiceStatus(false, false, false, null));

        var serverConnected = services.GetRequiredService<PosServerConnectionState>().IsConnected;
        var pushConnected = services.GetRequiredService<PosPushConnectionState>().IsConnected;
        var warning = serverConnected && pushConnected ? null : services.GetRequiredService<PosSynchronizationEventLog>()
            .Read(32).FirstOrDefault(item => item.Level == "Warning" && item.Category is "Push" or "Connection")?.Title;
        return JsonSerializer.Serialize(new PosDesktopServiceStatus(true, serverConnected, pushConnected, warning));
    }


    private static bool RequiresLocalUserSession(PathString path) =>
        path.StartsWithSegments("/edge/v1") &&
        !path.Equals("/edge/v1/health") &&
        !path.Equals("/edge/v1/auth/login") &&
        !path.Equals("/edge/v1/auth/complete-enrollment") &&
        !path.Equals("/edge/v1/enrollment/redeem") &&
        !path.Equals("/edge/v1/enrollment/restart") &&
        !path.StartsWithSegments("/edge/v1/configuration/printers") &&
        !path.StartsWithSegments("/edge/v1/print") &&
        !path.Equals("/edge/v1/cash-drawer/open") &&
        !path.Equals("/edge/v1/scale/read");

    private static bool RequiresOperationalWorkSession(PathString path) =>
        !path.Equals("/edge/v1/work-sessions/current") &&
        !path.Equals("/edge/v1/auth/session") &&
        !path.Equals("/edge/v1/auth/logout") &&
        !path.Equals("/edge/v1/auth/complete-enrollment") &&
        !path.StartsWithSegments("/edge/v1/synchronization");

    private static bool IsLoopback(System.Net.IPAddress? address) =>
        address is null || System.Net.IPAddress.IsLoopback(address);
}

internal sealed class PosEdgeStorageInitializer(
    PosLocalIdentityStore identities,
    PosLocalWorkSessionStore workSessions,
    PosOfflineLeaseStore leases,
    PosCatalogStore catalog,
    PosDraftStore drafts) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await identities.InitializeAsync(cancellationToken);
        await workSessions.InitializeAsync(cancellationToken);
        await leases.InitializeAsync(cancellationToken);
        await catalog.InitializeAsync(cancellationToken);
        await drafts.InitializeAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class Program
{
    public static async Task Main(string[] args)
    {
        if (args.Contains("--windows-service", StringComparer.Ordinal))
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("El servicio POS requiere Windows.");
            await PosWindowsService.RunAsync();
            return;
        }

        if (args.Contains("--initialize-storage", StringComparer.Ordinal))
        {
            var databasePath = ReadArgument(args, "--database-path") ??
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Auraly",
                    "PosEdge",
                    "auraly-pos.db");
            await PosStorageBootstrap.InitializeAsync(databasePath);
            return;
        }

        if (args.Contains("--protect-fiscal-key", StringComparer.Ordinal))
        {
            var hostArgs = args
                .Where(argument => !string.Equals(
                    argument,
                    "--protect-fiscal-key",
                    StringComparison.Ordinal))
                .ToArray();
            var builder = WebApplication.CreateBuilder(hostArgs);
            var keyDirectory = builder.Configuration["PosEdge:SecretKeyDirectory"];
            if (string.IsNullOrWhiteSpace(keyDirectory))
                throw new InvalidOperationException("PosEdge:SecretKeyDirectory is required.");
            var technicalKey = await Console.In.ReadLineAsync()
                ?? throw new InvalidOperationException("The technical key must be provided through standard input.");
            Console.Out.WriteLine(
                PosEdgeProtectedSecret.ProtectTechnicalKey(keyDirectory, technicalKey));
            return;
        }

        var app = PosEdgeHostApplication.Build(args);
        await app.RunAsync();
    }

    private static string? ReadArgument(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.Ordinal))
                return args[index + 1];
        }

        return null;
    }
}
