using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Documents;
using System.Windows.Interop;
using Drawing = System.Drawing;

namespace DoomsMagic;

/// The Windows half of the productivity tasks. Drafts and reviews appear in a window of
/// Doom's Magic's own that follows every change and never takes focus. Everything else goes to
/// the app Windows uses for that kind of file, or is shown in File Explorer when there is none.
sealed class WindowsProductivityHost : LocalProductivityHost
{
    [ModuleInitializer]
    internal static void Install() => ProductivityTools.DefaultHost = () => new WindowsProductivityHost();

    // One window per document for the whole app, so two conversations never show the same file twice.
    static readonly Dictionary<string, ProductivityDocument> views = new(StringComparer.OrdinalIgnoreCase);

    public override void VerifyTarget(string? expectedApp, DesktopDisplay display)
    {
        if (!display.Bounds.IsEmpty && (SystemDisplays.Screen(display) is not Forms.Screen screen ||
            SystemDisplays.Area(screen.Bounds) != display.Bounds))
            throw new UserIssue("The active display changed. Retry your request.");
        if (string.IsNullOrEmpty(expectedApp)) return;
        GetWindowThreadProcessId(GetForegroundWindow(), out int front);
        if (front <= 0 || front == Environment.ProcessId) return;
        string frontName;
        try
        {
            using var process = Process.GetProcessById(front);
            frontName = process.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { return; }
        if (!string.Equals(frontName, Regex.Replace(expectedApp, @"(?i)\.exe$", ""), StringComparison.OrdinalIgnoreCase))
            throw new UserIssue($"Target app changed from {expectedApp} to {frontName}. Draft preserved; retry when ready.");
    }

    protected override Task<string> Show(string path, string? preferredApp, DesktopDisplay display, CancellationToken token)
    {
        string name = Path.GetFileName(path);
        string full = Path.GetFullPath(path);
        if (preferredApp == DocumentViewer && Path.GetExtension(full).ToLowerInvariant() is ".rtf" or ".txt")
        {
            if (views.TryGetValue(full, out var open))
            {
                open.Reload();
            }
            else
            {
                var view = new ProductivityDocument(full, SystemDisplays.Screen(display)?.Bounds ?? default);
                view.Closed += (_, _) => views.Remove(full);
                views[full] = view;
                view.Show();
            }
            return Task.FromResult($"Opened {name} in Doom's Magic");
        }
        return Task.FromResult(OpenOrReveal(full));
    }

    protected override Task Browse(Uri url, DesktopDisplay display, CancellationToken token)
    {
        // A local link is shown, never run: opening it could start a program.
        if (url.IsFile) Reveal(url.LocalPath);
        else
        {
            try { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (Win32Exception e) { throw new UserIssue($"Could not open link {url.OriginalString}.", e); }
        }
        return Task.CompletedTask;
    }

    /// The window that shows a document, if it is open.
    internal static ProductivityDocument? View(string path) =>
        views.TryGetValue(Path.GetFullPath(path), out var view) ? view : null;

    /// Closes the document windows, or only those for files inside one folder.
    public static void CloseViews(string? folder = null)
    {
        string? prefix = folder == null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        foreach (var (path, view) in views.ToArray())
            if (prefix == null || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) view.Close();
    }

    /// Opens a file with the app Windows uses for it, or shows it in File Explorer when there is none.
    internal static string OpenOrReveal(string path)
    {
        string name = Path.GetFileName(path);
        if (Handler(Path.GetExtension(path)) is not string app)
        {
            Reveal(path);
            return $"Showed {name} in File Explorer";
        }
        Launch(path)?.Dispose();
        return $"Opened {name} in {Path.GetFileNameWithoutExtension(app)}";
    }

    internal static Process? Launch(string path)
    {
        try { return Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Win32Exception e) { throw new UserIssue($"Could not open {Path.GetFileName(path)} in a host application.", e); }
    }

    internal static void Reveal(string path) => FileReveal.Select(path);

    /// The program registered to open files with this extension, if any.
    internal static string? Handler(string extension)
    {
        if (extension.Length < 2) return null;
        const int ignoreUnknown = 0x400, executable = 2;
        int length = 0;
        AssocQueryStringW(ignoreUnknown, executable, extension, null, null, ref length);
        if (length <= 1) return null;
        var buffer = new StringBuilder(length);
        return AssocQueryStringW(ignoreUnknown, executable, extension, null, buffer, ref length) == 0 && buffer.Length > 0
            ? buffer.ToString() : null;
    }

    [DllImport("shlwapi", CharSet = CharSet.Unicode)]
    static extern int AssocQueryStringW(int flags, int kind, string association, string? extra, StringBuilder? output, ref int length);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
}

/// Shows a saved draft, review or report. It is read-only: the file on disk is the document,
/// and the buttons hand it to the mail app or to File Explorer when the person is ready.
sealed class ProductivityDocument : Window
{
    readonly string path;
    readonly RichTextBox body = new()
    {
        IsReadOnly = true, IsReadOnlyCaretVisible = false, BorderThickness = new(0), Background = Brushes.White,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    public ProductivityDocument(string path, Drawing.Rectangle screen)
    {
        this.path = path;
        string message = Path.ChangeExtension(path, ".eml");
        bool draft = Path.GetExtension(path).Equals(".rtf", StringComparison.OrdinalIgnoreCase) && File.Exists(message);
        Title = draft ? "Unsent draft" : Path.GetFileNameWithoutExtension(path);
        ShowActivated = false;
        Background = Brushes.White;
        Width = 560;
        Height = 620;
        WindowStartupLocation = WindowStartupLocation.Manual;

        var note = new TextBlock
        {
            Text = draft ? "Saved unsent. Nothing has been sent." : "Saved on this PC for review.",
            Foreground = Ink("#566678"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new(14, 0, 10, 0)
        };
        var actions = Row();
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        if (draft) actions.Children.Add(Btn("Open in mail app", () => Run(() => WindowsProductivityHost.OpenOrReveal(message)),
            "Opens the unsent message file. Sending stays up to you."));
        actions.Children.Add(Btn("Show in folder", () => Run(() => WindowsProductivityHost.Reveal(draft ? message : path))));
        var footer = new DockPanel { Background = Ink("#F3F6FA"), LastChildFill = false, Children = { note, actions } };
        DockPanel.SetDock(actions, Dock.Right);
        DockPanel.SetDock(footer, Dock.Bottom);
        Content = new DockPanel { Children = { footer, body } };

        // Sit at the right edge of the display the request came from, clear of the work in the middle.
        SourceInitialized += (_, _) =>
        {
            var area = (Forms.Screen.AllScreens.FirstOrDefault(candidate => candidate.Bounds == screen) ?? Forms.Screen.PrimaryScreen!).WorkingArea;
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            Width = Math.Max(320, Math.Min(Width, area.Width / scale - 48));
            Height = Math.Max(240, Math.Min(Height, area.Height / scale - 48));
            Left = area.Right / scale - Width - 24;
            Top = area.Top / scale + 24;
        };
        Reload();
    }

    /// Reads the file again after the tools saved a change.
    public void Reload()
    {
        var document = new FlowDocument { PagePadding = new(22), FontFamily = new("Segoe UI"), FontSize = 15 };
        var range = new TextRange(document.ContentStart, document.ContentEnd);
        try
        {
            if (Path.GetExtension(path).Equals(".rtf", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = File.OpenRead(path);
                range.Load(stream, DataFormats.Rtf);
            }
            else range.Text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            range.Text = $"{Path.GetFileName(path)} could not be read. Use Show in folder to open it.";
        }
        body.Document = document;
    }

    /// What the window shows, as plain text.
    public string Text => new TextRange(body.Document.ContentStart, body.Document.ContentEnd).Text;

    /// The underlined passages the window shows.
    public IReadOnlyList<string> Underlined
    {
        get
        {
            var found = new List<string>();
            void Visit(IEnumerable<Inline> inlines, bool inherited)
            {
                foreach (var inline in inlines)
                {
                    bool underlined = inherited || inline.TextDecorations.Any(decoration => decoration.Location == TextDecorationLocation.Underline);
                    if (inline is Span span) Visit(span.Inlines, underlined);
                    else if (inline is Run run && underlined && run.Text.Trim().Length > 0) found.Add(run.Text.Trim());
                }
            }
            foreach (var paragraph in body.Document.Blocks.OfType<Paragraph>()) Visit(paragraph.Inlines, false);
            return found;
        }
    }

    void Run(Action action)
    {
        try { action(); }
        catch (UserIssue issue) { MessageBox.Show(this, issue.Message, Title); }
    }
}

#if DEBUG
static class ProductivityChecks
{
    static string Scratch() => Path.Combine(Path.GetTempPath(), "doomsmagic-productivity-" + Guid.NewGuid().ToString("N"));

    static async Task<string> Issue(Func<Task> work)
    {
        try { await work(); }
        catch (UserIssue issue) { return issue.Message; }
        return "";
    }

    [Check]
    static async Task DraftsFollowEveryChangeInOneWindowAndStayUnsent()
    {
        string folder = Scratch();
        var desktop = SystemDisplays.Host();
        Checks.Check(ProductivityTools.DefaultHost() is WindowsProductivityHost, "The plain constructor uses the Windows host");
        var tools = new ProductivityTools(folder, new WindowsProductivityHost());
        tools.ConfigureContacts(new[] { new MailContact("Leah Brooks", "leah.brooks@example.test", null),
            new MailContact("Leah Stone", "leah.stone@example.test", null) });
        try
        {
            nint front = Desktop.Foreground();
            string reply = await tools.Perform("Draft an email to Leah Stone about Skydive", desktop);
            string saved = tools.ActiveDraft!.SavedFilePath!;
            var view = WindowsProductivityHost.View(saved);
            await Task.Delay(150);
            Checks.Check(reply.Contains("Left unsent") && view is { IsVisible: true } && view.Text.Contains("Subject: Skydive") &&
                view.Text.Contains("leah.stone@example.test"), "A new draft opens in a window of its own");
            Checks.Check(!view!.IsActive && Desktop.Foreground() == front, "The draft window does not take focus");

            await tools.Perform("Dictate Hi Leah, Skydive is on for Friday.", desktop);
            await tools.Perform("Underline every instance of Skydive", desktop);
            await tools.Perform("Change recipient to Leah Brooks", desktop);
            Checks.Check(ReferenceEquals(view, WindowsProductivityHost.View(saved)) && view.Text.Contains("Hi Leah,") &&
                view.Text.Contains("leah.brooks@example.test") && !view.Text.Contains("leah.stone@example.test"),
                "Edits and a corrected recipient refresh the same window");
            Checks.Check(view.Underlined.Contains("Skydive") && !view.Underlined.Any(text => text.Contains("Subject")),
                "Underlines show in the body and not in the subject" + (view.Underlined.Contains("Skydive") ? "" : ": " + string.Join(" | ", view.Underlined)));

            string message = File.ReadAllText(Path.ChangeExtension(saved, ".eml"));
            Checks.Check(message.Contains("X-Unsent: 1") && message.Contains("To: \"Leah Brooks\" <leah.brooks@example.test>") &&
                tools.ActiveDraft is { DraftOnlyLocked: true, Status: EmailDraftStatus.Draft },
                "The draft is saved as an unsent message file for the corrected recipient");
            Checks.Check((await Issue(() => tools.Perform("Send the email", desktop))).Contains("disabled") &&
                tools.ActiveDraft?.Recipient?.Email == "leah.brooks@example.test", "Sending stays blocked and the draft survives");

            tools.ConfigureRecipe("Pear tart", "2 cups flour\n??? smudged [illegible]\n4 ripe pears");
            await tools.Perform("make it a list with all the ingredients", desktop);
            string order = await tools.Perform("Order these ingredients from Local Fixture Market", desktop);
            var review = WindowsProductivityHost.View(tools.LastOrderReview!.ReviewFilePath!);
            Checks.Check(order.Contains("Stopped at review") && review is { IsVisible: true } &&
                review.Text.Contains("STOPPED BEFORE CHECKOUT") && review.Text.Contains("2 cups flour") &&
                (await Issue(() => tools.Perform("Place the order", desktop))).Contains("stopped at review"),
                "A fake checkout stops at a review window");
        }
        finally
        {
            WindowsProductivityHost.CloseViews(folder);
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
        Checks.Check(WindowsProductivityHost.View(Path.Combine(folder, "order-review.txt")) == null, "Closing leaves no draft windows behind");
    }

    [Check]
    static async Task HostRefusesMissingFilesUnsafeLinksAndAChangedDisplay()
    {
        var host = new WindowsProductivityHost();
        var desktop = SystemDisplays.Host();
        string folder = Scratch();
        Checks.Check((await Issue(() => host.OpenDocument(Path.Combine(folder, "absent.rtf"), LocalProductivityHost.DocumentViewer, desktop, default)))
            .Contains("missing"), "A missing document is reported instead of opened");
        Checks.Check((await Issue(() => host.OpenLink(new Uri("javascript:void(0)"), desktop, default))).Contains("Blocked unsupported link scheme") &&
            (await Issue(() => host.OpenLink(new Uri(Path.Combine(folder, "absent.html")), desktop, default))).Contains("not found"),
            "Script links and missing local links are refused");
        host.VerifyTarget(null, desktop);
        host.VerifyTarget("", default);
        string moved = "";
        try { host.VerifyTarget(null, desktop with { Bounds = desktop.Bounds.OffsetBy(7, 0) }); }
        catch (UserIssue issue) { moved = issue.Message; }
        Checks.Check(moved == "The active display changed. Retry your request.", "A display that changed stops the request");
        Checks.Check(WindowsProductivityHost.Handler(".doomsmagic-no-such-type") == null, "An unknown file type has no default app");
    }

    [Check]
    static async Task OtherFilesOpenInTheDefaultApp()
    {
        if (WindowsProductivityHost.Handler(".txt") is not string app)
        {
            Checks.Skip("No default app for text files on this system");
            return;
        }
        string folder = Scratch();
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "calendar-note.txt");
        File.WriteAllText(file, "Local draft, notifications not sent");
        Process? process = null;
        try
        {
            process = WindowsProductivityHost.Launch(file);
            if (process == null)
            {
                Checks.Skip("The default app for text files reuses a running process");
                return;
            }
            for (int i = 0; i < 40 && !process.HasExited && process.MainWindowHandle == 0; i++)
            {
                await Task.Delay(100);
                process.Refresh();
            }
            Checks.Check(!process.HasExited, "A saved file opens in " + Path.GetFileNameWithoutExtension(app));
        }
        finally
        {
            try { if (process is { HasExited: false }) { process.Kill(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception or TimeoutException) { }
            process?.Dispose();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
#endif
