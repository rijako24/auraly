using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Win32.SafeHandles;

namespace Auraly.Pos.Edge.Host;

internal enum PosDesktopAccess { None, Desktop, Monitor }

internal sealed class PosDesktopSessions
{
    private readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);

    public bool IsActive(string token) => Access(token) != PosDesktopAccess.None;

    public PosDesktopAccess Access(string token) =>
        !sessions.TryGetValue(token, out var session) || !session.IsConnected
            ? PosDesktopAccess.None
            : session.MonitorOnly ? PosDesktopAccess.Monitor : PosDesktopAccess.Desktop;

    public Task<PosDesktopReply> RequestAsync(
        string token, PosDesktopRequest request, CancellationToken cancellationToken)
    {
        if (!sessions.TryGetValue(token, out var session) || session.MonitorOnly)
            throw new InvalidOperationException("Abre Auraly en Windows para completar esta acción.");
        return session.RequestAsync(request, cancellationToken);
    }

    public async Task AttachAsync(Stream pipe, PosDesktopAttach attach, CancellationToken stoppingToken)
    {
        var generatedToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var token = attach.PreviousToken ?? generatedToken;
        if (token.Length != generatedToken.Length || !token.All(Uri.IsHexDigit))
            throw new InvalidDataException("Credencial de escritorio inválida.");
        var session = new Session(pipe, attach.MonitorOnly);
        if (!sessions.TryAdd(token, session))
        {
            await PosDesktopChannel.WriteAsync(pipe,
                new PosDesktopAttached(null, "La sesión de escritorio anterior sigue activa."), stoppingToken);
            return;
        }

        try
        {
            await session.ConfirmAttachmentAsync(token, stoppingToken);
            await session.ReadRepliesAsync(stoppingToken);
        }
        finally
        {
            sessions.TryRemove(token, out _);
            session.Disconnect();
        }
    }

    private sealed class Session(Stream pipe, bool monitorOnly)
    {
        private readonly SemaphoreSlim commands = new(1, 1);
        private TaskCompletionSource<PosDesktopReply>? reply;
        private int state;
        public bool IsConnected => Volatile.Read(ref state) == 1;
        public bool MonitorOnly { get; } = monitorOnly;

        public async Task ConfirmAttachmentAsync(string token, CancellationToken cancellationToken)
        {
            await commands.WaitAsync(cancellationToken);
            try
            {
                // Desktop can use the token as soon as it reads the response.
                // Hold the command gate until the response has left the pipe.
                Interlocked.CompareExchange(ref state, 1, 0);
                await PosDesktopChannel.WriteAsync(pipe, new PosDesktopAttached(token, null), cancellationToken);
            }
            catch
            {
                Disconnect();
                throw;
            }
            finally { commands.Release(); }
        }

        public async Task<PosDesktopReply> RequestAsync(
            PosDesktopRequest request, CancellationToken cancellationToken)
        {
            if (!IsConnected)
                throw new IOException("La sesión de escritorio aún no está disponible.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(1));
            var requestToken = timeout.Token;
            await commands.WaitAsync(requestToken);
            try
            {
                if (!IsConnected)
                    throw new IOException("La sesión de escritorio se desconectó.");
                var response = new TaskCompletionSource<PosDesktopReply>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                Interlocked.Exchange(ref reply, response);
                await PosDesktopChannel.WriteAsync(pipe, request, requestToken);
                return await response.Task.WaitAsync(requestToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Disconnect();
                throw new IOException("La aplicación no confirmó la acción local a tiempo.");
            }
            catch (Exception)
            {
                // A late reply must never be associated with the next physical command.
                Disconnect();
                throw;
            }
            finally
            {
                commands.Release();
            }
        }

        public async Task ReadRepliesAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var message = await PosDesktopChannel.ReadAsync<PosDesktopReply>(pipe, cancellationToken);
                var pending = Interlocked.Exchange(ref reply, null)
                    ?? throw new InvalidDataException("La respuesta de escritorio no corresponde a una solicitud.");
                pending.TrySetResult(message);
            }
        }

        public void Disconnect()
        {
            if (Interlocked.Exchange(ref state, 2) == 2) return;
            Interlocked.Exchange(ref reply, null)?.TrySetException(
                new IOException("La sesión de escritorio se desconectó."));
            pipe.Dispose();
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class PosDesktopPipe(
    PosDesktopSessions sessions,
    PosWindowsServiceConfiguration configuration,
    ILogger<PosDesktopPipe> logger) : BackgroundService
{
    private const int MaximumSessions = 4;
    private const int PipeBufferBytes = 4096;
    private static readonly string InstalledDesktop =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Auraly.Desktop.exe"));

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, MaximumSessions).Select(_ => ListenAsync(stoppingToken)));

    private async Task ListenAsync(CancellationToken stoppingToken)
    {
        var security = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("No se identificó la cuenta del servicio POS.");
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));

        while (!stoppingToken.IsCancellationRequested)
        {
            await using var pipe = NamedPipeServerStreamAcl.Create(
                PosDesktopChannel.PipeName, PipeDirection.InOut, MaximumSessions, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, PipeBufferBytes, PipeBufferBytes, security);
            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken);
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                handshake.CancelAfter(TimeSpan.FromSeconds(5));
                var attach = await PosDesktopChannel.ReadAsync<PosDesktopAttach>(pipe, handshake.Token,
                    maximumBytes: PipeBufferBytes);
                var interactive = false;
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientProcess))
                    continue;
                pipe.RunAsClient(() =>
                {
                    using var caller = WindowsIdentity.GetCurrent(ifImpersonating: true);
                    var groups = caller?.Groups?.OfType<SecurityIdentifier>().ToArray();
                    interactive = groups is not null &&
                        groups.Any(group => group.IsWellKnown(WellKnownSidType.InteractiveSid)) &&
                        groups.All(group => !group.IsWellKnown(WellKnownSidType.NetworkSid)) &&
                        IsInstalledDesktop(clientProcess);
                });
                if (!interactive) continue;

                if (!string.Equals(attach.Version, configuration.Version, StringComparison.Ordinal))
                {
                    await PosDesktopChannel.WriteAsync(pipe,
                        new PosDesktopAttached(null, "Actualiza Auraly para usar la versión instalada del servicio."),
                        handshake.Token);
                    continue;
                }
                await sessions.AttachAsync(pipe, attach, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or
                OperationCanceledException or InvalidOperationException or UnauthorizedAccessException)
            {
                logger.LogDebug("Terminó una conexión local del POS ({Type}).", error.GetType().Name);
            }
        }
    }

    private static bool IsInstalledDesktop(uint processId)
    {
        const uint queryLimitedInformation = 0x1000;
        using var process = OpenProcess(queryLimitedInformation, false, processId);
        if (process.IsInvalid) return false;
        var imagePath = new char[32768];
        var count = imagePath.Length;
        return QueryFullProcessImageName(process, 0, imagePath, ref count) &&
            string.Equals(new string(imagePath, 0, count), InstalledDesktop, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        [Out] char[] path, ref int length);
}
