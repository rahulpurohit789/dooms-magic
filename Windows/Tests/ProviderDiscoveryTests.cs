using System.Net;

namespace DoomsMagic;

public class ProviderDiscoveryTests
{
    readonly CatalogFixture fixture = new();

    HttpClient FixtureSession() => new(fixture);

    [Fact]
    public async Task TestOpenAIDiscoveryProvenanceAndRecommendation()
    {
        fixture.Handler = request =>
        {
            Assert.Equal("https://api.openai.com/v1/models", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer dummy-openai-key", CatalogFixture.Header(request, "Authorization"));
            return (200, """
            {
              "data": [
                {"id": "text-embedding-3-large"},
                {"id": "whisper-1"},
                {"id": "o1-mini"},
                {"id": "gpt-4o-mini", "context_window": 128000},
                {"id": "gpt-4.1", "context_window": 1000000, "capabilities": {"vision": true, "structured_outputs": true}, "speed_tiers": ["default", "fastest"]}
              ]
            }
            """);
        };

        var settings = new Profile { Kind = Profile.Chat, Endpoint = Profile.DefaultEndpoint(Profile.Chat) };
        var catalog = await ProviderCatalog.Discover(settings, "dummy-openai-key", session: FixtureSession(), maxRetries: 0);

        Assert.Equal(CatalogDiscoveryStatus.Listed, catalog.Status);
        Assert.Null(catalog.Error);
        Assert.Equal(new[] { "gpt-4.1", "gpt-4o-mini", "o1-mini" }, catalog.Candidates.Select(c => c.Id));
        Assert.Equal("gpt-4.1", catalog.Recommendation?.ModelID);
        Assert.True(catalog.Recommendation?.ScreenContext);
        Assert.True(catalog.Recommendation?.AllowActions);

        var flagship = catalog.Candidate("gpt-4.1")!;
        Assert.True(flagship.Capabilities.Vision.Supported);
        Assert.Equal(CapabilityProvenance.ApiMetadata, flagship.Capabilities.Vision.Provenance);
        Assert.Equal(new[] { ModelPace.Standard, ModelPace.Fastest }, flagship.Capabilities.Pace.Available);
        Assert.Equal(CapabilityProvenance.ApiMetadata, flagship.Capabilities.Pace.Provenance);

        var mini = catalog.Candidate("gpt-4o-mini")!;
        Assert.True(mini.Capabilities.Vision.Supported);
        Assert.Equal(CapabilityProvenance.Inferred, mini.Capabilities.Vision.Provenance);
        Assert.Equal(new[] { ModelPace.Unavailable }, mini.Capabilities.Pace.Available);
        Assert.Equal(CapabilityProvenance.Unknown, mini.Capabilities.Pace.Provenance);

        var textOnly = catalog.Candidate("o1-mini")!;
        Assert.Equal(ModelAvailability.Limited, textOnly.Availability);
        Assert.False(textOnly.Capabilities.Vision.Supported);
        Assert.False(textOnly.Capabilities.DesktopActions.Supported);

        var screenTool = catalog.Tools.First(t => t.Kind == ToolKind.ScreenContext);
        Assert.True(screenTool.Available);
        Assert.Equal(CapabilityProvenance.ApiMetadata, screenTool.Provenance);
    }

    [Fact]
    public async Task TestAnthropicPaginationAndCapabilities()
    {
        fixture.Handler = request =>
        {
            Assert.Equal("dummy-anthropic-key", CatalogFixture.Header(request, "x-api-key"));
            Assert.Equal("2023-06-01", CatalogFixture.Header(request, "anthropic-version"));
            if (request.RequestUri!.Query.Contains("after_id=claude-3-5-haiku"))
                return (200, """{"data":[{"id":"claude-sonnet-4-20250514","display_name":"Claude Sonnet 4","max_input_tokens":200000}],"has_more":false}""");
            return (200, """{"data":[{"id":"claude-3-5-haiku","display_name":"Claude 3.5 Haiku"}],"has_more":true,"last_id":"claude-3-5-haiku"}""");
        };

        var settings = new Profile { Kind = Profile.Anthropic, Endpoint = Profile.DefaultEndpoint(Profile.Anthropic) };
        var catalog = await ProviderCatalog.Discover(settings, "dummy-anthropic-key", session: FixtureSession(), maxRetries: 0);

        Assert.Equal(CatalogDiscoveryStatus.Listed, catalog.Status);
        Assert.Equal(2, catalog.Candidates.Count);
        Assert.Equal("claude-sonnet-4-20250514", catalog.Recommendation?.ModelID);
        Assert.Equal("Claude Sonnet 4", catalog.RecommendedCandidate?.DisplayName);
        Assert.Equal(CapabilityProvenance.Inferred, catalog.RecommendedCandidate?.Capabilities.Vision.Provenance);
    }

    [Fact]
    public async Task TestGeminiPaginationAndGenerateContentFiltering()
    {
        fixture.Handler = request =>
        {
            Assert.Equal("/v1beta/models", request.RequestUri!.AbsolutePath);
            Assert.Equal("dummy-gemini-key", CatalogFixture.Header(request, "x-goog-api-key"));
            if (request.RequestUri.Query.Contains("pageToken=p2"))
                return (200, """
                {
                  "models": [
                    {"name": "models/gemini-2.5-pro", "displayName": "Gemini 2.5 Pro", "inputTokenLimit": 1048576, "supportedGenerationMethods": ["generateContent"]}
                  ]
                }
                """);
            return (200, """
            {
              "models": [
                {"name": "models/embedding-001", "supportedGenerationMethods": ["embedContent"]},
                {"name": "models/gemini-2.0-flash", "displayName": "Gemini 2.0 Flash", "supportedGenerationMethods": ["generateContent"]}
              ],
              "nextPageToken": "p2"
            }
            """);
        };

        var settings = new Profile { Kind = Profile.Gemini, Endpoint = Profile.DefaultEndpoint(Profile.Gemini) };
        var catalog = await ProviderCatalog.Discover(settings, "dummy-gemini-key", session: FixtureSession(), maxRetries: 0);

        Assert.Equal(CatalogDiscoveryStatus.Listed, catalog.Status);
        Assert.Equal(new[] { "gemini-2.5-pro", "gemini-2.0-flash" }, catalog.Candidates.Select(c => c.Id));
        Assert.Equal("gemini-2.5-pro", catalog.Recommendation?.ModelID);
        Assert.Equal(CapabilityProvenance.ApiMetadata, catalog.RecommendedCandidate?.Capabilities.Text.Provenance);
    }

    [Fact]
    public async Task TestKeyWithLimitedModelsAndEmptyCompatibleCatalog()
    {
        fixture.Handler = _ => (200, """{"data":[{"id":"o1-mini"}]}""");

        var settings = new Profile { Kind = Profile.Chat, Endpoint = Profile.DefaultEndpoint(Profile.Chat) };
        var limited = await ProviderCatalog.Discover(settings, "restricted-key", session: FixtureSession(), maxRetries: 0);

        Assert.Equal(CatalogDiscoveryStatus.Listed, limited.Status);
        Assert.Equal("o1-mini", limited.Recommendation?.ModelID);
        Assert.False(limited.Recommendation?.ScreenContext);
        Assert.False(limited.Recommendation?.AllowActions);
        Assert.NotEmpty(limited.Gaps);
        Assert.False(limited.Tools.First(t => t.Kind == ToolKind.ScreenContext).Available);

        fixture.Handler = _ => (200, """{"data":[{"id":"text-embedding-3-small"}]}""");
        var empty = await ProviderCatalog.Discover(settings, "embeddings-only-key", session: FixtureSession(), maxRetries: 0);
        Assert.Equal(CatalogDiscoveryStatus.EmptyCatalog, empty.Status);
        Assert.Empty(empty.Candidates);
        Assert.Null(empty.Recommendation);
        Assert.Contains("compatible", empty.Gaps[0]);
    }

    [Fact]
    public async Task TestProviderWithNoListingAPIAndSafeProbe()
    {
        fixture.Handler = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/models")) return (404, """{"error":"not found"}""");
            return (200, """{"choices":[{"finish_reason":"stop","message":{"content":"{\"action\":\"done\",\"message\":\"ok\"}"}}]}""");
        };

        var settings = new Profile { Kind = Profile.Chat, Endpoint = "http://127.0.0.1:8090/v1/chat/completions", Model = "local-vision" };
        var catalog = await ProviderCatalog.Discover(settings, "", probeIfUnlisted: true, session: FixtureSession(), maxRetries: 0);

        Assert.Equal(CatalogDiscoveryStatus.NoListingAPI, catalog.Status);
        Assert.Null(catalog.Error);
        Assert.Equal(ProbeStatus.Verified, catalog.Probe?.Status);
        Assert.True(catalog.Probe?.VerifiedStructuredAction);
        Assert.Equal("local-vision", catalog.Recommendation?.ModelID);
        Assert.Equal(CapabilityProvenance.VerifiedProbe, catalog.Recommendation?.Provenance);
    }

    [Fact]
    public async Task TestCustomToolEndpointDiscoveryAndNoListingFallback()
    {
        fixture.Handler = request =>
        {
            Assert.Equal("http://127.0.0.1:9090/v1/models", request.RequestUri!.AbsoluteUri);
            return (200, """{"data":[{"id":"qwen-tools-7b"}]}""");
        };

        var toolSettings = new Profile { Kind = Profile.Tools, Endpoint = "http://127.0.0.1:9090/v1/chat/completions" };
        var listed = await ProviderCatalog.Discover(toolSettings, "", session: FixtureSession(), maxRetries: 0);

        Assert.Equal(CatalogDiscoveryStatus.Listed, listed.Status);
        Assert.Equal("qwen-tools-7b", listed.Recommendation?.ModelID);
        Assert.False(listed.Recommendation?.ScreenContext);
        Assert.False(listed.Recommendation?.AllowActions);
        Assert.True(listed.Tools.First(t => t.Kind == ToolKind.WindowsTools).Available);
        Assert.False(listed.Tools.First(t => t.Kind == ToolKind.ScreenContext).Available);

        // Custom JSON endpoint has no listing API and supports safe text probe
        var customSettings = new Profile { Kind = Profile.Custom, Endpoint = "http://127.0.0.1:9091/step", Model = "my-tool", Path = "out.action" };
        fixture.Handler = request =>
        {
            Assert.Equal("http://127.0.0.1:9091/step", request.RequestUri!.AbsoluteUri);
            return (200, """{"out":{"action":{"action":"done","message":"ok"}}}""");
        };
        var customCatalog = await ProviderCatalog.Discover(customSettings, "", probeIfUnlisted: true, session: FixtureSession(), maxRetries: 0);
        Assert.Equal(CatalogDiscoveryStatus.NoListingAPI, customCatalog.Status);
        Assert.Equal(ProbeStatus.Verified, customCatalog.Probe?.Status);
        Assert.True(customCatalog.Tools.First(t => t.Kind == ToolKind.CustomAdapter).Available);
    }

    [Fact]
    public async Task TestDeniedAccessDistinctFromConnectionFailureAndKeyNotLeaked()
    {
        const string secret = "sk-fixture-secret-never-log-12345";
        fixture.Handler = _ => (401, """{"error":"unauthorized"}""");

        var settings = new Profile { Kind = Profile.Chat, Endpoint = Profile.DefaultEndpoint(Profile.Chat) };
        var denied = await ProviderCatalog.Discover(settings, secret, session: FixtureSession(), maxRetries: 2,
            retryDelay: TimeSpan.FromMilliseconds(10));

        Assert.Equal(CatalogDiscoveryStatus.AccessDenied, denied.Status);
        Assert.False(denied.Retryable);
        Assert.NotNull(denied.Error);
        Assert.Equal(1, fixture.RequestCount);
        Assert.DoesNotContain(secret, denied.Summary);
        Assert.DoesNotContain(secret, string.Concat(denied.Gaps));

        fixture.Reset();
        fixture.Handler = _ => (503, "");
        var failed = await ProviderCatalog.Discover(settings, secret, session: FixtureSession(), maxRetries: 0);
        Assert.Equal(CatalogDiscoveryStatus.ConnectionFailed, failed.Status);
        Assert.True(failed.Retryable);
    }

    [Fact]
    public async Task TestRetriesOnTransientFailureSucceeds()
    {
        fixture.Handler = _ => fixture.RequestCount == 1 ? (503, "") : (200, """{"data":[{"id":"gpt-4o"}]}""");

        var settings = new Profile { Kind = Profile.Chat, Endpoint = Profile.DefaultEndpoint(Profile.Chat) };
        var catalog = await ProviderCatalog.Discover(settings, "dummy-key", session: FixtureSession(), maxRetries: 2,
            retryDelay: TimeSpan.FromMilliseconds(10));

        Assert.Equal(CatalogDiscoveryStatus.Listed, catalog.Status);
        Assert.Equal(2, fixture.RequestCount);
        Assert.Equal("gpt-4o", catalog.Recommendation?.ModelID);
    }

    [Fact]
    public async Task TestCancellationDuringSlowDiscovery()
    {
        fixture.DelaySeconds = 1.5;
        fixture.Handler = _ => (200, """{"data":[{"id":"gpt-4o"}]}""");

        using var cancel = new CancellationTokenSource();
        var task = ProviderCatalog.Discover(new Profile { Kind = Profile.Chat, Endpoint = Profile.DefaultEndpoint(Profile.Chat) },
            "dummy-key", session: FixtureSession(), maxRetries: 0, token: cancel.Token);

        await Task.Delay(40);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task TestChangingProviderDuringSlowRequestIgnoresStaleResult()
    {
        fixture.PerRequestDelay = request => request.RequestUri!.Host == "api.openai.com" ? 0.35 : 0.01;
        fixture.Handler = request => request.RequestUri!.Host == "api.openai.com"
            ? (200, """{"data":[{"id":"gpt-4o"}]}""")
            : (200, """{"data":[{"id":"claude-sonnet-4-20250514"}]}""");

        var controller = new ProviderDiscoveryController(FixtureSession(), maxRetries: 0);
        var slowTask = controller.StartDiscovery(
            new Profile { Kind = Profile.Chat, Endpoint = Profile.DefaultEndpoint(Profile.Chat) }, "openai-key");
        await Task.Delay(25);

        // User switches provider while OpenAI request is still in flight.
        var fastTask = controller.StartDiscovery(
            new Profile { Kind = Profile.Anthropic, Endpoint = Profile.DefaultEndpoint(Profile.Anthropic) }, "anthropic-key");

        var fastResult = await fastTask;
        var slowResult = await slowTask;

        Assert.Null(slowResult);
        Assert.Equal(Profile.Anthropic, fastResult?.Provider);
        Assert.Equal(Profile.Anthropic, controller.Catalog?.Provider);
        Assert.Equal("claude-sonnet-4-20250514", controller.Catalog?.Recommendation?.ModelID);
        Assert.False(controller.IsDiscovering);
    }

    [Fact]
    public async Task TestSafeTextProbeClassifications()
    {
        var settings = new Profile { Kind = Profile.Chat, Endpoint = Profile.DefaultEndpoint(Profile.Chat), Model = "gpt-4o" };
        var client = new Provider(settings, "dummy-key", FixtureSession());

        // Verified structured JSON action and text-only (no image bytes sent)
        fixture.Handler = _ =>
        {
            Assert.DoesNotContain("image_url", fixture.LastBody);
            return (200, """{"choices":[{"finish_reason":"stop","message":{"content":"{\"action\":\"done\",\"message\":\"ok\"}"}}]}""");
        };
        var verified = await client.Probe();
        Assert.Equal(ProbeStatus.Verified, verified.Status);
        Assert.True(verified.IsUsable);
        Assert.True(verified.VerifiedStructuredAction);

        // Plain text response (reachable but not strict Doom's Magic Action JSON)
        fixture.Handler = _ => (200, """{"choices":[{"finish_reason":"stop","message":{"content":"Hello there"}}]}""");
        var textOnly = await client.Probe();
        Assert.Equal(ProbeStatus.ReachableTextOnly, textOnly.Status);
        Assert.True(textOnly.IsUsable);
        Assert.False(textOnly.VerifiedStructuredAction);

        // Access denied
        fixture.Handler = _ => (403, "");
        var denied = await client.Probe();
        Assert.Equal(ProbeStatus.AccessDenied, denied.Status);
        Assert.False(denied.IsUsable);

        // Model unavailable
        fixture.Handler = _ => (404, "");
        var missing = await client.Probe();
        Assert.Equal(ProbeStatus.ModelUnavailable, missing.Status);
        Assert.False(missing.IsUsable);

        // Rate limited
        fixture.Handler = _ => (429, "");
        var limited = await client.Probe();
        Assert.Equal(ProbeStatus.RateLimited, limited.Status);
        Assert.False(limited.IsUsable);
    }

    [Fact]
    public async Task TestProfilePersistenceWithDiscoverySnapshotAcrossRelaunch()
    {
        string file = Path.Combine(AppPaths.Data, "profiles-" + Guid.NewGuid().ToString("N") + ".json");

        fixture.Handler = _ => (200, """{"data":[{"id":"gpt-4.1","capabilities":{"vision":true},"speed_tiers":["default","fastest"]}]}""");

        var settings = new Profile { Kind = Profile.Chat, Endpoint = Profile.DefaultEndpoint(Profile.Chat), KeyScope = Guid.NewGuid() };
        var catalog = await ProviderCatalog.Discover(settings, "dummy", session: FixtureSession(), maxRetries: 0);
        var recommendation = catalog.Recommendation!;

        var profile = settings.Apply(recommendation, catalog);
        profile = profile.RecordProbe(new ProbeResult(ProbeStatus.Verified, Profile.Chat, Profile.DefaultEndpoint(Profile.Chat),
            "gpt-4.1", 200, 42, "Verified", true, CapabilityProvenance.VerifiedProbe));

        var library = new Preferences();
        library.Use(profile);
        library.Save(file);

        var reloaded = Preferences.Load(file);
        var restored = reloaded.Active!;
        Assert.Equal("gpt-4.1", restored.Model);
        Assert.True(restored.UsesScreen);
        Assert.True(restored.AllowActions);
        Assert.Equal(CatalogDiscoveryStatus.Listed, restored.Discovery?.Status);
        Assert.Equal(ModelPace.Standard, restored.Discovery?.Pace);
        Assert.Equal(CapabilityProvenance.VerifiedProbe, restored.Discovery?.Provenance);
        Assert.Equal(ProbeStatus.Verified, restored.Discovery?.LastProbe?.Status);
        Assert.Equal(profile, restored);
    }
}

/// Answers requests from memory so no test reaches the network.
sealed class CatalogFixture : HttpMessageHandler
{
    int requestCount;
    public Func<HttpRequestMessage, (int Status, string Body)>? Handler;
    public double DelaySeconds;
    public Func<HttpRequestMessage, double>? PerRequestDelay;
    public Dictionary<string, string> ResponseHeaders = new();
    public volatile string LastBody = "";
    public int RequestCount => Volatile.Read(ref requestCount);

    public void Reset()
    {
        Handler = null;
        DelaySeconds = 0;
        PerRequestDelay = null;
        ResponseHeaders = new();
        Interlocked.Exchange(ref requestCount, 0);
    }

    public static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Interlocked.Increment(ref requestCount);
        LastBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(token);
        double delay = PerRequestDelay?.Invoke(request) ?? DelaySeconds;
        if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), token);
        var (status, body) = Handler?.Invoke(request) ?? (500, "");
        var response = new HttpResponseMessage((HttpStatusCode)status)
            { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)), RequestMessage = request };
        foreach (var (name, value) in ResponseHeaders) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }
}
