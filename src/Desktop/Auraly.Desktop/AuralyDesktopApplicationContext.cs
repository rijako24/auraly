using System.Diagnostics;
using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Auraly.Desktop;

internal sealed class AuralyDesktopApplicationContext : ApplicationContext
{
    private static readonly TimeSpan LocalStartupTimeout = TimeSpan.FromSeconds(45);
    private readonly string root;
    private readonly DesktopConfiguration configuration;
    private readonly CancellationTokenSource shutdown;
    private readonly string data;
    private readonly string webOrigin;
    private readonly string edgeOrigin;
    private readonly AuralySplashForm splash;
    private readonly bool installed;
    private readonly Stopwatch splashDuration = Stopwatch.StartNew();
    private CancellationTokenSource? serviceConnection;

    public AuralyDesktopApplicationContext(
        string root,
        DesktopConfiguration configuration,
        CancellationTokenSource shutdown,
        bool installed)
    {
        this.root = root;
        this.configuration = configuration;
        this.shutdown = shutdown;
        this.installed = installed;
        data = Program.DataDirectory;
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Path.Combine(data, "logs"));
        webOrigin = $"http://127.0.0.1:{configuration.WebPort}";
        edgeOrigin = $"http://127.0.0.1:{configuration.EdgePort}";
        splash = new AuralySplashForm(root);
        splash.FormClosed += OnSplashClosed;
        splash.Show();
        _ = StartAsync();
    }

    private async Task StartAsync()
    {
        try
        {
            // Check the runtime before launching local services so a missing
            // prerequisite fails immediately with an actionable message.
            _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
            if (File.Exists(Path.Combine(data, "enrollment.protected")))
            {
                splash.ShowFailure("Esta caja conserva un enrolamiento anterior",
                    "Pide al supervisor que revise la caja antes de continuar. Sus datos siguen guardados.");
                return;
            }
            var sessionToken = await ConnectToLocalServiceAsync();
            splash.SetStage("Preparando la interfaz local", 1);
            Program.StopStaleLocalComponents(root);
            var web = Program.StartWeb(root, configuration, data, webOrigin);
            Program.RegisterChild(web);

            await Program.WaitUntilReadyAsync(
                $"{webOrigin}/login", LocalStartupTimeout, shutdown.Token);
            await ImportLegacyPrinterSettingsAsync(sessionToken, shutdown.Token);

            splash.SetStage("Abriendo Auraly", 2);
            var target = $"{webOrigin}/login#edgeToken={Uri.EscapeDataString(sessionToken)}";
            var window = new AuralyPosForm(root, data, webOrigin, configuration, shutdown);
            MainForm = window;
            window.Show();
            await window.InitializeAsync(target, shutdown.Token);
            window.Reveal();
            var remainingSplash = TimeSpan.FromMilliseconds(1400) - splashDuration.Elapsed;
            if (remainingSplash > TimeSpan.Zero)
                await Task.Delay(remainingSplash, shutdown.Token);
            splash.FormClosed -= OnSplashClosed;
            await splash.FadeOutAsync();

        }
        catch (OperationCanceledException)
        {
            ExitThread();
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            var log = Path.Combine(data, "logs", "desktop-error.log");
            await File.AppendAllTextAsync(log,
                $"{DateTimeOffset.Now:O} {exception}{Environment.NewLine}");
            splash.ShowFailure("Falta el motor visual de Auraly",
                "Instala nuevamente Auraly con el instalador actualizado. " +
                $"Este equipo no tiene Microsoft Edge WebView2 Runtime. Detalle: {log}");
        }
        catch (Exception exception)
        {
            var log = Path.Combine(data, "logs", "desktop-error.log");
            await File.AppendAllTextAsync(
                log,
                $"{DateTimeOffset.Now:O} {exception}{Environment.NewLine}");
            splash.ShowFailure(
                "Auraly no pudo iniciar",
                $"Revisa la conexión o informa al supervisor. Detalle técnico: {log}");
        }
    }

    private async Task<string> ConnectToLocalServiceAsync()
    {
        while (true)
        {
            var attempt = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            serviceConnection = attempt;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
            deadline.CancelAfter(LocalStartupTimeout);
            var connectionTask = Task.CompletedTask;
            splash.SetStage("Iniciando el servicio local", 0);
            try
            {
                if (installed)
                    await Task.Run(() => PosDesktopConnection.EnsureServiceStartedAsync(deadline.Token), deadline.Token);
                var connection = new PosDesktopConnection(configuration.Version, HandleDesktopActionAsync,
                    NotifyServiceConnectedAsync, LogLocalFailure);
                // Keep the authenticated desktop connection alive until the window exits.
                connectionTask = connection.RunAsync(attempt.Token);
                var sessionToken = await connection.FirstConnection.WaitAsync(deadline.Token);
                await Program.WaitUntilReadyAsync(
                    $"{edgeOrigin}/edge/v1/health", LocalStartupTimeout, deadline.Token,
                    new Dictionary<string, string> { ["X-Auraly-Edge-Session"] = sessionToken });
                return sessionToken;
            }
            catch (Exception exception) when (!shutdown.IsCancellationRequested &&
                exception is Win32Exception or InvalidOperationException or UnauthorizedAccessException or
                    OperationCanceledException or TimeoutException)
            {
                attempt.Cancel();
                await connectionTask;
                attempt.Dispose();
                serviceConnection = null;
                LogLocalFailure($"No se pudo iniciar el servicio local. {exception}");
                var detail = exception switch
                {
                    Win32Exception { NativeErrorCode: 5 } => "Windows negó el permiso para iniciar Auraly POS Edge.",
                    Win32Exception { NativeErrorCode: 1058 } => "Auraly POS Edge está deshabilitado en Windows.",
                    Win32Exception { NativeErrorCode: 1060 } => "Auraly POS Edge no está instalado en Windows.",
                    Win32Exception windowsError => $"Windows no pudo iniciar el servicio ({windowsError.NativeErrorCode}).",
                    TimeoutException or OperationCanceledException => "El servicio local no respondió a tiempo.",
                    _ => exception.Message
                };
                var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                splash.ShowFailure("El servicio local no está disponible", detail, () => retry.TrySetResult());
                await retry.Task.WaitAsync(shutdown.Token);
            }
        }
    }

    private void OnSplashClosed(object? sender, FormClosedEventArgs args)
    {
        if (!shutdown.IsCancellationRequested) ExitThread();
    }

    internal void RequestExit()
    {
        if (shutdown.IsCancellationRequested) return;
        if (MainForm is { IsDisposed: false } window) window.Close();
        else ExitThread();
    }

    private async Task ImportLegacyPrinterSettingsAsync(string token, CancellationToken cancellationToken)
    {
        var legacy = Path.Combine(data, "printer-settings.json");
        var imported = Path.Combine(data, "printer-settings.service-imported");
        if (!File.Exists(legacy) || File.Exists(imported)) return;

        try
        {
            await using var file = File.OpenRead(legacy);
            if (file.Length > 128 * 1024)
                throw new InvalidDataException("La configuración anterior de impresión supera el tamaño admitido.");
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var request = new HttpRequestMessage(HttpMethod.Put,
                $"{edgeOrigin}/edge/v1/configuration/printers?importLegacy=true");
            request.Headers.Add("X-Auraly-Edge-Session", token);
            request.Content = new StreamContent(file);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var result = await client.SendAsync(request, cancellationToken);
            result.EnsureSuccessStatusCode();
            await File.WriteAllTextAsync(imported, configuration.ApiUrl, cancellationToken);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException ||
                                     error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogLocalFailure($"No se pudo transferir la configuración anterior. Revisa Periféricos ({error.GetType().Name}).");
        }
    }

    private async Task<PosDesktopReply> HandleDesktopActionAsync(
        PosDesktopRequest request, CancellationToken cancellationToken)
    {
        if (MainForm is not AuralyPosForm window) return new PosDesktopReply(false);

        var outputDirectory = Path.Combine(data, "receipts");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(55));
        try
        {
            if (request.Action == PosDesktopAction.OnlineUserSession)
                return await window.ReadOnlineSessionAsync();
            if (request.Html is null) return new PosDesktopReply(false);
            if (request.Action == PosDesktopAction.RenderedPrint &&
                request.PrinterName is { Length: > 0 } printer &&
                request.DocumentName is { Length: > 0 } document)
            {
                await PosRenderedPrintProcess.PrintAsync(
                    Path.Combine(root, "Auraly.Desktop.exe"), printer, document, request.Html,
                    outputDirectory, request.PaperWidthMillimeters, deadline.Token);
            }
            else if (request.Action == PosDesktopAction.Preview)
            {
                Directory.CreateDirectory(outputDirectory);
                var path = Path.Combine(outputDirectory, $"{Guid.NewGuid():N}.html");
                await File.WriteAllTextAsync(path, request.Html, deadline.Token);
                await new ShellReceiptPreviewLauncher().OpenAsync(path, deadline.Token);
            }
            else return new PosDesktopReply(false);
            return new PosDesktopReply(true);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or COMException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            LogLocalFailure($"Falló la acción local {request.Action} ({error.GetType().Name}).");
            return new PosDesktopReply(false);
        }
    }

    private async Task NotifyServiceConnectedAsync()
    {
        if (MainForm is not AuralyPosForm { IsDisposed: false } window) return;
        try { await window.NotifyServiceConnectedAsync(); }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            LogLocalFailure($"No se pudo notificar la reconexión a la ventana ({error.GetType().Name}).");
        }
    }

    private void LogLocalFailure(string message)
    {
        try
        {
            File.AppendAllText(Path.Combine(data, "logs", "desktop-error.log"),
                $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("{0} No se pudo escribir el diagnóstico local ({1}).", message, error.GetType().Name);
        }
    }

    protected override void ExitThreadCore()
    {
        shutdown.Cancel();
        serviceConnection?.Dispose();
        splash.Close();
        Program.StopChildren();
        base.ExitThreadCore();
    }
}

internal sealed class AuralyPosForm : Form
{
    private readonly string data;
    private readonly string webOrigin;
    private readonly WebView2 browser = new() { Dock = DockStyle.Fill };
    private readonly AuralyDesktopUpdater updater;
    private bool posPresentation;

    public AuralyPosForm(
        string root,
        string data,
        string webOrigin,
        DesktopConfiguration configuration,
        CancellationTokenSource shutdown)
    {
        this.data = data;
        this.webOrigin = webOrigin;
        updater = new AuralyDesktopUpdater(
            browser,
            webOrigin,
            configuration,
            data,
            shutdown);
        Text = "Auraly";
        Icon = AuralyDesktopVisuals.LoadIcon();
        ShowIcon = false;
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Maximized;
        MinimumSize = new Size(1024, 680);
        BackColor = Color.FromArgb(7, 26, 29);
        Opacity = 0;
        Controls.Add(browser);
    }

    public void Reveal()
    {
        Opacity = 1;
        Activate();
    }

    public async Task InitializeAsync(string target, CancellationToken cancellationToken)
    {
        var profile = Path.Combine(data, "webview2");
        Directory.CreateDirectory(profile);
        var environment = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: profile);
        cancellationToken.ThrowIfCancellationRequested();
        await browser.EnsureCoreWebView2Async(environment);
        browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
        browser.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
        browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
        browser.CoreWebView2.SourceChanged += (_, _) =>
            ApplyPresentation(browser.Source);
        updater.Start();
        browser.CoreWebView2.Navigate(target);
    }

    public async Task<PosDesktopReply> ReadOnlineSessionAsync()
    {
        if (browser.CoreWebView2 is not { } core ||
            browser.Source?.GetLeftPart(UriPartial.Authority) != webOrigin)
            return new PosDesktopReply(false);
        var cookies = await core.CookieManager.GetCookiesAsync(webOrigin);
        var token = cookies.FirstOrDefault(cookie => cookie.Name == "auth_token" && cookie.IsHttpOnly)?.Value;
        var clientId = cookies.FirstOrDefault(cookie => cookie.Name == "auraly_auth_client")?.Value;
        return string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(clientId)
            ? new PosDesktopReply(false)
            : new PosDesktopReply(true, token, clientId);
    }

    public async Task NotifyServiceConnectedAsync()
    {
        if (browser.CoreWebView2 is { } core &&
            browser.Source?.GetLeftPart(UriPartial.Authority) == webOrigin)
            await core.ExecuteScriptAsync("window.dispatchEvent(new Event('auraly-edge-connected'))");
    }

    private void ApplyPresentation(Uri? source)
    {
        var isPos = source is not null &&
                    string.Equals(source.AbsolutePath.TrimEnd('/'), "/pos",
                        StringComparison.OrdinalIgnoreCase);
        if (isPos == posPresentation) return;
        posPresentation = isPos;
        var screen = Screen.FromHandle(Handle);
        SuspendLayout();
        if (isPos)
        {
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            SetBounds(
                screen.Bounds.X,
                screen.Bounds.Y,
                screen.Bounds.Width,
                screen.Bounds.Height,
                BoundsSpecified.All);
            TopMost = true;
        }
        else
        {
            TopMost = false;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = screen.WorkingArea;
            WindowState = FormWindowState.Maximized;
        }
        ResumeLayout(performLayout: true);
        Activate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            updater.Stop();
            browser.Dispose();
            Icon?.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class AuralySplashForm : Form
{
    private readonly Image? logo;
    private readonly System.Windows.Forms.Timer animation = new() { Interval = 16 };
    private string status = "Iniciando Auraly";
    private string? detail;
    private int stage;
    private float phase;
    private bool failed;
    private Action? retryAction;
    private readonly Button retryButton = new()
    {
        Text = "Reintentar",
        Visible = false,
        Size = new Size(120, 31),
        Location = new Point(250, 350),
        BackColor = Color.FromArgb(94, 234, 212),
        ForeColor = Color.FromArgb(7, 26, 29),
        FlatStyle = FlatStyle.Flat
    };

    public AuralySplashForm(string root)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(620, 390);
        BackColor = Color.FromArgb(7, 26, 29);
        ShowInTaskbar = true;
        TopMost = true;
        DoubleBuffered = true;
        Icon = AuralyDesktopVisuals.LoadIcon();
        retryButton.Click += (_, _) =>
        {
            retryButton.Enabled = false;
            retryAction?.Invoke();
        };
        Controls.Add(retryButton);
        var logoPath = Path.Combine(root, "auraly-splash-logo.png");
        if (File.Exists(logoPath)) logo = Image.FromFile(logoPath);
        animation.Tick += (_, _) =>
        {
            phase = (phase + .016f) % 1f;
            Invalidate();
        };
        animation.Start();
    }

    public void SetStage(string value, int valueStage)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => SetStage(value, valueStage));
            return;
        }
        status = value;
        stage = valueStage;
        failed = false;
        retryAction = null;
        retryButton.Visible = false;
        Invalidate();
    }

    public void ShowFailure(string title, string message, Action? retry = null)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => ShowFailure(title, message, retry));
            return;
        }
        failed = true;
        status = title;
        detail = message;
        retryAction = retry;
        retryButton.Enabled = true;
        retryButton.Visible = retry is not null;
        TopMost = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        Invalidate();
    }

    public async Task FadeOutAsync()
    {
        while (!IsDisposed && Opacity > .08)
        {
            Opacity = Math.Max(0, Opacity - .1);
            await Task.Delay(18);
        }
        Close();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var background = new LinearGradientBrush(
            ClientRectangle,
            Color.FromArgb(5, 21, 24),
            Color.FromArgb(11, 50, 52),
            35f);
        graphics.FillRectangle(background, ClientRectangle);

        var glowSize = 250 + (int)(Math.Sin(phase * Math.PI * 2) * 12);
        using var glowPath = new GraphicsPath();
        glowPath.AddEllipse((Width - glowSize) / 2, 25, glowSize, glowSize);
        using var glow = new PathGradientBrush(glowPath)
        {
            CenterColor = Color.FromArgb(58, 94, 234, 212),
            SurroundColors = [Color.FromArgb(0, 94, 234, 212)]
        };
        graphics.FillPath(glow, glowPath);

        if (logo is not null)
            graphics.DrawImage(logo, new Rectangle((Width - 92) / 2, 82, 92, 92));

        using var brandFont = new Font("Segoe UI Variable Display", 24, FontStyle.Bold);
        using var subtitleFont = new Font("Segoe UI Variable Text", 10, FontStyle.Regular);
        using var statusFont = new Font("Segoe UI Variable Text", 10, FontStyle.Bold);
        DrawCentered(graphics, "AURALY", brandFont, Color.White, 190);
        DrawCentered(graphics, "Comercio conectado. Caja resistente.", subtitleFont,
            Color.FromArgb(185, 214, 218), 235);

        if (failed)
        {
            DrawCentered(graphics, status, statusFont, Color.FromArgb(255, 185, 175), 294);
            if (!string.IsNullOrWhiteSpace(detail))
                DrawCentered(graphics, detail, subtitleFont,
                    Color.FromArgb(220, 232, 234), 325);
            return;
        }

        var startX = Width / 2 - 62;
        for (var index = 0; index < 3; index++)
        {
            var color = index < stage
                ? Color.FromArgb(94, 234, 212)
                : index == stage
                    ? Color.FromArgb(255, 222, 128)
                    : Color.FromArgb(55, 105, 110);
            using var brush = new SolidBrush(color);
            var pulse = index == stage
                ? 5 + (int)(Math.Sin(phase * Math.PI * 2) * 2)
                : 5;
            graphics.FillEllipse(brush, startX + index * 62 - pulse, 288 - pulse,
                pulse * 2, pulse * 2);
            if (index < 2)
            {
                using var line = new Pen(
                    index < stage ? Color.FromArgb(94, 234, 212) : Color.FromArgb(55, 105, 110),
                    2);
                graphics.DrawLine(line, startX + index * 62 + 7, 288,
                    startX + (index + 1) * 62 - 7, 288);
            }
        }
        DrawCentered(graphics, status, statusFont, Color.FromArgb(220, 239, 240), 315);
    }

    private static void DrawCentered(
        Graphics graphics,
        string value,
        Font font,
        Color color,
        float y)
    {
        using var brush = new SolidBrush(color);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        var lineHeight = Math.Max(52f, font.GetHeight(graphics) + 18f);
        graphics.DrawString(value, font, brush, new RectangleF(35, y, 550, lineHeight), format);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            animation.Dispose();
            logo?.Dispose();
            Icon?.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal static class AuralyDesktopVisuals
{
    public static Icon LoadIcon()
    {
        return Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath)
               ?? (Icon)SystemIcons.Application.Clone();
    }
}
