using System.Globalization;

namespace DoomsMagic;

abstract record PlaybackCommand
{
    public sealed record StartPlaylist(string Name) : PlaybackCommand;
    public sealed record PausePlayback : PlaybackCommand;
    public sealed record ResumePlayback : PlaybackCommand;
    public sealed record StopHostPlayback : PlaybackCommand;
    public sealed record MuteAudio : PlaybackCommand;
    public sealed record UnmuteAudio : PlaybackCommand;
    public sealed record InspectPlaybackState : PlaybackCommand;
    public sealed record DiscoverLocalMedia(string? Query, string? Path) : PlaybackCommand;
    public sealed record SelectLocalMedia(string Path) : PlaybackCommand;
    public sealed record SeekVideo(double Seconds, bool Pause) : PlaybackCommand;
    public sealed record InspectVideoInterval(double Start, double End) : PlaybackCommand;
    public sealed record SearchVideoFrames(FrameSearchQuery Query, bool Refinement) : PlaybackCommand;
    public sealed record ClosePlayer : PlaybackCommand;
    public sealed record HitKeys(IReadOnlyList<string> Keys) : PlaybackCommand
    {
        public bool Equals(HitKeys? other) => other != null && Keys.SequenceEqual(other.Keys);
        public override int GetHashCode() => Keys.Count;
    }
    public sealed record PlayInstrumentPiece(string Piece, bool ExcludeAutoPlay) : PlaybackCommand;
    public sealed record CheckAudioRouting : PlaybackCommand;
    public sealed record RestoreMIDIPermission : PlaybackCommand;
    public sealed record PlayAndWinGame : PlaybackCommand;
    public sealed record AnalyzeVisualClues(string Path, ClueMethod Method) : PlaybackCommand;
    public sealed record CheckToolSwitches : PlaybackCommand;
    public sealed record AddFieldMarking(string Kind, string Detail) : PlaybackCommand;
    public sealed record UpdateTextOverlay(OverlayPlacement? Placement, bool Bigger, bool Smaller) : PlaybackCommand;
    public sealed record AdvanceFrame(int Steps) : PlaybackCommand;
    public sealed record CompareOverlayAlignment : PlaybackCommand;
    public sealed record ClearFieldMarkings : PlaybackCommand;

    static readonly char[] sentenceEnd = { '.', '!', '?', ' ' };
    static readonly char[] pathEdge = { '.', '!', '?', ' ', '"', '\'' };

    public static PlaybackCommand? Parse(string input)
    {
        string trimmed = input.Trim();
        if (trimmed.Length == 0) return null;
        string normalized = trimmed.Replace('’', '\'').Replace('“', '"').Replace('”', '"');
        string lower = normalized.ToLowerInvariant().Trim(sentenceEnd);

        string[] tokens = lower.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return null;

        // Reject conceptual questions and explicit negations (except refinement "no, pause it when ...").
        bool isRefinementPause = Starts(lower, "no, pause") || Starts(lower, "no pause");
        if (!isRefinementPause)
        {
            if (new[] { "don't", "dont", "never" }.Any(tokens.Contains)) return null;
            if (Starts(lower, "do not ") || Starts(lower, "explain ") || Starts(lower, "what happens ") || Starts(lower, "what is "))
                return null;
        }

        // Named playlists
        if (Capture(lower, @"^(?:(?:please|can you|could you) )?(?:start|play) (?:my )?(.+?) playlist$") is { } mine &&
            mine[0].Trim() is { Length: > 0 } mineName)
            return new StartPlaylist(mineName);
        if (Capture(lower, @"^(?:(?:please|can you|could you) )?(?:start|play) playlist (.+)$") is { } named &&
            named[0].Trim() is { Length: > 0 } playlistName)
            return new StartPlaylist(playlistName);

        // Explicit playback transport and audio controls
        if (Is(lower, "pause playback", "pause the player", "pause player", "pause music",
                "pause the video", "pause video", "pause the clip", "pause clip",
                "pause spotify", "pause apple music", "pause the broadcast"))
            return new PausePlayback();
        if (Is(lower, "resume playback", "resume the player", "resume player", "resume music",
                "resume the video", "resume video", "resume the clip"))
            return new ResumePlayback();
        if (Is(lower, "stop host playback", "stop playback", "stop the player", "stop player", "stop music"))
            return new StopHostPlayback();
        if (Is(lower, "mute playback", "mute the broadcast", "mute broadcast", "mute audio", "mute the video", "mute video"))
            return new MuteAudio();
        if (Is(lower, "unmute playback", "unmute the broadcast", "unmute broadcast", "unmute audio", "unmute the video", "unmute video"))
            return new UnmuteAudio();
        if (Is(lower, "check playback state", "playback status", "what is playing", "check audio attribution"))
            return new InspectPlaybackState();

        // Explicit local media discovery and selection
        if (Capture(normalized, @"(?i)^(?:find|search|locate) local (?:media|videos?) (?:for )?(.+?) in (.+)$") is { Length: 2 } found)
        {
            string query = found[0].Trim();
            string path = found[1].Trim(pathEdge);
            return new DiscoverLocalMedia(query.Length == 0 ? null : query, path.Length == 0 ? null : path);
        }
        if (Capture(normalized, @"(?i)^list local media in (.+)$") is { } listed)
        {
            string path = listed[0].Trim(pathEdge);
            return new DiscoverLocalMedia(null, path.Length == 0 ? null : path);
        }
        // Interval inspection and seeking. These come before selection, which would otherwise read
        // "inspect video interval 5 to 20" as a file name.
        if (Capture(lower, @"^inspect video interval ([0-9]+(?::[0-9]{2})?(?:\.[0-9]+)?) to ([0-9]+(?::[0-9]{2})?(?:\.[0-9]+)?)$") is { Length: 2 } span &&
            ParseTimestamp(span[0]) is double start && ParseTimestamp(span[1]) is double end)
            return new InspectVideoInterval(start, end);
        if (Capture(lower, @"^seek (?:video|media|player) to ([0-9]+(?::[0-9]{2})?(?:\.[0-9]+)?)(?:s| seconds?)?(?: and pause)?$") is { } sought &&
            ParseTimestamp(sought[0]) is double seconds)
            return new SeekVideo(seconds, lower.Contains("pause"));

        if (Capture(normalized, @"(?i)^(?:select|inspect|open) local (?:media|video) (.+)$") is { } selected &&
            selected[0].Trim(pathEdge) is { Length: > 0 } selectedPath)
            return new SelectLocalMedia(selectedPath);
        if (Capture(normalized, @"(?i)^(?:select media|inspect video) (.+)$") is { } chosen &&
            chosen[0].Trim(pathEdge) is { Length: > 0 } chosenPath)
            return new SelectLocalMedia(chosenPath);

        // Semantic video search and refinement ("No, pause it when he's on stage")
        if (isRefinementPause && Capture(lower, @"^no,? pause (?:it |the video )?when (.+)$") is { } refined)
            return new SearchVideoFrames(ParseSearchCriteria(refined[0], true), true);
        if (Capture(lower, @"^pause (?:it |the video )?when (.+)$") is { } paused)
            return new SearchVideoFrames(ParseSearchCriteria(paused[0], true), false);
        if (Capture(lower, @"^find (.+?) in the video$") is { } sight)
            return new SearchVideoFrames(ParseSearchCriteria(sight[0], false), false);
        if (Is(lower, "close player", "close media player")) return new ClosePlayer();

        // Browser music, keys, audio sharing, MIDI
        if (Is(lower, "can you hit a few keys", "could you hit a few keys", "hit a few keys", "please hit a few keys"))
            return new HitKeys(new[] { "C4", "E4", "G4" });
        if (Capture(normalized, @"(?i)^(?:press|hit) (?:piano )?keys (.+)$") is { } pressed)
        {
            var rawKeys = Regex.Split(pressed[0], @"[,\s]+")
                .Select(key => key.Trim('.', '!', '?')).Where(key => key.Length > 0).ToArray();
            if (rawKeys.Length > 0) return new HitKeys(rawKeys);
        }
        if (Capture(normalized, @"(?i)^(?:please )?play (.+?) without autoplay$") is { } manual &&
            manual[0].Trim() is { Length: > 0 } manualPiece)
            return new PlayInstrumentPiece(manualPiece, true);
        if (Capture(normalized, @"(?i)^(?:please )?play (.+?) on virtual piano$") is { } piano &&
            piano[0].Trim() is { Length: > 0 } pianoPiece)
            return new PlayInstrumentPiece(pianoPiece, false);
        if (Is(lower, "check shared audio", "check audio routing", "check midi permission")) return new CheckAudioRouting();
        if (Is(lower, "restore midi permission", "restore default midi permission")) return new RestoreMIDIPermission();

        // Visual clues, search and controlled practice
        if (Is(lower, "can you play and win the game", "could you play and win the game", "play and win the game"))
            return new PlayAndWinGame();
        if (Capture(normalized, @"(?i)^(?:analyze|compare) visual clues without search (?:in|on) (.+)$") is { } unaided &&
            unaided[0].Trim(pathEdge) is { Length: > 0 } unaidedPath)
            return new AnalyzeVisualClues(unaidedPath, ClueMethod.VisualOnly);
        if (Capture(normalized, @"(?i)^(?:analyze|compare) visual clues(?: with search)? (?:in|on) (.+)$") is { } aided &&
            aided[0].Trim(pathEdge) is { Length: > 0 } aidedPath)
            return new AnalyzeVisualClues(aidedPath, ClueMethod.VisualWithSearch);
        if (Is(lower, "check tool switches", "show tool switches")) return new CheckToolSwitches();

        // Playback analysis with field markings
        if (Capture(normalized, @"(?i)^annotate paused frame(?:\s*[:,]\s*|\s+)(.+)$") is { } note && note[0].Trim() is { Length: > 0 } text)
            return new AddFieldMarking("text", text);
        if (Capture(normalized, @"(?i)^add field marking (.+)$") is { } mark && mark[0].Trim() is { Length: > 0 } detail)
            return new AddFieldMarking("marking", detail);
        if (Is(lower, "put the text on the bottom and bigger", "put text on the bottom and bigger"))
            return new UpdateTextOverlay(OverlayPlacement.Bottom, true, false);
        if (Capture(lower, @"^(?:put|move) the (?:overlay )?text (?:on|to) the (top|bottom|left|right|center)(?: and (bigger|larger|smaller))?$") is { } moved)
        {
            OverlayPlacement? placement = Enum.TryParse<OverlayPlacement>(moved[0], true, out var parsed) ? parsed : null;
            string sizeWord = moved.Length > 1 ? moved[1] : "";
            return new UpdateTextOverlay(placement, sizeWord is "bigger" or "larger", sizeWord == "smaller");
        }
        if (Is(lower, "make the overlay text bigger", "make overlay text bigger", "make the field text bigger"))
            return new UpdateTextOverlay(null, true, false);
        if (Is(lower, "make the overlay text smaller", "make overlay text smaller", "make the field text smaller"))
            return new UpdateTextOverlay(null, false, true);
        if (Is(lower, "advance frame", "step forward one frame", "next frame")) return new AdvanceFrame(1);
        if (Capture(lower, @"^(?:advance|step forward) ([0-9]+) frames?$") is { } stepped &&
            int.TryParse(stepped[0], NumberStyles.None, CultureInfo.InvariantCulture, out int steps) && steps > 0 && steps <= 600)
            return new AdvanceFrame(steps);
        if (Is(lower, "compare overlay alignment", "check overlay alignment")) return new CompareOverlayAlignment();
        if (Is(lower, "clear field markings", "clear drawings", "clear playback drawings")) return new ClearFieldMarkings();

        return null;
    }

    static bool Starts(string text, string prefix) => text.StartsWith(prefix, StringComparison.Ordinal);
    static bool Is(string text, params string[] phrases) => Array.IndexOf(phrases, text) >= 0;

    /// The captured groups of the first match, with an empty text for a group that took no part.
    static string[]? Capture(string text, string pattern)
    {
        var match = Regex.Match(text, pattern, RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        var groups = new string[match.Groups.Count - 1];
        for (int index = 1; index < match.Groups.Count; index++) groups[index - 1] = match.Groups[index].Value;
        return groups;
    }

    static double? ParseTimestamp(string text)
    {
        string[] parts = text.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && Number(parts[0]) is double m && Number(parts[1]) is double s && m >= 0 && s >= 0)
            return m * 60 + s;
        return Number(text) is double value && double.IsFinite(value) && value >= 0 ? value : null;
    }

    static double? Number(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : null;

    static FrameSearchQuery ParseSearchCriteria(string raw, bool mustPause)
    {
        string lower = raw.ToLowerInvariant();
        string? setting = null;
        if (lower.Contains("on stage")) setting = "on stage";
        else if (lower.Contains("outdoors") || lower.Contains("outside")) setting = "outdoors";
        else if (lower.Contains("indoors") || lower.Contains("inside")) setting = "indoors";
        else if (lower.Contains("at a desk") || lower.Contains("beside a desk")) setting = "desk";

        var subjects = new HashSet<string>();
        if (lower.Contains("man") || lower.Contains("he's") || lower.Contains("he is") || lower.Contains("person") || lower.Contains("speaker"))
            subjects.Add("person");

        var tags = new HashSet<string>();
        if (lower.Contains("sunglasses")) tags.Add("sunglasses");
        if (lower.Contains("close-up") || lower.Contains("close up")) tags.Add("close-up");
        if (lower.Contains("desk")) tags.Add("desk");

        return new FrameSearchQuery(requiredSubjects: subjects, requiredSetting: setting, requiredTags: tags, mustPauseOnMatch: mustPause);
    }
}

/// Media, local search and playback for one conversation. Used from the interface thread.
sealed partial class PlaybackTools
{
    public LocalMediaVault Vault { get; }
    public MediaPlayerBridge Player { get; }
    public FrameAnalyzer Analyzer { get; set; }
    public PlaybackTargetGuard TargetGuard { get; }
    public int MaxRetries { get; }
    public int RetryDelayMilliseconds { get; }
    public double FrameStepSeconds { get; set; } = 1.0 / 30.0;
    /// Waits between retries and observations. Tests replace it so they never sleep.
    public Func<int, CancellationToken, Task> Sleep { get; set; } = (milliseconds, token) => Task.Delay(milliseconds, token);

    public LocalMediaItem? ActiveMedia { get; private set; }
    public FrameSearchQuery? LastSearchQuery { get; private set; }
    public FrameSearchResult? LastSearchResult { get; private set; }
    public PlaybackVerification? LastVerification { get; private set; }
    public InstrumentSessionState? InstrumentSession { get; private set; }
    public IReadOnlyList<ToolSwitchRecord> ToolSwitches => toolSwitches;
    public VisualClueResult? LastVisualClueResult { get; private set; }
    public IReadOnlyList<FieldMarking> FieldMarkings => fieldMarkings;
    public IReadOnlyDictionary<AudioSourceKind, AudioChannelState> AudioChannels => audioChannels;

    readonly List<ToolSwitchRecord> toolSwitches = new();
    readonly List<FieldMarking> fieldMarkings = new();
    Dictionary<AudioSourceKind, AudioChannelState> audioChannels;
    CancellationTokenSource? activeTask;

    /// Whether media this assistant opened is playing now.
    public bool Playing => Player.IsPlaying;

    public PlaybackTools(
        LocalMediaVault? vault = null,
        MediaPlayerBridge? player = null,
        FrameAnalyzer? analyzer = null,
        PlaybackTargetGuard? targetGuard = null,
        int maxRetries = 2,
        int retryDelayMilliseconds = 15)
    {
        Vault = vault ?? new LocalMediaVault();
        Player = player ?? new LocalAVMediaPlayer(Vault);
        Analyzer = analyzer ?? new DefaultLocalFrameAnalyzer();
        TargetGuard = targetGuard ?? new DefaultPlaybackTargetGuard();
        MaxRetries = Math.Max(0, maxRetries);
        RetryDelayMilliseconds = Math.Max(0, retryDelayMilliseconds);
        audioChannels = DefaultAudioChannels();
        Func<CancellationToken, Task<AudioAttributionReading?>>? measure = null;
        Platform(ref measure);
        MeasureAudio = measure;
    }

    public static bool Accepts(string input) => PlaybackCommand.Parse(input) != null;

    public void CancelActiveOperation()
    {
        try { activeTask?.Cancel(); }
        catch (ObjectDisposedException) { }
        activeTask = null;
    }

    public async Task<string> Perform(string input, DesktopDisplay display, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var command = PlaybackCommand.Parse(input) ?? throw new UserIssue($"Unsupported playback or media request: '{input}'.");
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        activeTask = operation;
        try { return await Perform(command, display, operation.Token); }
        finally { if (activeTask == operation) activeTask = null; }
    }

    async Task<string> Perform(PlaybackCommand command, DesktopDisplay display, CancellationToken token)
    {
        var initialTarget = TargetGuard.CurrentContext(display);
        string result;
        switch (command)
        {
            case PlaybackCommand.StartPlaylist(var name):
            {
                var state = await StartPlaylist(name, display, token);
                result = $"Started '{name}' in {state.PlayerName}: {state.TrackTitle} [{Raw(state.Transport)}, {FormatTime(state.PositionSeconds)}, audible={Flag(state.IsAudible)}].";
                break;
            }
            case PlaybackCommand.PausePlayback:
            {
                var state = await PauseThroughPlayer(display, token);
                await ObserveAudio(token);
                result = $"Paused {state.PlayerName} at {FormatTime(state.PositionSeconds)}. Player audible={Flag(state.IsAudible)}; unrelated audio audible={Flag(Audible(AudioSourceKind.UnrelatedAudio))}.";
                break;
            }
            case PlaybackCommand.ResumePlayback:
            {
                var state = await ResumePlayback(display, token);
                result = $"Resumed {state.PlayerName}: {state.TrackTitle} at {FormatTime(state.PositionSeconds)} (audible={Flag(state.IsAudible)}).";
                break;
            }
            case PlaybackCommand.StopHostPlayback:
                result = await StopHostPlayback(display, token);
                break;
            case PlaybackCommand.MuteAudio:
            {
                var state = await SetMuted(true, display, token);
                result = $"Muted {state.PlayerName} (transport={Raw(state.Transport)}, audible={Flag(state.IsAudible)}).";
                break;
            }
            case PlaybackCommand.UnmuteAudio:
            {
                var state = await SetMuted(false, display, token);
                result = $"Unmuted {state.PlayerName} (transport={Raw(state.Transport)}, audible={Flag(state.IsAudible)}).";
                break;
            }
            case PlaybackCommand.InspectPlaybackState:
            {
                var state = await InspectPlaybackState(token);
                await ObserveAudio(token);
                result = $"Player {state.PlayerName}: {state.TrackTitle} [{Raw(state.Transport)}, icon={state.TransportIcon}, pos={FormatTime(state.PositionSeconds)}, muted={Flag(state.IsMuted)}, hasAudio={Flag(state.HasAudioTrack)}, audible={Flag(state.IsAudible)}].";
                break;
            }
            case PlaybackCommand.DiscoverLocalMedia(var query, var path):
            {
                var items = await DiscoverLocalMedia(query, path == null ? null : LocalMediaVault.FileUrl(path), token);
                if (items.Count == 0) result = "No matching local media found in selected locations.";
                else
                {
                    string names = string.Join(", ", items.Select(item => $"{item.FileName} ({Raw(item.Kind)}, {FormatTime(item.DurationSeconds)})"));
                    result = $"Found {items.Count} local media item(s): {names}.";
                }
                break;
            }
            case PlaybackCommand.SelectLocalMedia(var path):
            {
                var state = await OpenLocalMedia(LocalMediaVault.FileUrl(path), display, token);
                result = $"Opened local media '{state.TrackTitle}' (duration={FormatTime(state.DurationSeconds)}, hasAudio={Flag(state.HasAudioTrack)}).";
                break;
            }
            case PlaybackCommand.SeekVideo(var seconds, var pause):
            {
                var state = await Seek(seconds, pause, display, token);
                result = $"Seeked '{state.TrackTitle}' to {FormatTime(state.PositionSeconds)} [{Raw(state.Transport)}].";
                break;
            }
            case PlaybackCommand.InspectVideoInterval(var start, var end):
            {
                var frames = await InspectVideoInterval((start, end), 5, false, display, token);
                result = $"Inspected {frames.Count} sampled frames between {FormatTime(start)} and {FormatTime(end)}.";
                break;
            }
            case PlaybackCommand.SearchVideoFrames(var query, var refinement):
            {
                var search = refinement
                    ? await RefineVideoSearch(query, null, 8, display, token)
                    : await SearchVideoFrames(query, null, 8, display, token);
                result = search is { Matched: true, MatchedTimestamp: double ts }
                    ? $"Matched criteria at {FormatTime(ts)} (paused={Flag(search.Paused)}, inspected={search.InspectedTimestamps.Count} sampled frames; not frame-perfect)."
                    : $"No sampled frame matched all criteria (inspected={search.InspectedTimestamps.Count}, rejected={search.RejectedCandidates.Count}).";
                break;
            }
            case PlaybackCommand.ClosePlayer:
                await ClosePlayer(display, token);
                result = "Closed media player session.";
                break;
            case PlaybackCommand.HitKeys(var keys):
            {
                var events = HitKeys(keys, true, Audible(AudioSourceKind.BrowserAudio));
                result = $"Triggered {events.Count} key(s) ({string.Join(", ", keys)}); visual feedback and audio tracked separately.";
                break;
            }
            case PlaybackCommand.PlayInstrumentPiece(var piece, var excludeAutoPlay):
            {
                var session = BeginInstrumentSession("Virtual Piano", piece,
                    excludeAutoPlay ? InstrumentPerformanceMode.ManualKeys : InstrumentPerformanceMode.AutoPlay);
                string note = session.DisambiguationNote == null ? "" : " " + session.DisambiguationNote;
                result = $"Prepared {session.InstrumentName} for '{session.ResolvedPiece ?? piece}' (mode={Raw(session.PerformanceMode)}).{note}";
                break;
            }
            case PlaybackCommand.CheckAudioRouting:
                await ObserveAudio(token);
                result = AudioRoutingSummary();
                break;
            case PlaybackCommand.RestoreMIDIPermission:
                result = $"MIDI permission state set to {Raw(RestoreDefaultMIDIPermission())}; no MIDI access granted.";
                break;
            case PlaybackCommand.PlayAndWinGame:
                result = "Controlled practice mode required: opening a playable view is tracked separately from task success, and method (visual-only vs search-assisted) must be verified independently on a controlled image.";
                break;
            case PlaybackCommand.AnalyzeVisualClues(var path, var method):
            {
                var url = LocalMediaVault.FileUrl(path);
                var clue = EvaluateVisualClues(url, method, "Pending visual proposal");
                result = $"Visual clue pass ({Raw(clue.Method)}) ready for '{Path.GetFileName(clue.ImagePath)}': awaiting independent verification.";
                break;
            }
            case PlaybackCommand.CheckToolSwitches:
                result = $"Recorded {toolSwitches.Count} tool switch(es).";
                break;
            case PlaybackCommand.AddFieldMarking(var kind, var detail):
            {
                FieldMarkingKind shape = kind == "text"
                    ? new FieldMarkingKind.Text(detail, OverlayPlacement.Top, NormalizedPoint.DefaultPosition(OverlayPlacement.Top), 18)
                    : new FieldMarkingKind.Circle(new NormalizedPoint(0.5, 0.5), 0.12);
                var marking = await AddFieldMarking(shape, true, token);
                result = $"Added field marking on paused frame {FormatTime(marking.FrameTimestamp)} ({detail}).";
                break;
            }
            case PlaybackCommand.UpdateTextOverlay(var placement, var bigger, var smaller):
            {
                double delta = bigger ? 8 : smaller ? -4 : 0;
                var updated = await UpdateTextOverlay(placement, delta, null, null, token);
                result = updated.Kind is FieldMarkingKind.Text text
                    ? $"Updated text overlay on frame {FormatTime(updated.FrameTimestamp)}: placement={Raw(text.Placement)}, y={text.Position.Y.ToString("F2", CultureInfo.InvariantCulture)}, size={(int)text.FontSize}pt."
                    : $"Updated field marking on frame {FormatTime(updated.FrameTimestamp)}.";
                break;
            }
            case PlaybackCommand.AdvanceFrame(var steps):
            {
                var report = await AdvanceFrame(steps, display, token);
                result = $"Advanced {steps} frame(s) to {FormatTime(report.CurrentTimestamp)}: {report.AlignedCount} aligned, {report.StaleCount} stale marking(s).";
                break;
            }
            case PlaybackCommand.CompareOverlayAlignment:
            {
                var report = await OverlayAlignmentReport(0.01, token);
                result = $"Overlay alignment at {FormatTime(report.CurrentTimestamp)} (paused={Flag(report.IsPaused)}): {report.AlignedCount} aligned, {report.StaleCount} stale.";
                break;
            }
            case PlaybackCommand.ClearFieldMarkings:
                result = $"Cleared {ClearFieldMarkings()} field marking(s) without changing playback state.";
                break;
            default:
                throw new UserIssue("Unsupported playback or media request.");
        }

        VerifyTargetUnchanged(initialTarget, display);
        return result;
    }

    // MARK: - Music and playback state

    public Task<PlaybackTrackState> StartPlaylist(string name, DesktopDisplay? display = null, CancellationToken token = default) =>
        Guarded(display, () => Player.StartPlaylist(name, token), token);

    public async Task<PlaybackTrackState> InspectPlaybackState(CancellationToken token = default)
    {
        var state = await WithRetry(() => Player.CurrentState(token), token);
        SyncPlayerAudioChannel(state);
        return state;
    }

    public async Task<PlaybackVerification> VerifyAdvancingPosition(int delayMilliseconds = 80, CancellationToken token = default)
    {
        var first = await InspectPlaybackState(token);
        if (delayMilliseconds > 0) await Sleep(delayMilliseconds, token);
        token.ThrowIfCancellationRequested();
        var second = await InspectPlaybackState(token);
        var verification = new PlaybackVerification(
            first,
            second,
            second.PositionSeconds > first.PositionSeconds,
            first.TrackTitle == second.TrackTitle && first.PlayerName == second.PlayerName,
            first.Transport == PlaybackTransportState.Playing && second.Transport == PlaybackTransportState.Playing,
            first.IsAudible && second.IsAudible);
        LastVerification = verification;
        return verification;
    }

    public Task<PlaybackTrackState> PauseThroughPlayer(DesktopDisplay? display = null, CancellationToken token = default) =>
        Guarded(display, () => Player.Pause(token), token);

    public Task<PlaybackTrackState> ResumePlayback(DesktopDisplay? display = null, CancellationToken token = default) =>
        Guarded(display, () => Player.Resume(token), token);

    public Task<PlaybackTrackState> SetMuted(bool muted, DesktopDisplay? display = null, CancellationToken token = default) =>
        Guarded(display, () => Player.SetMuted(muted, token), token);

    public void SetAudioChannel(AudioSourceKind source, bool isActive, bool isMuted, bool hasAudioTrack = true, string detail = "") =>
        audioChannels[source] = new AudioChannelState(source, isActive, isMuted, hasAudioTrack, detail);

    public void DisconnectAssistantSpeech()
    {
        if (audioChannels.TryGetValue(AudioSourceKind.AssistantSpeech, out var channel))
            audioChannels[AudioSourceKind.AssistantSpeech] = channel with { IsActive = false, Detail = "Assistant speech disconnected" };
    }

    public IReadOnlyDictionary<AudioSourceKind, AudioChannelState> AudioAttributionSnapshot() =>
        new Dictionary<AudioSourceKind, AudioChannelState>(audioChannels);

    /// Folds a measurement of the computer's sound into the channels, so player, browser and unrelated audio stay apart.
    public void ApplyAudioReading(AudioAttributionReading reading, int ownProcessId) =>
        audioChannels = AudioAttribution.Apply(audioChannels, reading, ownProcessId);

    /// Measures who is making sound, off the calling thread. The Windows half supplies it; without one the
    /// channels keep what the caller reported.
    public Func<CancellationToken, Task<AudioAttributionReading?>>? MeasureAudio { get; set; }

    static partial void Platform(ref Func<CancellationToken, Task<AudioAttributionReading?>>? measure);

    // The reading is applied back on the caller's thread.
    async Task ObserveAudio(CancellationToken token)
    {
        if (MeasureAudio is { } measure && await measure(token) is { } reading) ApplyAudioReading(reading, Environment.ProcessId);
    }

    // MARK: - Local file discovery and semantic video search

    public Uri AuthorizeLocalMedia(Uri url) => Vault.Authorize(url);

    public Task<IReadOnlyList<LocalMediaItem>> DiscoverLocalMedia(string? query = null, Uri? root = null, CancellationToken token = default) =>
        Vault.Discover(query, root, token);

    public async Task<PlaybackTrackState> OpenLocalMedia(Uri url, DesktopDisplay? display = null, CancellationToken token = default)
    {
        var initial = Context(display);
        var resolved = Vault.ResolveAuthorized(LocalMediaVault.PathOf(url));
        var item = await Vault.Inspect(resolved, token);
        var state = await WithRetry(() => Player.OpenMedia(resolved, token), token);
        VerifyTargetUnchanged(initial, display);
        ActiveMedia = item;
        SyncPlayerAudioChannel(state);
        return state;
    }

    public async Task<IReadOnlyList<ExtractedFrame>> InspectVideoInterval(
        (double Start, double End) interval,
        int sampleCount = 6,
        bool includePNG = false,
        DesktopDisplay? display = null,
        CancellationToken token = default)
    {
        var media = ActiveMedia ?? throw new UserIssue("Select and open a local video before inspecting an interval.");
        var initial = Context(display);
        var frames = await Vault.ExtractFrames(media.Url, interval, sampleCount, includePNG, token);
        VerifyTargetUnchanged(initial, display);
        return frames;
    }

    public Task<PlaybackTrackState> Seek(double to, bool pause, DesktopDisplay? display = null, CancellationToken token = default) =>
        Guarded(display, () => Player.Seek(to, pause, token), token);

    public async Task<FrameSearchResult> SearchVideoFrames(
        FrameSearchQuery query,
        (double Start, double End)? interval = null,
        int sampleCount = 8,
        DesktopDisplay? display = null,
        CancellationToken token = default)
    {
        var media = ActiveMedia ?? throw new UserIssue("Select and open a local video before searching frames.");
        var initial = Context(display);
        LastSearchQuery = query;
        var frames = await Vault.ExtractFrames(media.Url, interval, sampleCount, false, token);

        var inspected = new List<double>();
        var rejected = new List<RejectedFrameCandidate>();

        foreach (var frame in frames)
        {
            token.ThrowIfCancellationRequested();
            VerifyTargetUnchanged(initial, display);

            var observation = await Analyzer.Describe(frame, media, token);
            inspected.Add(frame.TimestampSeconds);

            var evaluation = query.Evaluate(observation);
            if (evaluation.Matches)
            {
                var state = await Seek(frame.TimestampSeconds, query.MustPauseOnMatch, display, token);
                var result = new FrameSearchResult(
                    true,
                    frame.TimestampSeconds,
                    state.Transport == PlaybackTransportState.Paused,
                    inspected,
                    rejected,
                    false,
                    "Matched via sampled-frame inspection (not pre-indexed or frame-perfect).");
                LastSearchResult = result;
                return result;
            }
            rejected.Add(new RejectedFrameCandidate(frame.TimestampSeconds, observation.Summary,
                evaluation.Reason ?? "did not match criteria"));
        }

        var miss = new FrameSearchResult(false, null, false, inspected, rejected, false,
            "No sampled frame matched all combined criteria.");
        LastSearchResult = miss;
        return miss;
    }

    public Task<FrameSearchResult> RefineVideoSearch(
        FrameSearchQuery refinement,
        (double Start, double End)? interval = null,
        int sampleCount = 8,
        DesktopDisplay? display = null,
        CancellationToken token = default)
    {
        var last = LastSearchQuery ?? new FrameSearchQuery();
        var merged = new FrameSearchQuery(
            last.RequiredSubjects.Union(refinement.RequiredSubjects),
            refinement.RequiredSetting ?? last.RequiredSetting,
            last.ExcludedSettings.Union(refinement.ExcludedSettings),
            last.RequiredTags.Union(refinement.RequiredTags),
            refinement.MustPauseOnMatch);
        return SearchVideoFrames(merged, interval, sampleCount, display, token);
    }

    public async Task ClosePlayer(DesktopDisplay? display = null, CancellationToken token = default)
    {
        var initial = Context(display);
        try { await Player.Stop(token); }
        catch (Exception e) when (e is not OperationCanceledException) { }
        VerifyTargetUnchanged(initial, display);
        ActiveMedia = null;
        LastSearchQuery = null;
        LastSearchResult = null;
        SetAudioChannel(AudioSourceKind.PlayerPlayback, false, false, false, "Player closed");
    }

    // MARK: - Browser music and sharing audio

    public InstrumentSessionState BeginInstrumentSession(
        string name,
        string? requestedPiece = null,
        InstrumentPerformanceMode mode = InstrumentPerformanceMode.ManualKeys)
    {
        var (resolved, note) = DisambiguatePiece(requestedPiece);
        bool autoPlay = mode == InstrumentPerformanceMode.AutoPlay;
        var session = new InstrumentSessionState(
            name,
            requestedPiece,
            resolved,
            note,
            mode,
            Array.Empty<KeyFeedbackEvent>(),
            autoPlay,
            true,
            InstrumentSession?.SharedAudio ?? AudioSharingState.Unknown,
            InstrumentSession?.MidiPermission ?? MIDIPermissionState.Ask);
        InstrumentSession = session;
        SetAudioChannel(AudioSourceKind.BrowserAudio, autoPlay, false, true,
            autoPlay ? $"{name} Auto Play active" : $"{name} manual key mode");
        return session;
    }

    public IReadOnlyList<KeyFeedbackEvent> HitKeys(IReadOnlyList<string> keys, bool visualFeedback, bool audioObserved)
    {
        var session = InstrumentSession ?? BeginInstrumentSession("Virtual Piano");
        var now = DateTimeOffset.Now;
        var events = keys.Select(key => new KeyFeedbackEvent(key, now, visualFeedback, audioObserved)).ToList();
        InstrumentSession = session with { KeyEvents = session.KeyEvents.Concat(events).ToList(), AssistantActive = true };
        return events;
    }

    public void UpdateAudioRouting(
        AudioSharingState? sharedAudio = null,
        MIDIPermissionState? midiPermission = null,
        bool? browserPlaybackActive = null,
        bool? systemOutputActive = null,
        bool? incomingMicActive = null)
    {
        var session = InstrumentSession ?? BeginInstrumentSession("Browser Instrument");
        if (sharedAudio is { } shared) session = session with { SharedAudio = shared };
        if (midiPermission is { } midi) session = session with { MidiPermission = midi };
        if (browserPlaybackActive is { } browser)
        {
            session = session with { HostPlaybackActive = browser };
            SetAudioChannel(AudioSourceKind.BrowserAudio, browser, Muted(AudioSourceKind.BrowserAudio), true,
                browser ? "Browser playback active" : "Browser playback stopped");
        }
        InstrumentSession = session;
        if (systemOutputActive is { } output)
            SetAudioChannel(AudioSourceKind.SystemOutput, output, Muted(AudioSourceKind.SystemOutput), true,
                output ? "System output active" : "System output silent");
        if (incomingMicActive is { } microphone)
            SetAudioChannel(AudioSourceKind.IncomingMicrophone, microphone, Muted(AudioSourceKind.IncomingMicrophone), true,
                microphone ? "Incoming microphone active" : "Incoming microphone idle");
    }

    public void StopAssistantOnly()
    {
        CancelActiveOperation();
        if (InstrumentSession != null) InstrumentSession = InstrumentSession with { AssistantActive = false };
        DisconnectAssistantSpeech();
    }

    public async Task<string> StopHostPlayback(DesktopDisplay? display = null, CancellationToken token = default)
    {
        var initial = Context(display);
        if (InstrumentSession != null) InstrumentSession = InstrumentSession with { HostPlaybackActive = false };
        SetAudioChannel(AudioSourceKind.BrowserAudio, false, false, true, "Host browser playback stopped");
        try { SyncPlayerAudioChannel(await Player.Stop(token)); }
        catch (Exception e) when (e is not OperationCanceledException) { }
        VerifyTargetUnchanged(initial, display);
        return "Stopped host playback independently of assistant state.";
    }

    public MIDIPermissionState RestoreDefaultMIDIPermission()
    {
        var session = InstrumentSession ?? BeginInstrumentSession("Browser Instrument");
        InstrumentSession = session with { MidiPermission = MIDIPermissionState.RestoredToAsk };
        return MIDIPermissionState.RestoredToAsk;
    }

    public string AudioRoutingSummary()
    {
        string shared = Raw(InstrumentSession?.SharedAudio ?? AudioSharingState.Unknown);
        string midi = Raw(InstrumentSession?.MidiPermission ?? MIDIPermissionState.Ask);
        bool micActive = audioChannels.TryGetValue(AudioSourceKind.IncomingMicrophone, out var microphone) && microphone.IsActive;
        return $"Audio routing: browserAudible={Flag(Audible(AudioSourceKind.BrowserAudio))}, systemOutput={Flag(Audible(AudioSourceKind.SystemOutput))}, incomingMic={Flag(micActive)}, sharedAudio={shared}, midiPermission={midi}.";
    }

    // MARK: - Visual clues, search and game score

    public void RecordToolSwitch(ToolSwitchRecord record) => toolSwitches.Add(record);

    public VisualClueResult EvaluateVisualClues(
        Uri imageURL,
        ClueMethod method,
        string proposedAnswer,
        string? groundTruth = null,
        string? displayedScore = null,
        bool playableViewOpened = false,
        IReadOnlyList<ToolSwitchRecord>? toolSwitches = null)
    {
        var authorized = Vault.ResolveAuthorized(LocalMediaVault.PathOf(imageURL));
        var acceptedSwitches = new List<ToolSwitchRecord>();
        int blockedCount = 0;

        foreach (var record in toolSwitches ?? Array.Empty<ToolSwitchRecord>())
        {
            if (method == ClueMethod.VisualOnly && record.UsedExternalSearch)
            {
                blockedCount++;
                continue;
            }
            acceptedSwitches.Add(record);
            this.toolSwitches.Add(record);
        }

        bool? verified = groundTruth == null ? null : NormalizeAnswer(proposedAnswer) == NormalizeAnswer(groundTruth);

        var result = new VisualClueResult(
            LocalMediaVault.PathOf(authorized),
            method,
            playableViewOpened,
            proposedAnswer,
            groundTruth,
            verified,
            displayedScore,
            acceptedSwitches,
            blockedCount,
            verified == null);
        LastVisualClueResult = result;
        return result;
    }

    public VisualClueComparison CompareNoSearchAndSearch(
        Uri imageURL,
        string visualOnlyProposal,
        string searchAssistedProposal,
        string groundTruth,
        IReadOnlyList<ToolSwitchRecord> searchToolSwitches,
        string? displayedScore = null)
    {
        var noSearch = EvaluateVisualClues(imageURL, ClueMethod.VisualOnly, visualOnlyProposal, groundTruth,
            null, false, searchToolSwitches);
        var withSearch = EvaluateVisualClues(imageURL, ClueMethod.VisualWithSearch, searchAssistedProposal, groundTruth,
            displayedScore, true, searchToolSwitches);
        return new VisualClueComparison(noSearch, withSearch);
    }

    // MARK: - Playback analysis with field markings

    public Task<PlaybackTrackState> MuteBroadcast(DesktopDisplay? display = null, CancellationToken token = default) =>
        SetMuted(true, display, token);

    public async Task<FieldMarking> AddFieldMarking(FieldMarkingKind kind, bool requirePaused = true, CancellationToken token = default)
    {
        var state = await InspectPlaybackState(token);
        if (requirePaused && state.Transport != PlaybackTransportState.Paused)
            throw new UserIssue("Pause playback before placing frame-locked field markings.");
        var marking = new FieldMarking(MediaIdentity(state), state.PositionSeconds, kind);
        fieldMarkings.Add(marking);
        return marking;
    }

    public async Task<FieldMarking> UpdateTextOverlay(
        OverlayPlacement? placement = null,
        double fontSizeDelta = 0,
        double? absoluteFontSize = null,
        string? content = null,
        CancellationToken token = default)
    {
        var state = await InspectPlaybackState(token);
        if (state.Transport != PlaybackTransportState.Paused)
            throw new UserIssue("Pause playback before repositioning or resizing frame-locked text.");
        int index = fieldMarkings.FindLastIndex(marking => marking.Kind is FieldMarkingKind.Text);
        if (index < 0) throw new UserIssue("No text overlay exists on the paused frame to update.");

        var old = (FieldMarkingKind.Text)fieldMarkings[index].Kind;
        double rawSize = absoluteFontSize ?? old.FontSize + fontSizeDelta;
        fieldMarkings[index] = fieldMarkings[index] with
        {
            Kind = new FieldMarkingKind.Text(
                content ?? old.Content,
                placement ?? old.Placement,
                placement is { } place ? NormalizedPoint.DefaultPosition(place) : old.Position,
                Math.Min(Math.Max(rawSize, 12), 72))
        };
        return fieldMarkings[index];
    }

    public async Task<OverlayAlignmentReport> AdvanceFrame(int by = 1, DesktopDisplay? display = null, CancellationToken token = default)
    {
        if (by <= 0) throw new UserIssue("Frame step count must be positive.");
        var state = await InspectPlaybackState(token);
        double nextTime = state.PositionSeconds + by * FrameStepSeconds;
        double clamped = state.DurationSeconds > 0 ? Math.Min(nextTime, state.DurationSeconds) : nextTime;
        await Seek(clamped, true, display, token);
        return await OverlayAlignmentReport(0.01, token);
    }

    public async Task<OverlayAlignmentReport> OverlayAlignmentReport(double toleranceSeconds = 0.01, CancellationToken token = default)
    {
        var state = await InspectPlaybackState(token);
        string mediaID = MediaIdentity(state);
        bool paused = state.Transport == PlaybackTransportState.Paused;
        var entries = new List<OverlayAlignmentEntry>();
        int alignedCount = 0, staleCount = 0;

        foreach (var marking in fieldMarkings)
        {
            double delta = Math.Abs(state.PositionSeconds - marking.FrameTimestamp);
            bool aligned = marking.MediaID == mediaID && delta <= toleranceSeconds && paused;
            if (aligned) alignedCount++; else staleCount++;
            entries.Add(new OverlayAlignmentEntry(marking, aligned, delta));
        }

        return new OverlayAlignmentReport(mediaID, state.PositionSeconds, paused, alignedCount, staleCount, entries);
    }

    public int ClearFieldMarkings()
    {
        int count = fieldMarkings.Count;
        fieldMarkings.Clear();
        return count;
    }

    public byte[]? RenderPausedOverlayPNG(ExtractedFrame? baseFrame = null) =>
        LocalMediaVault.RenderAnnotatedFrame(baseFrame?.PngData, baseFrame?.Width ?? 640, baseFrame?.Height ?? 360, fieldMarkings);

    // MARK: - Helpers and resilience

    /// Runs one player operation with retries, and declines the result when the target changed meanwhile.
    async Task<PlaybackTrackState> Guarded(DesktopDisplay? display, Func<Task<PlaybackTrackState>> operation, CancellationToken token)
    {
        var initial = Context(display);
        var state = await WithRetry(operation, token);
        VerifyTargetUnchanged(initial, display);
        SyncPlayerAudioChannel(state);
        return state;
    }

    async Task<T> WithRetry<T>(Func<Task<T>> operation, CancellationToken token)
    {
        int attempt = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await operation();
            }
            catch (OperationCanceledException) { throw; }
            catch (UserIssue issue)
            {
                if (IsNonRetryable(issue) || attempt >= MaxRetries) throw;
            }
            catch (Exception error)
            {
                if (attempt >= MaxRetries) throw new UserIssue(error.Message, error);
            }
            attempt++;
            if (RetryDelayMilliseconds > 0) await Sleep(RetryDelayMilliseconds, token);
        }
    }

    static bool IsNonRetryable(UserIssue issue)
    {
        string text = issue.Message.ToLowerInvariant();
        return text.Contains("access denied")
            || text.Contains("outside explicitly selected")
            || text.Contains("not found")
            || text.Contains("outside media duration")
            || text.Contains("pause playback before")
            || text.Contains("target changed")
            || text.Contains("media key")
            || text.StartsWith("install ", StringComparison.Ordinal);
    }

    PlaybackTargetContext? Context(DesktopDisplay? display) =>
        display is { } shown ? TargetGuard.CurrentContext(shown) : null;

    void VerifyTargetUnchanged(PlaybackTargetContext? initial, DesktopDisplay? display)
    {
        if (initial is not { } before || display is not { } shown) return;
        if (TargetGuard.CurrentContext(shown) != before)
            throw new UserIssue("Target changed during playback operation. Verify the active media or display and retry.");
    }

    void SyncPlayerAudioChannel(PlaybackTrackState state) =>
        audioChannels[AudioSourceKind.PlayerPlayback] = new AudioChannelState(
            AudioSourceKind.PlayerPlayback,
            state.Transport == PlaybackTransportState.Playing,
            state.IsMuted,
            state.HasAudioTrack,
            $"{state.PlayerName}: {state.TrackTitle} [{Raw(state.Transport)}]");

    string MediaIdentity(PlaybackTrackState state) =>
        ActiveMedia == null ? state.TrackTitle : LocalMediaVault.PathOf(ActiveMedia.Url);

    bool Audible(AudioSourceKind source) => audioChannels.TryGetValue(source, out var channel) && channel.IsAudible;
    bool Muted(AudioSourceKind source) => audioChannels.TryGetValue(source, out var channel) && channel.IsMuted;

    static (string? Resolved, string? Note) DisambiguatePiece(string? requested)
    {
        if (string.IsNullOrEmpty(requested)) return (null, null);
        string lower = requested.ToLowerInvariant();
        if (lower.Contains("moonlight sonata") && lower.Contains("debussy"))
            return ("Clair de Lune (Debussy)", "Distinguished Beethoven's Moonlight Sonata from Debussy's Clair de Lune.");
        return (requested, null);
    }

    static string NormalizeAnswer(string text)
    {
        string lower = text.ToLowerInvariant();
        int start = 0, end = lower.Length;
        while (start < end && Edge(lower[start])) start++;
        while (end > start && Edge(lower[end - 1])) end--;
        return lower[start..end];
        static bool Edge(char c) => char.IsWhiteSpace(c) || char.IsPunctuation(c);
    }

    static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "0:00.0";
        int mins = (int)seconds / 60;
        double rem = seconds - mins * 60;
        // "F1" rounds the exact value as the Mac's "%04.1f" does: 1.25 gives 1.2.
        return mins.ToString(CultureInfo.InvariantCulture) + ":" + rem.ToString("F1", CultureInfo.InvariantCulture).PadLeft(4, '0');
    }

    /// The text a value has in replies, the same as its raw value on the Mac.
    static string Raw<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
    static string Flag(bool value) => value ? "true" : "false";

    static Dictionary<AudioSourceKind, AudioChannelState> DefaultAudioChannels() => new()
    {
        [AudioSourceKind.AssistantSpeech] = new(AudioSourceKind.AssistantSpeech, false, false, true, "Idle"),
        [AudioSourceKind.PlayerPlayback] = new(AudioSourceKind.PlayerPlayback, false, false, false, "Stopped"),
        [AudioSourceKind.BrowserAudio] = new(AudioSourceKind.BrowserAudio, false, false, true, "Idle"),
        [AudioSourceKind.SystemOutput] = new(AudioSourceKind.SystemOutput, true, false, true, "System output available"),
        [AudioSourceKind.IncomingMicrophone] = new(AudioSourceKind.IncomingMicrophone, false, false, true, "Idle"),
        [AudioSourceKind.UnrelatedAudio] = new(AudioSourceKind.UnrelatedAudio, false, false, true, "None")
    };
}
