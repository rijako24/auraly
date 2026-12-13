using System.Globalization;
using System.Net;
using System.Text;
using Auraly.Pos.Edge.Infrastructure;
using Auraly.Pos.Printing;

namespace Auraly.Pos.Edge.Host;

public sealed record PosCashMovementTicket(
    Guid DocumentId,
    string Direction,
    string ReasonName,
    decimal Amount,
    DateTimeOffset OccurredAt,
    string? Reference,
    string? Notes,
    string ResponsibleName);

public sealed class PosCashMovementTicketPrinter(
    PosPrinterConfigurationStore configuration,
    IWindowsRenderedPrintJob renderedPrintJob,
    PosWorkstationIdentity? workstation = null)
{
    public Task PrintAsync(
        PosCashMovementTicket ticket,
        string? requestedFormat,
        CancellationToken cancellationToken)
    {
        if (ticket.DocumentId == Guid.Empty || ticket.Amount <= 0 ||
            ticket.Direction is not ("In" or "Out") ||
            string.IsNullOrWhiteSpace(ticket.ReasonName) ||
            string.IsNullOrWhiteSpace(ticket.ResponsibleName))
            throw new ArgumentException("El movimiento para imprimir no es válido.");

        var settings = configuration.LoadForPosPrinting();
        var format = requestedFormat ?? settings.PosOutputFormat;
        if (format is not (PrintTemplateFormats.Receipt or PrintTemplateFormats.HalfLetter or
                PrintTemplateFormats.HalfLegal or PrintTemplateFormats.Letter))
            throw new ArgumentException("El formato de impresión no es válido.", nameof(requestedFormat));
        var printerName = settings.InvoicePrinterForFormat(format);
        if ((format == PrintTemplateFormats.Receipt
                ? settings.ReceiptMode != PosPrinterModes.WindowsRaw
                : settings.OrderMode != OrderPrinterModes.WindowsPrint) ||
            string.IsNullOrWhiteSpace(printerName))
            throw new InvalidOperationException(
                "Configura la impresora de facturación para este formato antes de imprimir el movimiento.");

        var documentName = $"Movimiento-{ticket.DocumentId:N}";
        return renderedPrintJob.PrintAsync(
            printerName,
            documentName,
            RenderHtml(ticket, workstation, settings.ReceiptPaperWidthMillimeters, format),
            configuration.ReceiptOutputDirectory,
            format == PrintTemplateFormats.Receipt ? settings.ReceiptPaperWidthMillimeters : null,
            cancellationToken);
    }

    internal static byte[] RenderRaw(
        PosCashMovementTicket ticket,
        PosWorkstationIdentity? workstation,
        int width)
    {
        var columns = width == 58 ? 32 : width == 80 ? 42
            : throw new ArgumentOutOfRangeException(nameof(width));
        using var stream = new MemoryStream();
        Write(stream, [0x1B, 0x40, 0x1B, 0x61, 0x01]);
        Write(stream, [0x1D, 0x21, 0x10]);
        BoldLine(stream, workstation?.CompanyName ?? "Auraly");
        Write(stream, [0x1D, 0x21, 0x00]);
        BoldLine(stream, ticket.Direction == "In" ? "Entrada de dinero" : "Salida de dinero");
        var scope = Scope(
            workstation?.BusinessName,
            includeWarehouse: false,
            warehouseName: workstation?.WarehouseName);
        if (!string.IsNullOrWhiteSpace(scope))
            Wrapped(stream, scope, columns);
        Line(stream, new string('-', columns));
        Write(stream, [0x1B, 0x61, 0x00]);
        Wrapped(stream, $"Concepto: {ticket.ReasonName}", columns);
        if (!string.IsNullOrWhiteSpace(ticket.Reference))
            Wrapped(stream, $"Referencia: {ticket.Reference}", columns);
        if (!string.IsNullOrWhiteSpace(ticket.Notes))
            Wrapped(stream, $"Observacion: {ticket.Notes}", columns);
        Wrapped(stream, $"Responsable: {ticket.ResponsibleName}", columns);
        Line(stream, $"Fecha: {ticket.OccurredAt.ToLocalTime():dd/MM/yyyy HH:mm}");
        Line(stream, new string('-', columns));
        BoldLine(stream, Pair("Valor", Money(ticket.Amount), columns));
        for (var line = 0; line < 6; line++) Line(stream, string.Empty);
        Line(stream, "Firma: ______________________");
        Write(stream, EscPosThermalCommands.MinimumFeedAndPartialCut);
        return stream.ToArray();
    }

    internal static string RenderHtml(
        PosCashMovementTicket ticket,
        PosWorkstationIdentity? workstation,
        int paperWidthMillimeters,
        string format = PrintTemplateFormats.Receipt) =>
        RenderHtml(
            ticket,
            workstation,
            paperWidthMillimeters,
            ticket.Direction == "In"
                ? format == PrintTemplateFormats.Receipt
                    ? PosPrintTemplateCatalog.CashEntry : PosPrintTemplateCatalog.CashEntrySheet
                : format == PrintTemplateFormats.Receipt
                    ? PosPrintTemplateCatalog.CashExit : PosPrintTemplateCatalog.CashExitSheet,
            "1mm",
            "26mm",
            "6px",
            includeWarehouse: false,
            dashedAmount: true,
            separateResponsible: true,
            format: format);

    internal static string RenderHtmlV2(
        PosCashMovementTicket ticket,
        PosWorkstationIdentity? workstation,
        int paperWidthMillimeters) =>
        RenderHtml(
            ticket,
            workstation,
            paperWidthMillimeters,
            ticket.Direction == "In"
                ? PosPrintTemplateCatalog.CashEntryV2
                : PosPrintTemplateCatalog.CashExitV2,
            "1mm",
            "10mm",
            "6px",
            includeWarehouse: true,
            dashedAmount: false,
            separateResponsible: false);

    internal static string RenderHtmlV1(
        PosCashMovementTicket ticket,
        PosWorkstationIdentity? workstation,
        int paperWidthMillimeters) =>
        RenderHtml(
            ticket,
            workstation,
            paperWidthMillimeters,
            ticket.Direction == "In"
                ? PosPrintTemplateCatalog.CashEntryV1
                : PosPrintTemplateCatalog.CashExitV1,
            "2mm",
            "26mm",
            "10px",
            includeWarehouse: true,
            dashedAmount: false,
            separateResponsible: false);

    private static string RenderHtml(
        PosCashMovementTicket ticket,
        PosWorkstationIdentity? workstation,
        int paperWidthMillimeters,
        PosPrintTemplateVersion template,
        string bottomPadding,
        string signatureMargin,
        string footerMargin,
        bool includeWarehouse,
        bool dashedAmount,
        bool separateResponsible,
        string format = PrintTemplateFormats.Receipt)
    {
        if (format is not (PrintTemplateFormats.Receipt or PrintTemplateFormats.HalfLetter or
                PrintTemplateFormats.HalfLegal or PrintTemplateFormats.Letter) ||
            (format == PrintTemplateFormats.Receipt && paperWidthMillimeters is not (58 or 80)))
            throw new ArgumentOutOfRangeException(nameof(paperWidthMillimeters));
        var pageSize = format switch
        {
            PrintTemplateFormats.Receipt => $"{paperWidthMillimeters}mm auto",
            PrintTemplateFormats.HalfLetter => "215.9mm 139.7mm",
            PrintTemplateFormats.HalfLegal => "215.9mm 165.1mm",
            _ => "Letter portrait"
        };
        var sheet = format != PrintTemplateFormats.Receipt;
        var maxWidth = sheet ? "max-width:185mm;" : string.Empty;
        var bodyMargin = sheet ? "0 auto" : "0";
        var logoSource = workstation?.PrintLogoSource;
        var logo = string.IsNullOrWhiteSpace(logoSource)
            ? string.Empty
            : $"<img src=\"{Encode(logoSource)}\" alt=\"Logo\">";
        var companyName = workstation?.CompanyName ?? "Auraly";
        var scope = Scope(workstation?.BusinessName, includeWarehouse,
            workstation?.WarehouseName);
        var business = string.IsNullOrWhiteSpace(scope)
            ? string.Empty
            : $"<p class=\"scope\">{Encode(scope)}</p>";
        var reference = string.IsNullOrWhiteSpace(ticket.Reference)
            ? string.Empty
            : $"<p><strong>Referencia:</strong> {Encode(ticket.Reference)}</p>";
        var notes = string.IsNullOrWhiteSpace(ticket.Notes)
            ? string.Empty
            : $"<p><strong>Observación:</strong> {Encode(ticket.Notes)}</p>";
        var responsibleInDetails = separateResponsible
            ? string.Empty
            : $"<p><strong>Responsable:</strong> {Encode(ticket.ResponsibleName)}</p>";
        var responsibleBlock = separateResponsible
            ? $"<p class=\"responsible\"><strong>Responsable:</strong> {Encode(ticket.ResponsibleName)}</p>"
            : string.Empty;
        var responsibleStyle = separateResponsible
            ? ".responsible{margin:8px 0;padding-top:7px;border-top:1px dashed #999}"
            : string.Empty;
        var amountBorder = dashedAmount ? "dashed" : "solid";
        var html = $$"""
<!doctype html><html lang="es"><head><meta charset="utf-8"><title>Movimiento de caja</title><style>@page{size:{{pageSize}};margin:{{(sheet ? "10mm" : "3mm")}}}*{box-sizing:border-box}body{width:{{(sheet ? "auto" : $"{paperWidthMillimeters}mm")}};{{maxWidth}}margin:{{bodyMargin}};padding:5mm 3mm {{bottomPadding}} 2mm;font:{{(sheet ? "12px/1.45" : "10px/1.4")}} Arial,sans-serif;color:#111}header{text-align:center;border-bottom:1px dashed #555;padding-bottom:8px}img{display:block;max-width:48mm;max-height:18mm;object-fit:contain;margin:0 auto 3mm}h1{font-size:19px;margin:3px;font-weight:800;text-transform:uppercase}h2{font-size:12px;margin:6px 0 3px;font-weight:800;text-transform:uppercase}.scope{margin:2px 0}.detail{font-size:12px;line-height:1.5;overflow-wrap:anywhere}.detail p{margin:6px 0}{{responsibleStyle}}.amount{display:flex;justify-content:space-between;border-block:2px {{amountBorder}} #111;padding:8px 0;margin:12px 0 0;font-size:14px;font-weight:800}.signature{margin-top:{{signatureMargin}};border-top:1px solid #111;text-align:center;padding-top:3px}</style></head><body><header>{{logo}}<h1>{{Encode(companyName)}}</h1><h2>{{(ticket.Direction == "In" ? "Entrada de dinero" : "Salida de dinero")}}</h2>{{business}}</header>{{responsibleBlock}}<div class="detail"><p><strong>Concepto:</strong> {{Encode(ticket.ReasonName)}}</p>{{reference}}{{notes}}{{responsibleInDetails}}<p><strong>Fecha:</strong> {{ticket.OccurredAt.ToLocalTime():dd/MM/yyyy HH:mm}}</p></div><div class="amount"><span>Valor</span><span>{{Money(ticket.Amount)}}</span></div><div class="signature">Firma</div></body></html>
""";
        return html
            .Replace(
                "</style>",
                $".platform-footer{{margin-top:{footerMargin};text-align:center;font:700 12px/1.4 Arial,sans-serif}}</style>",
                StringComparison.Ordinal)
            .Replace(
                "</body>",
                "<footer class=\"platform-footer\">www.auralyapp.co</footer></body>",
                StringComparison.Ordinal)
            .Replace(
                "<html lang=\"es\">",
                $"<html lang=\"es\" data-auraly-report=\"{template.Code}\" data-auraly-report-version=\"{template.Version}\"{(sheet ? $" data-auraly-format=\"{format}\"" : string.Empty)}>",
                StringComparison.Ordinal);
    }

    private static string Money(decimal value) =>
        value.ToString("C0", CultureInfo.GetCultureInfo("es-CO"));
    private static string Encode(string value) => WebUtility.HtmlEncode(value);
    private static string Scope(
        string? businessName,
        bool includeWarehouse,
        string? warehouseName)
    {
        var business = string.IsNullOrWhiteSpace(businessName) ? null : $"Sede: {businessName}";
        var warehouse = includeWarehouse && !string.IsNullOrWhiteSpace(warehouseName)
            ? warehouseName
            : null;
        return string.Join(" - ", new[] { business, warehouse }.Where(value => value is not null));
    }
    private static string Pair(string label, string value, int columns)
    {
        var available = Math.Max(1, columns - value.Length);
        return label[..Math.Min(label.Length, available)].PadRight(available) + value;
    }
    private static void Wrapped(Stream stream, string value, int columns)
    {
        var text = Normalize(value);
        for (var offset = 0; offset < text.Length; offset += columns)
            Line(stream, text.Substring(offset, Math.Min(columns, text.Length - offset)));
        if (text.Length == 0) Line(stream, string.Empty);
    }
    private static void Line(Stream stream, string value)
    {
        Write(stream, Encoding.ASCII.GetBytes(Normalize(value)));
        stream.WriteByte(0x0A);
    }
    private static void BoldLine(Stream stream, string value)
    {
        Write(stream, [0x1B, 0x45, 0x01]);
        Line(stream, value);
        Write(stream, [0x1B, 0x45, 0x00]);
    }
    private static string Normalize(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormD);
        return new string(normalized.Where(character =>
            CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            .Select(character => character <= 0x7F ? character : '?').ToArray())
            .Normalize(NormalizationForm.FormC);
    }
    private static void Write(Stream stream, ReadOnlySpan<byte> bytes) => stream.Write(bytes);
}
