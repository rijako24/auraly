using Auraly.Contracts.Organization;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Pos.Edge.Host;
using Auraly.Pos.Edge.Infrastructure;
using Auraly.Pos.Printing;
using Microsoft.Data.Sqlite;
using System.IO.Ports;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Auraly.Pos.Edge.Host.Tests;

public sealed class PosConfigurationTests
{
    [Fact]
    public async Task Restaurant_receiver_claims_once_and_does_not_print_again_on_duplicate_wake()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(),
            "auraly-command-receiver-" + Guid.NewGuid().ToString("N"));
        try
        {
            var configuration = new PosPrinterConfigurationStore(
                Path.Combine(directory, "printer-settings.json"),
                Path.Combine(directory, "receipts"),
                installedPrinterProvider: () => ["Cocina"]);
            configuration.SaveCommandProfile(new("COCINA", "Cocina", 80));
            var card = new RestaurantCommandCardView(Guid.NewGuid(), Guid.NewGuid(),
                "Cocina", "PED01-00000003", "Pending", DateTimeOffset.UtcNow, "version",
                [new(Guid.NewGuid(), 1.375m, "Hamburguesa", "Ana", DateTimeOffset.UtcNow)],
                RestaurantOrderMode: "Delivery", OrderCustomerName: "Ana de prueba",
                OrderCustomerPhone: "3005551941", OrderDeliveryAddress: "Carrera 4 # 12-31");
            var raw = new RecordingRawPrintJob();
            var handler = new RestaurantPrintHandler(card);
            using var http = new HttpClient(handler) { BaseAddress = new Uri("https://auraly.test") };
            var signal = new RestaurantCommandPrintSignal();
            var receiver = new RestaurantCommandPrintReceiver(http,
                new PosDeviceCredentials(Guid.NewGuid(), "secret"), signal,
                configuration, new(configuration, raw),
                new PosSynchronizationEventLog(TimeProvider.System),
                NullLogger<RestaurantCommandPrintReceiver>.Instance);
            await receiver.StartAsync(CancellationToken.None);
            try
            {
                await handler.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5));
                signal.Wake();
                await handler.SecondClaim.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(["Cocina"], raw.PrinterNames);
                var ticket = System.Text.Encoding.ASCII.GetString(Assert.Single(raw.Jobs));
                Assert.Contains("Domicilio\nPedido: PED01-00000003\nNombre: Ana de prueba\nTelefono: 3005551941\nDireccion: Carrera 4 # 12-31", ticket);
                Assert.Contains("1.375 x Hamburguesa", ticket);
                Assert.Equal(1, handler.AcknowledgementCount);
            }
            finally { await receiver.StopAsync(CancellationToken.None); receiver.Dispose(); }
        }
        finally
        {
            var settings = Path.Combine(directory, "printer-settings.json");
            if (File.Exists(settings)) File.Delete(settings);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(58, null, "Mesa M-4")]
    [InlineData(80, null, "Mesa M-4")]
    [InlineData(58, "Pickup", "Recogida")]
    [InlineData(80, "Pickup", "Recogida")]
    [InlineData(58, "Delivery", "Domicilio")]
    [InlineData(80, "Delivery", "Domicilio")]
    public void Restaurant_ticket_keeps_station_order_source_and_per_item_notes_without_prices(
        int width, string? orderMode, string expectedSource)
    {
        var receivedAt = new DateTimeOffset(2026, 12, 3, 17, 7, 0, TimeSpan.Zero);
        var card = new RestaurantCommandCardView(Guid.Parse("7e54ce86-0000-0000-0000-000000000001"), Guid.NewGuid(),
            "Cocina", orderMode is null ? "M-4" : "PED01-00000003", "Pending", receivedAt,
            "version", [new(Guid.NewGuid(), 2, "Hamburguesa", "Ana",
                DateTimeOffset.UtcNow, "Sin cebolla")], RestaurantOrderMode: orderMode,
            OrderCustomerName: "Ana de prueba", OrderCustomerPhone: "3005551941",
            OrderDeliveryAddress: orderMode == "Pickup" ? null : "Carrera 4 # 12-31 Torre 2, apartamento 104");
        var bytes = RestaurantCommandTicketRenderer.Render(card, width);
        var text = System.Text.Encoding.ASCII.GetString(bytes);
        Assert.Contains("Cocina", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"Nro. de comanda: 7E54CE86\nFecha y hora: {receivedAt.ToLocalTime():dd/MM/yyyy HH:mm}\n", text);
        Assert.DoesNotContain("Ronda", text);
        Assert.Contains(expectedSource, text);
        Assert.Contains("2 x Hamburguesa", text);
        Assert.Contains("Sin cebolla", text);
        if (orderMode is null)
        {
            Assert.Contains("  Ana\n", text);
            Assert.DoesNotContain("Pedido:", text);
            Assert.DoesNotContain("Nombre:", text);
            Assert.DoesNotContain("Telefono:", text);
        }
        else
        {
            Assert.Contains($"{expectedSource}\nPedido: PED01-00000003\nNombre: Ana de prueba\nTelefono: 3005551941\n", text);
            Assert.DoesNotContain("  Ana\n", text);
        }
        if (orderMode == "Delivery")
        {
            Assert.Contains("Direccion: Carrera 4 # 12-31", text);
            Assert.Contains("apartamento 104", text);
            Assert.All(text.Split('\n').Where(line => !line.Contains('\x1b')),
                line => Assert.True(line.Length <= (width == 58 ? 32 : 42), line));
        }
        else Assert.DoesNotContain("Direccion:", text);
        Assert.DoesNotContain("$", text);
        Assert.Equal(new byte[] { 0x1B, 0x64, 0x01, 0x1D, 0x56, 0x41, 0x03 },
            bytes[^7..]);
    }

    [Fact]
    public void Restaurant_correction_ticket_shows_removed_item_and_current_command()
    {
        var card = new RestaurantCommandCardView(Guid.NewGuid(), Guid.NewGuid(),
            "Cocina", "M-4", "Preparing", DateTimeOffset.UtcNow,
            "version", [new(Guid.NewGuid(), 1, "Pasta", "Ana",
                DateTimeOffset.UtcNow)]);
        var text = System.Text.Encoding.ASCII.GetString(
            RestaurantCommandTicketRenderer.Render(card, 80, printKind: "Correction",
                removedQuantity: 2, removedProductName: "Hamburguesa"));
        Assert.Contains("COMANDA ACTUALIZADA", text);
        Assert.Contains("RETIRAR 2 x Hamburguesa", text);
        Assert.Contains("1 x Pasta", text);
        Assert.DoesNotContain("2 x Hamburguesa\n", text.Replace("RETIRAR 2 x Hamburguesa\n", ""));
    }

    [Fact]
    public void Restaurant_fully_cancelled_ticket_has_no_active_items()
    {
        var card = new RestaurantCommandCardView(Guid.NewGuid(), Guid.NewGuid(),
            "Barra", "M-2", "Cancelled", DateTimeOffset.UtcNow,
            "version", [new(Guid.NewGuid(), 1, "Cóctel", "Luis",
                DateTimeOffset.UtcNow)]);
        var text = System.Text.Encoding.ASCII.GetString(
            RestaurantCommandTicketRenderer.Render(card, 58, printKind: "Correction",
                removedQuantity: 1, removedProductName: "Cóctel"));
        Assert.Contains("COMANDA ANULADA", text);
        Assert.Contains("Sin productos activos", text);
        Assert.DoesNotContain("1 x Coctel\n", text.Replace("RETIRAR 1 x Coctel\n", ""));
    }

    [Fact]
    public void Restaurant_command_profiles_are_local_and_do_not_change_cashier_printers()
    {
        var directory = Path.Combine(Path.GetTempPath(),
            "auraly-command-profile-" + Guid.NewGuid().ToString("N"));
        var settings = Path.Combine(directory, "printer-settings.json");
        try
        {
            var store = new PosPrinterConfigurationStore(settings,
                Path.Combine(directory, "receipts"),
                installedPrinterProvider: () => ["Caja", "Pedidos", "Cocina"]);
            var profile = store.SaveCommandProfile(
                new("cocina", "Cocina", 80, 2, true));
            Assert.Equal("Cocina", Assert.Single(store.CommandProfiles()).PrinterName);
            Assert.Equal(2, profile.Copies);
            Assert.Throws<ArgumentException>(() => store.SaveCommandProfile(
                new("barra", "Impresora inexistente", 80)));
            store.SaveView(new PosPrinterConfiguration(PosPrinterModes.WindowsRaw,
                "Caja", 80, null, PosPrinterName: "Caja",
                OrderPrinterName: "Pedidos"));
            Assert.Equal("Cocina", Assert.Single(store.CommandProfiles()).PrinterName);
            Assert.Equal("Caja", store.Load().PosPrinterName);
            Assert.True(store.DeleteCommandProfile("cocina"));
            Assert.Empty(store.CommandProfiles());
            Assert.Equal("Caja", store.Load().PosPrinterName);
        }
        finally
        {
            if (File.Exists(settings)) File.Delete(settings);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(PrintTemplateFormats.Receipt)]
    [InlineData(PrintTemplateFormats.HalfLetter)]
    [InlineData(PrintTemplateFormats.Letter)]
    public void Return_uses_the_existing_invoice_printer_route(string format)
    {
        var configuration = new PosPrinterConfiguration(PosPrinterModes.WindowsRaw,
            "Tirilla predeterminada", 58, "Hoja predeterminada",
            TemplateRoutes: [new("SalesInvoice", format, "Impresora de facturas")],
            PosOutputFormat: format);
        Assert.Equal("Impresora de facturas", configuration.PrinterFor("SalesReturn", format));
        Assert.Equal(configuration.PrinterFor("SalesInvoice", format), configuration.PrinterFor("SalesReturn", format));
    }

    [Fact]
    public async Task Selected_invoice_format_uses_its_printer_without_changing_order_default()
    {
        var directory = Path.Combine(Path.GetTempPath(), "auraly-format-route-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"), Path.Combine(directory, "receipts"),
                installedPrinterProvider: () => ["Caja", "Hoja", "Pedidos"]);
            store.SaveView(new PosPrinterConfiguration(PosPrinterModes.WindowsRaw, "Caja", 80, null,
                PosPrinterName: "Caja", OrderPrinterName: "Pedidos",
                TemplateRoutes: [
                    new("SalesInvoice", PrintTemplateFormats.Receipt, "Caja"),
                    new("SalesReceipt", PrintTemplateFormats.Receipt, "Caja"),
                    new("SalesInvoice", PrintTemplateFormats.HalfLetter, "Hoja"),
                    new("SalesReceipt", PrintTemplateFormats.HalfLetter, "Hoja"),
                    new("Order", PrintTemplateFormats.HalfLetter, "Pedidos")
                ]));
            var rendered = new RecordingRenderedPrintJob();
            var printer = new ConfigurablePosReceiptPrinter(store,
                new EscPosReceiptRenderer(), new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(), rendered,
                new ConfigurableOrderDocumentPrinter(store, new HalfLetterDocumentRenderer(), rendered),
                new CreditSaleAcknowledgementRenderer());

            await printer.PrintConfiguredAsync(Receipt(), PrintTemplateFormats.HalfLetter, false);
            await printer.PrintConfiguredAsync(Receipt() with { DocumentType = "SalesReceipt" }, PrintTemplateFormats.HalfLetter, false);
            await printer.PrintOrderAsync(Receipt() with { DocumentType = "Order" });

            Assert.Equal(["Hoja", "Hoja", "Pedidos"], rendered.PrinterNames);
            Assert.Equal(PrintTemplateFormats.Receipt, store.Load().PosOutputFormat);
            Assert.Throws<InvalidOperationException>(() => store.LoadForPosPrinting(PrintTemplateFormats.Letter));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Pending_rendered_print_does_not_delay_edge_shutdown()
    {
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo(
                OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        if (OperatingSystem.IsWindows())
        {
            process.StartInfo.ArgumentList.Add("-NoProfile");
            process.StartInfo.ArgumentList.Add("-Command");
            process.StartInfo.ArgumentList.Add("Start-Sleep -Seconds 60");
        }
        else
        {
            process.StartInfo.ArgumentList.Add("-c");
            process.StartInfo.ArgumentList.Add("sleep 60");
        }
        Assert.True(process.Start());
        using var applicationStopping = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var waiting = SystemWindowsRenderedPrintJob.WaitForExitAsync(
                process, CancellationToken.None, applicationStopping.Token);
            applicationStopping.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            await process.WaitForExitAsync(deadline.Token);
            Assert.True(process.HasExited);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task Accounting_settlement_configuration_is_replaced_atomically_for_offline_use()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-settlement-config-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            var store = new PosCatalogStore($"Data Source={Path.Combine(directory, "catalog.db")}");
            await store.InitializeAsync();
            var bankId = Guid.NewGuid();
            var form = new Auraly.Contracts.Catalog.PaymentMethodView(Guid.NewGuid(), "WIRE", "Banco configurado",
                Guid.NewGuid(), "Transfer", "Transferencia", Guid.NewGuid(), "111005", "Banco configurado", bankId,
                true, true, true, true, true, 10, 1, new byte[8]);

            await store.ApplySettlementConfigurationAsync(new(
                true,
                [new PosBankAccount(bankId, "Principal", "Banco prueba", "1234",
                    "Corriente", true, "AQID")],
                new Auraly.Contracts.Catalog.PaymentMethodCatalogSnapshot(2, [form])));

            var reopened = new PosCatalogStore($"Data Source={Path.Combine(directory, "catalog.db")}");
            await reopened.InitializeAsync();
            var enabled = await reopened.SettlementConfigurationAsync();
            Assert.True(enabled.IsAccountingEnabled);
            Assert.Equal(bankId, Assert.Single(enabled.BankAccounts).BankAccountId);
            Assert.Equal(2, enabled.PaymentMethods!.ContractVersion);
            var savedForm = Assert.Single(enabled.PaymentMethods.Forms);
            Assert.Equal(form.PaymentMethodId, savedForm.PaymentMethodId);
            Assert.Equal(form.AccountId, savedForm.AccountId);
            Assert.Equal(form.RowVersion, savedForm.RowVersion);

            var cashForms = Enumerable.Range(0, 215).Select(index => form with
            {
                PaymentMethodId = Guid.NewGuid(), Code = $"CASH-{index:000}", Name = $"Caja {index:000}",
                MethodCode = "Cash", BankAccountId = null, SortOrder = index,
                IsActive = index != 214, UseForSales = index != 213
            }).ToArray();
            await store.ApplySettlementConfigurationAsync(new(true, [],
                new Auraly.Contracts.Catalog.PaymentMethodCatalogSnapshot(2, [form, ..cashForms])));
            var noTransfers = await reopened.PaymentMethodsPageAsync(new(1, 100, Usage: "Sales", ExcludeMethodCode: "Transfer"));
            Assert.Equal(213, noTransfers.TotalCount);
            Assert.All(noTransfers.Items, item => Assert.NotEqual("Transfer", item.MethodCode));
            var first = await reopened.PaymentMethodsPageAsync(new(1, 100, Usage: "Sales", MethodCode: "Cash"));
            var second = await reopened.PaymentMethodsPageAsync(new(2, 100, Usage: "Sales", MethodCode: "Cash"));
            var last = await reopened.PaymentMethodsPageAsync(new(3, 100, Usage: "Sales", MethodCode: "Cash"));
            Assert.Equal(213, first.TotalCount);
            Assert.Equal(100, first.Items.Count);
            Assert.Equal(100, second.Items.Count);
            Assert.Equal(13, last.Items.Count);
            Assert.Equal(cashForms.Select(value => value.PaymentMethodId).Take(213),
                first.Items.Concat(second.Items).Concat(last.Items).Select(value => value.PaymentMethodId));
            var searched = await reopened.PaymentMethodsPageAsync(new(Search: "Caja 110", Usage: "Sales", MethodCode: "Cash"));
            Assert.Equal(cashForms[110].PaymentMethodId, Assert.Single(searched.Items).PaymentMethodId);
            Assert.Empty((await reopened.PaymentMethodsPageAsync(new(Usage: "Sales", MethodCode: "CreditCard"))).Items);
            await Assert.ThrowsAsync<ArgumentException>(() => reopened.PaymentMethodsPageAsync(new(PageSize: 101, Usage: "Sales")));
            await Assert.ThrowsAsync<ArgumentException>(() => reopened.PaymentMethodsPageAsync(new(Usage: "Payroll")));

            await store.ApplySettlementConfigurationAsync(new(false, []));
            var disabled = await store.SettlementConfigurationAsync();
            Assert.False(disabled.IsAccountingEnabled);
            Assert.Empty(disabled.BankAccounts);
            Assert.Null(disabled.PaymentMethods);
            await Assert.ThrowsAsync<InvalidDataException>(() => reopened.PaymentMethodsPageAsync(new(Usage: "Sales")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Warehouse_policy_push_is_applied_in_memory_and_persisted_for_offline_restart()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-warehouse-policy-" + Guid.NewGuid().ToString("N"));
        try
        {
            var enrollment = EnrollmentPackage(allowsNegativeStock: false);
            var store = new PosEdgeEnrollmentStore(
                Path.Combine(directory, "enrollment.protected"),
                Path.Combine(directory, "keys"), Path.Combine(directory, "auraly-pos.db"));
            store.Save(enrollment);
            var runtime = new PosEdgeRuntimeContext(
                new TenantId(enrollment.TenantId),
                new BusinessId(enrollment.BusinessId),
                new WarehouseId(enrollment.WarehouseId),
                new DeviceId(enrollment.DeviceId),
                warehouseAllowsNegativeStock: false);
            var events = new PosSynchronizationEventLog(TimeProvider.System);
            var sink = new PosWarehousePolicySink(
                runtime, store, events, NullLogger<PosWarehousePolicySink>.Instance);

            await sink.ApplyAsync(true);

            Assert.True(runtime.WarehouseAllowsNegativeStock);
            Assert.True(store.Load()!.WarehouseAllowsNegativeStock);
            var policyEvent = Assert.Single(events.Read());
            Assert.Equal("Bodega", policyEvent.Category);
            Assert.Contains("permite", policyEvent.Detail, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Remote_unenrollment_removes_only_the_protected_enrollment_identity()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-unenrollment-" + Guid.NewGuid().ToString("N"));
        try
        {
            var databasePath = Path.Combine(directory, "auraly-pos.db");
            Directory.CreateDirectory(directory);
            File.WriteAllText(databasePath, "audit-data");
            var store = new PosEdgeEnrollmentStore(
                Path.Combine(directory, "enrollment.protected"),
                Path.Combine(directory, "keys"), Path.Combine(directory, "auraly-pos.db"));
            store.Save(EnrollmentPackage(allowsNegativeStock: false));

            store.Clear();

            Assert.Null(store.Load());
            Assert.True(File.Exists(databasePath));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Enrollment_preview_is_used_until_the_cashier_configures_a_printer()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-printer-default-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"),
                PosPrinterConfiguration.Default with
                {
                    ReceiptMode = PosPrinterModes.BrowserPreview
                });

            Assert.Equal(PosPrinterModes.BrowserPreview, store.Load().ReceiptMode);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("Microsoft Print to PDF")]
    [InlineData("Adobe PDF")]
    [InlineData("Microsoft XPS Document Writer")]
    public void Virtual_document_printers_require_rendered_output(string printerName)
    {
        Assert.True(WindowsPrinterOutput.RequiresRenderedDocument(printerName));
        Assert.False(WindowsPrinterOutput.RequiresRenderedDocument("EPSON TM-T20III Receipt"));
    }

    [Fact]
    public async Task Virtual_document_printer_receives_rendered_receipt_without_browser_dialog()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-pdf-printer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw,
                "Microsoft Print to PDF",
                80,
                "Microsoft Print to PDF",
                PosPrinterName: "Microsoft Print to PDF",
                OrderPrinterName: "Microsoft Print to PDF"));
            var raw = new RecordingRawPrintJob();
            var rendered = new RecordingRenderedPrintJob();
            var documents = new ConfigurableOrderDocumentPrinter(
                store, new HalfLetterDocumentRenderer(), rendered);
            var printer = new ConfigurablePosReceiptPrinter(
                store,
                new EscPosReceiptRenderer(),
                new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(),
                rendered,
                documents,
                new CreditSaleAcknowledgementRenderer());

            var receipt = Receipt();
            await printer.PrintAsync(receipt);
            Assert.Empty(raw.PrinterNames);
            Assert.Single(rendered.PrinterNames);
            Assert.Equal("Microsoft Print to PDF", rendered.PrinterNames[0]);
            Assert.Contains("<!doctype html>", rendered.Documents[0],
                StringComparison.OrdinalIgnoreCase);
            var now = DateTimeOffset.UtcNow;
            await new PosWorkSessionClosurePrinter(store, rendered).PrintAsync(
                new WorkSessionClosureView(
                    Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Negocio",
                    Guid.NewGuid(), "Bodega", Guid.NewGuid(), "Cajero", null,
                    now.AddHours(-8), now, 10m, 0, 0, 10m, 10m, 10m, 0, null,
                    [new WorkSessionPaymentTotal("Cash", 10m, 0, 0, 10m, 10m, 0)]),
                CancellationToken.None);

            Assert.Equal(2, rendered.PrinterNames.Count);
            Assert.Contains("Arqueo de caja", rendered.Documents[1],
                StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Receipt_only_enrollment_does_not_require_or_emit_fiscal_secrets()
    {
        var package = new PosEnrollmentPackage(
            Guid.NewGuid(),
            "device-secret",
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Negocio",
            "01",
            "Bodega",
            false,
            Guid.NewGuid(),
            "Cajero",
            new PosEnrollmentDocumentSeries(
                Guid.NewGuid(), "SalesInvoice", "VTA", "01", 8, 1, 99_999_999),
            null,
            new PosEnrollmentDocumentSeries(
                Guid.NewGuid(), "SalesReceipt", "CVI", "01", 8, 1, 99_999_999),
            null,
            DateTimeOffset.UtcNow,
            "Comercializadora Uno",
            "data:image/png;base64,AA==");

        var configuration = PosEdgeEnrollmentStore.ToConfiguration(
            package,
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db"));

        Assert.Equal(
            package.ReceiptDocumentSeries.SeriesId.ToString("D"),
            configuration["PosEdge:Documents:SalesReceipt:SeriesId"]);
        Assert.Equal("Comercializadora Uno", configuration["PosEdge:CompanyName"]);
        Assert.Equal("data:image/png;base64,AA==",
            configuration["PosEdge:CompanyLogoSource"]);
        Assert.DoesNotContain(
            configuration.Keys,
            key => key.StartsWith("PosEdge:Fiscal:", StringComparison.Ordinal));
        Assert.DoesNotContain("PosEdge:SupplierTaxId", configuration.Keys);
    }

    [Fact]
    public async Task Invoices_from_orders_use_the_same_format_and_printer_as_pos()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-orders-sheet-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw,
                "Tirilla",
                80,
                "Media carta",
                PosPrinterName: "Factura POS",
                PosOutputFormat: PrintTemplateFormats.HalfLetter,
                OrderPrinterName: "Pedidos"));
            var raw = new RecordingRawPrintJob();
            var rendered = new RecordingRenderedPrintJob();
            var documents = new ConfigurableOrderDocumentPrinter(
                store, new HalfLetterDocumentRenderer(), rendered);
            var printer = new ConfigurablePosReceiptPrinter(
                store,
                new EscPosReceiptRenderer(),
                new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(),
                rendered,
                documents,
                new CreditSaleAcknowledgementRenderer());

            var receipt = Receipt();
            await printer.PrintSalesDocumentsAsync([new OnlineSalesReceipt(
                receipt.DocumentId.Value,
                receipt.DocumentType,
                receipt.DocumentNumber,
                receipt.FiscalNumber,
                receipt.IssuedAt,
                receipt.CustomerIdentification,
                receipt.Lines.Select(line => new OnlineSalesReceiptLine(
                    line.ProductCode, line.Description, line.Quantity,
                    line.UnitPrice, line.Discount, line.Tax, line.Total)).ToArray(),
                receipt.Payments.Select(payment => new OnlineSalesPayment(
                    payment.MethodCode, payment.Amount, payment.Reference)).ToArray(),
                receipt.UntaxedAmount,
                receipt.TaxAmount,
                receipt.PayableAmount,
                receipt.Cufe,
                receipt.QrPayload,
                null,
                "Cliente")]);

            Assert.Empty(raw.PrinterNames);
            Assert.Equal(["Factura POS"], rendered.PrinterNames);
            Assert.Contains("Comprobante de venta", rendered.Documents.Single());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Prepared_box_updates_logo_on_configuration_sync_and_keeps_it_offline()
    {
        var directory = Path.Combine(Path.GetTempPath(),
            "auraly-prepared-logo-" + Guid.NewGuid().ToString("N"));
        try
        {
            var package = EnrollmentPackage(allowsNegativeStock: false) with
            { CompanyLogoSource = "data:image/png;base64,AA==" };
            var store = new PosEdgeEnrollmentStore(
                Path.Combine(directory, "enrollment.protected"),
                Path.Combine(directory, "keys"), Path.Combine(directory, "auraly-pos.db"));
            store.Save(package);
            var workstation = new PosWorkstationIdentity(
                "POS-1", "Sede", "Bodega", "Cajero", "Empresa",
                package.CompanyLogoSource);
            var version = "\"logo-one\"";
            var requests = 0;
            var downloads = 0;
            using var client = new HttpClient(new BrandingResponseHandler(request =>
            {
                requests++;
                Assert.Equal(package.DeviceId.ToString("D"),
                    request.Headers.GetValues("X-Auraly-Device-Id").Single());
                Assert.Equal(package.DeviceSecret,
                    request.Headers.GetValues("X-Auraly-Device-Secret").Single());
                var unchanged = request.Headers.IfNoneMatch.Any(tag => tag.Tag == version);
                if (unchanged) return new HttpResponseMessage(HttpStatusCode.NotModified);
                downloads++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Headers = { ETag = new EntityTagHeaderValue(version) },
                    Content = JsonContent.Create(new
                    {
                        package.TenantId, DisplayName = "Empresa", LegalName = "Empresa",
                        LogoUrl = downloads == 1
                            ? "data:image/png;base64,AQ=="
                            : "data:image/png;base64,Ag==",
                        Nit = (string?)null, VerificationDigit = (string?)null
                    })
                };
            })) { BaseAddress = new Uri("https://auraly.test/") };
            var sync = new PosPreparedPrintBrandingSync(client,
                new PosDeviceCredentials(package.DeviceId, package.DeviceSecret),
                store, workstation);

            await sync.SynchronizeAsync(CancellationToken.None);
            Assert.Equal("data:image/png;base64,AQ==", workstation.PrintLogoSource);
            Assert.Equal(version, store.LoadPrintBrandingVersion());
            await sync.SynchronizeAsync(CancellationToken.None);
            Assert.Equal(2, requests);
            Assert.Equal(1, downloads);

            version = "\"logo-two\"";
            await sync.SynchronizeAsync(CancellationToken.None);
            Assert.Equal("data:image/png;base64,Ag==", workstation.PrintLogoSource);
            Assert.Equal(workstation.PrintLogoSource, store.Load()!.CompanyLogoSource);
            Assert.Equal(version, store.LoadPrintBrandingVersion());
            Assert.True(store.TryUpdatePackage(current => current with
                { WarehouseAllowsNegativeStock = true }));
            Assert.True(store.Load()!.WarehouseAllowsNegativeStock);
            Assert.Equal(version, store.LoadPrintBrandingVersion());
            Assert.Equal(workstation.PrintLogoSource, store.Load()!.CompanyLogoSource);

            var settings = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"), Path.Combine(directory, "receipts"));
            settings.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw, "Factura POS", 80, "Media carta",
                PosPrinterName: "Factura POS",
                PosOutputFormat: PrintTemplateFormats.HalfLetter,
                OrderPrinterName: "Pedidos"));
            var rendered = new RecordingRenderedPrintJob();
            var printer = new ConfigurablePosReceiptPrinter(settings,
                new EscPosReceiptRenderer(), new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(), rendered,
                new ConfigurableOrderDocumentPrinter(
                    settings, new HalfLetterDocumentRenderer(), rendered),
                new CreditSaleAcknowledgementRenderer(), workstation);
            await printer.PrintAsync(Receipt());
            Assert.Contains("data:image/png;base64,Ag==", Assert.Single(rendered.Documents));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class BrandingResponseHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Theory]
    [InlineData(PrintTemplateFormats.Receipt, false)]
    [InlineData(PrintTemplateFormats.HalfLetter, false)]
    [InlineData(PrintTemplateFormats.Receipt, true)]
    [InlineData(PrintTemplateFormats.HalfLetter, true)]
    public async Task Prepared_pos_prints_cached_tenant_logo_instead_of_remote_url(string format, bool salesReturn)
    {
        var directory = Path.Combine(Path.GetTempPath(), "auraly-logo-print-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"), Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw, "Factura POS", 80, "Media carta",
                PosPrinterName: "Factura POS", PosOutputFormat: format,
                OrderPrinterName: "Pedidos"));
            var rendered = new RecordingRenderedPrintJob();
            var printer = new ConfigurablePosReceiptPrinter(
                store, new EscPosReceiptRenderer(), new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(), rendered,
                new ConfigurableOrderDocumentPrinter(store, new HalfLetterDocumentRenderer(), rendered),
                new CreditSaleAcknowledgementRenderer(),
                new PosWorkstationIdentity("POS-1", "Sede", "Bodega", "Cajero", "Empresa",
                    "data:image/png;base64,AA=="));
            var receipt = Receipt();
            await printer.PrintSalesDocumentsAsync([new OnlineSalesReceipt(
                receipt.DocumentId.Value, salesReturn ? "SalesReturn" : receipt.DocumentType, receipt.DocumentNumber,
                receipt.FiscalNumber, receipt.IssuedAt, receipt.CustomerIdentification,
                receipt.Lines.Select(line => new OnlineSalesReceiptLine(
                    line.ProductCode, line.Description, line.Quantity, line.UnitPrice,
                    line.Discount, line.Tax, line.Total)).ToArray(),
                receipt.Payments.Select(payment => new OnlineSalesPayment(
                    payment.MethodCode, payment.Amount, payment.Reference)).ToArray(),
                receipt.UntaxedAmount, receipt.TaxAmount, receipt.PayableAmount,
                receipt.Cufe, receipt.QrPayload, null, "Cliente",
                CompanyLogoSource: "https://example.com/logo.png",
                SalesReturnPrintDetails: salesReturn ? new("FV-original", "Devolución", "Refund") : null)]);

            Assert.Single(rendered.Documents);
            Assert.Contains("data:image/png;base64,AA==", rendered.Documents[0]);
            Assert.DoesNotContain("https://example.com/logo.png", rendered.Documents[0]);
            if (salesReturn) Assert.Contains("FV-original", rendered.Documents[0]);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Removed_tenant_logo_does_not_reuse_enrollment_logo()
    {
        var directory = Path.Combine(Path.GetTempPath(), "auraly-logo-removed-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"), Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw, "Factura POS", 80, "Media carta",
                PosPrinterName: "Factura POS", PosOutputFormat: PrintTemplateFormats.HalfLetter,
                OrderPrinterName: "Pedidos"));
            var rendered = new RecordingRenderedPrintJob();
            var printer = new ConfigurablePosReceiptPrinter(
                store, new EscPosReceiptRenderer(), new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(), rendered,
                new ConfigurableOrderDocumentPrinter(store, new HalfLetterDocumentRenderer(), rendered),
                new CreditSaleAcknowledgementRenderer(),
                new PosWorkstationIdentity("POS-1", "Sede", "Bodega", "Cajero", "Empresa",
                    "data:image/png;base64,AA=="));

            await printer.PrintAsync(Receipt() with { CompanyLogoSource = string.Empty });

            Assert.Single(rendered.Documents);
            Assert.DoesNotContain("data:image/png;base64,AA==", rendered.Documents[0]);
            Assert.Contains("Empresa", rendered.Documents[0]);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Order_ticket_workflow_is_independent_and_batches_selected_sheet_orders()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-order-tickets-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw,
                "Tirilla venta",
                80,
                "Documentos venta",
                PosPrinterName: "Caja POS",
                PosOutputFormat: PrintTemplateFormats.Letter,
                OrderPrinterName: "Pedidos media carta",
                OrderOutputFormat: PrintTemplateFormats.HalfLetter,
                OrderReceiptPaperWidthMillimeters: 58));
            var rendered = new RecordingRenderedPrintJob();
            var documents = new ConfigurableOrderDocumentPrinter(
                store, new HalfLetterDocumentRenderer(), rendered);
            var printer = new ConfigurablePosReceiptPrinter(
                store,
                new EscPosReceiptRenderer(),
                new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(),
                rendered,
                documents,
                new CreditSaleAcknowledgementRenderer());
            var first = Receipt() with
            {
                DocumentType = "Order",
                DocumentNumber = "PED-001",
                FiscalNumber = null,
                Cufe = null,
                QrPayload = null,
                Payments = []
            };
            var second = first with
            {
                PrintJobId = Guid.NewGuid(),
                DocumentId = new DocumentId(Guid.NewGuid()),
                DocumentNumber = "PED-002"
            };

            await printer.PrintOrdersAsync([first, second]);

            var reloaded = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts")).Load();
            Assert.Equal("Caja POS", reloaded.PosPrinterName);
            Assert.Equal("Pedidos media carta", reloaded.OrderPrinterName);
            Assert.Equal(PrintTemplateFormats.HalfLetter, reloaded.OrderOutputFormat);
            Assert.Equal(58, reloaded.OrderReceiptPaperWidthMillimeters);
            Assert.Equal(["Pedidos media carta"], rendered.PrinterNames);
            Assert.Single(rendered.Documents);
            Assert.Contains("PED-001", rendered.Documents[0]);
            Assert.Contains("PED-002", rendered.Documents[0]);
            Assert.DoesNotContain("Medios de pago", rendered.Documents[0]);
            Assert.DoesNotContain("Impuestos por tarifa", rendered.Documents[0]);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Configured_sheet_format_is_sent_to_the_local_printer_without_browser_dialog()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-sheet-printer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw,
                "Microsoft XPS Document Writer",
                80,
                "Microsoft XPS Document Writer",
                OrderPrinterModes.WindowsPrint,
                PosOutputFormat: PrintTemplateFormats.HalfLetter,
                PosPrinterName: "Microsoft XPS Document Writer",
                OrderPrinterName: "Pedidos"));
            var rendered = new RecordingRenderedPrintJob();
            var documents = new ConfigurableOrderDocumentPrinter(
                store, new HalfLetterDocumentRenderer(), rendered);
            var printer = new ConfigurablePosReceiptPrinter(
                store,
                new EscPosReceiptRenderer(),
                new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(),
                rendered,
                documents,
                new CreditSaleAcknowledgementRenderer());

            var receipt = Receipt();
            await printer.PrintAsync(receipt);

            Assert.Single(rendered.PrinterNames);
            Assert.Equal("Microsoft XPS Document Writer", rendered.PrinterNames[0]);
            Assert.Contains(receipt.DocumentNumber, rendered.Documents[0],
                StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static PosEnrollmentPackage EnrollmentPackage(bool allowsNegativeStock) =>
        new(
            Guid.NewGuid(),
            "device-secret",
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Negocio",
            "01",
            "Bodega",
            allowsNegativeStock,
            Guid.NewGuid(),
            "Cajero",
            new PosEnrollmentDocumentSeries(
                Guid.NewGuid(), "SalesInvoice", "VTA", "01", 8, 1, 99_999_999),
            null,
            new PosEnrollmentDocumentSeries(
                Guid.NewGuid(), "SalesReceipt", "CVI", "01", 8, 1, 99_999_999),
            null,
            DateTimeOffset.UtcNow);

    [Fact]
    public void Printer_configuration_is_validated_normalized_and_persisted()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-printer-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "settings.json");
        try
        {
            var store = new PosPrinterConfigurationStore(
                path, Path.Combine(directory, "receipts"));
            var saved = store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw, "  Tirilla  ", 58, "  Carta  ",
                PosPrinterName: "  Caja POS  ", OrderPrinterName: "  Pedidos  ",
                OrderReceiptPaperWidthMillimeters: 80,
                Scale: new PosScaleConfiguration(
                    true, "  COM8  ", 19_200, 7, "Even", "Two", true,
                    "P\\r\\n", 2, 8, true, true, 3_000)));
            var reloaded = new PosPrinterConfigurationStore(
                path, Path.Combine(directory, "receipts")).Load();

            Assert.Equal("Tirilla", saved.ReceiptPrinterName);
            Assert.Equal("Carta", saved.LetterPrinterName);
            Assert.Equal("Caja POS", reloaded.PosPrinterName);
            Assert.Equal("Pedidos", reloaded.OrderPrinterName);
            Assert.Equal(80, reloaded.OrderReceiptPaperWidthMillimeters);
            Assert.Equal(58, reloaded.ReceiptPaperWidthMillimeters);
            Assert.True(reloaded.Scale?.Enabled);
            Assert.Equal("COM8", reloaded.Scale?.PortName);
            Assert.Equal(19_200, reloaded.Scale?.BaudRate);
            Assert.Equal("P\\r\\n", reloaded.Scale?.RequestText);
            Assert.True(reloaded.Scale?.DivideBy1000);
            Assert.Equal(PrintTemplateFormats.Receipt, reloaded.PosOutputFormat);
            Assert.Equal(PrintTemplateFormats.HalfLetter, reloaded.OrderOutputFormat);
            var serialized = File.ReadAllText(path);
            Assert.Contains("\"OrderPrinterName\":\"Pedidos\"", serialized);
            Assert.Contains("\"OrderReceiptPaperWidthMillimeters\":80", serialized);
            Assert.DoesNotContain("\"Orders", serialized);
            Assert.Equal(12, reloaded.TemplateRoutes?.Count);
            Assert.All(
                reloaded.TemplateRoutes!.Where(route =>
                    route.Format == PrintTemplateFormats.Receipt && route.DocumentType != "Order"),
                route => Assert.Equal("Tirilla", route.PrinterName));
            Assert.All(
                reloaded.TemplateRoutes!.Where(route =>
                    route.Format == PrintTemplateFormats.HalfLetter && route.DocumentType != "Order"),
                route => Assert.Equal("Carta", route.PrinterName));
            Assert.All(
                reloaded.TemplateRoutes!.Where(route =>
                    (route.Format is PrintTemplateFormats.HalfLegal or
                        PrintTemplateFormats.Letter) && route.DocumentType != "Order"),
                route => Assert.Equal("Carta", route.PrinterName));
            Assert.Equal("Pedidos", reloaded.PrinterFor("Order", PrintTemplateFormats.HalfLetter));
            Assert.Equal(
                saved with { TemplateRoutes = null },
                reloaded with { TemplateRoutes = null });
            Assert.Equal<PrintTemplateRoute>(
                saved.TemplateRoutes!, reloaded.TemplateRoutes!);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(PrintTemplateFormats.HalfLetter)]
    [InlineData(PrintTemplateFormats.HalfLegal)]
    [InlineData(PrintTemplateFormats.Letter)]
    public void Sheet_output_formats_are_valid_and_keep_the_document_printer(
        string format)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-sheet-format-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));

            var saved = store.Save(PosPrinterConfiguration.Default with
            {
                ReceiptPrinterName = "Tirilla",
                LetterPrinterName = "Documentos",
                PosPrinterName = "Documentos",
                OrderPrinterName = "Documentos",
                PosOutputFormat = format,
                OrderOutputFormat = format
            });

            Assert.Equal(format, saved.PosOutputFormat);
            Assert.Equal(format, saved.OrderOutputFormat);
            Assert.Equal("Documentos", saved.PrinterFor("SalesInvoice", format));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Scale_configuration_rejects_invalid_serial_parameters()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-scale-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));
            var invalid = PosPrinterConfiguration.Default with
            {
                PosPrinterName = "Caja",
                OrderPrinterName = "Pedidos",
                Scale = new PosScaleConfiguration(
                    true, "COM1", 9_600, 8, "Invalid", "One")
            };

            Assert.Throws<ArgumentException>(() => store.Save(invalid));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Peripheral_discovery_returns_the_com_ports_reported_by_windows()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-discovery-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));

            Assert.Equal(
                SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase),
                store.SerialPorts());
            Assert.Equal(
                store.InstalledPrinters()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase),
                store.InstalledPrinters());
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Pos_and_order_invoices_share_the_invoice_printer_while_closure_uses_it_too()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-routing-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw,
                "Tirilla",
                80,
                "Media carta",
                PosPrinterName: "Factura POS",
                OrderPrinterName: "Pedidos"));
            var raw = new RecordingRawPrintJob();
            var rendered = new RecordingRenderedPrintJob();
            var documents = new ConfigurableOrderDocumentPrinter(
                store, new HalfLetterDocumentRenderer(), rendered);
            var receiptPrinter = new ConfigurablePosReceiptPrinter(
                store,
                new EscPosReceiptRenderer(),
                new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(),
                rendered,
                documents,
                new CreditSaleAcknowledgementRenderer());
            var receipt = Receipt();

            await receiptPrinter.PrintAsync(receipt);
            await receiptPrinter.PrintSalesDocumentsAsync([new OnlineSalesReceipt(
                receipt.DocumentId.Value,
                receipt.DocumentType,
                receipt.DocumentNumber,
                receipt.FiscalNumber,
                receipt.IssuedAt,
                receipt.CustomerIdentification,
                receipt.Lines.Select(line => new OnlineSalesReceiptLine(
                    line.ProductCode, line.Description, line.Quantity,
                    line.UnitPrice, line.Discount, line.Tax, line.Total)).ToArray(),
                receipt.Payments.Select(payment => new OnlineSalesPayment(
                    payment.MethodCode, payment.Amount, payment.Reference)).ToArray(),
                receipt.UntaxedAmount,
                receipt.TaxAmount,
                receipt.PayableAmount,
                receipt.Cufe,
                receipt.QrPayload,
                null,
                "Cliente")]);
            var now = DateTimeOffset.UtcNow;
            await new PosWorkSessionClosurePrinter(store, rendered).PrintAsync(
                new WorkSessionClosureView(
                    Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Negocio",
                    Guid.NewGuid(), "Bodega", Guid.NewGuid(), "Cajero", null,
                    now.AddHours(-8), now, 10m, 0, 0, 10m, 10m, 10m, 0, null,
                    [new WorkSessionPaymentTotal("Cash", 10m, 0, 0, 10m, 10m, 0)]),
                CancellationToken.None);

            Assert.Empty(raw.PrinterNames);
            Assert.Equal(
                new[] { "Factura POS", "Factura POS", "Factura POS" },
                rendered.PrinterNames);
            Assert.Contains("class=\"tax-table\"", rendered.Documents[0]);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Closure_recovery_reuses_the_one_durable_result_for_the_work_session()
    {
        var path = Path.Combine(
            Path.GetTempPath(), "auraly-closure-recovery-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var connectionString = "Data Source=" + path;
            var store = new PosOfflineWorkSessionClosureStore(connectionString, TimeProvider.System);
            await store.InitializeAsync();
            var workSessionId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var charges = new[] {
                new WorkSessionInvoiceCharge(Guid.NewGuid(), "FV-DOM", Guid.NewGuid(), Guid.NewGuid(),
                    "DOM", "Domicilio", "Proveedor", 5m, 5m, 0m, 0m, [new(1, "Cash", 5m)]),
                new WorkSessionInvoiceCharge(Guid.NewGuid(), "FV-AGOT", Guid.NewGuid(), Guid.NewGuid(),
                    "AGOT", "Agotados", "Proveedor", 7m, 0m, 7m, 0m, []) };
            PosQueuedWorkSessionClosure queued(Guid operationId, decimal counted) => new(
                operationId,
                new WorkSessionClosureView(
                    operationId, workSessionId, Guid.NewGuid(), "Negocio",
                    Guid.NewGuid(), "Bodega", userId, "Cajero", Guid.NewGuid(),
                    now.AddHours(-8), now, 10m, 0, 0, 10m, 10m, counted,
                    counted - 10m, null,
                    [new WorkSessionPaymentTotal("Cash", 10m, 0, 0, 10m, counted, counted - 10m)],
                    InvoiceCharges: charges),
                new DeviceCloseWorkSessionRequest(
                    userId, workSessionId, counted, null, userId,
                    [new WorkSessionPaymentCount("Cash", counted)]));

            var firstOperation = Guid.NewGuid();
            var first = await store.QueueAsync(queued(firstOperation, 10m));
            var recovered = await store.QueueAsync(queued(Guid.NewGuid(), 99m));

            Assert.Equal(firstOperation, first.WorkSessionClosureId);
            Assert.Equal(firstOperation, recovered.WorkSessionClosureId);
            Assert.Equal(10m, recovered.CountedCash);
            Assert.Equal(2, recovered.InvoiceCharges!.Count);
            Assert.Equal(5m, recovered.InvoiceCharges.Sum(charge => charge.InvoicedAmount));
            Assert.Equal(7m, recovered.InvoiceCharges.Sum(charge => charge.ExpenseAmount));
            // Restarting the store reads the same frozen amounts from the unified outbox.
            var restarted = new PosOfflineWorkSessionClosureStore(connectionString, TimeProvider.System);
            var claimed = (await restarted.ClaimAsync())!.Value;
            Assert.Equal(firstOperation, claimed.OperationId);
            Assert.Equal(10m, claimed.Value.Request.CountedCash);
            Assert.Equal(2, claimed.Value.Closure.InvoiceCharges!.Count);
            Assert.Equal(5m, claimed.Value.Closure.InvoiceCharges.SelectMany(charge => charge.Payments).Sum(payment => payment.Amount));
            await restarted.MarkUploadedAsync(firstOperation);
            Assert.Null(await restarted.ClaimAsync());
            Assert.Equal(0, (await restarted.ReadStatusAsync()).PendingCount);
            await using var database = new SqliteConnection(connectionString);
            await database.OpenAsync();
            await using var count = database.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM PosWorkSessionClosures;";
            Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Corrupted_printer_settings_fail_visibly_instead_of_using_defaults()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-printer-corrupt-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "settings.json");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(path, "{not-json");
            var store = new PosPrinterConfigurationStore(
                path, Path.Combine(directory, "receipts"));

            var exception = Assert.Throws<InvalidDataException>(() => store.Load());

            Assert.Contains("está dañada", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Authoritative_printer_view_rejects_missing_printers_and_enumerates_once()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-printer-readiness-" + Guid.NewGuid().ToString("N"));
        try
        {
            var enumerations = 0;
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"),
                installedPrinterProvider: () =>
                {
                    enumerations++;
                    return ["Factura instalada", "Pedidos instalada"];
                });
            var requested = PosPrinterConfiguration.Default with
            {
                PosPrinterName = "Impresora desaparecida",
                OrderPrinterName = "Pedidos instalada"
            };

            var exception = Assert.Throws<ArgumentException>(() =>
                store.SaveView(requested));

            Assert.Contains("no está instalada", exception.Message, StringComparison.Ordinal);
            Assert.Equal(1, enumerations);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Saved_printer_configuration_is_ready_after_restart_and_preserves_system_identity()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-printer-restart-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "settings.json");
        Func<IReadOnlyList<string>> printers = () =>
            ["Factura instalada", "Pedidos instalada"];
        try
        {
            var store = new PosPrinterConfigurationStore(
                path, Path.Combine(directory, "receipts"),
                installedPrinterProvider: printers);
            var saved = store.SaveView(PosPrinterConfiguration.Default with
            {
                PosPrinterName = "factura instalada",
                OrderPrinterName = "pedidos instalada"
            });
            var restarted = new PosPrinterConfigurationStore(
                path, Path.Combine(directory, "receipts"),
                installedPrinterProvider: printers).GetView();

            Assert.True(saved.PrintingReady);
            Assert.True(restarted.PrintingReady);
            Assert.Empty(restarted.ValidationErrors);
            Assert.Equal("Factura instalada", restarted.Configuration.PosPrinterName);
            Assert.Equal("Pedidos instalada", restarted.Configuration.OrderPrinterName);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Optional_scale_port_failure_does_not_block_valid_printer_configuration()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-printer-discovery-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "settings.json");
        try
        {
            var store = new PosPrinterConfigurationStore(
                path,
                Path.Combine(directory, "receipts"),
                installedPrinterProvider: () => ["Factura", "Pedidos"],
                serialPortProvider: () => throw new System.ComponentModel.Win32Exception());

            var saved = store.SaveView(PosPrinterConfiguration.Default with
            {
                PosPrinterName = "Factura",
                OrderPrinterName = "Pedidos"
            });
            var view = store.GetView();

            Assert.True(saved.PrintingReady);
            Assert.True(view.PrintingReady);
            Assert.Contains(view.PeripheralWarnings, warning =>
                warning.Contains("puertos", StringComparison.Ordinal));
            Assert.True(File.Exists(path));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Legacy_printer_settings_are_upgraded_to_workflow_printers_when_loaded()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-printer-legacy-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "settings.json");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(path, """
                {
                  "ReceiptMode":"WindowsRaw",
                  "ReceiptPrinterName":"Tirilla anterior",
                  "ReceiptPaperWidthMillimeters":80,
                  "LetterPrinterName":"Documentos anteriores",
                  "OrderMode":"WindowsPrint",
                  "PosOutputFormat":"Receipt",
                  "OrderOutputFormat":"HalfLetter",
                  "TemplateRoutes":null
                }
                """);

            var loaded = new PosPrinterConfigurationStore(
                path, Path.Combine(directory, "receipts")).Load();

            Assert.Equal("Tirilla anterior", loaded.PosPrinterName);
            Assert.Equal("Documentos anteriores", loaded.OrderPrinterName);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Order_printer_renders_every_document_in_a_batch_larger_than_the_visible_page()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-order-batch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw,
                "Tirilla",
                80,
                "Pedidos",
                PosPrinterName: "Tirilla",
                OrderPrinterName: "Pedidos",
                OrderOutputFormat: PrintTemplateFormats.HalfLetter));
            var rendered = new RecordingRenderedPrintJob();
            var printer = new ConfigurableOrderDocumentPrinter(
                store, new HalfLetterDocumentRenderer(), rendered);
            var receipts = Enumerable.Range(1, 50).Select(index =>
                new OnlineSalesReceipt(
                    Guid.NewGuid(),
                    index % 2 == 0
                        ? PosSaleDocumentTypes.Invoice
                        : PosSaleDocumentTypes.Receipt,
                    $"PED-{index:000}",
                    index % 2 == 0 ? $"FE-{index:000}" : null,
                    DateTimeOffset.UtcNow,
                    $"900000{index:000}",
                    [new OnlineSalesReceiptLine(
                        "P-1", "Producto", 1, 10m, 0, 0, 10m)],
                    [new OnlineSalesPayment(
                        "Cash", 10m, null, null, null, null, null)],
                    10m,
                    0,
                    10m,
                    null,
                    null,
                    null,
                    $"Cliente {index}"))
                .ToArray();

            await printer.PrintAsync(
                receipts,
                "Pedidos",
                PrintTemplateFormats.HalfLetter,
                CancellationToken.None);

            Assert.Single(rendered.Documents);
            Assert.Equal(50, CountOccurrences(
                rendered.Documents[0], "<section class=\"sheet"));
            Assert.Contains("PED-001", rendered.Documents[0], StringComparison.Ordinal);
            Assert.Contains("PED-050", rendered.Documents[0], StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Closure_cash_movements_and_portfolio_payments_use_invoice_print_routes()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-fixed-receipts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw,
                "Legacy receipt printer",
                58,
                "Letter printer",
                PosOutputFormat: PrintTemplateFormats.HalfLetter,
                PosPrinterName: "Microsoft XPS Document Writer",
                OrderPrinterName: "Orders printer"));
            var raw = new RecordingRawPrintJob();
            var rendered = new RecordingRenderedPrintJob();
            var workstation = new PosWorkstationIdentity(
                "POS-1", "Sede", "Bodega", "Cajero", "Empresa", null);
            var now = DateTimeOffset.UtcNow;

            await new PosCashMovementTicketPrinter(
                store, rendered, workstation).PrintAsync(
                new PosCashMovementTicket(
                    Guid.NewGuid(), "In", "Base", 10m, now, null, null, "Cajero"),
                PrintTemplateFormats.Receipt,
                CancellationToken.None);
            await new PosPortfolioPaymentTicketPrinter(
                store, rendered, new PortfolioPaymentReceiptRenderer(), workstation with
                { CompanyNit = "900123456", CompanyVerificationDigit = "7" }).PrintAsync(
                new PortfolioPaymentReceipt(
                    Guid.NewGuid(), "Payable", "PGP-1", now,
                    "Nombre del navegador", null, null, null, null,
                    "Sede", null, null, "Proveedor", "NIT 800", "Cajero", 10m,
                    [new("FC-1", 10m)], [new("Efectivo", 10m, null)], "Processed"),
                null,
                CancellationToken.None);
            await new PosWorkSessionClosurePrinter(
                store, rendered, workstation).PrintAsync(
                new WorkSessionClosureView(
                    Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Sede",
                    Guid.NewGuid(), "Bodega", Guid.NewGuid(), "Cajero", null,
                    now.AddHours(-8), now, 10m, 0, 0, 10m, 10m, 10m, 0, null,
                    [new WorkSessionPaymentTotal("Cash", 10m, 0, 0, 10m, 10m, 0)]),
                CancellationToken.None);

            Assert.Equal(
                new[] { "Legacy receipt printer", "Letter printer", "Microsoft XPS Document Writer" },
                rendered.PrinterNames);
            Assert.Equal(new int?[] { 58, null, 58 }, rendered.PaperWidths);
            Assert.Contains("@page{size:215.9mm 139.7mm", rendered.Documents[1]);
            Assert.Contains("NIT 900123456-7", rendered.Documents[1]);
            Assert.Contains("Firma de recibido", rendered.Documents[1]);
            Assert.Contains("Abono aplicado", rendered.Documents[1]);
            Assert.DoesNotContain("Nombre del navegador", rendered.Documents[1]);
            Assert.Empty(raw.PrinterNames);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Portfolio_payment_uses_the_invoice_printer_for_each_requested_format()
    {
        var directory = Path.Combine(Path.GetTempPath(), "auraly-portfolio-formats-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"), Path.Combine(directory, "receipts"));
            var formats = new[] { PrintTemplateFormats.Receipt, PrintTemplateFormats.HalfLetter,
                PrintTemplateFormats.HalfLegal, PrintTemplateFormats.Letter };
            store.Save(new PosPrinterConfiguration(PosPrinterModes.WindowsRaw, "Tirilla", 80,
                "Carta", TemplateRoutes: formats.Select(format =>
                    new PrintTemplateRoute("SalesInvoice", format, $"Facturas-{format}")).ToArray(),
                PosOutputFormat: PrintTemplateFormats.Receipt, PosPrinterName: "Facturas-Receipt",
                OrderPrinterName: "Carta"));
            var rendered = new RecordingRenderedPrintJob();
            var printer = new PosPortfolioPaymentTicketPrinter(store, rendered,
                new PortfolioPaymentReceiptRenderer(),
                new PosWorkstationIdentity("POS", "Sede", "Bodega", "Cajero", "Empresa", null));
            var receipt = new PortfolioPaymentReceipt(Guid.NewGuid(), "Receivable", "ABO-1",
                DateTimeOffset.UtcNow, "Empresa", null, null, null, null, "Sede", null, null,
                "Cliente", "1001", "Cajero", 10m, [new("FV-1", 10m)], [new("Efectivo", 10m, null)]);

            foreach (var format in formats)
                await printer.PrintAsync(receipt, format, CancellationToken.None);

            Assert.Equal(formats.Select(format => $"Facturas-{format}"), rendered.PrinterNames);
            Assert.Equal(new int?[] { 80, null, null, null }, rendered.PaperWidths);
            Assert.Contains("@page{size:80mm auto", rendered.Documents[0]);
            Assert.Contains("@page{size:215.9mm 139.7mm", rendered.Documents[1]);
            Assert.Contains("@page{size:215.9mm 165.1mm", rendered.Documents[2]);
            Assert.Contains("@page{size:Letter portrait", rendered.Documents[3]);
            Assert.All(rendered.Documents, html => Assert.Contains("Aplicaci&#243;n sin confirmar", html));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Cash_movement_is_durable_and_idempotent_before_server_sync()
    {
        var path = Path.Combine(
            Path.GetTempPath(), "auraly-cash-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var businessId = Guid.NewGuid();
            var reasonId = Guid.NewGuid();
            var documentId = Guid.NewGuid();
            var workSessionId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var connectionString = "Data Source=" + path;
            var store = new PosCashMovementStore(connectionString, TimeProvider.System);
            await store.InitializeAsync();
            await store.ReplaceReasonsAsync(
                businessId,
                [new CashMovementReasonView(
                    reasonId, businessId, "BASE", "Base de caja", "In",
                    null, "429595", "Otros ingresos",
                    true, true, true)]);
            var request = new QueueLocalCashMovementRequest(
                documentId, reasonId, 50_000m, DateTimeOffset.UtcNow,
                "APERTURA-1", "Base inicial", Guid.NewGuid());

            await Assert.ThrowsAsync<ArgumentException>(() => store.QueueAsync(
                businessId, workSessionId, userId, request with { CostCenterId = null }));
            var first = await store.QueueAsync(
                businessId, workSessionId, userId, request);
            var replay = await store.QueueAsync(
                businessId, workSessionId, userId, request);
            var reopened = new PosCashMovementStore(connectionString, TimeProvider.System);
            await reopened.ReplaceReasonsAsync(businessId, []);
            var details = await reopened.ReadWorkSessionDetailsAsync(workSessionId, "Cajero");
            Assert.Equal(CashMovementDirections.In, Assert.Single(details).Direction);
            var pending = await reopened.ClaimAsync();

            Assert.False(first.IdempotentReplay);
            Assert.True(replay.IdempotentReplay);
            Assert.NotNull(pending);
            Assert.Equal(documentId, pending.Value.DocumentId);
            await using var database = new SqliteConnection(connectionString);
            await database.OpenAsync();
            await using var schema = database.CreateCommand();
            schema.CommandText = """
                SELECT COUNT(*) FROM sqlite_master
                WHERE type='table' AND name IN(
                  'PosCashMovementOutbox','PosWorkSessionClosureOutbox');
                """;
            Assert.Equal(0L, (long)(await schema.ExecuteScalarAsync())!);
            await using var unified = database.CreateCommand();
            unified.CommandText = """
                SELECT COUNT(*) FROM Outbox
                WHERE Type='cash.movement.confirmed' AND DocumentId=$document;
                """;
            unified.Parameters.AddWithValue("$document", documentId.ToString("D"));
            Assert.Equal(1L, (long)(await unified.ExecuteScalarAsync())!);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static PosReceipt Receipt() => new(
        Guid.NewGuid(),
        new DocumentId(Guid.NewGuid()),
        "CVI01-1",
        null,
        DateTimeOffset.UtcNow,
        "222222222222",
        [new PosReceiptLine("P-1", "Producto", 1, 10m, 0, 0, 10m)],
        [new OfflineSalePayment("Cash", 10m)],
        10m,
        0,
        10m,
        null,
        null,
        80,
        PosSaleDocumentTypes.Receipt);

    [Fact]
    public async Task Credit_sale_prints_invoice_then_acknowledgement_as_two_independent_jobs()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-credit-print-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw,
                "Factura",
                80,
                "Factura",
                PosPrinterName: "Impresora facturas",
                PosOutputFormat: PrintTemplateFormats.Receipt,
                OrderPrinterName: "Impresora pedidos"));
            var rendered = new RecordingRenderedPrintJob();
            var documents = new ConfigurableOrderDocumentPrinter(
                store, new HalfLetterDocumentRenderer(), rendered);
            var printer = new ConfigurablePosReceiptPrinter(
                store,
                new EscPosReceiptRenderer(),
                new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(),
                rendered,
                documents,
                new CreditSaleAcknowledgementRenderer());
            var receipt = Receipt() with
            {
                CreditAcknowledgement =
                    CreditSaleAcknowledgementRendererTests.Acknowledgement()
            };

            await printer.PrintAsync(receipt);

            Assert.Equal(2, rendered.Documents.Count);
            Assert.DoesNotContain("credit-sale-acknowledgement", rendered.Documents[0]);
            Assert.Contains("credit-sale-acknowledgement", rendered.Documents[1]);
            Assert.Equal(
                ["Impresora facturas", "Impresora facturas"],
                rendered.PrinterNames);
            Assert.Equal([80, 80], rendered.PaperWidths);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(PrintTemplateFormats.HalfLetter)]
    [InlineData(PrintTemplateFormats.HalfLegal)]
    [InlineData(PrintTemplateFormats.Letter)]
    public async Task Credit_sale_sheet_formats_print_invoice_then_acknowledgement_on_same_printer(
        string outputFormat)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "auraly-credit-sheet-print-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory, "settings.json"),
                Path.Combine(directory, "receipts"));
            store.Save(new PosPrinterConfiguration(
                PosPrinterModes.WindowsRaw,
                "Factura",
                80,
                "Factura",
                PosPrinterName: "Impresora documentos",
                PosOutputFormat: outputFormat,
                OrderPrinterName: "Impresora pedidos"));
            var rendered = new RecordingRenderedPrintJob();
            var printer = new ConfigurablePosReceiptPrinter(
                store,
                new EscPosReceiptRenderer(),
                new HtmlReceiptPreviewRenderer(),
                new NoopPreviewLauncher(),
                rendered,
                new ConfigurableOrderDocumentPrinter(
                    store, new HalfLetterDocumentRenderer(), rendered),
                new CreditSaleAcknowledgementRenderer());

            await printer.PrintAsync(Receipt() with
            {
                CreditAcknowledgement =
                    CreditSaleAcknowledgementRendererTests.Acknowledgement()
            });

            Assert.Equal(2, rendered.Documents.Count);
            Assert.DoesNotContain("credit-sale-acknowledgement", rendered.Documents[0]);
            Assert.Contains("credit-sale-acknowledgement", rendered.Documents[1]);
            Assert.Equal(
                ["Impresora documentos", "Impresora documentos"],
                rendered.PrinterNames);
            Assert.Equal([null, null], rendered.PaperWidths);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var offset = 0;
        while ((offset = source.IndexOf(value, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += value.Length;
        }
        return count;
    }

    private sealed class RecordingRawPrintJob : IWindowsRawPrintJob
    {
        public List<string> PrinterNames { get; } = [];
        public List<byte[]> Jobs { get; } = [];

        public void Print(string printerName, string documentName, byte[] bytes)
        {
            PrinterNames.Add(printerName);
            Jobs.Add(bytes);
        }
    }

    private sealed class RestaurantPrintHandler(RestaurantCommandCardView card)
        : HttpMessageHandler
    {
        private int claims;
        private int acknowledgements;
        public int AcknowledgementCount => Volatile.Read(ref acknowledgements);
        public TaskCompletionSource Acknowledged { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondClaim { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("secret", request.Headers.GetValues(
                "X-Auraly-Device-Secret").Single());
            if (request.RequestUri!.AbsolutePath.EndsWith("/claim",
                StringComparison.Ordinal))
            {
                var number = Interlocked.Increment(ref claims);
                if (number == 2) SecondClaim.TrySetResult();
                var jobs = number == 1
                    ? new[] { new { cardId = card.CardId, leaseToken = Guid.NewGuid(),
                        profileKey = "COCINA", isCopy = false, card } }
                    : [];
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(jobs) });
            }
            Assert.EndsWith("/ack", request.RequestUri.AbsolutePath);
            Interlocked.Increment(ref acknowledgements);
            Acknowledged.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }

    private sealed class RecordingRenderedPrintJob : IWindowsRenderedPrintJob
    {
        public List<string> PrinterNames { get; } = [];
        public List<string> Documents { get; } = [];
        public List<int?> PaperWidths { get; } = [];

        public Task PrintAsync(
            string printerName,
            string documentName,
            string html,
            string outputDirectory,
            int? paperWidthMillimeters,
            CancellationToken cancellationToken)
        {
            PrinterNames.Add(printerName);
            Documents.Add(html);
            PaperWidths.Add(paperWidthMillimeters);
            return Task.CompletedTask;
        }
    }

    private sealed class NoopPreviewLauncher : IReceiptPreviewLauncher
    {
        public Task OpenAsync(
            string absolutePath,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
