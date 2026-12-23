using System.Globalization;
using System.Text.Json.Serialization;

namespace DoomsMagic;

enum CapabilityProvenance { ApiMetadata, VerifiedProbe, Inferred, UserConfigured, Unknown }

/// The words shown for where a capability claim comes from.
static class CapabilityProvenances
{
    public static string RawValue(CapabilityProvenance value) => value switch
    {
        CapabilityProvenance.ApiMetadata => "API metadata",
        CapabilityProvenance.VerifiedProbe => "Verified probe",
        CapabilityProvenance.Inferred => "Inferred from model family",
        CapabilityProvenance.UserConfigured => "User configured",
        _ => "Unknown"
    };
}

record CapabilityValue(bool? Supported, CapabilityProvenance Provenance, string? Detail = null)
{
    [JsonIgnore] public bool IsSupported => Supported == true;
}

enum ModelPace { Standard, Fastest, Unavailable }

static class ModelPaces
{
    public static readonly ModelPace[] AllCases = { ModelPace.Standard, ModelPace.Fastest, ModelPace.Unavailable };
    public static string RawValue(ModelPace value) => value switch
    {
        ModelPace.Standard => "Default",
        ModelPace.Fastest => "Fastest",
        _ => "Unavailable"
    };
}

record PaceCapability(IReadOnlyList<ModelPace> Available, ModelPace Recommended, CapabilityProvenance Provenance, string? Note)
{
    public virtual bool Equals(PaceCapability? other) =>
        other != null && Available.SequenceEqual(other.Available) && Recommended == other.Recommended &&
        Provenance == other.Provenance && Note == other.Note;
    public override int GetHashCode() => HashCode.Combine(Available.Count, Recommended, Provenance, Note);
}

record ModelCapabilities(CapabilityValue Text, CapabilityValue Vision, CapabilityValue StructuredJSON,
    CapabilityValue Tools, CapabilityValue DesktopActions, PaceCapability Pace);

enum ModelAvailability { Available, Limited, Unverified, Unavailable }

record ModelCandidate(string Id, string DisplayName, string Provider, ModelAvailability Availability,
    ModelCapabilities Capabilities, CapabilityProvenance Provenance, int? ContextWindow, IReadOnlyList<string> Notes, int RankScore)
{
    public virtual bool Equals(ModelCandidate? other) =>
        other != null && Id == other.Id && DisplayName == other.DisplayName && Provider == other.Provider &&
        Availability == other.Availability && Capabilities == other.Capabilities && Provenance == other.Provenance &&
        ContextWindow == other.ContextWindow && Notes.SequenceEqual(other.Notes) && RankScore == other.RankScore;
    public override int GetHashCode() => HashCode.Combine(Id, DisplayName, Provider, Availability, Provenance, ContextWindow, RankScore);
}

enum ToolKind { TextAssistant, ScreenContext, DesktopActions, WindowsTools, CustomAdapter }

record DiscoveredTool(string Id, ToolKind Kind, string Title, bool Available, CapabilityProvenance Provenance, string Detail);

enum CatalogDiscoveryStatus { Listed, EmptyCatalog, NoListingAPI, AccessDenied, RateLimited, ConnectionFailed, InvalidConfiguration }

record ModelRecommendation(string ModelID, string Provider, bool ScreenContext, bool AllowActions, string Reason,
    IReadOnlyList<string> Gaps, CapabilityProvenance Provenance)
{
    public Profile Applied(Profile settings) =>
        settings with { Kind = Provider, Model = ModelID, ScreenContext = ScreenContext, Control = AllowActions };

    public virtual bool Equals(ModelRecommendation? other) =>
        other != null && ModelID == other.ModelID && Provider == other.Provider && ScreenContext == other.ScreenContext &&
        AllowActions == other.AllowActions && Reason == other.Reason && Gaps.SequenceEqual(other.Gaps) && Provenance == other.Provenance;
    public override int GetHashCode() => HashCode.Combine(ModelID, Provider, ScreenContext, AllowActions, Reason, Provenance);
}

enum ProbeStatus { Verified, ReachableTextOnly, AccessDenied, ModelUnavailable, RateLimited, InvalidResponse, ConnectionFailed, Cancelled }

record ProbeResult(ProbeStatus Status, string Provider, string Endpoint, string Model, int? HttpStatus, int? LatencyMs,
    string Message, bool VerifiedStructuredAction, CapabilityProvenance Provenance)
{
    [JsonIgnore] public bool IsUsable => Status is ProbeStatus.Verified or ProbeStatus.ReachableTextOnly;
}

record ModelCatalog(Guid RequestToken, string Provider, string Endpoint, string? CatalogEndpoint, CatalogDiscoveryStatus Status,
    IReadOnlyList<ModelCandidate> Candidates, IReadOnlyList<DiscoveredTool> Tools, ModelRecommendation? Recommendation,
    ProbeResult? Probe, string Summary, IReadOnlyList<string> Gaps, DateTimeOffset FetchedAt, bool Retryable)
{
    [JsonIgnore] public bool HasModels => Candidates.Count > 0;

    [JsonIgnore] public ModelCandidate? RecommendedCandidate =>
        Recommendation == null ? null : Candidate(Recommendation.ModelID);

    [JsonIgnore] public UserIssue? Error => Status switch
    {
        CatalogDiscoveryStatus.Listed or CatalogDiscoveryStatus.EmptyCatalog or CatalogDiscoveryStatus.NoListingAPI => null,
        _ => new UserIssue(Summary)
    };

    public ModelCandidate? Candidate(string id) => Candidates.FirstOrDefault(c => c.Id == id);

    public virtual bool Equals(ModelCatalog? other) =>
        other != null && RequestToken == other.RequestToken && Provider == other.Provider && Endpoint == other.Endpoint &&
        CatalogEndpoint == other.CatalogEndpoint && Status == other.Status && Candidates.SequenceEqual(other.Candidates) &&
        Tools.SequenceEqual(other.Tools) && Recommendation == other.Recommendation && Probe == other.Probe &&
        Summary == other.Summary && Gaps.SequenceEqual(other.Gaps) && FetchedAt == other.FetchedAt && Retryable == other.Retryable;
    public override int GetHashCode() => HashCode.Combine(RequestToken, Provider, Endpoint, Status, Candidates.Count, Summary, FetchedAt);
}

static class ProviderCatalog
{
    /// Redirects are never followed, so a key only ever reaches the endpoint that was entered.
    public static readonly HttpClient Network = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 16 * 1024 * 1024 };
    const int MaxPages = 5;
    const string BadEndpoint = "Use an HTTPS endpoint or HTTP on localhost.";

    public static async Task<ModelCatalog> Discover(Profile settings, string key, bool probeIfUnlisted = false,
        HttpClient? session = null, int maxRetries = 1, TimeSpan? retryDelay = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        session ??= Network;
        var delay = retryDelay ?? TimeSpan.FromMilliseconds(250);
        var id = Guid.NewGuid();
        string endpoint = settings.Endpoint.Trim();

        if (settings.Kind == Profile.Demo)
        {
            return new ModelCatalog(id, Profile.Demo, endpoint, null, CatalogDiscoveryStatus.NoListingAPI,
                Array.Empty<ModelCandidate>(), BuildTools(Profile.Demo, null, null), null, null,
                "Offline preview runs locally with no remote model catalog.",
                new[] { "Select a cloud or local model provider to discover remote models." },
                DateTimeOffset.UtcNow, false);
        }

        // Validate endpoint and auth headers before any network call.
        var listURL = CatalogURL(settings);
        var headers = Provider.AuthHeaders(settings, key);

        if (listURL == null)
        {
            return await BuildUnlistedCatalog(id, settings, key, null,
                settings.Kind == Profile.Custom
                    ? "Custom JSON endpoints do not expose a standard model listing API."
                    : "This provider does not expose a model listing API.",
                probeIfUnlisted, session, token);
        }

        var outcome = await FetchAllPages(settings.Kind, listURL, headers, session, Math.Max(0, maxRetries), delay, token);
        token.ThrowIfCancellationRequested();

        ModelCatalog Failed(CatalogDiscoveryStatus status, string summary, string gap, bool retryable) =>
            new(id, settings.Kind, endpoint, listURL.AbsoluteUri, status, Array.Empty<ModelCandidate>(),
                BuildTools(settings.Kind, null, null), null, null, summary, new[] { gap }, DateTimeOffset.UtcNow, retryable);

        switch (outcome)
        {
            case FetchOutcome.Listed listed:
                var sorted = listed.Candidates
                    .OrderByDescending(c => c.RankScore)
                    .ThenBy(c => c.Id, Comparer<string>.Create((a, b) =>
                        CultureInfo.InvariantCulture.CompareInfo.Compare(a, b, CompareOptions.IgnoreCase)))
                    .ToList();
                if (sorted.Count == 0)
                {
                    string gap = listed.TotalReturned > 0
                        ? $"The provider returned {listed.TotalReturned} model(s), but none are compatible with Doom's Magic chat or tool planning."
                        : $"This API key returned no available models from {(listURL.Host == "" ? "the endpoint" : listURL.Host)}.";
                    return Failed(CatalogDiscoveryStatus.EmptyCatalog, "No compatible models available for this key.", gap, false);
                }
                var recommendation = MakeRecommendation(settings.Kind, sorted, settings.Model);
                var recommended = recommendation == null ? null : sorted.FirstOrDefault(c => c.Id == recommendation.ModelID);
                var gaps = new List<string>(recommendation?.Gaps ?? Array.Empty<string>());
                if (settings.Model != "" && !sorted.Any(c => c.Id == settings.Model))
                    gaps.Add($"Configured model “{settings.Model}” was not listed for this key.");
                return new ModelCatalog(id, settings.Kind, endpoint, listURL.AbsoluteUri, CatalogDiscoveryStatus.Listed, sorted,
                    BuildTools(settings.Kind, recommended, null), recommendation, null,
                    $"Found {sorted.Count} compatible model{(sorted.Count == 1 ? "" : "s")}.", gaps, DateTimeOffset.UtcNow, false);

            case FetchOutcome.NoListingAPI missing:
                return await BuildUnlistedCatalog(id, settings, key, listURL.AbsoluteUri,
                    $"Endpoint does not expose a model listing API (HTTP {missing.StatusCode}). Enter a model ID and run a text probe to verify.",
                    probeIfUnlisted, session, token);

            case FetchOutcome.AccessDenied denied:
                return Failed(CatalogDiscoveryStatus.AccessDenied,
                    $"Access denied (HTTP {denied.StatusCode}). Check your API key and account entitlement.",
                    $"Provider rejected credentials (HTTP {denied.StatusCode}); verify the key and workspace access.", false);

            case FetchOutcome.RateLimited:
                return Failed(CatalogDiscoveryStatus.RateLimited, "Provider rate limit reached (HTTP 429). Retry shortly.",
                    "Model listing was rate limited; retry or enter a known model ID.", true);

            // Nothing listening on this PC or the local network means its model server isn't running.
            case FetchOutcome.ConnectionFailed { Refused: true } when ModelWait.IsLocal(listURL):
                return Failed(CatalogDiscoveryStatus.ConnectionFailed, ModelWait.Unreachable(listURL),
                    $"Doom's Magic tried {listURL.AbsoluteUri}. Start the server, or enter a model ID manually.", true);

            default:
                return Failed(CatalogDiscoveryStatus.ConnectionFailed, ((FetchOutcome.ConnectionFailed)outcome).Message,
                    "Could not reach the model listing endpoint. Check network access and endpoint URL, or enter a model ID manually.", true);
        }
    }

    public static async Task<ProbeResult> Probe(Profile settings, string key, HttpClient? session = null,
        double timeout = 15, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var client = new Provider(settings, key, session ?? Network);
        return await client.Probe(timeout, token);
    }

    /// Where the provider lists its models, always on the host that was entered. Nothing means no listing API.
    public static Uri? CatalogURL(Profile settings)
    {
        if (settings.Kind == Profile.Demo) return null;
        var url = settings.ValidatedEndpointURL();
        if (settings.Kind == Profile.Custom) return null;
        string path = Uri.UnescapeDataString(url.AbsolutePath);
        string derived;
        if (settings.Kind == Profile.Anthropic)
        {
            if (path.EndsWith("/messages", StringComparison.Ordinal)) derived = path[..^"/messages".Length] + "/models";
            else if (path.EndsWith("/models", StringComparison.Ordinal)) derived = path;
            else if (path is "" or "/") derived = "/v1/models";
            else derived = "/" + path.Trim('/') + "/models";
        }
        else if (settings.Kind == Profile.Gemini)
        {
            int index = path.LastIndexOf("/models/", StringComparison.Ordinal);
            if (index >= 0) derived = path[..index] + "/models";
            else if (path.EndsWith("/models", StringComparison.Ordinal)) derived = path;
            else if (path is "" or "/") derived = "/v1beta/models";
            else derived = "/" + path.Trim('/') + "/models";
        }
        else
        {
            if (path.EndsWith("/chat/completions", StringComparison.Ordinal)) derived = path[..^"/chat/completions".Length] + "/models";
            else if (path.EndsWith("/completions", StringComparison.Ordinal)) derived = path[..^"/completions".Length] + "/models";
            else if (path.EndsWith("/responses", StringComparison.Ordinal)) derived = path[..^"/responses".Length] + "/models";
            else if (path.EndsWith("/models", StringComparison.Ordinal)) derived = path;
            else if (path.EndsWith("/v1", StringComparison.Ordinal) || path.EndsWith("/v1/", StringComparison.Ordinal))
                derived = "/" + path.Trim('/') + "/models";
            else if (path is "" or "/") derived = "/v1/models";
            else
            {
                string trimmed = path.TrimEnd('/');
                string parent = trimmed[..Math.Max(0, trimmed.LastIndexOf('/'))];
                derived = parent + "/models";
            }
        }
        try { return new UriBuilder(url) { Path = derived, Query = "", Fragment = "" }.Uri; }
        catch (UriFormatException) { throw new UserIssue(BadEndpoint); }
    }

    // Unlisted fallback

    static async Task<ModelCatalog> BuildUnlistedCatalog(Guid id, Profile settings, string key, string? catalogEndpoint,
        string reason, bool probeIfUnlisted, HttpClient session, CancellationToken token)
    {
        string endpoint = settings.Endpoint.Trim();
        string configuredModel = settings.Model.Trim();
        bool hasTarget = configuredModel != "" || settings.Kind == Profile.Custom;
        ProbeResult? probeResult = null;
        if (probeIfUnlisted && hasTarget) probeResult = await Probe(settings, key, session, token: token);

        var candidates = new List<ModelCandidate>();
        if (hasTarget)
            candidates.Add(MakeUnlistedCandidate(configuredModel == "" ? "custom-endpoint" : configuredModel, settings.Kind, probeResult));

        ModelRecommendation? recommendation = null;
        if (candidates.Count > 0 && candidates[0].Availability != ModelAvailability.Unavailable)
        {
            var only = candidates[0];
            bool screen = settings.Kind != Profile.Tools &&
                (settings.Kind == Profile.Custom ? settings.UsesScreen : only.Capabilities.Vision.IsSupported);
            bool actions = settings.Kind != Profile.Tools && screen && only.Capabilities.DesktopActions.IsSupported;
            var notes = new List<string> { reason };
            notes.AddRange(only.Notes);
            bool usable = probeResult?.IsUsable == true;
            recommendation = new ModelRecommendation(only.Id, settings.Kind, screen, actions,
                usable ? "Verified configured endpoint with a safe text probe." : "Using configured model ID without remote catalog listing.",
                notes, usable ? CapabilityProvenance.VerifiedProbe : CapabilityProvenance.UserConfigured);
        }

        var gaps = new List<string> { reason };
        if (probeResult != null && !probeResult.IsUsable) gaps.Add(probeResult.Message);
        return new ModelCatalog(id, settings.Kind, endpoint, catalogEndpoint, CatalogDiscoveryStatus.NoListingAPI, candidates,
            BuildTools(settings.Kind, candidates.FirstOrDefault(), probeResult), recommendation, probeResult, reason, gaps,
            DateTimeOffset.UtcNow, false);
    }

    // Network and pagination

    abstract record FetchOutcome
    {
        public sealed record Listed(List<ModelCandidate> Candidates, int TotalReturned) : FetchOutcome;
        public sealed record NoListingAPI(int StatusCode) : FetchOutcome;
        public sealed record AccessDenied(int StatusCode) : FetchOutcome;
        public sealed record RateLimited : FetchOutcome;
        public sealed record ConnectionFailed(string Message, bool Refused = false) : FetchOutcome;
    }

    sealed record PageParse(List<ModelCandidate> Candidates, int RawCount, string? NextCursor);

    static async Task<FetchOutcome> FetchAllPages(string provider, Uri baseURL, Dictionary<string, string> headers,
        HttpClient session, int maxRetries, TimeSpan retryDelay, CancellationToken token)
    {
        var collected = new List<ModelCandidate>();
        var seenIDs = new HashSet<string>();
        var seenCursors = new HashSet<string>();
        int totalRaw = 0;
        string? cursor = null;

        for (int pageIndex = 0; pageIndex < MaxPages; pageIndex++)
        {
            token.ThrowIfCancellationRequested();
            var pageURL = PaginatedURL(provider, baseURL, cursor);
            var (data, status, failure, refused) = await SendWithRetries(pageURL, headers, session, maxRetries, retryDelay, token);
            if (failure != null) return new FetchOutcome.ConnectionFailed(failure, refused);
            switch (status)
            {
                case >= 200 and <= 299:
                    var parsed = ParsePage(provider, data);
                    if (parsed == null)
                    {
                        if (pageIndex == 0)
                            return new FetchOutcome.ConnectionFailed($"Model listing returned unreadable JSON (HTTP {status}).");
                        return new FetchOutcome.Listed(collected, totalRaw);
                    }
                    totalRaw += parsed.RawCount;
                    foreach (var candidate in parsed.Candidates)
                        if (seenIDs.Add(candidate.Id)) collected.Add(candidate);
                    if (string.IsNullOrEmpty(parsed.NextCursor) || !seenCursors.Add(parsed.NextCursor))
                        return new FetchOutcome.Listed(collected, totalRaw);
                    cursor = parsed.NextCursor;
                    break;
                case 401 or 403:
                    return new FetchOutcome.AccessDenied(status);
                case 404 or 405 or 501:
                    return new FetchOutcome.NoListingAPI(status);
                case 429:
                    return new FetchOutcome.RateLimited();
                default:
                    return new FetchOutcome.ConnectionFailed($"Model listing failed with HTTP {status}.");
            }
        }
        return new FetchOutcome.Listed(collected, totalRaw);
    }

    static async Task<(byte[] Data, int Status, string? Failure, bool Refused)> SendWithRetries(Uri url, Dictionary<string, string> headers,
        HttpClient session, int maxRetries, TimeSpan retryDelay, CancellationToken token)
    {
        int attempt = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            foreach (var (field, value) in headers) request.Headers.TryAddWithoutValidation(field, value);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                using var response = await session.SendAsync(request, limit.Token);
                byte[] data = await response.Content.ReadAsByteArrayAsync(limit.Token);
                token.ThrowIfCancellationRequested();
                int status = (int)response.StatusCode;
                bool transientHTTP = status == 429 || status is >= 500 and <= 599;
                if (transientHTTP && attempt < maxRetries)
                {
                    attempt++;
                    await Task.Delay(retryDelay, token);
                    continue;
                }
                return (data, status, null, false);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
            {
                // A caller who gave up is not a failed connection.
                token.ThrowIfCancellationRequested();
                if (IsTransient(error) && attempt < maxRetries)
                {
                    attempt++;
                    await Task.Delay(retryDelay, token);
                    continue;
                }
                string detail = error is OperationCanceledException ? "The request timed out." : error.Message;
                return (Array.Empty<byte>(), 0, "Could not reach model listing endpoint: " + detail, error is HttpRequestException);
            }
        }
    }

    static bool IsTransient(Exception error) => error switch
    {
        OperationCanceledException or IOException => true,
        HttpRequestException http => http.HttpRequestError is HttpRequestError.ConnectionError or
            HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded ||
            http.InnerException is IOException or System.Net.Sockets.SocketException,
        _ => false
    };

    static Uri PaginatedURL(string provider, Uri baseURL, string? cursor)
    {
        var items = new List<string>();
        if (baseURL.Query.Length > 1) items.Add(baseURL.Query[1..]);
        void Add(string name, string value) => items.Add(name + "=" + Uri.EscapeDataString(value));
        switch (provider)
        {
            case Profile.Anthropic:
                Add("limit", "100");
                if (cursor != null) Add("after_id", cursor);
                break;
            case Profile.Gemini:
                Add("pageSize", "100");
                if (cursor != null) Add("pageToken", cursor);
                break;
            default:
                if (cursor != null) Add("after", cursor);
                break;
        }
        return items.Count == 0 ? baseURL : new UriBuilder(baseURL) { Query = string.Join("&", items) }.Uri;
    }

    // Response parsing

    static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    static bool? Flag(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    static int? Whole(JsonNode? node)
    {
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number) return null;
        if (value.TryGetValue<int>(out int whole)) return whole;
        return value.TryGetValue<double>(out double number) && number == Math.Floor(number) && Math.Abs(number) <= int.MaxValue
            ? (int)number : null;
    }

    static List<string>? Texts(JsonNode? node)
    {
        if (node is not JsonArray array) return null;
        var result = new List<string>();
        foreach (var item in array)
        {
            if (Text(item) is not string text) return null;
            result.Add(text);
        }
        return result;
    }

    static List<JsonObject>? Objects(JsonNode? node)
    {
        if (node is not JsonArray array) return null;
        var result = new List<JsonObject>();
        foreach (var item in array)
        {
            if (item is not JsonObject entry) return null;
            result.Add(entry);
        }
        return result;
    }

    // A byte order mark is skipped; a page whose objects repeat a key, or that cannot be read, is no page.
    static PageParse? ParsePage(string provider, byte[] data)
    {
        try
        {
            var root = JsonNode.Parse(data.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? data[3..] : data);
            return provider switch
            {
                Profile.Chat or Profile.Tools => ParseOpenAICompatible(provider, root),
                Profile.Anthropic => ParseAnthropic(root),
                Profile.Gemini => ParseGemini(root),
                _ => null
            };
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    static PageParse? ParseOpenAICompatible(string provider, JsonNode? root)
    {
        List<JsonObject>? rawItems;
        string? nextCursor = null;
        if (root is JsonObject dict)
        {
            rawItems = Objects(dict["data"]) ?? Objects(dict["models"]);
            if (rawItems == null) return null;
            if (Flag(dict["has_more"]) == true) nextCursor = Text(dict["last_id"]);
        }
        else
        {
            rawItems = Objects(root);
            if (rawItems == null) return null;
        }

        var candidates = new List<ModelCandidate>();
        foreach (var item in rawItems)
        {
            string? rawID = Text(item["id"]) ?? Text(item["name"]);
            if (string.IsNullOrWhiteSpace(rawID)) continue;
            string id = rawID.Trim();
            if (IsNonChatUtilityModel(id)) continue;
            string? name = Text(item["name"]);
            string displayName = Text(item["display_name"]) ?? (name != null && name != id ? name : null) ?? id;
            int? contextWindow = Whole(item["context_window"]) ?? Whole(item["context_length"]) ?? Whole(item["max_input_tokens"]);
            candidates.Add(BuildCandidate(id, displayName, provider, ExtractOpenAICapabilities(id, provider, item),
                CapabilityProvenance.ApiMetadata, contextWindow));
        }
        return new PageParse(candidates, rawItems.Count, nextCursor);
    }

    static PageParse? ParseAnthropic(JsonNode? root)
    {
        if (root is not JsonObject dict || Objects(dict["data"]) is not { } data) return null;
        string? nextCursor = Flag(dict["has_more"]) == true ? Text(dict["last_id"]) : null;
        var candidates = new List<ModelCandidate>();
        foreach (var item in data)
        {
            if (Text(item["id"]) is not { Length: > 0 } id) continue;
            string displayName = Text(item["display_name"]) ?? id;
            int? contextWindow = Whole(item["max_input_tokens"]) ?? Whole(item["context_window"]);
            candidates.Add(BuildCandidate(id, displayName, Profile.Anthropic, ExtractAnthropicCapabilities(id, item),
                CapabilityProvenance.ApiMetadata, contextWindow));
        }
        return new PageParse(candidates, data.Count, nextCursor);
    }

    static PageParse? ParseGemini(JsonNode? root)
    {
        if (root is not JsonObject dict || Objects(dict["models"]) is not { } models) return null;
        string? nextCursor = Text(dict["nextPageToken"]);
        var candidates = new List<ModelCandidate>();
        foreach (var item in models)
        {
            if (Text(item["name"]) is not { Length: > 0 } rawName) continue;
            string id = rawName.StartsWith("models/", StringComparison.Ordinal) ? rawName["models/".Length..] : rawName;
            var methods = Texts(item["supportedGenerationMethods"]) ?? new List<string>();
            if (methods.Count > 0 && !methods.Contains("generateContent")) continue;
            if (IsNonChatUtilityModel(id)) continue;
            string displayName = Text(item["displayName"]) ?? id;
            candidates.Add(BuildCandidate(id, displayName, Profile.Gemini, ExtractGeminiCapabilities(id, item, methods),
                CapabilityProvenance.ApiMetadata, Whole(item["inputTokenLimit"])));
        }
        return new PageParse(candidates, models.Count, nextCursor);
    }

    // Capabilities and provenance

    static bool Has(string text, params string[] parts) => parts.Any(part => text.Contains(part, StringComparison.Ordinal));

    static bool IsNonChatUtilityModel(string id) => Has(id.ToLowerInvariant(),
        "embedding", "whisper", "tts-", "dall-e", "moderation",
        "sora", "transcribe", "imagen", "veo", "aqa", "babbage", "davinci-002",
        "gpt-image", "text-search", "code-search");

    static ModelCapabilities ExtractOpenAICapabilities(string id, string provider, JsonObject item)
    {
        const CapabilityProvenance api = CapabilityProvenance.ApiMetadata, inferred = CapabilityProvenance.Inferred,
            unknown = CapabilityProvenance.Unknown;
        string lower = id.ToLowerInvariant();
        var apiCaps = item["capabilities"] as JsonObject;
        var arch = item["architecture"] as JsonObject;
        var inputModalities = Texts(arch?["input_modalities"]) ?? Texts(item["modalities"]) ?? Texts(item["input_modalities"]);
        bool tools = provider == Profile.Tools;

        var text = new CapabilityValue(true, api, "Listed on chat completions endpoint.");

        CapabilityValue vision;
        if (tools)
            vision = new(false, api, "Windows tools planner uses text and recent output only.");
        else if ((Flag(apiCaps?["vision"]) ?? Flag(item["vision"])) is bool explicitVision)
            vision = new(explicitVision, api, explicitVision ? "Reported as vision-capable by provider." : "Reported as text-only by provider.");
        else if (inputModalities != null)
        {
            bool hasImage = inputModalities.Any(m => Has(m.ToLowerInvariant(), "image", "vision"));
            vision = new(hasImage, api, hasImage ? "Image input reported in model modalities." : "Only non-image modalities reported.");
        }
        else if (InferOpenAIVision(lower) is bool guess)
            vision = new(guess, inferred, guess ? "Inferred vision support from model family." : "Inferred text-only model family.");
        else
            vision = new(null, unknown, "Provider did not report vision metadata; verify with screen context or probe.");

        CapabilityValue json = (Flag(apiCaps?["structured_outputs"]) ?? Flag(apiCaps?["json_mode"])) is bool explicitJSON
            ? new(explicitJSON, api)
            : new(true, inferred, "Chat completions models support JSON replies.");

        CapabilityValue toolsCap;
        if (tools)
            toolsCap = new(true, api, "Windows tools planner endpoint.");
        else if ((Flag(apiCaps?["tools"]) ?? Flag(apiCaps?["function_calling"])) is bool explicitTools)
            toolsCap = new(explicitTools, api);
        else
            toolsCap = new(true, inferred, "Inferred tool/JSON planning compatibility.");

        CapabilityValue actions;
        if (tools)
            actions = new(false, api, "Uses Windows tools planner instead of vision desktop actions.");
        else if (vision.IsSupported && json.IsSupported)
            actions = new(true, vision.Provenance, "Supports screen context and JSON actions when Windows allows screen capture and input.");
        else if (vision.Supported == false)
            actions = new(false, vision.Provenance, "Text-only model; vision-guided desktop actions are unavailable.");
        else
            actions = new(null, unknown, "Vision support unverified; test before enabling desktop actions.");

        return new ModelCapabilities(text, vision, json, toolsCap, actions, ExtractPace(item));
    }

    static ModelCapabilities ExtractAnthropicCapabilities(string id, JsonObject item)
    {
        string lower = id.ToLowerInvariant();
        var text = new CapabilityValue(true, CapabilityProvenance.ApiMetadata, "Listed on Anthropic Messages API.");
        CapabilityValue vision;
        if (Flag((item["capabilities"] as JsonObject)?["vision"]) is bool explicitVision)
            vision = new(explicitVision, CapabilityProvenance.ApiMetadata);
        else if (Has(lower, "claude-3", "claude-4", "claude-sonnet-4", "claude-opus-4", "claude-haiku-4"))
            vision = new(true, CapabilityProvenance.Inferred, "Claude 3+ family supports image input.");
        else
            vision = new(null, CapabilityProvenance.Unknown, "Vision capability not reported by API.");
        var json = new CapabilityValue(true, CapabilityProvenance.Inferred, "Anthropic Messages models support structured JSON responses.");
        var tools = new CapabilityValue(true, CapabilityProvenance.Inferred, "Anthropic Messages models support tool workflows.");
        var actions = new CapabilityValue(vision.Supported, vision.Provenance,
            vision.IsSupported ? "Supports screen context and JSON desktop actions." : "Vision capability unverified.");
        return new ModelCapabilities(text, vision, json, tools, actions, ExtractPace(item));
    }

    static ModelCapabilities ExtractGeminiCapabilities(string id, JsonObject item, List<string> methods)
    {
        string lower = id.ToLowerInvariant();
        bool hasGenerate = methods.Contains("generateContent");
        var text = new CapabilityValue(true, hasGenerate ? CapabilityProvenance.ApiMetadata : CapabilityProvenance.Inferred,
            hasGenerate ? "generateContent reported by Gemini API." : "Listed on Gemini models endpoint.");
        CapabilityValue vision;
        if ((Texts(item["supportedInputModalities"]) ?? Texts(item["inputModalities"])) is { } modalities)
            vision = new(modalities.Any(m => Has(m.ToLowerInvariant(), "image")), CapabilityProvenance.ApiMetadata);
        else if (Has(lower, "gemini-1.5", "gemini-2", "gemini-3", "gemini-4", "vision"))
            vision = new(true, CapabilityProvenance.Inferred, "Multimodal Gemini family supports inline image input.");
        else
            vision = new(null, CapabilityProvenance.Unknown, "Vision capability not reported by API.");
        var json = new CapabilityValue(true, CapabilityProvenance.Inferred, "Gemini generateContent supports JSON output.");
        var tools = new CapabilityValue(true, CapabilityProvenance.Inferred, "Gemini supports tool planning.");
        var actions = new CapabilityValue(vision.Supported, vision.Provenance,
            vision.IsSupported ? "Supports screen context and JSON desktop actions." : "Vision capability unverified.");
        return new ModelCapabilities(text, vision, json, tools, actions, ExtractPace(item));
    }

    static PaceCapability ExtractPace(JsonObject item)
    {
        if (Texts(item["speed_tiers"]) is { Count: > 0 } tiers)
        {
            var paces = new List<ModelPace> { ModelPace.Standard };
            if (tiers.Any(tier => Has(tier.ToLowerInvariant(), "fast", "priority"))) paces.Add(ModelPace.Fastest);
            return new PaceCapability(paces, ModelPace.Standard, CapabilityProvenance.ApiMetadata,
                "Model speed tiers reported by provider; action pace is configured separately.");
        }
        return new PaceCapability(new[] { ModelPace.Unavailable }, ModelPace.Unavailable, CapabilityProvenance.Unknown,
            "Provider does not expose model speed tiers; action speed is independent.");
    }

    static bool? InferOpenAIVision(string lower)
    {
        if (Has(lower, "gpt-4o", "gpt-4.1", "gpt-5", "gpt-6", "o3", "o4", "vision", "vl", "pixtral", "llava",
                "qwen2.5-vl", "qwen2-vl", "claude-3", "claude-4", "gemini-2", "gemini-1.5")) return true;
        if (Has(lower, "gpt-3.5", "o1-mini", "o1-preview", "llama-3.1", "mistral-7b", "deepseek-r1")) return false;
        return null;
    }

    static ModelCandidate MakeUnlistedCandidate(string id, string provider, ProbeResult? probe)
    {
        bool tools = provider == Profile.Tools;
        ModelAvailability availability;
        CapabilityProvenance provenance;
        var notes = new List<string>();
        if (probe != null)
        {
            provenance = CapabilityProvenance.VerifiedProbe;
            switch (probe.Status)
            {
                case ProbeStatus.Verified:
                    availability = ModelAvailability.Available;
                    break;
                case ProbeStatus.ReachableTextOnly:
                    availability = ModelAvailability.Limited;
                    notes.Add("Probe succeeded with text, but did not return a strict Doom's Magic JSON action.");
                    break;
                case ProbeStatus.AccessDenied or ProbeStatus.ModelUnavailable:
                    availability = ModelAvailability.Unavailable;
                    notes.Add(probe.Message);
                    break;
                default:
                    availability = ModelAvailability.Unverified;
                    notes.Add(probe.Message);
                    break;
            }
        }
        else
        {
            availability = ModelAvailability.Unverified;
            provenance = CapabilityProvenance.UserConfigured;
            notes.Add("Run a safe text probe to verify endpoint connectivity.");
        }

        var text = new CapabilityValue(probe?.IsUsable, provenance);
        var vision = tools
            ? new CapabilityValue(false, CapabilityProvenance.UserConfigured, "Windows tools planner uses text only.")
            : new CapabilityValue(null, CapabilityProvenance.Unknown, "Vision capability is unverified without a listing API.");
        var json = new CapabilityValue(probe?.VerifiedStructuredAction, provenance);
        var toolsCap = new CapabilityValue(tools ? true : probe?.IsUsable, provenance);
        var actions = new CapabilityValue(tools ? false : null, tools ? CapabilityProvenance.UserConfigured : CapabilityProvenance.Unknown);
        var pace = new PaceCapability(new[] { ModelPace.Unavailable }, ModelPace.Unavailable, CapabilityProvenance.Unknown,
            "Model speed tiers unavailable for unlisted endpoints.");
        var capabilities = new ModelCapabilities(text, vision, json, toolsCap, actions, pace);
        return new ModelCandidate(id, id, provider, availability, capabilities, provenance, null, notes,
            Score(id, provider, capabilities, null, availability));
    }

    static ModelCandidate BuildCandidate(string id, string displayName, string provider, ModelCapabilities capabilities,
        CapabilityProvenance provenance, int? contextWindow)
    {
        bool tools = provider == Profile.Tools;
        var availability = !tools && capabilities.Vision.Supported == false ? ModelAvailability.Limited : ModelAvailability.Available;
        var notes = new List<string>();
        if (!tools && capabilities.Vision.Supported == false)
            notes.Add("Text-only model; screen context and vision desktop actions are unavailable.");
        else if (!tools && capabilities.Vision.Supported == null)
            notes.Add("Vision support was not reported by the provider; test screen context if needed.");
        return new ModelCandidate(id, displayName, provider, availability, capabilities, provenance, contextWindow, notes,
            Score(id, provider, capabilities, contextWindow, availability));
    }

    // Ranking and recommendation

    static int Score(string id, string provider, ModelCapabilities capabilities, int? contextWindow, ModelAvailability availability)
    {
        int total = availability switch
        {
            ModelAvailability.Available => 400,
            ModelAvailability.Limited => 200,
            ModelAvailability.Unverified => 100,
            _ => -500
        };

        if (provider == Profile.Tools)
        {
            if (capabilities.Tools.IsSupported) total += 150;
            if (capabilities.StructuredJSON.IsSupported) total += 100;
        }
        else
        {
            if (capabilities.Vision.IsSupported) total += 250;
            if (capabilities.DesktopActions.IsSupported) total += 150;
            if (capabilities.StructuredJSON.IsSupported) total += 80;
        }

        string lower = id.ToLowerInvariant();
        if (Has(lower, "gpt-6", "gpt-5")) total += 140;
        else if (Has(lower, "gpt-4.1", "gpt-4o")) total += 120;
        else if (Has(lower, "claude-opus-4", "claude-sonnet-4", "claude-4")) total += 135;
        else if (Has(lower, "claude-3-7", "claude-3-5")) total += 120;
        else if (Has(lower, "gemini-2.5", "gemini-3", "gemini-4")) total += 130;
        else if (Has(lower, "gemini-2.0", "gemini-1.5-pro")) total += 110;
        else if (Has(lower, "o4", "o3")) total += 115;

        if (Has(lower, "mini", "nano", "haiku", "flash-lite")) total -= 15;
        if (Has(lower, "preview", "exp", "beta")) total -= 5;
        if (contextWindow >= 128_000) total += 20;
        return total;
    }

    static ModelRecommendation? MakeRecommendation(string provider, List<ModelCandidate> candidates, string currentModel)
    {
        var best = candidates.FirstOrDefault(c => c.Availability != ModelAvailability.Unavailable);
        if (best == null) return null;
        bool tools = provider == Profile.Tools;
        bool screenContext = !tools && best.Capabilities.Vision.IsSupported;
        bool allowActions = !tools && screenContext && best.Capabilities.DesktopActions.IsSupported;
        var gaps = new List<string>(best.Notes);
        if (!tools && !screenContext)
            gaps.Add("Recommended for text-only use because no vision-capable model was available for this key.");
        string reason = tools ? "Recommended for Windows tools JSON planning."
            : screenContext && allowActions ? "Recommended for screen context and desktop guidance."
            : "Best available model for this key (text assistant).";
        return new ModelRecommendation(best.Id, provider, screenContext, allowActions, reason, gaps,
            best.Capabilities.Vision.Provenance == CapabilityProvenance.ApiMetadata ? CapabilityProvenance.ApiMetadata : best.Provenance);
    }

    static List<DiscoveredTool> BuildTools(string provider, ModelCandidate? selected, ProbeResult? probe)
    {
        switch (provider)
        {
            case Profile.Demo:
                return new()
                {
                    new("text-assistant", ToolKind.TextAssistant, "Offline Preview", true, CapabilityProvenance.UserConfigured,
                        "Runs local simulated preview without remote inference.")
                };
            case Profile.Tools:
                return new()
                {
                    new("windows-tools", ToolKind.WindowsTools, "Windows Tools Planner",
                        selected?.Availability != ModelAvailability.Unavailable && (probe?.IsUsable ?? true),
                        selected?.Provenance ?? CapabilityProvenance.UserConfigured,
                        "Plans local Windows commands from text and recent tool output."),
                    new("screen-context", ToolKind.ScreenContext, "Screen Context", false, CapabilityProvenance.ApiMetadata,
                        "Not used by the text-only Windows tools planner.")
                };
            case Profile.Custom:
                bool verified = probe?.IsUsable == true;
                return new()
                {
                    new("custom-adapter", ToolKind.CustomAdapter, "Custom JSON Adapter", probe == null || verified,
                        probe != null ? CapabilityProvenance.VerifiedProbe : CapabilityProvenance.UserConfigured,
                        verified ? "Custom endpoint verified with safe text probe." : "Uses user-defined JSON request template and response path."),
                    new("screen-context", ToolKind.ScreenContext, "Screen Context", true, CapabilityProvenance.UserConfigured,
                        "Sends $jpeg or $dataURL when enabled in your JSON template and screen capture is available.")
                };
            default:
                bool hasVision = selected?.Capabilities.Vision.IsSupported == true;
                bool hasActions = selected?.Capabilities.DesktopActions.IsSupported == true;
                return new()
                {
                    new("text-assistant", ToolKind.TextAssistant, "Text Assistant",
                        selected != null && selected.Availability != ModelAvailability.Unavailable,
                        selected?.Provenance ?? CapabilityProvenance.Unknown,
                        selected != null ? "Ready for text replies and styled bubbles." : "Select or discover a compatible model."),
                    new("screen-context", ToolKind.ScreenContext, "Screen Context", hasVision,
                        selected?.Capabilities.Vision.Provenance ?? CapabilityProvenance.Unknown,
                        hasVision ? "Model supports image input; uses Windows screen capture."
                            : "Selected model is text-only or vision support is unverified."),
                    new("desktop-actions", ToolKind.DesktopActions, "Desktop Actions", hasActions,
                        selected?.Capabilities.DesktopActions.Provenance ?? CapabilityProvenance.Unknown,
                        hasActions ? "Supports guided and approved clicks, scrolling and typing through UI Automation."
                            : "Requires a vision-capable model with structured JSON support.")
                };
        }
    }
}

/// Coordinates provider discovery and probing for the setup views, canceling stale requests
/// whenever the user switches providers, endpoints, or keys during a slow request.
sealed class ProviderDiscoveryController
{
    public event Action? Changed;
    public bool IsDiscovering { get; private set; }
    public ModelCatalog? Catalog { get; private set; }
    public string? LastError { get; private set; }
    public bool IsProbing { get; private set; }
    public ProbeResult? ProbeResult { get; private set; }

    readonly HttpClient session;
    readonly int maxRetries;
    readonly TimeSpan retryDelay;
    readonly object gate = new();
    ulong discoveryGeneration, probeGeneration;
    CancellationTokenSource? discoveryTask, probeTask;

    public ProviderDiscoveryController(HttpClient? session = null, int maxRetries = 1, TimeSpan? retryDelay = null)
    {
        this.session = session ?? ProviderCatalog.Network;
        this.maxRetries = maxRetries;
        this.retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(250);
    }

    public Task<ModelCatalog?> StartDiscovery(Profile settings, string key, bool probeIfUnlisted = false)
    {
        ulong generation;
        var source = new CancellationTokenSource();
        lock (gate)
        {
            discoveryTask?.Cancel();
            discoveryTask = source;
            generation = ++discoveryGeneration;
            IsDiscovering = true;
            LastError = null;
        }
        Changed?.Invoke();
        return Run();

        async Task<ModelCatalog?> Run()
        {
            ModelCatalog? result = null;
            string? failure = null;
            bool cancelled = false;
            try
            {
                result = await ProviderCatalog.Discover(settings, key, probeIfUnlisted, session, maxRetries, retryDelay, source.Token);
            }
            catch (OperationCanceledException) { cancelled = true; }
            catch (Exception error) { failure = error.Message; }
            lock (gate)
            {
                if (discoveryGeneration != generation) return null;
                IsDiscovering = false;
                if (cancelled || (result != null && source.IsCancellationRequested)) result = null;
                else if (result != null)
                {
                    Catalog = result;
                    LastError = result.Error?.Message;
                }
                else LastError = failure;
            }
            Changed?.Invoke();
            return result;
        }
    }

    public Task<ProbeResult?> StartProbe(Profile settings, string key, double timeout = 15)
    {
        ulong generation;
        var source = new CancellationTokenSource();
        lock (gate)
        {
            probeTask?.Cancel();
            probeTask = source;
            generation = ++probeGeneration;
            IsProbing = true;
        }
        Changed?.Invoke();
        return Run();

        async Task<ProbeResult?> Run()
        {
            ProbeResult? result = null;
            bool cancelled = false;
            try
            {
                result = await ProviderCatalog.Probe(settings, key, session, timeout, source.Token);
            }
            catch (OperationCanceledException) { cancelled = true; }
            catch (Exception error)
            {
                result = new ProbeResult(ProbeStatus.ConnectionFailed, settings.Kind, settings.Endpoint, settings.Model, null, null,
                    error.Message, false, CapabilityProvenance.VerifiedProbe);
            }
            lock (gate)
            {
                if (probeGeneration != generation) return null;
                IsProbing = false;
                if (cancelled || source.IsCancellationRequested) result = null;
                else ProbeResult = result;
            }
            Changed?.Invoke();
            return result;
        }
    }

    public void Cancel()
    {
        lock (gate)
        {
            discoveryGeneration++;
            probeGeneration++;
            discoveryTask?.Cancel();
            probeTask?.Cancel();
            discoveryTask = null;
            probeTask = null;
            IsDiscovering = false;
            IsProbing = false;
        }
        Changed?.Invoke();
    }
}
