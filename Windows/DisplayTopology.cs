using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DoomsMagic;

/// The Windows half of the display topology: the monitors Windows has attached right now,
/// their pixels, scale factors and names, and the message that says they changed.
static class SystemDisplays
{
    [ModuleInitializer]
    internal static void Install()
    {
        DisplayTopology.System = Read;
        DisplayTopology.StartWatching = Watch;
        SystemPrimaryFocusProbe.Live = FrontmostApp;
    }

    /// Windows names its desktop sources \\.\DISPLAY1, \\.\DISPLAY2 and so on. The number
    /// stays the same while the display stays attached, whatever its position or scale.
    public static uint Id(string deviceName)
    {
        var match = Regex.Match(deviceName, @"DISPLAY(\d+)$", RegexOptions.IgnoreCase);
        if (match.Success && uint.TryParse(match.Groups[1].Value, out uint number) && number > 0) return number;
        uint hash = 2166136261;
        foreach (char c in deviceName.ToUpperInvariant()) hash = (hash ^ c) * 16777619;
        return hash | 0x80000000;
    }

    public static DesktopDisplay Display(Forms.Screen screen)
    {
        var bounds = Area(screen.Bounds);
        return new DesktopDisplay(Id(screen.DeviceName), bounds, bounds);
    }

    public static Forms.Screen? Screen(DesktopDisplay display) =>
        Forms.Screen.AllScreens.FirstOrDefault(s => Id(s.DeviceName) == display.Id);

    /// The display the person works on: the one under the given rectangle, or the main one.
    public static DesktopDisplay Host(System.Drawing.Rectangle? screen = null) =>
        Display(Forms.Screen.AllScreens.FirstOrDefault(s => s.Bounds == screen) ?? Forms.Screen.PrimaryScreen!);

    public static CGRect Area(System.Drawing.Rectangle r) => new(r.X, r.Y, r.Width, r.Height);

    public static DisplayTopology Read()
    {
        var outputs = Outputs();
        var displays = new List<DisplayDescriptor>();
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfoW(monitor, ref info)) return true;
            double scale = 1;
            try { if (GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0) scale = dpi / 96.0; }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
            var driven = outputs.Where(o => string.Equals(o.Source, info.Device, StringComparison.OrdinalIgnoreCase)).ToArray();
            var bounds = info.Monitor.Area;
            displays.Add(new DisplayDescriptor(
                id: Id(info.Device),
                bounds: bounds,
                frame: bounds,
                visibleFrame: info.Work.Area,
                isMain: (info.Flags & 1) != 0,
                isBuiltin: driven.Length > 0 && driven.All(o => o.Builtin),
                // One desktop source that drives several outputs is a duplicated display.
                isMirrored: driven.Length > 1,
                isOnline: true,
                name: driven.Select(o => o.Name).FirstOrDefault(n => n.Length > 0) ?? MonitorName(info.Device) ?? "Display",
                scale: scale));
            return true;
        }, 0);

        // Displays that are plugged in but not part of the desktop, as with "show only on 1".
        var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        for (uint index = 0; index < 64 && EnumDisplayDevicesW(null, index, ref device, 0); index++)
        {
            const int attached = 1, mirroringDriver = 8;
            if ((device.State & (attached | mirroringDriver)) != 0) continue;
            uint id = Id(device.Name);
            if (displays.Any(d => d.Id == id) || MonitorName(device.Name) is not string name) continue;
            displays.Add(new DisplayDescriptor(id, CGRect.Zero, CGRect.Zero, isOnline: false, name: name));
        }
        return new DisplayTopology(displays.OrderByDescending(d => d.IsMain).ThenBy(d => d.Id));
    }

    static string? MonitorName(string source)
    {
        var monitor = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        if (!EnumDisplayDevicesW(source, 0, ref monitor, 0)) return null;
        return monitor.Text is { Length: > 0 } text ? text : "Display";
    }

    static bool watching;
    static void Watch()
    {
        if (watching) return;
        watching = true;
        // Windows sends the display change message to a hidden top-level window that
        // SystemEvents owns. The news is passed on to the interface thread.
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted) return;
            dispatcher.BeginInvoke(DisplayTopology.NotifyScreenParametersChanged);
        };
    }

    static PrimaryFocusSnapshot FrontmostApp()
    {
        nint window = GetForegroundWindow();
        if (window == 0 || GetWindowThreadProcessId(window, out int pid) == 0 || pid == 0) return default;
        try
        {
            using var process = Process.GetProcessById(pid);
            string title = process.MainWindowTitle;
            return new PrimaryFocusSnapshot(pid, process.ProcessName, title.Length > 0 ? title : process.ProcessName);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new PrimaryFocusSnapshot(pid, null, null);
        }
    }

    // What each desktop source drives, from the display configuration Windows keeps.
    internal readonly record struct Output(string Source, string Name, bool Builtin);

    internal static IReadOnlyList<Output> Outputs()
    {
        const uint onlyActivePaths = 2;
        var found = new List<Output>();
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (GetDisplayConfigBufferSizes(onlyActivePaths, out uint pathCount, out uint modeCount) != 0) return found;
                var paths = new PathInfo[pathCount];
                var modes = new ModeInfo[modeCount];
                int status = QueryDisplayConfig(onlyActivePaths, ref pathCount, paths, ref modeCount, modes, 0);
                if (status == 122) continue; // The layout changed between the two calls.
                if (status != 0) return found;
                foreach (var path in paths.Take((int)pathCount))
                {
                    var source = new SourceName { Header = new Header { Type = 1, Size = Marshal.SizeOf<SourceName>(),
                        Adapter = path.Source.Adapter, Id = path.Source.Id } };
                    if (DisplayConfigGetDeviceInfo(ref source) != 0) continue;
                    var target = new TargetName { Header = new Header { Type = 2, Size = Marshal.SizeOf<TargetName>(),
                        Adapter = path.Target.Adapter, Id = path.Target.Id } };
                    bool named = DisplayConfigGetDeviceInfo(ref target) == 0;
                    uint technology = named ? target.Technology : path.Target.Technology;
                    // Internal, LVDS, embedded DisplayPort and embedded UDI are panels built into the computer.
                    bool builtin = technology is 0x80000000 or 6 or 11 or 13;
                    found.Add(new Output(source.GdiName, named ? target.FriendlyName ?? "" : "", builtin));
                }
                return found;
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException or MarshalDirectiveException) { }
        return found;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Edges
    {
        public int Left, Top, Right, Bottom;
        public CGRect Area => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfo
    {
        public int Size;
        public Edges Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text;
        public int State;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PathSource { public Luid Adapter; public uint Id, ModeIndex, Status; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PathTarget
    {
        public Luid Adapter;
        public uint Id, ModeIndex, Technology, Rotation, Scaling, RefreshNumerator, RefreshDenominator, ScanLineOrdering;
        public int Available;
        public uint Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PathInfo { public PathSource Source; public PathTarget Target; public uint Flags; }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    internal struct ModeInfo { public uint Type, Id; public Luid Adapter; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Header { public int Type, Size; public Luid Adapter; public uint Id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct SourceName
    {
        public Header Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string GdiName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct TargetName
    {
        public Header Header;
        public uint Flags, Technology;
        public ushort Manufacturer, Product;
        public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    delegate bool MonitorVisit(nint monitor, nint context, nint area, nint data);
    [DllImport("user32")] static extern bool EnumDisplayMonitors(nint context, nint clip, MonitorVisit visit, nint data);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevicesW(string? device, uint index, ref DisplayDevice info, uint flags);
    [DllImport("shcore")] static extern int GetDpiForMonitor(nint monitor, int kind, out uint x, out uint y);
    [DllImport("user32")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32")] static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths,
        ref uint modeCount, [Out] ModeInfo[] modes, nint topology);
    [DllImport("user32")] static extern int DisplayConfigGetDeviceInfo(ref SourceName request);
    [DllImport("user32")] static extern int DisplayConfigGetDeviceInfo(ref TargetName request);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);

#if DEBUG
    [Check]
    static void DisplaysAreEnumeratedWithPixelsScaleAndNames()
    {
        Checks.Check(Marshal.SizeOf<PathInfo>() == 72 && Marshal.SizeOf<ModeInfo>() == 64 &&
            Marshal.SizeOf<SourceName>() == 84 && Marshal.SizeOf<TargetName>() == 420,
            "Display configuration structures have the sizes Windows expects");
        var topology = DisplayTopology.Current();
        var screens = Forms.Screen.AllScreens;
        var online = topology.OnlineDisplays;
        Checks.Check(online.Count == screens.Length && screens.All(s => topology.Descriptor(Id(s.DeviceName)) is { } d &&
            d.Bounds == Area(s.Bounds) && d.VisibleFrame == Area(s.WorkingArea) && d.IsMain == s.Primary &&
            d.Scale is >= 1 and <= 5 && d.Name.Length > 0),
            $"Every attached display is enumerated with its pixels, work area, scale and name ({string.Join(", ", online.Select(d => $"{d.Id} {d.Name} {d.Bounds.Width}×{d.Bounds.Height} at {d.Scale:0.##}×"))})");
        var host = Host();
        Checks.Check(online.Count(d => d.IsMain) == 1 && host.Id == online.Single(d => d.IsMain).Id &&
            Screen(host)?.Primary == true, "The main display is the host and maps back to its screen");
        var state = topology.Classify(host);
        if (screens.Length == 1)
        {
            Checks.Check(state is DisplayTopologyState.SingleDisplay or DisplayTopologyState.Mirrored,
                "One display is classified as single or duplicated, never as extended");
            string issue = "";
            try { DisplayRequest.ResolveSecondary(host); } catch (UserIssue e) { issue = e.Message; }
            Checks.Check(issue.StartsWith("Connect a second display") || issue.StartsWith("Displays are mirrored"),
                "No fallback to the main display without an extended display");
            Checks.Check(DisplayRequest.ResolveSecondary(host, allowSingleDisplayFallback: true).IsFallback,
                "The main display is used only when the fallback is asked for");
            Checks.Skip("Choosing among real second displays needs a second display");
        }
        else if (state is DisplayTopologyState.Extended extended)
        {
            var chosen = DisplayRequest.ResolveSecondary(host);
            Checks.Check(!chosen.IsFallback && chosen.Display.Id != host.Id && extended.Secondaries.Any(d => d.Id == chosen.Display.Id) &&
                topology.ValidateSecondary(chosen.Display, host).IsValid, "An extended display is chosen and validates");
        }
        else Checks.Check(state is DisplayTopologyState.Mirrored, "Several overlapping displays are classified as mirrored");
        string folder = Path.Combine(Environment.CurrentDirectory, "artifacts");
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, "displays-topology.txt"), topology.Displays.Select(d =>
            $"display {d.Id} \"{d.Name}\" bounds {d.Bounds.X},{d.Bounds.Y} {d.Bounds.Width}x{d.Bounds.Height} " +
            $"work {d.VisibleFrame.X},{d.VisibleFrame.Y} {d.VisibleFrame.Width}x{d.VisibleFrame.Height} scale {d.Scale:0.##} " +
            $"main {d.IsMain} builtin {d.IsBuiltin} mirrored {d.IsMirrored} online {d.IsOnline}")
            .Append("state " + state.GetType().Name));
        nint before = Foreground();
        var frontmost = new SystemPrimaryFocusProbe().FrontmostApp();
        nint after = Foreground();
        int owner = 0;
        if (before != 0) ThreadProcess(before, out owner);
        Checks.Check(before == after && (frontmost.Pid == null || (before != 0 && frontmost.Pid == owner)),
            "The frontmost app is read without changing it, and it owns the window in front");
    }

    [Check]
    static async Task DisplayChangeMessagesReachObservers()
    {
        int seen = 0;
        Action observer = () => seen++;
        DisplayTopology.ScreenParametersChanged += observer;
        try
        {
            Checks.Check(watching, "Listening for display changes starts with the first observer");
            // Hand the listener's own hidden window a display change with the current depth and size,
            // which changes nothing and reaches no other app.
            var screen = Forms.Screen.PrimaryScreen!;
            nint size = (nint)((screen.Bounds.Height << 16) | (screen.Bounds.Width & 0xFFFF));
            var listeners = new List<nint>();
            EnumWindows((window, _) =>
            {
                var name = new StringBuilder(128);
                if (GetWindowThreadProcessId(window, out int pid) != 0 && pid == Environment.ProcessId &&
                    GetClassNameW(window, name, name.Capacity) > 0 && name.ToString().StartsWith(".NET-BroadcastEventWindow"))
                    listeners.Add(window);
                return true;
            }, 0);
            foreach (nint listener in listeners) SendMessageTimeoutW(listener, 0x007E, screen.BitsPerPixel, size, 2, 2000, out _);
            for (int wait = 0; wait < 40 && seen == 0; wait++) await Task.Delay(50);
            if (listeners.Count == 0) Checks.Skip("This session has no window that receives display change messages");
            else Checks.Check(seen > 0, "A display change message reaches observers on the interface thread");
        }
        finally { DisplayTopology.ScreenParametersChanged -= observer; }
    }

    [DllImport("user32", EntryPoint = "GetForegroundWindow")] static extern nint Foreground();
    [DllImport("user32", EntryPoint = "GetWindowThreadProcessId")] static extern uint ThreadProcess(nint window, out int process);
    delegate bool WindowVisit(nint window, nint data);
    [DllImport("user32")] static extern bool EnumWindows(WindowVisit visit, nint data);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, StringBuilder name, int capacity);
    [DllImport("user32")] static extern nint SendMessageTimeoutW(nint window, uint message, nint w, nint l, uint flags, uint timeout, out nint result);
#endif
}
