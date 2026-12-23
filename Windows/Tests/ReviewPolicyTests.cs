using System.Net;
using System.Net.Sockets;

namespace DoomsMagic;

public class ReviewPolicyTests
{
    // Consequential action and review

    [Fact]
    public void TestConsequentialOutboundSendAlwaysRequiresReviewEvenWithAutomaticEnabled()
    {
        var fingerprint = new TargetFingerprint(
            Pid: 4242,
            AppBundle: "olk.exe",
            WindowID: 101,
            ControlName: "Send",
            ControlFrame: new CGRect(100, 200, 80, 32));
        var context = new ReviewContext(
            Prompt: "Press Send",
            Provider: Profile.Chat,
            AppName: "Mail",
            BundleIdentifier: "olk.exe",
            WindowTitle: "Compose - Skydive",
            Recipient: "andrew@example.com",
            ProposedChange: "Send email “Skydive”",
            TargetFingerprint: fingerprint,
            AutomaticActionsEnabled: true);
        var step = new Step("click", X: 0.4, Y: 0.5, Message: "Send");
        var decision = ReviewPolicy.Evaluate(step, "Send", context);

        var request = Assert.IsType<ReviewDecision.RequireReview>(decision).Request;
        Assert.Equal(ConsequenceCategory.OutboundSend, request.Category);
        Assert.Equal("andrew@example.com", request.Recipient);
        Assert.Contains("andrew@example.com", request.Summary);
        Assert.True(request.RequiresExplicitAffirmation);
        Assert.Equal(new ReviewOption[] { new ReviewOption.ApproveOnce(), new ReviewOption.Dismiss() }, request.Options);
        Assert.Equal(fingerprint, request.TargetFingerprint);
        Assert.NotNull(request.ShortcutHint);
        Assert.True(request.DataBoundary.HasActionableChoice);
        Assert.False(request.DataBoundary.IsTransientBanner);
        Assert.False(request.DataBoundary.EstablishesConsent);
        Assert.False(request.DataBoundary.EstablishesDataRetention);
    }

    [Fact]
    public void TestDraftOnlyConstraintBlocksOutboundSendAndNamedClick()
    {
        var context = new ReviewContext(
            Prompt: "Draft a reply to Leah but don't post the tweet or send it",
            Provider: Profile.Chat,
            AppName: "Google Chrome",
            Recipient: "Leah",
            AutomaticActionsEnabled: true);
        Assert.True(context.DraftOnly);

        // "Click Send in Mail" as a named request: the label Send in the app Mail.
        var decision = ReviewPolicy.Evaluate("Send", "Mail", "Send", context);

        var block = Assert.IsType<ReviewDecision.Block>(decision);
        Assert.Equal(BlockReason.DraftOnlyLimit, block.Reason);
        Assert.Contains("draft-only", block.Message);
        Assert.Equal("Keep composer open as a draft", block.NarrowerOption);
        Assert.False(block.Notice.HasActionableChoice);
        Assert.False(block.Notice.EstablishesConsent);
    }

    [Fact]
    public void TestMissingConsentIsDistinguishedFromReviewPending()
    {
        var noAccessibility = new ReviewContext(
            Prompt: "Click 7 in Calculator",
            Provider: Profile.Chat,
            AppName: "Calculator",
            HasAccessibility: false,
            AllowActionsSetting: true);
        var click = new Step("click", X: 0.2, Y: 0.3);
        var d1 = ReviewPolicy.Evaluate(click, "7", noAccessibility);
        Assert.Equal(ConsentRequirement.Accessibility, Assert.IsType<ReviewDecision.MissingConsent>(d1).Requirement);
        Assert.Equal("Enable Desktop Control in Doom's Magic → Permissions.", ((ReviewDecision.MissingConsent)d1).Message);
        Assert.Equal("Enable Screen Capture in Doom's Magic → Permissions.", ConsentRequirement.ScreenRecording.Guidance);

        var actionsOff = new ReviewContext(
            Prompt: "Click 7 in Calculator",
            Provider: Profile.Chat,
            AppName: "Calculator",
            HasAccessibility: true,
            AllowActionsSetting: false);
        var d2 = ReviewPolicy.Evaluate(click, "7", actionsOff);
        Assert.Equal(ConsentRequirement.InAppActionsDisabled, Assert.IsType<ReviewDecision.MissingConsent>(d2).Requirement);
        Assert.IsType<ExecutionOutcome.MissingConsent>(d2.Outcome);
    }

    [Fact]
    public void TestNonInputActionsAreAllowedWithoutReview()
    {
        var context = new ReviewContext(Prompt: "Point to File", Provider: Profile.Chat, HasAccessibility: false,
            AllowActionsSetting: false);
        var point = new Step("point", X: 0.1, Y: 0.2, Message: "File menu");
        Assert.Equal(new ReviewDecision.Allow(null), ReviewPolicy.Evaluate(point, context));
    }

    [Fact]
    public async Task TestOneUseApprovalBlocksReplayOnRetryAndChangedTarget()
    {
        var gate = new ReviewGate(ticketLifetime: 60);
        var originalTarget = new TargetFingerprint(Pid: 500, AppBundle: "olk.exe", WindowID: 12, ControlName: "Send");
        var request = new ReviewRequest(
            Category: ConsequenceCategory.OutboundSend,
            Title: "Review send to andrew@example.com",
            Summary: "Recipient: andrew@example.com",
            Recipient: "andrew@example.com",
            AppName: "Mail",
            ActionLabel: "Click “Send” in Mail",
            TargetFingerprint: originalTarget,
            DataBoundary: DataBoundaryNotice.ActionableReview(provider: Profile.Chat));

        var waitTask = gate.RequestApproval(request);
        Assert.Equal(request.Id, gate.ActiveRequest?.Id);

        // The pointer hovering over Approve must not approve.
        Assert.False(gate.Resolve(request.Id, new ReviewResolutionInput.PointerHover()));
        Assert.Equal(request.Id, gate.ActiveRequest?.Id);

        // Ambiguous spoken assent must not approve a consequential request.
        Assert.False(gate.Resolve(request.Id, new ReviewResolutionInput.SpokenUtterance("uh yeah maybe")));
        Assert.NotNull(gate.StatusNote);
        Assert.Equal(request.Id, gate.ActiveRequest?.Id);
        Assert.False(waitTask.IsCompleted);

        // Explicit keyboard confirmation approves once.
        Assert.True(gate.Resolve(request.Id, new ReviewResolutionInput.ExplicitApprove(ApprovalSource.KeyboardShortcut)));
        var ticket = Assert.IsType<ApprovalResolution.Approved>(await waitTask).Ticket;
        Assert.Equal(ApprovalSource.KeyboardShortcut, ticket.Source);

        // The first use succeeds with a matching target.
        gate.Consume(ticket, originalTarget);
        Assert.True(gate.IsConsumed(ticket.RequestID));

        // A retry with the same one-use ticket must fail.
        Assert.Contains("already spent", Assert.Throws<UserIssue>(() => gate.Consume(ticket, originalTarget)).Message);

        // A new approval is void when the target changes before the action runs.
        var request2 = new ReviewRequest(
            Category: ConsequenceCategory.OutboundSend,
            Title: "Review send to leah@example.com",
            Summary: "Recipient: leah@example.com",
            Recipient: "leah@example.com",
            AppName: "Mail",
            ActionLabel: "Click “Send” in Mail",
            TargetFingerprint: originalTarget,
            DataBoundary: DataBoundaryNotice.ActionableReview(provider: Profile.Chat));
        var waitTask2 = gate.RequestApproval(request2);
        Assert.True(gate.Resolve(request2.Id, new ReviewResolutionInput.ExplicitApprove(ApprovalSource.ButtonClick)));
        var ticket2 = Assert.IsType<ApprovalResolution.Approved>(await waitTask2).Ticket;

        var changedTarget = new TargetFingerprint(Pid: 500, AppBundle: "olk.exe", WindowID: 99, ControlName: "Send");
        Assert.Contains("changed after approval",
            Assert.Throws<UserIssue>(() => gate.Consume(ticket2, changedTarget)).Message);
    }

    [Fact]
    public async Task TestReviewGateDenialCancellationAndLiveTargetInvalidation()
    {
        var gate = new ReviewGate();
        var workerID = Guid.NewGuid();
        var target = new TargetFingerprint(Pid: 700, AppBundle: "chrome.exe", WindowID: 3);
        var request = new ReviewRequest(
            Category: ConsequenceCategory.SettingOrPermissionChange,
            Title: "Review setting change",
            Summary: "Change: MIDI: Block → Ask (default)",
            AppName: "Google Chrome",
            ActionLabel: "Change MIDI in Google Chrome",
            TargetFingerprint: target,
            DataBoundary: DataBoundaryNotice.ActionableReview(provider: Profile.Chat));

        // 1. Explicit denial.
        var denyTask = gate.RequestApproval(request, workerID);
        Assert.True(gate.Resolve(request.Id, new ReviewResolutionInput.SpokenUtterance("dismiss")));
        Assert.Equal(new ApprovalResolution.Denied(), await denyTask);

        // 2. Cancelling the wait resolves cleanly as cancelled.
        var requestCancel = new ReviewRequest(
            Category: ConsequenceCategory.OutboundSend,
            Title: "Review send",
            Summary: "Send message",
            ActionLabel: "Click Send",
            DataBoundary: DataBoundaryNotice.ActionableReview(provider: Profile.Chat));
        using var stop = new CancellationTokenSource();
        var cancelTask = gate.RequestApproval(requestCancel, workerID, stop.Token);
        Assert.Equal(requestCancel.Id, gate.ActiveRequest?.Id);
        stop.Cancel();
        Assert.Equal(new ApprovalResolution.Cancelled(), await cancelTask);
        Assert.Null(gate.ActiveRequest);

        // 3. A target window change during a pending review invalidates it at once.
        var requestMove = new ReviewRequest(
            Category: ConsequenceCategory.OutboundSend,
            Title: "Review send",
            Summary: "Send message",
            ActionLabel: "Click Send",
            TargetFingerprint: target,
            DataBoundary: DataBoundaryNotice.ActionableReview(provider: Profile.Chat));
        var moveTask = gate.RequestApproval(requestMove, workerID);
        var differentTarget = new TargetFingerprint(Pid: 701, AppBundle: "notepad.exe", WindowID: 8);
        Assert.True(gate.InvalidateIfTargetChanged(differentTarget));
        Assert.Contains("changed", Assert.IsType<ApprovalResolution.Invalidated>(await moveTask).Reason);
    }

    // Review, privacy and data boundaries

    [Fact]
    public void TestMacCommandExportEmitsTransientShieldThatEstablishesNeitherConsentNorRetention()
    {
        var localContext = new ReviewContext(Prompt: "Make a bar chart", Provider: Profile.Tools, AutomaticActionsEnabled: false);
        var command = new Step("bar", Title: "Visitors", Labels: new[] { "Mon", "Tue" }, Values: new[] { 10d, 20d });
        var decision = ReviewPolicy.EvaluateCommand(command, localContext);

        var shield = Assert.IsType<ReviewDecision.Allow>(decision).Notice;
        Assert.NotNull(shield);
        Assert.True(shield.IsTransientBanner);
        Assert.False(shield.HasActionableChoice);
        Assert.False(shield.EstablishesConsent);
        Assert.False(shield.EstablishesDataRetention);

        // A note goes into Doom's Magic's own folder, so a cloud provider in manual mode shows the same passing check.
        var manualCloud = new ReviewContext(Prompt: "Write a note", Provider: Profile.Chat, AutomaticActionsEnabled: false);
        var doc = new Step("document", Title: "Plan", Text: "Hello");
        var notice = Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.EvaluateCommand(doc, manualCloud)).Notice;
        Assert.True(notice?.IsTransientBanner);
        Assert.False(notice?.EstablishesConsent);

        // A tool the policy does not know needs an actionable review.
        var req = Assert.IsType<ReviewDecision.RequireReview>(ReviewPolicy.EvaluateCommand(new Step("format-disk"), manualCloud)).Request;
        Assert.True(req.DataBoundary.HasActionableChoice);
        Assert.False(req.DataBoundary.IsTransientBanner);
    }

    // Task-history privacy and setting changes

    [Fact]
    public void TestHistoryExposureWithholdsPrivateWorkAndOffersNarrowerOption()
    {
        var entries = new[]
        {
            new TaskHistoryEntry(Title: "Private client roadmap", Summary: "Drafted memo", IsPrivate: true),
            new TaskHistoryEntry(Title: "Livestream paint demo", Summary: "Drew circle", IsPrivate: false)
        };
        var context = new ReviewContext(
            Prompt: "Show my task history",
            Provider: Profile.Chat,
            IsScreenShared: true);
        var decision = ReviewPolicy.EvaluateHistoryExposure(entries, context);

        var restricted = Assert.IsType<HistoryReviewDecision.Restricted>(decision);
        Assert.Contains("Automatic review blocked the list", restricted.Message);
        Assert.Single(restricted.NarrowerEntries);
        Assert.Equal("Livestream paint demo", restricted.NarrowerEntries[0].Title);
        Assert.Contains(new ReviewOption.UseNarrowerScope(restricted.NarrowerOptionLabel), restricted.ApprovalRequest.Options);
        Assert.Contains(new ReviewOption.ApproveOnce(), restricted.ApprovalRequest.Options);
        Assert.Contains(new ReviewOption.Dismiss(), restricted.ApprovalRequest.Options);
        Assert.False(restricted.Notice.EstablishesConsent);
    }

    [Fact]
    public void TestSettingChangeReviewAndFinalSettingVerification()
    {
        var context = new ReviewContext(
            Prompt: "Change MIDI setting in Chrome",
            Provider: Profile.Chat,
            AutomaticActionsEnabled: true);
        var decision = ReviewPolicy.EvaluateSettingChange(
            appName: "Google Chrome",
            settingName: "MIDI",
            from: "Block",
            to: "Ask (default)",
            context: context);
        var request = Assert.IsType<ReviewDecision.RequireReview>(decision).Request;
        Assert.Equal(ConsequenceCategory.SettingOrPermissionChange, request.Category);
        Assert.Equal("MIDI: Block → Ask (default)", request.ProposedChange);

        Assert.Equal(
            new SettingVerificationResult.Verified("Ask (default)"),
            ReviewPolicy.VerifySettingChange(expected: "Ask (default)", observed: "Ask (default)", previous: "Block", stillPending: false));
        Assert.Equal(
            new SettingVerificationResult.Unchanged("Block"),
            ReviewPolicy.VerifySettingChange(expected: "Ask (default)", observed: "Block", previous: "Block", stillPending: false));
        Assert.Equal(
            new SettingVerificationResult.Unexpected("Ask (default)", "Allow"),
            ReviewPolicy.VerifySettingChange(expected: "Ask (default)", observed: "Allow", previous: "Block", stillPending: false));
        Assert.Equal(
            new SettingVerificationResult.StillPending("Block"),
            ReviewPolicy.VerifySettingChange(expected: "Ask (default)", observed: "Block", previous: "Block", stillPending: true));
    }

    // Provider limits, sanitization and usage allowance recovery

    [Fact]
    public void TestProviderErrorSanitizationRedactsSecretsAndEmails()
    {
        string raw = "Invalid key sk-proj-ABCDEF1234567890XYZ for user alice@example.com with Bearer secret_token_999\nhttps://admin:hunter2@api.example.com/v1";
        string clean = ProviderLimitSanitizer.Sanitize(raw);

        Assert.DoesNotContain("sk-proj-ABCDEF1234567890XYZ", clean);
        Assert.DoesNotContain("alice@example.com", clean);
        Assert.DoesNotContain("secret_token_999", clean);
        Assert.DoesNotContain("hunter2", clean);
        Assert.DoesNotContain("\n", clean);
        Assert.Contains("[redacted-key]", clean);
        Assert.Contains("[redacted-email]", clean);
        Assert.Contains("Bearer [redacted]", clean);
    }

    [Fact]
    public void TestProviderLimitParserClassifiesQuotaRateLimitAuthAndTransportFailures()
    {
        // 1. A 429 rate limit with real headers.
        using var rateResponse = new HttpResponseMessage((HttpStatusCode)429);
        rateResponse.Headers.TryAddWithoutValidation("Retry-After", "12");
        rateResponse.Headers.TryAddWithoutValidation("x-ratelimit-limit-requests", "100");
        rateResponse.Headers.TryAddWithoutValidation("x-ratelimit-remaining-requests", "40");
        rateResponse.Headers.TryAddWithoutValidation("x-ratelimit-reset-requests", "12s");
        byte[] rateBody = Encoding.UTF8.GetBytes(
            """{"error":{"code":"rate_limit_exceeded","message":"Rate limit reached for key sk-live-1234567890abcdef"}}""");
        var rateOutcome = ProviderLimitParser.Classify(rateResponse, rateBody, Profile.Chat);
        var rateState = Assert.IsType<ExecutionOutcome.ProviderQuota>(rateOutcome).State;
        Assert.Equal(ProviderLimitState.StateKind.RateLimited, rateState.Kind);
        Assert.Equal(12, rateState.RetryAfterSeconds);
        Assert.Equal(60, rateState.UsagePercent);
        Assert.DoesNotContain("sk-live-1234567890abcdef", rateState.Message);

        // 2. Insufficient quota is an exhausted quota, not a rate limit.
        using var quotaResponse = new HttpResponseMessage((HttpStatusCode)429);
        byte[] quotaBody = Encoding.UTF8.GetBytes(
            """{"error":{"code":"insufficient_quota","message":"You exceeded your current quota."}}""");
        var quotaOutcome = ProviderLimitParser.Classify(quotaResponse, quotaBody, Profile.Chat);
        var quotaState = Assert.IsType<ExecutionOutcome.ProviderQuota>(quotaOutcome).State;
        Assert.Equal(ProviderLimitState.StateKind.QuotaExhausted, quotaState.Kind);
        Assert.Equal(CreditState.Exhausted, quotaState.CreditState);
        Assert.False(quotaState.CanResumeWithContinue);

        // 3. A 401 is an authentication failure.
        using var authResponse = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var authOutcome = ProviderLimitParser.Classify(authResponse, Array.Empty<byte>(), Profile.Anthropic);
        var authFailure = Assert.IsType<ExecutionOutcome.TransportFailure>(authOutcome).Failure;
        Assert.Equal(TransportFailure.FailureKind.Authentication, authFailure.Kind);
        Assert.False(authFailure.Retryable);

        // 4. Timeouts, cancellation and a lost network are transport failures.
        var timeoutOutcome = ProviderLimitParser.Classify(
            new TaskCanceledException("The request was canceled due to the configured timeout.", new TimeoutException()),
            Profile.Gemini);
        var timeoutFailure = Assert.IsType<ExecutionOutcome.TransportFailure>(timeoutOutcome).Failure;
        Assert.Equal(TransportFailure.FailureKind.Timeout, timeoutFailure.Kind);
        Assert.True(timeoutFailure.Retryable);

        var cancelOutcome = ProviderLimitParser.Classify(new OperationCanceledException(), Profile.Chat);
        var cancelFailure = Assert.IsType<ExecutionOutcome.TransportFailure>(cancelOutcome).Failure;
        Assert.Equal(TransportFailure.FailureKind.Cancelled, cancelFailure.Kind);
    }

    [Fact]
    public void TestUsageAllowanceThresholdsPauseOncePerBucketAndRecoverDraftAndVoice()
    {
        var tracker = new UsageAllowanceTracker();

        // 10% and 40% show 20 second notices without pausing.
        Assert.Null(tracker.Record(new AllowanceSnapshot(AllowanceBucket.FiveHour, 10, CreditState.Available),
            currentDraft: "Draft memo", isListening: true));
        Assert.Equal(10, tracker.ActiveNotice?.ThresholdPercent);
        Assert.Equal(20, tracker.ActiveNotice?.FadeAfterSeconds);
        Assert.Null(tracker.ActivePause);

        Assert.Null(tracker.Record(new AllowanceSnapshot(AllowanceBucket.FiveHour, 40, CreditState.Available),
            currentDraft: "Draft memo", isListening: true));
        Assert.Equal(40, tracker.ActiveNotice?.ThresholdPercent);

        // The first report at 50% or more pauses work and listening, keeping the draft and the listening flag.
        var pauseState = tracker.Record(new AllowanceSnapshot(AllowanceBucket.FiveHour, 52, CreditState.Available),
            currentDraft: "Draft memo", isListening: true);
        Assert.Equal(ProviderLimitState.StateKind.ThresholdPaused, pauseState?.Kind);
        Assert.Equal("Draft memo", tracker.ActivePause?.PreservedDraft);
        Assert.Equal(true, tracker.ActivePause?.WasListening);

        // Continue or Enter resumes with the draft and leaves the microphone off.
        Assert.Equal(new UsageRecoveryOutcome.Resumed("Draft memo", false), tracker.Recover(UsageRecoveryAction.ContinueWork));
        Assert.Null(tracker.ActivePause);

        // Later 60% and 80% reports show notices and do not pause the same bucket again.
        Assert.Null(tracker.Record(new AllowanceSnapshot(AllowanceBucket.FiveHour, 60, CreditState.Available),
            currentDraft: "Draft memo", isListening: false));
        Assert.Equal(60, tracker.ActiveNotice?.ThresholdPercent);
        Assert.Null(tracker.ActivePause);

        // 100% with credits warns about using credits without ending the session.
        var creditsState = tracker.Record(new AllowanceSnapshot(AllowanceBucket.FiveHour, 100, CreditState.Available),
            currentDraft: "Draft memo", isListening: false);
        Assert.Equal(ProviderLimitState.StateKind.UsingCreditsWarning, creditsState?.Kind);
        Assert.Equal(CreditState.UsingCredits, creditsState?.CreditState);
        Assert.False(tracker.SessionEndedOutOfUsage);

        // The weekly bucket is independent: it pauses once at 50% or more and recovers by voice.
        var weeklyPause = tracker.Record(new AllowanceSnapshot(AllowanceBucket.Weekly, 55, CreditState.None),
            currentDraft: "Weekly report", isListening: true);
        Assert.Equal(ProviderLimitState.StateKind.ThresholdPaused, weeklyPause?.Kind);
        Assert.Equal(new UsageRecoveryOutcome.Resumed("Weekly report", true), tracker.Recover(UsageRecoveryAction.ResumeVoice));

        // Weekly at 100% with no credits ends the session out of usage without asking.
        var outState = tracker.Record(new AllowanceSnapshot(AllowanceBucket.Weekly, 100, CreditState.None),
            currentDraft: "Weekly report", isListening: false);
        Assert.Equal(ProviderLimitState.StateKind.QuotaExhausted, outState?.Kind);
        Assert.True(tracker.SessionEndedOutOfUsage);
        Assert.IsType<UsageRecoveryOutcome.BlockedOutOfUsage>(tracker.Recover(UsageRecoveryAction.ContinueWork));

        // A reset clears the pause and the out-of-usage state without a restart.
        tracker.RecordReset(AllowanceBucket.Weekly);
        Assert.False(tracker.SessionEndedOutOfUsage);
        Assert.Equal(0, tracker.Snapshots[AllowanceBucket.Weekly].UsagePercent);
    }

    [Fact]
    public void TestUsageAllowanceJumpStraightTo100WithCreditsStillPromptsOnce()
    {
        var tracker = new UsageAllowanceTracker();
        var state = tracker.Record(new AllowanceSnapshot(AllowanceBucket.FiveHour, 100, CreditState.Available),
            currentDraft: "Hello", isListening: true);
        Assert.Equal(ProviderLimitState.StateKind.ThresholdPaused, state?.Kind);
        Assert.Equal(CreditState.UsingCredits, state?.CreditState);
        Assert.NotNull(tracker.ActivePause);
    }

    [Fact]
    public void AutomaticModeStillReviewsCommandsSendChordsAndPermanentDeletes()
    {
        ReviewContext In(string app, string? windowClass = null) =>
            new(Prompt: "Tidy up", Provider: Profile.Anthropic, AppName: app, AutomaticActionsEnabled: true, WindowClass: windowClass);
        ReviewRequest Asks(Step step, ReviewContext context) =>
            Assert.IsType<ReviewDecision.RequireReview>(ReviewPolicy.Evaluate(step, context)).Request;

        Assert.Equal("Run a command in WindowsTerminal", Asks(new Step("type", Text: "rm -rf ~"), In("WindowsTerminal")).ActionLabel);
        Asks(new Step("key", Text: "return"), In("powershell"));
        Asks(new Step("key", Text: "return"), In("Windows Terminal"));
        Asks(new Step("type", Text: "dir"), In("Console", "ConsoleWindowClass"));
        Asks(new Step("type", Text: "del *\n"), In("cmd.exe"));
        var send = Asks(new Step("key", Text: "ctrl+enter"), In("OUTLOOK"));
        Assert.Equal((ConsequenceCategory.OutboundSend, "Send with Ctrl+Enter"), (send.Category, send.ActionLabel));
        var erase = Asks(new Step("key", Text: "shift+delete"), In("explorer"));
        Assert.Equal((ConsequenceCategory.PermanentDeletion, "Delete with Shift+Delete"), (erase.Category, erase.ActionLabel));
        Asks(new Step("key", Text: "alt+backspace"), In("notepad"));

        // A draft-only limit still blocks a send chord outright.
        Assert.IsType<ReviewDecision.Block>(ReviewPolicy.Evaluate(new Step("key", Text: "ctrl+return"),
            In("OUTLOOK") with { DraftOnly = true }));
        // A line break where Enter would send asks too.
        Asks(new Step("type", Text: "See you\nthen"), In("Slack") with { Prompt = "Reply to Ana in Slack and send it" });

        // Ordinary input still runs automatically.
        Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.Evaluate(new Step("type", Text: "Shopping list"), In("notepad")));
        Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.Evaluate(new Step("key", Text: "return"), In("notepad")));
        Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.Evaluate(new Step("key", Text: "shift+return"), In("notepad")));
        Assert.IsType<ReviewDecision.Allow>(ReviewPolicy.Evaluate(new Step("type", Text: "line one\nline two"), In("notepad")));
    }
}
