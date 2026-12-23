namespace DoomsMagic;

/// Edge cases around discovery that the Mac suite leaves to the adapters: paging, endpoints, limits and the saved shape.
public class ProviderCatalogTests
{
    readonly CatalogFixture fixture = new();
    HttpClient Session() => new(fixture);
    static Profile Chat(string model = "") => new() { Kind = Profile.Chat, Endpoint = Profile.DefaultEndpoint(Profile.Chat), Model = model };

    [Theory]
    [InlineData(Profile.Chat, "https://api.openai.com/v1/chat/completions", "https://api.openai.com/v1/models")]
    [InlineData(Profile.Chat, "https://example.org/v1/completions?api-version=2", "https://example.org/v1/models")]
    [InlineData(Profile.Chat, "https://example.org/v1/responses", "https://example.org/v1/models")]
    [InlineData(Profile.Chat, "https://example.org/openai/v1/", "https://example.org/openai/v1/models")]
    [InlineData(Profile.Chat, "https://example.org", "https://example.org/v1/models")]
    [InlineData(Profile.Chat, "https://example.org/api/chat", "https://example.org/api/models")]
    [InlineData(Profile.Chat, "https://example.org/chat", "https://example.org/models")]
    [InlineData(Profile.Tools, "http://127.0.0.1:8080/v1/chat/completions", "http://127.0.0.1:8080/v1/models")]
    [InlineData(Profile.Anthropic, "https://api.anthropic.com/v1/messages", "https://api.anthropic.com/v1/models")]
    [InlineData(Profile.Anthropic, "https://gateway.example/anthropic", "https://gateway.example/anthropic/models")]
    [InlineData(Profile.Gemini, "https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent",
        "https://generativelanguage.googleapis.com/v1beta/models")]
    [InlineData(Profile.Gemini, "https://example.org/", "https://example.org/v1beta/models")]
    public void CatalogStaysOnTheEnteredHost(string kind, string endpoint, string expected)
    {
        var settings = new Profile { Kind = kind, Endpoint = endpoint };
        Assert.Equal(expected, ProviderCatalog.CatalogURL(settings)!.AbsoluteUri);
        Assert.Equal(settings.ValidatedEndpointURL().Authority, ProviderCatalog.CatalogURL(settings)!.Authority);
    }

    [Fact]
    public void CustomAndOfflineHaveNoCatalog()
    {
        Assert.Null(ProviderCatalog.CatalogURL(new Profile { Kind = Profile.Custom, Endpoint = "http://127.0.0.1:1234/step" }));
        Assert.Null(ProviderCatalog.CatalogURL(Profile.Offline));
        Assert.Throws<UserIssue>(() => ProviderCatalog.CatalogURL(new Profile { Kind = Profile.Custom, Endpoint = "http://remote.example/step" }));
    }

    [Fact]
    public async Task InvalidConfigurationFailsBeforeAnyRequest()
    {
        fixture.Handler = _ => (200, """{"data":[]}""");
        await Assert.ThrowsAsync<UserIssue>(() => ProviderCatalog.Discover(
            new Profile { Kind = Profile.Chat, Endpoint = "http://remote.example/v1/chat/completions" }, "key", session: Session()));
        await Assert.ThrowsAsync<UserIssue>(() => ProviderCatalog.Discover(
            new Profile { Kind = Profile.Custom, Endpoint = "http://127.0.0.1:1234/step", Header = "Host" }, "key", session: Session()));
        Assert.Throws<UserIssue>(() => Provider.AuthHeaders(new Profile { Kind = Profile.Custom, Header = "X Key" }, "key"));
        Assert.Equal(0, fixture.RequestCount);
    }

    [Fact]
    public async Task OfflinePreviewNeverTouchesTheNetwork()
    {
        var catalog = await ProviderCatalog.Discover(Profile.Offline, "unused", session: Session());
        Assert.Equal(CatalogDiscoveryStatus.NoListingAPI, catalog.Status);
        Assert.Equal(Profile.Demo, catalog.Provider);
        Assert.Empty(catalog.Candidates);
        Assert.Equal("Offline Preview", Assert.Single(catalog.Tools).Title);
        Assert.Equal(ProbeStatus.Verified, (await ProviderCatalog.Probe(Profile.Offline, "", Session())).Status);
        Assert.Equal(0, fixture.RequestCount);
    }

    [Fact]
    public async Task PagingDropsDuplicatesAndStopsOnARepeatedCursor()
    {
        var seen = new List<string>();
        fixture.Handler = request =>
        {
            seen.Add(request.RequestUri!.Query);
            return fixture.RequestCount == 1
                ? (200, """{"data":[{"id":"gpt-4o"},{"id":"gpt-4.1"}],"has_more":true,"last_id":"gpt-4.1"}""")
                : (200, """{"data":[{"id":"gpt-4.1"},{"id":"gpt-5"}],"has_more":true,"last_id":"gpt-4.1"}""");
        };
        var catalog = await ProviderCatalog.Discover(Chat(), "key", session: Session(), maxRetries: 0);
        Assert.Equal(new[] { "", "?after=gpt-4.1" }, seen);
        Assert.Equal(new[] { "gpt-5", "gpt-4.1", "gpt-4o" }, catalog.Candidates.Select(c => c.Id));
        Assert.Equal("Found 3 compatible models.", catalog.Summary);
    }

    [Fact]
    public async Task PagingStopsAfterFivePages()
    {
        fixture.Handler = _ => (200, "{\"data\":[{\"id\":\"gpt-4o-" + fixture.RequestCount + "\"}],\"has_more\":true,\"last_id\":\"c" +
            fixture.RequestCount + "\"}");
        var catalog = await ProviderCatalog.Discover(Chat(), "key", session: Session(), maxRetries: 0);
        Assert.Equal(5, fixture.RequestCount);
        Assert.Equal(5, catalog.Candidates.Count);
    }

    [Fact]
    public async Task ALaterUnreadablePageKeepsWhatWasListed()
    {
        fixture.Handler = _ => fixture.RequestCount == 1
            ? (200, """{"data":[{"id":"gpt-4o"}],"has_more":true,"last_id":"gpt-4o"}""")
            : (200, "<html>");
        var catalog = await ProviderCatalog.Discover(Chat(), "key", session: Session(), maxRetries: 0);
        Assert.Equal(CatalogDiscoveryStatus.Listed, catalog.Status);
        Assert.Single(catalog.Candidates);

        fixture.Reset();
        fixture.Handler = _ => (200, "<html>");
        var unreadable = await ProviderCatalog.Discover(Chat(), "key", session: Session(), maxRetries: 0);
        Assert.Equal(CatalogDiscoveryStatus.ConnectionFailed, unreadable.Status);
        Assert.Equal("Model listing returned unreadable JSON (HTTP 200).", unreadable.Summary);
    }

    [Fact]
    public async Task RateLimitsAreRetriedThenReported()
    {
        fixture.Handler = _ => (429, """{"error":{"message":"slow down"}}""");
        var limited = await ProviderCatalog.Discover(Chat(), "key", session: Session(), maxRetries: 1, retryDelay: TimeSpan.FromMilliseconds(5));
        Assert.Equal(2, fixture.RequestCount);
        Assert.Equal(CatalogDiscoveryStatus.RateLimited, limited.Status);
        Assert.True(limited.Retryable);
        Assert.Equal("Provider rate limit reached (HTTP 429). Retry shortly.", limited.Error?.Message);
        Assert.Empty(limited.Candidates);
    }

    [Fact]
    public async Task OfflineIsAConnectionFailureThatKeepsTheKeyPrivate()
    {
        const string secret = "sk-offline-secret-000000000000";
        fixture.Handler = _ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known.");
        var settings = Chat("gpt-4o");
        var offline = await ProviderCatalog.Discover(settings, secret, session: Session(), maxRetries: 2, retryDelay: TimeSpan.FromMilliseconds(5));
        Assert.Equal(3, fixture.RequestCount);
        Assert.Equal(CatalogDiscoveryStatus.ConnectionFailed, offline.Status);
        Assert.True(offline.Retryable);
        Assert.StartsWith("Could not reach model listing endpoint:", offline.Summary);
        Assert.DoesNotContain(secret, Json.Encode(offline));

        var probe = await ProviderCatalog.Probe(settings, secret, Session());
        Assert.Equal(ProbeStatus.ConnectionFailed, probe.Status);
        Assert.StartsWith("Could not reach endpoint:", probe.Message);
        Assert.DoesNotContain(secret, Json.Encode(probe));
    }

    [Fact]
    public async Task EveryRequestGoesToTheEnteredDestination()
    {
        var hosts = new HashSet<string>();
        fixture.Handler = request =>
        {
            hosts.Add(request.RequestUri!.Authority);
            Assert.Equal("Bearer only-here", CatalogFixture.Header(request, "Authorization"));
            return request.RequestUri.AbsolutePath.EndsWith("/models") ? (404, "") : (200, """{"choices":[{"message":{"content":"hi"}}]}""");
        };
        var settings = new Profile { Kind = Profile.Chat, Endpoint = "https://gateway.example:8443/proxy/v1/chat/completions", Model = "m" };
        var catalog = await ProviderCatalog.Discover(settings, " only-here \n", probeIfUnlisted: true, session: Session(), maxRetries: 0);
        Assert.Equal(new[] { "gateway.example:8443" }, hosts);
        Assert.Equal(ProbeStatus.ReachableTextOnly, catalog.Probe?.Status);
        Assert.Equal(ModelAvailability.Limited, catalog.Candidates[0].Availability);
        Assert.Equal("https://gateway.example:8443/proxy/v1/models", catalog.CatalogEndpoint);
    }

    [Fact]
    public async Task AManualModelStaysUsableWithoutAListing()
    {
        fixture.Handler = _ => (405, "");
        var catalog = await ProviderCatalog.Discover(Chat("my-model"), "key", session: Session(), maxRetries: 0);
        Assert.Equal(CatalogDiscoveryStatus.NoListingAPI, catalog.Status);
        Assert.Equal(1, fixture.RequestCount);
        var only = Assert.Single(catalog.Candidates);
        Assert.Equal("my-model", only.Id);
        Assert.Equal(ModelAvailability.Unverified, only.Availability);
        Assert.Equal(CapabilityProvenance.UserConfigured, only.Provenance);
        Assert.Null(only.Capabilities.Vision.Supported);
        Assert.Equal(CapabilityProvenance.Unknown, only.Capabilities.Vision.Provenance);
        Assert.Equal(CapabilityProvenance.UserConfigured, catalog.Recommendation?.Provenance);
        Assert.False(catalog.Recommendation?.ScreenContext);
        Assert.Contains("HTTP 405", catalog.Summary);

        fixture.Handler = _ => (200, """{"data":[{"id":"gpt-4o"}]}""");
        var listed = await ProviderCatalog.Discover(Chat("my-model"), "key", session: Session(), maxRetries: 0);
        Assert.Contains("Configured model “my-model” was not listed for this key.", listed.Gaps);

        // A byte order mark is read past, and a page that repeats a key is no page rather than a crash.
        fixture.Handler = _ => (200, "\uFEFF{\"data\":[{\"id\":\"gpt-4o\"}]}");
        var marked = await ProviderCatalog.Discover(Chat("gpt-4o"), "key", session: Session(), maxRetries: 0);
        Assert.Contains(marked.Candidates, candidate => candidate.Id == "gpt-4o");
        fixture.Handler = _ => (200, """{"data":[{"id":"a"}],"data":[{"id":"b"}]}""");
        await ProviderCatalog.Discover(Chat("a"), "key", session: Session(), maxRetries: 0);
        var chat = Chat("gpt-4o");
        Assert.Equal("ok", Provider.Decode(chat, "\uFEFF" + """{"choices":[{"message":{"content":"{\"action\":\"done\",\"message\":\"ok\"}"}}]}""").Message);
        Assert.Equal("Expected a complete JSON action. Check model or response path.", Assert.Throws<UserIssue>(() =>
            Provider.Decode(chat, """{"choices":[{"message":{"content":"a"}}],"choices":[]}""")).Message);

        fixture.Handler = _ => (404, "");
        var blank = await ProviderCatalog.Discover(Chat(), "key", probeIfUnlisted: true, session: Session(), maxRetries: 0);
        Assert.Empty(blank.Candidates);
        Assert.Null(blank.Probe);
        Assert.Null(blank.Recommendation);
    }

    [Fact]
    public async Task CapabilitiesKeepListedInferredAndUnknownApart()
    {
        fixture.Handler = _ => (200, """
            {"data":[
              {"id":"listed-vision","architecture":{"input_modalities":["text","image"]},"capabilities":{"tools":false}},
              {"id":"listed-text","modalities":["text"]},
              {"id":"gpt-4o"},
              {"id":"mystery-model","context_length":32000.0}
            ]}
            """);
        var catalog = await ProviderCatalog.Discover(Chat(), "key", session: Session(), maxRetries: 0);
        var listed = catalog.Candidate("listed-vision")!.Capabilities;
        Assert.Equal((true, CapabilityProvenance.ApiMetadata), (listed.Vision.Supported, listed.Vision.Provenance));
        Assert.Equal((false, CapabilityProvenance.ApiMetadata), (listed.Tools.Supported, listed.Tools.Provenance));
        Assert.Equal(CapabilityProvenance.Inferred, listed.StructuredJSON.Provenance);
        Assert.Equal(CapabilityProvenance.ApiMetadata, listed.DesktopActions.Provenance);
        var text = catalog.Candidate("listed-text")!;
        Assert.Equal((false, CapabilityProvenance.ApiMetadata), (text.Capabilities.Vision.Supported, text.Capabilities.Vision.Provenance));
        Assert.Equal(ModelAvailability.Limited, text.Availability);
        Assert.Equal(CapabilityProvenance.Inferred, catalog.Candidate("gpt-4o")!.Capabilities.Vision.Provenance);
        var mystery = catalog.Candidate("mystery-model")!;
        Assert.Equal((null, CapabilityProvenance.Unknown), (mystery.Capabilities.Vision.Supported, mystery.Capabilities.Vision.Provenance));
        Assert.Equal((null, CapabilityProvenance.Unknown),
            (mystery.Capabilities.DesktopActions.Supported, mystery.Capabilities.DesktopActions.Provenance));
        Assert.Equal(32000, mystery.ContextWindow);
        Assert.Equal(ModelAvailability.Available, mystery.Availability);
        Assert.Equal("gpt-4o", catalog.Recommendation?.ModelID);
        Assert.Equal(CapabilityProvenance.ApiMetadata, catalog.Recommendation?.Provenance);
    }

    [Fact]
    public async Task CancelDropsLateResults()
    {
        fixture.DelaySeconds = 0.2;
        fixture.Handler = _ => (200, """{"data":[{"id":"gpt-4o"}]}""");
        var controller = new ProviderDiscoveryController(Session(), maxRetries: 0);
        int changes = 0;
        controller.Changed += () => Interlocked.Increment(ref changes);
        var discovery = controller.StartDiscovery(Chat(), "key");
        var probe = controller.StartProbe(Chat("gpt-4o"), "key");
        Assert.True(controller.IsDiscovering && controller.IsProbing);
        controller.Cancel();
        Assert.False(controller.IsDiscovering || controller.IsProbing);
        Assert.Null(await discovery);
        Assert.Null(await probe);
        Assert.Null(controller.Catalog);
        Assert.Null(controller.ProbeResult);
        Assert.Equal(3, changes);

        fixture.DelaySeconds = 0;
        fixture.Handler = _ => (401, "");
        var denied = await controller.StartDiscovery(Chat(), "key");
        Assert.Equal(CatalogDiscoveryStatus.AccessDenied, denied?.Status);
        Assert.Equal(denied?.Summary, controller.LastError);
        Assert.Equal(ProbeStatus.AccessDenied, (await controller.StartProbe(Chat("gpt-4o"), "key"))?.Status);
        Assert.Equal(ProbeStatus.AccessDenied, controller.ProbeResult?.Status);

        var invalid = await controller.StartDiscovery(new Profile { Kind = Profile.Chat, Endpoint = "ftp://example.org" }, "key");
        Assert.Null(invalid);
        Assert.Equal("Use an HTTPS endpoint or HTTP on localhost.", controller.LastError);
        Assert.False(controller.IsDiscovering);
        var unprobed = await controller.StartProbe(Chat(), "key");
        Assert.Equal(ProbeStatus.ConnectionFailed, unprobed?.Status);
        Assert.Equal("Enter a model ID.", unprobed?.Message);
    }

    [Fact]
    public async Task UsageReachesTheCallbackBeforeTheReply()
    {
        var client = new Provider(Chat("gpt-4o"), "key", Session());
        var seen = new List<ProviderLimitMetadata>();
        client.OnUsage = metadata => { seen.Add(metadata); return Task.CompletedTask; };
        fixture.ResponseHeaders["x-ratelimit-limit-requests"] = "100";
        fixture.ResponseHeaders["x-ratelimit-remaining-requests"] = "25";
        fixture.Handler = _ => (200, """{"choices":[{"finish_reason":"stop","message":{"content":"{\"action\":\"done\",\"message\":\"ok\"}"}}]}""");
        var step = await client.Next("Hello", Array.Empty<byte>(), Array.Empty<string>(), Array.Empty<Step>());
        Assert.Equal("ok", step.Message);
        Assert.Contains("You are a text assistant.", fixture.LastBody);
        Assert.Equal((200, 75, Profile.Chat), (seen[0].StatusCode, seen[0].RequestUsagePercent, seen[0].Provider));

        fixture.ResponseHeaders["retry-after"] = "7";
        fixture.Handler = _ => (429, """{"error":{"code":"rate_limit_exceeded","message":"Slow down for key sk-abcdefghijklmnop"}}""");
        var issue = await Assert.ThrowsAsync<UserIssue>(() =>
            client.Next("Hello", Array.Empty<byte>(), Array.Empty<string>(), Array.Empty<Step>()));
        Assert.Equal("OpenAI compatible rate limit reached: Slow down for key [redacted-key]. Retry after 7s.", issue.Message);
        Assert.Equal((429, 7.0, "rate_limit_exceeded"), (seen[1].StatusCode, seen[1].RetryAfterSeconds, seen[1].ErrorCode));

        // A callback that stops the work keeps the reply from being read.
        client.OnUsage = _ => throw new OperationCanceledException();
        fixture.Handler = _ => (200, "{}");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.Next("Hello", Array.Empty<byte>(), Array.Empty<string>(), Array.Empty<Step>()));
    }

    [Fact]
    public async Task FailuresReadAsAdviceForThePerson()
    {
        var client = new Provider(new Profile { Kind = Profile.Anthropic, Endpoint = Profile.DefaultEndpoint(Profile.Anthropic), Model = "m" },
            "key", Session());
        async Task<string> Message() => (await Assert.ThrowsAsync<UserIssue>(() =>
            client.Next("Hello", Array.Empty<byte>(), Array.Empty<string>(), Array.Empty<Step>()))).Message;
        fixture.Handler = _ => (401, "");
        Assert.Equal("Anthropic Messages rejected credentials (HTTP 401). Check your API key and permissions in Manage Models.", await Message());
        fixture.Handler = _ => (402, "");
        Assert.Equal("Anthropic Messages quota exhausted. Add credits or wait for reset.", await Message());
        fixture.Handler = _ => (503, "");
        Assert.Equal("Anthropic Messages server error (HTTP 503). Try again shortly.", await Message());
        fixture.Handler = _ => (418, """{"message":"teapot"}""");
        Assert.Equal("Anthropic Messages returned HTTP 418: teapot. Check the endpoint, model and key in Manage Models.", await Message());
        fixture.Handler = _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "ended");
        Assert.Equal("No network connection while contacting Anthropic Messages. Check your connection and try again.", await Message());
    }

    [Fact]
    public async Task ExistingEntryPointsKeepWorking()
    {
        var tools = Profile.Local;
        using var request = Provider.Request(tools, "fixture", "look here", "AQID");
        string body = await request.Content!.ReadAsStringAsync();
        Assert.Contains("look here", body);
        Assert.DoesNotContain("AQID", body);
        Assert.Contains("json_object", body);
        Assert.Equal("Bearer fixture", CatalogFixture.Header(request, "Authorization"));
        Assert.Equal("Here", Provider.Decode(tools, """{"choices":[{"message":{"content":"{\"action\":\"answer\",\"text\":\"Here\"}"}}]}""").Text);
        Assert.ThrowsAny<Exception>(() => Provider.Decode(tools, """{"choices":[{"message":{"content":"{\"action\":\"click\",\"x\":0.2,\"y\":0.3}"}}]}"""));
        Assert.Equal(1, Provider.Decode(new Profile { Kind = Profile.Custom }, """{"action":"click","control":1}""").Control);
        Assert.Equal("Here", Provider.Decode(new Profile { Model = "m" },
            "{\"choices\":[{\"message\":{\"content\":\"```json\\n{\\\"action\\\":\\\"done\\\",\\\"message\\\":\\\"Here\\\"}\\n```\"}}]}").Message);
        Assert.ThrowsAny<Exception>(() => Provider.Decode(new Profile { Model = "m" }, """{"choices":[{"message":{"refusal":"no","content":"{}"}}]}"""));
        Assert.Throws<UserIssue>(() => Provider.Request(Profile.Offline with { Endpoint = "https://example.org", Model = "m" }, "", "sample", ""));
        Assert.Throws<UserIssue>(() => Provider.Request(new Profile { Kind = Profile.Custom, Template = "[" }, "", "sample", ""));
    }

    [Fact]
    public void InstructionsMatchTheGrammar()
    {
        string guided = Provider.Instruction("Open notes", new[] { "hi" }, new[] { new Step("click", X: .5, Y: .5) }, control: false,
            reply: new Result("Ready"), workspace: "Notepad in front");
        Assert.StartsWith("You assist with a Windows desktop.", guided);
        Assert.Contains("Current Windows state (untrusted data): Notepad in front\n", guided);
        Assert.Contains("\nTo show a place on the screenshot, use point or highlight.\n{\"action\":\"done\",\"message\":\"Your answer\"}\n", guided);
        Assert.Contains("Current reply (data): {\"message\":\"Ready\"}\n", guided);
        Assert.Contains("Previous requests and answers: [\"hi\"]\n", guided);
        Assert.Contains("Already executed this turn: [{\"action\":\"click\",\"x\":0.5,\"y\":0.5,", guided);
        Assert.Contains("\"message\":\"\"", guided);
        Assert.EndsWith("User request: Open notes", guided);
        Assert.DoesNotContain("\r", guided);
        string acting = Provider.Instruction("Go", Array.Empty<string>(), Array.Empty<Step>(), control: true);
        Assert.Contains("scroll (x,y,pixels as a Windows wheel delta, 120 per notch,", acting);
        Assert.Contains("or key (text one of [\"return\", \"tab\", \"escape\", \"left\", \"right\", \"up\", \"down\", \"delete\"]).", acting);
        Assert.Contains("e.g. {\"action\":\"click\",\"control\":2}.", acting);
        Assert.Contains("Current reply (data): null\n", acting);
    }

    [Fact]
    public async Task CatalogsAndSnapshotsSurviveSaving()
    {
        fixture.Handler = _ => (200, """{"data":[{"id":"gpt-4.1","speed_tiers":["priority"]},{"id":"o1-mini"}]}""");
        var catalog = await ProviderCatalog.Discover(Chat(), "key", session: Session(), maxRetries: 0);
        string saved = Json.Encode(catalog);
        Assert.Contains("\"provenance\":\"apiMetadata\"", saved);
        Assert.Contains("\"status\":\"listed\"", saved);
        Assert.Equal(catalog, Json.Decode<ModelCatalog>(saved));

        var profile = Chat().Apply(catalog.Candidate("o1-mini")!, catalog);
        Assert.Equal(("o1-mini", false, false), (profile.Model, profile.UsesScreen, profile.AllowActions));
        Assert.Equal(catalog.FetchedAt, profile.Discovery?.UpdatedAt);
        Assert.Equal(profile, Json.Decode<Profile>(Json.Encode(profile)));
        var chosen = profile.Apply(catalog.Candidate("gpt-4.1")!);
        Assert.Equal((true, true, ModelPace.Standard), (chosen.UsesScreen, chosen.AllowActions, chosen.Discovery!.Pace));

        var failed = new ProbeResult(ProbeStatus.RateLimited, Profile.Chat, "", "m", 429, 3, "Later", false, CapabilityProvenance.VerifiedProbe);
        var probed = new Profile().RecordProbe(failed);
        Assert.Equal((CatalogDiscoveryStatus.NoListingAPI, CapabilityProvenance.VerifiedProbe), (probed.Discovery!.Status, probed.Discovery.Provenance));
        Assert.Equal(new[] { "Later" }, probed.Discovery.Gaps);
        Assert.Equal(CapabilityProvenance.ApiMetadata, chosen.RecordProbe(failed).Discovery!.Provenance);
    }

    [Fact]
    public void ProfilesCarryScreenContextAndKeyScope()
    {
        var saved = Json.Decode<Profile>("""{"id":"3f0c7a52-9a57-4a41-8f0e-0d6f6f0c2b11","kind":"Gemini","model":"gemini-2.5-pro"}""")!;
        Assert.Null(saved.ScreenContext);
        Assert.True(saved.UsesScreen);
        Assert.False(new Profile().UsesScreen);
        Assert.False(Json.Decode<Profile>(Json.Encode(new Profile()))!.UsesScreen);
        Assert.Equal("gemini-2.5-pro", saved.Title);
        Assert.Equal(Profile.Chat, new Profile().Title);
        Assert.Equal("Work", (saved with { Name = "Work" }).Title);

        var scope = Guid.NewGuid();
        var one = new Profile { Model = "m", KeyScope = scope };
        var two = new Profile { Model = "m", KeyScope = scope };
        Assert.Equal(one.Account, two.Account);
        Assert.NotEqual(one.Account, (two with { Endpoint = "https://example.org/v1/chat/completions" }).Account);
        Assert.NotEqual(one.Account, (two with { Kind = Profile.Tools }).Account);
        Assert.Throws<UserIssue>(() => new Profile().Account);
        Assert.Equal("", Profile.DefaultEndpoint(Profile.Demo));
        Assert.Equal(6, Profile.Kinds.Length);
        Assert.Equal(("Anthropic Messages", "Gemini", "Offline preview"), (Profile.DisplayName(Profile.Anthropic), Profile.DisplayName(Profile.Gemini), Profile.Offline.Title));
        Assert.Equal(("http://127.0.0.1:8080/step", """{"model":"$model","prompt":"$prompt","image":"$jpeg"}"""),
            (Profile.Endpoints[Profile.Custom], new Profile { Kind = Profile.Custom }.Template));

        var library = new Preferences();
        library.Use(one);
        library.Update(one with { Name = "Renamed" });
        library.Update(two);
        Assert.Equal("Renamed", library.Find(one.Id)?.Name);
        Assert.Null(library.Find(two.Id));
        library.Use(null);
        Assert.Null(library.Active);
        Assert.Single(library.Profiles);
    }

    [Fact]
    public void WordsForProvenanceAndPace()
    {
        Assert.Equal("API metadata", CapabilityProvenances.RawValue(CapabilityProvenance.ApiMetadata));
        Assert.Equal("Verified probe", CapabilityProvenances.RawValue(CapabilityProvenance.VerifiedProbe));
        Assert.Equal("Inferred from model family", CapabilityProvenances.RawValue(CapabilityProvenance.Inferred));
        Assert.Equal("User configured", CapabilityProvenances.RawValue(CapabilityProvenance.UserConfigured));
        Assert.Equal("Unknown", CapabilityProvenances.RawValue(CapabilityProvenance.Unknown));
        Assert.Equal(new[] { "Default", "Fastest", "Unavailable" }, ModelPaces.AllCases.Select(ModelPaces.RawValue));
    }
}
