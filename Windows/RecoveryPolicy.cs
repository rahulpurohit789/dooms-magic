using System.Net.NetworkInformation;
using System.Windows.Threading;

namespace DoomsMagic;

/// The system's own view of the network, kept current by the Windows network change
/// notifications. Create and start it on the interface thread. Changes arrive there too.
sealed class NetworkStatus : IConnectivitySource, IDisposable
{
    public bool IsOnline { get; private set; } = true;
    public event Action<bool>? Changed;

    Dispatcher? dispatcher;
    object? manager;
    bool started;

    public void Start()
    {
        if (started) return;
        started = true;
        dispatcher = Dispatcher.CurrentDispatcher;
        try
        {
            // The Network List Manager is what the taskbar icon reads. Unlike the plain
            // interface list, it is not fooled by virtual adapters that are always up.
            if (Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")) is Type type)
                manager = Activator.CreateInstance(type);
        }
        catch (Exception) { manager = null; }
        IsOnline = Read();
        NetworkChange.NetworkAvailabilityChanged += Availability;
        NetworkChange.NetworkAddressChanged += Address;
    }

    public void Dispose()
    {
        if (!started) return;
        started = false;
        NetworkChange.NetworkAvailabilityChanged -= Availability;
        NetworkChange.NetworkAddressChanged -= Address;
        if (manager != null && System.Runtime.InteropServices.Marshal.IsComObject(manager))
            System.Runtime.InteropServices.Marshal.ReleaseComObject(manager);
        manager = null;
    }

    /// Asks the system again and raises Changed when the answer differs.
    public void Refresh()
    {
        if (!started) return;
        bool online = Read();
        if (online == IsOnline) return;
        IsOnline = online;
        Changed?.Invoke(online);
    }

    // The notifications arrive on a system thread. The answer is read on the interface thread.
    void Availability(object? sender, NetworkAvailabilityEventArgs e) => dispatcher?.BeginInvoke(Refresh);
    void Address(object? sender, EventArgs e) => dispatcher?.BeginInvoke(Refresh);

    bool Read()
    {
        if (manager != null)
        {
            try { return ((dynamic)manager).IsConnected; }
            catch (Exception) { }
        }
        try { return NetworkInterface.GetIsNetworkAvailable(); }
        catch (NetworkInformationException) { return true; }
    }
}

#if DEBUG
static class RecoveryPolicyChecks
{
    [Check]
    static async Task NetworkStatusFollowsTheSystem()
    {
        using var network = new NetworkStatus();
        var monitor = new ConnectionMonitor();
        using var watcher = new ConnectivityWatcher(monitor, network, () => EscapeKeyMonitor.Now);
        int changes = 0;
        network.Changed += _ => changes++;
        network.Start();
        watcher.Start();
        await Task.Delay(200);
        network.Refresh();

        bool adapters = NetworkInterface.GetAllNetworkInterfaces().Any(item =>
            item.OperationalStatus == OperationalStatus.Up && item.NetworkInterfaceType != NetworkInterfaceType.Loopback);
        Checks.Check(!network.IsOnline || adapters,
            "The system network state is read without a request: " + (network.IsOnline ? "online" : "offline"));
        Checks.Check(changes == 0, "A steady network raises no change");

        monitor.BeginRequest("Check the connection", EscapeKeyMonitor.Now);
        var feedback = watcher.Tick();
        Checks.Check(network.IsOnline
                ? feedback.State is ConnectionState.Connected && feedback.PrimaryLabel == "Check the connection"
                : feedback.State is ConnectionState.Offline && feedback.PrimaryLabel == "Offline" && feedback.StopControlVisible,
            "The bar feedback matches the system network state");
        var stop = monitor.LocalStop(EscapeKeyMonitor.Now);
        Checks.Check(stop.StoppedLocally && stop.RemoteCancellationUnverified == !network.IsOnline,
            "Stop is local and says when the remote side could not be told");
    }
}
#endif
