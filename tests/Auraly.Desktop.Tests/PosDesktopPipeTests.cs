using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Auraly.Desktop;
using Xunit;

namespace Auraly.Desktop.Tests;

public sealed class PosDesktopPipeTests
{
    [Fact]
    public async Task Desktop_connects_with_data_access_only_and_can_be_identified_by_windows()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var expectedIdentity = WindowsIdentity.GetCurrent();
        var user = expectedIdentity.User!;
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(user,
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        var name = $"auraly-desktop-qa-{Guid.NewGuid():N}";
        await using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
        var accepting = server.WaitForConnectionAsync(ct);
        await using var client = PosDesktopConnection.OpenPipe(name);
        await accepting;
        var received = new byte[1];
        var receiving = server.ReadExactlyAsync(received, ct);
        await client.WriteAsync(new byte[] { 42 }, ct);
        await receiving;
        Assert.Equal(42, received[0]);

        SecurityIdentifier? observedUser = null;
        server.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
            observedUser = identity?.User;
        });
        Assert.Equal(user, observedUser);
    }
}
