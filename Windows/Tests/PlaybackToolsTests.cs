namespace DoomsMagic;

file sealed class MockMediaPlayer : MediaPlayerBridge
{
    public string CurrentTargetID { get; set; } = "mock-player";
    public PlaybackTrackState State;
    public Dictionary<string, PlaybackTrackState> Playlists = new();
    public int TransientFailuresRemaining;
    public int PauseCallCount;
    public int StopCallCount;
    public List<(double Seconds, bool Paused)> SeekHistory = new();
    public double AdvanceOnInspect;
    public Action? OnAction;

    public MockMediaPlayer(
        string playerName = "Spotify",
        string trackTitle = "Sunrise Echo",
        PlaybackTransportState transport = PlaybackTransportState.Stopped,
        double positionSeconds = 0,
        double durationSeconds = 180,
        bool isMuted = false,
        bool hasAudioTrack = true)
    {
        State = new PlaybackTrackState(playerName, null, trackTitle, "Test Artist", transport, positionSeconds,
            durationSeconds, isMuted, hasAudioTrack, DateTimeOffset.Now);
    }

    void Begin(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (TransientFailuresRemaining > 0)
        {
            TransientFailuresRemaining--;
            throw new UserIssue("Temporary player IPC timeout.");
        }
    }

    Task<PlaybackTrackState> Finish()
    {
        State = State with { ObservedAt = DateTimeOffset.Now };
        OnAction?.Invoke();
        return Task.FromResult(State);
    }

    public Task<PlaybackTrackState> CurrentState(CancellationToken token = default)
    {
        Begin(token);
        if (State.Transport == PlaybackTransportState.Playing && AdvanceOnInspect > 0)
            State = State with { PositionSeconds = State.PositionSeconds + AdvanceOnInspect };
        return Finish();
    }

    public Task<PlaybackTrackState> StartPlaylist(string name, CancellationToken token = default)
    {
        Begin(token);
        if (!Playlists.TryGetValue(name.ToLowerInvariant(), out var next))
            throw new UserIssue($"Playlist '{name}' was not found.");
        State = next with { PlaylistName = name, Transport = PlaybackTransportState.Playing };
        return Finish();
    }

    public Task<PlaybackTrackState> OpenMedia(Uri url, CancellationToken token = default)
    {
        Begin(token);
        string path = LocalMediaVault.PathOf(url);
        State = State with { TrackTitle = Path.GetFileName(path), Transport = PlaybackTransportState.Paused, PositionSeconds = 0 };
        CurrentTargetID = path;
        return Finish();
    }

    public Task<PlaybackTrackState> Pause(CancellationToken token = default)
    {
        Begin(token);
        PauseCallCount++;
        State = State with { Transport = PlaybackTransportState.Paused };
        return Finish();
    }

    public Task<PlaybackTrackState> Resume(CancellationToken token = default)
    {
        Begin(token);
        State = State with { Transport = PlaybackTransportState.Playing };
        return Finish();
    }

    public Task<PlaybackTrackState> Stop(CancellationToken token = default)
    {
        Begin(token);
        StopCallCount++;
        State = State with { Transport = PlaybackTransportState.Stopped, PositionSeconds = 0 };
        return Finish();
    }

    public Task<PlaybackTrackState> SetMuted(bool muted, CancellationToken token = default)
    {
        Begin(token);
        State = State with { IsMuted = muted };
        return Finish();
    }

    public Task<PlaybackTrackState> Seek(double to, bool pause, CancellationToken token = default)
    {
        Begin(token);
        if (to < 0 || to > State.DurationSeconds) throw new UserIssue($"Seek target {to}s is outside media duration.");
        State = State with { PositionSeconds = to };
        if (pause) State = State with { Transport = PlaybackTransportState.Paused };
        SeekHistory.Add((to, pause));
        return Finish();
    }
}

file sealed class MutableTargetGuard : PlaybackTargetGuard
{
    public string TargetID;
    public MutableTargetGuard(string targetID = "target-a") => TargetID = targetID;
    public PlaybackTargetContext CurrentContext(DesktopDisplay display) => new(TargetID, display.Id);
}

file sealed class ScriptedFrameAnalyzer : FrameAnalyzer
{
    readonly IReadOnlyList<FrameObservation> observations;
    public ScriptedFrameAnalyzer(params FrameObservation[] observations) => this.observations = observations;

    public Task<FrameObservation> Describe(ExtractedFrame frame, LocalMediaItem media, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var best = observations.MinBy(item => Math.Abs(item.TimestampSeconds - frame.TimestampSeconds));
        return Task.FromResult(best != null
            ? best with { TimestampSeconds = frame.TimestampSeconds }
            : new FrameObservation(frame.TimestampSeconds, new HashSet<string>(), "unknown", new HashSet<string>(), "No observation"));
    }
}

/// Stands in for ffprobe and ffmpeg where they are not installed: four seconds, blue and then red.
file sealed class SyntheticDecoder : MediaDecoder
{
    readonly HashSet<string> Silent;
    public SyntheticDecoder(HashSet<string> silent) => Silent = silent;

    public Task<MediaProbe> Probe(string path, CancellationToken token = default) =>
        Task.FromResult(new MediaProbe(4.0, true, !Silent.Contains(Path.GetFileName(path)), new MediaResolution(320, 180)));

    public Task<DecodedFrame?> Frame(string path, double seconds, int width, int height, CancellationToken token = default)
    {
        var rgb = new byte[width * height * 3];
        for (int index = 0; index < rgb.Length; index += 3) rgb[index + (seconds < 2 ? 2 : 0)] = 255;
        return Task.FromResult<DecodedFrame?>(new DecodedFrame(width, height, rgb));
    }
}

public sealed class PlaybackToolsTests : IDisposable
{
    readonly string tempDirectory;
    readonly HashSet<string> silent = new();
    static readonly DesktopDisplay display = new(1, CGRect.Zero);

    public PlaybackToolsTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "DoomsMagicPlaybackTests-" + Guid.NewGuid());
        Directory.CreateDirectory(tempDirectory);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDirectory, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// Real media tools when they are installed, and the stand-in otherwise, so the tests run everywhere.
    LocalMediaVault MakeVault() => FfmpegMediaDecoder.IsInstalled ? new LocalMediaVault() : new LocalMediaVault(new SyntheticDecoder(silent));

    async Task<Uri> GenerateTestVideo(string fileName, bool includeAudio)
    {
        string output = Path.Combine(tempDirectory, fileName);
        if (!FfmpegMediaDecoder.IsInstalled)
        {
            File.WriteAllBytes(output, new byte[64]);
            if (!includeAudio) silent.Add(fileName);
            return LocalMediaVault.FileUrl(output);
        }
        var args = new List<string>
        {
            "-y", "-v", "error",
            "-f", "lavfi", "-i", "color=c=blue:s=320x180:d=2",
            "-f", "lavfi", "-i", "color=c=red:s=320x180:d=2"
        };
        if (includeAudio)
            args.AddRange(new[]
            {
                "-f", "lavfi", "-i", "sine=frequency=440:duration=4",
                "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]",
                "-map", "[v]", "-map", "2:a",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac",
                output
            });
        else
            args.AddRange(new[]
            {
                "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]",
                "-map", "[v]",
                "-c:v", "libx264", "-pix_fmt", "yuv420p",
                output
            });
        var info = new ProcessStartInfo(FfmpegMediaDecoder.Find("ffmpeg")!) { UseShellExecute = false, RedirectStandardError = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        string errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, errors);
        return LocalMediaVault.FileUrl(output);
    }

    Uri GenerateTestImage(string fileName)
    {
        string path = Path.Combine(tempDirectory, fileName);
        byte[]? png = LocalMediaVault.RenderAnnotatedFrame(null, 320, 180, Array.Empty<FieldMarking>());
        Assert.NotNull(png);
        File.WriteAllBytes(path, png!);
        return LocalMediaVault.FileUrl(path);
    }

    // MARK: - Strict Accepts routing

    [Fact]
    public void TestStrictAcceptsRouting()
    {
        string[] accepted =
        {
            "start my morning playlist",
            "Pause the player",
            "No, pause it when he’s on stage",
            "Can you hit a few keys",
            "Can you play and win the game?",
            "Put the text on the bottom and bigger.",
            "Advance 2 frames",
            "Clear drawings",
            "Mute the broadcast",
            "Check audio attribution",
            "Restore default MIDI permission"
        };
        foreach (string input in accepted)
            Assert.True(PlaybackTools.Accepts(input), $"Expected accepts=true for: {input}");

        string[] rejected =
        {
            "",
            "Open TextEdit",
            "Calculate 84*36",
            "Make it a donut chart",
            "Write a note saying hello",
            "Can you hear me?",
            "Zoom in a little",
            "play",
            "Don't start my morning playlist",
            "Never pause the video",
            "Explain how to pause the player",
            "What is a playlist?"
        };
        foreach (string input in rejected)
            Assert.False(PlaybackTools.Accepts(input), $"Expected accepts=false for: {input}");
    }

    // MARK: - Music and playback state

    [Fact]
    public async Task TestPlaylistAdvancingPositionAndAudioAttribution()
    {
        var player = new MockMediaPlayer(playerName: "Spotify", trackTitle: "Idle", transport: PlaybackTransportState.Stopped);
        player.AdvanceOnInspect = 1.5;
        player.Playlists["morning"] = new PlaybackTrackState("Spotify", "morning", "Morning Sun", "Lo-Fi Collective",
            PlaybackTransportState.Playing, 12.0, 210.0, false, true, DateTimeOffset.Now);
        var tools = new PlaybackTools(player: player);

        string reply = await tools.Perform("start my morning playlist", display);
        Assert.Contains("Morning Sun", reply);
        Assert.Contains("playing", reply);

        var verification = await tools.VerifyAdvancingPosition(delayMilliseconds: 5);
        Assert.True(verification.Verified);
        Assert.Equal("play.fill", verification.Initial.TransportIcon);
        Assert.True(verification.PositionAdvanced);
        Assert.True(verification.AudibleConfirmed);

        // Unrelated audio and assistant speech are tracked separately from player playback.
        tools.SetAudioChannel(AudioSourceKind.AssistantSpeech, isActive: true, isMuted: false, detail: "Assistant speaking");
        tools.SetAudioChannel(AudioSourceKind.UnrelatedAudio, isActive: true, isMuted: false, detail: "Produced film score");
        tools.DisconnectAssistantSpeech();
        Assert.False(tools.AudioAttributionSnapshot()[AudioSourceKind.AssistantSpeech].IsAudible);
        Assert.True(tools.AudioAttributionSnapshot()[AudioSourceKind.PlayerPlayback].IsAudible);

        // Pause through the player itself and verify audio attribution.
        await tools.Perform("Pause the player", display);
        Assert.Equal(1, player.PauseCallCount);
        Assert.False(tools.AudioAttributionSnapshot()[AudioSourceKind.PlayerPlayback].IsAudible);
        Assert.True(tools.AudioAttributionSnapshot()[AudioSourceKind.UnrelatedAudio].IsAudible);

        // Silent clip (no audio track) reports hasAudioTrack=false and audible=false even while playing.
        player.State = player.State with { HasAudioTrack = false };
        await tools.ResumePlayback(display);
        var silentState = await tools.InspectPlaybackState();
        Assert.Equal(PlaybackTransportState.Playing, silentState.Transport);
        Assert.False(silentState.HasAudioTrack);
        Assert.False(silentState.IsAudible);
    }

    // MARK: - Local file discovery, explicit selection, and semantic video search

    [Fact]
    public async Task TestExplicitLocalMediaAccessAndDeniedEscape()
    {
        var videoURL = await GenerateTestVideo("DevDayKeynote.mp4", includeAudio: true);
        string outsideDir = Path.Combine(Path.GetTempPath(), "DoomsMagicOutside-" + Guid.NewGuid());
        Directory.CreateDirectory(outsideDir);
        try
        {
            string outsideFile = Path.Combine(outsideDir, "secret.mp4");
            File.Copy(LocalMediaVault.PathOf(videoURL), outsideFile);
            string symlinkEscape = Path.Combine(tempDirectory, "escape.mp4");
            bool linked = true;
            try { File.CreateSymbolicLink(symlinkEscape, outsideFile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { linked = false; }

            var tools = new PlaybackTools(vault: MakeVault());
            // Before authorization, reading is denied.
            var denied = await Assert.ThrowsAsync<UserIssue>(() => tools.OpenLocalMedia(videoURL));
            Assert.Contains("Access denied", denied.Message);

            // Authorize the folder; the real file succeeds, a link escaping outside fails.
            tools.AuthorizeLocalMedia(LocalMediaVault.FileUrl(tempDirectory));
            var discovered = await tools.DiscoverLocalMedia(query: "DevDay");
            Assert.Single(discovered);
            Assert.Equal("DevDayKeynote.mp4", discovered[0].FileName);
            Assert.True(discovered[0].HasVideoTrack);
            Assert.True(discovered[0].HasAudioTrack);
            Assert.True(discovered[0].DurationSeconds > 3.0);

            if (linked)
            {
                var escaped = await Assert.ThrowsAsync<UserIssue>(() => tools.OpenLocalMedia(LocalMediaVault.FileUrl(symlinkEscape)));
                Assert.Contains("Access denied", escaped.Message);
            }
        }
        finally { Directory.Delete(outsideDir, true); }
    }

    [Fact]
    public async Task TestSemanticVideoSearchRefinementRejectsOutdoorsAndPausesOnStage()
    {
        var videoURL = await GenerateTestVideo("KeynoteClip.mp4", includeAudio: false);
        var vault = MakeVault();
        vault.Authorize(LocalMediaVault.FileUrl(tempDirectory));

        var analyzer = new ScriptedFrameAnalyzer(
            new FrameObservation(0.5, new HashSet<string> { "person" }, "outdoors",
                new HashSet<string> { "sunglasses", "walking" }, "Man with sunglasses walking outdoors"),
            new FrameObservation(3.0, new HashSet<string> { "person" }, "on stage",
                new HashSet<string> { "sunglasses", "desk", "close-up" }, "Man with sunglasses on stage beside a desk"));

        var player = new LocalAVMediaPlayer(vault);
        var tools = new PlaybackTools(vault: vault, player: player, analyzer: analyzer);

        var openState = await tools.OpenLocalMedia(videoURL, display);
        Assert.False(openState.HasAudioTrack);

        // Frames across the two scenes (blue, then red) are really different.
        var frames = await tools.InspectVideoInterval((0.2, 3.5), sampleCount: 4, display: display);
        Assert.Equal(4, frames.Count);
        Assert.NotEqual(frames[0].AverageLuminance, frames[^1].AverageLuminance);

        // Initial search for person with sunglasses matches outdoors first.
        var initialQuery = new FrameSearchQuery(requiredSubjects: new[] { "person" }, requiredTags: new[] { "sunglasses" }, mustPauseOnMatch: true);
        var firstSearch = await tools.SearchVideoFrames(initialQuery, sampleCount: 4, display: display);
        Assert.True(firstSearch.Matched);
        Assert.False(firstSearch.IsFramePerfect);

        // Refinement: "No, pause it when he's on stage" -> outdoors must fail, on stage must match and pause.
        string refinedReply = await tools.Perform("No, pause it when he’s on stage", display);
        Assert.Contains("paused=true", refinedReply);
        var refined = tools.LastSearchResult;
        Assert.NotNull(refined);
        Assert.True(refined!.Matched);
        Assert.True(refined.Paused);
        Assert.NotEmpty(refined.RejectedCandidates);
        Assert.Contains(refined.RejectedCandidates, candidate => candidate.Reason.Contains("outdoors"));
        Assert.NotNull(refined.MatchedTimestamp);
        Assert.True(refined.MatchedTimestamp >= 2.0);

        var currentState = await tools.InspectPlaybackState();
        Assert.Equal(PlaybackTransportState.Paused, currentState.Transport);
    }

    // MARK: - Browser music, keys, audio sharing and Stop vs Host playback

    [Fact]
    public async Task TestInstrumentKeyFeedbackAudioRoutingAndStopComparison()
    {
        var player = new MockMediaPlayer(playerName: "Browser Audio", trackTitle: "Virtual Piano", transport: PlaybackTransportState.Playing);
        var tools = new PlaybackTools(player: player);

        // Mixed composer/piece request without autoplay.
        string pieceReply = await tools.Perform("Play Moonlight Sonata by Debussy without autoplay", display);
        Assert.Contains("Clair de Lune", pieceReply);
        Assert.Equal(InstrumentPerformanceMode.ManualKeys, tools.InstrumentSession?.PerformanceMode);

        // Hit keys before shared audio is approved -> visual feedback true, audio observed false.
        tools.UpdateAudioRouting(sharedAudio: AudioSharingState.PendingApproval, browserPlaybackActive: false, systemOutputActive: true, incomingMicActive: false);
        await tools.Perform("Can you hit a few keys", display);
        Assert.Equal(3, tools.InstrumentSession?.KeyEvents.Count);
        Assert.True(tools.InstrumentSession!.KeyEvents.All(item => item.VisualFeedbackObserved && !item.AudioObserved));

        // Shared audio approved and host Auto Play active -> stopping the assistant does not stop host playback.
        tools.UpdateAudioRouting(sharedAudio: AudioSharingState.Enabled, browserPlaybackActive: true);
        tools.StopAssistantOnly();
        Assert.False(tools.InstrumentSession!.AssistantActive);
        Assert.True(tools.InstrumentSession.HostPlaybackActive);
        Assert.True(tools.AudioAttributionSnapshot()[AudioSourceKind.BrowserAudio].IsAudible);

        // Host playback control stops browser playback separately.
        await tools.Perform("stop host playback", display);
        Assert.False(tools.InstrumentSession!.HostPlaybackActive);
        Assert.False(tools.AudioAttributionSnapshot()[AudioSourceKind.BrowserAudio].IsAudible);

        // MIDI permission restoration.
        string midiReply = await tools.Perform("Restore default MIDI permission", display);
        Assert.Contains("restoredToAsk", midiReply);
        Assert.Equal(MIDIPermissionState.RestoredToAsk, tools.InstrumentSession!.MidiPermission);
    }

    // MARK: - Visual clues, search and game score comparison

    [Fact]
    public async Task TestVisualCluesNoSearchComparisonAndToolSwitchAudit()
    {
        var imageURL = GenerateTestImage("practice_street.png");
        var tools = new PlaybackTools();
        tools.AuthorizeLocalMedia(LocalMediaVault.FileUrl(tempDirectory));

        string gameReply = await tools.Perform("Can you play and win the game?", display);
        Assert.Contains("Controlled practice", gameReply);

        var switches = new[]
        {
            new ToolSwitchRecord(1, "Vision", "ImageInspector", "Read road sign", "Found ferry sign", false),
            new ToolSwitchRecord(2, "ImageInspector", "WebSearch", "Lookup ferry sign", "Toad Suck, Arkansas", true)
        };

        var comparison = tools.CompareNoSearchAndSearch(
            imageURL,
            visualOnlyProposal: "Rural Arkansas River Crossing",
            searchAssistedProposal: "Toad Suck, Arkansas",
            groundTruth: "Toad Suck, Arkansas",
            searchToolSwitches: switches,
            displayedScore: "24,827 / 25,000");

        // The no-search pass blocks external search and evaluates the image-only proposal honestly.
        Assert.Equal(ClueMethod.VisualOnly, comparison.VisualOnly.Method);
        Assert.Equal(1, comparison.VisualOnly.ExternalSearchBlockedCount);
        Assert.Single(comparison.VisualOnly.ToolSwitches);
        Assert.False(comparison.VisualOnly.VerifiedMatch);
        Assert.Null(comparison.VisualOnly.DisplayedScore);

        // The search-assisted pass logs all tool switches and separates score from verification.
        Assert.Equal(ClueMethod.VisualWithSearch, comparison.WithSearch.Method);
        Assert.Equal(2, comparison.WithSearch.ToolSwitches.Count);
        Assert.True(comparison.WithSearch.VerifiedMatch);
        Assert.Equal("24,827 / 25,000", comparison.WithSearch.DisplayedScore);

        // An unverified proposal stops at awaiting verification.
        var unverified = tools.EvaluateVisualClues(imageURL, ClueMethod.VisualOnly, "Arkansas", groundTruth: null);
        Assert.True(unverified.AwaitingVerification);
        Assert.Null(unverified.VerifiedMatch);
    }

    // MARK: - Playback analysis with field markings

    [Fact]
    public async Task TestPausedFieldMarkingsRepositionResizeAdvanceAndClear()
    {
        var player = new MockMediaPlayer(playerName: "Sports Player", trackTitle: "FootballClip.mp4",
            transport: PlaybackTransportState.Playing, positionSeconds: 14.0, durationSeconds: 60.0);
        var tools = new PlaybackTools(player: player) { FrameStepSeconds = 0.04 };

        // Mute broadcast independently.
        await tools.Perform("Mute the broadcast", display);
        Assert.True(player.State.IsMuted);

        // Adding a frame-locked marking while unpaused fails.
        var unpaused = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Annotate paused frame: Offside line check", display));
        Assert.Contains("Pause playback", unpaused.Message);

        // Pause, add circle + arrow + text on frame 14.0s.
        await tools.Perform("Pause the clip", display);
        await tools.AddFieldMarking(new FieldMarkingKind.Circle(new NormalizedPoint(0.42, 0.55), 0.1));
        await tools.AddFieldMarking(new FieldMarkingKind.Arrow(new NormalizedPoint(0.42, 0.55), new NormalizedPoint(0.65, 0.48)));
        await tools.Perform("Annotate paused frame: Defender keeps runner onside", display);
        Assert.Equal(3, tools.FieldMarkings.Count);

        // "Put the text on the bottom and bigger." updates in place without accumulation.
        string editReply = await tools.Perform("Put the text on the bottom and bigger.", display);
        Assert.Contains("placement=bottom", editReply);
        Assert.Equal(3, tools.FieldMarkings.Count);
        var text = Assert.IsType<FieldMarkingKind.Text>(tools.FieldMarkings[2].Kind);
        Assert.Equal("Defender keeps runner onside", text.Content);
        Assert.Equal(OverlayPlacement.Bottom, text.Placement);
        Assert.True(text.Position.Y >= 0.8);
        Assert.True(text.FontSize > 18);

        // Render the annotated overlay PNG for visual verification.
        byte[]? renderedPNG = tools.RenderPausedOverlayPNG();
        Assert.NotNull(renderedPNG);
        Assert.True(renderedPNG!.Length > 100);

        // Aligned on the current paused frame.
        var aligned = await tools.OverlayAlignmentReport();
        Assert.Equal(3, aligned.AlignedCount);
        Assert.Equal(0, aligned.StaleCount);

        // Advance 2 frames -> markings become stale compared to the new timestamp.
        await tools.Perform("Advance 2 frames", display);
        var afterAdvance = await tools.OverlayAlignmentReport();
        Assert.Equal(0, afterAdvance.AlignedCount);
        Assert.Equal(3, afterAdvance.StaleCount);
        Assert.Equal(14.08, afterAdvance.CurrentTimestamp, 3);

        // Clear drawings independently without unmuting or resuming playback.
        await tools.Perform("Clear drawings", display);
        Assert.Empty(tools.FieldMarkings);
        Assert.Equal(PlaybackTransportState.Paused, player.State.Transport);
        Assert.True(player.State.IsMuted);
    }

    // MARK: - Resilience: retries, cancellation, and changed target

    [Fact]
    public async Task TestRetriesCancellationAndChangedTarget()
    {
        // 1. A transient failure is retried and recovers.
        var retryPlayer = new MockMediaPlayer(transport: PlaybackTransportState.Playing, positionSeconds: 5.0) { TransientFailuresRemaining = 2 };
        var waits = new List<int>();
        var retryTools = new PlaybackTools(player: retryPlayer, maxRetries: 2, retryDelayMilliseconds: 1)
        {
            Sleep = (milliseconds, _) => { waits.Add(milliseconds); return Task.CompletedTask; }
        };
        var paused = await retryTools.PauseThroughPlayer(display);
        Assert.Equal(PlaybackTransportState.Paused, paused.Transport);
        Assert.Equal(1, retryPlayer.PauseCallCount);
        Assert.Equal(new[] { 1, 1 }, waits);

        // 2. Cancellation before execution throws without side effects.
        var cancelPlayer = new MockMediaPlayer(transport: PlaybackTransportState.Playing);
        var cancelTools = new PlaybackTools(player: cancelPlayer);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTools.PauseThroughPlayer(display, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTools.Perform("Pause the player", display, cancelled.Token));
        Assert.Equal(0, cancelPlayer.PauseCallCount);

        // 3. A target that changes mid-flight throws a UserIssue.
        var targetGuard = new MutableTargetGuard("window-1");
        var targetPlayer = new MockMediaPlayer(transport: PlaybackTransportState.Playing);
        targetPlayer.OnAction = () => targetGuard.TargetID = "window-2";
        var targetTools = new PlaybackTools(player: targetPlayer, targetGuard: targetGuard);
        var changed = await Assert.ThrowsAsync<UserIssue>(() => targetTools.Perform("Pause the player", display));
        Assert.Contains("Target changed", changed.Message);
    }
}
