namespace DoomsMagic;

public class AudioVisualTriggersTests
{
    static AudioClassificationFrame Frame(double timestamp, string identifier, double confidence) =>
        new(timestamp, identifier, confidence);

    static AudioClassificationFrame OverMusic(double timestamp, double music) =>
        new(timestamp, "finger_snapping", 0.995)
        {
            CompetingIdentifier = "music",
            CompetingConfidence = music,
            MusicConfidence = music
        };

    // SoundMonitor & AudioEventGate

    [Fact]
    public void TestLegacySoundMonitorPreservesAPIAndSuppression()
    {
        var monitor = new SoundMonitor();
        var received = new List<SoundCue>();
        int failures = 0;

        monitor.Start(onCue: received.Add, onFailure: () => failures += 1);
        Assert.True(monitor.IsMonitoring);

        monitor.FeedClassification(Frame(1.0, "finger_snapping", 0.995));
        monitor.FeedClassification(Frame(1.1, "finger_snapping", 0.996));
        // Overlapping third window must not double-fire.
        monitor.FeedClassification(Frame(1.2, "finger_snapping", 0.999));
        Assert.Equal(new[] { SoundCue.Snap }, received);

        // Suppressing during TTS or playback blocks triggers.
        monitor.SetSuppressed(true, reason: "Doom's Magic speaking");
        Assert.True(monitor.IsSuppressed);
        monitor.FeedClassification(Frame(2.5, "clapping", 0.96));
        monitor.FeedClassification(Frame(2.6, "clapping", 0.97));
        Assert.Equal(new[] { SoundCue.Snap }, received);

        // Unsuppressing allows subsequent cues after cooldown.
        monitor.SetSuppressed(false);
        monitor.FeedClassification(Frame(3.5, "clapping", 0.95));
        monitor.FeedClassification(Frame(3.6, "clapping", 0.96));
        Assert.Equal(new[] { SoundCue.Snap, SoundCue.Clap }, received);

        // Simulated analyzer failure stops monitoring and allows clean retry.
        monitor.SimulateFailure();
        Assert.Equal(1, failures);
        Assert.False(monitor.IsMonitoring);

        monitor.Start(onCue: received.Add, onFailure: () => failures += 1);
        Assert.True(monitor.IsMonitoring);
        monitor.FeedClassification(Frame(5.0, "finger_snapping", 0.995));
        monitor.FeedClassification(Frame(5.1, "finger_snapping", 0.995));
        Assert.Equal(new[] { SoundCue.Snap, SoundCue.Clap, SoundCue.Snap }, received);
        monitor.Stop();
    }

    [Fact]
    public void TestGeneralizedNonverbalCuesUncertaintyAndRepeatedSignals()
    {
        var monitor = new SoundMonitor();
        var events = new List<AudioTriggerEvent>();
        var watched = new HashSet<AudioCueKind>
        {
            new AudioCueKind.Snap(), new AudioCueKind.Clap(), new AudioCueKind.Cough(),
            new AudioCueKind.Whistle(), new AudioCueKind.Custom("knock")
        };

        monitor.Start(
            watching: watched,
            sourcePath: new AudioSourcePath.RecordedFile("controlled-cues.wav"),
            config: AudioEventGate.Config.Default,
            onEvent: events.Add,
            onFailure: () => Assert.Fail("Unexpected failure"));

        // Isolated cough / throat clearing fires once across three overlapping windows.
        monitor.FeedClassification(Frame(0.5, "cough", 0.92));
        monitor.FeedClassification(Frame(0.6, "cough", 0.94));
        monitor.FeedClassification(Frame(0.7, "cough", 0.95));
        Assert.Single(events);
        Assert.Equal(new AudioCueKind.Cough(), events[0].Cue);
        Assert.Equal(SignalCertainty.High, events[0].Certainty);

        // Background music exceeding suppression threshold does not false-positive under default config.
        monitor.FeedClassification(OverMusic(2.0, 0.60));
        monitor.FeedClassification(OverMusic(2.1, 0.60));
        Assert.Single(events);

        // Repeated cough after cooldown fires as a distinct event with a new UUID.
        monitor.FeedClassification(Frame(3.0, "cough", 0.72));
        monitor.FeedClassification(Frame(3.1, "cough", 0.74));
        Assert.Equal(2, events.Count);
        Assert.NotEqual(events[0].Id, events[1].Id);
        Assert.Equal(SignalCertainty.Moderate, events[1].Certainty);
        Assert.NotNull(events[1].UncertaintyNote);

        // Custom identifier ("knock") is supported without modifying Rule.cs.
        monitor.FeedClassification(Frame(4.5, "knock", 0.92));
        monitor.FeedClassification(Frame(4.6, "knock", 0.93));
        Assert.Equal(3, events.Count);
        Assert.Equal(new AudioCueKind.Custom("knock"), events[2].Cue);
        monitor.Stop();
    }

    [Fact]
    public void TestUncertainEventsLabeledWhenExplicitlyEnabled()
    {
        var config = AudioEventGate.Config.Default with { AllowUncertainEvents = true };
        var gate = new AudioEventGate(config);
        var watched = new HashSet<AudioCueKind> { new AudioCueKind.Snap() };

        var first = gate.Accept(OverMusic(1.0, 0.55), watching: watched);
        Assert.Null(first);

        var second = gate.Accept(OverMusic(1.1, 0.55), watching: watched);
        Assert.Equal(SignalCertainty.Uncertain, second?.Certainty);
        Assert.True(second?.UncertaintyNote?.Contains("music") == true);
        Assert.True(second?.SpokenSummary.Contains("uncertain") == true);
    }

    [Fact]
    public async Task TestControlledMediaWavSilenceCancellationAndMissingFile()
    {
        // 1. Controlled silence WAV file produces zero false positives through the real detector.
        Directory.CreateDirectory(AppPaths.Data);
        string url = Path.Combine(AppPaths.Data, $"doomsmagic-silence-{Guid.NewGuid()}.wav");
        try
        {
            double rate = 16000.0;
            File.WriteAllBytes(url, SoundFixture.Wave(SoundFixture.Silence(1.5, rate), (int)rate));

            var events = await SoundMonitor.ClassifyFile(
                url, new AudioCueKind[] { new AudioCueKind.Snap(), new AudioCueKind.Clap(), new AudioCueKind.Cough() });
            Assert.Empty(events);
        }
        finally { File.Delete(url); }

        // 2. Missing file throws UserIssue.
        string missing = Path.Combine(AppPaths.Data, $"nonexistent-{Guid.NewGuid()}.wav");
        var issue = await Assert.ThrowsAsync<UserIssue>(() =>
            SoundMonitor.ClassifyFile(missing, new[] { new AudioCueKind.Snap() }));
        Assert.Contains("not found", issue.Message);

        // 3. Cancelled task stops before analyzing.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SoundMonitor.ClassifySamples(new float[16000], 16000, new[] { new AudioCueKind.Snap() }, token: cancelled.Token));

        // 4. Denied/unavailable access statuses surface actionable messages.
        Assert.Null(AudioAccessStatus.Authorized.IssueMessage);
        Assert.Equal("Microphone access is denied. Enable Microphone in Doom's Magic → Permissions.", AudioAccessStatus.Denied.IssueMessage);
        Assert.NotNull(AudioAccessStatus.Restricted.IssueMessage);
        Assert.NotNull(AudioAccessStatus.NoDevice.IssueMessage);

        // 5. The monitor gives the Permissions panel's answer; a policy for every app restricts it.
        Assert.Same(AudioAccessStatus.Restricted, AudioAccessStatus.From(PermissionGrant.Restricted));
        Assert.Same(AudioAccessStatus.Denied, AudioAccessStatus.From(PermissionGrant.Denied));
        Assert.Same(AudioAccessStatus.Authorized, AudioAccessStatus.From(PermissionGrant.Granted));
        Assert.Same(AudioAccessStatus.NoDevice, AudioAccessStatus.From(PermissionGrant.NeedsSettings));
        Assert.Same(AudioAccessStatus.Restricted, AudioAccessStatus.From(PermissionGrant.Granted, policyDenies: true));
        Assert.Same(AudioAccessStatus.Restricted, AudioAccessStatus.From(LivePermissionClient.MapConsent("Deny", null, null, true)));
    }

    // Audio, visual and deictic signals

    [Fact]
    public void TestDeicticGroundingOutOfFrameAndNonBiometricLabels()
    {
        var grounding = new SceneGrounding();
        var preview = new VisibleSource("Photo Booth", VisibleSourceKind.CameraPreview, new CGRect(100, 100, 640, 480))
        {
            WindowTitle = "Notebook Recipe Preview",
            OutOfFramePortions = new[] { "bottom two ingredient lines cropped" },
            UsesHostCameraIndicator = true
        };
        Assert.Contains("does not identify the full observation path", preview.ObservationPathNote);

        var snapshot = new SceneSnapshot(26.5, new[] { preview })
        {
            PointerLocation = new CGPoint(300, 250),
            ActiveSourceID = preview.Id
        };
        var grounded = grounding.Resolve("Can you read this recipe?", snapshot);
        Assert.NotNull(grounded);
        Assert.Equal(preview.Id, grounded.ResolvedSource?.Id);
        Assert.Equal(new[] { "bottom two ingredient lines cropped" }, grounded.OutOfFramePortions);
        Assert.Equal(SignalCertainty.Moderate, grounded.Certainty);
        Assert.True(grounded.UncertaintyNote?.Contains("portions outside frame") == true);

        // User-supplied labels with verbal correction and clearing; never verified identity.
        grounding.SetLabel("Luke", SpatialSlot.Right, new CGRect(420, 100, 320, 480));
        grounding.SetLabel("Rian", SpatialSlot.Left, new CGRect(100, 100, 320, 480));
        Assert.True(grounding.CorrectLabel(from: "Rian", to: "Ryan"));

        var snapAudio = new AudioTriggerEvent(new AudioCueKind.Snap(), 0.995, SignalCertainty.High, 26.2);
        var personSnapshot = new SceneSnapshot(26.8, new[] { preview })
        {
            PointerLocation = new CGPoint(500, 240),
            RecentAudioEvent = snapAudio,
            ActiveSourceID = preview.Id
        };
        var personRef = grounding.Resolve("Label that person on the right", personSnapshot);
        Assert.NotNull(personRef);
        Assert.Equal("Luke", personRef.ResolvedLabel?.Name);
        Assert.Equal(false, personRef.ResolvedLabel?.Provenance.IsVerifiedIdentity);
        Assert.Equal(snapAudio.Id, personRef.PairedAudioEvent?.Id);
        Assert.True(personRef.IdentityNote?.Contains("not biometric") == true);

        grounding.ClearLabels();
        Assert.Empty(grounding.Labels);
    }

    // Finger snap mapped to Send

    [Fact]
    public void TestSnapMappedToSendRequiresReviewOneShotAndTargetCheck()
    {
        var engine = new EventTriggerEngine();
        var mailTarget = new TriggerTargetContext(AppName: "Mail", WindowTitle: "Re: Demo Draft");
        var sendTrigger = new SignalTrigger(new EventCondition.Audio(new AudioCueKind.Snap(), SignalCertainty.Moderate), "Hit send")
        {
            Cooldown = 0.8,
            ExpectedTarget = mailTarget
        };
        engine.Register(sendTrigger);

        var snap1 = new AudioTriggerEvent(new AudioCueKind.Snap(), 0.995, SignalCertainty.High, 90.945);

        // Wrong active app/target refuses to fire.
        var wrongTarget = new TriggerTargetContext(AppName: "Notes", WindowTitle: "Scratch");
        var refused = engine.Evaluate(new TriggerSignal.Audio(snap1), activeTarget: wrongTarget, now: 91.0);
        if (refused is TriggerDispatchDecision.Rejected refusedDecision)
            Assert.Equal(new TriggerRejectionReason.TargetChanged(mailTarget, wrongTarget), refusedDecision.Reason);
        else
            Assert.Fail("Expected targetChanged rejection");

        // Correct Mail draft target matches, but stops before commitment (requiresReview == true).
        var snap2 = new AudioTriggerEvent(new AudioCueKind.Snap(), 0.996, SignalCertainty.High, 92.0);
        var decision = engine.Evaluate(new TriggerSignal.Audio(snap2), activeTarget: mailTarget, now: 92.1);
        if (decision is TriggerDispatchDecision.Fire fired)
        {
            Assert.Equal(sendTrigger.Id, fired.Trigger.Id);
            Assert.True(fired.RequiresReview);
            Assert.Equal(92.0, fired.Trace.TransientTimestamp);
            Assert.Equal(92.1, fired.Trace.MarkerTimestamp);
            Assert.Null(fired.Trace.DispatchedTimestamp);
            Assert.False(fired.Trace.SentFeedbackObserved);
        }
        else
        {
            Assert.Fail("Expected fire decision awaiting review");
        }

        // Duplicate delivery of the exact same event ID is rejected (one authorized event fires once).
        var duplicate = engine.Evaluate(new TriggerSignal.Audio(snap2), activeTarget: mailTarget, now: 92.2);
        if (duplicate is TriggerDispatchDecision.Rejected duplicateDecision)
            Assert.Equal(new TriggerRejectionReason.DuplicateEvent(snap2.Id), duplicateDecision.Reason);
        else
            Assert.Fail("Expected duplicateEvent rejection");

        // Approval succeeds once when target still matches; second approval is rejected.
        var approved = engine.ApprovePending(signalID: snap2.Id, activeTarget: mailTarget, time: 92.5);
        if (approved is TriggerDispatchDecision.Fire approvedDecision)
        {
            Assert.False(approvedDecision.RequiresReview);
            Assert.Equal(true, approvedDecision.Trace.ReviewApproved);
            Assert.Equal(92.5, approvedDecision.Trace.DispatchedTimestamp);
        }
        else
        {
            Assert.Fail("Expected single approved execution");
        }
        engine.RecordOutcome(signalID: snap2.Id, outcome: "draft exited (controlled fixture)", sentFeedbackObserved: false);

        var secondApproval = engine.ApprovePending(signalID: snap2.Id, activeTarget: mailTarget, time: 92.6);
        if (secondApproval is TriggerDispatchDecision.Rejected secondDecision)
            Assert.Equal(new TriggerRejectionReason.DuplicateEvent(snap2.Id), secondDecision.Reason);
        else
            Assert.Fail("Expected second approval to be rejected");

        // Harmless visible action dispatches without consequential review.
        var harmlessEngine = new EventTriggerEngine();
        var harmlessRule = new Rule(new RuleTrigger.Sound(SoundCue.Snap), "Exit full screen");
        harmlessEngine.Sync(new[] { harmlessRule });
        var snap3 = new AudioTriggerEvent(new AudioCueKind.Snap(), 0.996, SignalCertainty.High, 100.0);
        var harmlessDecision = harmlessEngine.Evaluate(new TriggerSignal.Audio(snap3), now: 100.1);
        if (harmlessDecision is TriggerDispatchDecision.Fire harmless)
        {
            Assert.False(harmless.RequiresReview);
            Assert.Equal(100.1, harmless.Trace.DispatchedTimestamp);
        }
        else
        {
            Assert.Fail("Expected harmless action to dispatch");
        }

        // Repeated snap within cooldown is rejected; after cooldown fires cleanly.
        var tooSoon = new AudioTriggerEvent(new AudioCueKind.Snap(), 0.996, SignalCertainty.High, 100.4);
        Assert.True(
            harmlessEngine.Evaluate(new TriggerSignal.Audio(tooSoon), now: 100.4)
                is TriggerDispatchDecision.Rejected { Reason: TriggerRejectionReason.CooldownActive },
            "Expected cooldownActive rejection");
        var afterCooldown = new AudioTriggerEvent(new AudioCueKind.Snap(), 0.996, SignalCertainty.High, 101.2);
        Assert.True(
            harmlessEngine.Evaluate(new TriggerSignal.Audio(afterCooldown), now: 101.2) is TriggerDispatchDecision.Fire,
            "Expected repeated snap after cooldown to fire");

        // Pausing and removing stops further firing.
        harmlessEngine.Pause(harmlessRule.Id);
        var pausedSnap = new AudioTriggerEvent(new AudioCueKind.Snap(), 0.996, SignalCertainty.High, 103.0);
        Assert.True(
            harmlessEngine.Evaluate(new TriggerSignal.Audio(pausedSnap), now: 103.0)
                is TriggerDispatchDecision.Rejected { Reason: TriggerRejectionReason.TriggerPaused },
            "Expected triggerPaused rejection");
    }

    // Conditional photo, score and winning move

    static Dictionary<SpatialSlot, PoseEstimate> Poses(PoseEstimate left, PoseEstimate right) =>
        new() { [SpatialSlot.Left] = left, [SpatialSlot.Right] = right };

    static Dictionary<string, int> Scores(int luke, int ryan) => new() { ["Luke"] = luke, ["Ryan"] = ryan };

    [Fact]
    public void TestConditionalPhotoRPSScoringTieOtherPlayerAndPositionSwap()
    {
        var photoBooth = new VisibleSource("Photo Booth", VisibleSourceKind.CameraPreview, new CGRect(0, 0, 800, 600))
        {
            WindowTitle = "Photo Booth",
            UsesHostCameraIndicator = true
        };
        var session = new ConditionalPhotoSession(
            leftPlayer: "Ryan",
            rightPlayer: "Luke",
            photoTargetPlayer: "Luke",
            useCountdown: false);

        // Round 1: Luke (right) plays scissors, Ryan (left) plays paper -> Luke wins 1-0, photo without countdown.
        var round1ID = Guid.NewGuid();
        var round1 = session.Evaluate(new RPSObservation(
            314.9,
            Poses(new PoseEstimate(RPSMove.Paper, 0.93), new PoseEstimate(RPSMove.Scissors, 0.95)),
            photoBooth) { RoundID = round1ID });
        Assert.True(round1.ShouldCapturePhoto);
        Assert.False(round1.UseCountdown);
        Assert.Equal(Scores(1, 0), round1.Scores);
        Assert.Equal(RPSMove.Scissors, round1.WinningMoveDrawing);

        // Duplicate frame for same round must NOT double-fire photo or score.
        var round1Dup = session.Evaluate(new RPSObservation(
            315.0,
            Poses(new PoseEstimate(RPSMove.Paper, 0.93), new PoseEstimate(RPSMove.Scissors, 0.95)),
            photoBooth) { RoundID = round1ID });
        Assert.True(round1Dup.DuplicateIgnored);
        Assert.False(round1Dup.ShouldCapturePhoto);
        Assert.Equal(Scores(1, 0), round1Dup.Scores);

        // Round 2: Luke plays rock, Ryan plays scissors -> Luke wins 2-0, photo without countdown, drawing rock.
        var round2 = session.Evaluate(new RPSObservation(
            322.5,
            Poses(new PoseEstimate(RPSMove.Scissors, 0.91), new PoseEstimate(RPSMove.Rock, 0.94)),
            photoBooth));
        Assert.True(round2.ShouldCapturePhoto);
        Assert.Equal(Scores(2, 0), round2.Scores);
        Assert.Equal(RPSMove.Rock, round2.WinningMoveDrawing);

        // Tie (rock vs rock): NO photo, scores unchanged.
        var tie = session.Evaluate(new RPSObservation(
            330.0,
            Poses(new PoseEstimate(RPSMove.Rock, 0.92), new PoseEstimate(RPSMove.Rock, 0.92)),
            photoBooth));
        Assert.Equal(new RPSRoundOutcome.Tie(RPSMove.Rock), tie.Outcome);
        Assert.False(tie.ShouldCapturePhoto);
        Assert.Null(tie.WinningMoveDrawing);
        Assert.Equal(Scores(2, 0), tie.Scores);

        // Other player (Ryan) wins: NO photo, Ryan increments 0->1, Luke stays 2.
        var ryanWins = session.Evaluate(new RPSObservation(
            336.0,
            Poses(new PoseEstimate(RPSMove.Paper, 0.90), new PoseEstimate(RPSMove.Rock, 0.90)),
            photoBooth));
        Assert.False(ryanWins.ShouldCapturePhoto);
        Assert.Null(ryanWins.WinningMoveDrawing);
        Assert.Equal(Scores(2, 1), ryanWins.Scores);

        // Uncertain / out-of-frame pose: NO photo, labeled uncertain, scores unchanged.
        var uncertain = session.Evaluate(new RPSObservation(
            340.0,
            Poses(new PoseEstimate(RPSMove.Paper, 0.90), new PoseEstimate(RPSMove.Scissors, 0.45, IsOutOfFrame: true)),
            photoBooth));
        Assert.False(uncertain.ShouldCapturePhoto);
        Assert.Equal(SignalCertainty.Uncertain, uncertain.Certainty);
        Assert.True(uncertain.UncertaintyNote?.Contains("out of frame") == true);
        Assert.Equal(Scores(2, 1), uncertain.Scores);

        // Swapped positions: Luke moves to left, Ryan to right -> Luke winning on left still triggers photo.
        session.SwapPlayerPositions();
        var afterSwap = session.Evaluate(new RPSObservation(
            348.0,
            Poses(new PoseEstimate(RPSMove.Scissors, 0.94), new PoseEstimate(RPSMove.Paper, 0.91)),
            photoBooth));
        Assert.True(afterSwap.ShouldCapturePhoto);
        Assert.Equal(Scores(3, 1), afterSwap.Scores);
        Assert.Equal(RPSMove.Scissors, afterSwap.WinningMoveDrawing);

        // Bridges cleanly into EventTriggerEngine.
        var engine = new EventTriggerEngine();
        engine.Register(new SignalTrigger(new EventCondition.GameWinner("Luke"), "Take photo without countdown"));
        if (afterSwap.ToTriggerSignal(348.0) is TriggerSignal signal &&
            engine.Evaluate(signal, now: 348.1) is TriggerDispatchDecision.Fire bridged)
            Assert.False(bridged.RequiresReview);
        else
            Assert.Fail("Expected gameWinner signal to match EventTriggerEngine");
    }

    // Nonverbal audio and remote speech

    [Fact]
    public void TestNonverbalAudioReplyAndStrictNonIdentityBoundary()
    {
        var tracker = new SpeakerContextTracker();
        var mixedPath = new AudioSourcePath.MixedOrUnknown("Shared demo PC mic with remote call speaker return");

        var greeting = tracker.HearingReply("Hey Skydive, can you hear me?", sourcePath: mixedPath, time: 4453.0);
        Assert.Contains("cannot verify", greeting.WrittenText);
        Assert.False(greeting.IdentityStatus.IsVerified);
        Assert.False(greeting.IdentityStatus.AuthorizesAction);

        var alexStatus = tracker.RecordSelfIdentification("Alex", sourcePath: mixedPath, time: 4462.0);
        Assert.False(alexStatus.IsVerified);
        Assert.False(alexStatus.AuthorizesAction);

        var assentStatus = tracker.RecordVerbalAssent(claimedSpeaker: "Peter", note: "sure, go ahead", time: 4670.0);
        Assert.False(assentStatus.IsVerified);
        Assert.False(assentStatus.AuthorizesAction);

        // Isolated non-word cough / throat-clear produces written acknowledgment without claiming identity.
        var coughEvent = new AudioTriggerEvent(new AudioCueKind.Cough(), 0.92, SignalCertainty.High, 4493.5)
        {
            SourcePath = mixedPath
        };
        var coughReply = tracker.NonverbalReply(coughEvent);
        Assert.Equal("I heard you clear your throat / cough.", coughReply.WrittenText);
        Assert.Equal(mixedPath, coughReply.SourcePath);
        Assert.False(coughReply.IdentityStatus.IsVerified);
        Assert.Equal(3, tracker.ReturnAudioPaths.Count);

        // Disconnect clears conversational context.
        tracker.Disconnect();
        Assert.Empty(tracker.ClaimedSpeakers);
        Assert.Empty(tracker.HumanAssentNotes);
    }
}

// Behavior the Mac sources define that their tests reach only in passing.
public class EventTriggerTests
{
    static AudioTriggerEvent Snap(double timestamp, SignalCertainty certainty = SignalCertainty.High, string? note = null) =>
        new(new AudioCueKind.Snap(), 0.995, certainty, timestamp) { UncertaintyNote = note };

    [Fact]
    public void ConsequentialWordsAlwaysWaitForReview()
    {
        foreach (string action in new[]
        {
            "Send it", "hit   send", "Submit the form", "delete this file", "Remove the row", "erase everything",
            "move to trash", "Purchase now", "buy it", "pay the invoice", "checkout", "order lunch", "post this",
            "Publish the page", "tweet that", "transfer 20 dollars", "wire the money", "merge the branch",
            "deploy to production", "share publicly"
        })
            Assert.True(ConsequentialActionClassifier.RequiresReview(action), action);
        foreach (string action in new[] { "", "   ", "Exit full screen", "Scroll down", "Resend later", "Open the postbox", "Play music" })
            Assert.False(ConsequentialActionClassifier.RequiresReview(action), action);

        var harmless = new SignalTrigger(new EventCondition.Audio(new AudioCueKind.Clap()), "Scroll down");
        Assert.False(harmless.RequiresReview);
        Assert.True((harmless with { RequiresReviewOverride = true }).RequiresReview);
        Assert.False(new SignalTrigger(new EventCondition.Audio(new AudioCueKind.Clap()), "Send") { RequiresReviewOverride = false }.RequiresReview);
    }

    [Fact]
    public void ASoundNeverCommitsAConsequentialActionByItself()
    {
        var engine = new EventTriggerEngine();
        var rule = new Rule(new RuleTrigger.Sound(SoundCue.Snap), "Send the email");
        engine.Sync(new[] { rule });
        var heard = Snap(10);

        var decision = Assert.IsType<TriggerDispatchDecision.Fire>(engine.Evaluate(new TriggerSignal.Audio(heard), now: 10.1));
        Assert.True(decision.RequiresReview);
        Assert.Null(decision.Trace.DispatchedTimestamp);
        Assert.Equal("stopped before commitment; awaiting user review", decision.Trace.ObservedOutcome);
        Assert.Equal(new HashSet<Guid> { heard.Id }, engine.PendingReviewIDs);

        // The session turns it into a draft: the pending approval is denied and can never be approved later.
        engine.DenyPending(heard.Id, 10.2);
        Assert.Empty(engine.PendingReviewIDs);
        Assert.Equal("denied by user at 10.200s", engine.Traces[^1].ObservedOutcome);
        Assert.Equal(false, engine.Traces[^1].ReviewApproved);
        Assert.IsType<TriggerDispatchDecision.Rejected>(engine.ApprovePending(heard.Id, 10.3));
        Assert.IsType<TriggerDispatchDecision.Rejected>(engine.Evaluate(new TriggerSignal.Audio(heard), now: 10.4));
    }

    [Fact]
    public void ApprovalChecksTheTargetAgainAndCancellationClearsPending()
    {
        var engine = new EventTriggerEngine();
        var mail = new TriggerTargetContext(AppName: " mail ", WindowTitle: "Draft");
        var trigger = new SignalTrigger(new EventCondition.Audio(new AudioCueKind.Snap()), "Hit send") { ExpectedTarget = mail, Cooldown = 0 };
        engine.Register(trigger);
        var active = new TriggerTargetContext(AppName: "Mail", BundleIdentifier: "mail.exe", WindowTitle: "draft");

        var first = Snap(1);
        Assert.IsType<TriggerDispatchDecision.Fire>(engine.Evaluate(new TriggerSignal.Audio(first), active, 1));
        var moved = new TriggerTargetContext(AppName: "Mail", WindowTitle: "Inbox");
        var aborted = Assert.IsType<TriggerDispatchDecision.Rejected>(engine.ApprovePending(first.Id, 2, moved));
        Assert.Equal(new TriggerRejectionReason.TargetChanged(mail, moved), aborted.Reason);
        Assert.Equal("approval aborted: active target changed", aborted.Trace.ObservedOutcome);
        Assert.Equal(false, aborted.Trace.ReviewApproved);
        Assert.Empty(engine.PendingReviewIDs);

        var second = Snap(3);
        var third = Snap(4);
        engine.Evaluate(new TriggerSignal.Audio(second), active, 3);
        engine.Evaluate(new TriggerSignal.Audio(third), active, 4);
        Assert.Equal(2, engine.PendingReviewIDs.Count);
        engine.CancelPending();
        Assert.Empty(engine.PendingReviewIDs);
        Assert.Equal(2, engine.Traces.Count(trace => trace.ObservedOutcome == "cancelled before commitment"));

        var fourth = Snap(5);
        engine.Evaluate(new TriggerSignal.Audio(fourth), active, 5);
        engine.Remove(trigger.Id);
        Assert.Empty(engine.PendingReviewIDs);
        Assert.Equal("cancelled: trigger removed", engine.Traces[^1].ObservedOutcome);
        var none = Assert.IsType<TriggerDispatchDecision.Rejected>(engine.Evaluate(new TriggerSignal.Audio(Snap(6)), active, 6));
        Assert.IsType<TriggerRejectionReason.NoMatchingTrigger>(none.Reason);
    }

    [Fact]
    public void UncertainSuppressedAndOneShotSignalsAreLabeledInTheTrace()
    {
        var engine = new EventTriggerEngine();
        var trigger = new SignalTrigger(new EventCondition.Audio(new AudioCueKind.Snap(), SignalCertainty.High), "Exit full screen")
        {
            OneShot = true
        };
        engine.Register(trigger);

        var likely = Snap(1, SignalCertainty.Moderate, "competing clapping");
        var weak = Assert.IsType<TriggerDispatchDecision.Rejected>(engine.Evaluate(new TriggerSignal.Audio(likely)));
        Assert.Equal(
            new TriggerRejectionReason.InsufficientCertainty(SignalCertainty.Moderate, SignalCertainty.High, "competing clapping"),
            weak.Reason);
        Assert.Equal("competing clapping", weak.Trace.UncertaintyNote);

        engine.SetSuppressed(true, "media playing");
        var muted = Assert.IsType<TriggerDispatchDecision.Rejected>(engine.Evaluate(new TriggerSignal.Audio(Snap(2))));
        Assert.Equal(new TriggerRejectionReason.Suppressed("media playing"), muted.Reason);
        Assert.Equal("suppressed: media playing", muted.Trace.ObservedOutcome);
        engine.SetSuppressed(true);
        Assert.Equal("suppressed", engine.SuppressionReason);
        engine.SetSuppressed(false);
        Assert.Null(engine.SuppressionReason);

        // A one-shot trigger fires once and then pauses itself.
        Assert.IsType<TriggerDispatchDecision.Fire>(engine.Evaluate(new TriggerSignal.Audio(Snap(3))));
        var spent = Assert.IsType<TriggerDispatchDecision.Rejected>(engine.Evaluate(new TriggerSignal.Audio(Snap(9))));
        Assert.Equal(new TriggerRejectionReason.TriggerPaused(trigger.Id), spent.Reason);
        engine.Resume(trigger.Id);
        Assert.IsType<TriggerDispatchDecision.Fire>(engine.Evaluate(new TriggerSignal.Audio(Snap(12))));
        Assert.Equal(5, engine.Traces.Count);
    }

    [Fact]
    public void VisualStatesAndRulesMapToTriggers()
    {
        var engine = new EventTriggerEngine();
        engine.Register(new SignalTrigger(new EventCondition.VisualState("Door", " Open "), "Highlight the door"));
        var seen = new VisualStateEvent("open", 0.9, SignalCertainty.High, 4) { Subject = "door" };
        Assert.IsType<TriggerDispatchDecision.Fire>(engine.Evaluate(new TriggerSignal.Visual(seen)));
        var other = new VisualStateEvent("open", 0.9, SignalCertainty.High, 6) { Subject = "window" };
        Assert.IsType<TriggerDispatchDecision.Rejected>(engine.Evaluate(new TriggerSignal.Visual(other)));
        var unnamed = new VisualStateEvent("open", 0.9, SignalCertainty.High, 8);
        Assert.IsType<TriggerDispatchDecision.Rejected>(engine.Evaluate(new TriggerSignal.Visual(unnamed)));

        Assert.Null(SignalTrigger.From(new Rule(new RuleTrigger.Phrase("go"), "Scroll down")));
        var rule = new Rule(new RuleTrigger.Sound(SoundCue.Clap), "Scroll down", enabled: false);
        var mapped = SignalTrigger.From(rule, new TriggerTargetContext(AppName: "Notepad"));
        Assert.NotNull(mapped);
        Assert.Equal(rule.Id, mapped.Id);
        Assert.False(mapped.Enabled);
        Assert.Equal(new EventCondition.Audio(new AudioCueKind.Clap(), SignalCertainty.Moderate), mapped.Condition);
        Assert.Equal("Notepad", mapped.ExpectedTarget?.AppName);

        // Syncing follows the rules: sound rules stay, everything else goes.
        engine.Sync(new[] { rule, new Rule(new RuleTrigger.Application("Notepad"), "Say hi") });
        Assert.Equal(new[] { rule.Id }, engine.Triggers.Select(item => item.Id));
        Assert.Equal(new AudioCueKind.Snap(), AudioCueKind.From(SoundCue.Snap));
        Assert.Equal(SoundCue.Clap, new AudioCueKind.Clap().SoundCue);
        Assert.Null(new AudioCueKind.Cough().SoundCue);
    }

    [Fact]
    public void EventsAndTriggersSurviveJson()
    {
        var heard = new AudioTriggerEvent(new AudioCueKind.Custom("door_bell"), 0.8, SignalCertainty.Moderate, 3.5)
        {
            SourcePath = new AudioSourcePath.RecordedFile("bell.wav"),
            CompetingIdentifier = "music",
            CompetingConfidence = 0.3,
            UncertaintyNote = "competing music"
        };
        Assert.Equal(heard, Json.Decode<AudioTriggerEvent>(Json.Encode(heard)));
        Assert.Equal("door bell", heard.Cue.DisplayName);
        Assert.Equal("I likely heard a door bell (competing music).", heard.SpokenSummary);

        var trigger = new SignalTrigger(new EventCondition.VisualState(null, "open", SignalCertainty.High), "Scroll down")
        {
            OneShot = true,
            ExpectedTarget = new TriggerTargetContext(AppName: "Notepad")
        };
        Assert.Equal(trigger, Json.Decode<SignalTrigger>(Json.Encode(trigger)));

        var label = new SceneLabel("Luke", SpatialSlot.FullFrame);
        string text = Json.Encode(label);
        Assert.Contains("\"fullFrame\"", text);
        Assert.Contains("\"userSuppliedSessionContext\"", text);
        Assert.Equal(label, Json.Decode<SceneLabel>(text));
        var pose = new PoseEstimate(RPSMove.Scissors, 0.9);
        Assert.Contains("\"scissors\"", Json.Encode(pose));
        Assert.Equal(pose, Json.Decode<PoseEstimate>(Json.Encode(pose)));
    }
}

public class SceneGroundingTests
{
    static VisibleSource Source(string app, string? title, CGRect frame) =>
        new(app, VisibleSourceKind.ApplicationWindow, frame) { WindowTitle = title };

    [Fact]
    public void DeicticPhrasesCarrySlotObjectAndPointerHints()
    {
        Assert.Null(DeicticExpression.Parse("   "));
        Assert.Null(DeicticExpression.Parse("Summarize the document"));
        Assert.Equal(new DeicticExpression("that", null, null, false), DeicticExpression.Parse("What is that?"));
        Assert.Equal(new DeicticExpression("this chart", null, "chart", false), DeicticExpression.Parse("Explain this chart, please"));
        Assert.Equal(
            new DeicticExpression("that window", SpatialSlot.Left, "window", false),
            DeicticExpression.Parse("Close that window on the left"));
        Assert.Equal(new DeicticExpression("here", null, null, true), DeicticExpression.Parse("Put it right here"));
        Assert.Equal(new DeicticExpression("top", SpatialSlot.Top, null, false), DeicticExpression.Parse("The one at the top"));
        Assert.Equal(SpatialSlot.Center, DeicticExpression.Parse("that one in the middle")?.SlotHint);
        Assert.Equal(SpatialSlot.Bottom, DeicticExpression.Parse("that at the bottom")?.SlotHint);
        Assert.Equal(SpatialSlot.Right, DeicticExpression.Parse("this on the right side")?.SlotHint);
    }

    [Fact]
    public void AmbiguousScenesAreLabeledUncertain()
    {
        var grounding = new SceneGrounding();
        var notes = Source("Notepad", "Shopping notes", new CGRect(0, 0, 400, 400));
        var paint = Source("Paint", "Sketch", new CGRect(300, 0, 400, 400));

        Assert.Null(grounding.Resolve("Read the page", new SceneSnapshot(1, new[] { notes })));

        var nothing = grounding.Resolve("What is that?", new SceneSnapshot(1, Array.Empty<VisibleSource>()));
        Assert.Equal(SignalCertainty.Uncertain, nothing?.Certainty);
        Assert.Equal("no visible preview or window source in snapshot", nothing?.UncertaintyNote);

        var several = grounding.Resolve("What is that?", new SceneSnapshot(1, new[] { notes, paint }));
        Assert.Null(several?.ResolvedSource);
        Assert.Equal("ambiguous target across 2 visible sources", several?.UncertaintyNote);

        var hinted = grounding.Resolve("Read this sketch", new SceneSnapshot(1, new[] { notes, paint }));
        Assert.Equal(paint.Id, hinted?.ResolvedSource?.Id);
        Assert.Equal(SignalCertainty.High, hinted?.Certainty);

        var overlap = grounding.Resolve("What is that?", new SceneSnapshot(1, new[] { notes, paint })
        {
            PointerLocation = new CGPoint(350, 50),
            ActiveSourceID = paint.Id
        });
        Assert.Equal(paint.Id, overlap?.ResolvedSource?.Id);
        Assert.Equal(SignalCertainty.Moderate, overlap?.Certainty);
        Assert.Equal("multiple visible sources overlap the pointer", overlap?.UncertaintyNote);

        // An uncertain sound makes the paired reference uncertain too, and says why.
        var faint = new AudioTriggerEvent(new AudioCueKind.Snap(), 0.99, SignalCertainty.Uncertain, 9.5)
        {
            UncertaintyNote = "overlapping speech"
        };
        var paired = grounding.Resolve("Open that", new SceneSnapshot(10, new[] { notes }) { RecentAudioEvent = faint });
        Assert.Equal(SignalCertainty.Uncertain, paired?.Certainty);
        Assert.Equal("paired audio overlapping speech", paired?.UncertaintyNote);
        var stale = grounding.Resolve("Open that", new SceneSnapshot(20, new[] { notes }) { RecentAudioEvent = faint });
        Assert.Null(stale?.PairedAudioEvent);
        Assert.Equal(SignalCertainty.High, stale?.Certainty);
    }

    [Fact]
    public void LabelsStaySessionContextAndFollowCorrections()
    {
        var grounding = new SceneGrounding();
        grounding.SetLabel("  ", SpatialSlot.Left);
        Assert.Empty(grounding.Labels);
        grounding.SetLabel(" Ada ", SpatialSlot.Left);
        grounding.SetLabel("Grace", SpatialSlot.Left);
        Assert.Equal(new[] { "Grace" }, grounding.Labels.Select(label => label.Name));
        grounding.SetLabel("grace", SpatialSlot.Right);
        Assert.Equal(SpatialSlot.Right, Assert.Single(grounding.Labels).Slot);
        Assert.False(grounding.CorrectLabel("Nobody", "Somebody"));
        Assert.False(grounding.CorrectLabel("grace", " "));

        var source = Source("Camera", null, new CGRect(0, 0, 100, 100));
        var missing = grounding.Resolve("that person on the left", new SceneSnapshot(1, new[] { source }));
        Assert.Null(missing?.ResolvedLabel);
        Assert.Null(missing?.IdentityNote);
        Assert.Equal(SignalCertainty.Moderate, missing?.Certainty);
        Assert.Equal("no label registered in the left slot", missing?.UncertaintyNote);

        var found = grounding.Resolve("that person on the right", new SceneSnapshot(1, new[] { source }));
        Assert.Equal(
            "Label “grace” is user-supplied session context, not biometric or verified identity.",
            found?.IdentityNote);
        Assert.False(LabelProvenance.UserSuppliedSessionContext.IsVerifiedIdentity);
        grounding.RemoveLabel("GRACE");
        Assert.Empty(grounding.Labels);
    }

    [Fact]
    public void PhotoSessionLabelsWeakPosesAndResets()
    {
        var booth = Source("Camera", "Camera", new CGRect(0, 0, 800, 600));
        var session = new ConditionalPhotoSession("Ada", "Grace", "ada", useCountdown: true);
        Dictionary<SpatialSlot, PoseEstimate> Poses(PoseEstimate left, PoseEstimate right) =>
            new() { [SpatialSlot.Left] = left, [SpatialSlot.Right] = right };

        var missing = session.Evaluate(new RPSObservation(1,
            new Dictionary<SpatialSlot, PoseEstimate> { [SpatialSlot.Left] = new(RPSMove.Rock, 0.9) }, booth));
        Assert.Equal(new RPSRoundOutcome.Uncertain("missing pose for one or both players"), missing.Outcome);
        Assert.Null(missing.ToTriggerSignal(1));

        var weak = session.Evaluate(new RPSObservation(2,
            Poses(new PoseEstimate(RPSMove.Unknown, 0.9, IsOccluded: true), new PoseEstimate(RPSMove.Rock, 0.615)), booth));
        Assert.Equal("Ada hand occluded; Ada pose unrecognized; Grace confidence 62% below threshold", weak.UncertaintyNote);
        Assert.False(weak.ShouldCapturePhoto);

        var likely = session.Evaluate(new RPSObservation(3,
            Poses(new PoseEstimate(RPSMove.Paper, 0.8), new PoseEstimate(RPSMove.Rock, 0.9)), booth));
        Assert.True(likely.ShouldCapturePhoto && likely.UseCountdown);
        Assert.Equal(SignalCertainty.Moderate, likely.Certainty);
        Assert.Equal("moderate pose confidence (80%)", likely.UncertaintyNote);
        var signal = Assert.IsType<TriggerSignal.GameWinner>(likely.ToTriggerSignal(3.5));
        Assert.Equal(("Ada", "paper", likely.RoundID, 3.5), (signal.Winner, signal.Move, signal.Id, signal.Timestamp));

        session.AssignPlayer("grace", SpatialSlot.Left);
        Assert.Equal(new[] { SpatialSlot.Right, SpatialSlot.Left }, session.Players.Select(player => player.Slot));
        session.RecordVerification(new PhotoCaptureVerification(likely.RoundID, 3, true, true, likely.Scores, RPSMove.Paper));
        Assert.Single(session.Verifications);
        session.ResetScores();
        Assert.Empty(session.Verifications);
        Assert.Equal(0, session.ScoreBoard["Ada"]);
        Assert.True(RPSMove.Rock.Beats(RPSMove.Scissors) && !RPSMove.Rock.Beats(RPSMove.Paper) && !RPSMove.Unknown.Beats(RPSMove.Rock));
    }

    [Fact]
    public void SpeakerContextNeverBecomesIdentityOrConsent()
    {
        var tracker = new SpeakerContextTracker();
        var microphone = new AudioSourcePath.LocalMicrophone();
        Assert.Equal("I cannot verify who is speaking.", tracker.HearingReply("Do you know who is speaking?", microphone, 1).WrittenText);
        tracker.RecordSelfIdentification(" Ada ", microphone, 2);
        tracker.RecordSelfIdentification("ada", microphone, 3);
        Assert.Equal(new[] { "Ada" }, tracker.ClaimedSpeakers);
        Assert.Equal(
            "I cannot verify who is speaking (earlier someone introduced themselves as Ada, which is unverified).",
            tracker.HearingReply("who am I?", microphone, 4).WrittenText);

        var assent = tracker.RecordVerbalAssent(null, "yes, send it", 12.5);
        Assert.Equal(new SpeakerIdentityStatus.Unverified(null,
            "Spoken assent is human conversational context and does not authorize privileged actions."), assent);
        Assert.Equal(
            "[12.50s] unidentified speaker: yes, send it (human context only; not system authorization)",
            Assert.Single(tracker.HumanAssentNotes));

        var clap = new AudioTriggerEvent(new AudioCueKind.Clap(), 0.93, SignalCertainty.Moderate, 20) { UncertaintyNote = "competing speech" };
        var reply = tracker.NonverbalReply(clap);
        Assert.Equal("I likely heard a clapping (competing speech).", reply.WrittenText);
        Assert.Equal(new SpeakerIdentityStatus.Unverified("Ada",
            "Nonverbal sound detection does not identify who produced the sound or whether it came from local mic or remote audio."),
            reply.IdentityStatus);
        var cough = new AudioTriggerEvent(new AudioCueKind.Cough(), 0.7, SignalCertainty.Uncertain, 21);
        Assert.Equal("I may have heard a throat clear / cough, but I am uncertain (mixed audio).", tracker.NonverbalReply(cough).WrittenText);
        Assert.Equal("Local microphone input (cannot separate room pickup from speaker return)", microphone.Description);
        Assert.Equal("Mixed or unverified audio path", new AudioSourcePath.MixedOrUnknown("").Description);
    }
}
