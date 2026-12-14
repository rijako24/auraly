using System.Globalization;
using System.Net;
using System.Text;
using Auraly.Contracts.Dispatching;
using Auraly.BuildingBlocks.Domain.Time;

namespace Auraly.Pos.Printing;

public static class DispatchClosureReceiptRenderer
{
    public static string RenderHtml(DispatchExecutionDetail dispatch, TimeZoneInfo timeZone,
        string? companyName = null, int paperWidthMillimeters = 80, string format = "Receipt",
        bool finalSettlement = false, string? logoUrl = null, string? identificationNumber = null)
    {
        if (paperWidthMillimeters is not (58 or 80)) throw new ArgumentOutOfRangeException(nameof(paperWidthMillimeters));
        var closure = dispatch.Settlement ?? throw new InvalidOperationException("El despacho todavía no tiene una declaración guardada.");
        var at = (finalSettlement ? closure.ReceivedAt : closure.TransporterClosedAt)
            ?? throw new InvalidOperationException("El cierre no conserva su fecha.");
        var template = finalSettlement ? PosPrintTemplateCatalog.DispatchSettlement :
            closure.ReceiptTemplateVersion switch
            {
                1 => PosPrintTemplateCatalog.DispatchClosureV1,
                2 => PosPrintTemplateCatalog.DispatchClosureV2,
                DispatchSettlementSummary.CurrentReceiptTemplateVersion => PosPrintTemplateCatalog.DispatchClosure,
                _ => throw new InvalidOperationException("La versión del cierre de despacho no está disponible.")
            };
        var title = finalSettlement ? "Liquidación de despacho" : "Cierre de despacho";
        var date = BusinessCalendar.InZone(at, timeZone).ToString("dd/MM/yyyy HH:mm zzz", CultureInfo.InvariantCulture);
        var page = format switch
        {
            // The printer supplies the roll size. The body below supplies the printable width.
            "Receipt" => "auto",
            "HalfLetter" => "215.9mm 139.7mm",
            "HalfLegal" => "215.9mm 165.1mm",
            "Letter" => "Letter portrait",
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
        var thermal = format == "Receipt";
        var margin = thermal ? 3 : 9;
        var contentWidth = thermal ? $"{paperWidthMillimeters - 6}mm" : "100%";
        if (!finalSettlement && template.Version is 1 or 2)
            return RenderLegacy(dispatch, closure, timeZone, companyName, at, template, page, margin, contentWidth);
        var logo = Uri.TryCreate(logoUrl, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? $"<img class=\"logo\" src=\"{Encode(uri.AbsoluteUri)}\" alt=\"\">" : "";
        var report = finalSettlement ? FinalReport(dispatch, closure) : closure.DeclarationReport
            ?? throw new InvalidOperationException("El cierre no conserva el detalle declarado.");
        var details = PaymentReport(report, closure, finalSettlement);
        return $$"""
            <!doctype html><html lang="es" data-auraly-report="{{template.Code}}" data-auraly-report-version="{{template.Version}}">
            <head><meta charset="utf-8"><title>{{title}}</title>
            <style>
              @page{size:{{page}};margin:{{margin}}mm}*{box-sizing:border-box}
              body{width:{{contentWidth}};margin:auto;font:{{(thermal ? "10" : "12")}}px/1.35 Arial,sans-serif;color:#111}
              header{text-align:center;border-bottom:1px solid;padding-bottom:8px}.logo{max-width:65%;max-height:66px}
              h1{font-size:1.25em;margin:2px 0}h2{font-size:1.12em;margin:12px 0 3px;break-after:avoid}
              p{margin:5px 0;overflow-wrap:anywhere}table{width:100%;border-collapse:collapse;table-layout:fixed}
              thead{display:table-header-group}tr{break-inside:avoid}
              th,td{text-align:left;border-bottom:1px solid #ccc;padding:3px 2px;overflow-wrap:anywhere}
              td:last-child,th:last-child{text-align:right;font-variant-numeric:tabular-nums}
              .payments th:first-child{width:26%}.payments th:last-child{width:34%}
              .meta{margin:8px 0}.signatures{display:flex;gap:12px;break-inside:avoid;margin-top:28px}
              .signatures span{flex:1;border-top:1px solid;padding-top:4px}
            </style></head><body>
            <header>{{logo}}<h1>{{Encode(companyName ?? "")}}</h1>{{Encode(identificationNumber ?? "")}}
              <h2>{{title}}</h2><strong>{{Encode(dispatch.DispatchNumber)}}</strong></header>
            <div class="meta"><p>Transportador <strong>{{Encode(dispatch.DriverName)}}</strong></p>
            <p>Placa {{Encode(dispatch.VehiclePlate ?? "Sin placa registrada")}}</p>
            <p>Despacho {{dispatch.ScheduledDate:dd/MM/yyyy}} · {{dispatch.Documents.Count}} documentos</p>
            <p>{{title}} {{Encode(date)}}</p></div>
            {{details}}
            {{(finalSettlement && !string.IsNullOrWhiteSpace(closure.ReviewNotes) ? $"<h2>Observaciones</h2><p>{Encode(closure.ReviewNotes)}</p>" : "")}}
            <div class="signatures"><span>Transportador</span>{{(finalSettlement ? "<span>Recibido por</span>" : "")}}</div>
            </body></html>
            """;
    }

    private static string RenderLegacy(DispatchExecutionDetail dispatch, DispatchSettlementSummary closure,
        TimeZoneInfo timeZone, string? companyName, DateTimeOffset at, PosPrintTemplateVersion template,
        string page, int margin, string contentWidth)
    {
        var date = BusinessCalendar.InZone(at,timeZone).ToString("dd/MM/yyyy HH:mm zzz", CultureInfo.InvariantCulture);
        var identification = template.Version == 1
            ? $"<p>Transportador: {Encode(dispatch.DriverName)}<br>Usuario: {closure.TransporterClosedBy}<br>Fecha: {Encode(date)}<br>Zona: {Encode(timeZone.Id)}</p>"
            : $"<p>Transportador: {Encode(dispatch.DriverName)}<br>Placa: {Encode(string.IsNullOrWhiteSpace(dispatch.VehiclePlate) ? "Sin placa registrada" : dispatch.VehiclePlate)}<br>Fecha del despacho: {dispatch.ScheduledDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}<br>Documentos: {dispatch.Documents.Count.ToString(CultureInfo.InvariantCulture)}<br>Fecha de cierre: {Encode(date)}<br>Zona: {Encode(timeZone.Id)}</p>";
        // The driver's receipt deliberately contains declared amounts only. Reprinting
        // never runs closure, reconciliation, inventory or accounting commands.
        return $$"""
            <!doctype html><html lang="es" data-auraly-report="{{template.Code}}" data-auraly-report-version="{{template.Version}}"><head><meta charset="utf-8"><title>Cierre de despacho</title>
            <style>@page{size:{{page}};margin:{{margin}}mm}*{box-sizing:border-box}body{width:{{contentWidth}};margin:auto;font:12px/1.4 ui-monospace,Consolas,monospace;color:#111}h1{font:800 17px/1.2 Arial,sans-serif}h2{font-size:14px}header{text-align:center;border-bottom:1px dashed;padding-bottom:8px}p{overflow-wrap:anywhere}table{width:100%;border-collapse:collapse}td{padding:8px 0;border-bottom:1px dashed #999}td:last-child{text-align:right;font-weight:bold}.note{border:1px solid;padding:8px;margin-top:12px}</style></head><body>
            <header>{{(string.IsNullOrWhiteSpace(companyName)?"":$"<h1>{Encode(companyName)}</h1>")}}<h2>Cierre de despacho</h2><strong>{{Encode(dispatch.DispatchNumber)}}</strong></header>
            {{identification}}
            <h2>Valores declarados</h2><table><tbody><tr><td>Efectivo</td><td>{{LegacyMoney(closure.DeclaredCash)}}</td></tr><tr><td>Tarjetas</td><td>{{LegacyDeclared(closure.DeclaredCard)}}</td></tr><tr><td>Transferencias</td><td>{{LegacyDeclared(closure.DeclaredTransfer)}}</td></tr></tbody></table>
            <p class="note">Declaración guardada. La recepción y validación administrativa se consultan en Cierres de caja.</p></body></html>
            """;
    }

    private static string LegacyMoney(decimal value) => Encode(value.ToString("C0", CultureInfo.GetCultureInfo("es-CO")));
    private static string LegacyDeclared(decimal? value) => value is decimal amount ? LegacyMoney(amount) : "No declarado";

    private static DispatchDeclarationReport FinalReport(DispatchExecutionDetail dispatch, DispatchSettlementSummary closure) =>
        new(closure.GrossCash, closure.CardTotal, closure.DepositTotal, closure.RemainingCreditTotal,
            closure.PreviouslyCollectedTotal, closure.ReturnTotal, closure.UndeliveredTotal, closure.DispatchTotal,
            dispatch.Documents.SelectMany(document => document.Payments
                .Where(payment => payment.ApplicationType is "InvoicePayment" or "CreditAdvance")
                .Select(payment => new DispatchClosureReceiptPayment(document.FiscalNumber ?? document.DocumentNumber,
                    document.CustomerName, payment.PaymentMethod ?? "", payment.FormName, payment.Amount, payment.PaymentMethodId))).ToArray());

    private static string PaymentReport(DispatchDeclarationReport report, DispatchSettlementSummary closure, bool finalSettlement)
    {
        var html = new StringBuilder();
        var forms = report.Payments.GroupBy(row => (row.Method, row.PaymentMethodId, Name: FormLabel(row)))
            .OrderBy(group => group.Key.Method, StringComparer.Ordinal).ThenBy(group => group.Key.Name, StringComparer.Ordinal)
            .ThenBy(group => group.Key.PaymentMethodId).ToArray();
        foreach (var form in forms)
        {
            html.Append($"<h2>{Encode(form.Key.Name)}</h2><table class=\"payments\"><thead><tr><th>Documento</th><th>Cliente</th><th>Valor</th></tr></thead><tbody>");
            foreach (var row in form)
                html.Append($"<tr><td>{Encode(row.DocumentNumber)}</td><td>{Encode(row.Customer)}</td><td>{Money(row.Amount)}</td></tr>");
            html.Append($"<tr><th colspan=\"2\">Subtotal</th><td>{Money(form.Sum(row => row.Amount))}</td></tr></tbody></table>");
        }
        html.Append("<h2>Resumen</h2><table><tbody>");
        foreach (var form in forms) html.Append(Row(form.Key.Name, form.Sum(row => row.Amount)));
        html.Append(Row("Total de documentos", report.Total));
        html.Append(Row("Recaudo registrado", report.Cash + report.Card + report.Transfer));
        if (report.RemainingCredit != 0) html.Append(Row("Cartera pendiente", report.RemainingCredit));
        if (report.PreviouslyCollected != 0) html.Append(Row("Pagado fuera del despacho", report.PreviouslyCollected));
        if (report.Returns != 0) html.Append(Row("Devoluciones", report.Returns));
        if (report.Undelivered != 0) html.Append(Row("No entregados", report.Undelivered));
        if (finalSettlement && closure.ApprovedCashExpenses != 0) html.Append(Row("Gastos aprobados", closure.ApprovedCashExpenses));
        html.Append("</tbody></table><h2>Conciliación del cierre</h2>");
        html.Append(Difference("Efectivo", finalSettlement ? closure.ExpectedCash : report.Cash,
            finalSettlement ? closure.CashReceived : closure.DeclaredCash, finalSettlement ? "Recibido" : "Declarado"));
        html.Append(Difference("Tarjetas", report.Card, closure.DeclaredCard, "Declarado"));
        html.Append(Difference("Transferencias", report.Transfer, closure.DeclaredTransfer, "Declarado"));
        return html.ToString();
    }

    private static string Difference(string label, decimal expected, decimal? counted, string countedLabel)
    {
        var difference = counted - expected;
        return $"<h2>{Encode(label)}</h2><table><tbody>{Row("Esperado", expected)}" +
            $"<tr><td>{countedLabel}</td><td>{Declared(counted)}</td></tr>" +
            (difference is decimal value ? Row(value < 0 ? "Faltante" : value > 0 ? "Sobrante" : "Diferencia", Math.Abs(value)) : "") +
            "</tbody></table>";
    }

    private static string Row(string label, decimal value) => $"<tr><td>{Encode(label)}</td><td>{Money(value)}</td></tr>";

    private static string FormLabel(DispatchClosureReceiptPayment payment)
    {
        var method = MethodLabel(payment.Method);
        if (string.IsNullOrWhiteSpace(payment.Form)) return method;
        return payment.Method is "DebitCard" or "CreditCard" && payment.Form != method
            ? $"{payment.Form} · {method}" : payment.Form;
    }

    private static string MethodLabel(string method) => method switch
    {
        "Cash" => "Efectivo",
        "Transfer" => "Transferencia",
        "DebitCard" => "Tarjeta débito",
        "CreditCard" => "Tarjeta crédito",
        _ => method
    };

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
    private static string Money(decimal value) => Encode(value.ToString(value == decimal.Truncate(value) ? "C0" : decimal.Round(value, 2) == value ? "C2" : "C4", CultureInfo.GetCultureInfo("es-CO")));
    private static string Declared(decimal? value) => value.HasValue ? Money(value.Value) : "No declarado";
}
