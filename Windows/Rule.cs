using System.Runtime.InteropServices;

namespace DoomsMagic;

partial class Desktop
{
    const int WindowStyleIndex = -16, MaximizeBox = 0x10000, ShowMaximized = 3, Restore = 9;

    // A saved gesture requests a state, never a toggle. A second snap is a no-op.
    // On Windows, full screen means the front window is maximized, and leaving it restores the window.
    public static bool SetFullScreen(bool enabled)
    {
        nint window = GetForegroundWindow();
        if (window == 0 || Pid(window) == Environment.ProcessId) throw new UserIssue("Bring a window to the front.");
        return SetFullScreen(enabled, window);
    }

    internal static bool SetFullScreen(bool enabled, nint window)
    {
        if (!IsWindow(window) || IsIconic(window)) throw new UserIssue("Bring a window to the front.");
        bool state = IsZoomed(window);
        if (enabled && !state && (GetWindowLong(window, WindowStyleIndex) & MaximizeBox) == 0)
            throw new UserIssue("This window doesn’t support full screen.");
        if (state == enabled) return false;
        // Check the target again right before changing it.
        if (GetForegroundWindow() != window || !ShowWindowAsync(window, enabled ? ShowMaximized : Restore))
            throw new UserIssue("Couldn’t change full screen in the focused window.");
        // The request is posted to the window's own thread. A window that ignores it stays as it was.
        var clock = Stopwatch.StartNew();
        while (IsZoomed(window) != enabled)
        {
            if (clock.ElapsedMilliseconds > 600) throw new UserIssue("Couldn’t change full screen in the focused window.");
            if (Pid(window) == Environment.ProcessId) Forms.Application.DoEvents();
            Thread.Sleep(10);
        }
        return true;
    }

    [DllImport("user32")] static extern bool IsZoomed(nint handle);
    [DllImport("user32")] static extern bool IsWindow(nint handle);
}

#if DEBUG
static class RuleChecks
{
    [Check]
    static async Task FullScreenRequestsAStateNotAToggle()
    {
        var window = new Window { Title = "Doom's Magic full screen check", Width = 420, Height = 260, Topmost = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Content = new TextBlock { Text = "Full screen" } };
        var fixedSize = new Window { Title = "Doom's Magic fixed check", Width = 300, Height = 160, Topmost = true,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        try
        {
            window.Show();
            window.Activate();
            await Task.Delay(250);
            nint handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            // Never call the public request with another app in front: it would maximize that real window.
            if (Desktop.Foreground() != handle)
            {
                Checks.Skip("The check window could not take the foreground, so full screen was not exercised");
                return;
            }
            string own = "";
            try { Desktop.SetFullScreen(true); }
            catch (UserIssue e) { own = e.Message; }
            Checks.Check(own == "Bring a window to the front." && window.WindowState == WindowState.Normal,
                "Full screen declines Doom's Magic's own window · " + own);
            Checks.Check(Desktop.SetFullScreen(true, handle) && window.WindowState == WindowState.Maximized,
                "Enter full screen maximizes the front window");
            Checks.Check(!Desktop.SetFullScreen(true, handle) && window.WindowState == WindowState.Maximized,
                "A second request for full screen changes nothing");
            Checks.Check(Desktop.SetFullScreen(false, handle) && window.WindowState == WindowState.Normal,
                "Exit full screen restores the window");
            Checks.Check(!Desktop.SetFullScreen(false, handle), "A second request to leave full screen changes nothing");

            fixedSize.Show();
            fixedSize.Activate();
            await Task.Delay(200);
            nint rigid = new System.Windows.Interop.WindowInteropHelper(fixedSize).Handle;
            string refused = "";
            try { Desktop.SetFullScreen(true, rigid); }
            catch (UserIssue e) { refused = e.Message; }
            Checks.Check(refused == "This window doesn’t support full screen." && fixedSize.WindowState == WindowState.Normal,
                "A window that cannot be maximized is left alone");
            window.Activate();
            await Task.Delay(100);
            string stale = "";
            if (Desktop.Foreground() != rigid)
            {
                var resizable = new Window { Width = 300, Height = 160, ShowActivated = false, Topmost = true };
                resizable.Show();
                try { Desktop.SetFullScreen(true, new System.Windows.Interop.WindowInteropHelper(resizable).Handle); }
                catch (UserIssue e) { stale = e.Message; }
                finally { resizable.Close(); }
                Checks.Check(stale == "Couldn’t change full screen in the focused window.",
                    "A window that is no longer in front is not changed");
            }
        }
        finally
        {
            fixedSize.Close();
            window.Close();
        }
    }
}
#endif
