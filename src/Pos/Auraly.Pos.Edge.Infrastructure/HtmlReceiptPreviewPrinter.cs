using System.Diagnostics;
using System.Text;
using Auraly.Contracts.Sales;
using Auraly.Pos.Printing;

namespace Auraly.Pos.Edge.Infrastructure;

public interface IReceiptPreviewLauncher
{
    Task OpenAsync(string absolutePath, CancellationToken cancellationToken = default);
}

public sealed class ShellReceiptPreviewLauncher : IReceiptPreviewLauncher
{
    public Task OpenAsync(
        string absolutePath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "The local receipt preview requires a desktop operating system.");

        Process.Start(new ProcessStartInfo
        {
            FileName = Path.GetFullPath(absolutePath),
            UseShellExecute = true
        });

        return Task.CompletedTask;
    }
}

public sealed class HtmlReceiptPreviewRenderer
{
    public string Render(PosReceipt receipt, int? templateVersion = null, bool autoPrint = true,
        bool directThermal = false)
    {
        var document = receipt.ToPrintDocument();
        var cameraUrl = directThermal && PosSaleDocumentTypes.IsFiscal(document.DocumentType)
            ? ThermalCameraUrl(document.QrPayload, document.Cufe)
            : null;
        if (cameraUrl is not null)
            document = document with { QrPayload = cameraUrl };

        return new SalesReceiptHtmlRenderer().Render(document,
            receipt.PaperWidthMillimeters, receipt.BusinessName, templateVersion, autoPrint,
            compactQr: cameraUrl is not null);
    }

    private static string? ThermalCameraUrl(string? fiscalPayload, string? cufe)
    {
        var separator = fiscalPayload?.LastIndexOf('\n') ?? -1;
        if (separator <= 0 || string.IsNullOrWhiteSpace(cufe) ||
            !Uri.TryCreate(fiscalPayload![(separator + 1)..], UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            url.Host is not ("catalogo-vpfe.dian.gov.co" or "catalogo-vpfe-hab.dian.gov.co") ||
            !url.AbsolutePath.Equals("/document/searchqr", StringComparison.OrdinalIgnoreCase) ||
            url.Query != $"?documentkey={cufe}" || url.Fragment.Length != 0)
            return null;

        // Keep the official URL actionable for a phone camera. A reversible
        // fragment carries the original fiscal fields without sending them to DIAN.
        var fiscalFields = fiscalPayload![..separator].TrimEnd('\r');
        return url.AbsoluteUri + "#" + Uri.EscapeDataString(fiscalFields);
    }
}

public sealed class HtmlReceiptPreviewPrinter(
    string outputDirectory,
    HtmlReceiptPreviewRenderer renderer,
    IReceiptPreviewLauncher launcher) : IPosReceiptPrinter
{
    public async Task PrintAsync(
        PosReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new InvalidOperationException(
                "A receipt preview output directory must be configured.");

        var directory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, $"{receipt.PrintJobId:N}.html");
        var temporary = Path.Combine(
            directory,
            $".{receipt.PrintJobId:N}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(
                temporary,
                renderer.Render(receipt),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }

        await launcher.OpenAsync(target, cancellationToken);
    }
}
