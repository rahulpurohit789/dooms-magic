namespace DoomsMagic;

file sealed class MockWorkspaceDriver : WorkspaceDriver
{
    public sealed record Step(IReadOnlyList<RunningAppHandle> Running, Workspace Workspace,
        WindowContentState? ContentOverride = null);

    public List<Step> Steps;
    public Dictionary<string, Uri> Urls;
    public bool AxTrusted = true;
    public HashSet<int> MinimizedPids = new();
    public List<int> UnhideCalls = new();
    public List<int> ActivateCalls = new();
    public List<Uri> OpenCalls = new();
    public List<int> RestoreCalls = new();
    public int SleepCalls;
    public Action<int>? OnSleep;
    public TimeSpan OpenDelay = TimeSpan.Zero;

    int stepIndex;
    TimeSpan virtualNow = TimeSpan.FromHours(1);

    public MockWorkspaceDriver(IEnumerable<Step> steps, Dictionary<string, Uri>? urls = null)
    {
        Steps = steps.ToList();
        Urls = urls ?? new();
    }

    Step Current => Steps[Math.Min(stepIndex, Math.Max(0, Steps.Count - 1))];

    public IReadOnlyList<RunningAppHandle> RunningApps(string bundle) =>
        Current.Running.Where(app => string.Equals(app.Bundle, bundle, StringComparison.OrdinalIgnoreCase)).ToList();

    public bool Unhide(int pid)
    {
        UnhideCalls.Add(pid);
        return true;
    }

    public (bool Restored, bool AccessibilityAvailable) RestoreMinimized(int pid)
    {
        RestoreCalls.Add(pid);
        if (!AxTrusted) return (false, false);
        return MinimizedPids.Remove(pid) ? (true, true) : (false, true);
    }

    public bool Activate(int pid)
    {
        ActivateCalls.Add(pid);
        return true;
    }

    public Uri? ApplicationURL(string bundle, Uri? preferredURL) =>
        preferredURL ?? Urls.GetValueOrDefault(bundle);

    public async Task<RunningAppHandle> OpenApplication(Uri url, CancellationToken token)
    {
        OpenCalls.Add(url);
        if (OpenDelay > TimeSpan.Zero) await Task.Delay(OpenDelay, token);
        if (stepIndex + 1 < Steps.Count) stepIndex++;
        return Current.Running.FirstOrDefault() ?? new RunningAppHandle(999, "",
            Path.GetFileNameWithoutExtension(url.LocalPath), IsActive: false, IsHidden: false, IsFinishedLaunching: false);
    }

    public Workspace Snapshot(CGRect bounds) => Current.Workspace;

    public WindowContentState InspectContent(AppTarget target, RunningAppHandle handle, Workspace workspace,
        double minimumWindowSize, string? expectedTitle)
    {
        if (Current.ContentOverride is { } forced) return forced;
        if (!workspace.IsFrontmost(target.Bundle))
        {
            string? wrongTitle = workspace.PrimaryWindow(workspace.Front)?.Title;
            return new WindowContentState.WrongApp(workspace.FrontName, workspace.FrontBundle,
                wrongTitle is { Length: 0 } ? null : wrongTitle);
        }
        if (workspace.VisibleWindows(handle.Pid, minimumWindowSize).FirstOrDefault() is not { } window)
            return new WindowContentState.NoVisibleWindow();
        if (!handle.IsFinishedLaunching) return new WindowContentState.Loading("launching");
        if (window.Title.ToLowerInvariant().Contains("loading")) return new WindowContentState.Loading(window.Title);
        if (expectedTitle is { Length: > 0 })
        {
            if (window.Title.Length == 0) return new WindowContentState.Loading($"waiting for {expectedTitle}");
            if (!window.Title.ToLowerInvariant().Contains(expectedTitle.ToLowerInvariant()))
                return new WindowContentState.ExistingTabMismatch(window.Title, expectedTitle);
        }
        return new WindowContentState.Usable(window, AxTrusted ? target.Name : null, AxTrusted ? 6 : 0, AxTrusted);
    }

    public async Task Sleep(TimeSpan duration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SleepCalls++;
        virtualNow += duration;
        if (stepIndex + 1 < Steps.Count) stepIndex++;
        OnSleep?.Invoke(SleepCalls);
        await Task.Yield();
    }

    public TimeSpan Now() => virtualNow;
}

file sealed class FakeIndex : AppIndex
{
    public List<AppEntry> Installed = new();
    public List<AppEntry> Running = new();
    public int Scans, Invalidations;
    public IReadOnlyList<AppEntry> InstalledApps() { Scans++; return Installed.ToList(); }
    public IReadOnlyList<AppEntry> RunningApps() => Running.ToList();
    public void Invalidate() => Invalidations++;
}

// The live catalog is shared state, so these tests never run beside each other.
[Collection("AppCatalog")]
public class WorkspaceTargetingTests
{
    const string PhotoBooth = @"C:\Program Files\Photo Booth\PhotoBooth.exe";
    const string Photos = AppIdentity.Photos;
    const string Chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
    const string TextEdit = @"C:\Program Files\TextEdit\TextEdit.exe";
    const string Finder = @"C:\Windows\explorer.exe";
    const string Notes = @"C:\Windows\System32\notepad.exe";

    readonly CGRect screenBounds = new(0, 0, 1440, 900);

    static Uri Link(string name) => new(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\" + name + ".lnk");

    static Workspace FinderFront() => new(10, "File Explorer", Finder, Array.Empty<AppWindowState>());

    static List<AppEntry> FixtureInstalled() => new()
    {
        new("Photo Booth", PhotoBooth, Link("Photo Booth"), new[] { "photobooth" }, isInstalled: true),
        new("Photos", Photos, new Uri("shell:AppsFolder\\" + Photos), isInstalled: true, isRunning: true, pid: 101),
        new("Google Chrome", Chrome, Link("Google Chrome"), new[] { "chrome" }, isInstalled: true, isRunning: true, pid: 202),
        new("TextEdit", TextEdit, Link("TextEdit"), new[] { "text edit" }, isInstalled: true),
        new("Adobe Premiere Pro 2025", @"C:\Program Files\Adobe\Adobe Premiere Pro 2025\Adobe Premiere Pro.exe",
            Link("Adobe Premiere Pro 2025"), new[] { "premiere", "premiere pro" }, isInstalled: true),
        new("Shader Tool", @"C:\Program Files\Shader Tool\ShaderTool.exe", Link("Shader Tool"), isInstalled: true)
    };

    static AppCatalog FixtureCatalog()
    {
        var installed = FixtureInstalled();
        return AppCatalog.Merged(installed, Array.Empty<AppEntry>(), AppCatalog.Bound(AppCatalog.BuiltInKnown, installed));
    }

    [Fact]
    public void testResolutionAliasesBundleIdentityMultilingualAndConservativeRejection()
    {
        var catalog = FixtureCatalog();

        // Exact name, alias, normalized name, app identity, multilingual CJK, and article stripping
        Assert.Equal(PhotoBooth, AppTarget.ResolveResult("打开 Photo Booth", catalog).Target?.Bundle);
        Assert.Equal(PhotoBooth, AppTarget.ResolveResult("Could you please open photobooth?", catalog).Target?.Bundle);
        Assert.Equal(PhotoBooth, AppTarget.ResolveResult("open " + PhotoBooth, catalog).Target?.Bundle);
        Assert.Equal(PhotoBooth, AppTarget.ResolveResult("open PhotoBooth.exe", catalog).Target?.Bundle);
        Assert.Equal(Photos, AppTarget.ResolveResult("open " + Photos, catalog).Target?.Bundle);
        Assert.Equal(Chrome, AppTarget.ResolveResult("switch to chrome", catalog).Target?.Bundle);
        Assert.Equal(@"C:\Program Files\Shader Tool\ShaderTool.exe",
            AppTarget.ResolveResult("Open the shader tool", catalog).Target?.Bundle);
        Assert.Equal(TextEdit, AppTarget.ResolveResult("Hey Doom's Magic, open Text Edit app please", catalog).Target?.Bundle);
        Assert.Equal(AppMatchKind.BundleIdentifier,
            (AppTarget.ResolveResult("open PhotoBooth.exe", catalog) as AppResolution.Resolved)?.MatchKind);
        Assert.Equal(AppMatchKind.Alias,
            (AppTarget.ResolveResult("switch to chrome", catalog) as AppResolution.Resolved)?.MatchKind);

        // Web destination
        var web = Assert.IsType<AppResolution.WebDestination>(AppTarget.ResolveResult("Can you go to 2048?", catalog));
        Assert.Equal("play2048.co", web.Destination.Host);
        Assert.Equal("2048", web.Destination.ExpectedTitle);
        // An executable name is never a web address, even when no app has it
        Assert.IsType<AppResolution.Missing>(AppTarget.ResolveResult("open balatro.exe", catalog));

        // Conservative rejections
        Assert.Equal(new AppResolution.NotAnAppRequest(), AppTarget.ResolveResult("Don't open Notepad", catalog));
        Assert.Equal(new AppResolution.NotAnAppRequest(), AppTarget.ResolveResult("Open Notepad and search", catalog));
        Assert.Equal(new AppResolution.NotAnAppRequest(), AppTarget.ResolveResult("Open that", catalog));
        Assert.Equal(new AppResolution.NotAnAppRequest(), AppTarget.ResolveResult("Open the photo", catalog));
        Assert.Equal(new AppResolution.NotAnAppRequest(), AppTarget.ResolveResult("不要打开 Photo Booth", catalog));
    }

    [Fact]
    public void testPhotosVersusPhotoBoothDisambiguationAndExactNameFailures()
    {
        var catalog = FixtureCatalog();

        // Photo Booth never resolves to Photos, and Photos never resolves to Photo Booth
        Assert.Equal(PhotoBooth, AppTarget.ResolveResult("open Photo Booth", catalog).Target?.Bundle);
        Assert.Equal(Photos, AppTarget.ResolveResult("open Photos", catalog).Target?.Bundle);

        // Ambiguous prefix returns structured ambiguity + offline UserIssue
        var ambiguous = Assert.IsType<AppResolution.Ambiguous>(AppTarget.ResolveResult("open Photo", catalog));
        Assert.Equal("Photo", ambiguous.Query);
        var bundles = ambiguous.Candidates.Select(c => c.Bundle).ToHashSet();
        Assert.Contains(PhotoBooth, bundles);
        Assert.Contains(Photos, bundles);
        Assert.Equal("“Photo” matches multiple apps: Photo Booth, Photos. Say the full app name.",
            ambiguous.FailureIssue?.Message);
        Assert.Throws<UserIssue>(() => AppTarget.ResolveOrFail("open Photo", catalog));

        // Missing host returns exact-name failure suitable for local offline route
        var missing = Assert.IsType<AppResolution.Missing>(AppTarget.ResolveResult("open Balatro", catalog));
        Assert.Equal("Balatro", missing.Query);
        Assert.Equal("Couldn’t find an installed app named “Balatro”.", missing.FailureIssue?.Message);
        Assert.Throws<UserIssue>(() => AppTarget.ResolveOrFail("open Balatro", catalog));

        // A near miss names what is installed instead of opening it
        var near = Assert.IsType<AppResolution.Missing>(AppTarget.ResolveResult("open Shader Studio", catalog));
        Assert.Equal("Couldn’t find “Shader Studio”. Installed similar apps: Shader Tool.", near.FailureIssue?.Message);
        Assert.Null(AppTarget.ResolveOrFail("Open Notepad and search", catalog));
    }

    [Fact]
    public async Task testReuseAlreadyOpenHiddenMinimizedAndInactiveRunningTarget()
    {
        var target = new AppTarget("TextEdit", TextEdit, Link("TextEdit"));
        var win = new AppWindowState(50, 1, new CGRect(100, 100, 800, 600), "Notes.rtf");

        // 1. Hidden running process -> unhide + activate without calling openApplication
        var hiddenHandle = new RunningAppHandle(50, target.Bundle, "TextEdit", IsActive: false, IsHidden: true, IsFinishedLaunching: true);
        var visibleHandle = new RunningAppHandle(50, target.Bundle, "TextEdit", IsActive: true, IsHidden: false, IsFinishedLaunching: true);
        var front = new Workspace(50, "TextEdit", target.Bundle, new[] { win });
        var hiddenDriver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[]
        {
            new(new[] { hiddenHandle }, FinderFront()),
            new(new[] { visibleHandle }, front)
        });
        var hiddenOutcome = await target.OpenWithOutcome(screenBounds, hiddenDriver);
        Assert.True(hiddenOutcome.ReusedProcess);
        Assert.Equal(new[] { 50 }, hiddenDriver.UnhideCalls);
        Assert.Empty(hiddenDriver.OpenCalls);
        Assert.True(hiddenOutcome.Content.IsUsable);

        // 2. Minimized running process -> restoreMinimized without spawning a second process
        var bgHandle = new RunningAppHandle(50, target.Bundle, "TextEdit", IsActive: false, IsHidden: false, IsFinishedLaunching: true);
        var minDriver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[]
        {
            new(new[] { bgHandle }, FinderFront()),
            new(new[] { visibleHandle }, front)
        });
        minDriver.MinimizedPids = new() { 50 };
        var minOutcome = await target.OpenWithOutcome(screenBounds, minDriver);
        Assert.True(minOutcome.ReusedProcess);
        Assert.Equal(new[] { 50 }, minDriver.RestoreCalls);
        Assert.Empty(minDriver.OpenCalls);
        Assert.Contains(new LaunchEvent.ReusedExistingProcess(50, WasHidden: false, RestoredMinimized: true), minOutcome.Events);

        // 3. Inactive running target with 0 windows -> reopen through the shell (no second process)
        var reopenDriver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[]
        {
            new(new[] { bgHandle }, FinderFront()),
            new(new[] { visibleHandle }, front)
        });
        var reopenOutcome = await target.OpenWithOutcome(screenBounds, reopenDriver);
        Assert.True(reopenOutcome.ReusedProcess);
        Assert.Single(reopenDriver.OpenCalls);
        Assert.True(reopenOutcome.Content.IsUsable);
    }

    [Fact]
    public async Task testSlowLaunchAndLoadingToUsableVerification()
    {
        // Cold launch -> launching -> dark camera preview -> live usable preview
        var target = new AppTarget("Photo Booth", PhotoBooth, Link("Photo Booth"));
        var launching = new RunningAppHandle(77, target.Bundle, "Photo Booth", IsActive: true, IsHidden: false, IsFinishedLaunching: false);
        var launched = launching with { IsFinishedLaunching = true };
        var win = new AppWindowState(77, 9, new CGRect(200, 120, 900, 640), "Photo Booth");
        var frontWS = new Workspace(77, "Photo Booth", target.Bundle, new[] { win });

        var driver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[]
        {
            new(Array.Empty<RunningAppHandle>(), FinderFront()),
            new(new[] { launching }, frontWS),
            new(new[] { launched }, frontWS, new WindowContentState.Loading("camera preview initializing")),
            new(new[] { launched }, frontWS, new WindowContentState.Usable(win, "Photo Booth", 4, true))
        });

        var policy = AppLaunchPolicy.Default with { PollInterval = TimeSpan.FromMilliseconds(20) };
        var outcome = await target.OpenWithOutcome(screenBounds, driver, prompt: "打开 Photo Booth", policy: policy);
        Assert.True(outcome.Content.IsUsable);
        Assert.Single(driver.OpenCalls);
        Assert.False(outcome.ReusedProcess);
        Assert.Contains(new LaunchEvent.ContentStateObserved(new WindowContentState.Loading("launching")), outcome.Events);
        Assert.Contains(new LaunchEvent.ContentStateObserved(new WindowContentState.Loading("camera preview initializing")), outcome.Events);
    }

    [Fact]
    public async Task testBrowserExistingTabMismatchVersusMatchingTab()
    {
        // Distinguish existing unrelated tab, loading screen, and playable 2048 board
        var chrome = new AppTarget("Google Chrome", Chrome, Link("Google Chrome"));
        var handle = new RunningAppHandle(202, chrome.Bundle, "Google Chrome", IsActive: true, IsHidden: false, IsFinishedLaunching: true);
        var rect = new CGRect(0, 25, 1440, 875);
        var wrongTabWin = new AppWindowState(202, 11, rect, "New Tab");
        var loadingWin = new AppWindowState(202, 11, rect, "Loading...");
        var boardWin = new AppWindowState(202, 11, rect, "2048");
        Workspace Front(AppWindowState window) => new(202, "Google Chrome", chrome.Bundle, new[] { window });

        var policy = AppLaunchPolicy.Default with { ExpectedTitle = "2048" };

        // Existing tab mismatch is detected cleanly without falsely claiming usable board
        var mismatchDriver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[] { new(new[] { handle }, Front(wrongTabWin)) });
        var mismatchOutcome = await chrome.OpenWithOutcome(screenBounds, mismatchDriver, policy: policy);
        Assert.Equal(new WindowContentState.ExistingTabMismatch("New Tab", "2048"), mismatchOutcome.Content);

        // Loading screen transitions to playable 2048 board
        var loadingDriver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[]
        {
            new(new[] { handle }, Front(loadingWin)),
            new(new[] { handle }, Front(boardWin))
        });
        var readyOutcome = await chrome.OpenWithOutcome(screenBounds, loadingDriver, policy: policy);
        Assert.True(readyOutcome.Content.IsUsable);
        Assert.Contains(new LaunchEvent.ContentStateObserved(new WindowContentState.Loading("Loading...")), readyOutcome.Events);
    }

    [Fact]
    public async Task testWrongAppRecoveryAndSeparateEvidenceWithInFlightRepeat()
    {
        // Photos is in front when the user asks for Photo Booth, and repeats "Photo Booth" while it launches.
        var photoBooth = new AppTarget("Photo Booth", PhotoBooth, Link("Photo Booth"));
        var photosWin = new AppWindowState(101, 5, new CGRect(40, 40, 1000, 700), "Library");
        var boothWin = new AppWindowState(303, 8, new CGRect(120, 80, 900, 620), "Photo Booth");
        var boothHandle = new RunningAppHandle(303, photoBooth.Bundle, "Photo Booth", IsActive: true, IsHidden: false, IsFinishedLaunching: true);

        var photosFront = new Workspace(101, "Photos", Photos, new[] { photosWin });
        var boothFront = new Workspace(303, "Photo Booth", photoBooth.Bundle, new[] { boothWin, photosWin });

        var driver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[]
        {
            new(Array.Empty<RunningAppHandle>(), photosFront),
            new(new[] { boothHandle }, photosFront), // Photos still in front right after launch
            new(new[] { boothHandle }, boothFront)   // Recovered to Photo Booth
        });
        driver.OpenDelay = TimeSpan.FromMilliseconds(40);

        var policy = AppLaunchPolicy.Default with
        {
            PollInterval = TimeSpan.FromMilliseconds(150), RecoveryCooldown = TimeSpan.FromMilliseconds(100)
        };

        var coordinator = new AppLaunchCoordinator();
        var first = photoBooth.OpenWithOutcome(screenBounds, driver, "打开 Photo Booth", policy, coordinator);
        await Task.Delay(10);
        var second = photoBooth.OpenWithOutcome(screenBounds, driver, "Photo Booth", policy, coordinator);

        var outcome1 = await first;
        var outcome2 = await second;
        Assert.True(outcome1.RecoveredFromWrongApp);
        Assert.True(outcome1.Content.IsUsable);
        Assert.Single(driver.OpenCalls); // Repeat request must coalesce instead of spawning a second launch
        Assert.Contains(new LaunchEvent.WrongAppObserved("Photos", Photos, 101, "Library"), outcome1.Events);
        Assert.Contains(new LaunchEvent.RepeatRequestObserved("Photo Booth", true), outcome1.Events);
        Assert.Contains(new LaunchEvent.Recovered(Photos, photoBooth.Bundle, 303), outcome1.Events);
        Assert.Contains(new LaunchEvent.RepeatRequestObserved("Photo Booth", true), outcome2.Events);
    }

    [Fact]
    public async Task testDeniedAccessibilityStillVerifiesFrontmostWindow()
    {
        var notes = new AppTarget("Notepad", Notes, Link("Notepad"));
        var handle = new RunningAppHandle(88, notes.Bundle, "Notepad", IsActive: true, IsHidden: false, IsFinishedLaunching: true);
        var win = new AppWindowState(88, 12, new CGRect(60, 60, 700, 500), "Untitled - Notepad");

        var driver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[]
        {
            new(new[] { handle }, new Workspace(88, "Notepad", notes.Bundle, new[] { win }))
        });
        driver.AxTrusted = false;

        var outcome = await notes.OpenWithOutcome(screenBounds, driver);
        var usable = Assert.IsType<WindowContentState.Usable>(outcome.Content);
        Assert.Equal(88, usable.Window.Pid);
        Assert.Null(usable.MenuTitle);
        Assert.Equal(0, usable.ControlCount);
        Assert.False(usable.AccessibilityVerified);
    }

    [Fact]
    public async Task testCancellationStopsLaunchAndPreventsExtraSideEffects()
    {
        var target = new AppTarget("Photo Booth", PhotoBooth, Link("Photo Booth"));
        var launching = new RunningAppHandle(77, target.Bundle, "Photo Booth", IsActive: true, IsHidden: false, IsFinishedLaunching: false);
        var win = new AppWindowState(77, 9, new CGRect(200, 120, 900, 640), "Photo Booth");
        var ws = new Workspace(77, "Photo Booth", target.Bundle, new[] { win });

        var driver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[]
        {
            new(Array.Empty<RunningAppHandle>(), FinderFront()),
            new(new[] { launching }, ws)
        });

        var policy = AppLaunchPolicy.Default with
        {
            Timeout = TimeSpan.FromSeconds(10), PollInterval = TimeSpan.FromMilliseconds(25)
        };

        using var cancel = new CancellationTokenSource();
        driver.OnSleep = count => { if (count == 2) cancel.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => target.OpenWithOutcome(screenBounds, driver, policy: policy, token: cancel.Token));
        Assert.True(driver.SleepCalls <= 3);
        Assert.Single(driver.OpenCalls);
    }

    [Fact]
    public async Task testMissingHostThrowsActionableError()
    {
        var missing = new AppTarget("Balatro", @"C:\Games\Balatro\Balatro.exe");
        var driver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[] { new(Array.Empty<RunningAppHandle>(), FinderFront()) });
        var issue = await Assert.ThrowsAsync<UserIssue>(() => missing.OpenWithOutcome(screenBounds, driver));
        Assert.Equal("Balatro isn’t installed.", issue.Message);
        Assert.Empty(driver.OpenCalls);
    }

    [Fact]
    public async Task testRetryExhaustionOnPersistentWrongAppAndChangedTarget()
    {
        var photoBooth = new AppTarget("Photo Booth", PhotoBooth, Link("Photo Booth"));
        var photosWin = new AppWindowState(101, 5, new CGRect(40, 40, 1000, 700), "Photos");
        var boothHandle = new RunningAppHandle(303, photoBooth.Bundle, "Photo Booth", IsActive: false, IsHidden: false, IsFinishedLaunching: true);
        var photosFront = new Workspace(101, "Photos", Photos, new[] { photosWin });

        var driver = new MockWorkspaceDriver(new MockWorkspaceDriver.Step[] { new(new[] { boothHandle }, photosFront) });
        var policy = AppLaunchPolicy.Default with
        {
            Timeout = TimeSpan.FromMilliseconds(300), PollInterval = TimeSpan.FromMilliseconds(50),
            RecoveryCooldown = TimeSpan.FromMilliseconds(100), MaxRecoveryAttempts = 2
        };

        var issue = await Assert.ThrowsAsync<UserIssue>(() => photoBooth.OpenWithOutcome(screenBounds, driver, policy: policy));
        Assert.Equal("Expected Photo Booth, but Photos stayed in front.", issue.Message);
        Assert.Equal(2, driver.ActivateCalls.Count); // Recovery retries should be bounded by maxRecoveryAttempts

        // Workspace.matches detects changed front app, moved window, and tolerates title updates on the same window
        var click = new Step("click", X: 0.5, Y: 0.5);
        var w1 = new AppWindowState(303, 8, new CGRect(100, 100, 1000, 700), "Photo Booth");
        var w1Retitled = w1 with { Title = "Photo Booth - Live" };
        var w1Moved = w1 with { Bounds = new CGRect(200, 100, 1000, 700) };

        var before = new Workspace(303, "Photo Booth", PhotoBooth, new[] { w1 });
        var retitled = new Workspace(303, "Photo Booth", PhotoBooth, new[] { w1Retitled });
        var moved = new Workspace(303, "Photo Booth", PhotoBooth, new[] { w1Moved });
        var switched = new Workspace(101, "Photos", Photos, new[] { photosWin, w1 });

        // What the model reads names the app and its executable, never the folder it is in
        Assert.Equal("Front app: Photo Booth (PhotoBooth.exe). Visible windows: 1.", before.Summary);
        Assert.Equal("Front app: Photos (" + Photos + "). Visible windows front to back [x,y,w,h]: " +
            "[Photos \"Photos\" [0.028,0.044,0.694,0.778], Photo Booth \"Photo Booth\" [0.069,0.111,0.694,0.778]]. " +
            "Running apps: [Photo Booth, Photos].",
            Workspace.Describe("Photos", Photos, switched.Windows, new Dictionary<int, string> { [101] = "Photos", [303] = "Photo Booth" }, screenBounds));

        Assert.True(before.Matches(retitled, click, screenBounds));
        Assert.False(before.Matches(moved, click, screenBounds));
        Assert.False(before.Matches(switched, click, screenBounds));
        Assert.True(before.Matches(retitled, new Step("type", Text: "hello"), screenBounds));
        Assert.False(before.Matches(before, new Step("click", X: 0.01, Y: 0.01), screenBounds));
    }

    // The Mac test reads the apps installed on the Mac. Here an injected index stands in
    // for the Start Menu, and the desktop checks cover the real one.
    [Fact]
    public void testLiveMacCatalogResolution()
    {
        var index = new FakeIndex { Installed = FixtureInstalled() };
        var savedIndex = AppCatalog.Index;
        var savedClock = AppCatalog.Clock;
        var now = TimeSpan.FromMinutes(5);
        try
        {
            AppCatalog.Index = index;
            AppCatalog.Clock = () => now;
            AppCatalog.InvalidateCache();
            Assert.Equal(1, index.Invalidations);
            Assert.Equal(PhotoBooth, AppTarget.Resolve("打开 Photo Booth")?.Bundle);
            Assert.Equal(Photos, AppTarget.Resolve("open Photos")?.Bundle);
            Assert.Equal(TextEdit, AppTarget.Resolve("open " + TextEdit)?.Bundle);
            Assert.IsType<AppResolution.Ambiguous>(AppTarget.ResolveResult("open Photo"));
            Assert.Equal(1, index.Scans);

            // A newly installed app appears once the cache is thirty seconds old
            index.Installed.Add(new("Balatro", @"C:\Games\Balatro\Balatro.exe"));
            now += TimeSpan.FromSeconds(29);
            Assert.Null(AppTarget.Resolve("open Balatro"));
            now += TimeSpan.FromSeconds(1);
            Assert.Equal(@"C:\Games\Balatro\Balatro.exe", AppTarget.Resolve("open Balatro")?.Bundle);
            Assert.Equal(2, index.Scans);

            // A running app joins the catalog at once, under the identity of its installed copy
            index.Running.Add(new("Photo Booth", PhotoBooth, isRunning: true, pid: 404));
            var running = AppCatalog.Live.Entries.Single(e => e.Bundle == PhotoBooth);
            Assert.True(running.IsRunning);
            Assert.Equal(404, running.Pid);
            Assert.Equal(Link("Photo Booth"), running.Url);

            // Known names attach to the installed copy of a known app
            index.Installed.Add(new("Code", @"C:\Tools\VS Code\Code.exe"));
            AppCatalog.InvalidateCache();
            Assert.Equal(@"C:\Tools\VS Code\Code.exe", AppTarget.Resolve("open vscode")?.Bundle);
            Assert.Equal(AppIdentity.Notepad, AppTarget.Resolve("switch to Notepad")?.Bundle);
        }
        finally
        {
            AppCatalog.Index = savedIndex;
            AppCatalog.Clock = savedClock;
            AppCatalog.InvalidateCache();
        }
    }

    [Fact]
    public void testAppIdentityFamiliesAndCanonicalRunningIdentity()
    {
        var installed = new List<AppEntry>
        {
            new("Calculator", @"C:\Windows\System32\calc.exe"),
            new("Slack", @"C:\Users\Public\AppData\Local\slack\slack.exe"),
            new("Google Chrome", Chrome),
            new("Google Chrome Beta", @"C:\Program Files\Google\Chrome Beta\Application\chrome.exe")
        };

        Assert.Equal("notepad", AppIdentity.Stem(Notes));
        Assert.Equal("", AppIdentity.FileName(Photos));
        Assert.True(AppIdentity.IsPackaged(Photos));
        Assert.False(AppIdentity.IsPackaged(@"C:\Games\Wow!\Wow.exe"));

        // A launcher stub and the process it starts are one app
        Assert.Equal(installed[0].Bundle, AppIdentity.Canonical(@"C:\Windows\System32\win32calc.exe", installed));
        Assert.Equal(installed[0].Bundle, AppIdentity.Canonical("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", installed));
        Assert.Equal(installed[1].Bundle, AppIdentity.Canonical(@"C:\Users\Public\AppData\Local\slack\app-4.38.125\slack.exe", installed));
        // Two installed copies of one executable name stay apart
        string canary = @"C:\Users\Public\AppData\Local\Google\Chrome SxS\Application\chrome.exe";
        Assert.Equal(canary, AppIdentity.Canonical(canary, installed));
        Assert.Equal(Chrome, AppIdentity.Canonical(Chrome.ToUpperInvariant(), installed));
        // Similar names are different apps
        Assert.False(AppIdentity.SameApp(Notes, @"C:\Program Files\Notepad++\notepad++.exe"));
        Assert.Equal(@"C:\Program Files\Notepad++\notepad++.exe",
            AppIdentity.Canonical(@"C:\Program Files\Notepad++\notepad++.exe", new[] { new AppEntry("Notepad", Notes) }));
        // An identity adopted after a launch maps to the app that was asked for
        var adopted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [@"C:\Games\Balatro\love.exe"] = @"C:\Games\Balatro\Balatro.exe" };
        Assert.Equal(@"C:\Games\Balatro\Balatro.exe", AppIdentity.Canonical(@"C:\Games\Balatro\love.exe", installed, adopted));

        // Notepad never resolves to Notepad++ and the other way round
        var catalog = AppCatalog.Merged(new[]
        {
            new AppEntry("Notepad", Notes), new AppEntry("Notepad++", @"C:\Program Files\Notepad++\notepad++.exe")
        }, Array.Empty<AppEntry>(), Array.Empty<AppEntry>());
        Assert.Equal(Notes, AppTarget.ResolveResult("open Notepad", catalog).Target?.Bundle);
        Assert.Equal(@"C:\Program Files\Notepad++\notepad++.exe", AppTarget.ResolveResult("open Notepad++", catalog).Target?.Bundle);
        Assert.IsType<AppResolution.Ambiguous>(AppTarget.ResolveResult("open Notep", catalog));
    }
}
