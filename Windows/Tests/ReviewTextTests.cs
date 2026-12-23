using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace DoomsMagic;

/// What reviews and replies say: the data line for who chose a step, tab commands where there are no tabs, and
/// the reply to a chart type change.
public class ReviewTextTests
{
    const string Offline = "Offline mode: no screen or audio data is sent to an external provider.";

    static string Provider(string kind) => kind == Profile.Tools
        ? "Doom's Magic keeps screenshots and audio in memory for the active request; configured endpoint retention follows that server's policy."
        : $"Doom's Magic does not retain audio or screen captures after the request; requests sent to {kind} follow your provider account's data policy.";

    // The data line each origin gets in each profile: only a model's own step names the provider.
    [Theory]
    [InlineData("Person", ReviewPolicy.Demo)]
    [InlineData("Person", Profile.Chat)]
    [InlineData("Person", Profile.Tools)]
    [InlineData("PersonAfterFix", Profile.Anthropic)]
    [InlineData("Rule", Profile.Gemini)]
    [InlineData("Model", Profile.Chat)]
    [InlineData("Model", Profile.Tools)]
    [InlineData("Model", Profile.Anthropic)]
    public void EveryReviewStatesWhatThatStepSends(string origin, string provider)
    {
        var chooser = Enum.Parse<Chooser>(origin);
        string expected = chooser == Chooser.Model ? Provider(provider) : provider == ReviewPolicy.Demo ? Offline : DataBoundaryNotice.NothingSent;
        var context = new ReviewContext("close this tab", provider, "Notepad", "Notepad") { Chooser = chooser };
        string Line(ReviewDecision decision) => Assert.IsType<ReviewDecision.RequireReview>(decision).Request.DataBoundary.LocalRetentionNote;
        // A shortcut, a typed edit, a selection heard after a fix, the task history and an unknown tool.
        Assert.Equal(expected, Line(ReviewPolicy.Evaluate(new Step("shortcut", Text: "close tab"), context)));
        Assert.Equal(expected, Line(ReviewPolicy.EvaluateKind("type", "Insert “hi” in Notepad", "hi", context)));
        Assert.Equal(expected, Line(ReviewPolicy.EvaluateKind("selection", "Read the selected text and use it locally", "",
            context with { Chooser = chooser == Chooser.Model ? Chooser.Model : Chooser.PersonAfterFix })));
        Assert.Equal(expected, Line(ReviewPolicy.EvaluateKind("history", "Show 2 earlier tasks on screen", "", context)));
        Assert.Equal(expected, Line(ReviewPolicy.EvaluateCommand(new Step("format-disk"), context)));
        // A chart or a draft runs, and its passing check says the same.
        var shield = Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.EvaluateCommand(new Step("bar"), context)).Notice;
        Assert.Equal(expected, shield?.LocalRetentionNote);
    }

    [Fact]
    public void AnOfflineCommandInATextOnlyProfileSaysNothingIsSent() => MainActor.Run(async () =>
    {
        var (session, desktop, model) = EverydayRequests.Make(new Profile { Kind = Profile.Chat, Model = "gpt-4o" }, "Microsoft Edge");
        string? line = null;
        await EverydayRequests.Drive(session, desktop, "Close this tab.", beforeAllowing: _ => line = session.ReviewGate.ActiveRequest?.DataBoundary.LocalRetentionNote);
        Assert.Equal(DataBoundaryNotice.NothingSent, line);
        Assert.Empty(model.Asked);
        Assert.Equal(new[] { "keys ctrl+w" }, desktop.Driver.Sent);
        // The same shortcut chosen by the model names the provider.
        model.Replies.Enqueue("""{"action":"shortcut","text":"close tab"}""");
        await EverydayRequests.Drive(session, desktop, "please close the tab I'm looking at",
            beforeAllowing: _ => line = session.ReviewGate.ActiveRequest?.DataBoundary.LocalRetentionNote);
        Assert.Equal(Provider(Profile.Chat), line);
    });

    [Fact]
    public void TheAppsKnownToHaveTabs()
    {
        foreach (var (name, identity) in new[]
        {
            ("Microsoft Edge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"), ("Google Chrome", "Google Chrome"),
            ("Firefox", @"C:\Program Files\Mozilla Firefox\firefox.exe"), ("Brave", @"C:\Brave\brave.exe"), ("Opera", @"C:\Opera\opera.exe"),
            ("Vivaldi", @"C:\Vivaldi\vivaldi.exe"), ("Arc", @"C:\Arc\Arc.exe"), ("Terminal", "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App"),
            ("Visual Studio Code", @"C:\VS Code\Code.exe"), ("Notepad++", @"C:\Notepad++\notepad++.exe")
        })
            Assert.True(TabbedApps.Known(name, identity), name);
        // Notepad and File Explorer have tabs only on some builds, so their window decides, as for apps not listed.
        foreach (var (name, identity) in new[]
        {
            ("Notepad", @"C:\Windows\System32\notepad.exe"), ("Notepad", "Microsoft.WindowsNotepad_8wekyb3d8bbwe!App"),
            ("File Explorer", @"C:\Windows\explorer.exe"), ("Calculator", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"),
            ("Windows Command Processor", @"C:\Windows\System32\cmd.exe")
        })
            Assert.False(TabbedApps.Known(name, identity), name);
        Assert.Equal(new[] { "close tab", "new tab", "reopen tab", "next tab", "previous tab" },
            Shortcut.All.Where(TabbedApps.Needs).Select(shortcut => shortcut.Name));
        Assert.Equal("Notepad has no tabs. Say “close this window” to close it.", TabbedApps.NoTabs("Notepad", Shortcut.Find("close tab")!));
        Assert.Equal("Notepad has no tabs. Say “open a new window” to open another window.", TabbedApps.NoTabs("Notepad", Shortcut.Find("new tab")!));
        Assert.Equal("Notepad has no tabs.", TabbedApps.NoTabs("Notepad", Shortcut.Find("next tab")!));
    }

    [Fact]
    public void ATabCommandForAnAppWithoutTabsPressesNothing() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = EverydayRequests.Make(null, "Notepad");
        foreach (var (words, said) in new[]
        {
            ("close this tab", "Notepad has no tabs. Say “close this window” to close it."),
            ("open a new tab", "Notepad has no tabs. Say “open a new window” to open another window."),
            ("next tab", "Notepad has no tabs.")
        })
        {
            Assert.Empty(await EverydayRequests.Drive(session, desktop, words));
            Assert.Equal(said, session.Current.Error);
        }
        // Closing the window is still there, behind its review.
        Assert.Single(await EverydayRequests.Drive(session, desktop, "close this window"));
        Assert.Equal(new[] { "keys alt+f4" }, desktop.Driver.Sent);

        // A model that chooses a tab command for an app without tabs is refused the same way.
        var (vision, screen, model) = EverydayRequests.Make(new Profile { Kind = Profile.Chat, Model = "gpt-4o" }, "Notepad");
        model.Replies.Enqueue("""{"action":"key","text":"ctrl+w"}""");
        Assert.Empty(await EverydayRequests.Drive(vision, screen, "please close the tab I'm looking at"));
        Assert.Equal("Notepad has no tabs. Say “close this window” to close it.", vision.Current.Error);
        Assert.Empty(screen.Driver.Sent);

        // A browser has tabs, so the command is reviewed and pressed as before.
        var (browser, edge, _) = EverydayRequests.Make(null, "Microsoft Edge");
        Assert.Equal(new[] { "Press Ctrl+W in Microsoft Edge to close this tab" }, await EverydayRequests.Drive(browser, edge, "close this tab"));
        Assert.Equal(new[] { "keys ctrl+w" }, edge.Driver.Sent);
    });

    [Fact]
    public void AChartTypeChangeSaysWhatItChanged()
    {
        var tools = new Tools();
        var bars = new Step("bar", Labels: new[] { "Live", "Fixture" }, Values: new[] { 2d, 44d });
        var first = tools.Chart(bars);
        Assert.Equal("Opened Overview in Doom's Magic", tools.Shown(first));
        tools.KeepChart(bars, first, new byte[] { 1 });
        foreach (var (words, kind) in new[] { ("make it a pie chart", "pie"), ("make it a donut chart", "donut"), ("make it a bar chart", "bar") })
        {
            var command = Tools.Direct(words)!;
            var chart = tools.Chart(command);
            Assert.Equal($"Changed Overview to a {kind} chart", tools.Shown(chart));
            tools.KeepChart(command, chart, new byte[] { 1 });
        }
        // New numbers are a new chart, and so is the same kind again.
        Assert.Equal("Opened Overview in Doom's Magic", tools.Shown(tools.Chart(bars with { Values = new[] { 3d, 4d } })));
        Assert.Equal("Opened Overview in Doom's Magic", tools.Shown(tools.Chart(new Step("bar"))));
    }

    // A local tool acts in no app but Calculator: its review never names the app in front, and none is a file action
    // unless it writes a file.
    [Fact]
    public void ALocalToolReviewNamesWhatItDoesAndWhere()
    {
        var context = new ReviewContext("Open Calculator and add 2 and 2", Profile.Chat, "Microsoft Edge", "msedge.exe", "New Tab - Microsoft Edge")
            { Chooser = Chooser.Person, ActionsOff = true };
        var sum = Assert.IsType<ReviewDecision.RequireReview>(ReviewPolicy.EvaluateCommand(new Step("calculate", Text: "2+2"), context)).Request;
        Assert.Equal(("Review action", "Enter 2+2 in Calculator", "Enter 2+2 in Calculator", "Calculator"), (sum.Title, sum.ActionLabel, sum.Summary, sum.AppName));
        Assert.Equal("Asks because desktop actions are off for this model.", sum.Scope);
        Assert.Equal(DataBoundaryNotice.NothingSent, sum.DataBoundary.LocalRetentionNote);
        Assert.DoesNotContain(new ReviewOption.AllowForApp(), sum.Options);
        foreach (string tool in new[] { "bar", "pie", "donut", "document", "summary", "reveal", "answer" })
            Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.EvaluateCommand(new Step(tool, Text: "x"), context));
        var unknown = Assert.IsType<ReviewDecision.RequireReview>(ReviewPolicy.EvaluateCommand(new Step("format-disk"), context)).Request;
        Assert.Equal(("Review action", null), (unknown.Title, unknown.AppName));
        Assert.DoesNotContain("Edge", unknown.Summary + unknown.ActionLabel);
        Assert.Equal("Asks every time: Doom's Magic doesn't know this action.", unknown.Scope);
        // The sum a model chose names its provider.
        var chosen = Assert.IsType<ReviewDecision.RequireReview>(ReviewPolicy.EvaluateCommand(new Step("calculate", Text: "2+2"),
            context with { Chooser = Chooser.Model })).Request;
        Assert.Contains("requests sent to OpenAI compatible", chosen.DataBoundary.LocalRetentionNote);
    }

    [Fact]
    public void ASumForCalculatorInATextOnlyProfileIsReviewedAsASum() => MainActor.Run(async () =>
    {
        var (session, desktop, model) = EverydayRequests.Make(new Profile { Kind = Profile.Chat, Model = "qwen2.5:3b" }, "Microsoft Edge");
        ReviewRequest? asked = null;
        await EverydayRequests.Drive(session, desktop, "Open Calculator and add 2 and 2.", beforeAllowing: _ => asked = session.ReviewGate.ActiveRequest);
        Assert.Equal(("Review action", "Enter 2+2 in Calculator", "Calculator"), (asked?.Title, asked?.ActionLabel, asked?.AppName));
        Assert.Equal("Asks because desktop actions are off for this model.", asked?.Scope);
        Assert.Equal(DataBoundaryNotice.NothingSent, asked?.DataBoundary.LocalRetentionNote);
        Assert.Equal(new[] { "tool calculate 2+2" }, desktop.Effects);
        Assert.Empty(model.Asked);
    });

    static readonly Profile TextOnly = new() { Kind = Profile.Chat, Model = "qwen2.5:3b" };
    static readonly Profile Vision = new() { Kind = Profile.Chat, Model = "gpt-4o", ScreenContext = true, Control = true };
    const string Follows = "Choose a model that follows JSON instructions in Manage Models (grid button or tray).";
    const string FollowsVision = "For clicks and typing, choose a vision model that follows JSON instructions in Manage Models (grid button or tray).";

    // A step a model chose that names something not there says it was the model's choice and that nothing was done.
    [Theory]
    [InlineData("text", """{"action":"click","text":"Google"}""",
        "Doom's Magic did nothing on your PC. The model chose to click “Google”, which isn’t in Calculator. " + Follows)]
    [InlineData("text", """{"action":"click","text":"Twin"}""",
        "Doom's Magic did nothing on your PC. The model chose to click “Twin”, which Calculator shows more than once. " + Follows)]
    [InlineData("text", """{"action":"type","text":"Paris"}""",
        "Doom's Magic did nothing on your PC. The model chose to type “Paris”, but Calculator has no text field ready for typing. " + Follows)]
    [InlineData("text", """{"action":"open","text":"Frobnicator"}""",
        "Doom's Magic did nothing on your PC. The model chose to open “Frobnicator”, which isn’t an installed app. " + Follows)]
    [InlineData("vision", """{"action":"click","text":"Google"}""",
        "Doom's Magic did nothing on your PC. The model chose to click “Google”, which isn’t in Calculator. " + FollowsVision)]
    [InlineData("vision", """{"action":"open","text":"Frobnicator"}""",
        "Doom's Magic did nothing on your PC. The model chose to open “Frobnicator”, which isn’t an installed app. " + FollowsVision)]
    public void AModelsStepWhoseTargetIsNotThereSaysSo(string contract, string reply, string said) => MainActor.Run(async () =>
    {
        var (session, desktop, model) = EverydayRequests.Make(contract == "vision" ? Vision : TextOnly, "Calculator");
        desktop.Controls.Add(new FakeControl { Name = "Twin", Frame = new(10, 10, 40, 20) });
        desktop.Controls.Add(new FakeControl { Name = "Twin", Frame = new(300, 10, 40, 20) });
        desktop.NoField = true;
        model.Replies.Enqueue(reply);
        var reviews = await EverydayRequests.Drive(session, desktop, "What is the capital of France?");
        Assert.Empty(reviews);
        Assert.Empty(desktop.Changes);
        Assert.Equal(said, session.Current.Error);
    });

    [Fact]
    public void ThePersonsOwnCommandsKeepTheirWords() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = EverydayRequests.Make(null, "Calculator");
        await EverydayRequests.Drive(session, desktop, "click Google");
        Assert.Equal("Couldn’t identify one visible “Google” control in Calculator.", session.Current.Error);
        desktop.NoField = true;
        await EverydayRequests.Drive(session, desktop, "type Paris");
        Assert.Equal(FocusedEdit.NoField, session.Current.Error);
        session.Submit("open Frobnicator");
        Assert.Equal("Couldn’t find an installed app named “Frobnicator”.", session.Status);
    });
}
