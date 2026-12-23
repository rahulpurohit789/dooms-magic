namespace DoomsMagic;

interface KeyStore
{
    string Read(string account);
    void Write(string key, string account);
}

abstract record DiscoveryState
{
    public sealed record Idle : DiscoveryState;
    public sealed record Discovering : DiscoveryState;
    public sealed record Loaded(ModelCatalog Catalog) : DiscoveryState;
    public sealed record Failed(string Message, bool Retryable, IReadOnlyList<string> Gaps) : DiscoveryState
    {
        public bool Equals(Failed? other) =>
            other != null && Message == other.Message && Retryable == other.Retryable && Gaps.SequenceEqual(other.Gaps);
        public override int GetHashCode() => HashCode.Combine(Message, Retryable, Gaps.Count);
    }
    public sealed record Cancelled : DiscoveryState;
}

abstract record ProbeRunState
{
    public sealed record Idle : ProbeRunState;
    public sealed record Probing : ProbeRunState;
    public sealed record Succeeded(ProbeResult Result) : ProbeRunState;
    public sealed record Failed(string Message, ProbeResult? Result) : ProbeRunState;
    public sealed record Cancelled : ProbeRunState;
}

/// The state behind the model page of Settings: one draft profile, its key, and what discovery and the test request found.
sealed class ProfileSetupModel
{
    public delegate Task<ModelCatalog> DiscoverAction(Profile settings, string key, CancellationToken token);
    public delegate Task<ProbeResult> ProbeAction(Profile settings, string key, CancellationToken token);

    /// Supplies the store that keeps keys in Credential Manager. The platform half registers it when the app loads.
    public static Func<KeyStore>? DefaultKeyStore { get; set; }

    public static bool NeedsModelSetup(Preferences library) => library.Active == null;

    public event Action? Changed;

    Preferences library;
    Profile draft;
    string key = "", error = "";
    bool remove, manualEntryExpanded;
    DiscoveryState discovery = new DiscoveryState.Idle();
    ProbeRunState probe = new ProbeRunState.Idle();

    public Preferences Library { get => library; set { library = value; Changed?.Invoke(); } }
    public Profile Draft { get => draft; set { draft = value; Changed?.Invoke(); } }
    public string Key { get => key; set { key = value; Changed?.Invoke(); } }
    public bool Remove { get => remove; set { remove = value; Changed?.Invoke(); } }
    public string Error { get => error; set { error = value; Changed?.Invoke(); } }
    public DiscoveryState Discovery { get => discovery; set { discovery = value; Changed?.Invoke(); } }
    public ProbeRunState Probe { get => probe; set { probe = value; Changed?.Invoke(); } }
    public bool ManualEntryExpanded { get => manualEntryExpanded; set { manualEntryExpanded = value; Changed?.Invoke(); } }

    readonly KeyStore keyStore;
    readonly string? file;
    readonly DiscoverAction discoverAction;
    readonly ProbeAction probeAction;
    CancellationTokenSource? discoveryTask, probeTask;
    int discoveryGeneration, probeGeneration;

    /// The library is saved to `file`, or to the profiles file in the Doom's Magic data folder when none is given.
    public ProfileSetupModel(Preferences library, Profile? launchSettings = null, KeyStore? keyStore = null, string? file = null,
        DiscoverAction? discoverAction = null, ProbeAction? probeAction = null)
    {
        this.library = library;
        this.keyStore = keyStore ?? DefaultKeyStore?.Invoke() ?? throw new InvalidOperationException("No key store is available.");
        this.file = file;
        this.discoverAction = discoverAction ?? DefaultDiscover;
        this.probeAction = probeAction ?? DefaultProbe;
        // A profile supplied at launch is edited as a new one with its own key.
        draft = launchSettings != null
            ? launchSettings with { Id = Guid.NewGuid(), Name = "", KeyScope = Guid.NewGuid(), Discovery = null }
            : library.Active ?? new Profile();
    }

    public Profile? Original => library.Profiles.FirstOrDefault(p => p.Id == draft.Id);

    public bool IsFreshInstall => library.Profiles.Count == 0 && Original == null;

    static string? Account(Profile? profile)
    {
        if (profile == null) return null;
        try { return profile.Account; }
        catch (Exception e) when (e is UserIssue or UriFormatException) { return null; }
    }

    public bool KeepsAccount
    {
        get
        {
            var old = Account(Original);
            return old != null && old == Account(draft);
        }
    }

    public bool HasStoredKey
    {
        get
        {
            var account = Account(Original);
            if (account == null) return false;
            try { return keyStore.Read(account).Length != 0; }
            catch (Exception) { return false; }
        }
    }

    // Only the model segment of a path may vary when reusing a saved key.
    bool SameDestination
    {
        get
        {
            var prior = Original;
            if (prior == null || prior.Kind != draft.Kind || prior.KeyScope != draft.KeyScope ||
                prior.Endpoint != TrimmedSettings().Endpoint) return false;
            try
            {
                Uri oldURL = prior.ValidatedEndpointURL(), newURL = draft.ValidatedEndpointURL();
                return oldURL.Host == newURL.Host && oldURL.Port == newURL.Port && oldURL.Scheme == newURL.Scheme;
            }
            catch (Exception e) when (e is UserIssue or UriFormatException) { return false; }
        }
    }

    public bool IsLocalEndpoint =>
        Uri.TryCreate(draft.Endpoint.Trim(), UriKind.Absolute, out var url) &&
        url.Host is "localhost" or "127.0.0.1" or "[::1]";

    public string KeyStatusLabel
    {
        get
        {
            if (remove) return "Saved key will be removed on save.";
            if (key.Trim().Length != 0) return "New API key ready to save in Credential Manager.";
            if (KeepsAccount && HasStoredKey) return "Using saved Credential Manager key.";
            if (SameDestination && HasStoredKey) return "Using this profile’s saved key for the new model.";
            if (Original != null && !SameDestination) return "Destination changed. Enter a key for this endpoint if required.";
            if (IsLocalEndpoint) return "Local endpoint — API key optional.";
            return KeyAdvice;
        }
    }

    /// Under the key field: who needs a key.
    public const string KeyAdvice = "Cloud providers need an API key. A model server on this PC needs none.";
    /// Discover without a key at a cloud endpoint, said instead of a request that could only be refused.
    public const string KeyNeeded = "This provider needs an API key to list its models. Enter one above, or type a model ID yourself.";

    public ModelCatalog? LoadedCatalog => (discovery as DiscoveryState.Loaded)?.Catalog;

    public IReadOnlyList<ModelCandidate> DiscoveredCandidates => LoadedCatalog?.Candidates ?? Array.Empty<ModelCandidate>();

    public ModelCandidate? SelectedCandidate => DiscoveredCandidates.FirstOrDefault(c => c.Id == draft.Model);

    public string? UnlistedModelID
    {
        get
        {
            var catalog = LoadedCatalog;
            if (catalog == null || catalog.Status is not (CatalogDiscoveryStatus.Listed or CatalogDiscoveryStatus.EmptyCatalog) ||
                draft.Model.Length == 0 || SelectedCandidate != null) return null;
            return draft.Model;
        }
    }

    public void SelectProfile(Profile profile)
    {
        CancelAsyncWork();
        draft = profile;
        ClearKeyAndStatus();
    }

    public void BeginNewProfile()
    {
        CancelAsyncWork();
        draft = new Profile();
        ClearKeyAndStatus();
    }

    public void SelectProvider(string provider)
    {
        if (provider == draft.Kind) return;
        CancelAsyncWork();
        draft = new Profile
        {
            Id = draft.Id, Name = draft.Name, Kind = provider,
            Endpoint = Profile.DefaultEndpoint(provider), KeyScope = draft.KeyScope
        };
        ClearKeyAndStatus();
    }

    public void EndpointChanged()
    {
        key = "";
        draft = draft with { Discovery = null, ScreenContext = false, Control = false };
        CredentialsChanged();
    }

    public void CredentialsChanged()
    {
        CancelAsyncWork();
        error = "";
        discovery = new DiscoveryState.Idle();
        probe = new ProbeRunState.Idle();
        if (!KeepsAccount) remove = false;
        Changed?.Invoke();
    }

    public void SelectCandidate(ModelCandidate candidate)
    {
        CancelProbe(markCancelled: false);
        bool screen = draft.UsesScreen, actions = draft.AllowActions;
        var applied = draft.Apply(candidate, LoadedCatalog);
        draft = applied with { ScreenContext = screen && applied.UsesScreen, Control = actions && applied.AllowActions };
        error = "";
        probe = new ProbeRunState.Idle();
        Changed?.Invoke();
    }

    public void ApplyRecommendation(ModelRecommendation recommendation)
    {
        CancelProbe(markCancelled: false);
        draft = draft.Apply(recommendation, LoadedCatalog);
        error = "";
        probe = new ProbeRunState.Idle();
        Changed?.Invoke();
    }

    public void ClearKeyAndStatus()
    {
        key = "";
        remove = false;
        error = "";
        discovery = new DiscoveryState.Idle();
        probe = new ProbeRunState.Idle();
        manualEntryExpanded = false;
        Changed?.Invoke();
    }

    public void CancelAsyncWork()
    {
        CancelDiscovery(markCancelled: false);
        CancelProbe(markCancelled: false);
    }

    public void CancelDiscovery(bool markCancelled = true)
    {
        discoveryGeneration++;
        discoveryTask?.Cancel();
        discoveryTask = null;
        if (markCancelled && discovery is DiscoveryState.Discovering) Discovery = new DiscoveryState.Cancelled();
    }

    public void CancelProbe(bool markCancelled = true)
    {
        probeGeneration++;
        probeTask?.Cancel();
        probeTask = null;
        if (markCancelled && probe is ProbeRunState.Probing) Probe = new ProbeRunState.Cancelled();
    }

    public void StartDiscovery()
    {
        CancelDiscovery(markCancelled: false);
        error = "";
        var settings = TrimmedSettings();
        if (settings.Endpoint.Length == 0)
        {
            Discovery = new DiscoveryState.Failed("Enter an endpoint URL before discovering models.", false, Array.Empty<string>());
            return;
        }
        string secret;
        try { secret = ResolveEffectiveKey(); }
        catch (Exception e)
        {
            Discovery = new DiscoveryState.Failed(e.Message, false, Array.Empty<string>());
            return;
        }
        // A model listing on this PC or the local network needs no key; one in the cloud refuses a request without it.
        if (secret.Length == 0 && settings.Kind is not (Profile.Custom or Profile.Demo) && !ModelWait.IsLocal(settings))
        {
            manualEntryExpanded = true;
            Discovery = new DiscoveryState.Failed(KeyNeeded, false, Array.Empty<string>());
            return;
        }
        int generation = ++discoveryGeneration;
        var run = discoveryTask = new CancellationTokenSource();
        Discovery = new DiscoveryState.Discovering();
        _ = RunDiscovery(settings, secret, generation, run);
    }

    async Task RunDiscovery(Profile settings, string secret, int generation, CancellationTokenSource run)
    {
        var token = run.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            var catalog = await discoverAction(settings, secret, token);
            if (token.IsCancellationRequested || discoveryGeneration != generation) return;
            if (catalog.Error is { } catalogError)
            {
                manualEntryExpanded = true;
                discovery = new DiscoveryState.Failed(
                    Sanitize(catalogError.Message, secret),
                    catalog.Retryable,
                    catalog.Gaps.Select(gap => Sanitize(gap, secret)).ToList());
            }
            else
            {
                discovery = new DiscoveryState.Loaded(catalog);
                // Listing a model never grants it access to the display or input devices.
                bool screenConsent = draft.UsesScreen, actionConsent = draft.AllowActions;
                string currentModel = draft.Model.Trim();
                if (currentModel.Length == 0)
                {
                    if (catalog.Recommendation is { } recommendation) draft = draft.Apply(recommendation, catalog);
                    else if (catalog.Candidates.Count > 0) draft = draft.Apply(catalog.Candidates[0], catalog);
                    else manualEntryExpanded = true;
                }
                else if (catalog.Candidate(currentModel) is { } matching)
                {
                    draft = draft with
                    {
                        Model = matching.Id,
                        Discovery = new ProfileDiscoverySnapshot(
                            status: catalog.Status,
                            capabilities: matching.Capabilities,
                            provenance: matching.Provenance,
                            pace: matching.Capabilities.Pace.Recommended,
                            lastProbe: catalog.Probe ?? draft.Discovery?.LastProbe,
                            gaps: matching.Notes,
                            updatedAt: catalog.FetchedAt)
                    };
                }
                else if (UnlistedModelID != null)
                {
                    manualEntryExpanded = true;
                    draft = draft with { Discovery = null };
                    CancelProbe(markCancelled: false);
                    probe = new ProbeRunState.Idle();
                }
                draft = draft with { ScreenContext = screenConsent && draft.UsesScreen, Control = actionConsent && draft.AllowActions };
            }
        }
        catch (OperationCanceledException)
        {
            if (discoveryGeneration != generation) return;
            discovery = new DiscoveryState.Cancelled();
        }
        catch (Exception e)
        {
            if (discoveryGeneration != generation) return;
            manualEntryExpanded = true;
            discovery = new DiscoveryState.Failed(Sanitize(e.Message, secret), true, Array.Empty<string>());
        }
        finally { run.Dispose(); }
        if (discoveryGeneration == generation) discoveryTask = null;
        Changed?.Invoke();
    }

    public void StartProbe()
    {
        CancelProbe(markCancelled: false);
        error = "";
        var settings = TrimmedSettings();
        string secret;
        try
        {
            using var request = new Provider(settings, "").Request("Test", Array.Empty<byte>());
            secret = ResolveEffectiveKey();
        }
        catch (Exception e)
        {
            Probe = new ProbeRunState.Failed(e.Message, null);
            return;
        }
        int generation = ++probeGeneration;
        var run = probeTask = new CancellationTokenSource();
        Probe = new ProbeRunState.Probing();
        _ = RunProbe(settings, secret, generation, run);
    }

    // The name and the saved discovery are not part of what a test request checks.
    static Profile Destination(Profile settings) => settings with { Name = "", Discovery = null };

    async Task RunProbe(Profile settings, string secret, int generation, CancellationTokenSource run)
    {
        var token = run.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            var result = await probeAction(settings, secret, token);
            if (token.IsCancellationRequested || probeGeneration != generation) return;
            if (Destination(TrimmedSettings()) != Destination(settings))
            {
                // The answer belongs to settings that were edited while the request was out.
                probeTask = null;
                Probe = new ProbeRunState.Idle();
                return;
            }
            string sanitizedMessage = Sanitize(result.Message, secret);
            var sanitized = result with { Message = sanitizedMessage };
            if (sanitized.Status == ProbeStatus.Cancelled) probe = new ProbeRunState.Cancelled();
            else
            {
                draft = draft.RecordProbe(sanitized);
                probe = sanitized.IsUsable ? new ProbeRunState.Succeeded(sanitized) : new ProbeRunState.Failed(sanitizedMessage, sanitized);
            }
        }
        catch (OperationCanceledException)
        {
            if (probeGeneration != generation) return;
            probe = new ProbeRunState.Cancelled();
        }
        catch (Exception e)
        {
            if (probeGeneration != generation) return;
            probe = new ProbeRunState.Failed(Sanitize(e.Message, secret), null);
        }
        finally { run.Dispose(); }
        if (probeGeneration == generation) probeTask = null;
        Changed?.Invoke();
    }

    static Preferences Copy(Preferences source) =>
        new() { Profiles = new(source.Profiles), Selected = source.Selected, Voice = source.Voice };

    void Store(Preferences updated)
    {
        if (file == null) updated.Save();
        else updated.Save(file);
    }

    public Preferences Save()
    {
        CancelAsyncWork();
        draft = TrimmedSettings() with { Name = draft.Name.Trim() };
        var settings = draft;
        using (new Provider(settings, "").Request("Test", Array.Empty<byte>())) { }
        string account = settings.Account;
        string entered = key.Trim();

        string? prior = Original?.Account;
        bool changesKey = remove || entered.Length != 0 || (prior != null && prior != account);
        string previous = changesKey ? keyStore.Read(account) : "";
        if (changesKey) keyStore.Write(ResolveEffectiveKey(), account);
        var updated = Copy(library);
        updated.Use(draft);
        try { Store(updated); }
        catch
        {
            if (changesKey) keyStore.Write(previous, account);
            throw;
        }
        library = updated;
        if (prior != null && prior != account) keyStore.Write("", prior);
        key = "";
        remove = false;
        error = "";
        Changed?.Invoke();
        return updated;
    }

    public Preferences? Delete()
    {
        var original = Original;
        if (original == null) return null;
        CancelAsyncWork();
        var updated = Copy(library);
        updated.Remove(original);
        keyStore.Write("", original.Account);
        Store(updated);
        library = updated;
        error = "";
        Changed?.Invoke();
        return updated;
    }

    public List<string> PermissionWarnings(PermissionSnapshot snapshot)
    {
        var warnings = new List<string>();
        if (draft.Kind == Profile.Tools) return warnings;
        if (draft.UsesScreen && !snapshot.ScreenRecording)
            warnings.Add("Screen Capture is off — Doom's Magic will send text-only requests until enabled in Permissions.");
        if (draft.UsesScreen && draft.AllowActions && !snapshot.Accessibility)
            warnings.Add("Desktop Control is off — desktop clicks and typing are paused until enabled in Permissions.");
        return warnings;
    }

    public string ResolveEffectiveKey()
    {
        if (remove) return "";
        string entered = key.Trim();
        if (entered.Length != 0) return entered;
        if (Original is { } original && SameDestination) return keyStore.Read(original.Account);
        return "";
    }

    Profile TrimmedSettings() => draft with { Model = draft.Model.Trim(), Endpoint = draft.Endpoint.Trim() };

    public static string Sanitize(string message, string secret)
    {
        string trimmed = secret.Trim();
        return trimmed.Length >= 6 ? message.Replace(trimmed, "[redacted]") : message;
    }

    public static readonly DiscoverAction DefaultDiscover = (settings, key, token) =>
        ProviderCatalog.Discover(settings, key, token: token);

    public static readonly ProbeAction DefaultProbe = (settings, key, token) =>
        ProviderCatalog.Probe(settings, key, token: token);
}
