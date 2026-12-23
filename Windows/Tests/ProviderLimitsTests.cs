using System.Net;
using System.Net.Sockets;

namespace DoomsMagic;

public class ProviderLimitsTests
{
    static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void AnthropicHeadersReportTokenUsageAndRetryDate()
    {
        var now = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var headers = new Dictionary<string, string>
        {
            ["Anthropic-RateLimit-Requests-Limit"] = "50",
            ["anthropic-ratelimit-requests-remaining"] = "45",
            ["anthropic-ratelimit-tokens-limit"] = "8000000000",
            ["anthropic-ratelimit-tokens-remaining"] = "2000000000",
            ["anthropic-ratelimit-tokens-reset"] = "2026-03-01T12:01:00Z",
            ["retry-after"] = "Sun, 01 Mar 2026 12:00:30 GMT"
        };
        var metadata = ProviderLimitParser.ExtractMetadata(429, headers,
            Bytes("""{"type":"error","error":{"type":"rate_limit_error","message":"Slow down"}}"""), Profile.Anthropic, now);

        Assert.Equal(10, metadata.RequestUsagePercent);
        Assert.Equal(75, metadata.TokenUsagePercent);
        Assert.Equal((AllowanceBucket.Tokens, 75), metadata.HighestReportedUsage);
        Assert.Equal(30, metadata.RetryAfterSeconds);
        Assert.Equal("rate_limit_error", metadata.ErrorCode);
        Assert.True(metadata.IsRateLimitCode);
        Assert.Equal(ProviderMetadataProvenance.ProviderHeaders, metadata.Provenance);

        var state = Assert.IsType<ExecutionOutcome.ProviderQuota>(
            ProviderLimitParser.Classify(429, headers, Bytes("""{"error":{"type":"rate_limit_error","message":"Slow down"}}"""),
                Profile.Anthropic, now)).State;
        Assert.Equal("Anthropic Messages rate limit reached: Slow down. Retry after 30s.", state.Message);
        Assert.Equal(AllowanceBucket.Tokens, state.Bucket);
        Assert.True(state.CanResumeWithContinue);
    }

    [Fact]
    public void GeminiStatusTextAndBillingStatesAreRecognized()
    {
        var none = new Dictionary<string, string>();
        var exhausted = ProviderLimitParser.ExtractMetadata(429, none,
            Bytes("""{"error":{"code":429,"message":"Quota exceeded for requests","status":"RESOURCE_EXHAUSTED"}}"""), Profile.Gemini);
        Assert.Equal("RESOURCE_EXHAUSTED", exhausted.ErrorCode);
        Assert.True(exhausted.IsRateLimitCode);
        Assert.Equal(ProviderMetadataProvenance.ProviderErrorBody, exhausted.Provenance);
        Assert.Null(exhausted.HighestReportedUsage);

        var billing = Assert.IsType<ExecutionOutcome.ProviderQuota>(
            ProviderLimitParser.Classify(402, none, Array.Empty<byte>(), Profile.Chat)).State;
        Assert.Equal(ProviderLimitState.StateKind.QuotaExhausted, billing.Kind);
        Assert.Equal("OpenAI compatible quota exhausted. Add credits or wait for reset.", billing.Message);

        var waiting = Assert.IsType<ExecutionOutcome.ProviderQuota>(
            ProviderLimitParser.Classify(429, none, Bytes("not json"), Profile.Custom)).State;
        Assert.Equal("Custom JSON rate limit reached (HTTP 429). Wait briefly before retrying.", waiting.Message);

        // A byte order mark, a repeated key, a number where text belongs, or broken text never hide the outcome.
        var marked = ProviderLimitParser.ExtractMetadata(429, none,
            new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Bytes("""{"error":{"type":"rate_limit_error"}}""")).ToArray(), Profile.Anthropic);
        Assert.Equal("rate_limit_error", marked.ErrorCode);
        Assert.Equal("second", ProviderLimitParser.ExtractMetadata(429, none,
            Bytes("""{"error":{"code":"first","code":"second"}}"""), Profile.Chat).ErrorCode);
        Assert.Null(ProviderLimitParser.ExtractMetadata(429, none, Bytes("""{"code":429}"""), Profile.Chat).ErrorCode);
        foreach (var broken in new[] { new byte[] { (byte)'{', (byte)'"', 0xFF, (byte)'"', (byte)':', (byte)'1', (byte)'}' },
            Bytes("""{"message":"\\ud800"}""") })
            Assert.IsType<ExecutionOutcome.ProviderQuota>(ProviderLimitParser.Classify(429, none, broken, Profile.Custom));
        Assert.Equal(AllowanceBucket.Requests, waiting.Bucket);

        var flat = ProviderLimitParser.ExtractMetadata(400, none,
            Bytes("""{"type":"credit_balance_too_low","detail":"Add credits"}"""), Profile.Custom);
        Assert.True(flat.IsQuotaExhaustedCode);
        Assert.Equal("Add credits", flat.SanitizedMessage);
    }

    [Fact]
    public void StatusesOutsideLimitsBecomeSuccessOrTransportFailures()
    {
        var none = new Dictionary<string, string>();
        Assert.Equal(new ExecutionOutcome.Success("HTTP 200"),
            ProviderLimitParser.Classify(200, none, Array.Empty<byte>(), Profile.Chat));
        Assert.Null(ProviderLimitParser.UserIssue(new ExecutionOutcome.Success("HTTP 200")));

        var server = Assert.IsType<ExecutionOutcome.TransportFailure>(
            ProviderLimitParser.Classify(503, none, Bytes("""{"message":"Overloaded"}"""), Profile.Gemini)).Failure;
        Assert.Equal(TransportFailure.FailureKind.ServerError, server.Kind);
        Assert.True(server.Retryable);
        Assert.Equal("Gemini server error (HTTP 503): Overloaded. Try again shortly.", server.Message);

        var other = Assert.IsType<ExecutionOutcome.TransportFailure>(
            ProviderLimitParser.Classify(404, none, Array.Empty<byte>(), Profile.Chat)).Failure;
        Assert.Equal(TransportFailure.FailureKind.Unknown, other.Kind);
        Assert.False(other.Retryable);
        Assert.Equal("OpenAI compatible found no such model or address (HTTP 404). Check the model ID and endpoint URL in Manage Models.",
            ProviderLimitParser.UserIssue(new ExecutionOutcome.TransportFailure(other))?.Message);
    }

    [Fact]
    public void SendFailuresSeparateOfflineFromUnreachableHosts()
    {
        TransportFailure Failure(Exception error, bool online) => Assert.IsType<ExecutionOutcome.TransportFailure>(
            ProviderLimitParser.Classify(error, Profile.Chat, () => online)).Failure;

        var dns = new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known. (api.example.com:443)",
            new SocketException((int)SocketError.HostNotFound));
        Assert.Equal(TransportFailure.FailureKind.Offline, Failure(dns, online: false).Kind);
        Assert.True(Failure(dns, online: false).Retryable);
        Assert.Equal(TransportFailure.FailureKind.TlsOrHost, Failure(dns, online: true).Kind);
        Assert.False(Failure(dns, online: true).Retryable);

        var tls = new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established.");
        Assert.Equal(TransportFailure.FailureKind.TlsOrHost, Failure(tls, online: false).Kind);

        var reset = new HttpRequestException("An error occurred while sending the request.",
            new IOException("Unable to read data", new SocketException((int)SocketError.ConnectionReset)));
        Assert.Equal(TransportFailure.FailureKind.Offline, Failure(reset, online: true).Kind);

        var odd = Failure(new HttpRequestException("Proxy said token=abc123 is bad"), online: true);
        Assert.Equal(TransportFailure.FailureKind.Unknown, odd.Kind);
        Assert.True(odd.Retryable);
        Assert.DoesNotContain("abc123", odd.Message);

        var plain = Failure(new InvalidOperationException("Broken"), online: true);
        Assert.Equal(TransportFailure.FailureKind.Unknown, plain.Kind);
        Assert.False(plain.Retryable);
    }

    [Fact]
    public void SanitizerDropsControlCharactersAndTruncates()
    {
        Assert.Equal("a b", ProviderLimitSanitizer.Sanitize("a\u0000​\r\n\tb"));
        string clipped = ProviderLimitSanitizer.Sanitize(new string('x', 300));
        Assert.Equal(221, clipped.Length);
        Assert.EndsWith("…", clipped);
        Assert.Equal("[redacted-credential] and [redacted-key]",
            ProviderLimitSanitizer.Sanitize("x-api-key: abc and AIzaSyA1234567890abcdefghij"));
    }

    [Fact]
    public void IngestPausesOnReportedUsageAndNeverOnFailedRequests()
    {
        var tracker = new UsageAllowanceTracker();
        int changes = 0;
        tracker.Changed += () => changes++;
        ProviderLimitMetadata Usage(int status, long remaining, string? code = null) => new(Profile.Chat, status, null,
            100, remaining, null, null, null, null, code, "", ProviderMetadataProvenance.ProviderHeaders);

        Assert.Null(tracker.Ingest(Usage(200, 75), "Draft", true));
        Assert.Equal("Request limit at 20%.", tracker.ActiveNotice?.Message);
        tracker.ClearNotice();
        Assert.Null(tracker.ActiveNotice);

        var paused = tracker.Ingest(Usage(200, 45), "Draft", true);
        Assert.Equal(ProviderLimitState.StateKind.ThresholdPaused, paused?.Kind);
        Assert.Equal("Request limit reached 55%. Work and listening paused. Press Continue or Enter to resume with your draft, or Ctrl+D for voice.",
            tracker.ActivePause?.Message);
        Assert.Null(tracker.Ingest(Usage(200, 44), "Draft", false));
        Assert.NotNull(tracker.ActivePause);
        Assert.Equal(new UsageRecoveryOutcome.Resumed("Draft", true), tracker.Recover(UsageRecoveryAction.ResumeVoice));
        Assert.Equal(new UsageRecoveryOutcome.NotPaused(), tracker.Recover(UsageRecoveryAction.ContinueWork));

        var exhausted = tracker.Ingest(Usage(429, 0, "insufficient_quota"), "Draft", false);
        Assert.Equal(ProviderLimitState.StateKind.QuotaExhausted, exhausted?.Kind);
        Assert.True(tracker.SessionEndedOutOfUsage);
        Assert.Equal("Out of usage for Request limit. Retry after reset or add credits.", exhausted?.Message);
        Assert.True(changes >= 6);
    }

    [Fact]
    public void ReviewAndLimitValuesSurviveJson()
    {
        var request = new ReviewRequest(
            Category: ConsequenceCategory.HistoryDisclosure,
            Title: "Include private task history?",
            Summary: "1 private item(s) withheld",
            ActionLabel: "Expose private task history",
            DataBoundary: DataBoundaryNotice.ActionableReview(provider: Profile.Gemini),
            Options: new ReviewOption[]
            {
                new ReviewOption.ApproveOnce(), new ReviewOption.UseNarrowerScope("Show non-private history only"),
                new ReviewOption.Dismiss()
            },
            TargetFingerprint: new TargetFingerprint(7, "notepad", 99, "Save", new CGRect(1, 2, 3, 4)));
        string text = Json.Encode(request);
        Assert.Contains("\"category\":\"historyDisclosure\"", text);
        Assert.Equal(request, Json.Decode<ReviewRequest>(text));

        var ticket = new ApprovalTicket(request.Id, request.Category, ApprovalSource.ExplicitSpeech, request.TargetFingerprint,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(30));
        Assert.Equal(ticket, Json.Decode<ApprovalTicket>(Json.Encode(ticket)));

        var snapshot = new AllowanceSnapshot(AllowanceBucket.Weekly, 140, CreditState.UsingCredits);
        Assert.Equal(100, snapshot.UsagePercent);
        Assert.Contains("\"bucket\":\"Weekly allowance\"", Json.Encode(snapshot));
        Assert.Equal(snapshot, Json.Decode<AllowanceSnapshot>(Json.Encode(snapshot)));

        var metadata = ProviderLimitParser.ExtractMetadata(429, new Dictionary<string, string> { ["x-ratelimit-limit"] = "10" },
            Array.Empty<byte>(), Profile.Chat);
        Assert.Equal(metadata, Json.Decode<ProviderLimitMetadata>(Json.Encode(metadata)));
    }

    [Fact]
    public void ApprovalsExpireAndUnknownTicketsAreRefused()
    {
        var gate = new ReviewGate(ticketLifetime: 30);
        var now = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var request = new ReviewRequest(ConsequenceCategory.FinancialTransaction, "Review purchase or payment", "App: Shop",
            "Click “Buy now” in Shop", DataBoundaryNotice.ActionableReview());
        var wait = gate.RequestApproval(request);
        Assert.False(gate.Resolve(Guid.NewGuid(), new ReviewResolutionInput.Deny()));
        Assert.False(gate.Resolve(request.Id, new ReviewResolutionInput.SelectNarrowerOption("Anything")));
        Assert.True(gate.Resolve(request.Id, new ReviewResolutionInput.SpokenUtterance("Approve once."), now));
        Assert.True(wait.IsCompleted || wait.Wait(5000));
        var ticket = Assert.IsType<ApprovalResolution.Approved>(wait.Result).Ticket;
        Assert.Equal(ApprovalSource.ExplicitSpeech, ticket.Source);

        var forged = ticket with { RequestID = Guid.NewGuid() };
        Assert.Contains("not valid", Assert.Throws<UserIssue>(() => gate.Consume(forged, null, now)).Message);
        Assert.Contains("expired", Assert.Throws<UserIssue>(() => gate.Consume(ticket, null, now.AddSeconds(31))).Message);
        Assert.Contains("already spent", Assert.Throws<UserIssue>(() => gate.Consume(ticket, null, now)).Message);
    }

    [Fact]
    public void ANewReviewCancelsTheOpenOneAndWorkersCancelOnlyTheirOwn()
    {
        var gate = new ReviewGate();
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        ReviewRequest Request() => new(ConsequenceCategory.StandardInput, "Approve action once", "Click at the pointer",
            "Click at the pointer", DataBoundaryNotice.ActionableReview(), RequiresExplicitAffirmation: false);
        var one = gate.RequestApproval(Request(), first);
        var two = gate.RequestApproval(Request(), second);
        Assert.True(one.Wait(5000));
        Assert.Equal(new ApprovalResolution.Cancelled(), one.Result);
        gate.CancelPending(first);
        Assert.False(two.IsCompleted);
        Assert.True(gate.Resolve(gate.ActiveRequest!.Id, new ReviewResolutionInput.SpokenUtterance("okay")));
        Assert.True(two.Wait(5000));
        Assert.IsType<ApprovalResolution.Approved>(two.Result);

        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        var three = gate.RequestApproval(Request(), first, stopped.Token);
        Assert.Equal(new ApprovalResolution.Cancelled(), three.Result);
        Assert.Null(gate.ActiveRequest);
    }

    [Fact]
    public void PolicyClassifiesLabelsKeysAndDraftOnlyPrompts()
    {
        Assert.Equal(ConsequenceCategory.FinancialTransaction, ReviewPolicy.ClassifyControlLabel("Buy now"));
        Assert.Equal(ConsequenceCategory.PermanentDeletion, ReviewPolicy.ClassifyControlLabel("Empty Recycle Bin"));
        Assert.Equal(ConsequenceCategory.PermanentDeletion,
            ReviewPolicy.ClassifyControlLabel("Delete", prompt: "Delete these files forever"));
        Assert.Equal(ConsequenceCategory.StandardInput, ReviewPolicy.ClassifyControlLabel("Delete"));
        Assert.Equal(ConsequenceCategory.StandardInput, ReviewPolicy.ClassifyControlLabel("Postpone"));
        Assert.Equal(ConsequenceCategory.SettingOrPermissionChange,
            ReviewPolicy.ClassifyControlLabel("Allow", appName: "Microsoft Edge"));
        Assert.Equal(ConsequenceCategory.StandardInput, ReviewPolicy.ClassifyControlLabel("Allow", appName: "Notepad"));

        Assert.True(ReviewPolicy.IsDraftOnlyPrompt("Write it but stop before sending"));
        Assert.True(ReviewPolicy.IsDraftOnlyPrompt("Draft-only please"));
        Assert.False(ReviewPolicy.IsDraftOnlyPrompt("Send the draft now"));

        // Enter in a compose window is a send when the request said to keep a draft.
        var compose = new ReviewContext(Prompt: "Write a reply and keep it as a draft", Provider: Profile.Chat,
            AppName: "Outlook", WindowTitle: "New message", AutomaticActionsEnabled: true);
        Assert.IsType<ReviewDecision.Block>(ReviewPolicy.Evaluate(new Step("key", Text: "return"), compose));
        Assert.Equal(new ReviewDecision.Allow(null), ReviewPolicy.Evaluate(new Step("key", Text: "tab"), compose));
        Assert.Equal(new ReviewDecision.Allow(null), ReviewPolicy.Evaluate(new Step("type", Text: "Hello"), compose));

        // Ordinary input asks once unless actions run automatically.
        var manual = new ReviewContext(Prompt: "Scroll down", Provider: Profile.Chat, AppName: "Notepad");
        var asked = Assert.IsType<ReviewDecision.RequireReview>(
            ReviewPolicy.Evaluate(new Step("scroll", X: .5, Y: .5, Pixels: -300), manual)).Request;
        Assert.Equal("Approve action once", asked.Title);
        Assert.Equal("Scroll -300 (wheel delta, 120 per notch)", asked.ActionLabel);
        Assert.Equal("App: Notepad", asked.Summary);
        Assert.False(asked.RequiresExplicitAffirmation);
        Assert.Null(asked.ShortcutHint);

        // A purchase always asks, and plain "yes" is not enough for it.
        var buy = Assert.IsType<ReviewDecision.RequireReview>(ReviewPolicy.Evaluate(new Step("click", X: .5, Y: .5),
            "Place order", manual with { AutomaticActionsEnabled = true })).Request;
        Assert.Equal("Review purchase or payment", buy.Title);
        Assert.Equal("Click “Place order” in Notepad", buy.ActionLabel);
        Assert.IsType<SpokenReviewInterpretation.AmbiguousAssent>(ReviewPolicy.EvaluateSpokenResponse("Yes", buy));
        Assert.IsType<SpokenReviewInterpretation.ExplicitApprove>(ReviewPolicy.EvaluateSpokenResponse("Yes", asked));
        Assert.IsType<SpokenReviewInterpretation.ExplicitCancel>(ReviewPolicy.EvaluateSpokenResponse("Stop that.", buy));
        Assert.IsType<SpokenReviewInterpretation.ExplicitDeny>(ReviewPolicy.EvaluateSpokenResponse("No thanks", buy));
        Assert.IsType<SpokenReviewInterpretation.Unrelated>(ReviewPolicy.EvaluateSpokenResponse("What time is it", buy));
    }

    [Fact]
    public void FingerprintsCompareOnlyWhatBothSidesKnow()
    {
        var full = new TargetFingerprint(5, "notepad", 10, "Save", new CGRect(0, 0, 10, 10));
        Assert.True(full.Matches(new TargetFingerprint(5)));
        Assert.True(full.Matches(full with { ControlName = "SAVE" }));
        Assert.False(full.Matches(full with { Pid = 6 }));
        Assert.False(full.Matches(full with { AppBundle = "wordpad" }));
        Assert.False(full.Matches(full with { WindowID = 11 }));
        Assert.False(full.Matches(full with { ControlName = "Save as" }));
        Assert.False(full.Matches(full with { ControlFrame = new CGRect(0, 0, 10, 11) }));
    }

    [Fact]
    public void LocalToolsRunWithAPassingShieldAndUnknownToolsAsk()
    {
        var offline = new ReviewContext(Prompt: "Show my files");
        var shield = Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.EvaluateCommand(new Step("reveal"), offline)).Notice;
        Assert.Equal("Offline mode: no screen or audio data is sent to an external provider.", shield?.LocalRetentionNote);
        Assert.Equal(new ReviewDecision.Allow(null), ReviewPolicy.EvaluateCommand(new Step("answer", Text: "Hi"), offline));
        // A summary writes a note like a document, and an action the policy does not know is never run unseen.
        Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.EvaluateCommand(new Step("summary"), offline));
        var unknown = Assert.IsType<ReviewDecision.RequireReview>(ReviewPolicy.EvaluateCommand(new Step("delete-everything"), offline)).Request;
        Assert.Equal("Asks every time: Doom's Magic doesn't know this action.", unknown.Scope);
        Assert.True(unknown.RequiresExplicitAffirmation);

        // Charts, notes and calculations only change Doom's Magic's own windows and folders, whichever model planned them.
        var cloud = new ReviewContext(Prompt: "Work it out", Provider: Profile.Anthropic);
        var summary = Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.EvaluateCommand(new Step("summary"), cloud)).Notice;
        Assert.Contains("requests sent to Anthropic follow", summary?.LocalRetentionNote);
        Assert.Equal(new ReviewDecision.Allow(null), ReviewPolicy.EvaluateCommand(new Step("calculate", Text: "4+5"), cloud));
        Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.EvaluateCommand(new Step("donut", Title: "Sales"), cloud));
        Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.EvaluateCommand(new Step("pie", Title: "Sales"), cloud));
    }
}
