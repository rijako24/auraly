using System.Globalization;
using System.Net;
using Auraly.Contracts.Sales;
using Auraly.Fiscal.Core;
using QRCoder;

namespace Auraly.Pos.Printing;

public sealed class SalesReceiptHtmlRenderer
{
    private static readonly CultureInfo ColombianCulture =
        CultureInfo.GetCultureInfo("es-CO");

    public string Render(OnlineSalesReceipt receipt, int paperWidthMillimeters = 80,
        string? businessName = null, int? templateVersion = null, bool autoPrint = true)
    {
        var parts = RenderParts(receipt, paperWidthMillimeters, businessName, templateVersion, autoPrint);
        return parts.Start + parts.Ticket + parts.End;
    }

    public string RenderBatch(IReadOnlyList<OnlineSalesReceipt> receipts, int paperWidthMillimeters = 80,
        string? businessName = null, int? templateVersion = null, bool autoPrint = true)
    {
        if (receipts.Count is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(receipts));
        var first = RenderParts(receipts[0], paperWidthMillimeters, businessName, templateVersion, autoPrint);
        var tickets = new System.Text.StringBuilder(first.Ticket);
        foreach (var receipt in receipts.Skip(1))
            tickets.Append("<div style=\"break-before:page\"></div>").Append(
                RenderParts(receipt, paperWidthMillimeters, businessName, templateVersion, autoPrint).Ticket);
        return first.Start + tickets + first.End;
    }

    private (string Start, string Ticket, string End) RenderParts(
        OnlineSalesReceipt receipt,
        int paperWidthMillimeters = 80,
        string? businessName = null,
        int? templateVersion = null,
        bool autoPrint = true)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (paperWidthMillimeters is not (58 or 80))
            throw new ArgumentOutOfRangeException(
                nameof(receipt),
                "Receipt width must be 58 or 80 mm.");

        var isFiscal = PosSaleDocumentTypes.IsFiscal(receipt.DocumentType);
        var isOrder = receipt.DocumentType == "Order";
        var returnDetails = receipt.DocumentType == "SalesReturn" ? receipt.SalesReturnPrintDetails : null;
        var isReturn = returnDetails is not null;
        var template = isReturn ? PosPrintTemplateCatalog.ForReturn(returnDetails!.TemplateVersion) : isFiscal
            ? templateVersion switch
            {
                2 => PosPrintTemplateCatalog.SalesInvoiceV2,
                3 => PosPrintTemplateCatalog.SalesInvoiceV3,
                4 => PosPrintTemplateCatalog.SalesInvoice,
                null when receipt.InvoicePrintDetails is null => PosPrintTemplateCatalog.SalesInvoiceV2,
                null => PosPrintTemplateCatalog.SalesInvoice,
                _ => throw new ArgumentOutOfRangeException(nameof(templateVersion))
            }
            : isOrder ? PosPrintTemplateCatalog.ForOrder(templateVersion) : PosPrintTemplateCatalog.ForReceipt(templateVersion);
        if (receipt.IsRestaurantSale && !isOrder && !isReturn)
            template = PosPrintTemplateCatalog.ForRestaurantSale(template);
        var bodyFontSize = isFiscal ? 12 : 11;
        var issuedBy = isFiscal
            ? "Factura emitida por Auraly"
            : "Comprobante emitido por Auraly";
        var displayNumber = Encode((isFiscal && !string.IsNullOrWhiteSpace(receipt.FiscalNumber) ? receipt.FiscalNumber : receipt.DocumentNumber));
        var ticketNumber = $"<div class=\"ticket-number\">N.º de ticket: <strong>{displayNumber}</strong></div>";
        var documentHeader = isFiscal
            ? (template.Version >= 3 ? "<div class=\"title\">Factura electrónica de venta</div>" : string.Empty) + ticketNumber
            : $"<div class=\"title\">{Encode(returnDetails?.DocumentTitle ?? (isOrder ? "Pedido" : "Comprobante de venta"))}</div>{ticketNumber}";
        var qrSvg = string.Empty;
        if (isFiscal)
        {
            var cameraUrl = CameraUrl(receipt.QrPayload, receipt.Cufe);
            using var qrData = QRCodeGenerator.GenerateQrCode(cameraUrl ?? receipt.QrPayload!,
                cameraUrl is null ? QRCodeGenerator.ECCLevel.Q : QRCodeGenerator.ECCLevel.M);
            using var qr = new SvgQRCode(qrData);
            qrSvg = qr.GetGraphic(
                pixelsPerModule: 4, darkColorHex: "#061f22", lightColorHex: "#ffffff",
                drawQuietZones: true, sizingMode: SvgQRCode.SizingMode.ViewBoxAttribute);
        }
        var fiscalFooter = isFiscal
            ? $"<div class=\"cufe\"><strong>CUFE</strong><br>{Encode(receipt.Cufe!)}</div><div class=\"qr\">{qrSvg}</div>"
            : string.Empty;
        if (isReturn)
            documentHeader += $"<div>Documento original: {Encode(returnDetails!.OriginalDocumentNumber)}</div><div>Motivo: {Encode(returnDetails.Reason)}</div><div>Copia de la devolución · estado fiscal: {Encode(receipt.FiscalStatus ?? "No aplica")}</div>";
        var customerContact = isOrder && template.Version >= 2
            ? OrderContactPresentation.Html(receipt.CustomerName, receipt.CustomerIdentification,
                receipt.CustomerAddress, receipt.CustomerPhone)
            : isFiscal && template.Version >= 3 && receipt.InvoicePrintDetails is { } invoiceDetails
                ? OrderContactPresentation.OptionalHtml(
                    string.IsNullOrWhiteSpace(receipt.CustomerAddress)
                        ? invoiceDetails.CustomerAddress
                        : receipt.CustomerAddress,
                    receipt.CustomerPhone, alignAddressRight: template.Version >= 4)
                : receipt.DocumentType == PosSaleDocumentTypes.Receipt && template.Version >= 4
                    ? OrderContactPresentation.OptionalHtml(receipt.CustomerAddress,
                        receipt.CustomerPhone, alignAddressRight: true)
                    : string.Empty;
        var customerDetails = isOrder && template.Version >= 2
            ? customerContact
            : $"<div class=\"pair receipt-customer-name\"><span>Cliente</span><strong>{Encode(receipt.CustomerName ?? receipt.CustomerIdentification)}</strong></div>" +
              $"<div class=\"pair\"><span>Identificación</span><strong>{Encode(receipt.CustomerIdentification)}</strong></div>" +
              customerContact;
        var fiscalDetails = isFiscal && template.Version >= 3 &&
            receipt.InvoicePrintDetails is { } details
            ? FiscalDetails(details)
            : string.Empty;

        var lines = string.Join(
            Environment.NewLine,
            receipt.Lines.Select(line => RenderLine(line)));
        var payments = string.Join(
            Environment.NewLine,
            receipt.Payments.Select(payment =>
                Pair(PaymentName(payment.MethodCode), Money(payment.CollectedAmount))));
        var taxes = string.Join(
            Environment.NewLine,
            receipt.Lines
                .GroupBy(line => new { line.TaxCode, line.TaxRate })
                .Select(group => new
                {
                    group.Key.TaxCode,
                    group.Key.TaxRate,
                    Base = group.Sum(line => line.Total - line.Tax),
                    Amount = group.Sum(line => line.Tax)
                })
                .OrderBy(value => value.TaxCode, StringComparer.Ordinal)
                .ThenBy(value => value.TaxRate)
                .Select(tax =>
                    $"<tr><td>{Encode(TaxName(tax.TaxCode))} {Rate(tax.TaxRate)}%</td>" +
                    $"<td>{Money(tax.Base)}</td><td>{Money(tax.Amount)}</td></tr>"));
        var withholdingLines = string.Join(
            Environment.NewLine,
            (receipt.Withholdings ?? []).Select(withholding =>
                Pair($"Ret. {withholding.Name} ({Rate(withholding.Rate)}%)", $"-{Money(withholding.Amount)}")));
        var invoiceSubtotal = receipt.PayableAmount - receipt.PayableRoundingAmount;
        var rounding = receipt.PayableRoundingAmount == 0
            ? string.Empty
            : Pair("Ajuste al peso", SignedMoney(receipt.PayableRoundingAmount));
        var grossTotal = receipt.WithholdingTotal <= 0
            ? string.Empty
            : Pair("Total bruto", Money(receipt.PayableAmount));
        var withholdings = receipt.WithholdingTotal <= 0
            ? string.Empty
            : $"<div class=\"section-title\">Retenciones</div>{withholdingLines}{Pair("Total retenciones", $"-{Money(receipt.WithholdingTotal)}")}";
        var netPayable = receipt.WithholdingTotal > 0
            ? receipt.NetPayableAmount
            : receipt.PayableAmount;
        var cashTender = CashTender(receipt.Payments);
        var restaurantTip = receipt.IsRestaurantSale && receipt.RestaurantTipAmount > 0 && !isReturn && !isOrder
            ? $"<hr class=\"rule summary\"><div class=\"section-title\">Cobro restaurante</div>" +
              Pair("Subtotal consumo", Money(netPayable)) +
              Pair("Propina voluntaria", Money(receipt.RestaurantTipAmount)) +
              $"<div class=\"pair total\"><span>Total recibido</span><strong>{Money(netPayable + receipt.RestaurantTipAmount)}</strong></div>"
            : string.Empty;
        var summary = isReturn
            ? $"<div class=\"section-title\">Impuestos por tarifa</div><table class=\"tax-table\"><thead><tr><th>Impuesto</th><th>Base</th><th>Valor</th></tr></thead><tbody>{taxes}</tbody></table>{Pair("Base de la devolución", Money(receipt.UntaxedAmount))}{Pair("Impuestos", Money(receipt.TaxAmount))}{rounding}<div class=\"pair total\"><span>Total devuelto</span><strong>{Money(receipt.PayableAmount)}</strong></div>"
            : isOrder
            ? $"<hr class=\"rule summary\"><div class=\"pair total\"><span>Total</span><strong>{Money(netPayable)}</strong></div><hr class=\"rule summary\">"
            : $"<div class=\"section-title\">Impuestos por tarifa</div><table class=\"tax-table\"><thead><tr><th>Impuesto</th><th>Base</th><th>Valor</th></tr></thead><tbody>{taxes}</tbody></table>{Pair("Subtotal factura", Money(invoiceSubtotal))}{rounding}{grossTotal}{withholdings}<hr class=\"rule summary\"><div class=\"pair total\"><span>{(receipt.IsRestaurantSale ? "Total venta" : "Total")}</span><strong>{Money(netPayable)}</strong></div>{cashTender}{restaurantTip}<hr class=\"rule summary\"><div class=\"section-title\">{(receipt.IsRestaurantSale ? "Medios de pago del consumo" : "Medios de pago")}</div>{payments}<hr class=\"rule\">";

        var companyName = Encode(receipt.CompanyName ?? string.Empty);
        var scope = Scope(businessName);
        var companyLogo = string.IsNullOrWhiteSpace(receipt.CompanyLogoSource)
            ? string.Empty
            : $"<img class=\"brand-logo\" src=\"{Encode(receipt.CompanyLogoSource)}\" alt=\"Logo de {companyName}\">";
        var showLogoInsteadOfName = !string.IsNullOrWhiteSpace(companyLogo) &&
            (isFiscal ? template.Version >= 4 : !isOrder && template.Version >= 3);
        var start = $$"""
            <!doctype html>
            <html lang="es" data-auraly-report="{{template.Code}}" data-auraly-report-version="{{template.Version}}">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>{{companyName}} {{Encode(receipt.DocumentNumber)}}</title>
              <style>
                @page { size: {{paperWidthMillimeters}}mm auto; margin: 3mm; }
                * { box-sizing: border-box; }
                html { background: #e9eeee; }
                body {
                  width: {{paperWidthMillimeters}}mm;
                  margin: 18px auto;
                  background: white;
                  color: #061f22;
                  font: {{bodyFontSize}}px/1.35 ui-monospace, "Cascadia Mono", Consolas, monospace;
                  box-shadow: 0 16px 45px rgba(6,31,34,.18);
                }
                .receipt { padding: 5mm 3mm 2mm 2mm; }
                .center { text-align: center; }
                header > * + * { margin-top: 4px; }
                .brand { font: 800 {{(paperWidthMillimeters == 58 ? 18 : 23)}}px/1.1 system-ui, sans-serif; letter-spacing: -.04em; text-transform: uppercase; overflow-wrap: anywhere; }
                .brand-logo { display: block; max-width: {{(showLogoInsteadOfName ? (paperWidthMillimeters == 58 ? 38 : 52) : 48)}}mm; max-height: {{(showLogoInsteadOfName ? 22 : 18)}}mm; object-fit: contain; margin: 0 auto 3mm; }
                .title { margin-top: 6px; font-size: 13px; font-weight: 800; text-transform: uppercase; }
                .ticket-number { font-size: 12px; }
                .scope { margin-top: 4px; overflow-wrap: anywhere; }
                .muted { color: #49666a; }
                .rule { border: 0; border-top: 1px dashed #789093; margin: 8px 0; }
                .rule.summary { border-top: 2px dashed #061f22; margin: 7px 0; }
                .line { margin: 9px 0; break-inside: avoid; }
                .product { font-weight: 800; overflow-wrap: anywhere; }
                .pair { display: flex; justify-content: space-between; gap: 10px; }
                .pair strong, .amount { white-space: nowrap; font-variant-numeric: tabular-nums; }
                .receipt-customer-name strong { min-width: 0; white-space: normal; overflow-wrap: anywhere; text-align: right; }
                .discount { color: #9a4b08; font-size: 11px; }
                .section-title { margin: 7px 0 3px; font-weight: 900; text-transform: uppercase; }
                .fiscal-compliance { margin: 8px 0; padding: 7px 0; border-top: 1px dashed #789093; border-bottom: 1px dashed #789093; font-size: 9px; overflow-wrap: anywhere; }
                .fiscal-compliance > div + div { margin-top: 3px; }
                .tax-table { width: 100%; border-collapse: collapse; margin: 4px 0; }
                .tax-table th { padding: 3px 0; border-bottom: 1px solid #789093; text-align: right; font-size: 10px; }
                .tax-table th:first-child, .tax-table td:first-child { text-align: left; }
                .tax-table td { padding: 3px 0; text-align: right; font-variant-numeric: tabular-nums; }
                .total { margin-top: 5px; font-size: 16px; font-weight: 900; }
                .cufe { overflow-wrap: anywhere; font-size: 9px; }
                .qr { width: {{PosReceiptPrintGeometry.QrWidthMillimeters}}mm; max-width: 100%; margin: 6px auto 4px; }
                .qr svg { display: block; width: 100%; height: auto; }
                .platform-footer { margin-top: 10px; text-align: center; font: 10px/1.4 system-ui, sans-serif; color: #49666a; }
                .platform-footer strong { color: #065f5b; font-size: 12px; }
                .actions {
                  position: sticky;
                  top: 0;
                  display: flex;
                  justify-content: center;
                  padding: 10px;
                  background: #061f22;
                }
                .actions button {
                  border: 0;
                  border-radius: 8px;
                  background: #62e6dd;
                  color: #061f22;
                  padding: 9px 15px;
                  font: 700 13px system-ui, sans-serif;
                  cursor: pointer;
                }
                @media print {
                  html, body { background: white; margin: 0; box-shadow: none; }
                  {{(isFiscal ? "body { max-width: 100%; }" : string.Empty)}}
                  .actions { display: none; }
                  .receipt { padding: 0; }
                }
              </style>
            </head>
            <body>
              <div class="actions"><button type="button" onclick="window.print()">Imprimir tirilla</button></div>
            """;
        var ticket = $$"""
              <main class="receipt">
                <header class="center">
                  {{companyLogo}}
                  {{(showLogoInsteadOfName ? string.Empty : $"<div class=\"brand\">{companyName}</div>")}}
                  {{documentHeader}}
                  <div class="muted">{{Encode(DianFiscalDateTime.InColombia(receipt.IssuedAt).ToString("dd/MM/yyyy, h:mm:ss tt", ColombianCulture))}}</div>
                  {{(string.IsNullOrWhiteSpace(scope) ? string.Empty : $"<div class=\"scope muted\">{Encode(scope)}</div>")}}
                </header>
                <hr class="rule">
                {{customerDetails}}
                {{fiscalDetails}}
                <hr class="rule">
                {{lines}}
                <hr class="rule">
                {{summary}}
                {{fiscalFooter}}
                <footer class="platform-footer">{{issuedBy}}<br><strong>www.auralyapp.co</strong></footer>
              </main>
            """;
        var end = $$"""
              <script>
                {{(autoPrint ? "window.addEventListener(\"load\", () => window.setTimeout(() => window.print(), 250));" : string.Empty)}}
              </script>
            </body>
            </html>
            """;
        return (start, ticket, end);
    }

    private static string RenderLine(OnlineSalesReceiptLine line)
    {
        var product = Encode(line.Description);
        var discount = line.Discount > 0
            ? $"<div class=\"pair discount\"><span>Descuento</span><strong>-{Money(line.Discount)}</strong></div>"
            : string.Empty;
        return $$"""
            <section class="line">
              <div class="product">{{product}}</div>
              <div class="pair muted">
                <span>{{Quantity(line.Quantity)}} × {{Money(line.UnitPrice)}}</span>
                <strong>{{Money(line.Total)}}</strong>
              </div>
              {{discount}}
            </section>
            """;
    }

    private static string Pair(string label, string value) =>
        $"<div class=\"pair\"><span>{Encode(label)}</span><strong>{value}</strong></div>";

    private static string? CameraUrl(string? fiscalPayload, string? cufe)
    {
        var separator = fiscalPayload?.LastIndexOf('\n') ?? -1;
        if (separator <= 0 || string.IsNullOrWhiteSpace(cufe) ||
            !Uri.TryCreate(fiscalPayload![(separator + 1)..], UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            url.Host is not ("catalogo-vpfe.dian.gov.co" or "catalogo-vpfe-hab.dian.gov.co") ||
            !url.AbsolutePath.Equals("/document/searchqr", StringComparison.OrdinalIgnoreCase) ||
            url.Query != $"?documentkey={cufe}" || url.Fragment.Length != 0)
            return null;

        // A reversible fragment carries the fiscal fields without sending them
        // to DIAN. The camera can open the official URL directly.
        var fiscalFields = fiscalPayload![..separator].TrimEnd('\r');
        return url.AbsoluteUri + "#" + Uri.EscapeDataString(fiscalFields);
    }

    private static string CashTender(IReadOnlyCollection<OnlineSalesPayment> payments)
    {
        var cash = payments.SingleOrDefault(payment =>
            payment.MethodCode == "Cash" && payment.TenderedAmount.HasValue);
        return cash?.TenderedAmount is not { } tendered
            ? string.Empty
            : Pair("Efectivo recibido", Money(tendered)) +
              Pair("Cambio", Money(Math.Max(0, tendered - cash.Amount)));
    }

    private static string FiscalDetails(SalesInvoicePrintDetails details)
    {
        return $$"""
          <section class="fiscal-compliance">
            <div>{{Encode(details.SupplierName)}} · NIT {{Encode(details.SupplierIdentification)}} · Resp. {{Encode(details.SupplierTaxResponsibility)}} · {{Encode(details.SupplierAddress)}}</div>
            <div>{{Encode(details.AuthorizationNumber)}} · Prefijo {{Encode(details.AuthorizationPrefix)}}</div>
            <div>Rango {{details.AuthorizationRangeStart}} a {{details.AuthorizationRangeEnd}}</div>
            <div>Vigencia {{details.AuthorizationValidFrom:dd/MM/yyyy}} a {{details.AuthorizationValidUntil:dd/MM/yyyy}}</div>
            <div>{{Encode(details.SoftwareName)}} · Fabricante/proveedor {{Encode(details.SupplierName)}} · NIT {{Encode(details.SoftwareProviderIdentification)}}</div>
          </section>
          """;
    }

    private static string Scope(string? businessName)
    {
        return string.IsNullOrWhiteSpace(businessName) ? string.Empty : $"Sede: {businessName}";
    }

    private static string PaymentName(string code) => code switch
    {
        "Cash" => "Efectivo", "PendingCollection" => "Por recaudar",
        "DebitCard" => "Tarjeta débito",
        "CreditCard" => "Tarjeta crédito",
        "Transfer" => "Transferencia",
        "Credit" => "Crédito / cartera",
        "Voucher" => "Bono / vale",
        "Check" => "Cheque",
        "Withholding" => "Retención",
        _ => code
    };


    private static string Money(decimal value) =>
        value.ToString(value == decimal.Truncate(value) ? "C0" : "C2", ColombianCulture);

    private static string SignedMoney(decimal value) =>
        $"{(value > 0 ? "+" : "-")}{Money(decimal.Abs(value))}";

    private static string Quantity(decimal value) =>
        value.ToString("0.###", ColombianCulture);

    private static string Rate(decimal value) =>
        value.ToString("0.##", ColombianCulture);

    private static string TaxName(string code) => code switch
    {
        "01" => "IVA",
        "02" => "IC",
        "03" => "ICA",
        "04" => "INC",
        _ => code
    };

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
