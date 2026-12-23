using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace DoomsMagic;

/// Watches the Escape key across the whole desktop with a low-level keyboard hook.
/// It only observes: every key is passed on untouched, whichever window has focus.
/// The hook runs on a thread of its own, so a busy interface never holds keys back.
/// Start it on the interface thread; events arrive on that thread.
sealed class EscapeKeyMonitor : IEscapeKeySource, IDisposable
{
    /// Input that Doom's Magic posts itself carries this value as its extra information,
    /// so an Escape typed by the assistant is never mistaken for the person's.
    public const nint OwnInputTag = 0x41474C44;

    public event Action<EscapeKeyEvent>? Key;
    public bool Installed => Volatile.Read(ref hook) != 0;

    /// Seconds on a steady clock, the same one the reported events use.
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// Whether an extra-information value is Doom's Magic's tag. Only its low 32 bits are compared.
    public static bool IsOwn(nint extra) => unchecked((uint)(nuint)extra) == (uint)OwnInputTag;

    readonly HookProc callback;
    Dispatcher? dispatcher;
    Thread? thread;
    uint threadId;
    nint hook;

    public EscapeKeyMonitor()
    {
        // The delegate is kept in a field for as long as the hook may call it.
        callback = Observe;
    }

    /// Returns false when Windows refuses the hook. Nothing else changes in that case.
    public bool Start()
    {
        if (thread != null) return Installed;
        dispatcher = Dispatcher.CurrentDispatcher;
        using var ready = new ManualResetEventSlim();
        thread = new Thread(() => Pump(ready)) { IsBackground = true, Name = "Doom's Magic Escape watch" };
        thread.Start();
        ready.Wait(2000);
        if (Installed) return true;
        Dispose();
        return false;
    }

    void Pump(ManualResetEventSlim ready)
    {
        threadId = GetCurrentThreadId();
        nint installed = SetWindowsHookEx(KeyboardLowLevel, callback, GetModuleHandle(null), 0);
        Volatile.Write(ref hook, installed);
        PeekMessageW(out _, 0, 0, 0, 0);
        ready.Set();
        if (installed == 0) return;
        try { while (GetMessageW(out _, 0, 0, 0) > 0) { } }
        finally
        {
            UnhookWindowsHookEx(installed);
            Volatile.Write(ref hook, 0);
        }
    }

    public void Dispose()
    {
        if (thread == null) return;
        if (threadId != 0) PostThreadMessageW(threadId, 0x0012, 0, 0);
        thread.Join(1000);
        thread = null;
        threadId = 0;
    }

    // Windows drops a hook that is slow to answer, so this only reads the event, stamps it
    // on the steady clock and queues the finished event for the interface thread.
    nint Observe(int code, nint message, nint data)
    {
        if (code == 0 && data != 0)
        {
            try
            {
                if (Marshal.ReadInt32(data) == Escape)
                {
                    bool down = message is KeyDown or SystemKeyDown;
                    bool modified = Held(0x10) || Held(0x11) || Held(0x12) || Held(0x5B) || Held(0x5C);
                    bool own = IsOwn(Marshal.ReadIntPtr(data, 16));
                    var key = new EscapeKeyEvent(Now, down, modified, own);
                    dispatcher?.BeginInvoke(DispatcherPriority.Send, () => Key?.Invoke(key));
                }
            }
            catch (Exception) { }
        }
        return CallNextHookEx(0, code, message, data);
    }

    static bool Held(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    const int KeyboardLowLevel = 13, Escape = 0x1B;
    const nint KeyDown = 0x100, SystemKeyDown = 0x104;
    [StructLayout(LayoutKind.Sequential)] struct Message { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; public uint Extra; }
    delegate nint HookProc(int code, nint message, nint data);
    [DllImport("user32", SetLastError = true)] static extern nint SetWindowsHookEx(int kind, HookProc callback, nint module, uint thread);
    [DllImport("user32")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32")] static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] static extern int GetMessageW(out Message message, nint window, uint first, uint last);
    [DllImport("user32")] static extern bool PeekMessageW(out Message message, nint window, uint first, uint last, uint remove);
    [DllImport("user32")] static extern bool PostThreadMessageW(uint thread, uint message, nint w, nint l);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string? name);
}

#if DEBUG
static class InterruptionChecks
{
    [Check]
    static async Task DoubleEscapeIsSeenWhileAnotherWindowHasFocus()
    {
        using var monitor = new EscapeKeyMonitor();
        using var emergency = new EmergencyEscape(monitor, doubleTapWindow: 0.6);
        int triggered = 0, downs = 0;
        emergency.Triggered += () => triggered++;
        monitor.Key += key => { if (key.IsDown) downs++; };
        emergency.Start();
        if (!monitor.Start())
        {
            Checks.Skip("The keyboard hook is not available on this desktop");
            return;
        }

        Process? other = null;
        int received = 0;
        var window = new Window { Title = "Escape fixture", Width = 320, Height = 160, Topmost = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Content = new TextBox() };
        window.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) received++; };
        try
        {
            // Prefer a window that belongs to another program. Fall back to a plain window of our own.
            nint foreign = 0;
            try
            {
                other = Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
                for (int i = 0; i < 40 && other != null && !other.HasExited && foreign == 0; i++)
                {
                    await Task.Delay(100);
                    other.Refresh();
                    if (other.MainWindowHandle != 0 && GetForegroundWindow() == other.MainWindowHandle) foreign = other.MainWindowHandle;
                }
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            if (foreign == 0)
            {
                window.Show();
                window.Activate();
                await Task.Delay(300);
            }
            nint focused = GetForegroundWindow();
            nint fixture = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            string where = foreign != 0 ? "another program's window" : "a window other than the bar";
            // Every key goes to Notepad or to the fixture; anything else in front would swallow it.
            bool InPlace() => GetForegroundWindow() is var front && front != 0 && (front == foreign || front == fixture);
            if (!InPlace())
            {
                Checks.Skip("Neither Notepad nor the fixture window could take focus for the Escape check");
                return;
            }

            if (!Tap())
            {
                Checks.Skip("This desktop does not accept synthetic keys");
                return;
            }
            await Until(() => downs >= 1, 2000);
            Checks.Check(downs == 1, "The observe-only hook sees Escape while " + where + " has focus");
            await Task.Delay(900);
            Checks.Check(triggered == 0, "A single Escape is not an emergency stop");

            Tap();
            await Task.Delay(120);
            Tap();
            await Until(() => triggered >= 1, 2000);
            Checks.Check(triggered == 1 && GetForegroundWindow() == focused,
                "A double Escape is an emergency stop while " + where + " keeps focus");

            await Task.Delay(900);
            Press(true); Press(true); Press(true); Press(true); Press(false);
            await Task.Delay(400);
            Checks.Check(triggered == 1, "Holding Escape is not a double Escape");

            // A busy interface thread does not hold the key back: the hook stamps it as it happens.
            await Task.Delay(900);
            double sentAt = 0, seenAt = 0;
            monitor.Key += key => { if (key.IsDown && sentAt > 0 && seenAt == 0) seenAt = key.Time; };
            var send = Task.Run(async () =>
            {
                await Task.Delay(100);
                sentAt = EscapeKeyMonitor.Now;
                Tap();
            });
            Thread.Sleep(700);
            await send;
            await Until(() => seenAt > 0, 2000);
            Checks.Check(seenAt > 0 && seenAt - sentAt < 0.3 && triggered == 1,
                $"Escape is seen as it happens while the interface thread is busy ({(seenAt - sentAt) * 1000:F0} ms)");

            await Task.Delay(900);
            Tap(EscapeKeyMonitor.OwnInputTag);
            await Task.Delay(120);
            Tap(EscapeKeyMonitor.OwnInputTag);
            await Task.Delay(400);
            Checks.Check(triggered == 1, "Escape typed by Doom's Magic itself never stops the work");

            // The hook must leave the key for the focused window.
            if (other is { HasExited: false }) { other.Kill(); other = null; await Task.Delay(300); }
            if (!window.IsVisible) window.Show();
            window.Activate();
            ((TextBox)window.Content).Focus();
            await Task.Delay(400);
            int before = downs, seen = received;
            if (window.IsActive && GetForegroundWindow() == fixture)
            {
                Tap();
                await Until(() => received > seen && downs > before, 2000);
                Checks.Check(received == seen + 1 && downs == before + 1, "Escape still reaches the focused window");
            }
            else Checks.Skip("The fixture window could not take focus");

            emergency.Dispose();
            monitor.Dispose();
            int after = downs;
            Tap();
            await Task.Delay(300);
            Checks.Check(!monitor.Installed && downs == after, "The hook is removed when the monitor is disposed");
        }
        finally
        {
            try { if (other is { HasExited: false }) other.Kill(); } catch (Exception) { }
            other?.Dispose();
            window.Close();
        }
    }

    static async Task Until(Func<bool> done, int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        while (!done() && clock.ElapsedMilliseconds < milliseconds) await Task.Delay(20);
    }

    static bool Tap(nint tag = 0) => Press(true, tag) & Press(false, tag);
    // The tag sits in KEYBDINPUT.dwExtraInfo, offset 24 of a 40-byte INPUT on 64-bit Windows.

    static bool Press(bool down, nint tag = 0)
    {
        var input = new KeyInput { Type = 1, Key = 0x1B, Flags = down ? 0 : 2, Extra = tag };
        return SendInput(1, new[] { input }, Marshal.SizeOf<KeyInput>()) == 1;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct KeyInput
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public int Flags;
        [FieldOffset(16)] public int Time;
        [FieldOffset(24)] public nint Extra;
    }

    [DllImport("user32")] static extern int SendInput(int count, KeyInput[] events, int size);
    [DllImport("user32")] static extern nint GetForegroundWindow();
}
#endif
