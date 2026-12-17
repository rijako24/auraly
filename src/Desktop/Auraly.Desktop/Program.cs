using System.Diagnostics;
using System.ComponentModel;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Auraly.Desktop;

internal sealed record DesktopConfiguration(
    string ApiUrl,
    string Version = "0.0.0-dev",
    int WebPort = 47830,
    int EdgePort = 47831,
    string PublisherCertificateThumbprint = "");

internal static class Program
{
    internal static string DesktopExitSignalName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return $@"Local\Auraly.Desktop.Exit.{identity.User?.Value}";
        }
    }

    internal static string DataDirectory { get; } = ResolveDataDirectory();

    private static string ResolveDataDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("AURALY_POS_DATA_DIRECTORY");
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auraly", "PosEdge")
            : Path.GetFullPath(configured);
    }

    private static readonly List<Process> Children = [];
    private static readonly AuralyChildProcessJob ChildProcessJob = new();
    private static readonly CancellationTokenSource Shutdown = new();

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (AuralyRenderedPrintCommand.TryParse(args, out var printCommand))
            return AuralyRenderedPrintRunner.Run(printCommand);
        if (args is ["--tray"])
            return RunServiceTray();

        var defaultDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Auraly", "PosEdge");
        var mutexName = "Local\\Auraly.Desktop";
        if (!string.Equals(DataDirectory.TrimEnd(Path.DirectorySeparatorChar), defaultDirectory,
                StringComparison.OrdinalIgnoreCase))
            mutexName += "." + Convert.ToHexString(SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(DataDirectory.TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant())));
        using var mutex = new Mutex(true, mutexName, out var first);
        if (!first) return 0;

        AppDomain.CurrentDomain.ProcessExit += (_, _) => StopChildren();
        Console.CancelKeyPress += (_, args) =>
        {
            args.Cancel = true;
            Shutdown.Cancel();
        };

        try
        {
            var configuration = LoadConfiguration(AppContext.BaseDirectory);
            var installed = IsInstalledDesktop();
            using var exitSignal = installed
                ? new EventWaitHandle(false, EventResetMode.AutoReset, DesktopExitSignalName)
                : null;
            using var context = new AuralyDesktopApplicationContext(
                AppContext.BaseDirectory,
                configuration,
                Shutdown,
                installed);
            using var ui = installed ? new WindowsFormsSynchronizationContext() : null;
            var registration = exitSignal is null ? null : ThreadPool.RegisterWaitForSingleObject(
                exitSignal, (_, _) =>
                {
                    if (Shutdown.IsCancellationRequested) return;
                    try { ui!.Post(_ => context.RequestExit(), null); }
                    catch (InvalidAsynchronousStateException) when (Shutdown.IsCancellationRequested) { }
                    catch (InvalidOperationException) when (Shutdown.IsCancellationRequested) { }
                }, null,
                Timeout.Infinite, executeOnlyOnce: true);
            try
            {
                if (installed) StartServiceTray();
                System.Windows.Forms.Application.Run(context);
            }
            finally
            {
                Shutdown.Cancel();
                registration?.Unregister(null);
            }
        }
        finally
        {
            StopChildren();
        }
        return 0;
    }

    private static int RunServiceTray()
    {
        if (!IsInstalledDesktop()) return 1;
        using var mutex = new Mutex(true, "Local\\Auraly.ServiceTray", out var first);
        if (!first) return 0;
        using var tray = new AuralyServiceTray(LoadConfiguration(AppContext.BaseDirectory), DesktopExitSignalName);
        tray.Show();
        System.Windows.Forms.Application.Run(tray);
        return 0;
    }

    private static bool IsInstalledDesktop() => string.Equals(
        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Auraly"),
        StringComparison.OrdinalIgnoreCase);

    private static void StartServiceTray()
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Auraly.Desktop.exe"))
                { UseShellExecute = true };
            start.ArgumentList.Add("--tray");
            using var process = Process.Start(start);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning("No se pudo iniciar el indicador del servicio POS ({0}).", error.GetType().Name);
        }
    }

    internal static DesktopConfiguration LoadConfiguration(string root)
    {
        var path = Path.Combine(root, "desktopsettings.json");
        var value = JsonSerializer.Deserialize<DesktopConfiguration>(
            File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (value is null ||
            !Uri.TryCreate(value.ApiUrl, UriKind.Absolute, out _) ||
            !AuralyReleaseVersion.TryParse(value.Version, out _) ||
            (!string.IsNullOrWhiteSpace(value.PublisherCertificateThumbprint) &&
             (value.PublisherCertificateThumbprint.Length != 40 ||
              !value.PublisherCertificateThumbprint.All(Uri.IsHexDigit))))
        {
            throw new InvalidOperationException(
                "desktopsettings.json must contain a valid ApiUrl and Version.");
        }

        return value;
    }

    internal static Process StartWeb(
        string root,
        DesktopConfiguration configuration,
        string data,
        string origin)
    {
        var info = new ProcessStartInfo(
            Path.Combine(root, "runtime", "node.exe"))
        {
            WorkingDirectory = Path.Combine(root, "web"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add(Path.Combine(root, "web", "server.js"));
        info.Environment["NODE_ENV"] = "production";
        info.Environment["AURALY_DESKTOP_LOCAL"] = "true";
        info.Environment["HOSTNAME"] = "127.0.0.1";
        info.Environment["PORT"] = configuration.WebPort.ToString();
        info.Environment["NODE_EXTRA_CA_CERTS"] =
            WriteSystemCertificateBundle(data);
        var backendUrl = $"{configuration.ApiUrl.TrimEnd('/')}/api";
        info.Environment["AURALY_API_URL"] = backendUrl;
        info.Environment["NEXT_PUBLIC_API_URL"] = backendUrl;
        return StartLogged(info, "web", origin);
    }

    internal static string WriteSystemCertificateBundle(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        var destination = Path.Combine(dataDirectory, "windows-trusted-roots.pem");
        var certificates = new Dictionary<string, byte[]>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            using var store = new X509Store(StoreName.Root, location);
            store.Open(OpenFlags.ReadOnly);
            foreach (var certificate in store.Certificates)
            {
                certificates.TryAdd(certificate.Thumbprint, certificate.RawData);
            }
        }

        if (certificates.Count == 0)
        {
            throw new InvalidOperationException(
                "Windows did not provide trusted certificates for the local web runtime.");
        }

        var pem = string.Join(
            Environment.NewLine,
            certificates.Values.Select(certificate =>
                PemEncoding.WriteString("CERTIFICATE", certificate)));
        File.WriteAllText(destination, pem);
        return destination;
    }

    internal static void StopStaleLocalComponents(string root)
    {
        var expectedPaths = new[]
        {
            Path.Combine(root, "runtime", "node.exe")
        };

        foreach (var expectedPath in expectedPaths)
        {
            var processName = Path.GetFileNameWithoutExtension(expectedPath);
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    string? actualPath;
                    try
                    {
                        actualPath = process.MainModule?.FileName;
                    }
                    catch (Win32Exception)
                    {
                        continue;
                    }
                    catch (InvalidOperationException)
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(actualPath) ||
                        !string.Equals(
                            Path.GetFullPath(expectedPath),
                            Path.GetFullPath(actualPath),
                            StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(10_000))
                        throw new TimeoutException(
                            $"The stale local component did not stop: {expectedPath}.");
                }
            }
        }
    }

    private static Process StartLogged(
        ProcessStartInfo info,
        string component,
        string identity)
    {
        var process = Process.Start(info)
            ?? throw new InvalidOperationException($"Could not start {identity}.");
        var logDirectory = Path.Combine(DataDirectory, "logs");
        Directory.CreateDirectory(logDirectory);
        _ = PumpAsync(
            process.StandardOutput,
            Path.Combine(logDirectory, $"{component}.log"),
            Shutdown.Token);
        _ = PumpAsync(
            process.StandardError,
            Path.Combine(logDirectory, $"{component}-error.log"),
            Shutdown.Token);
        return process;
    }

    private static async Task PumpAsync(
        StreamReader reader,
        string target,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            await File.AppendAllTextAsync(
                target,
                $"{DateTimeOffset.Now:O} {line}{Environment.NewLine}",
                cancellationToken);
        }
    }

    internal static async Task WaitUntilReadyAsync(
        string url,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
            { Timeout = TimeSpan.FromSeconds(2) };
        if (headers is not null)
            foreach (var header in headers)
                client.DefaultRequestHeaders.Add(header.Key, header.Value);
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await client.GetAsync(url, cancellationToken);
                if (response.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            await Task.Delay(300, cancellationToken);
        }

        throw new TimeoutException($"The local component did not answer at {url}.");
    }

    internal static void RegisterChild(Process process)
    {
        try
        {
            ChildProcessJob.Add(process);
            Children.Add(process);
        }
        catch
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            finally
            {
                process.Dispose();
            }
            throw;
        }
    }

    internal static void StopChildren()
    {
        foreach (var process in Children.ToArray())
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }
        Children.Clear();
        ChildProcessJob.Dispose();
    }

}
