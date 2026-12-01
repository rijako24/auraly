using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text.Json;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;

namespace Auraly.Pos.Edge.Host;

internal sealed record PosWindowsServiceConfiguration(
    string ApiUrl, string Version, int WebPort, int EdgePort)
{
    internal static PosWindowsServiceConfiguration Read(string installationDirectory)
    {
        var settings = JsonSerializer.Deserialize<PosWindowsServiceConfiguration>(
            File.ReadAllText(Path.Combine(installationDirectory, "desktopsettings.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (settings is null ||
            !Uri.TryCreate(settings.ApiUrl, UriKind.Absolute, out var api) ||
            (api.Scheme != Uri.UriSchemeHttps && !(api.Scheme == Uri.UriSchemeHttp && api.IsLoopback)) ||
            !string.IsNullOrEmpty(api.UserInfo) || !string.IsNullOrEmpty(api.Fragment) ||
            !string.IsNullOrEmpty(api.Query) || string.IsNullOrWhiteSpace(settings.Version) ||
            settings.WebPort is < 1024 or > 65535 || settings.EdgePort is < 1024 or > 65535 ||
            settings.WebPort == settings.EdgePort)
            throw new InvalidDataException("La configuración instalada del POS no es válida.");
        return settings with { ApiUrl = settings.ApiUrl.TrimEnd('/') };
    }

    internal string[] EdgeArguments(string dataDirectory) =>
    [
        $"--PosEdge:Url=http://127.0.0.1:{EdgePort}",
        $"--PosEdge:AllowedOrigin=http://127.0.0.1:{WebPort}",
        $"--PosEdge:ServerUrl={ApiUrl}",
        $"--PosEdge:DatabasePath={Path.Combine(dataDirectory, "auraly-pos.db")}",
        $"--PosEdge:SecretKeyDirectory={Path.Combine(dataDirectory, "keys")}",
        $"--PosEdge:EnrollmentPackagePath={Path.Combine(dataDirectory, "enrollment.protected")}"
    ];

    internal void BindLocalStorage(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        var marker = Path.Combine(dataDirectory, "environment.txt");
        if (File.Exists(marker))
        {
            if (!string.Equals(File.ReadAllText(marker), ApiUrl, StringComparison.Ordinal))
                throw new InvalidOperationException("El almacén del POS pertenece a otro ambiente.");
        }
        else
        {
            if (File.Exists(Path.Combine(dataDirectory, "auraly-pos.db")) ||
                File.Exists(Path.Combine(dataDirectory, "enrollment.protected")))
                throw new InvalidOperationException(
                    "El almacén existente del POS no identifica su ambiente. Revisa el estado local antes de iniciar el servicio.");
            using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(file);
            writer.Write(ApiUrl);
        }
    }
}

internal static class PosWindowsServiceStorage
{
    public static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Auraly", "PosEdge");
}

public sealed class PosEdgeHostRestart(IHostApplicationLifetime lifetime)
{
    private int requested;
    internal bool WasRequested => Volatile.Read(ref requested) != 0;

    internal void Request()
    {
        if (Interlocked.Exchange(ref requested, 1) == 0)
            lifetime.StopApplication();
    }
}

[SupportedOSPlatform("windows")]
internal static class PosWindowsService
{
    internal static void ConfigureLogging(ILoggingBuilder logging) =>
        logging.AddEventLog(options => options.SourceName = PosDesktopChannel.ServiceName);

    public static async Task RunAsync()
    {
        if (!WindowsServiceHelpers.IsWindowsService())
            throw new InvalidOperationException("Inicia Auraly POS Edge desde los servicios de Windows.");

        var installation = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        var expectedInstallation = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Auraly");
        if (!string.Equals(installation, expectedInstallation, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("El servicio POS debe ejecutarse desde la instalación protegida de Auraly.");
        var configuration = PosWindowsServiceConfiguration.Read(installation);
        var dataDirectory = PosWindowsServiceStorage.DirectoryPath;
        configuration.BindLocalStorage(dataDirectory);

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddWindowsService(options => options.ServiceName = PosDesktopChannel.ServiceName);
        ConfigureLogging(builder.Logging);
        builder.Services.RemoveAll<IHostLifetime>();
        builder.Services.AddSingleton<IHostLifetime, PosWindowsServiceLifetime>();
        builder.Services.AddSingleton(configuration);
        builder.Services.AddSingleton<PosDesktopSessions>();
        builder.Services.AddSingleton<PosResumeSignal>();
        builder.Services.AddHostedService<PosDesktopPipe>();
        using var service = builder.Build();
        var stopping = service.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var sessions = service.Services.GetRequiredService<PosDesktopSessions>();
        var resume = service.Services.GetRequiredService<PosResumeSignal>();
        try
        {
            await service.StartAsync(stopping);
            // Enrollment and revocation already stop the Edge host. Keep the
            // service and desktop channel alive while replacing that same host.
            while (!stopping.IsCancellationRequested)
            {
                var edge = PosEdgeHostApplication.Build(configuration.EdgeArguments(dataDirectory), sessions, resume);
                var restart = edge.Services.GetRequiredService<PosEdgeHostRestart>();
                await edge.RunAsync(stopping);
                if (!stopping.IsCancellationRequested && !restart.WasRequested)
                    throw new InvalidOperationException("El host local del POS se detuvo inesperadamente.");
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception error)
        {
            service.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(PosWindowsService))
                .LogCritical(error, "El servicio POS Edge se detuvo por un error del runtime.");
            // Let Windows apply the configured recovery actions to this fatal failure.
            Environment.Exit(1);
        }
        finally
        {
            await service.StopAsync();
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class PosWindowsServiceLifetime : WindowsServiceLifetime
{
    private readonly PosResumeSignal resume;

    public PosWindowsServiceLifetime(IHostEnvironment environment,
        IHostApplicationLifetime lifetime, ILoggerFactory logger,
        IOptions<HostOptions> host, IOptions<WindowsServiceLifetimeOptions> options, PosResumeSignal resume)
        : base(environment, lifetime, logger, host, options)
    {
        this.resume = resume;
        CanHandlePowerEvent = true;
    }

    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        if (powerStatus == PowerBroadcastStatus.ResumeAutomatic) resume.Notify();
        return base.OnPowerEvent(powerStatus);
    }
}
