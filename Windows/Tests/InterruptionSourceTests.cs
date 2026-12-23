using System.Net;
using System.Net.Sockets;

namespace DoomsMagic;

public class InterruptionSourceTests
{
    sealed class ScriptedKeys : IEscapeKeySource
    {
        public event Action<EscapeKeyEvent>? Key;
        public bool Observed => Key != null;
        public void Tap(double time, bool modified = false, bool fromDoomsMagic = false)
        {
            Key?.Invoke(new EscapeKeyEvent(time, true, modified, fromDoomsMagic));
            Key?.Invoke(new EscapeKeyEvent(time + 0.05, false, modified, fromDoomsMagic));
        }
        public void Down(double time) => Key?.Invoke(new EscapeKeyEvent(time, true));
        public void Up(double time) => Key?.Invoke(new EscapeKeyEvent(time, false));
    }

    sealed class ScriptedNetwork : IConnectivitySource
    {
        public bool IsOnline { get; private set; } = true;
        public event Action<bool>? Changed;
        public bool Observed => Changed != null;
        public void Set(bool online, bool announce = true)
        {
            IsOnline = online;
            if (announce) Changed?.Invoke(online);
        }
    }

    static (ScriptedKeys keys, EmergencyEscape escape, Func<int> count) Watch(double window = 1.0)
    {
        var keys = new ScriptedKeys();
        var escape = new EmergencyEscape(keys, window);
        int count = 0;
        escape.Triggered += () => count++;
        escape.Start();
        return (keys, escape, () => count);
    }

    [Fact]
    public void DoubleEscapeTriggersAndSingleEscapeDoesNot()
    {
        var (keys, escape, count) = Watch();
        keys.Tap(10.0);
        Assert.Equal(0, count());
        keys.Tap(10.6);
        Assert.Equal(1, count());
        Assert.Equal(1, escape.TriggerCount);

        // The pair is used up: a third tap starts over.
        keys.Tap(10.9);
        Assert.Equal(1, count());
        keys.Tap(11.2);
        Assert.Equal(2, count());
    }

    [Fact]
    public void SlowSecondEscapeDoesNotTrigger()
    {
        var (keys, _, count) = Watch();
        keys.Tap(10.0);
        keys.Tap(11.5);
        Assert.Equal(0, count());
        keys.Tap(12.5);
        Assert.Equal(1, count());
    }

    [Fact]
    public void HeldEscapeIsOnePress()
    {
        var (keys, _, count) = Watch();
        keys.Down(5.0);
        for (int i = 1; i <= 20; i++) keys.Down(5.0 + i * 0.03);
        keys.Up(5.7);
        Assert.Equal(0, count());
        keys.Tap(5.9);
        Assert.Equal(1, count());
    }

    [Fact]
    public void AMissedReleaseDoesNotDisableTheDetector()
    {
        var (keys, _, count) = Watch();
        keys.Down(5.0);

        // The release was lost. Much later the person taps twice.
        keys.Down(60.0);
        keys.Up(60.05);
        keys.Tap(60.3);
        Assert.Equal(1, count());
    }

    [Fact]
    public void ShortcutsAndDoomsMagicKeysNeverCount()
    {
        var (keys, _, count) = Watch();
        keys.Tap(1.0, modified: true);
        keys.Tap(1.2, modified: true);
        Assert.Equal(0, count());

        // A shortcut between two plain taps breaks the pair.
        keys.Tap(2.0);
        keys.Tap(2.2, modified: true);
        keys.Tap(2.4);
        Assert.Equal(0, count());

        keys.Tap(5.0, fromDoomsMagic: true);
        keys.Tap(5.2, fromDoomsMagic: true);
        Assert.Equal(0, count());

        // A key typed by Doom's Magic between two real taps does not hide them.
        keys.Tap(8.0);
        keys.Tap(8.2, fromDoomsMagic: true);
        keys.Tap(8.4);
        Assert.Equal(1, count());
    }

    [Fact]
    public void DisposingStopsListening()
    {
        var (keys, escape, count) = Watch();
        Assert.True(keys.Observed);
        keys.Tap(1.0);
        escape.Dispose();
        Assert.False(keys.Observed);
        keys.Tap(1.2);
        Assert.Equal(0, count());
    }

    [Fact]
    public void LosingTheNetworkShowsOfflineAndStopStaysLocal()
    {
        double now = 0;
        var monitor = new ConnectionMonitor();
        var network = new ScriptedNetwork();
        var seen = new List<ConnectionFeedback>();
        using var watcher = new ConnectivityWatcher(monitor, network, () => now);
        watcher.Changed += seen.Add;
        watcher.Start();
        Assert.Empty(seen);

        monitor.BeginRequest("Draft the reply", now);
        now = 2;
        network.Set(false);
        var offline = Assert.Single(seen);
        Assert.Equal("Offline", offline.PrimaryLabel);
        Assert.Equal(ConnectionPlacement.ReplacesPrimaryField, offline.Placement);
        Assert.True(offline.StopControlVisible);
        Assert.True(offline.Stalled);

        // A repeated notice changes nothing.
        network.Set(false);
        Assert.Single(seen);

        var stop = monitor.LocalStop(3);
        Assert.True(stop.StoppedLocally);
        Assert.True(stop.RemoteCancellationUnverified);
    }

    [Fact]
    public void NetworkReturningDuringATaskShowsReconnectingUntilActivity()
    {
        double now = 0;
        var monitor = new ConnectionMonitor();
        var network = new ScriptedNetwork();
        using var watcher = new ConnectivityWatcher(monitor, network, () => now);
        watcher.Start();
        monitor.BeginRequest("Draft the reply", now);

        now = 1;
        network.Set(false);
        now = 6;
        network.Set(true);
        Assert.Equal("Reconnecting…", watcher.Latest!.PrimaryLabel);
        Assert.True(watcher.Latest.RequiresHostStateInspection);

        now = 7;
        var recovered = monitor.ReportActivity(now);
        Assert.Equal(new ConnectionState.Connected(), recovered.State);
        Assert.True(recovered.RequiresHostStateInspection);
        Assert.Equal("Draft the reply", watcher.Tick().PrimaryLabel);
    }

    [Fact]
    public void NetworkReturningWhileIdleClearsOffline()
    {
        double now = 0;
        var monitor = new ConnectionMonitor();
        var network = new ScriptedNetwork();
        network.Set(false);
        using var watcher = new ConnectivityWatcher(monitor, network, () => now);
        watcher.Start();
        Assert.IsType<ConnectionState.Offline>(monitor.State);

        now = 4;
        network.Set(true);
        Assert.Equal(new ConnectionState.Connected(), monitor.State);
        Assert.Equal(ConnectionPlacement.None, watcher.Latest!.Placement);
        Assert.False(watcher.Latest.StopControlVisible);
    }

    [Fact]
    public void TickNoticesASilentLossAndASlowRequest()
    {
        double now = 0;
        var monitor = new ConnectionMonitor(slowThreshold: 4, stallTimeout: 20);
        var network = new ScriptedNetwork();
        var seen = new List<ConnectionFeedback>();
        using var watcher = new ConnectivityWatcher(monitor, network, () => now);
        watcher.Changed += seen.Add;
        watcher.Start();
        monitor.BeginRequest("Summarize the page", now);

        now = 5;
        Assert.Equal("Slow connection", watcher.Tick().SecondaryAlert);
        now = 25;
        Assert.True(watcher.Tick().Stalled);

        // The system never announced the loss, but the next tick still sees it.
        network.Set(false, announce: false);
        now = 26;
        Assert.Equal("Offline", watcher.Tick().PrimaryLabel);
        Assert.Contains(seen, feedback => feedback.State is ConnectionState.Offline);

        watcher.Dispose();
        Assert.False(network.Observed);
    }

    [Fact]
    public void AProviderThatKeepsAnsweringIsNotCalledOffline()
    {
        double now = 0;
        var network = new ScriptedNetwork();
        network.Set(false, announce: false);

        // A model on this computer ignores the system's network state.
        var local = new ConnectionMonitor(slowThreshold: 4, stallTimeout: 20);
        using (var watcher = new ConnectivityWatcher(local, network, () => now, () => new Uri("http://127.0.0.1:8080/v1/chat/completions")))
        {
            watcher.Start();
            local.BeginRequest("Summarize", now);
            now = 1;
            local.ReportActivity(now);
            Assert.IsNotType<ConnectionState.Offline>(watcher.Tick().State);
        }

        // Elsewhere an answer after the loss wins over the system's report.
        var remote = new ConnectionMonitor(slowThreshold: 4, stallTimeout: 20);
        using var cloud = new ConnectivityWatcher(remote, network, () => now, () => new Uri("https://api.openai.com/v1/chat/completions"));
        cloud.Start();
        remote.BeginRequest("Summarize", now);
        Assert.IsType<ConnectionState.Offline>(cloud.Tick().State);
        now = 2;
        remote.ReportActivity(now);
        now = 3;
        Assert.IsNotType<ConnectionState.Offline>(cloud.Tick().State);
    }

    [Fact]
    public void ClassifyReadsTheErrorsWindowsRaises()
    {
        var policy = new RecoveryPolicy();

        Assert.Equal(
            new OperationOutcome.Aborted(OutcomeSource.User, "Operation cancelled.", CommittedHostChanges: true),
            policy.Classify(new TaskCanceledException(), new RecoveryPolicy.ClassificationContext(CommittedHostChanges: true)));
        Assert.Equal(
            new OperationOutcome.Aborted(OutcomeSource.User, "Request cancelled.", CommittedHostChanges: false),
            policy.Classify(new HttpRequestException("Stopped", new OperationCanceledException())));

        Assert.IsType<OperationOutcome.TimedOut>(policy.Classify(new TimeoutException()));
        Assert.IsType<OperationOutcome.TimedOut>(policy.Classify(new SocketException((int)SocketError.TimedOut)));
        Assert.IsType<OperationOutcome.TimedOut>(policy.Classify(
            new AggregateException(new TaskCanceledException("Late", new TimeoutException()))));

        var refused = Assert.IsType<OperationOutcome.Failed>(policy.Classify(
            new HttpRequestException("No connection could be made.", new SocketException((int)SocketError.ConnectionRefused))));
        Assert.True(refused.Retryable);
        Assert.Equal(OutcomeSource.Network, refused.Source);
        var unknownHost = Assert.IsType<OperationOutcome.Failed>(policy.Classify(
            new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known.")));
        Assert.True(unknownHost.Retryable);
        var malformed = Assert.IsType<OperationOutcome.Failed>(policy.Classify(new HttpRequestException("Bad response.")));
        Assert.False(malformed.Retryable);

        Assert.True(Assert.IsType<OperationOutcome.Failed>(policy.Classify(
            new HttpRequestException("Busy", null, HttpStatusCode.TooManyRequests))).Retryable);
        Assert.True(Assert.IsType<OperationOutcome.Failed>(policy.Classify(
            new HttpRequestException("Down", null, HttpStatusCode.ServiceUnavailable))).Retryable);
        Assert.False(Assert.IsType<OperationOutcome.Failed>(policy.Classify(
            new HttpRequestException("Missing", null, HttpStatusCode.NotFound))).Retryable);
        Assert.Equal(
            new OperationOutcome.Blocked(OutcomeSource.Controller, "Denied", Dismissible: true),
            policy.Classify(new HttpRequestException("Denied", null, HttpStatusCode.Unauthorized)));

        Assert.Equal(
            new OperationOutcome.Blocked(OutcomeSource.System, "Windows blocked this input.", Dismissible: true),
            policy.Classify(new Exception("Windows blocked this input.")));
        Assert.IsType<OperationOutcome.Blocked>(policy.Classify(new UnauthorizedAccessException()));
        Assert.Equal(
            new OperationOutcome.TargetChanged("Expected target", "Target changed. Request the action again."),
            policy.Classify(new Exception("Target changed. Request the action again.")));
        foreach (string message in new[] { "Display target changed before capture. Retry on the active display.",
            "Display target changed during capture.", "Target changed during playback operation. Verify the active media or display and retry." })
            Assert.Equal(new OperationOutcome.Failed(OutcomeSource.Controller, message, Retryable: false), policy.Classify(new UserIssue(message)));
        Assert.Equal(
            new OperationOutcome.Failed(OutcomeSource.Network, "API returned HTTP 503.", Retryable: true),
            policy.Classify(new UserIssue("API returned HTTP 503.")));
        Assert.Equal(
            new OperationOutcome.Failed(OutcomeSource.Controller, "Incomplete response.", Retryable: false),
            policy.Classify(new Exception("Incomplete response.")));
    }

    [Fact]
    public void StaleResultsExplainWhyTheyWereDropped()
    {
        var guarder = new OperationGuard();
        var worker = Guid.NewGuid();
        var other = Guid.NewGuid();
        var first = guarder.Begin(worker);
        var kept = guarder.Begin(other);

        // A newer request for the same worker supersedes the older one without a reason on record.
        var second = guarder.Begin(worker);
        Assert.False(guarder.IsCurrent(first));
        Assert.True(guarder.IsCurrent(second) && guarder.IsCurrent(kept));
        Assert.Equal("ok", guarder.Accept("ok", second).Get());

        guarder.Invalidate(worker, InvalidationReason.TimedOut);
        var late = guarder.Accept("late", second);
        Assert.False(late.IsSuccess);
        Assert.Equal("Ignored late result for invalidated operation (timedOut).", late.Error!.Message);
        Assert.Throws<StaleResultError>(() => late.Get());
        Assert.True(guarder.IsCurrent(kept));

        var policy = new RecoveryPolicy();
        var outcome = Assert.IsType<OperationOutcome.Aborted>(policy.Classify(late.Error));
        Assert.Equal(OutcomeSource.Controller, outcome.Source);
        Assert.IsType<RecoveryPolicy.Decision.Stop>(policy.Decide(outcome, attempt: 0));

        guarder.InvalidateAll(InvalidationReason.EmergencyStop);
        var dropped = guarder.Accept("late", kept);
        Assert.Equal(InvalidationReason.EmergencyStop, dropped.Error!.Reason);
        Assert.Equal(new StaleResultError(kept, InvalidationReason.EmergencyStop), dropped.Error);
        Assert.Equal(2, guarder.DiscardedLateResultCount);

        // A token from before Stop All stays stale even for a worker that begins again.
        var fresh = guarder.Begin(other);
        Assert.True(guarder.IsCurrent(fresh));
        Assert.False(guarder.IsCurrent(kept));
    }

    [Fact]
    public void ParseAcceptsEveryPhraseFamily()
    {
        foreach (string phrase in new[] { "kill all", "Hard stop.", "EMERGENCY STOP!" })
            Assert.Equal(new Interruption.EmergencyStop(), Interruption.Parse(phrase));
        foreach (string phrase in new[] { "Could you end the voice session please", "let’s hang up", "Shall we disconnect now?", "mute mic", "turn off the microphone" })
            Assert.Equal(new Interruption.EndVoice(), Interruption.Parse(phrase));
        foreach (string phrase in new[] { "abort everything", "Okay Doom's Magic, stop all tasks" })
            Assert.Equal(new Interruption.StopAll(), Interruption.Parse(phrase));
        foreach (string phrase in new[] { "my turn", "I’ve got it", "let me drive", "give me back control" })
            Assert.Equal(new Interruption.HandBack(), Interruption.Parse(phrase));
        foreach (string phrase in new[] { "wait", "one sec", "freeze", "um, pause for a sec" })
            Assert.Equal(new Interruption.Pause(), Interruption.Parse(phrase));
        foreach (string phrase in new[] { "never mind", "Nevermind.", "please stop", "cancel that", "abort the task", "Doom's Magic, stop now" })
            Assert.Equal(new Interruption.StopTask(null), Interruption.Parse(phrase));
        foreach (string phrase in new[] { "do you remember what we were working on", "what were we just doing?", "Did you lose context?" })
            Assert.Equal(new Interruption.ContextCheck(), Interruption.Parse(phrase));

        Assert.Equal(new Interruption.StopTask("typing in Notepad"), Interruption.Parse("Stop typing in Notepad now."));
        Assert.Equal(new Interruption.StopTask("editing"), Interruption.Parse("please cancel editing please"));

        foreach (string phrase in new[] { "stop my timer", "cancel this download", "abort export", "stop the presses", "stopwatch", "waiter", "" })
            Assert.Null(Interruption.Parse(phrase));
    }
}
