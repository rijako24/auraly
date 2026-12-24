using Auraly.Pos.Printing;
using System.Text;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Sales;
using Auraly.Commerce.Taxation.Contracts;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Playwright;

namespace Auraly.Foundation.Tests;

public sealed class EscPosReceiptRendererTests
{
    [Theory]
    [InlineData("Receipt", "SalesInvoice", "restaurant-sales-invoice")]
    [InlineData("Receipt", "SalesReceipt", "restaurant-sales-receipt")]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter, "SalesInvoice", "restaurant-sales-invoice")]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal, "SalesInvoice", "restaurant-sales-invoice")]
    [InlineData(HalfLetterDocumentRenderer.Letter, "SalesInvoice", "restaurant-sales-invoice")]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter, "SalesReceipt", "restaurant-sales-receipt")]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal, "SalesReceipt", "restaurant-sales-receipt")]
    [InlineData(HalfLetterDocumentRenderer.Letter, "SalesReceipt", "restaurant-sales-receipt")]
    public void Restaurant_and_direct_sale_templates_have_distinct_identity_without_changing_fiscal_total(
        string format, string documentType, string restaurantCode)
    {
        var direct = OnlineReceipt() with { DocumentType = documentType };
        var restaurant = direct with { IsRestaurantSale = true };
        var directHtml = format == "Receipt"
            ? new SalesReceiptHtmlRenderer().Render(direct)
            : new HalfLetterDocumentRenderer().Render([direct], format);
        var restaurantHtml = format == "Receipt"
            ? new SalesReceiptHtmlRenderer().Render(restaurant)
            : new HalfLetterDocumentRenderer().Render([restaurant], format);

        Assert.Contains($"data-auraly-report=\"{restaurantCode}\"", restaurantHtml);
        Assert.Contains($"data-auraly-report=\"{documentType switch { "SalesInvoice" => "sales-invoice", _ => "sales-receipt" }}\"", directHtml);
        Assert.Equal(direct.PayableAmount, restaurant.PayableAmount);
    }

    [Theory]
    [InlineData("Receipt", "SalesInvoice")]
    [InlineData("Receipt", "SalesReceipt")]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter, "SalesInvoice")]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal, "SalesReceipt")]
    [InlineData(HalfLetterDocumentRenderer.Letter, "SalesInvoice")]
    public void Restaurant_print_discriminates_actual_tip_without_changing_fiscal_sale(
        string format, string documentType)
    {
        var receipt = OnlineReceipt() with {
            DocumentType = documentType, IsRestaurantSale = true,
            RestaurantTipAmount = 2_000m
        };
        var direct = receipt with { IsRestaurantSale = false };
        var html = format == "Receipt"
            ? new SalesReceiptHtmlRenderer().Render(receipt)
            : new HalfLetterDocumentRenderer().Render([receipt], format);
        var directHtml = format == "Receipt"
            ? new SalesReceiptHtmlRenderer().Render(direct)
            : new HalfLetterDocumentRenderer().Render([direct], format);

        Assert.Contains("Subtotal consumo", html);
        Assert.Contains("Propina voluntaria", html);
        Assert.Contains("Total recibido", html);
        Assert.DoesNotContain("Propina voluntaria", directHtml);
        Assert.Equal(receipt.PayableAmount, direct.PayableAmount);
    }

    [Fact]
    public void Browser_portfolio_receipt_renders_the_cached_company_logo()
    {
        var receipt = new PortfolioPaymentReceipt(
            Guid.NewGuid(), "Receivable", "RC-1", DateTimeOffset.UtcNow,
            "Empresa", null, "900123456", "7", "blob:https://app.auraly.test/logo-local",
            "Sede", null, null, "Cliente", "123", "Cajero", 1_000m,
            [new PortfolioPaymentReceiptAllocation("FV-1", 1_000m)],
            [new PortfolioPaymentReceiptTender("Efectivo", 1_000m, null)]);
        var html = new PortfolioPaymentReceiptRenderer().Render(receipt, 80);
        Assert.Contains("src=\"blob:https://app.auraly.test/logo-local\"", html);
    }

    [Fact]
    public void Rendered_thermal_receipts_use_only_one_feed_line_before_cut()
    {
        Assert.Equal(
            new byte[] { 0x1B, 0x64, 0x01, 0x1D, 0x56, 0x41, 0x03 },
            EscPosThermalCommands.MinimumFeedAndPartialCut.ToArray());
    }

    [Theory]
    [InlineData(58)]
    [InlineData(80)]
    public void Receipt_contains_company_fiscal_numbers_cufe_exact_qr_and_cut_command(int width)
    {
        var qr = """
            NumFac: FV100
            FecFac: 2026-07-28
            CUFE: abc123
            https://dian.example?documentkey=abc123
            """;
        var receipt = new PosReceipt(
            Guid.NewGuid(),
            new DocumentId(Guid.NewGuid()),
            "FV100",
            "VTA03-00000100",
            new DateTimeOffset(2026, 7, 28, 14, 30, 0, TimeSpan.FromHours(-5)),
            "222222222",
            [new PosReceiptLine("P-001", "Café molido", 2m, 10_000m, 500m, 3_705m, 23_205m, "01", 19m)],
            [new OfflineSalePayment("Cash", 10_000m), new OfflineSalePayment("Transfer", 13_205m)],
            19_500m,
            3_705m,
            23_205m,
            "abc123",
            qr,
            width,
            CompanyName: "Comercializadora Uno",
            BusinessName: "Sede principal",
            WarehouseName: "Bodega de venta");

        var bytes = new EscPosReceiptRenderer().Render(receipt);
        var printable = Encoding.UTF8.GetString(bytes);

        Assert.Contains("FV100", printable);
        Assert.Contains("Comercializadora Uno", printable);
        Assert.Contains("Sede: Sede principal - Bodega", printable);
        Assert.True(ContainsSequence(bytes, [0x1D, 0x21, 0x10]));
        Assert.Contains("VTA03-00000100", printable);
        Assert.Contains("CUFE: abc123", printable);
        Assert.Contains(qr, printable);
        Assert.Contains("$ 23.205", printable);
        Assert.Contains("Impuestos por tarifa", printable);
        Assert.Contains("IVA 19%", printable);
        Assert.Contains("Medios de pago", printable);
        Assert.Contains("Efectivo", printable);
        Assert.Contains("Transferencia", printable);
        Assert.Contains("Factura emitida por Auraly", printable);
        Assert.Equal(new byte[] { 0x1B, 0x40, 0x1B, 0x61, 0x01 }, bytes.Take(5).ToArray());
        Assert.Contains("\u001bE\u0001Total", printable);
        Assert.Contains("www.auralyapp.co", printable);
        var expectedTail = Encoding.ASCII.GetBytes("www.auralyapp.co\n")
            .Concat(EscPosThermalCommands.MinimumFeedAndPartialCut.ToArray())
            .ToArray();
        Assert.Equal(expectedTail, bytes.TakeLast(expectedTail.Length).ToArray());
    }

    [Fact]
    public void Unsupported_paper_width_is_rejected()
    {
        var receipt = new PosReceipt(
            Guid.NewGuid(),
            new DocumentId(Guid.NewGuid()),
            "FV100",
            "VTA03-00000100",
            DateTimeOffset.UtcNow,
            "222222222",
            [],
            [],
            0m,
            0m,
            0m,
            "cufe",
            "qr",
            76);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => new EscPosReceiptRenderer().Render(receipt));
    }

    [Fact]
    public async Task File_printer_writes_the_exact_ESC_POS_receipt_atomically()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "auraly-receipt-" + Guid.NewGuid().ToString("N"));
        var receipt = new PosReceipt(
            Guid.NewGuid(),
            new DocumentId(Guid.NewGuid()),
            "VTA03-00000042",
            "FV42",
            DateTimeOffset.UtcNow,
            "222222222",
            [new PosReceiptLine("P-001", "Producto", 1m, 12_500m, 0m, 0m, 12_500m)],
            [new OfflineSalePayment("Cash", 12_500m)],
            12_500m,
            0m,
            12_500m,
            "cufe",
            "qr",
            80);
        var renderer = new EscPosReceiptRenderer();

        try
        {
            await new FileReceiptPrinter(directory, renderer).PrintAsync(receipt);

            var path = Path.Combine(directory, $"{receipt.PrintJobId:N}.escpos");
            Assert.True(File.Exists(path));
            Assert.Equal(renderer.Render(receipt), await File.ReadAllBytesAsync(path));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Html_preview_contains_printable_receipt_qr_and_fiscal_snapshot()
    {
        var receipt = Receipt();

        var html = new HtmlReceiptPreviewRenderer().Render(receipt);
        var esc = Encoding.UTF8.GetString(new EscPosReceiptRenderer().Render(receipt));

        Assert.Contains("<title>Comercializadora Uno VTA01-00000042</title>", html);
        Assert.Contains("data-auraly-report=\"sales-invoice\"", html);
        Assert.Contains("data-auraly-report-version=\"2\"", html);
        Assert.Contains("font: 12px/1.35", html);
        Assert.Contains("font-size: 12px", html);
        Assert.Contains("Comercializadora Uno", html);
        Assert.Contains("data:image/png;base64,AA==", html);
        Assert.Contains("@page { size: 80mm auto;", html);
        Assert.Contains("window.print()", html);
        Assert.Contains("Producto &amp; prueba", html);
        Assert.DoesNotContain("P-001", html);
        Assert.Contains("CUFE", html);
        Assert.Contains("abc123", html);
        Assert.Contains("<svg", html);
        Assert.Contains($".qr {{ width: {PosReceiptPrintGeometry.QrWidthMillimeters}mm;", html);
        Assert.Contains("Efectivo", html);
        Assert.Contains("N.º de ticket: <strong>FE42</strong>", html);
        Assert.Contains("Impuestos por tarifa", html);
        Assert.Contains("class=\"rule summary\"", html);
        Assert.Contains("IVA 19%", html);
        Assert.Contains("Medios de pago", html);
        Assert.Contains("Efectivo recibido", html);
        Assert.Contains("20.000", html);
        Assert.Contains("Cambio", html);
        Assert.Contains("5.125", html);
        Assert.Contains("Efectivo recibido", esc);
        Assert.Contains("$ 20.000", esc);
        Assert.Contains("Cambio", esc);
        Assert.Contains("$ 5.125", esc);
        Assert.Contains("Factura emitida por Auraly", html);
        Assert.Contains("www.auralyapp.co", html);
        Assert.DoesNotContain("body { text-transform: uppercase", html);
        Assert.Contains("text-align: center", html);
    }

    [Theory]
    [InlineData("catalogo-vpfe.dian.gov.co", true)]
    [InlineData("catalogo-vpfe-hab.dian.gov.co", true)]
    [InlineData("example.org", false)]
    public void Native_and_browser_receipts_share_one_qr_with_all_fiscal_fields(string host, bool official)
    {
        const string cufe = "abc123";
        const string fiscalFields = "NumFac: FE42\nValTolFac: 14875.00\nCUFE: abc123";
        var link = $"https://{host}/document/searchqr?documentkey={cufe}";
        var canonicalPayload = $"{fiscalFields}\n{link}";
        var receipt = Receipt() with { Cufe = cufe, QrPayload = canonicalPayload };
        var thermal = new HtmlReceiptPreviewRenderer().Render(receipt);
        var browser = new SalesReceiptHtmlRenderer().RenderBatch([receipt.ToPrintDocument()]);
        var expectedPayload = official ? $"{link}#{Uri.EscapeDataString(fiscalFields)}" : canonicalPayload;

        var svg = QrSvg(expectedPayload, official ? QRCoder.QRCodeGenerator.ECCLevel.M :
            QRCoder.QRCodeGenerator.ECCLevel.Q);
        Assert.Contains(svg, thermal);
        Assert.Contains(svg, browser);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(thermal, "<div class=\"qr\">"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(browser, "<div class=\"qr\">"));
        Assert.Equal(canonicalPayload, receipt.QrPayload);

        static string QrSvg(string payload, QRCoder.QRCodeGenerator.ECCLevel level = QRCoder.QRCodeGenerator.ECCLevel.Q)
        {
            using var data = QRCoder.QRCodeGenerator.GenerateQrCode(payload, level);
            using var qr = new QRCoder.SvgQRCode(data);
            return qr.GetGraphic(4, "#061f22", "#ffffff", drawQuietZones: true,
                sizingMode: QRCoder.SvgQRCode.SizingMode.ViewBoxAttribute);
        }
    }

    [Theory]
    [InlineData(105, 158.74, 1.9, 3)]
    [InlineData(73, 158.74, 1.9, 4)]
    public void Thermal_qr_uses_the_integer_module_size_nearest_to_the_web_width(
        int modules,
        double cssWidth,
        double captureScale,
        int expectedPixelsPerModule)
    {
        Assert.Equal(
            expectedPixelsPerModule,
            PosReceiptPrintGeometry.NearestThermalPixelsPerModule(
                modules, cssWidth, captureScale));
    }

    [Fact]
    public async Task Html_preview_printer_writes_atomically_and_opens_the_exact_file()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "auraly-preview-" + Guid.NewGuid().ToString("N"));
        var launcher = new RecordingReceiptPreviewLauncher();
        var receipt = Receipt();

        try
        {
            await new HtmlReceiptPreviewPrinter(
                directory,
                new HtmlReceiptPreviewRenderer(),
                launcher).PrintAsync(receipt);

            var expected = Path.GetFullPath(
                Path.Combine(directory, $"{receipt.PrintJobId:N}.html"));
            Assert.Equal(expected, launcher.OpenedPath);
            Assert.True(File.Exists(expected));
            Assert.NotNull(receipt.Cufe);
            Assert.Contains(receipt.Cufe, await File.ReadAllTextAsync(expected));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Commercial_receipt_omits_all_fiscal_artifacts()
    {
        var receipt = new PosReceipt(
            Guid.NewGuid(),
            new DocumentId(Guid.NewGuid()),
            "CVI03-00000042",
            null,
            new DateTimeOffset(2026, 8, 10, 14, 30, 0, TimeSpan.FromHours(-5)),
            "222222222",
            [new PosReceiptLine("P-001", "Producto", 1m, 10_000m, 0m, 1_900m, 11_900m)],
            [new OfflineSalePayment("Cash", 11_900m)],
            10_000m,
            1_900m,
            11_900m,
            null,
            null,
            80,
            PosSaleDocumentTypes.Receipt);

        var esc = Encoding.UTF8.GetString(new EscPosReceiptRenderer().Render(receipt));
        var html = new HtmlReceiptPreviewRenderer().Render(receipt);

        Assert.Contains("Comprobante de venta", esc);
        Assert.Contains("CVI03-00000042", esc);
        Assert.DoesNotContain("Numero DIAN", esc);
        Assert.DoesNotContain("CUFE", esc);
        Assert.DoesNotContain("searchqr", esc);
        Assert.Contains("Comprobante emitido por Auraly", esc);
        Assert.DoesNotContain("Factura emitida por Auraly", esc);
        Assert.Contains("Comprobante de venta", html);
        Assert.Contains("CVI03-00000042", html);
        Assert.Contains("data-auraly-report=\"sales-receipt\"", html);
        Assert.Contains("data-auraly-report-version=\"5\"", html);
        Assert.Contains("font: 11px/1.35", html);
        Assert.Contains("font-size: 12px", html);
        Assert.DoesNotContain("Número DIAN", html);
        Assert.DoesNotContain("CUFE", html);
        Assert.DoesNotContain("<svg", html);
        Assert.Contains("Comprobante emitido por Auraly", html);
        Assert.DoesNotContain("Factura emitida por Auraly", html);
        AssertMinimalThermalTail(new EscPosReceiptRenderer().Render(receipt));
    }

    [Fact]
    public void Half_letter_renders_two_rotated_identical_copies_without_cut_marks()
    {
        var receipt = new OnlineSalesReceipt(
            Guid.NewGuid(),
            PosSaleDocumentTypes.Invoice,
            "VTA01-00000999",
            "FE999",
            DateTimeOffset.UtcNow,
            "222222222",
            [new OnlineSalesReceiptLine(
                "P-001", "Producto", 2m, 10_000m, 0m, 3_800m, 23_800m, "01", 19m)],
            [new OnlineSalesPayment("Cash", 10_000m, null), new OnlineSalesPayment("Transfer", 13_800m, "TRX-1")],
            20_000m,
            3_800m,
            23_800m,
            "cufe-999",
            "https://catalogo-vpfe.dian.gov.co/document/searchqr?documentkey=cufe-999",
            "Accepted",
            "Cliente prueba",
            "Comercializadora Uno",
            "data:image/png;base64,AA==");

        var html = new HalfLetterDocumentRenderer().Render([receipt]);

        Assert.Contains("@page { size: Letter portrait;", html);
        Assert.Contains("rotate(90deg)", html);
        Assert.DoesNotContain("CORTE MEDIA", html);
        Assert.DoesNotContain("dashed", html);
        Assert.Equal(2, html.Split("VTA01-00000999").Length - 1);
        Assert.Equal(2, html.Split("Cliente prueba").Length - 1);
        Assert.Equal(2, html.Split("data-auraly-report=\"sales-invoice\"").Length - 1);
        Assert.Equal(2, html.Split("data-auraly-report-version=\"2\"").Length - 1);
        Assert.Contains(".platform strong { color: #065f5b; font-size: 1.15em; }", html);
        Assert.Contains("data:image/svg+xml;base64", html);
        Assert.Contains("Impuestos por tarifa", html);
        Assert.Contains("IVA 19%", html);
        Assert.Contains("Medios de pago", html);
        Assert.Contains("Transferencia", html);
        Assert.Equal(2, html.Split("<h1>Comercializadora Uno</h1>").Length - 1);
        Assert.Equal(2, html.Split("data:image/png;base64,AA==").Length - 1);
        Assert.Equal(2, html.Split("Factura emitida por Auraly").Length - 1);
        Assert.Equal(2, html.Split("www.auralyapp.co").Length - 1);
        Assert.Equal(2, html.Split("Página 1 de 1").Length - 1);
        Assert.DoesNotContain("text-transform: uppercase", html);
        Assert.Contains("text-align: right", html);
    }

    [Fact]
    public void Receipt_discriminates_withholdings_and_net_amount_to_pay()
    {
        var receipt = new PosReceipt(
            Guid.NewGuid(), new DocumentId(Guid.NewGuid()), "TCK-42", null,
            DateTimeOffset.UtcNow, "900123456",
            [new PosReceiptLine("P-1", "Producto", 1m, 100_000m, 0m, 19_000m, 119_000m)],
            [new OfflineSalePayment("Cash", 116_500m)],
            100_000m, 19_000m, 119_000m, null, null, 80,
            PosSaleDocumentTypes.Receipt,
            WithholdingTotal: 2_500m,
            NetPayableAmount: 116_500m,
            Withholdings:
            [
                new WithholdingLineSnapshot(
                    Guid.NewGuid(), 1, "RETEFUENTE", "Retefuente", "IncomeTax",
                    "TaxExclusive", 100_000m, 2.5m, 2_500m, null)
            ]);

        var esc = Encoding.UTF8.GetString(new EscPosReceiptRenderer().Render(receipt));
        var html = new HtmlReceiptPreviewRenderer().Render(receipt);

        Assert.Contains("Total bruto", esc);
        Assert.Contains("Ret. Retefuente", esc);
        Assert.Contains("-$ 2.500", esc);
        Assert.Contains("Total", esc);
        Assert.Contains("$ 116.500", esc);
        Assert.Contains("Total bruto", html);
        Assert.Contains("Ret. Retefuente", html);
        Assert.Contains("Total retenciones", html);
        Assert.Contains("Total", html);
    }

    [Theory]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter)]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal)]
    [InlineData(HalfLetterDocumentRenderer.Letter)]
    public void Every_sheet_format_discriminates_withholdings_and_net_amount(string format)
    {
        var receipt = OnlineReceipt() with
        {
            Payments = [new OnlineSalesPayment("Cash", 21_300m, null)],
            WithholdingTotal = 2_500m,
            NetPayableAmount = 21_300m,
            Withholdings =
            [
                new WithholdingLineSnapshot(
                    Guid.NewGuid(), 1, "RETEFUENTE", "Retefuente", "IncomeTax",
                    "TaxExclusiveAmount", 20_000m, 12.5m, 2_500m, null)
            ]
        };

        var html = new HalfLetterDocumentRenderer().Render([receipt], format);

        Assert.Contains("Total bruto", html);
        Assert.Contains("Ret. Retefuente", html);
        Assert.Contains("Total retenciones", html);
        Assert.Contains("Total a pagar", html);
        Assert.Contains("21.300", html);
    }

    [Fact]
    public void Half_legal_uses_legal_paper_and_rotates_every_complete_copy()
    {
        var receipt = OnlineReceipt();

        var html = new HalfLetterDocumentRenderer().Render(
            [receipt], HalfLetterDocumentRenderer.HalfLegal);

        Assert.Contains("@page { size: 215.9mm 330.2mm;", html);
        Assert.Contains("class=\"sheet half half-oficio\"", html);
        Assert.Contains("rotate(90deg)", html);
        Assert.DoesNotContain("CORTE", html);
        Assert.Equal(2, html.Split(receipt.DocumentNumber).Length - 1);
        Assert.Equal(2, html.Split("Impuestos por tarifa").Length - 1);
        Assert.Equal(2, html.Split("Medios de pago").Length - 1);
    }

    [Fact]
    public void Letter_uses_one_full_page_copy_without_rotation()
    {
        var receipt = OnlineReceipt();

        var html = new HalfLetterDocumentRenderer().Render(
            [receipt], HalfLetterDocumentRenderer.Letter);

        Assert.Contains("@page { size: Letter portrait;", html);
        Assert.Contains("class=\"sheet letter\"", html);
        Assert.Equal(1, html.Split(receipt.DocumentNumber).Length - 1);
        Assert.Equal(1, html.Split("Factura emitida por Auraly").Length - 1);
    }

    [Fact]
    public void Commercial_sheet_keeps_the_layout_without_fiscal_artifacts()
    {
        var receipt = OnlineReceipt() with
        {
            DocumentType = PosSaleDocumentTypes.Receipt
        };

        var html = new HalfLetterDocumentRenderer().Render(
            [receipt], HalfLetterDocumentRenderer.Letter);

        Assert.Contains("Comprobante de venta", html);
        Assert.Contains("data-auraly-report=\"sales-receipt\"", html);
        Assert.Contains("data-auraly-report-version=\"5\"", html);
        Assert.Contains("Representación gráfica del comprobante de venta", html);
        Assert.Contains("Comprobante emitido por Auraly", html);
        Assert.DoesNotContain("Factura electrónica de venta", html);
        Assert.DoesNotContain("Número DIAN", html);
        Assert.DoesNotContain("CUFE", html);
        Assert.DoesNotContain("QR DIAN", html);
        Assert.Contains("Impuestos por tarifa", html);
        Assert.Contains("Medios de pago", html);
        Assert.Contains("Página 1 de 1", html);
    }

    [Fact]
    public void Sheet_formats_group_all_tax_rates_and_render_every_payment()
    {
        var receipt = OnlineReceipt() with
        {
            Lines =
            [
                new OnlineSalesReceiptLine(
                    "P-001", "Sin impuesto", 1m, 10_000m, 0m, 0m, 10_000m, "01", 0m),
                new OnlineSalesReceiptLine(
                    "P-002", "Con IVA", 1m, 10_000m, 0m, 1_900m, 11_900m, "01", 19m),
                new OnlineSalesReceiptLine(
                    "P-003", "Mismo IVA", 1m, 5_000m, 0m, 950m, 5_950m, "01", 19m)
            ],
            Payments =
            [
                new OnlineSalesPayment("Cash", 12_000m, null, TenderedAmount: 14_000m),
                new OnlineSalesPayment("Transfer", 15_850m, "TRX-1")
            ],
            UntaxedAmount = 25_000m,
            TaxAmount = 2_850m,
            PayableAmount = 27_850m
        };

        var html = new HalfLetterDocumentRenderer().Render(
            [receipt], HalfLetterDocumentRenderer.Letter);

        Assert.Equal(1, html.Split("IVA 0%").Length - 1);
        Assert.Equal(1, html.Split("IVA 19%").Length - 1);
        Assert.Contains("base", html);
        Assert.Contains("15.000", html);
        Assert.Contains("Efectivo", html);
        Assert.Contains("Transferencia", html);
        Assert.Equal(1, html.Split("Efectivo recibido").Length - 1);
        Assert.Equal(1, html.Split("14.000").Length - 1);
        Assert.Equal(1, html.Split("Cambio").Length - 1);
        Assert.Contains("2.000", html);
    }

    [Theory]
    [InlineData(58)]
    [InlineData(80)]
    public void Order_receipt_has_order_identity_and_omits_fiscal_tax_and_payment_sections(int width)
    {
        var receipt = Receipt() with
        {
            DocumentType = "Order",
            DocumentNumber = "PED-0000042",
            FiscalNumber = "FE-NOT-ALLOWED",
            CustomerName = "Cliente pedido",
            BusinessName = "Sede principal",
            WarehouseName = "Bodega de venta",
            PaperWidthMillimeters = width,
            CustomerPhone = "3001234567",
            CustomerAddress = "Calle 10 # 20-30 <portería>"
        };

        var esc = Encoding.UTF8.GetString(new EscPosReceiptRenderer().Render(receipt));
        var html = new HtmlReceiptPreviewRenderer().Render(receipt);

        AssertOrderPresentation(esc);
        AssertOrderPresentation(html);
        Assert.Contains("data-auraly-report=\"order\"", html);
        Assert.Contains("Cliente pedido", html);
        Assert.Contains("Producto &amp; prueba", html);
        Assert.Contains("3001234567", esc);
        Assert.Contains("Calle 10 # 20-30", esc);
        Assert.True(esc.IndexOf("Cliente pedido", StringComparison.Ordinal) <
                    esc.IndexOf("Identificacion", StringComparison.Ordinal));
        Assert.True(esc.IndexOf("Identificacion", StringComparison.Ordinal) <
                    esc.IndexOf("Direccion", StringComparison.Ordinal));
        Assert.True(esc.IndexOf("Direccion", StringComparison.Ordinal) <
                    esc.IndexOf("Telefono", StringComparison.Ordinal));
        Assert.Contains("3001234567", html);
        Assert.Contains("Calle 10 # 20-30 &lt;porter", html);
        Assert.Contains("data-auraly-report-version=\"2\"", html);
        var historical = new HtmlReceiptPreviewRenderer().Render(receipt, templateVersion: 1);
        Assert.DoesNotContain("3001234567", historical);
        AssertMinimalThermalTail(new EscPosReceiptRenderer().Render(receipt));
    }

    private static void AssertMinimalThermalTail(byte[] bytes)
    {
        var expectedTail = Encoding.ASCII.GetBytes("www.auralyapp.co\n")
            .Concat(EscPosThermalCommands.MinimumFeedAndPartialCut.ToArray())
            .ToArray();
        Assert.Equal(expectedTail, bytes.TakeLast(expectedTail.Length).ToArray());
    }

    [Theory]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter, 2)]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal, 2)]
    [InlineData(HalfLetterDocumentRenderer.Letter, 1)]
    public void Every_order_sheet_format_uses_order_template_without_sale_only_sections(
        string format,
        int copies)
    {
        var receipt = OnlineReceipt() with
        {
            DocumentType = "Order",
            DocumentNumber = "PED-0000042",
            FiscalNumber = "FE-NOT-ALLOWED",
            CustomerName = "Cliente pedido",
            CustomerPhone = "3001234567",
            CustomerAddress = "Calle 10 # 20-30 <portería>"
        };

        var html = new HalfLetterDocumentRenderer().Render([receipt], format);

        AssertOrderPresentation(html);
        Assert.Equal(copies, html.Split("PED-0000042").Length - 1);
        Assert.Equal(copies, html.Split("data-auraly-report=\"order\"").Length - 1);
        Assert.Equal(copies, html.Split("Cliente pedido").Length - 1);
        Assert.Equal(copies, html.Split("3001234567").Length - 1);
        Assert.Equal(copies, html.Split("Calle 10 # 20-30 &lt;porter").Length - 1);
        Assert.Equal(copies * 4, html.Split("order-customer-field").Length - 1);
        Assert.True(html.IndexOf("Cliente pedido", StringComparison.Ordinal) <
                    html.IndexOf("Identificación", StringComparison.Ordinal));
        Assert.True(html.IndexOf("Identificación", StringComparison.Ordinal) <
                    html.IndexOf("Dirección", StringComparison.Ordinal));
        Assert.True(html.IndexOf("Dirección", StringComparison.Ordinal) <
                    html.IndexOf("Teléfono", StringComparison.Ordinal));
        var historical = new HalfLetterDocumentRenderer().Render([receipt], format, templateVersion: 1);
        Assert.DoesNotContain("3001234567", historical);
    }

    private static void AssertOrderPresentation(string value)
    {
        Assert.Contains("Pedido", value);
        Assert.Contains("PED-0000042", value);
        Assert.Contains("Total", value);
        Assert.Contains("Comprobante emitido por Auraly", value);
        Assert.Contains("www.auralyapp.co", value);
        Assert.DoesNotContain("FE-NOT-ALLOWED", value);
        Assert.DoesNotContain("CUFE", value);
        Assert.DoesNotContain("Impuestos por tarifa", value);
        Assert.DoesNotContain("IVA 19%", value);
        Assert.DoesNotContain("Medios de pago", value);
        Assert.DoesNotContain("Efectivo", value);
        Assert.DoesNotContain("Subtotal", value);
    }

    [Theory]
    [InlineData("Receipt")]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter)]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal)]
    [InlineData(HalfLetterDocumentRenderer.Letter)]
    public void Current_invoice_places_customer_contact_in_header_and_keeps_product_rows_minimal(
        string format)
    {
        var details = new SalesInvoicePrintDetails(
            "Comercializadora Uno SAS", "900123456", "R-99-PN",
            "Calle 10 # 20-30", "Carrera 4 # 5-06", "18760000001",
            new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31),
            "FE", 1, 10000, "1", "10", new DateOnly(2026, 9, 18),
            "900123456", "Auraly");
        string value;
        if (format == "Receipt")
        {
            value = new HtmlReceiptPreviewRenderer().Render(
                Receipt() with
                {
                    CustomerName = "Cliente prueba",
                    CustomerAddress = "Avenida cliente 12",
                    CustomerPhone = "3001234567",
                    InvoicePrintDetails = details
                });
        }
        else
        {
            value = new HalfLetterDocumentRenderer().Render(
                [OnlineReceipt() with
                {
                    CustomerAddress = "Avenida cliente 12",
                    CustomerPhone = "3001234567",
                    InvoicePrintDetails = details
                }], format);
        }

        Assert.Contains("data-auraly-report-version=\"4\"", value);
        Assert.Contains("Comercializadora Uno SAS", value);
        Assert.Contains("900123456", value);
        Assert.Contains("Cliente prueba", value);
        Assert.Contains("222222222", value);
        Assert.Contains("18760000001", value);
        Assert.Contains("Rango 1 a 10000", value);
        Assert.Contains("Vigencia", value);
        Assert.Contains("Avenida cliente 12", value);
        Assert.Contains("3001234567", value);
        Assert.DoesNotContain("Contado", value);
        Assert.Contains("Efectivo", value);
        Assert.Contains("Auraly", value);
        Assert.DoesNotContain("Vendedor:", value);
        Assert.DoesNotContain("Resolución DIAN:", value);
        Assert.DoesNotContain("Software:", value);
        Assert.DoesNotContain("P-001", value);
        Assert.DoesNotContain("1. Producto", value);
        Assert.Contains("CUFE", value);
        Assert.Contains("Factura electrónica de venta", value);
        Assert.DoesNotContain("Forma de pago", value);
        Assert.DoesNotContain("Plazo", value);
        Assert.DoesNotContain("Vencimiento", value);
        Assert.DoesNotContain("Vence ", value);
        Assert.DoesNotContain("Medio de pago:", value);
    }

    [Theory]
    [InlineData(58)]
    [InlineData(80)]
    public void Raw_invoice_uses_the_same_minimal_customer_and_product_layout(int width)
    {
        var details = new SalesInvoicePrintDetails(
            "Comercializadora Uno SAS", "900123456", "R-99-PN",
            "Calle 10 # 20-30", "Carrera 4 # 5-06", "18760000001",
            new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31),
            "FE", 1, 10000, "1", "10", new DateOnly(2026, 9, 18),
            "900123456", "Auraly");
        var value = Encoding.UTF8.GetString(new EscPosReceiptRenderer().Render(
            Receipt() with
            {
                PaperWidthMillimeters = width,
                CustomerAddress = "Avenida cliente 12",
                CustomerPhone = "3001234567",
                InvoicePrintDetails = details
            }));

        Assert.Contains("Avenida cliente 12", value);
        Assert.Contains("3001234567", value);
        Assert.Contains("Comercializadora Uno SAS", value);
        Assert.DoesNotContain("Vendedor:", value);
        Assert.DoesNotContain("Resolucion DIAN:", value);
        Assert.DoesNotContain("Software:", value);
        Assert.DoesNotContain("P-001", value);
        Assert.DoesNotContain("1. Producto", value);
    }

    [Theory]
    [InlineData("Receipt", 58)]
    [InlineData("Receipt", 80)]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter, 80)]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal, 80)]
    [InlineData(HalfLetterDocumentRenderer.Letter, 80)]
    [InlineData("Raw", 58)]
    [InlineData("Raw", 80)]
    public void Credit_invoice_keeps_payment_breakdown_without_header_payment_block(string format, int width)
    {
        var details = new SalesInvoicePrintDetails("Empresa", "900123456", "R-99-PN", "Dirección", "Cliente",
            "18760000001", new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31), "FE", 1, 10000,
            "2", "ZZZ", new DateOnly(2026, 10, 18), "900123456", "Auraly");
        var receipt = OnlineReceipt() with { InvoicePrintDetails = details };
        var value = format switch
        {
            "Receipt" => new SalesReceiptHtmlRenderer().Render(receipt, paperWidthMillimeters: width),
            "Raw" => Encoding.UTF8.GetString(new EscPosReceiptRenderer().Render(
                Receipt() with {
                    InvoicePrintDetails = details, PaperWidthMillimeters = width,
                    Payments = [new OfflineSalePayment("Cash", 10_000m), new OfflineSalePayment("Transfer", 4_875m)]
                })),
            _ => new HalfLetterDocumentRenderer().Render([receipt], format)
        };
        Assert.Contains("Medios de pago", value);
        Assert.Contains("Efectivo", value);
        Assert.Contains("Transferencia", value);
        Assert.Contains("10.000", value);
        Assert.Contains(format == "Raw" ? "4.875" : "13.800", value);
        Assert.DoesNotContain("Forma de pago", value);
        Assert.DoesNotContain("Plazo", value);
        Assert.DoesNotContain("Vencimiento", value);
        Assert.DoesNotContain("ZZZ", value);
    }

    [Fact]
    public void Invoice_template_can_be_rendered_with_the_previous_version_for_rollback()
    {
        var details = new SalesInvoicePrintDetails(
            "Comercializadora Uno SAS", "900123456", "R-99-PN",
            "Calle 10 # 20-30", "Carrera 4 # 5-06", "18760000001",
            new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31),
            "FE", 1, 10000, "1", "10", new DateOnly(2026, 9, 18),
            "900123456", "Auraly");
        var receipt = Receipt() with { InvoicePrintDetails = details };

        var previous = new HtmlReceiptPreviewRenderer().Render(receipt, templateVersion: 2);
        var current = new HtmlReceiptPreviewRenderer().Render(receipt, templateVersion: 3);

        Assert.Contains("data-auraly-report-version=\"2\"", previous);
        Assert.DoesNotContain("18760000001", previous);
        Assert.Contains("data-auraly-report-version=\"3\"", current);
        Assert.Contains("18760000001", current);
    }

    [Theory]
    [InlineData("Receipt")]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter)]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal)]
    [InlineData(HalfLetterDocumentRenderer.Letter)]
    public void Current_invoice_header_uses_logo_instead_of_company_name(string format)
    {
        var receipt = OnlineReceipt() with { InvoicePrintDetails = InvoiceDetails() };
        var html = RenderSalesReport(receipt, format);

        Assert.Contains("data-auraly-report-version=\"4\"", html);
        Assert.Contains("class=\"brand-logo\" src=\"data:image/png;base64,AA==\"", html);
        Assert.DoesNotContain("<div class=\"brand\">Comercializadora Uno</div>", html);
        Assert.DoesNotContain("<h1>Comercializadora Uno</h1>", html);
        Assert.Contains("NIT 900123456", html);

        var browserLogo = RenderSalesReport(receipt with
            { CompanyLogoSource = "blob:https://app.auraly.test/logo-local" }, format);
        Assert.Contains("class=\"brand-logo\" src=\"blob:https://app.auraly.test/logo-local\"", browserLogo);

        var withoutLogo = RenderSalesReport(receipt with { CompanyLogoSource = null }, format);
        Assert.DoesNotContain("<img class=\"brand-logo\"", withoutLogo);
        Assert.Contains(format == "Receipt"
            ? "<div class=\"brand\">Comercializadora Uno</div>"
            : "<h1>Comercializadora Uno</h1>", withoutLogo);
    }

    [Theory]
    [InlineData(58, 181)]
    [InlineData(80, 272)]
    public async Task Thermal_invoice_print_keeps_its_amounts_and_fiscal_fields_inside_the_page(
        int paperWidth, int printableWidth)
    {
        var receipt = OnlineReceipt() with
        {
            InvoicePrintDetails = InvoiceDetails(),
            CustomerName = "Cliente de prueba con un nombre largo que debe quedar dentro de la tirilla"
        };
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = printableWidth, Height = 1000 } });
        await page.EmulateMediaAsync(new() { Media = Media.Print });
        await page.SetContentAsync(new SalesReceiptHtmlRenderer().Render(receipt, paperWidth, autoPrint: false));

        Assert.Contains("23.800", await page.Locator(".total").InnerTextAsync());
        Assert.Contains(receipt.Cufe!, await page.Locator(".cufe").InnerTextAsync());
        Assert.True(await page.EvaluateAsync<bool>("""
            () => ['.receipt', '.receipt > .pair strong', '.total strong', '.cufe', '.qr svg'].every(selector => {
              const element = document.querySelector(selector);
              if (!element) return false;
              const bounds = element.getBoundingClientRect();
              return bounds.left >= 0 && bounds.right <= innerWidth && bounds.width > 0;
            })
            """));
    }

    [Theory]
    [InlineData(58)]
    [InlineData(80)]
    public async Task Thermal_invoice_address_starts_beside_label_and_wraps_right(int width)
    {
        var receipt = OnlineReceipt() with
        {
            InvoicePrintDetails = InvoiceDetails(),
            CustomerAddress = "Calle 10"
        };
        var priorVersion = new SalesReceiptHtmlRenderer().Render(
            receipt, width, templateVersion: 3, autoPrint: false);
        Assert.Contains("style=\"grid-column:1/-1;min-width:0;display:block\"", priorVersion);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        var page = await browser.NewPageAsync();
        await page.SetContentAsync(new SalesReceiptHtmlRenderer().Render(
            receipt, width, autoPrint: false));
        Assert.True(await page.EvaluateAsync<bool>("""
            () => {
              const row = [...document.querySelectorAll('.pair')]
                .find(element => element.querySelector(':scope > span')?.textContent === 'Dirección');
              const label = row.querySelector('span').getBoundingClientRect();
              const value = row.querySelector('strong').getBoundingClientRect();
              return Math.abs(label.top - value.top) < 2 &&
                Math.abs(row.getBoundingClientRect().right - value.right) < 2;
            }
            """));

        await page.SetContentAsync(new SalesReceiptHtmlRenderer().Render(
            receipt with { CustomerAddress = "Carrera 4 # 5-06, Valledupar, edificio Los Almendros, apartamento 402" },
            width, autoPrint: false));
        Assert.True(await page.EvaluateAsync<bool>("""
            () => {
              const row = [...document.querySelectorAll('.pair')]
                .find(element => element.querySelector(':scope > span')?.textContent === 'Dirección');
              const label = row.querySelector('span').getBoundingClientRect();
              const value = row.querySelector('strong').getBoundingClientRect();
              const lineHeight = parseFloat(getComputedStyle(row.querySelector('strong')).lineHeight);
              return Math.abs(label.top - value.top) < 2 && value.height > lineHeight * 1.5 &&
                Math.abs(row.getBoundingClientRect().right - value.right) < 2;
            }
            """));
    }

    [Theory]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter)]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal)]
    [InlineData(HalfLetterDocumentRenderer.Letter)]
    public async Task Sheet_invoice_aligns_address_and_phone_above_dian_number(string format)
    {
        var receipt = OnlineReceipt() with
        {
            InvoicePrintDetails = InvoiceDetails(),
            CustomerAddress = "Carrera 4 # 5-06, Valledupar, edificio Los Almendros, apartamento 402",
            CustomerPhone = "300 123 4567"
        };
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        var page = await browser.NewPageAsync();
        await page.SetContentAsync(new HalfLetterDocumentRenderer().Render(
            [receipt], format, autoPrint: false));
        Assert.True(await page.EvaluateAsync<bool>("""
            () => {
              const rows = [...document.querySelector('.document .meta').querySelectorAll('.pair')];
              const find = label => rows.find(row => row.querySelector('span')?.textContent === label);
              const address = find('Dirección');
              const phone = find('Teléfono');
              const dian = find('Número DIAN');
              const value = address.querySelector('strong');
              const label = address.querySelector('span');
              return Math.abs(address.offsetTop - phone.offsetTop) < 2 &&
                dian.offsetTop >= address.offsetTop + address.offsetHeight &&
                Math.abs(label.offsetTop - value.offsetTop) < 2 &&
                Math.abs(address.offsetLeft + address.offsetWidth - value.offsetLeft - value.offsetWidth) < 2;
            }
            """));
    }

    [Theory]
    [InlineData("Receipt")]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter)]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal)]
    [InlineData(HalfLetterDocumentRenderer.Letter)]
    public void Current_sales_receipt_header_uses_logo_instead_of_company_name(string format)
    {
        var receipt = OnlineReceipt() with { DocumentType = PosSaleDocumentTypes.Receipt };
        var html = RenderSalesReport(receipt, format);

        Assert.Contains("data-auraly-report-version=\"5\"", html);
        Assert.Contains("class=\"brand-logo\" src=\"data:image/png;base64,AA==\"", html);
        Assert.DoesNotContain("<div class=\"brand\">Comercializadora Uno</div>", html);
        Assert.DoesNotContain("<h1>Comercializadora Uno</h1>", html);

        var withoutLogo = RenderSalesReport(receipt with { CompanyLogoSource = null }, format);
        Assert.Contains(format == "Receipt"
            ? "<div class=\"brand\">Comercializadora Uno</div>"
            : "<h1>Comercializadora Uno</h1>", withoutLogo);
    }

    [Fact]
    public void Previous_invoice_and_receipt_versions_preserve_the_company_name_beside_the_logo()
    {
        var invoice = OnlineReceipt() with { InvoicePrintDetails = InvoiceDetails() };
        var receipt = invoice with { DocumentType = PosSaleDocumentTypes.Receipt };

        var oldInvoice = new SalesReceiptHtmlRenderer().Render(invoice, templateVersion: 3);
        var oldReceipt = new HalfLetterDocumentRenderer().Render([receipt],
            HalfLetterDocumentRenderer.Letter, templateVersion: 2);

        Assert.Contains("data-auraly-report-version=\"3\"", oldInvoice);
        Assert.Contains("<div class=\"brand\">Comercializadora Uno</div>", oldInvoice);
        Assert.Contains("data-auraly-report-version=\"2\"", oldReceipt);
        Assert.Contains("<h1>Comercializadora Uno</h1>", oldReceipt);
    }

    [Theory]
    [InlineData("Receipt", 58)]
    [InlineData("Receipt", 80)]
    [InlineData(HalfLetterDocumentRenderer.HalfLetter, 80)]
    [InlineData(HalfLetterDocumentRenderer.HalfLegal, 80)]
    [InlineData(HalfLetterDocumentRenderer.Letter, 80)]
    public async Task Sales_receipt_customer_contact_matches_invoice_in_every_format(string format, int width)
    {
        var receipt = OnlineReceipt() with
        {
            DocumentType = PosSaleDocumentTypes.Receipt,
            InvoicePrintDetails = null,
            CustomerName = "Cliente & compañía",
            CustomerAddress = "Carrera 4 # 5-06, edificio Los Almendros <portería>, apartamento 402",
            CustomerPhone = "300 123 4567",
            FiscalNumber = null
        };
        string Render(OnlineSalesReceipt value, int? version = null) => format == "Receipt"
            ? new SalesReceiptHtmlRenderer().Render(value, width, templateVersion: version, autoPrint: false)
            : new HalfLetterDocumentRenderer().Render([value], format, version, autoPrint: false);
        var html = Render(receipt);
        Assert.Contains("data-auraly-report-version=\"5\"", html);
        Assert.Contains("Cliente &amp; compa", html);
        Assert.Contains("&lt;porter", html);
        foreach (var version in new[] { 1, 2, 3 })
        {
            var historical = Render(receipt, version);
            Assert.DoesNotContain("<span>Dirección</span>", historical);
            Assert.DoesNotContain("<span>Teléfono</span>", historical);
        }
        var missing = Render(receipt with { CustomerAddress = null, CustomerPhone = " " });
        Assert.DoesNotContain("<span>Dirección</span>", missing);
        Assert.DoesNotContain("<span>Teléfono</span>", missing);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        var page = await browser.NewPageAsync();
        await page.SetContentAsync(html);
        const string customerRows = """
            () => [...document.querySelectorAll('.pair')]
              .filter(row => ['Cliente', 'Identificación', 'Dirección', 'Teléfono']
                .includes(row.querySelector('span')?.textContent)).map(row => row.outerHTML)
            """;
        var receiptRows = await page.EvaluateAsync<string[]>(customerRows);
        if (format != "Receipt")
        {
            Assert.True(await page.EvaluateAsync<bool>("""
                () => [...document.querySelectorAll('.document')].every(document => {
                  const meta = document.querySelector('.meta');
                  const border = getComputedStyle(meta);
                  const products = document.querySelector('table');
                  return parseFloat(border.borderBottomWidth) > 0 &&
                    border.borderBottomColor === 'rgb(203, 213, 225)' &&
                    products.offsetTop >= meta.offsetTop + meta.offsetHeight;
                })
                """));
            Assert.DoesNotContain("border-bottom:.2mm solid #cbd5e1;padding-bottom:1mm", Render(receipt, 4));
        }
        Assert.True(await page.EvaluateAsync<bool>("""
            () => [...document.querySelectorAll('.pair')]
              .filter(row => row.querySelector('span')?.textContent === 'Dirección')
              .every(row => row.scrollWidth <= row.clientWidth + 1 &&
                getComputedStyle(row.querySelector('strong')).textAlign === 'right')
            """));
        var invoice = receipt with
        {
            DocumentType = PosSaleDocumentTypes.Invoice,
            InvoicePrintDetails = InvoiceDetails()
        };
        await page.SetContentAsync(Render(invoice));
        Assert.Equal(await page.EvaluateAsync<string[]>(customerRows), receiptRows);
    }

    [Theory]
    [InlineData(58)]
    [InlineData(80)]
    public void Direct_thermal_sales_receipt_includes_customer_contact(int width)
    {
        var receipt = Receipt() with
        {
            DocumentType = PosSaleDocumentTypes.Receipt,
            PaperWidthMillimeters = width,
            CustomerName = "Cliente de prueba",
            CustomerAddress = "Calle 10 # 20-30",
            CustomerPhone = "3001234567"
        };
        var renderer = new EscPosReceiptRenderer();
        var text = Encoding.UTF8.GetString(renderer.Render(receipt));
        Assert.Contains("Cliente de prueba", text);
        Assert.Contains(receipt.CustomerIdentification, text);
        Assert.Contains("Direccion: Calle 10 # 20-30", text);
        Assert.Contains("Telefono: 3001234567", text);
        var historical = Encoding.UTF8.GetString(renderer.Render(receipt, templateVersion: 3));
        Assert.DoesNotContain("Direccion:", historical);
        Assert.DoesNotContain("Telefono:", historical);
    }

    private static string RenderSalesReport(OnlineSalesReceipt receipt, string format) =>
        format == "Receipt"
            ? new SalesReceiptHtmlRenderer().Render(receipt, autoPrint: false)
            : new HalfLetterDocumentRenderer().Render([receipt], format, autoPrint: false);

    private static SalesInvoicePrintDetails InvoiceDetails() => new(
        "Comercializadora Uno SAS", "900123456", "R-99-PN",
        "Calle 10 # 20-30", "Carrera 4 # 5-06", "18760000001",
        new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31),
        "FE", 1, 10000, "1", "10", new DateOnly(2026, 9, 18),
        "900123456", "Auraly");

    private static OnlineSalesReceipt OnlineReceipt() =>
        new(
            Guid.NewGuid(),
            PosSaleDocumentTypes.Invoice,
            "VTA01-00000999",
            "FE999",
            new DateTimeOffset(2026, 8, 27, 15, 47, 24, TimeSpan.FromHours(-5)),
            "222222222",
            [new OnlineSalesReceiptLine(
                "P-001", "Producto", 2m, 10_000m, 0m, 3_800m, 23_800m, "01", 19m)],
            [new OnlineSalesPayment("Cash", 10_000m, null, TenderedAmount: 12_000m), new OnlineSalesPayment("Transfer", 13_800m, "TRX-1")],
            20_000m,
            3_800m,
            23_800m,
            "cufe-999",
            "https://catalogo-vpfe.dian.gov.co/document/searchqr?documentkey=cufe-999",
            "Accepted",
            "Cliente prueba",
            "Comercializadora Uno",
            "data:image/png;base64,AA==");

    private static PosReceipt Receipt() =>
        new(
            Guid.NewGuid(),
            new DocumentId(Guid.NewGuid()),
            "VTA01-00000042",
            "FE42",
            new DateTimeOffset(2026, 7, 29, 14, 30, 0, TimeSpan.FromHours(-5)),
            "222222222",
            [new PosReceiptLine(
                "P-001",
                "Producto & prueba",
                1m,
                12_500m,
                0m,
                2_375m,
                14_875m,
                "01",
                19m)],
            [new OfflineSalePayment("Cash", 14_875m, TenderedAmount: 20_000m)],
            12_500m,
            2_375m,
            14_875m,
            "abc123",
            "https://catalogo-vpfe.dian.gov.co/document/searchqr?documentkey=abc123",
            80,
            CompanyName: "Comercializadora Uno",
            CompanyLogoSource: "data:image/png;base64,AA==");

    private static bool ContainsSequence(byte[] source, byte[] expected)
    {
        for (var index = 0; index <= source.Length - expected.Length; index++)
        {
            if (source.AsSpan(index, expected.Length).SequenceEqual(expected))
                return true;
        }
        return false;
    }

    private sealed class RecordingReceiptPreviewLauncher : IReceiptPreviewLauncher
    {
        public string? OpenedPath { get; private set; }

        public Task OpenAsync(
            string absolutePath,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OpenedPath = absolutePath;
            return Task.CompletedTask;
        }
    }
}
