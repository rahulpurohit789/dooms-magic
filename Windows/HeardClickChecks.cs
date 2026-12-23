#if DEBUG
namespace DoomsMagic;

static class HeardClickChecks
{
    /// Whisper often writes “Click 7 in Calculator” as “Click 7 and Calculator”. Either way the real
    /// Calculator gets its 7 pressed after review, and pointing works the same way.
    [Check]
    static async Task AClickHeardWithAndPressesTheKeyInCalculator()
    {
        var desktop = new Desktop { Screen = Forms.Screen.PrimaryScreen!.Bounds };
        var bar = new Bar(new());
        var began = DateTime.Now.AddSeconds(-1);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            bool open;
            try { open = await Calculator.Enter("1", desktop, limit.Token); }
            catch (Exception e) when (e is OperationCanceledException or UserIssue) { open = false; }
            if (!open)
            {
                Checks.Skip("Calculator is not available here, so a click heard with “and” is only checked by the Core tests");
                return;
            }
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
            bar.Open();
            await Checks.Until(() => bar.IsActive);
            session.Submit("Click 7 and Calculator");
            await Checks.Until(() => session.Pending != null || !session.Running, 15000);
            Checks.Check(session.Current.Title == "Click 7 in Calculator" && session.Pending?.Message.Contains("“7”") == true,
                $"“Click 7 and Calculator” asks to press 7 in Calculator ({session.Current.Title} · {session.Pending?.Message ?? session.Status})");
            session.Approve();
            await Checks.Until(() => session.Pending != null || !session.Running, 15000);
            string? shown = null;
            await Checks.Until(() => (shown = Calculator.Shown()) is { } now && Calculator.Digits(now) == "7");
            Checks.Check(session.Reply?.Text.StartsWith("Pressed 7") == true && shown != null && Calculator.Digits(shown) == "7",
                $"The allowed press puts 7 in Calculator ({session.Reply?.Text ?? session.Status} · {shown})");

            session.Submit("Point to 8 an Calculator");
            await Checks.Until(() => session.Pending != null || !session.Running, 15000);
            Checks.Check(session.Current.Title == "Point to 8 in Calculator" && session.Reply?.Text == "Located 8",
                $"“Point to 8 an Calculator” points to 8 in Calculator ({session.Reply?.Text ?? session.Status})");
        }
        finally
        {
            bar.Dispose();
            Calculator.CloseStartedSince(began);
            desktop.Clear();
        }
    }
}
#endif
