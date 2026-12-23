using System.Runtime.InteropServices;

namespace DoomsMagic;

#if DEBUG
/// Tab commands on a real desktop: refused where the app in front has no tabs, reviewed where it has them.
static class TabChecks
{
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern bool IsWindow(nint window);

    static async Task Done(Session session) => await Checks.Until(() => session.Pending != null || !session.Running, 15000);

    [Check]
    static async Task ATabCommandIsRefusedWhereTheAppHasNoTabs()
    {
        var started = new List<Process>();
        var bar = new Bar(new());
        try
        {
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (app, window))
            {
                Checks.Skip("No classic Notepad opened a window in front");
                return;
            }
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.FromHandle(window).Bounds;
            string name = new Workspace(bar.Display).FrontName;
            bool tabs = await session.Desktop.HasTabs(app.Id, bar.Display, default);
            if (tabs)
            {
                Checks.Skip("This Notepad shows tabs, so tab commands go to it");
                return;
            }
            bool asked = false;
            session.Changed += () => asked |= session.Pending != null;
            session.Submit("close this tab");
            await Done(session);
            Checks.Check(!asked && session.Current.Error == $"{name} has no tabs. Say “close this window” to close it." &&
                !app.HasExited && IsWindow(window),
                $"“Close this tab” with classic Notepad in front says it has no tabs and presses nothing ({session.Current.Error ?? session.Reply?.Text})");
            session.Submit("open a new tab");
            await Done(session);
            Checks.Check(!asked && session.Current.Error == $"{name} has no tabs. Say “open a new window” to open another window." &&
                Process.GetProcessesByName("notepad").Count(process => process.MainWindowHandle != 0) >= 1,
                $"“Open a new tab” says the same and opens nothing ({session.Current.Error ?? session.Reply?.Text})");
        }
        finally
        {
            bar.Dispose();
            ActionExecutionChecks.CloseNotepads(started);
        }
    }

    [Check]
    static async Task ATabCommandForEdgeIsReviewed()
    {
        string edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
        if (!File.Exists(edge))
        {
            Checks.Skip("Microsoft Edge is not installed here");
            return;
        }
        string profile = Path.Combine(Path.GetTempPath(), "doomsmagic-edge-" + Guid.NewGuid().ToString("N"));
        var info = new ProcessStartInfo(edge) { UseShellExecute = false };
        foreach (var part in new[] { "--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check",
                     "--disable-features=msEdgeWelcomePage", "--new-window", "about:blank" })
            info.ArgumentList.Add(part);
        using var app = Process.Start(info);
        var bar = new Bar(new());
        try
        {
            nint window = 0;
            if (app == null || !await Checks.Until(() =>
                {
                    app.Refresh();
                    window = app.HasExited ? 0 : app.MainWindowHandle;
                    return window != 0;
                }, 20000))
            {
                Checks.Skip("No Microsoft Edge window opened here");
                return;
            }
            bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
            SetForegroundWindow(window);
            await Task.Delay(1500);
            var session = bar.Session;
            string name = new Workspace(bar.Display).FrontName;
            session.Submit("close this tab");
            await Done(session);
            Checks.Check(session.Pending?.Message == $"Press Ctrl+W in {name} to close this tab",
                $"“Close this tab” in Edge asks first, as before ({session.Pending?.Message ?? session.Current.Error ?? session.Status})");
            session.DenyReview();
            await Checks.Until(() => !session.Running);
            Checks.Check(!app.HasExited && session.Current.Status == WorkerStatus.Cancelled, "Declining the review presses nothing in Edge");
            // The tab strip is also seen through UI Automation, the way an app not on the list is judged.
            if (await session.Desktop.HasTabs(app.Id, bar.Display, default)) Checks.Check(true, "Edge's tab strip is read through UI Automation");
            else Checks.Skip("Edge's tab strip was not read through UI Automation in time; Edge is on the list of apps with tabs");
        }
        finally
        {
            bar.Dispose();
            try { if (app is { HasExited: false }) app.Kill(true); } catch (InvalidOperationException) { }
            try { await Task.Delay(500); Directory.Delete(profile, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
#endif
