using System.Runtime.InteropServices;
using Xunit;

namespace Auraly.Desktop.Tests;

public sealed class ServiceTrayTests
{
    [Fact]
    public Task Installer_close_exits_the_tray_without_asking_a_separate_window_to_exit() =>
        CloseTrayAsync(userExit: false);

    [Fact]
    public Task User_exit_closes_the_tray_and_signals_the_desktop_window() =>
        CloseTrayAsync(userExit: true);

    [Fact]
    public async Task Local_startup_failure_offers_one_retry_and_clears_it_during_the_attempt()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            try
            {
                using var splash = new AuralySplashForm(AppContext.BaseDirectory);
                splash.Show();
                var retries = 0;
                splash.ShowFailure("Servicio local no disponible", "El servicio no respondió.", () => retries++);
                var retry = Assert.Single(splash.Controls.OfType<Button>());
                Assert.True(retry.Visible);
                Assert.True(splash.ClientRectangle.Contains(retry.Bounds));
                retry.PerformClick();
                retry.PerformClick();
                Assert.Equal(1, retries);
                splash.SetStage("Iniciando el servicio local", 0);
                Assert.False(retry.Visible);
                completion.SetResult();
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task CloseTrayAsync(bool userExit)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            try
            {
                var signalName = $@"Local\Auraly.Desktop.Test.{Guid.NewGuid():N}";
                using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, signalName);
                using (var tray = new AuralyServiceTray(new DesktopConfiguration("http://127.0.0.1:1"), signalName))
                {
                    tray.Show();
                    var window = Assert.IsType<Form>(tray.MainForm);
                    Assert.False(window.Visible);
                    Assert.False(window.ShowInTaskbar);
                    if (userExit)
                        window.BeginInvoke(tray.ExitDesktop);
                    else
                        Assert.True(PostMessage(window.Handle, 0x0010, IntPtr.Zero, IntPtr.Zero)); // WM_CLOSE
                    System.Windows.Forms.Application.Run(tray);
                }
                Assert.Equal(userExit, signal.WaitOne(0));
                completion.SetResult();
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
