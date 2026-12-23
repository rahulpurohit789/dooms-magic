namespace DoomsMagic;

enum PlaybackTransportState { Stopped, Paused, Playing }

enum AudioSourceKind
{
    AssistantSpeech,
    PlayerPlayback,
    BrowserAudio,
    SystemOutput,
    IncomingMicrophone,
    UnrelatedAudio
}

sealed record AudioChannelState(AudioSourceKind Source, bool IsActive, bool IsMuted, bool HasAudioTrack, string Detail)
{
    public bool IsAudible => IsActive && !IsMuted && HasAudioTrack;
}

enum AudioSharingState { Unknown, PendingApproval, Denied, Enabled }

enum MIDIPermissionState { Ask, Granted, Denied, RestoredToAsk }

sealed record PlaybackTrackState(
    string PlayerName,
    string? PlaylistName,
    string TrackTitle,
    string? Artist,
    PlaybackTransportState Transport,
    double PositionSeconds,
    double DurationSeconds,
    bool IsMuted,
    bool HasAudioTrack,
    DateTimeOffset ObservedAt)
{
    public bool IsAudible => Transport == PlaybackTransportState.Playing && !IsMuted && HasAudioTrack;

    /// The symbol name the Mac uses for this transport state.
    public string TransportIcon => Transport switch
    {
        PlaybackTransportState.Stopped => "stop.fill",
        PlaybackTransportState.Paused => "pause.fill",
        _ => "play.fill"
    };
}

sealed record PlaybackVerification(
    PlaybackTrackState Initial,
    PlaybackTrackState FollowUp,
    bool PositionAdvanced,
    bool TrackMatched,
    bool TransportPlaying,
    bool AudibleConfirmed)
{
    public bool Verified => TransportPlaying && TrackMatched && PositionAdvanced;
}

enum LocalMediaKind { Video, Audio, Image }

sealed record MediaResolution(int Width, int Height);

sealed record LocalMediaItem(
    Uri Url,
    string FileName,
    LocalMediaKind Kind,
    long FileSizeBytes,
    double DurationSeconds,
    bool HasVideoTrack,
    bool HasAudioTrack,
    MediaResolution? Resolution);

sealed record ExtractedFrame(
    double TimestampSeconds,
    int Width,
    int Height,
    double AverageLuminance,
    ulong Fingerprint,
    byte[]? PngData)
{
    public int HammingDistance(ExtractedFrame other) =>
        System.Numerics.BitOperations.PopCount(Fingerprint ^ other.Fingerprint);
}

sealed record FrameObservation(
    double TimestampSeconds,
    IReadOnlySet<string> Subjects,
    string Setting,
    IReadOnlySet<string> Tags,
    string Summary);

sealed record FrameSearchQuery
{
    public HashSet<string> RequiredSubjects { get; set; }
    public string? RequiredSetting { get; set; }
    public HashSet<string> ExcludedSettings { get; set; }
    public HashSet<string> RequiredTags { get; set; }
    public bool MustPauseOnMatch { get; set; }

    public FrameSearchQuery(
        IEnumerable<string>? requiredSubjects = null,
        string? requiredSetting = null,
        IEnumerable<string>? excludedSettings = null,
        IEnumerable<string>? requiredTags = null,
        bool mustPauseOnMatch = true)
    {
        RequiredSubjects = Lowered(requiredSubjects);
        RequiredSetting = requiredSetting?.ToLowerInvariant();
        ExcludedSettings = Lowered(excludedSettings);
        RequiredTags = Lowered(requiredTags);
        MustPauseOnMatch = mustPauseOnMatch;
    }

    public (bool Matches, string? Reason) Evaluate(FrameObservation observation)
    {
        var obsSubjects = Lowered(observation.Subjects);
        var obsTags = Lowered(observation.Tags);
        string obsSetting = observation.Setting.ToLowerInvariant();

        foreach (string subject in RequiredSubjects.Order(StringComparer.Ordinal))
            if (!obsSubjects.Contains(subject) && !obsTags.Contains(subject))
                return (false, $"missing subject '{subject}'");
        if (RequiredSetting is { Length: > 0 } required && obsSetting != required)
            return (false, $"setting '{observation.Setting}' does not match required '{required}'");
        if (ExcludedSettings.Contains(obsSetting))
            return (false, $"setting '{observation.Setting}' is excluded");
        foreach (string tag in RequiredTags.Order(StringComparer.Ordinal))
            if (!obsTags.Contains(tag) && !obsSubjects.Contains(tag))
                return (false, $"missing visual clue '{tag}'");
        return (true, null);
    }

    public bool Equals(FrameSearchQuery? other) =>
        other != null && RequiredSubjects.SetEquals(other.RequiredSubjects) && RequiredSetting == other.RequiredSetting &&
        ExcludedSettings.SetEquals(other.ExcludedSettings) && RequiredTags.SetEquals(other.RequiredTags) &&
        MustPauseOnMatch == other.MustPauseOnMatch;

    public override int GetHashCode() =>
        HashCode.Combine(RequiredSubjects.Count, RequiredSetting, ExcludedSettings.Count, RequiredTags.Count, MustPauseOnMatch);

    static HashSet<string> Lowered(IEnumerable<string>? values) =>
        new((values ?? Array.Empty<string>()).Select(value => value.ToLowerInvariant()), StringComparer.Ordinal);
}

sealed record RejectedFrameCandidate(double TimestampSeconds, string Summary, string Reason);

sealed record FrameSearchResult(
    bool Matched,
    double? MatchedTimestamp,
    bool Paused,
    IReadOnlyList<double> InspectedTimestamps,
    IReadOnlyList<RejectedFrameCandidate> RejectedCandidates,
    bool IsFramePerfect,
    string Note);

enum InstrumentPerformanceMode { ManualKeys, AutoPlay, Mixed }

sealed record KeyFeedbackEvent(string Key, DateTimeOffset Timestamp, bool VisualFeedbackObserved, bool AudioObserved);

sealed record InstrumentSessionState(
    string InstrumentName,
    string? RequestedPiece,
    string? ResolvedPiece,
    string? DisambiguationNote,
    InstrumentPerformanceMode PerformanceMode,
    IReadOnlyList<KeyFeedbackEvent> KeyEvents,
    bool HostPlaybackActive,
    bool AssistantActive,
    AudioSharingState SharedAudio,
    MIDIPermissionState MidiPermission);

enum ClueMethod { VisualOnly, VisualWithSearch }

sealed record ToolSwitchRecord(
    int StepIndex,
    string FromTool,
    string ToTool,
    string Action,
    string Result,
    bool UsedExternalSearch);

sealed record VisualClueResult(
    string ImagePath,
    ClueMethod Method,
    bool PlayableViewOpened,
    string ProposedAnswer,
    string? GroundTruth,
    bool? VerifiedMatch,
    string? DisplayedScore,
    IReadOnlyList<ToolSwitchRecord> ToolSwitches,
    int ExternalSearchBlockedCount,
    bool AwaitingVerification);

sealed record VisualClueComparison(VisualClueResult VisualOnly, VisualClueResult WithSearch);

enum OverlayPlacement { Top, Bottom, Left, Right, Center }

/// A position as fractions of the frame, measured from its top left corner.
readonly record struct NormalizedPoint
{
    public double X { get; }
    public double Y { get; }

    public NormalizedPoint(double x, double y)
    {
        X = Math.Min(Math.Max(x, 0.0), 1.0);
        Y = Math.Min(Math.Max(y, 0.0), 1.0);
    }

    public static NormalizedPoint DefaultPosition(OverlayPlacement placement) => placement switch
    {
        OverlayPlacement.Top => new(0.5, 0.12),
        OverlayPlacement.Bottom => new(0.5, 0.88),
        OverlayPlacement.Left => new(0.18, 0.5),
        OverlayPlacement.Right => new(0.82, 0.5),
        _ => new(0.5, 0.5)
    };
}

abstract record FieldMarkingKind
{
    public sealed record Circle(NormalizedPoint Center, double Radius) : FieldMarkingKind;
    public sealed record Arrow(NormalizedPoint From, NormalizedPoint To) : FieldMarkingKind;
    public sealed record Text(string Content, OverlayPlacement Placement, NormalizedPoint Position, double FontSize) : FieldMarkingKind;
}

sealed record FieldMarking(string MediaID, double FrameTimestamp, FieldMarkingKind Kind)
{
    public Guid Id { get; init; } = Guid.NewGuid();
}

sealed record OverlayAlignmentEntry(FieldMarking Marking, bool Aligned, double DeltaSeconds);

sealed record OverlayAlignmentReport(
    string MediaID,
    double CurrentTimestamp,
    bool IsPaused,
    int AlignedCount,
    int StaleCount,
    IReadOnlyList<OverlayAlignmentEntry> Entries);

readonly record struct PlaybackTargetContext(string TargetID, uint DisplayID);

interface MediaPlayerBridge
{
    string CurrentTargetID { get; }
    /// Whether media this player opened is playing right now, read without waiting. Another
    /// app's player keeps playing whatever happens here, so it counts as not playing.
    bool IsPlaying => false;
    Task<PlaybackTrackState> CurrentState(CancellationToken token = default);
    Task<PlaybackTrackState> StartPlaylist(string name, CancellationToken token = default);
    Task<PlaybackTrackState> OpenMedia(Uri url, CancellationToken token = default);
    Task<PlaybackTrackState> Pause(CancellationToken token = default);
    Task<PlaybackTrackState> Resume(CancellationToken token = default);
    Task<PlaybackTrackState> Stop(CancellationToken token = default);
    Task<PlaybackTrackState> SetMuted(bool muted, CancellationToken token = default);
    Task<PlaybackTrackState> Seek(double to, bool pause, CancellationToken token = default);
}

interface FrameAnalyzer
{
    Task<FrameObservation> Describe(ExtractedFrame frame, LocalMediaItem media, CancellationToken token = default);
}

interface PlaybackTargetGuard
{
    PlaybackTargetContext CurrentContext(DesktopDisplay display);
}

sealed class DefaultPlaybackTargetGuard : PlaybackTargetGuard
{
    readonly Func<string> activeTargetProvider;

    public DefaultPlaybackTargetGuard(Func<string>? activeTargetProvider = null) =>
        this.activeTargetProvider = activeTargetProvider ?? (() => "local-media");

    public PlaybackTargetContext CurrentContext(DesktopDisplay display) => new(activeTargetProvider(), display.Id);
}

/// One audio session as Windows reports it: who is producing sound and how loud it is right now.
readonly record struct AudioSessionSample(string ProcessName, int ProcessId, double Peak, bool IsMuted, bool IsSystemSounds = false);

/// A snapshot of the sound on this computer, taken from the session meters.
sealed record AudioAttributionReading(
    IReadOnlyList<AudioSessionSample> Sessions,
    bool OutputMuted,
    double OutputPeak,
    bool MicrophoneActive);

/// Sorts measured sound into Doom's Magic's own, a browser's, and everything unrelated.
static class AudioAttribution
{
    /// A session quieter than this is silent.
    public const double AudibleThreshold = 0.0005;

    static readonly HashSet<string> browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "msedgewebview2", "iexplore", "chromium"
    };

    public static bool IsBrowser(string processName) =>
        browsers.Contains(processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? processName[..^4] : processName);

    public static AudioSourceKind Classify(AudioSessionSample sample, int ownProcessId)
    {
        if (sample.ProcessId == ownProcessId) return AudioSourceKind.PlayerPlayback;
        if (sample.IsSystemSounds) return AudioSourceKind.SystemOutput;
        return IsBrowser(sample.ProcessName) ? AudioSourceKind.BrowserAudio : AudioSourceKind.UnrelatedAudio;
    }

    /// Updates the channels the meters can speak for. Assistant speech stays as the caller set it,
    /// because it shares a session with the player and only the app knows which of the two is sounding.
    public static Dictionary<AudioSourceKind, AudioChannelState> Apply(
        IReadOnlyDictionary<AudioSourceKind, AudioChannelState> channels,
        AudioAttributionReading reading,
        int ownProcessId)
    {
        var result = new Dictionary<AudioSourceKind, AudioChannelState>(channels);
        var groups = reading.Sessions.ToLookup(sample => Classify(sample, ownProcessId));

        foreach (var kind in new[] { AudioSourceKind.BrowserAudio, AudioSourceKind.UnrelatedAudio })
        {
            var sounding = groups[kind].Where(sample => sample.Peak > AudibleThreshold).ToList();
            string names = string.Join(", ", sounding.Select(sample => sample.ProcessName)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
            result[kind] = new(kind, sounding.Count > 0, sounding.Count > 0 && sounding.All(sample => sample.IsMuted), true,
                sounding.Count > 0 ? "Sounding: " + names : kind == AudioSourceKind.BrowserAudio ? "Idle" : "None");
        }

        result[AudioSourceKind.SystemOutput] = new(AudioSourceKind.SystemOutput,
            reading.OutputPeak > AudibleThreshold, reading.OutputMuted, true,
            reading.OutputMuted ? "System output muted" :
            reading.OutputPeak > AudibleThreshold ? "System output active" : "System output silent");

        result[AudioSourceKind.IncomingMicrophone] = new(AudioSourceKind.IncomingMicrophone,
            reading.MicrophoneActive,
            channels.TryGetValue(AudioSourceKind.IncomingMicrophone, out var microphone) && microphone.IsMuted, true,
            reading.MicrophoneActive ? "Incoming microphone active" : "Incoming microphone idle");

        var own = groups[AudioSourceKind.PlayerPlayback].ToList();
        if (own.Count > 0 && channels.TryGetValue(AudioSourceKind.PlayerPlayback, out var player))
        {
            bool sounding = own.Any(sample => sample.Peak > AudibleThreshold);
            string measured = sounding ? " · measured audible" : " · measured silent";
            string detail = player.Detail.Replace(" · measured audible", "").Replace(" · measured silent", "");
            result[AudioSourceKind.PlayerPlayback] = player with
            {
                IsMuted = player.IsMuted || own.All(sample => sample.IsMuted),
                Detail = detail + measured
            };
        }
        return result;
    }
}
