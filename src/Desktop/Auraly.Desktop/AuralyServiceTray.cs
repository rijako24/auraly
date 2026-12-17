using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using Auraly.Pos.Edge.Infrastructure;
using WinFormsApplication = System.Windows.Forms.Application;

namespace Auraly.Desktop;

internal sealed class AuralyServiceTray(DesktopConfiguration configuration, string exitSignalName) : ApplicationContext(new Form
{
    ShowInTaskbar = false,
    Opacity = 0,
    Size = new Size(1, 1),
    FormBorderStyle = FormBorderStyle.FixedToolWindow
})
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly HttpClient edge = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(5),
        UseProxy = false,
    })
    {
        BaseAddress = new Uri($"http://127.0.0.1:{configuration.EdgePort}"),
        Timeout = Timeout.InfiniteTimeSpan,
    };
    private readonly ToolStripMenuItem statusLabel = new() { Enabled = false };
    private readonly ToolStripMenuItem warningLabel = new() { Enabled = false, Visible = false };
    private readonly ToolStripMenuItem retry = new("Reintentar conexión") { Enabled = false };
    private readonly ContextMenuStrip menu = new();
    private readonly NotifyIcon icon = new();
    private readonly Icon connectedIcon = MakeIcon(Color.SeaGreen);
    private readonly Icon warningIcon = MakeIcon(Color.DarkOrange);
    private readonly Icon unavailableIcon = MakeIcon(Color.DimGray);
    private CancellationTokenSource? observation;
    private Task stream = Task.CompletedTask;
    private string? sessionToken;
    private PosDesktopServiceStatus? current;
    private bool requesting;
    private bool disposed;

    public void Show()
    {
        // Own a normal Windows handle so shutdown and installer updates can close the indicator.
        _ = MainForm!.Handle;
        statusLabel.Text = "Conectando con el servicio";
        retry.Click += async (_, _) => await RetryAsync();
        var exit = new ToolStripMenuItem("Salir de Auraly");
        exit.Click += (_, _) => ExitDesktop();
        menu.Items.AddRange([statusLabel, warningLabel, new ToolStripSeparator(), retry, exit]);
        icon.ContextMenuStrip = menu;
        icon.Icon = unavailableIcon;
        icon.Text = "Auraly · Conectando con el servicio";
        icon.Visible = true;
        WinFormsApplication.Idle += StartOnIdle;
    }

    internal void ExitDesktop()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(exitSignalName, out var signal))
            {
                using (signal) signal.Set();
            }
            ExitThread();
        }
        catch (UnauthorizedAccessException)
        {
            SetWarning("Windows no permitió cerrar la ventana de Auraly.");
        }
    }

    private async void StartOnIdle(object? sender, EventArgs args)
    {
        WinFormsApplication.Idle -= StartOnIdle;
        var connection = new PosDesktopConnection(configuration.Version,
            (_, _) => Task.FromResult(new PosDesktopReply(false)),
            () => { StartObservation(); return Task.CompletedTask; },
            message => { observation?.Cancel(); SetUnavailable(message); },
            monitorOnly: true);
        _ = connection.RunAsync(lifetime.Token);
        try
        {
            sessionToken = await connection.FirstConnection.WaitAsync(lifetime.Token);
            StartObservation();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            SetUnavailable(error is InvalidOperationException ? error.Message :
                "Windows no permitió abrir el canal del servicio POS.");
        }
    }

    private void StartObservation()
    {
        if (sessionToken is null || lifetime.IsCancellationRequested) return;
        observation?.Cancel();
        var next = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        observation = next;
        stream = ObserveAsync(stream, next);
    }

    private async Task ObserveAsync(Task previous, CancellationTokenSource owner)
    {
        await previous;
        using (owner)
        {
            var ct = owner.Token;
            var attempts = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    long? connectedSince = null;
                    try
                    {
                        using var response = await OpenEventStreamAsync(ct);
                        connectedSince = Stopwatch.GetTimestamp();
                        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
                        while (await reader.ReadLineAsync(ct) is { } line)
                        {
                            if (ct.IsCancellationRequested) return;
                            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                            var status = JsonSerializer.Deserialize<PosDesktopServiceStatus>(line[6..]);
                            if (status is null) continue;
                            SetStatus(status);
                        }
                    }
                    catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
                    {
                        if (ct.IsCancellationRequested) return;
                    }

                    SetUnavailable("La conexión local con Auraly se interrumpió.");
                    if (connectedSince is { } start && Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMinutes(1)) attempts = 0;
                    var delay = PosSynchronizationRetryPolicy.NextDelay(attempts++);
                    if (delay is null) return;
                    await Task.Delay(delay.Value, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                if (ReferenceEquals(observation, owner)) observation = null;
            }
        }
    }

    private async Task<HttpResponseMessage> OpenEventStreamAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var request = Request(HttpMethod.Get, PosDesktopChannel.StateEventsPath);
        var response = await edge.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            response.EnsureSuccessStatusCode();
        }
        return response;
    }

    private async Task RetryAsync()
    {
        if (sessionToken is null || requesting) return;
        requesting = true;
        retry.Enabled = false;
        try
        {
            if (current is null)
            {
                StartObservation();
                return;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = Request(HttpMethod.Post, PosDesktopChannel.RetryConnectionPath);
            using var response = await edge.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            if (current is { } status && !(status.ServerConnected && status.PushConnected))
                SetWarning("Reintento solicitado");
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested) SetUnavailable("No se pudo solicitar el reintento al servicio.");
        }
        finally
        {
            requesting = false;
            if (!lifetime.IsCancellationRequested) EnableRetry();
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Auraly-Edge-Session", sessionToken);
        return request;
    }

    private void SetUnavailable(string message)
    {
        current = null;
        SetPresentation("Servicio no disponible", unavailableIcon, message);
    }

    private void SetStatus(PosDesktopServiceStatus result)
    {
        current = result;
        if (!result.Enrolled) SetPresentation("Servicio activo · Sin enrolar", warningIcon, null);
        else if (!result.ServerConnected) SetPresentation("Servicio activo · Sin conexión", warningIcon, result.ConnectionWarning);
        else if (!result.PushConnected) SetPresentation("Servicio activo · Señal interrumpida", warningIcon, result.ConnectionWarning);
        else SetPresentation("Servicio activo · Conectado", connectedIcon, null);
    }

    private void SetPresentation(string label, Icon visual, string? warning)
    {
        statusLabel.Text = label;
        icon.Text = $"Auraly · {label}";
        icon.Icon = visual;
        SetWarning(warning);
        EnableRetry();
    }

    private void SetWarning(string? warning)
    {
        warningLabel.Text = warning ?? "";
        warningLabel.Visible = !string.IsNullOrWhiteSpace(warning);
    }

    private void EnableRetry() => retry.Enabled = !requesting && sessionToken is not null &&
        (current is null || current.Enrolled && !(current.ServerConnected && current.PushConnected));

    private static Icon MakeIcon(Color color)
    {
        using var original = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? (Icon)SystemIcons.Application.Clone();
        using var bitmap = new Bitmap(32, 32);
        using var graphic = Graphics.FromImage(bitmap);
        graphic.SmoothingMode = SmoothingMode.AntiAlias;
        graphic.DrawIcon(original, new Rectangle(0, 0, 28, 28));
        using var badge = new SolidBrush(color);
        graphic.FillEllipse(Brushes.White, 17, 17, 15, 15);
        graphic.FillEllipse(badge, 19, 19, 11, 11);
        var handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    protected override void ExitThreadCore()
    {
        lifetime.Cancel();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            WinFormsApplication.Idle -= StartOnIdle;
            lifetime.Cancel();
            icon.Dispose();
            menu.Dispose();
            connectedIcon.Dispose();
            warningIcon.Dispose();
            unavailableIcon.Dispose();
            edge.Dispose();
            lifetime.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
