#if DEBUG
using System.Runtime.InteropServices;

namespace DoomsMagic;

// Listed shortcuts and window commands on a real desktop: each one asks first, reaches the app that was in
// front, and is refused once a different window is in front.
static class ShortcutChecks
{
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern nint FindWindowExW(nint parent,nint after,string cls,string? title);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern nint SendMessageW(nint window,int message,nint wide,string text);
    [DllImport("user32")] static extern nint SendMessageW(nint window,int message,nint wide,nint low);
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern bool IsIconic(nint window);
    [DllImport("user32")] static extern bool IsZoomed(nint window);
    const int WM_SETTEXT = 0x000C, EM_GETSEL = 0x00B0, EM_SETSEL = 0x00B1;

    static nint Field(nint window) => FindWindowExW(window,0,"Edit",null);

    // The selection of a Notepad field as start and end.
    static (int Start, int End) Selection(nint window)
    {
        long packed = SendMessageW(Field(window),EM_GETSEL,0,0);
        return ((int)(packed & 0xFFFF),(int)((packed >> 16) & 0xFFFF));
    }

    // The checks after this one compare the window in front before and after, so it is left settled.
    static async Task Settle(nint front)
    {
        if (front != 0) SetForegroundWindow(front);
        nint last = GetForegroundWindow();
        var still = Stopwatch.StartNew();
        for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 2000 && still.ElapsedMilliseconds < 400; await Task.Delay(25))
            if (GetForegroundWindow() != last)
            {
                last = GetForegroundWindow();
                still.Restart();
            }
    }

    static async Task Done(Session session) => await Checks.Until(() => session.Pending != null || !session.Running,15000);

    static async Task<string> Allowed(Session session,string words)
    {
        session.Submit(words);
        await Done(session);
        string asked = session.Pending?.Message ?? "";
        if (session.Pending != null) session.Approve();
        await Done(session);
        return asked;
    }

    [Check]
    static async Task AShortcutIsReviewedReachesTheAppAndIsRefusedForAnotherWindow()
    {
        var started = new List<Process>();
        nint front = GetForegroundWindow();
        var bar = new Bar(new());
        try
        {
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (_,first))
            {
                Checks.Skip("No classic Notepad opened a window in front");
                return;
            }
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.FromHandle(first).Bounds;
            SendMessageW(Field(first),WM_SETTEXT,0,"original text");
            string app = new Workspace(bar.Display).FrontName;

            // Ctrl+A is only proven by what typing does next: the whole text is replaced. Selecting changes nothing, so it runs at once.
            string asked = await Allowed(session,"select all");
            Checks.Check(asked == "" && session.Reply?.Text == $"Pressed Ctrl+A in {app}",
                $"Select all presses the keys without a review ({asked} · {session.Reply?.Text ?? session.Status})");
            await Allowed(session,"type replaced");
            Checks.Check(await Checks.Until(() => ActionExecutionChecks.NotepadText(first) == "replaced",2000),
                "Ctrl+A reached Notepad: typing replaced the whole text (" + ActionExecutionChecks.NotepadText(first) + ")");

            // A second window comes to the front while the review is open. Nothing is selected anywhere.
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (_,second))
            {
                Checks.Skip("Notepad did not open a second window in front");
                return;
            }
            SendMessageW(Field(second),WM_SETTEXT,0,"second");
            SendMessageW(Field(second),EM_SETSEL,0,0);
            SendMessageW(Field(first),EM_SETSEL,0,0);
            SetForegroundWindow(first);
            await Checks.Until(() => GetForegroundWindow() == first);
            // Enter changes the text and the request names no app, so it asks; a press would show as a line break.
            session.Submit("press enter");
            await Done(session);
            Checks.Check(session.Pending?.Message == $"Press Enter in {app}",
                "Press enter asks first for the window in front (" + (session.Pending?.Message ?? session.Status) + ")");
            SetForegroundWindow(second);
            await Checks.Until(() => GetForegroundWindow() == second);
            session.Approve();
            await Done(session);
            await Task.Delay(300);
            Checks.Check(session.Current.Status == WorkerStatus.Failed && ActionExecutionChecks.NotepadText(first) == "replaced" &&
                ActionExecutionChecks.NotepadText(second) == "second",
                "A key allowed after another window came to the front is refused and presses nothing (" + session.Status + ")");

            SetForegroundWindow(first);
            await Checks.Until(() => GetForegroundWindow() == first);
            await Allowed(session,"select all");
            Checks.Check(await Checks.Until(() => Selection(first) == (0,"replaced".Length),2000) && Selection(second) == (0,0),
                "With the first window in front again, Ctrl+A selects all of its text and nothing in the other window");

            asked = await Allowed(session,"maximize this window");
            Checks.Check(asked == "" && await Checks.Until(() => IsZoomed(first),2000),
                "Maximize this window maximizes the window that was in front without a review (" + asked + ")");
            asked = await Allowed(session,"minimize this window");
            Checks.Check(asked == "" && await Checks.Until(() => IsIconic(first),2000),
                "Minimize this window minimizes it without a review (" + asked + ")");
        }
        finally
        {
            bar.Dispose();
            ActionExecutionChecks.CloseNotepads(started);
            await Settle(front);
        }
    }
}
#endif
