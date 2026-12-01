using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace Auraly.Pos.Edge.Host;

internal sealed class PosResumeSignal
{
    public event Action? Resumed;
    public void Notify() => Resumed?.Invoke();
}

internal static class PosNetworkRecovery
{
    public static IDisposable Observe(Action onAvailable, ILogger logger)
    {
        if (OperatingSystem.IsWindows())
        {
            try { return new WindowsSubscription(onAvailable); }
            catch (Exception error) when (error is COMException or InvalidCastException)
            {
                logger.LogWarning(error, "No se pudo observar el estado de internet de Windows. Se observará la disponibilidad de red.");
            }
        }

        return new NetworkAvailabilitySubscription(onAvailable);
    }

    private sealed class NetworkAvailabilitySubscription : IDisposable
    {
        private readonly NetworkAvailabilityChangedEventHandler handler;

        public NetworkAvailabilitySubscription(Action onAvailable)
        {
            handler = (_, state) => { if (state.IsAvailable) onAvailable(); };
            NetworkChange.NetworkAvailabilityChanged += handler;
        }

        public void Dispose() => NetworkChange.NetworkAvailabilityChanged -= handler;
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsSubscription : IDisposable
    {
        private static readonly Guid NetworkListManager = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
        private readonly IConnectionPoint subscription;
        private readonly int cookie;
        private readonly object manager;

        public WindowsSubscription(Action onAvailable)
        {
            manager = Activator.CreateInstance(Type.GetTypeFromCLSID(NetworkListManager, throwOnError: true)!)!;
            try
            {
                var eventId = typeof(IPosWindowsNetworkEvents).GUID;
                ((IConnectionPointContainer)manager).FindConnectionPoint(ref eventId, out var point);
                subscription = point ?? throw new COMException("Windows no expuso sus avisos de conectividad.");
                try { subscription.Advise(new WindowsEvents(onAvailable), out cookie); }
                catch
                {
                    Marshal.ReleaseComObject(subscription);
                    throw;
                }
            }
            catch
            {
                Marshal.ReleaseComObject(manager);
                throw;
            }
        }

        public void Dispose()
        {
            try { subscription.Unadvise(cookie); }
            finally
            {
                Marshal.ReleaseComObject(subscription);
                Marshal.ReleaseComObject(manager);
            }
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class WindowsEvents(Action onAvailable) : IPosWindowsNetworkEvents
    {
        private const int InternetAvailable = 0x0040 | 0x0400; // NLM IPv4/IPv6 internet flags.
        private int previous;

        public void ConnectivityChanged(int connectivity)
        {
            var internet = connectivity & InternetAvailable;
            if (Interlocked.Exchange(ref previous, internet) == 0 && internet != 0) onAvailable();
        }
    }
}

[ComVisible(true)]
[Guid("DCB00001-570F-4A9B-8D69-199FDBA5723B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPosWindowsNetworkEvents
{
    void ConnectivityChanged(int connectivity);
}
