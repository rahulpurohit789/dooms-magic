namespace DoomsMagic;

file sealed class FakePermissionClient : PermissionClient
{
    public bool ScreenRecording, Accessibility;
    public PermissionGrant Microphone = PermissionGrant.NotDetermined;
    public PermissionGrant SpeechRecognition = PermissionGrant.NotDetermined;
    public PermissionGrant Shortcut = PermissionGrant.Granted;

    public readonly List<string> RequestOrder = new();
    public readonly List<string> OpenedPanes = new();
    public int RevealCount, RelaunchCount, ElevatedCount;

    public bool GrantMicOnRequest, GrantSpeechOnRequest, GrantAccessibilityOnRequest, GrantScreenOnRequest, GrantShortcutOnRequest;

    public PermissionSnapshot Snapshot(bool requestedScreen, bool requestedControl) =>
        new(ScreenRecording, Accessibility, Microphone, SpeechRecognition, requestedScreen, requestedControl) { Shortcut = Shortcut };

    public Task RequestMicrophone()
    {
        RequestOrder.Add("mic");
        Microphone = GrantMicOnRequest ? PermissionGrant.Granted : PermissionGrant.Denied;
        return Task.CompletedTask;
    }

    public Task RequestRecognition()
    {
        RequestOrder.Add("speech");
        SpeechRecognition = GrantSpeechOnRequest ? PermissionGrant.Granted : PermissionGrant.Denied;
        return Task.CompletedTask;
    }

    public bool RequestAccessibility()
    {
        RequestOrder.Add("accessibility");
        if (GrantAccessibilityOnRequest) Accessibility = true;
        return Accessibility;
    }

    public bool RequestScreenRecording()
    {
        RequestOrder.Add("screen");
        if (GrantScreenOnRequest) ScreenRecording = true;
        return ScreenRecording;
    }

    public bool RequestShortcut()
    {
        RequestOrder.Add("shortcut");
        if (GrantShortcutOnRequest) Shortcut = PermissionGrant.Granted;
        return Shortcut.IsGranted;
    }

    public void OpenSettings(string pane) => OpenedPanes.Add(pane);
    public void RevealAppInExplorer() => RevealCount++;
    public void RelaunchApp() => RelaunchCount++;
    public void RelaunchElevated() => ElevatedCount++;
}

file sealed class FakeKeyStore : KeyStore
{
    public readonly Dictionary<string, string> Entries = new();
    public bool FailReads, FailWrites;

    public string Read(string account)
    {
        if (FailReads) throw new UserIssue("Credential Manager access denied.");
        return Entries.TryGetValue(account, out var key) ? key : "";
    }

    public void Write(string key, string account)
    {
        if (FailWrites) throw new UserIssue("Unable to save API key in Credential Manager.");
        if (key.Length == 0) Entries.Remove(account);
        else Entries[account] = key;
    }
}

public partial class FirstRunSetupTests
{
    static UserDefaults MakeDefaults() => new();

    /// A profiles file of its own for one test, the counterpart of a throwaway defaults suite.
    static string MakeLibraryFile() =>
        Path.Combine(Path.GetTempPath(), "doomsmagic-setup-tests", Guid.NewGuid().ToString("N"), "profiles.json");

    static ModelCandidate MakeCandidate(string id, string name, string provider = Profile.Chat,
        bool vision = true, bool actions = true, int score = 90)
    {
        var caps = new ModelCapabilities(
            Text: new CapabilityValue(true, CapabilityProvenance.ApiMetadata),
            Vision: new CapabilityValue(vision, CapabilityProvenance.ApiMetadata),
            StructuredJSON: new CapabilityValue(true, CapabilityProvenance.Inferred),
            Tools: new CapabilityValue(true, CapabilityProvenance.ApiMetadata),
            DesktopActions: new CapabilityValue(actions, CapabilityProvenance.Inferred),
            Pace: new PaceCapability(new[] { ModelPace.Standard, ModelPace.Fastest }, ModelPace.Standard,
                CapabilityProvenance.Inferred, null));
        return new ModelCandidate(id, name, provider, ModelAvailability.Available, caps,
            CapabilityProvenance.ApiMetadata, 128_000, Array.Empty<string>(), score);
    }

    static ModelCatalog MakeCatalog(string provider = Profile.Chat, string? endpoint = null,
        CatalogDiscoveryStatus status = CatalogDiscoveryStatus.Listed, ModelCandidate[]? candidates = null,
        ModelRecommendation? recommendation = null, string summary = "Discovered models.",
        string[]? gaps = null, bool retryable = false) =>
        new(
            RequestToken: Guid.NewGuid(),
            Provider: provider,
            Endpoint: endpoint ?? Profile.Endpoints[Profile.Chat],
            CatalogEndpoint: "https://api.openai.com/v1/models",
            Status: status,
            Candidates: candidates ?? Array.Empty<ModelCandidate>(),
            Tools: new[]
            {
                new DiscoveredTool("screen", ToolKind.ScreenContext, "Screen Context", true,
                    CapabilityProvenance.ApiMetadata, "Vision screenshots supported.")
            },
            Recommendation: recommendation,
            Probe: null,
            Summary: summary,
            Gaps: gaps ?? Array.Empty<string>(),
            FetchedAt: DateTimeOffset.UtcNow,
            Retryable: retryable);

    static async Task WaitUntil(Func<bool> condition, double timeout = 2)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed.TotalSeconds < timeout, "Timed out waiting for condition");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task TestPermissionsPartialGrantsAndRecoveryHints()
    {
        var defaults = MakeDefaults();
        var client = new FakePermissionClient();
        var coordinator = new PermissionsCoordinator(client, defaults, TimeSpan.FromMilliseconds(5));

        // Fresh launch: typed prompts work immediately even with nothing granted.
        Assert.True(coordinator.Snapshot.CanTypeCommands);
        Assert.False(coordinator.Snapshot.CanCaptureScreen);
        Assert.False(coordinator.Snapshot.CanControlDesktop);
        Assert.False(coordinator.Snapshot.CanUseVoice);
        Assert.Equal(new[] { "Screen visibility", "Desktop editing & clicks", "Voice input" },
            coordinator.Snapshot.DisabledCapabilities);

        // Grant screen capture only; skip the microphone and leave desktop control refused.
        client.GrantScreenOnRequest = true;
        await coordinator.Request(PermissionKind.ScreenRecording);
        await coordinator.Request(PermissionKind.Accessibility);

        Assert.True(coordinator.Snapshot.CanCaptureScreen);
        Assert.False(coordinator.Snapshot.CanControlDesktop);
        Assert.False(coordinator.Snapshot.CanUseVoice);
        Assert.True(coordinator.Snapshot.CanTypeCommands);
        Assert.True(coordinator.Snapshot.HasPartialGrants);
        Assert.False(coordinator.Snapshot.NeedsRelaunchHint);

        var axStatus = coordinator.Snapshot.Status(PermissionKind.Accessibility);
        Assert.Equal(PermissionGrant.NeedsSettings, axStatus.Grant);
        Assert.True(axStatus.CanRevealApp);
        Assert.NotNull(axStatus.RecoveryHint);

        coordinator.OpenSettings(PermissionKind.Accessibility);
        coordinator.RevealAppInExplorer();
        Assert.Equal(new[] { PermissionKind.Accessibility.SettingsPane }, client.OpenedPanes);
        Assert.Equal(1, client.RevealCount);

        // Losing the screen (for example a disconnected remote session) surfaces the relaunch hint.
        client.ScreenRecording = false;
        coordinator.Refresh();
        Assert.True(coordinator.Snapshot.NeedsRelaunchHint);
        Assert.True(coordinator.Snapshot.Status(PermissionKind.ScreenRecording).NeedsRelaunch);
        coordinator.RelaunchApp();
        Assert.Equal(1, client.RelaunchCount);
    }

    [Fact]
    public async Task SetupAllOpensAnAllowedMicrophoneOnce()
    {
        // Windows reports an allowed microphone as granted before anything has opened it.
        var client = new FakePermissionClient { Microphone = PermissionGrant.Granted, GrantMicOnRequest = true, GrantSpeechOnRequest = true,
            GrantAccessibilityOnRequest = true, GrantScreenOnRequest = true };
        var coordinator = new PermissionsCoordinator(client, MakeDefaults(), TimeSpan.FromMilliseconds(5));
        coordinator.SetupAll = true;
        await coordinator.RunSetupAll();
        Assert.Equal("mic", client.RequestOrder[0]);
        coordinator.SetupAll = true;
        await coordinator.RunSetupAll();
        Assert.Single(client.RequestOrder, step => step == "mic");
    }

    [Fact]
    public async Task TestPermissionsSetupAllRequestsScreenLastAndSupportsCancellation()
    {
        var client = new FakePermissionClient
        {
            GrantMicOnRequest = true, GrantSpeechOnRequest = true,
            GrantAccessibilityOnRequest = true, GrantScreenOnRequest = true
        };

        var coordinator = new PermissionsCoordinator(client, MakeDefaults(), TimeSpan.FromMilliseconds(5));
        coordinator.SetupAll = true;
        await coordinator.RunSetupAll();

        Assert.Equal(new[] { "mic", "speech", "accessibility", "screen" }, client.RequestOrder);
        Assert.True(coordinator.Snapshot.AllGranted);
        Assert.False(coordinator.SetupAll);

        // Cancellation while waiting on desktop control stops before screen capture.
        var blockedClient = new FakePermissionClient { GrantMicOnRequest = true, GrantSpeechOnRequest = true };

        var coordinator2 = new PermissionsCoordinator(blockedClient, MakeDefaults(), TimeSpan.FromMilliseconds(10));
        coordinator2.StartSetupAll();
        await Task.Delay(40);
        Assert.True(coordinator2.WaitingForSettings);
        coordinator2.CancelSetupAll();
        Assert.False(coordinator2.SetupAll);
        Assert.False(coordinator2.WaitingForSettings);
        await Task.Delay(40);
        Assert.DoesNotContain("screen", blockedClient.RequestOrder);
    }

    [Fact]
    public async Task TestFreshInstallDiscoverProbeSaveAndRelaunchWithN01Catalog()
    {
        string file = MakeLibraryFile();
        var store = new FakeKeyStore();

        var mini = MakeCandidate("gpt-4.1-mini", "GPT-4.1 Mini", score: 80);
        var recommended = MakeCandidate("gpt-4.1", "GPT-4.1", score: 100);
        var rec = new ModelRecommendation("gpt-4.1", Profile.Chat, true, true,
            "Supports vision and structured actions.", Array.Empty<string>(), CapabilityProvenance.ApiMetadata);
        var fixtureCatalog = MakeCatalog(candidates: new[] { mini, recommended }, recommendation: rec,
            summary: "Discovered 2 compatible models.");
        var fixtureProbe = new ProbeResult(ProbeStatus.Verified, Profile.Chat, Profile.Endpoints[Profile.Chat], "gpt-4.1",
            200, 142, "Verified text probe.", true, CapabilityProvenance.VerifiedProbe);

        var model = new ProfileSetupModel(new Preferences(), keyStore: store, file: file,
            discoverAction: (_, key, _) =>
            {
                Assert.Equal("sk-test-fixture-123456", key);
                return Task.FromResult(fixtureCatalog);
            },
            probeAction: (settings, key, _) =>
            {
                Assert.Equal("gpt-4.1", settings.Model);
                Assert.Equal("sk-test-fixture-123456", key);
                return Task.FromResult(fixtureProbe);
            });

        Assert.True(model.IsFreshInstall);
        Assert.True(ProfileSetupModel.NeedsModelSetup(model.Library));

        model.Key = "sk-test-fixture-123456";
        model.StartDiscovery();
        await WaitUntil(() => model.Discovery is DiscoveryState.Loaded);

        // Discovery chooses a model. Only applying the recommendation opts into its capabilities.
        Assert.Equal("gpt-4.1", model.Draft.Model);
        Assert.False(model.Draft.UsesScreen);
        Assert.False(model.Draft.AllowActions);
        model.ApplyRecommendation(rec);
        Assert.True(model.Draft.UsesScreen);
        Assert.True(model.Draft.AllowActions);
        Assert.Equal(CapabilityProvenance.ApiMetadata, model.Draft.Discovery?.Provenance);

        // Safe text probe verifies connection and updates provenance on the profile.
        model.StartProbe();
        await WaitUntil(() => model.Probe is ProbeRunState.Succeeded);
        Assert.Equal(CapabilityProvenance.VerifiedProbe, model.Draft.Discovery?.Provenance);
        Assert.Equal(142, model.Draft.Discovery?.LastProbe?.LatencyMs);

        var saved = model.Save();
        Assert.False(ProfileSetupModel.NeedsModelSetup(saved));

        // Simulate relaunch: reload the library from its file and verify profile, discovery snapshot, and key survive.
        var reloaded = Preferences.Load(file);
        var active = reloaded.Active;
        Assert.NotNull(active);
        Assert.Equal("gpt-4.1", active.Model);
        Assert.Equal(CapabilityProvenance.VerifiedProbe, active.Discovery?.Provenance);
        Assert.Equal("sk-test-fixture-123456", store.Read(active.Account));
        // No key reaches the profiles file.
        Assert.DoesNotContain("sk-test-fixture", File.ReadAllText(file));

        var reducedCatalog = MakeCatalog(candidates: new[] { mini });
        var relaunchedModel = new ProfileSetupModel(reloaded, keyStore: store, file: file,
            discoverAction: (_, _, _) => Task.FromResult(reducedCatalog));
        Assert.False(relaunchedModel.IsFreshInstall);
        Assert.Equal(active.Id, relaunchedModel.Draft.Id);
        Assert.True(relaunchedModel.HasStoredKey);
        Assert.Equal("sk-test-fixture-123456", relaunchedModel.ResolveEffectiveKey());
        relaunchedModel.StartDiscovery();
        await WaitUntil(() => relaunchedModel.LoadedCatalog != null);
        Assert.Equal("gpt-4.1", relaunchedModel.UnlistedModelID);
        Assert.Null(relaunchedModel.Draft.Discovery);
        Assert.True(relaunchedModel.ManualEntryExpanded);
        relaunchedModel.SelectCandidate(mini);
        Assert.Null(relaunchedModel.UnlistedModelID);
        Assert.Equal(mini.Id, relaunchedModel.Draft.Model);
    }

    [Fact]
    public void TestProviderKeyStaysBoundToOriginalDestination()
    {
        var store = new FakeKeyStore();
        var profile = new Profile { Kind = Profile.Chat, Endpoint = Profile.Endpoints[Profile.Chat], Model = "chat", KeyScope = Guid.NewGuid() };
        var library = new Preferences();
        library.Use(profile);
        store.Write("fixture", profile.Account);
        var model = new ProfileSetupModel(library, keyStore: store, file: MakeLibraryFile());
        model.Key = "unsaved";
        model.Draft = model.Draft with { Endpoint = "https://different.example/v1/chat/completions" };
        model.EndpointChanged();
        Assert.Equal("", model.ResolveEffectiveKey());
        var saved = model.Save().Active;
        Assert.NotNull(saved);
        Assert.Equal("", store.Read(saved.Account));
    }

    [Fact]
    public void TestExistingProfileEditAndChangedTargetMigratesKey()
    {
        string file = MakeLibraryFile();
        var store = new FakeKeyStore();

        var profile = new Profile { Kind = Profile.Gemini, Endpoint = Profile.Endpoints[Profile.Gemini], Model = "gemini-2.5-flash", KeyScope = Guid.NewGuid() };
        var library = new Preferences();
        library.Use(profile);
        library.Save(file);
        string oldAccount = profile.Account;
        store.Write("gm-secret-fixture-9876", oldAccount);

        // Switching Gemini model ID changes the URL/account; saved key migrates automatically.
        var model = new ProfileSetupModel(library, keyStore: store, file: file);
        model.Draft = model.Draft with { Name = "Gemini Pro", Model = "gemini-2.5-pro" };
        var updated = model.Save();
        var newActive = updated.Active;
        Assert.NotNull(newActive);
        string newAccount = newActive.Account;

        Assert.NotEqual(oldAccount, newAccount);
        Assert.Equal("", store.Read(oldAccount));
        Assert.Equal("gm-secret-fixture-9876", store.Read(newAccount));
        Assert.Equal("Gemini Pro", newActive.Title);

        // Delete removes both profile and stored key.
        var afterDelete = model.Delete();
        Assert.Null(afterDelete?.Active);
        Assert.Equal("", store.Read(newAccount));
    }

    [Fact]
    public async Task TestDiscoveryFailureRetryCancellationAndSecretSanitization()
    {
        var store = new FakeKeyStore();

        int counter = 0;
        const string secret = "sk-super-secret-value-9999";
        var claudeCandidate = MakeCandidate("claude-sonnet-4", "Claude Sonnet 4", provider: Profile.Anthropic);
        var claudeRec = new ModelRecommendation("claude-sonnet-4", Profile.Anthropic, true, true,
            "Recommended Anthropic model.", Array.Empty<string>(), CapabilityProvenance.ApiMetadata);
        var claudeCatalog = MakeCatalog(provider: Profile.Anthropic, endpoint: Profile.Endpoints[Profile.Anthropic],
            candidates: new[] { claudeCandidate }, recommendation: claudeRec, summary: "Discovered 1 model.");
        var failedCatalog = MakeCatalog(status: CatalogDiscoveryStatus.AccessDenied,
            summary: $"Unauthorized for key {secret}",
            gaps: new[] { $"Check key {secret} in provider dashboard." }, retryable: true);

        var model = new ProfileSetupModel(new Preferences(), keyStore: store, file: MakeLibraryFile(),
            discoverAction: async (_, _, token) =>
            {
                int attempt = Interlocked.Increment(ref counter);
                if (attempt == 1) return failedCatalog;
                if (attempt == 2)
                {
                    await Task.Delay(250, token);
                    return failedCatalog;
                }
                return claudeCatalog;
            },
            probeAction: (settings, key, _) => Task.FromResult(new ProbeResult(ProbeStatus.AccessDenied, settings.Kind,
                settings.Endpoint, settings.Model, 401, 55, $"Rejected key {key}", false, CapabilityProvenance.VerifiedProbe)));

        // 1. Failed catalog discovery sanitizes secret and opens manual fallback.
        model.Key = secret;
        model.StartDiscovery();
        await WaitUntil(() => model.Discovery is DiscoveryState.Failed);
        var failed = Assert.IsType<DiscoveryState.Failed>(model.Discovery);
        Assert.True(failed.Retryable);
        Assert.DoesNotContain(secret, failed.Message);
        Assert.Contains("[redacted]", failed.Message);
        Assert.All(failed.Gaps, gap => Assert.DoesNotContain(secret, gap));
        Assert.True(model.ManualEntryExpanded);

        // 2. Cancelled discovery suppresses stale response.
        model.StartDiscovery();
        await Task.Delay(20);
        model.CancelDiscovery();
        Assert.Equal(new DiscoveryState.Cancelled(), model.Discovery);

        // 3. Retry after switching provider succeeds cleanly.
        model.SelectProvider(Profile.Anthropic);
        model.Key = secret;
        model.StartDiscovery();
        await WaitUntil(() => model.Discovery is DiscoveryState.Loaded);
        Assert.Equal("claude-sonnet-4", model.Draft.Model);

        // 4. Failed probe also sanitizes secret.
        model.StartProbe();
        await WaitUntil(() => model.Probe is ProbeRunState.Failed);
        var probe = Assert.IsType<ProbeRunState.Failed>(model.Probe);
        Assert.Equal(ProbeStatus.AccessDenied, probe.Result?.Status);
        Assert.DoesNotContain(secret, probe.Message);
        Assert.Contains("[redacted]", probe.Message);
    }

    [Fact]
    public void TestDeniedKeychainDoesNotCorruptLibraryAndPermissionWarningsMatchState()
    {
        string file = MakeLibraryFile();
        var store = new FakeKeyStore { FailWrites = true };

        var model = new ProfileSetupModel(new Preferences(), keyStore: store, file: file);
        model.Draft = model.Draft with { Model = "gpt-4.1" };
        model.Key = "sk-fixture-key";

        Assert.Throws<UserIssue>(() => model.Save());
        Assert.Empty(model.Library.Profiles);
        Assert.False(File.Exists(file));

        // Permission warnings reflect mismatch between profile settings and Windows grants.
        model.Draft = model.Draft with { ScreenContext = true, AllowActions = true };
        var noPerms = PermissionSnapshot.Empty;
        Assert.Equal(2, model.PermissionWarnings(noPerms).Count);

        var screenOnly = new PermissionSnapshot(true, false, PermissionGrant.NotDetermined, PermissionGrant.NotDetermined, true, true);
        Assert.Single(model.PermissionWarnings(screenOnly));

        var bothGranted = new PermissionSnapshot(true, true, PermissionGrant.NotDetermined, PermissionGrant.NotDetermined, true, true);
        Assert.Empty(model.PermissionWarnings(bothGranted));
    }
}

// What Windows adds to the Mac permission model: the gates that exist only here.
public class WindowsPermissionGateTests
{
    [Fact]
    public void MicrophoneConsentReadsTheThreeWindowsSwitches()
    {
        Assert.Equal(PermissionGrant.Granted, LivePermissionClient.MapConsent("Allow", "Allow", "Allow", true));
        Assert.Equal(PermissionGrant.Granted, LivePermissionClient.MapConsent(null, null, null, true));
        Assert.Equal(PermissionGrant.Restricted, LivePermissionClient.MapConsent("Deny", "Allow", "Allow", true));
        Assert.Equal(PermissionGrant.Denied, LivePermissionClient.MapConsent("Allow", "deny", "Allow", true));
        Assert.Equal(PermissionGrant.Denied, LivePermissionClient.MapConsent("Allow", "Allow", "Deny", true));
        Assert.Equal(PermissionGrant.NeedsSettings, LivePermissionClient.MapConsent("Allow", "Allow", "Allow", false));
        // A refusal is reported before a missing device, because consent is what the person can change in Settings.
        Assert.Equal(PermissionGrant.Denied, LivePermissionClient.MapConsent(null, "Deny", null, false));
    }

    [Fact]
    public void MicrophoneHintsSeparateConsentFromAMissingDevice()
    {
        var consent = PermissionSnapshot.Empty with { Microphone = PermissionGrant.Denied };
        Assert.Contains("denied", consent.Status(PermissionKind.Microphone).RecoveryHint);
        var missing = PermissionSnapshot.Empty with { Microphone = PermissionGrant.NeedsSettings, InputDevice = false };
        Assert.Contains("No microphone is connected", missing.Status(PermissionKind.Microphone).RecoveryHint);
        var busy = PermissionSnapshot.Empty with { Microphone = PermissionGrant.NeedsSettings };
        Assert.Contains("could not be opened", busy.Status(PermissionKind.Microphone).RecoveryHint);
        Assert.Null((PermissionSnapshot.Empty with { Microphone = PermissionGrant.Granted }).Status(PermissionKind.Microphone).RecoveryHint);
    }

    [Fact]
    public void SpeechRuntimeNeedsBothFilesAndOnlyNagsAfterARequest()
    {
        Assert.Equal(PermissionGrant.Granted, LivePermissionClient.MapSpeech(true, true));
        Assert.Equal(PermissionGrant.NotDetermined, LivePermissionClient.MapSpeech(true, false));
        Assert.Equal(PermissionGrant.NotDetermined, LivePermissionClient.MapSpeech(false, true));
        Assert.Equal(PermissionGrant.NeedsSettings, LivePermissionClient.MapSpeech(false, true, requested: true));
        var status = (PermissionSnapshot.Empty with { SpeechRecognition = PermissionGrant.NeedsSettings })
            .Status(PermissionKind.SpeechRecognition);
        Assert.Contains("Get-Media.ps1 -Whisper", status.RecoveryHint);
        Assert.Equal("runtime", PermissionKind.SpeechRecognition.SettingsPane);
    }

    [Fact]
    public void ElevatedWindowsAreNamedWithoutRevokingDesktopControl()
    {
        Assert.Equal("", LivePermissionClient.ElevatedSummary(Array.Empty<string>()));
        Assert.Equal("Taskmgr, regedit", LivePermissionClient.ElevatedSummary(new[] { "Taskmgr", "regedit", "taskmgr", " " }));
        Assert.Equal("a, b, c and 2 more", LivePermissionClient.ElevatedSummary(new[] { "a", "b", "c", "d", "e" }));

        var snapshot = new PermissionSnapshot(true, true, PermissionGrant.Granted, PermissionGrant.Granted, true, true)
            { ElevatedApps = "Taskmgr" };
        Assert.True(snapshot.AllGranted);
        var status = snapshot.Status(PermissionKind.Accessibility);
        Assert.Equal(PermissionGrant.Granted, status.Grant);
        Assert.True(status.CanElevate);
        Assert.False(status.CanRevealApp);
        Assert.Contains("Taskmgr", status.RecoveryHint);

        var refused = PermissionSnapshot.Empty with { RequestedControl = true };
        Assert.True(refused.Status(PermissionKind.Accessibility).CanElevate);
        Assert.Null((snapshot with { ElevatedApps = "" }).Status(PermissionKind.Accessibility).RecoveryHint);
    }

    [Fact]
    public void CaptureExclusionIsReportedWithoutBlockingCapture()
    {
        var snapshot = new PermissionSnapshot(true, true, PermissionGrant.Granted, PermissionGrant.Granted, false, false)
            { CaptureExclusion = false };
        var status = snapshot.Status(PermissionKind.ScreenRecording);
        Assert.Equal(PermissionGrant.Granted, status.Grant);
        Assert.False(status.NeedsRelaunch);
        Assert.Contains("cannot hide Doom's Magic", status.RecoveryHint);
        Assert.True(snapshot.CanCaptureScreen);
    }

    [Fact]
    public async Task ShortcutIsItsOwnGateWithARetry()
    {
        var client = new FakePermissionClient { Shortcut = PermissionGrant.NeedsSettings };
        var coordinator = new PermissionsCoordinator(client, new UserDefaults(), TimeSpan.FromMilliseconds(5));
        Assert.Contains("Global shortcut", coordinator.Snapshot.DisabledCapabilities);
        Assert.False(coordinator.Snapshot.AllGranted);

        await coordinator.Request(PermissionKind.Shortcut);
        Assert.Equal(new[] { "shortcut" }, client.RequestOrder);
        Assert.Contains("Ctrl+Alt+G is in use", coordinator.StatusMessage);

        client.GrantShortcutOnRequest = true;
        await coordinator.Request(PermissionKind.Shortcut);
        Assert.True(coordinator.Snapshot.CanUseShortcut);
        Assert.Contains("Global shortcut", coordinator.Snapshot.EnabledCapabilities);
        Assert.Equal("", coordinator.StatusMessage);
    }

    [Fact]
    public async Task SetupAllRetriesTheShortcutBeforeScreenCapture()
    {
        var client = new FakePermissionClient
        {
            Shortcut = PermissionGrant.NeedsSettings, GrantShortcutOnRequest = true, GrantMicOnRequest = true,
            GrantSpeechOnRequest = true, GrantAccessibilityOnRequest = true, GrantScreenOnRequest = true
        };
        var coordinator = new PermissionsCoordinator(client, new UserDefaults(), TimeSpan.FromMilliseconds(5));
        int changes = 0;
        coordinator.Changed += () => changes++;
        coordinator.SetupAll = true;
        await coordinator.RunSetupAll();
        Assert.Equal(new[] { "mic", "speech", "accessibility", "shortcut", "screen" }, client.RequestOrder);
        Assert.True(coordinator.Snapshot.AllGranted);
        Assert.Equal("All permissions enabled.", coordinator.StatusMessage);
        Assert.True(changes > 0);
    }

    [Fact]
    public void EveryGateHasATitleDetailIconAndPlaceToFixIt()
    {
        Assert.Equal(5, PermissionKind.AllCases.Count);
        foreach (var kind in PermissionKind.AllCases)
        {
            Assert.NotEqual("", kind.Title);
            Assert.NotEqual("", kind.Detail);
            Assert.NotEqual("", kind.Icon);
            Assert.NotEqual("", kind.SettingsPane);
            Assert.Equal(kind.RawValue, kind.Id);
        }
        Assert.Equal("privacy-microphone", PermissionKind.Microphone.SettingsPane);
        Assert.True(PermissionKind.Microphone.IsOptionalForTyping);
        Assert.False(PermissionKind.ScreenRecording.IsOptionalForTyping);
    }

    [Fact]
    public void SetupIsRememberedAndAutomaticApprovalStartsOff()
    {
        var defaults = new UserDefaults();
        Assert.True(AccessSetup.NeedsSetup(defaults));
        Assert.False(AccessSetup.Automatic(defaults));
        defaults.Set(true, AccessSetup.CompletedKey);
        Assert.False(AccessSetup.NeedsSetup(defaults));
        // Finishing setup and granting every gate leaves automatic approval alone.
        Assert.False(AccessSetup.Automatic(defaults));
        defaults.Set(true, AccessSetup.AutomaticKey);
        Assert.True(AccessSetup.Automatic(defaults));
    }
}

// How the model page treats profiles that already exist: nobody enters model details or a key twice.
public class ExistingProfileSetupTests
{
    static string MakeLibraryFile() =>
        Path.Combine(Path.GetTempPath(), "doomsmagic-setup-tests", Guid.NewGuid().ToString("N"), "profiles.json");

    [Fact]
    public void BlankKeyKeepsTheSavedKeyAndRemoveDeletesIt()
    {
        string file = MakeLibraryFile();
        var store = new FakeKeyStore();
        var profile = new Profile { Model = "gpt-4.1" };
        var library = new Preferences();
        library.Use(profile);
        store.Write("sk-saved-key-0001", profile.Account);

        var model = new ProfileSetupModel(library, keyStore: store, file: file);
        Assert.Equal("Using saved Credential Manager key.", model.KeyStatusLabel);
        model.Draft = model.Draft with { Name = "Work" };
        store.FailWrites = true;
        var saved = model.Save();
        Assert.Equal("Work", saved.Active?.Title);
        Assert.Equal("sk-saved-key-0001", store.Read(profile.Account));

        store.FailWrites = false;
        model.Remove = true;
        Assert.Equal("Saved key will be removed on save.", model.KeyStatusLabel);
        Assert.Equal("", model.ResolveEffectiveKey());
        model.Save();
        Assert.Equal("", store.Read(profile.Account));
        Assert.False(model.Remove);
    }

    [Fact]
    public void LegacyProfileReachesAFirstCommandWithoutSetup()
    {
        string file = MakeLibraryFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var id = Guid.NewGuid();
        // The shape profiles had before discovery existed: no screen option, no key scope, no snapshot.
        File.WriteAllText(file, $$"""
            {"profiles":[{"id":"{{id}}","name":"","kind":"OpenAI compatible",
              "endpoint":"https://api.openai.com/v1/chat/completions","model":"gpt-4o","header":"Authorization",
              "bearer":true,"control":true,"template":"{}","path":""}],"selected":"{{id}}"}
            """);
        var library = Preferences.Load(file);
        Assert.False(ProfileSetupModel.NeedsModelSetup(library));

        var store = new FakeKeyStore();
        store.Write("sk-legacy-key-0001", library.Active!.Account);
        var model = new ProfileSetupModel(library, keyStore: store, file: file);
        Assert.False(model.IsFreshInstall);
        Assert.Equal("gpt-4o", model.Draft.Model);
        Assert.True(model.Draft.UsesScreen);
        Assert.True(model.KeepsAccount);
        Assert.True(model.HasStoredKey);
        Assert.Equal("sk-legacy-key-0001", model.ResolveEffectiveKey());
        Assert.Null(model.Draft.Discovery);
        // Saving it again changes nothing about where its key lives.
        var saved = model.Save();
        Assert.Equal(library.Active.Account, saved.Active!.Account);
        Assert.Equal("sk-legacy-key-0001", store.Read(saved.Active.Account));
    }

    [Fact]
    public void UnreadableKeyStoreStopsDiscoveryWithoutARetry()
    {
        var store = new FakeKeyStore();
        var profile = new Profile { Model = "gpt-4.1" };
        var library = new Preferences();
        library.Use(profile);
        store.Write("sk-saved-key-0001", profile.Account);
        store.FailReads = true;

        int calls = 0;
        var model = new ProfileSetupModel(library, keyStore: store, file: MakeLibraryFile(),
            discoverAction: (_, _, _) => { calls++; return Task.FromResult<ModelCatalog>(null!); });
        Assert.False(model.HasStoredKey);
        model.StartDiscovery();
        var failed = Assert.IsType<DiscoveryState.Failed>(model.Discovery);
        Assert.Equal("Credential Manager access denied.", failed.Message);
        Assert.False(failed.Retryable);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task TestRequestAnswerForEditedSettingsIsDropped()
    {
        var gate = new TaskCompletionSource<ProbeResult>();
        var model = new ProfileSetupModel(new Preferences(), keyStore: new FakeKeyStore(), file: MakeLibraryFile(),
            probeAction: (_, _, _) => gate.Task);
        model.Draft = model.Draft with { Model = "gpt-4.1" };
        model.StartProbe();
        Assert.IsType<ProbeRunState.Probing>(model.Probe);
        model.Draft = model.Draft with { Model = "gpt-4.1-mini" };
        gate.SetResult(new ProbeResult(ProbeStatus.Verified, Profile.Chat, model.Draft.Endpoint, "gpt-4.1", 200, 10,
            "Verified.", true, CapabilityProvenance.VerifiedProbe));
        var clock = Stopwatch.StartNew();
        while (model.Probe is ProbeRunState.Probing && clock.Elapsed.TotalSeconds < 2) await Task.Delay(10);
        Assert.IsType<ProbeRunState.Idle>(model.Probe);
        Assert.Null(model.Draft.Discovery);
    }

    [Fact]
    public void ManualEntryWorksForLocalAndCustomEndpointsWithoutAKey()
    {
        string file = MakeLibraryFile();
        var store = new FakeKeyStore();
        var model = new ProfileSetupModel(new Preferences(), keyStore: store, file: file);
        Assert.Equal("Cloud providers need an API key. A model server on this PC needs none.", model.KeyStatusLabel);
        model.SelectProvider(Profile.Custom);
        Assert.Equal(Profile.Endpoints[Profile.Custom], model.Draft.Endpoint);
        Assert.True(model.IsLocalEndpoint);
        Assert.Equal("Local endpoint — API key optional.", model.KeyStatusLabel);
        var saved = model.Save();
        Assert.Equal(Profile.Custom, saved.Active?.Kind);
        Assert.Empty(store.Entries);

        model.BeginNewProfile();
        model.SelectProvider(Profile.Tools);
        Assert.Throws<UserIssue>(() => model.Save());
        model.Draft = model.Draft with { Model = " local " };
        saved = model.Save();
        Assert.Equal(2, saved.Profiles.Count);
        Assert.Equal("local", saved.Active?.Model);
        Assert.Equal(2, Preferences.Load(file).Profiles.Count);
    }

    [Fact]
    public void LaunchProfileIsEditedAsANewOneWithItsOwnKey()
    {
        var existing = new Profile { Model = "gpt-4.1" };
        var library = new Preferences();
        library.Use(existing);
        var model = new ProfileSetupModel(library, launchSettings: Profile.Local, keyStore: new FakeKeyStore(), file: MakeLibraryFile());
        Assert.Null(model.Original);
        Assert.Equal(Profile.Tools, model.Draft.Kind);
        Assert.NotEqual(Profile.Local.Id, model.Draft.Id);
        Assert.NotNull(model.Draft.KeyScope);
        Assert.False(model.IsFreshInstall);
    }
}
