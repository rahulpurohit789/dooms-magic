using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Threading;

namespace DoomsMagic;

/// What one mouse or keyboard event was, without what was typed.
enum HumanInputKind { PointerMove, MouseButton, Wheel, Key }

/// Own is true for an event Doom's Magic posted itself. Everything else belongs to the person,
/// including input that other software injects.
readonly record struct HumanInputObservation(HumanInputKind Kind, CGPoint Point, bool Own);

/// Watches the mouse and keyboard without ever changing or holding back an event.
/// Every event Doom's Magic posts carries its own tag, so its clicks and typing are told
/// apart from the person's hands. Which key was pressed is never read.
static class HumanInput
{
    [ModuleInitializer]
    internal static void Install()
    {
        HumanTakeoverMonitor.LiveProbe = () => LiveHumanInputProbe.Shared;
        HumanControlCoordinator.SystemSecureInputCheck = SecureInput.Reading;
    }

    /// The extra information on every input event that Doom's Magic posts.
    public static nint OwnInputTag => EscapeKeyMonitor.OwnInputTag;

    /// Raised on the watching thread for every event. Handlers must return at once.
    public static event Action<HumanInputObservation>? Observed;

    public static bool Running => thread != null && hooksInstalled;
    public static long HumanEvents => Interlocked.Read(ref humanEvents);
    public static long OwnEvents => Interlocked.Read(ref ownEvents);

    static readonly object gate = new();
    static int users;
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static Thread? thread;
    static uint threadId;
    static volatile bool hooksInstalled;
    static long humanEvents, ownEvents;
    static long lastHardwareTicks = -1;
    static HookProc? mouseProc, keyProc;

    /// Seconds since the person last pressed a key, pressed a mouse button or turned the wheel.
    public static double? SecondsSinceLastHardwareInput()
    {
        // Without the watch there is no telling the person's keys and clicks from pointer moves or Doom's Magic's
        // own input, so the answer is unknown, as on the Mac.
        if (!hooksInstalled) return null;
        long last = Interlocked.Read(ref lastHardwareTicks);
        return last < 0 ? null : Math.Max(0, (clock.ElapsedTicks - last) / (double)Stopwatch.Frequency);
    }

    /// Starts watching on a thread of its own, so a busy interface never delays the person's input.
    /// Each Start is matched by a Stop; the hooks come off when the last user stops.
    public static bool Start()
    {
        lock (gate)
        {
            users++;
            if (thread != null) return hooksInstalled;
            using var ready = new ManualResetEventSlim();
            thread = new Thread(() => Pump(ready)) { IsBackground = true, Name = "Doom's Magic input watch" };
            thread.Start();
            ready.Wait(2000);
            return hooksInstalled;
        }
    }

    /// Removes the hooks whoever still uses them, for when Doom's Magic closes.
    public static void StopAll()
    {
        lock (gate) users = 0;
        Stop();
    }

    public static void Stop()
    {
        lock (gate)
        {
            if (users > 0) users--;
            if (users > 0 || thread == null) return;
            if (threadId != 0) PostThreadMessageW(threadId, 0x0012, 0, 0);
            thread.Join(1000);
            thread = null;
            threadId = 0;
            hooksInstalled = false;
        }
    }

    static void Pump(ManualResetEventSlim ready)
    {
        threadId = GetCurrentThreadId();
        mouseProc = Mouse;
        keyProc = Keyboard;
        nint module = GetModuleHandleW(null);
        nint mouse = SetWindowsHookExW(14, mouseProc, module, 0);
        nint keys = SetWindowsHookExW(13, keyProc, module, 0);
        hooksInstalled = mouse != 0 && keys != 0;
        PeekMessageW(out _, 0, 0, 0, 0);
        ready.Set();
        try { while (GetMessageW(out _, 0, 0, 0) > 0) { } }
        finally
        {
            if (mouse != 0) UnhookWindowsHookEx(mouse);
            if (keys != 0) UnhookWindowsHookEx(keys);
        }
    }

    static nint Mouse(int code, nint message, nint data)
    {
        if (code >= 0)
        {
            try
            {
                var kind = (int)message switch
                {
                    0x0200 => HumanInputKind.PointerMove,
                    0x020A or 0x020E => HumanInputKind.Wheel,
                    0x0201 or 0x0204 or 0x0207 or 0x020B => HumanInputKind.MouseButton,
                    _ => (HumanInputKind?)null
                };
                bool own = Own(Marshal.ReadIntPtr(data, 24));
                if (kind is { } seen)
                {
                    // The hook reports physical pixels. A press or the wheel reads the logical cursor instead,
                    // as the keyboard path does, so the window under it is found in the same coordinates.
                    var at = new Spot { X = Marshal.ReadInt32(data, 0), Y = Marshal.ReadInt32(data, 4) };
                    if (seen != HumanInputKind.PointerMove && GetCursorPos(out var logical)) at = logical;
                    bool toDoomsMagic = !own && seen != HumanInputKind.PointerMove && Ours(WindowFromPoint(at));
                    Report(new HumanInputObservation(seen, new CGPoint(at.X, at.Y), own), toDoomsMagic);
                }
            }
            catch { }
        }
        return CallNextHookEx(0, code, message, data);
    }

    static nint Keyboard(int code, nint message, nint data)
    {
        if (code >= 0 && (int)message is 0x0100 or 0x0104)
        {
            try
            {
                bool own = Own(Marshal.ReadIntPtr(data, 16));
                Report(new HumanInputObservation(HumanInputKind.Key, GetCursorPos(out var at) ? new CGPoint(at.X, at.Y) : CGPoint.Zero, own),
                    !own && Ours(GetForegroundWindow()));
            }
            catch { }
        }
        return CallNextHookEx(0, code, message, data);
    }

    static bool Own(nint extra) => EscapeKeyMonitor.IsOwn(extra);

    static bool Ours(nint window)
    {
        GetWindowThreadProcessId(window, out int process);
        return window != 0 && process == Environment.ProcessId;
    }

    // A press given to Doom's Magic itself, such as approving a step or typing a request, is the person
    // working with Doom's Magic. It is still reported, but it is not the person taking the desktop back.
    internal static void Report(HumanInputObservation observation, bool toDoomsMagic = false)
    {
        if (observation.Own) Interlocked.Increment(ref ownEvents);
        else
        {
            Interlocked.Increment(ref humanEvents);
            if (observation.Kind != HumanInputKind.PointerMove && !toDoomsMagic)
                Interlocked.Exchange(ref lastHardwareTicks, clock.ElapsedTicks);
        }
        Observed?.Invoke(observation);
    }

    /// Feeds the person's input to a coordinator on the interface thread until disposed.
    /// A move, a click or a key from the person takes shared control back from the assistant.
    public static IDisposable Attach(HumanControlCoordinator control, Dispatcher? dispatcher = null)
    {
        dispatcher ??= Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        Start();
        int moving = 0;
        void Deliver(HumanInputObservation seen)
        {
            uint? display = DisplayAt(seen.Point);
            if (seen.Kind == HumanInputKind.Key) control.ObserveHumanTyping(display);
            // A press or a turn of the wheel yields at once. A move yields once it is deliberate.
            else control.ObserveHumanPointer(seen.Point, display, buttonDown: seen.Kind != HumanInputKind.PointerMove);
        }
        void Handle(HumanInputObservation seen)
        {
            if (seen.Own) return;
            if (seen.Kind == HumanInputKind.PointerMove)
            {
                // Moves arrive hundreds of times a second. One at a time is enough.
                if (Interlocked.Exchange(ref moving, 1) == 1) return;
                dispatcher.BeginInvoke(() => { Interlocked.Exchange(ref moving, 0); Deliver(seen with { Point = Pointer() ?? seen.Point }); });
            }
            else dispatcher.BeginInvoke(() => Deliver(seen));
        }
        Observed += Handle;
        return new Detach(() => { Observed -= Handle; Stop(); });
    }

    /// Lets a takeover monitor learn at once that the person touched the mouse or keyboard.
    public static IDisposable Attach(HumanTakeoverMonitor monitor, Action<HumanTakeoverEvent> onTakeover, Dispatcher? dispatcher = null)
    {
        dispatcher ??= Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        Start();
        int pending = 0;
        void Handle(HumanInputObservation seen)
        {
            if (seen.Own || Interlocked.Exchange(ref pending, 1) == 1) return;
            dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref pending, 0);
                bool already = monitor.IsHumanInControl;
                if (monitor.CheckTakeover() is { } taken && !already) onTakeover(taken);
            });
        }
        Observed += Handle;
        return new Detach(() => { Observed -= Handle; Stop(); });
    }

    public static CGPoint? Pointer() => GetCursorPos(out var at) ? new CGPoint(at.X, at.Y) : null;

    public static uint? DisplayAt(CGPoint point)
    {
        try { return SystemDisplays.Id(Forms.Screen.FromPoint(new((int)point.X, (int)point.Y)).DeviceName); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    sealed class Detach : IDisposable
    {
        Action? undo;
        public Detach(Action undo) => this.undo = undo;
        public void Dispose() => Interlocked.Exchange(ref undo, null)?.Invoke();
    }

    [StructLayout(LayoutKind.Sequential)] struct Spot { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct Message { public nint Window; public uint Id; public nint W, L; public uint Time; public Spot At; public uint Extra; }
    delegate nint HookProc(int code, nint message, nint data);
    [DllImport("user32")] static extern nint SetWindowsHookExW(int kind, HookProc proc, nint module, uint thread);
    [DllImport("user32")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32")] static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32")] static extern int GetMessageW(out Message message, nint window, uint first, uint last);
    [DllImport("user32")] static extern bool PeekMessageW(out Message message, nint window, uint first, uint last, uint remove);
    [DllImport("user32")] static extern bool PostThreadMessageW(uint thread, uint message, nint w, nint l);
    [DllImport("user32")] static extern bool GetCursorPos(out Spot point);
    [DllImport("user32")] static extern nint WindowFromPoint(Spot point);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern nint GetModuleHandleW(string? name);

#if DEBUG
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct Injection
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public int Dx;
        [FieldOffset(12)] public int Dy;
        [FieldOffset(20)] public uint MouseFlags;
        [FieldOffset(32)] public nuint MouseExtra;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(12)] public uint KeyFlags;
        [FieldOffset(24)] public nuint KeyExtra;
    }
    [DllImport("user32")] static extern uint SendInput(uint count, Injection[] inputs, int size);

    [Check]
    static async Task OwnInputIsNeverMistakenForThePerson()
    {
        if (!Start())
        {
            Checks.Skip("This session does not allow watching the mouse and keyboard");
            return;
        }
        try
        {
            var probe = LiveHumanInputProbe.Shared;
            var cursor = probe.CurrentPointerLocation();
            Checks.Check(cursor != null && DisplayAt(cursor.Value) != null, "The pointer and the display under it are read");
            var monitor = new HumanTakeoverMonitor();
            var control = new HumanControlCoordinator(secureInputCheck: () => false);
            var worker = Guid.NewGuid();
            using var attached = Attach(control);
            control.BeginAssistantControl(worker, null, DisplayAt(cursor!.Value) ?? 0, usesSharedInput: true, initialPoint: cursor);
            monitor.RecordSyntheticPointer(cursor.Value);
            await Task.Delay(150);
            long human = HumanEvents, own = OwnEvents;
            double? idle = probe.SecondsSinceLastHardwareInput();

            nuint tag = (nuint)OwnInputTag;
            // A move out and back, and an unassigned key: the same kind of input Doom's Magic posts.
            var inputs = new[]
            {
                new Injection { Type = 0, Dx = 1, MouseFlags = 1, MouseExtra = tag },
                new Injection { Type = 0, Dx = -1, MouseFlags = 1, MouseExtra = tag },
                new Injection { Type = 1, Key = 0xE8, KeyExtra = tag },
                new Injection { Type = 1, Key = 0xE8, KeyFlags = 2, KeyExtra = tag }
            };
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Injection>());
            for (int wait = 0; wait < 40 && OwnEvents < own + 3; wait++) await Task.Delay(25);
            await Task.Delay(150);
            if (sent == 0 || OwnEvents == own)
                Checks.Skip("This session does not deliver injected input to observers");
            else if (HumanEvents != human)
                Checks.Skip("Someone touched the mouse or keyboard during the check");
            else
            {
                Checks.Check(OwnEvents >= own + 3, "Moves and keys that carry Doom's Magic's tag are seen as its own");
                Checks.Check(probe.SecondsSinceLastHardwareInput() is not { } after || idle is { } before && after >= before,
                    "Doom's Magic's own input does not count as hardware input from the person");
                Checks.Check(monitor.CheckTakeover() == null && !monitor.IsHumanInControl &&
                    control.Owner is ControlOwner.Assistant && control.LastContention == null,
                    "Doom's Magic's own input never makes it yield to itself");
            }

            // A key without the tag, as from the keyboard or from other software: the person wins at once.
            var foreign = new[] { new Injection { Type = 1, Key = 0xE8 }, new Injection { Type = 1, Key = 0xE8, KeyFlags = 2 } };
            SendInput((uint)foreign.Length, foreign, Marshal.SizeOf<Injection>());
            for (int wait = 0; wait < 40 && control.Owner is ControlOwner.Assistant; wait++) await Task.Delay(25);
            if (control.Owner is ControlOwner.Assistant)
            {
                Report(new HumanInputObservation(HumanInputKind.Key, cursor.Value, false));
                for (int wait = 0; wait < 40 && control.Owner is ControlOwner.Assistant; wait++) await Task.Delay(25);
            }
            Checks.Check(control.Owner is ControlOwner.Human && control.LastContention?.Reason is ContentionReason.HumanKeyInput &&
                !control.CanAssistantAct(worker, 0, usesSharedInput: true).IsAllowed &&
                control.ReleasePrompt!.StartsWith("Yielded control because you are typing."),
                "A key from the person takes shared control back from the assistant");
            monitor.MarkHumanControl("I'm controlling it right now");
            string paused = "";
            try { monitor.EnsureAssistantControl(); } catch (UserIssue e) { paused = e.Message; }
            // The key above is recent hardware input. Let it age before the assistant resumes.
            await Task.Delay(250);
            monitor.ResumeAssistantControl();
            Checks.Check(paused.StartsWith("Paused because you took control") && !monitor.ExplicitHumanControl &&
                monitor.CheckTakeover() == null, "Explicit hand-back holds until the person says to take control again");
            var clock = Stopwatch.StartNew();
            bool? reading = SecureInput.Reading();
            Checks.Check(clock.ElapsedMilliseconds < 1000 && (reading != null || await Checks.Until(() => SecureInput.Reading() != null, 2000)),
                "Secure input is read without waiting long on another app");
        }
        finally { Stop(); }
        LiveHumanInputProbe.Shared.SecondsSinceLastHardwareInput();
        Checks.Check(!Running && LiveHumanInputProbe.Shared.SecondsSinceLastHardwareInput() == null,
            "The input watch comes off with its last user, and asking for idle time never installs it");
    }
#endif
}

/// The person's real pointer and hardware input, for the takeover monitor.
sealed class LiveHumanInputProbe : HumanInputProbe
{
    public static LiveHumanInputProbe Shared { get; } = new();

    public CGPoint? CurrentPointerLocation() => HumanInput.Pointer();

    // A query never installs the hooks; whoever shares control attaches the watch for as long as it lasts.
    public double? SecondsSinceLastHardwareInput() => HumanInput.SecondsSinceLastHardwareInput();
}

/// The nearest thing Windows has to secure keyboard entry: the secure desktop that
/// shows sign-in and elevation prompts, or a password field holding the keyboard.
static class SecureInput
{
    // Browsers and modern apps only say a field is a password through UI Automation, which can be slow.
    static readonly SecureInputReader reader = new(() => SecureDesktop() || ClassicPasswordFocused(), AutomationPassword);

    /// True or false when known, null when UI Automation did not answer in time.
    public static bool? Reading() => reader.Read();

    public static bool SecureDesktop()
    {
        nint desktop = OpenInputDesktop(0, false, 0x0001);
        if (desktop == 0) return Marshal.GetLastWin32Error() == 5;
        CloseDesktop(desktop);
        return false;
    }

    static bool ClassicPasswordFocused()
    {
        nint window = GetForegroundWindow();
        if (window == 0 || GetWindowThreadProcessId(window, out int pid) == 0 || pid == Environment.ProcessId) return false;
        var info = new GuiThread { Size = Marshal.SizeOf<GuiThread>() };
        if (!GetGUIThreadInfo(0, ref info) || info.Focus == 0) return false;
        var name = new StringBuilder(64);
        const int style = -16, password = 0x20;
        return GetClassNameW(info.Focus, name, name.Capacity) > 0 && name.ToString().Equals("Edit", StringComparison.OrdinalIgnoreCase) &&
            (GetWindowLongW(info.Focus, style) & password) != 0;
    }

    static bool AutomationPassword()
    {
        nint window = GetForegroundWindow();
        if (window == 0 || GetWindowThreadProcessId(window, out int pid) == 0 || pid == Environment.ProcessId) return false;
        try { return AutomationElement.FocusedElement?.Current.IsPassword == true; }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException or TimeoutException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GuiThread { public int Size, Flags; public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret; public int Left, Top, Right, Bottom; }
    [DllImport("user32", SetLastError = true)] static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32")] static extern bool CloseDesktop(nint desktop);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThread info);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, StringBuilder name, int capacity);
    [DllImport("user32")] static extern int GetWindowLongW(nint window, int index);
}
