using System.Runtime.InteropServices;
using Xunit;

namespace Auraly.Desktop.Tests;

public sealed class ServiceTrayTests
{
    [Fact]
    public async Task Installer_close_message_exits_the_tray_without_a_visible_window()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            try
            {
                using (var tray = new AuralyServiceTray(new DesktopConfiguration("http://127.0.0.1:1")))
                {
                    tray.Show();
                    var window = Assert.IsType<Form>(tray.MainForm);
                    Assert.False(window.Visible);
                    Assert.False(window.ShowInTaskbar);
                    Assert.True(PostMessage(window.Handle, 0x0010, IntPtr.Zero, IntPtr.Zero)); // WM_CLOSE
                    System.Windows.Forms.Application.Run(tray);
                }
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
