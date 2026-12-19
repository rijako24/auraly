using Auraly.Application.Authorization;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Documents;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Organization;
using Auraly.Contracts.Sales;
using Auraly.Commerce.Taxation.Contracts;
using Auraly.Domain.Authorization;
using Auraly.Fiscal.Core;
using Auraly.Pos.Edge.Infrastructure;

namespace Auraly.Pos.Edge.Host;

public sealed record CompletePaymentRequest(
    string MethodCode,
    decimal Amount,
    string? Reference,
    string? CardFranchiseCode = null,
    string? ApprovalNumber = null,
    Guid? BankAccountId = null,
    string? Notes = null,
    decimal? TenderedAmount = null,
    decimal RoundingAdjustment = 0m,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentMethodId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? PaymentMethodVersion = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodCode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodName = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? AccountId = null);

public sealed record CompleteCreditRequest(
    decimal Amount,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentMethodId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? PaymentMethodVersion = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodCode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodName = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? AccountId = null);

public sealed record CompleteDraftRequest(
    string? CustomerIdentification,
    IReadOnlyCollection<CompletePaymentRequest> Payments,
    PosSaleUblSnapshotContract? UblSnapshot = null,
    string DocumentType = PosSaleDocumentTypes.Invoice,
    CompleteCreditRequest? Credit = null,
    IReadOnlyList<WithholdingAdjustmentRequest>? WithholdingAdjustments = null);

internal sealed record PosFiscalHostSettings(
    string SupplierTaxId,
    FiscalTechnicalKey TechnicalKey,
    FiscalEnvironment Environment,
    string QrValidationUrl,
    PosEdgeSeriesProvision Series);

internal sealed class PosFiscalRuntimeSettings(PosFiscalHostSettings? initial)
{
    private PosFiscalHostSettings? current = initial;
    public PosFiscalHostSettings? Current => Volatile.Read(ref current);
    public void Replace(PosFiscalHostSettings value) =>
        Volatile.Write(ref current, value ?? throw new ArgumentNullException(nameof(value)));
    public void Clear() => Volatile.Write(ref current, null);
}

internal sealed record PosSaleHostSettings(
    TenantId TenantId,
    BusinessId BusinessId,
    WarehouseId WarehouseId,
    DeviceId DeviceId,
    bool WarehouseAllowsNegativeStock,
    string DefaultCustomerIdentification,
    int PaperWidthMillimeters,
    PosEdgeDocumentSeriesProvision DocumentSeries,
    PosEdgeDocumentSeriesProvision ReceiptDocumentSeries,
    PosFiscalHostSettings? Fiscal)
{
    public SalesExecutionContext ContextFor(PosLocalUserSession session) => new(
        TenantId,
        BusinessId,
        WarehouseId,
        new UserId(session.UserId),
        DeviceId,
        new WorkSessionId(session.WorkSessionId),
        WarehouseAllowsNegativeStock);
}
internal static class PosSaleHostModule
{
    public static IServiceCollection AddPosSaleCompletion(
        this IServiceCollection services,
        IConfiguration configuration,
        string connectionString,
        string databasePath,
        PosEdgeRuntimeContext runtime,
        PosDeviceCredentials device)
    {
        services.AddPosPeripherals(configuration, databasePath);
        var tenantId = new TenantId(RequiredGuid(configuration, "PosEdge:TenantId"));
        var fiscal = ReadFiscalSettings(configuration, runtime.DeviceId);
        var settings = new PosSaleHostSettings(
            tenantId,
            runtime.BusinessId,
            runtime.WarehouseId,
            runtime.DeviceId,
            runtime.WarehouseAllowsNegativeStock,
            configuration["PosEdge:DefaultCustomerIdentification"] ?? "222222222222",
            RequiredPaperWidth(configuration),
            new PosEdgeDocumentSeriesProvision(
                RequiredGuid(configuration, "PosEdge:Documents:SalesInvoice:SeriesId"),
                runtime.DeviceId,
                AuralyDocumentTypes.SalesInvoice,
                AuralyDocumentTypes.DefaultPrefix(AuralyDocumentTypes.SalesInvoice),
                Required(configuration, "PosEdge:Documents:SalesInvoice:SeriesCode"),
                RequiredInt(configuration, "PosEdge:Documents:SalesInvoice:Padding"),
                RequiredLong(configuration, "PosEdge:Documents:SalesInvoice:RangeStart"),
                RequiredLong(configuration, "PosEdge:Documents:SalesInvoice:RangeEnd")),
            new PosEdgeDocumentSeriesProvision(
                RequiredGuid(configuration, "PosEdge:Documents:SalesReceipt:SeriesId"),
                runtime.DeviceId,
                AuralyDocumentTypes.SalesReceipt,
                AuralyDocumentTypes.DefaultPrefix(AuralyDocumentTypes.SalesReceipt),
                Required(configuration, "PosEdge:Documents:SalesReceipt:SeriesCode"),
                RequiredInt(configuration, "PosEdge:Documents:SalesReceipt:Padding"),
                RequiredLong(configuration, "PosEdge:Documents:SalesReceipt:RangeStart"),
                RequiredLong(configuration, "PosEdge:Documents:SalesReceipt:RangeEnd")),
            fiscal);
        services.AddSingleton(settings);
        services.AddSingleton(new PosFiscalRuntimeSettings(fiscal));
        services.AddSingleton(sp => new PosEdgeSaleStore(
            connectionString,
            new ConfirmOfflineSaleService(
                new PermissionAuthorizer(
                    new PosLocalPermissionProvider(
                        sp.GetRequiredService<PosLocalSessionAccessor>())))));
        services.AddSingleton(sp => new PosDraftIssuanceStore(
            connectionString,
            sp.GetRequiredService<IAuralyIdGenerator>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<PosSaleCompletionService>();
        services.AddHostedService<PosSaleStorageInitializer>();
        return services;
    }

    public static RouteGroupBuilder MapPosSaleCompletion(this RouteGroupBuilder edge)
    {
        edge.MapGet("/sales/next-number", async (
            string? documentType,
            PosEdgeSaleStore sales,
            PosSaleHostSettings settings,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            var selectedType = PosSaleDocumentTypes.IsSupported(documentType ?? string.Empty)
                ? documentType!
                : PosSaleDocumentTypes.Invoice;
            var document = await sales.PreviewNextDocumentNumberAsync(
                settings.DeviceId,
                selectedType,
                ct);
            var fiscal = PosSaleDocumentTypes.IsFiscal(selectedType)
                ? await sales.PreviewNextFiscalNumberAsync(
                    settings.DeviceId, DateTimeOffset.Now, ct)
                : null;
            return Results.Ok(new { document, fiscal });
        });

        edge.MapGet("/withholdings/customer/{customerId:guid}", async (Guid customerId, PosLocalSessionAccessor sessions, PosCatalogStore catalog, CancellationToken ct) =>
        {
            if (!sessions.Required().Permissions.Contains(TaxationPermissionCodes.ManageWithholdingRules))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(await catalog.GetCustomerWithholdingsAsync(customerId, ct));
        });

        edge.MapGet("/withholdings", async (PosLocalSessionAccessor sessions, PosCatalogStore catalog, CancellationToken ct) =>
        {
            var session = sessions.Required();
            if (!session.Permissions.Contains(TaxationPermissionCodes.ManageWithholdingRules))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(await catalog.GetSaleWithholdingsAsync(ct));
        });

        edge.MapGet("/drafts/{draftId:guid}/settlement", async (
            Guid draftId,
            PosSaleCompletionService completion,
            CancellationToken ct) =>
            Results.Ok(await completion.PreviewSettlementAsync(
                new DraftId(draftId), ct)));

        edge.MapPost("/drafts/{draftId:guid}/complete", async (
            Guid draftId,
            CompleteDraftRequest request,
            HttpContext http,
            PosSaleCompletionService completion,
            PosSaleHostSettings settings,
            PosEdgeRuntimeContext runtime,
            PosFiscalRuntimeSettings fiscalRuntime,
            PosCashDrawer cashDrawer,
            PosSynchronizationSignal synchronization,
            PosDraftStore drafts,
            PosCreditServerClient creditServer,
            PosOrdersServerClient ordersServer,
            PosSensitiveActionAuthorizer authorizer,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            try
            {
                var session = sessions.Required();
                PosSensitiveActionAuthorization? authorization = null;
                if (!string.IsNullOrWhiteSpace(http.Request.Headers["X-Auraly-Operation-Id"]) ||
                    !string.IsNullOrWhiteSpace(http.Request.Headers["X-Auraly-Approval-Id"]) ||
                    !string.IsNullOrWhiteSpace(http.Request.Headers["X-Auraly-Supervisor-Secret"]))
                    authorization = await authorizer.AuthorizeAsync(
                        session,
                        CommercePermissionCodes.SalesBelowCost,
                        draftId,
                        null,
                        http.Request.Headers["X-Auraly-Approval-Id"],
                        http.Request.Headers["X-Auraly-Operation-Id"],
                        http.Request.Headers["X-Auraly-Supervisor-Secret"],
                        ct);
                var payments = request.Payments
                    .Select(payment => new OfflineSalePayment(
                        payment.MethodCode,
                        payment.Amount,
                        payment.Reference,
                        payment.CardFranchiseCode,
                        payment.ApprovalNumber,
                        payment.BankAccountId,
                        payment.Notes,
                        payment.TenderedAmount,
                        payment.RoundingAdjustment,payment.PaymentMethodId,payment.PaymentMethodVersion,
                        payment.PaymentMethodCode,payment.PaymentMethodName,payment.AccountId))
                    .ToArray();
                PosSaleCreditTerms? credit = null;
                var ublSnapshot = request.UblSnapshot;
                var customerIdentification = string.IsNullOrWhiteSpace(
                    request.CustomerIdentification)
                    ? settings.DefaultCustomerIdentification
                    : request.CustomerIdentification.Trim();
                if (request.Credit is not null)
                {
                    var draft = await drafts.GetAsync(new DraftId(draftId), ct)
                        ?? throw new InvalidOperationException(
                            "La venta activa no existe.");
                    var customerId = draft.CustomerId
                        ?? throw new InvalidOperationException(
                            "Debe seleccionar un cliente para vender a crédito.");
                    var validation = await creditServer.ValidateAsync(
                        customerId,
                        draft.CustomerPartySiteId,
                        request.Credit.Amount,
                        PosSaleDocumentTypes.IsFiscal(request.DocumentType)
                            ? (int?)fiscalRuntime.Current?.Environment
                            : null,
                        ct);
                    var dueDate = validation.DueDate
                        ?? throw new InvalidOperationException(
                            "Auraly Server no devolvió el vencimiento de la cartera.");
                    credit = new PosSaleCreditTerms(
                        customerId,
                        request.Credit.Amount,
                        dueDate,
                        validation.AvailableCredit is null
                            ? null
                            : Math.Max(0m,
                                validation.AvailableCredit.Value - request.Credit.Amount),
                        request.Credit.PaymentMethodId,request.Credit.PaymentMethodVersion,
                        request.Credit.PaymentMethodCode,request.Credit.PaymentMethodName,request.Credit.AccountId);
                    if (PosSaleDocumentTypes.IsFiscal(request.DocumentType))
                    {
                        var fiscal = fiscalRuntime.Current
                            ?? throw new InvalidOperationException(
                                "La caja no tiene una resolución fiscal activa.");
                        var material = validation.FiscalMaterial
                            ?? throw new InvalidOperationException(
                                "Auraly Server no devolvió los datos fiscales vigentes.");
                        ublSnapshot = BuildConnectedCreditUblSnapshot(
                            draft,
                            payments,
                            credit,
                            fiscal,
                            material);
                        customerIdentification = material.Customer.Identification;
                    }
                }
                var result = await completion.CompleteAsync(
                    new DraftId(draftId),
                    new CompletePosSaleCommand(
                        new UserId(session.UserId),
                        settings.ContextFor(session),
                        DateTimeOffset.Now,
                        fiscalRuntime.Current?.SupplierTaxId,
                        customerIdentification,
                        fiscalRuntime.Current?.TechnicalKey,
                        fiscalRuntime.Current?.Environment,
                        fiscalRuntime.Current?.QrValidationUrl,
                        payments,
                        settings.PaperWidthMillimeters,
                        ublSnapshot,
                        request.DocumentType,
                        authorization is null
                            ? session.Permissions.ToHashSet(StringComparer.Ordinal)
                            : session.Permissions
                                .Append(CommercePermissionCodes.SalesBelowCost)
                                .ToHashSet(StringComparer.Ordinal),
                        credit,
                        session.DisplayName, CostCenterId: runtime.CostCenter.CostCenterId,
                        WithholdingAdjustments: request.WithholdingAdjustments),
                    ct, async (draft, documentId, token) =>
                        await ordersServer.PrepareRecoveredCheckoutAsync(draft, documentId.Value, session, token));
                if (authorization is not null)
                    await authorizer.CompleteAsync(authorization, ct);
                synchronization.Signal(PosSynchronizationTrigger.LocalOutbox);
                // The sale is already durably issued at this point. Every completed
                // sale opens the local drawer, including offline sales. A disconnected
                // drawer must not turn a successful sale into a 409.
                cashDrawer.TryOpen();
                return Results.Ok(result);
            }
            catch (PosOrdersServerException error)
            {
                if (error.Code == Auraly.Contracts.Orders.OrderRecoveryLostException.Code &&
                    (await drafts.GetAsync(new DraftId(draftId), ct))?.OrderRecoveryClaimId is { } claimId)
                {
                    var session = sessions.Required();
                    await drafts.DiscardReleasedOrderAsync(claimId, ct, session.WorkSessionId, session.UserId);
                }
                return Results.Problem(error.Message, statusCode: error.StatusCode, title: error.Code);
            }
            catch (InvalidOperationException error)
            {
                return Results.Conflict(new { detail = error.Message });
            }
            catch (UnauthorizedAccessException error)
            {
                return Results.Json(
                    new { detail = error.Message },
                    contentType: "application/json; charset=utf-8",
                    statusCode: StatusCodes.Status403Forbidden);
            }
        });

        edge.MapGet("/sales/{documentId:guid}/fiscal-status", async (
            Guid documentId,
            PosEdgeSaleStore sales,
            CancellationToken ct) =>
        {
            var status = await sales.GetFiscalStatusAsync(new DocumentId(documentId), ct);
            return status is null ? Results.NotFound() : Results.Ok(status);
        });

        edge.MapPost("/sales/{documentId:guid}/reprint", async (
            Guid documentId,
            PosSaleCompletionService completion,
            PosSaleHostSettings settings,
            PosLocalSessionAccessor sessions,
            CancellationToken ct) =>
        {
            var user = sessions.Required();
            if (!user.Permissions.Contains(CommercePermissionCodes.SalesReprint))
                return Results.Problem(
                    $"Permission '{CommercePermissionCodes.SalesReprint}' is required.",
                    statusCode: StatusCodes.Status403Forbidden);
            try
            {
                await completion.ReprintAsync(
                    new DocumentId(documentId),
                    new UserId(user.UserId),
                    settings.PaperWidthMillimeters,
                    ct);
                return Results.NoContent();
            }
            catch (KeyNotFoundException error)
            {
                return Results.NotFound(new { detail = error.Message });
            }
        });
        return edge;
    }

    private static PosSaleUblSnapshotContract BuildConnectedCreditUblSnapshot(
        PosDraft draft,
        IReadOnlyCollection<OfflineSalePayment> payments,
        PosSaleCreditTerms credit,
        PosFiscalHostSettings fiscal,
        PosCreditFiscalMaterial material)
    {
        var currency = draft.Lines.Select(line => line.CurrencyCode)
            .Distinct(StringComparer.Ordinal)
            .Single();
        var validFrom = fiscal.Series.ValidFrom
            ?? throw new InvalidOperationException(
                "La resolución fiscal local no conserva su fecha inicial.");
        var payment = payments.FirstOrDefault();
        var paymentMeans = payment is null
            ? "ZZZ"
            : PosSaleFiscalMappings.PaymentMeansCode(payment.MethodCode)
              ?? throw new InvalidOperationException(
                  "El medio de pago no tiene equivalencia fiscal configurada.");
        return new PosSaleUblSnapshotContract(
            material.FiscalIssuerConfigurationId,
            currency,
            "01",
            material.Supplier,
            material.Customer,
            new PosSaleUblAuthorizationContract(
                fiscal.Series.AuthorizationNumber,
                validFrom,
                fiscal.Series.ValidUntil,
                fiscal.Series.Prefix,
                fiscal.Series.AuthorizationRangeStart ?? fiscal.Series.RangeStart,
                fiscal.Series.AuthorizationRangeEnd ?? fiscal.Series.RangeEnd),
            material.SoftwareIdentificationCode,
            draft.Lines.Select((line, index) => new PosSaleUblLineContract(
                index + 1,
                line.ProductCode,
                "999",
                line.UnitCode,
                PosSaleFiscalMappings.TaxName(line.TaxCode),
                line.TaxRate)).ToArray(),
            "2",
            paymentMeans,
            DateOnly.FromDateTime(credit.DueDate.Date),
            payments.Select(value => value.Reference)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)));
    }

    private static PosFiscalHostSettings? ReadFiscalSettings(
        IConfiguration configuration,
        DeviceId deviceId)
    {
        if (string.IsNullOrWhiteSpace(configuration["PosEdge:Fiscal:SeriesId"]))
            return null;
        return new PosFiscalHostSettings(
            Required(configuration, "PosEdge:SupplierTaxId"),
            new FiscalTechnicalKey(
                PosEdgeProtectedSecret.UnprotectTechnicalKey(
                    Required(configuration, "PosEdge:SecretKeyDirectory"),
                    Required(configuration, "PosEdge:Fiscal:ProtectedTechnicalKey")),
                Required(configuration, "PosEdge:Fiscal:TechnicalKeyVersion")),
            Enum.Parse<FiscalEnvironment>(
                Required(configuration, "PosEdge:Fiscal:Environment"),
                ignoreCase: true),
            Required(configuration, "PosEdge:Fiscal:QrValidationUrl"),
            new PosEdgeSeriesProvision(
                RequiredGuid(configuration, "PosEdge:Fiscal:SeriesId"),
                deviceId,
                Required(configuration, "PosEdge:Fiscal:Prefix"),
                Required(configuration, "PosEdge:Fiscal:AuthorizationNumber"),
                RequiredLong(configuration, "PosEdge:Fiscal:RangeStart"),
                RequiredLong(configuration, "PosEdge:Fiscal:RangeEnd"),
                RequiredDate(configuration, "PosEdge:Fiscal:ValidUntil"),
                RequiredGuid(configuration, "PosEdge:Fiscal:FiscalAuthorizationId"),
                RequiredDate(configuration, "PosEdge:Fiscal:ValidFrom"),
                OptionalLong(configuration, "PosEdge:Fiscal:AuthorizationRangeStart",
                    RequiredLong(configuration, "PosEdge:Fiscal:RangeStart")),
                OptionalLong(configuration, "PosEdge:Fiscal:AuthorizationRangeEnd",
                    RequiredLong(configuration, "PosEdge:Fiscal:RangeEnd")),
                OptionalInt(configuration, "PosEdge:Fiscal:ExpirationWarningDays", 3),
                OptionalLong(configuration,
                    "PosEdge:Fiscal:RemainingNumberWarningThreshold", 100),
                OptionalBool(configuration, "PosEdge:Fiscal:ProductionActive", true)));
    }

    private static string Required(IConfiguration configuration, string key) =>
        string.IsNullOrWhiteSpace(configuration[key])
            ? throw new InvalidOperationException($"{key} is required.")
            : configuration[key]!;

    private static Guid RequiredGuid(IConfiguration configuration, string key) =>
        Guid.TryParse(Required(configuration, key), out var value) && value != Guid.Empty
            ? value
            : throw new InvalidOperationException($"{key} must be a non-empty GUID.");

    private static long RequiredLong(IConfiguration configuration, string key) =>
        long.TryParse(Required(configuration, key), out var value)
            ? value
            : throw new InvalidOperationException($"{key} must be an integer.");

    private static long OptionalLong(
        IConfiguration configuration, string key, long fallback) =>
        long.TryParse(configuration[key], out var value) ? value : fallback;

    private static int OptionalInt(
        IConfiguration configuration, string key, int fallback) =>
        int.TryParse(configuration[key], out var value) ? value : fallback;

    private static bool OptionalBool(
        IConfiguration configuration, string key, bool fallback) =>
        bool.TryParse(configuration[key], out var value) ? value : fallback;

    private static int RequiredInt(IConfiguration configuration, string key) =>
        int.TryParse(Required(configuration, key), out var value)
            ? value
            : throw new InvalidOperationException($"{key} must be an integer.");

    private static DateOnly RequiredDate(IConfiguration configuration, string key) =>
        DateOnly.TryParse(Required(configuration, key), out var value)
            ? value
            : throw new InvalidOperationException($"{key} must be an ISO date.");

    private static int RequiredPaperWidth(IConfiguration configuration)
    {
        var value = configuration.GetValue<int>("PosEdge:PaperWidthMillimeters");
        return value is 58 or 80
            ? value
            : throw new InvalidOperationException(
                "PosEdge:PaperWidthMillimeters must be 58 or 80.");
    }

    private sealed class ConfiguredPermissionProvider(UserPermissionSet permissionSet)
        : IUserPermissionSetProvider
    {
        public UserPermissionSet Get(TenantId tenantId, UserId userId)
        {
            if (tenantId != permissionSet.TenantId || userId != permissionSet.UserId)
                throw new UnauthorizedAccessException("The POS permission snapshot does not match.");
            return permissionSet;
        }
    }
}

internal sealed class PosSaleStorageInitializer(
    PosEdgeSaleStore sales,
    PosDraftIssuanceStore issuance,
    PosSaleHostSettings settings,
    PosFiscalRuntimeSettings fiscalRuntime) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await sales.InitializeAsync(cancellationToken);
        await issuance.InitializeAsync(cancellationToken);
        await sales.ProvisionDocumentSeriesAsync(settings.DocumentSeries, cancellationToken);
        if (fiscalRuntime.Current is { } fiscal)
            await sales.ProvisionSeriesAsync(fiscal.Series, cancellationToken);
        await sales.ProvisionDocumentSeriesAsync(settings.ReceiptDocumentSeries, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
