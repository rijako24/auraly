using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Auraly.Pos.Edge.Infrastructure;
using Auraly.Pos.Printing;

namespace Auraly.Pos.Edge.Host;

internal static class PosPeripheralModule
{
    public static IServiceCollection AddPosPeripherals(
        this IServiceCollection services,
        IConfiguration configuration,
        string databasePath)
    {
        services.AddSingleton<EscPosReceiptRenderer>();
        services.AddSingleton<HtmlReceiptPreviewRenderer>();
        services.AddSingleton<HalfLetterDocumentRenderer>();
        services.AddSingleton<CreditSaleAcknowledgementRenderer>();
        services.AddSingleton<IWindowsRawPrintJob>(SystemWindowsRawPrintJob.Instance);
        if (services.Any(registration => registration.ServiceType == typeof(PosDesktopSessions)))
        {
            services.AddSingleton<PosInteractivePeripherals>();
            services.AddSingleton<IWindowsRenderedPrintJob>(sp => sp.GetRequiredService<PosInteractivePeripherals>());
            services.AddSingleton<IReceiptPreviewLauncher>(sp => sp.GetRequiredService<PosInteractivePeripherals>());
        }
        else
        {
            services.AddSingleton<IWindowsRenderedPrintJob, SystemWindowsRenderedPrintJob>();
            services.AddSingleton<IReceiptPreviewLauncher, ShellReceiptPreviewLauncher>();
        }
        var dataDirectory = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
        var enrollmentPrinterMode = configuration["PosEdge:PrinterMode"]?.Trim();
        var enrollmentPrinterDefault = PosPrinterConfiguration.Default with
        {
            ReceiptMode = PosPrinterModes.IsValid(enrollmentPrinterMode ?? string.Empty)
                ? enrollmentPrinterMode!
                : PosPrinterConfiguration.Default.ReceiptMode
        };
        services.AddSingleton(new PosPrinterConfigurationStore(
            Path.Combine(dataDirectory, "printer-settings.json"),
            configuration["PosEdge:ReceiptOutputDirectory"]
                ?? Path.Combine(dataDirectory, "receipts"),
            enrollmentPrinterDefault,
            WindowsPrinterDiscovery.GetInstalledPrinters));
        services.AddSingleton<ConfigurableOrderDocumentPrinter>();
        services.AddSingleton<ConfigurablePosReceiptPrinter>();
        services.AddSingleton<RestaurantCommandTicketPrinter>();
        services.AddSingleton<RestaurantCommandPrintSignal>();
        services.AddSingleton<IPosReceiptPrinter>(sp =>
            sp.GetRequiredService<ConfigurablePosReceiptPrinter>());
        services.AddSingleton<PosCashMovementTicketPrinter>();
        services.AddSingleton<PortfolioPaymentReceiptRenderer>();
        services.AddSingleton<PosPortfolioPaymentTicketPrinter>();
        services.AddSingleton<PosCashDenominationCountTicketPrinter>();
        services.AddSingleton<PosWorkSessionClosurePrinter>();
        services.AddSingleton<IPosWorkSessionClosurePrinter>(sp =>
            sp.GetRequiredService<PosWorkSessionClosurePrinter>());
        services.AddSingleton<PosCashDrawer>();
        services.AddSingleton<PosScaleReader>();
        return services;
    }

    public static RouteGroupBuilder MapPosPeripheralEndpoints(
        this RouteGroupBuilder edge, bool allowLegacyImport = false)
    {
        edge.MapPost("/cash-drawer/open", OpenCashDrawerAsync);
        edge.MapGet("/configuration/printers", (
            PosPrinterConfigurationStore printers) =>
        {
            try
            {
                return Results.Ok(printers.GetView());
            }
            catch (InvalidDataException exception)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (InvalidOperationException exception)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (IOException exception)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        edge.MapPut("/configuration/printers", (
            PosPrinterConfiguration request,
            PosPrinterConfigurationStore printers,
            bool? importLegacy) =>
        {
            try
            {
                if (importLegacy is true)
                {
                    if (!allowLegacyImport) return Results.StatusCode(StatusCodes.Status403Forbidden);
                    printers.ImportLegacy(request);
                    return Results.NoContent();
                }
                var view = printers.SaveView(request);
                return Results.Ok(view);
            }
            catch (ArgumentException exception)
            {
                return Results.ValidationProblem(
                    new Dictionary<string, string[]>
                    {
                        [nameof(PosPrinterConfiguration)] = [exception.Message]
                    });
            }
            catch (InvalidOperationException exception)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (IOException exception)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        edge.MapGet("/configuration/restaurant-command-printers", (
            PosPrinterConfigurationStore printers) =>
            Results.Ok(printers.CommandProfiles()));
        edge.MapPut("/configuration/restaurant-command-printers/{key}", (
            string key, RestaurantCommandPrinterProfile request,
            PosPrinterConfigurationStore printers,
            RestaurantCommandPrintSignal signal) =>
        {
            if (!string.Equals(key, request.Key, StringComparison.Ordinal))
                return Results.BadRequest();
            try
            {
                var saved = printers.SaveCommandProfile(request);
                signal.Wake();
                return Results.Ok(saved);
            }
            catch (ArgumentException error)
            { return Results.ValidationProblem(new Dictionary<string, string[]>
                { [nameof(RestaurantCommandPrinterProfile)] = [error.Message] }); }
            catch (IOException error)
            { return Results.Problem(error.Message, statusCode: 503); }
        });
        edge.MapDelete("/configuration/restaurant-command-printers/{key}", (
            string key, PosPrinterConfigurationStore printers) =>
            printers.DeleteCommandProfile(key)
                ? Results.NoContent() : Results.NotFound());

        edge.MapPost("/print/restaurant-command", async (
            PrintRestaurantCommandRequest request,
            RestaurantCommandTicketPrinter printer, CancellationToken ct) =>
        {
            try
            {
                await printer.PrintAsync(request, ct);
                return Results.NoContent();
            }
            catch (ArgumentException error)
            { return Results.ValidationProblem(new Dictionary<string, string[]>
                { [nameof(PrintRestaurantCommandRequest)] = [error.Message] }); }
            catch (Exception error) when (error is IOException or
                InvalidOperationException or PlatformNotSupportedException)
            { return Results.Problem(error.Message, statusCode: 503); }
        });

        edge.MapPost("/print/receipt", async (
            DirectPrintReceiptRequest request,
            string? workflow,
            string? format,
            ConfigurablePosReceiptPrinter printer,
            CancellationToken ct) =>
        {
            var orderTicketWorkflow = workflow == "order-tickets";
            if (request.DocumentId == Guid.Empty ||
                (orderTicketWorkflow
                    ? request.DocumentType != "Order"
                    : !PosSaleDocumentTypes.IsSupported(request.DocumentType) &&
                      !(request.DocumentType == "SalesReturn" && request.SalesReturnPrintDetails is not null)))
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    [nameof(request)] = ["El documento para imprimir no es válido."]
                });
            if (workflow is not (null or "pos" or "order-tickets"))
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    [nameof(workflow)] = ["El flujo de impresión no es válido."]
                });
            try
            {
                var receipt = new PosReceipt(
                    Guid.NewGuid(),
                    new DocumentId(request.DocumentId),
                    request.DocumentNumber,
                    request.FiscalNumber,
                    request.IssuedAt,
                    request.CustomerIdentification,
                    request.Lines,
                    request.Payments,
                    request.UntaxedAmount,
                    request.TaxAmount,
                    request.PayableAmount,
                    request.Cufe,
                    request.QrPayload,
                    80,
                    request.DocumentType,
                    request.CompanyName,
                    request.CompanyLogoSource,
                    CustomerName: request.CustomerName,
                    BusinessName: request.BusinessName,
                    WarehouseName: request.WarehouseName,
                    CreditAcknowledgement: request.CreditAcknowledgement,
                    InvoicePrintDetails: request.InvoicePrintDetails,
                    PayableRoundingAmount: request.PayableRoundingAmount,
                    FiscalStatus: request.FiscalStatus, SalesReturnPrintDetails: request.SalesReturnPrintDetails);
                await printer.PrintConfiguredAsync(receipt, format, orderTicketWorkflow, ct);
                return Results.NoContent();
            }
            catch (Exception exception) when (
                exception is IOException or InvalidOperationException or ArgumentException)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        edge.MapPost("/print/cash-movement", async (
            PosCashMovementTicket request,
            string? format,
            PosCashMovementTicketPrinter printer,
            CancellationToken ct) =>
        {
            try
            {
                await printer.PrintAsync(request, format, ct);
                return Results.NoContent();
            }
            catch (ArgumentException exception)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    [nameof(request)] = [exception.Message]
                });
            }
            catch (Exception exception) when (
                exception is IOException or InvalidOperationException)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        edge.MapPost("/print/portfolio-payment", async (
            PortfolioPaymentReceipt request,
            string? format,
            PosPortfolioPaymentTicketPrinter printer,
            CancellationToken ct) =>
        {
            try
            {
                await printer.PrintAsync(request, format, ct);
                return Results.NoContent();
            }
            catch (ArgumentException exception)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                    { [nameof(request)] = [exception.Message] });
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                return Results.Problem(exception.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        edge.MapPost("/print/work-session-closure", async (
            WorkSessionClosureView closure,
            IPosWorkSessionClosurePrinter printer,
            CancellationToken ct) =>
        {
            try
            {
                await printer.PrintAsync(closure, ct);
                return Results.NoContent();
            }
            catch (Exception exception) when (
                exception is IOException or InvalidOperationException)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        edge.MapPost("/render/work-session-closure", (
            WorkSessionClosureView closure,
            PosWorkSessionClosurePrinter printer) =>
            Results.Ok(new WorkSessionClosureReceiptView(
                printer.RenderHtml(closure))));

        edge.MapPost("/print/cash-denomination-count", async (
            PosCashDenominationCountTicket request,
            PosCashDenominationCountTicketPrinter printer,
            CancellationToken ct) =>
        {
            try
            {
                await printer.PrintAsync(request, ct);
                return Results.NoContent();
            }
            catch (ArgumentException exception)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    [nameof(request)] = [exception.Message]
                });
            }
            catch (Exception exception) when (
                exception is IOException or InvalidOperationException)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        edge.MapPost("/scale/read", async (
            PosScaleReader scale,
            CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await scale.ReadAsync(ct));
            }
            catch (Exception exception) when (
                exception is IOException or InvalidOperationException or ArgumentException)
            {
                return Results.Problem(
                    exception.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        return edge;
    }

    private static async Task<IResult> OpenCashDrawerAsync(
        HttpContext context, PosCashDrawer drawer, ILogger<PosCashDrawer> logger, CancellationToken ct)
    {
        if (context.RequestServices.GetService<PosLocalIdentityStore>() is { } identities)
        {
            var user = await identities.ResolveAsync(
                context.Request.Headers["X-Auraly-User-Session"].ToString(), ct);
            if (user is null)
                return Results.Problem("Inicia sesión en este dispositivo para abrir el cajón.",
                    statusCode: StatusCodes.Status401Unauthorized, title: "LocalLoginRequired");
            if (!user.Permissions.Contains(WorkSessionPermissionCodes.OpenCashDrawer))
                return Results.Problem("Tu usuario no tiene permiso para abrir el cajón de dinero.",
                    statusCode: StatusCodes.Status403Forbidden, title: "PermissionDenied");
            if (context.RequestServices.GetService<PosDesktopSessions>() is not null &&
                user.WorkSessionId == Guid.Empty)
                return Results.Problem("Abre una sesión de caja local para abrir el cajón.",
                    statusCode: StatusCodes.Status409Conflict, title: "WorkSessionRequired");
        }
        else if (context.RequestServices.GetService<PosOnlineDrawerAuthorization>() is { } online)
        {
            using var verification = CancellationTokenSource.CreateLinkedTokenSource(ct);
            verification.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                if (!await online.AllowsAsync(context, verification.Token))
                    return Results.Problem("Se requiere un turno activo y permiso para abrir el cajón.",
                        statusCode: StatusCodes.Status403Forbidden, title: "PermissionDenied");
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                                          or System.Text.Json.JsonException ||
                                          error is OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("No se pudo validar la autorización online del cajón ({ErrorType}).",
                    error.GetType().Name);
                return Results.Problem("No se pudo verificar el permiso para abrir el cajón.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }
        try
        {
            drawer.Open();
            return Results.NoContent();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            return Results.Problem(error.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
