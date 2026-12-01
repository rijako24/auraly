using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Auraly.Pos.Edge.Infrastructure;

public static class PosRenderedPrintProcess
{
    public static async Task PrintAsync(
        string desktopPath, string printerName, string documentName, string html,
        string outputDirectory, int? paperWidthMillimeters, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("La impresión local renderizada requiere Windows.");
        if (!File.Exists(desktopPath))
            throw new InvalidOperationException("No se encontró el adaptador local de impresión de Auraly.");

        Directory.CreateDirectory(outputDirectory);
        var fileName = string.Concat(documentName.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '-' : character));
        var target = Path.Combine(outputDirectory, $"{fileName}-{Guid.NewGuid():N}.html");
        await File.WriteAllTextAsync(target, html, new UTF8Encoding(false), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(desktopPath)
            {
                WorkingDirectory = Path.GetDirectoryName(desktopPath)!,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add("--print-html");
        process.StartInfo.ArgumentList.Add(Path.GetFullPath(target));
        process.StartInfo.ArgumentList.Add("--printer");
        process.StartInfo.ArgumentList.Add(printerName);
        if (paperWidthMillimeters is int paperWidth)
        {
            process.StartInfo.ArgumentList.Add("--paper-width-mm");
            process.StartInfo.ArgumentList.Add(paperWidth.ToString(CultureInfo.InvariantCulture));
        }

        if (!process.Start())
            throw new IOException("No fue posible iniciar la impresión local.");
        await WaitForExitAsync(process, cancellationToken);
        if (process.ExitCode != 0)
            throw new IOException($"La impresora '{printerName}' no pudo completar el trabajo.");
    }

    public static async Task WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // A printer dialog must not outlive the application or its request.
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            throw;
        }
    }
}
