using System.IO.Pipes;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Win32.SafeHandles;

namespace Auraly.Desktop;

internal sealed class PosDesktopConnection(
    string version,
    Func<PosDesktopRequest, CancellationToken, Task<PosDesktopReply>> execute,
    Func<Task> reconnected,
    Action<string> reportFailure,
    bool monitorOnly = false)
{
    private const uint ConnectToServiceManager = 0x0001;
    private const uint QueryStatus = 0x0004;
    private const uint Start = 0x0010;
    private const int ServiceAlreadyRunning = 1056;

    private readonly TaskCompletionSource<string> firstConnection =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<string> FirstConnection => firstConnection.Task;

    internal static async Task EnsureServiceStartedAsync(CancellationToken cancellationToken)
    {
        using var manager = OpenSCManager(null, null, ConnectToServiceManager);
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var service = OpenService(manager, PosDesktopChannel.ServiceName, QueryStatus);
        if (service.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceProcessStatus>(), out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (status.CurrentState is ServiceState.Running or ServiceState.StartPending)
                return;
            if (status.CurrentState is ServiceState.StopPending)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
                continue;
            }
            if (status.CurrentState is not ServiceState.Stopped)
                throw new InvalidOperationException("El servicio local de Auraly está en pausa. Pide al supervisor que lo reanude.");

            using var starter = OpenService(manager, PosDesktopChannel.ServiceName, Start);
            if (starter.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!StartService(starter, 0, IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                // Windows may have started the same service after the status read.
                if (error != ServiceAlreadyRunning) throw new Win32Exception(error);
            }
            return;
        }
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        string? token = null;
        var disconnectReported = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = OpenPipe(PosDesktopChannel.PipeName);
                if (!IsInstalledService(pipe.SafePipeHandle))
                {
                    var error = new InvalidOperationException("No se pudo comprobar la identidad del servicio POS instalado.");
                    if (firstConnection.TrySetException(error)) return;
                    throw new IOException(error.Message);
                }
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                handshake.CancelAfter(TimeSpan.FromSeconds(5));
                await PosDesktopChannel.WriteAsync(pipe, new PosDesktopAttach(version, token, monitorOnly), handshake.Token);
                var answer = await PosDesktopChannel.ReadAsync<PosDesktopAttached>(pipe, handshake.Token);
                if (answer.Token is null)
                {
                    if (token is null)
                    {
                        firstConnection.TrySetException(new InvalidOperationException(answer.Error));
                        return;
                    }
                    throw new IOException(answer.Error);
                }

                token = answer.Token;
                disconnectReported = false;
                if (!firstConnection.TrySetResult(token)) await reconnected();
                while (!stoppingToken.IsCancellationRequested)
                {
                    var request = await PosDesktopChannel.ReadAsync<PosDesktopRequest>(pipe, stoppingToken);
                    var result = await execute(request, stoppingToken);
                    await PosDesktopChannel.WriteAsync(pipe, result, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (UnauthorizedAccessException error)
            {
                firstConnection.TrySetException(error);
                reportFailure("Windows no permitió abrir el canal del servicio POS.");
                return;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or
                                          OperationCanceledException)
            {
                // Wait for the local service pipe without polling the HTTP API.
                if (!disconnectReported)
                {
                    reportFailure("Se interrumpió la conexión local con el servicio POS.");
                    disconnectReported = true;
                }
                try { await Task.Delay(TimeSpan.FromSeconds(token is null ? 1 : 2), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        firstConnection.TrySetCanceled(stoppingToken);
    }

    internal static NamedPipeClientStream OpenPipe(string name)
    {
        const uint openExisting = 3;
        const uint overlapped = 0x40000000;
        const uint securityFlagsPresent = 0x00100000;
        const uint securityImpersonation = 0x00020000;
        // Individual access bits let the client exchange data without the
        // GENERIC_WRITE right to create another instance of this pipe.
        var handle = CreateFileW(@"\\.\pipe\" + name,
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, 0, IntPtr.Zero, openExisting,
            overlapped | securityFlagsPresent | securityImpersonation, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var code = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (code == 5)
                throw new UnauthorizedAccessException("Windows rechazó el canal local del POS.");
            throw new IOException("El canal local del POS aún no está disponible.", new Win32Exception(code));
        }
        try { return new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, isConnected: true, handle); }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    // A local process could create a pipe with our name. Trust the process
    // registered with Windows, rather than the contents of its handshake.
    private static bool IsInstalledService(SafePipeHandle pipe)
    {
        using var manager = OpenSCManager(null, null, ConnectToServiceManager);
        if (manager.IsInvalid) return false;
        using var service = OpenService(manager, PosDesktopChannel.ServiceName, QueryStatus);
        return !service.IsInvalid && GetNamedPipeServerProcessId(pipe, out var serverProcess) &&
            QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceProcessStatus>(), out _) &&
            status.ProcessId != 0 && status.ProcessId == serverProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceProcessStatus
    {
        public uint ServiceType;
        public ServiceState CurrentState;
        public uint ControlsAccepted, ExitCode, ServiceExitCode,
            CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    private enum ServiceState : uint
    {
        Stopped = 1,
        StartPending = 2,
        StopPending = 3,
        Running = 4
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private ServiceHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartService(ServiceHandle service, uint argumentCount, IntPtr arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, int level,
        out ServiceProcessStatus status, int bufferSize, out int bytesNeeded);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcess);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafePipeHandle CreateFileW(string path, PipeAccessRights desiredAccess,
        uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flags, IntPtr template);
}
