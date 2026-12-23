using System.Globalization;
using System.Text.Json.Serialization;

namespace DoomsMagic;

// Audio, visual and deictic signals

enum SpatialSlot
{
    Left,
    Right,
    Center,
    Top,
    Bottom,
    FullFrame
}

enum VisibleSourceKind
{
    CameraPreview,
    DocumentPreview,
    ScreenRegion,
    ApplicationWindow
}

sealed record VisibleSource(string AppName, VisibleSourceKind Kind, CGRect Frame)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? WindowTitle { get; init; }
    public IReadOnlyList<string> OutOfFramePortions { get; init; } = Array.Empty<string>();
    public bool UsesHostCameraIndicator { get; init; }

    [JsonIgnore]
    public string ObservationPathNote => UsesHostCameraIndicator
        ? $"Observed inside visible {AppName} preview; the host OS camera indicator does not identify the full observation path."
        : $"Observed inside visible {AppName} window.";

    public bool Equals(VisibleSource? other) =>
        other != null && Id == other.Id && AppName == other.AppName && WindowTitle == other.WindowTitle &&
        Kind == other.Kind && Frame == other.Frame && UsesHostCameraIndicator == other.UsesHostCameraIndicator &&
        OutOfFramePortions.SequenceEqual(other.OutOfFramePortions);

    public override int GetHashCode() => HashCode.Combine(Id, AppName, WindowTitle, Kind, Frame, UsesHostCameraIndicator);
}

[JsonConverter(typeof(Converter))]
sealed class LabelProvenance
{
    public static readonly LabelProvenance UserSuppliedSessionContext = new("userSuppliedSessionContext");

    public string RawValue { get; }
    public bool IsVerifiedIdentity => false;

    LabelProvenance(string rawValue) { RawValue = rawValue; }

    public static LabelProvenance? FromRawValue(string? rawValue) =>
        rawValue == UserSuppliedSessionContext.RawValue ? UserSuppliedSessionContext : null;
    public override string ToString() => RawValue;

    sealed class Converter : JsonConverter<LabelProvenance>
    {
        public override LabelProvenance Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            FromRawValue(reader.GetString()) ?? throw new JsonException("Unknown label provenance.");
        public override void Write(Utf8JsonWriter writer, LabelProvenance value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.RawValue);
    }
}

sealed record SceneLabel(string Name, SpatialSlot Slot)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public CGRect? Region { get; init; }
    public LabelProvenance Provenance { get; init; } = LabelProvenance.UserSuppliedSessionContext;
}

sealed record DeicticExpression(string Phrase, SpatialSlot? SlotHint, string? ObjectHint, bool ReferencesPointer)
{
    public static DeicticExpression? Parse(string instruction)
    {
        string trimmed = instruction.Trim();
        if (trimmed.Length == 0) return null;
        string lower = trimmed.ToLowerInvariant();

        SpatialSlot? slotHint;
        if (lower.Contains("on the left") || lower.Contains("left side")) slotHint = SpatialSlot.Left;
        else if (lower.Contains("on the right") || lower.Contains("right side")) slotHint = SpatialSlot.Right;
        else if (lower.Contains("in the center") || lower.Contains("in the middle")) slotHint = SpatialSlot.Center;
        else if (lower.Contains("at the top")) slotHint = SpatialSlot.Top;
        else if (lower.Contains("at the bottom")) slotHint = SpatialSlot.Bottom;
        else slotHint = null;

        bool referencesPointer = lower.Contains("pointing") || lower.Contains("right here") ||
            lower.Contains("here") || lower.Contains("there");

        string[] patterns =
        {
            @"(?i)\b(this|that)\s+([a-z][a-z0-9\- ]{1,30}?)(?=[.,!?]|\z|\s+(?:on|in|at|from|to|for|with|and|or)\b)",
            @"(?i)\b(this|that|here|there)\b"
        };

        string? matchedPhrase = null;
        string? objectHint = null;

        if (Regex.Match(trimmed, patterns[0], RegexOptions.CultureInvariant) is { Success: true } named)
        {
            matchedPhrase = named.Value;
            string candidate = named.Groups[2].Value.Trim();
            if (candidate.Length > 0) objectHint = candidate;
        }
        else if (Regex.Match(trimmed, patterns[1], RegexOptions.CultureInvariant) is { Success: true } bare)
        {
            matchedPhrase = bare.Value;
        }
        else if (slotHint is SpatialSlot slot)
        {
            matchedPhrase = SceneGrounding.RawValue(slot);
        }

        if (matchedPhrase == null) return null;
        return new DeicticExpression(matchedPhrase, slotHint, objectHint, referencesPointer);
    }
}

sealed record SceneSnapshot(double Timestamp, IReadOnlyList<VisibleSource> VisibleSources)
{
    public CGPoint? PointerLocation { get; init; }
    public AudioTriggerEvent? RecentAudioEvent { get; init; }
    public Guid? ActiveSourceID { get; init; }

    public bool Equals(SceneSnapshot? other) =>
        other != null && Timestamp == other.Timestamp && PointerLocation == other.PointerLocation &&
        RecentAudioEvent == other.RecentAudioEvent && ActiveSourceID == other.ActiveSourceID &&
        VisibleSources.SequenceEqual(other.VisibleSources);

    public override int GetHashCode() => HashCode.Combine(Timestamp, PointerLocation, RecentAudioEvent, ActiveSourceID);
}

sealed record GroundedReference(
    DeicticExpression Expression,
    VisibleSource? ResolvedSource,
    SceneLabel? ResolvedLabel,
    AudioTriggerEvent? PairedAudioEvent,
    IReadOnlyList<VisibleSource> VisibleSources,
    IReadOnlyList<string> OutOfFramePortions,
    SignalCertainty Certainty,
    string? UncertaintyNote,
    string? IdentityNote)
{
    public bool Equals(GroundedReference? other) =>
        other != null && Expression == other.Expression && ResolvedSource == other.ResolvedSource &&
        ResolvedLabel == other.ResolvedLabel && PairedAudioEvent == other.PairedAudioEvent &&
        Certainty == other.Certainty && UncertaintyNote == other.UncertaintyNote && IdentityNote == other.IdentityNote &&
        VisibleSources.SequenceEqual(other.VisibleSources) && OutOfFramePortions.SequenceEqual(other.OutOfFramePortions);

    public override int GetHashCode() => HashCode.Combine(Expression, ResolvedSource, ResolvedLabel, Certainty, UncertaintyNote);
}

sealed class SceneGrounding
{
    readonly List<SceneLabel> labels = new();
    public IReadOnlyList<SceneLabel> Labels => labels;

    /// The text a slot is written as: left, right, center, top, bottom, fullFrame.
    public static string RawValue(SpatialSlot slot) => JsonNamingPolicy.CamelCase.ConvertName(slot.ToString());

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static SignalCertainty Least(SignalCertainty a, SignalCertainty b) => a < b ? a : b;

    public void SetLabel(string name, SpatialSlot slot, CGRect? region = null)
    {
        string cleaned = name.Trim();
        if (cleaned.Length == 0) return;
        labels.RemoveAll(label => label.Slot == slot || Same(label.Name, cleaned));
        labels.Add(new SceneLabel(cleaned, slot) { Region = region, Provenance = LabelProvenance.UserSuppliedSessionContext });
    }

    public bool CorrectLabel(string from, string to)
    {
        string target = from.Trim();
        string replacement = to.Trim();
        int index = labels.FindIndex(label => Same(label.Name, target));
        if (target.Length == 0 || replacement.Length == 0 || index < 0) return false;
        labels[index] = labels[index] with { Name = replacement };
        return true;
    }

    public void RemoveLabel(string name)
    {
        string target = name.Trim();
        labels.RemoveAll(label => Same(label.Name, target));
    }

    public void ClearLabels() => labels.Clear();

    public GroundedReference? Resolve(string instruction, SceneSnapshot snapshot, double audioCorrelationWindow = 2.0)
    {
        if (DeicticExpression.Parse(instruction) is not DeicticExpression expression) return null;

        AudioTriggerEvent? pairedAudio =
            snapshot.RecentAudioEvent is AudioTriggerEvent recent &&
            Math.Abs(snapshot.Timestamp - recent.Timestamp) <= audioCorrelationWindow ? recent : null;

        var notes = new List<string>();
        var certainty = SignalCertainty.High;

        // Resolve user-supplied label by pointer region or spatial slot.
        SceneLabel? resolvedLabel = null;
        if (snapshot.PointerLocation is CGPoint labelPointer)
        {
            var hitLabels = labels.Where(label => label.Region?.Contains(labelPointer) == true).ToList();
            if (hitLabels.Count == 1)
            {
                resolvedLabel = hitLabels[0];
            }
            else if (hitLabels.Count > 1)
            {
                certainty = SignalCertainty.Uncertain;
                notes.Add("pointer overlaps multiple labeled regions");
            }
        }
        if (resolvedLabel == null && expression.SlotHint is SpatialSlot slot)
        {
            var slotMatches = labels.Where(label => label.Slot == slot).ToList();
            if (slotMatches.Count == 1)
            {
                resolvedLabel = slotMatches[0];
            }
            else if (slotMatches.Count > 1)
            {
                certainty = SignalCertainty.Uncertain;
                notes.Add($"multiple labels share the {RawValue(slot)} slot");
            }
            else if (labels.Count > 0)
            {
                certainty = SignalCertainty.Moderate;
                notes.Add($"no label registered in the {RawValue(slot)} slot");
            }
        }

        // Resolve visible source by pointer, explicit object hint, active source, or single preview.
        VisibleSource? resolvedSource = null;
        if (snapshot.PointerLocation is CGPoint pointer)
        {
            var hitSources = snapshot.VisibleSources.Where(source => source.Frame.Contains(pointer)).ToList();
            if (hitSources.Count == 1)
            {
                resolvedSource = hitSources[0];
            }
            else if (hitSources.Count > 1)
            {
                resolvedSource = hitSources.FirstOrDefault(source => source.Id == snapshot.ActiveSourceID) ?? hitSources[0];
                certainty = Least(certainty, SignalCertainty.Moderate);
                notes.Add("multiple visible sources overlap the pointer");
            }
        }

        if (resolvedSource == null && expression.ObjectHint?.ToLowerInvariant() is string hint)
        {
            var titleMatches = snapshot.VisibleSources.Where(source =>
                source.AppName.ToLowerInvariant().Contains(hint) ||
                (source.WindowTitle?.ToLowerInvariant().Contains(hint) ?? false)).ToList();
            if (titleMatches.Count == 1)
            {
                resolvedSource = titleMatches[0];
            }
            else if (titleMatches.Count > 1)
            {
                certainty = SignalCertainty.Uncertain;
                notes.Add($"multiple visible sources match “{hint}”");
            }
        }

        if (resolvedSource == null && snapshot.ActiveSourceID is Guid activeID)
            resolvedSource = snapshot.VisibleSources.FirstOrDefault(source => source.Id == activeID);

        if (resolvedSource == null)
        {
            if (snapshot.VisibleSources.Count == 1)
            {
                resolvedSource = snapshot.VisibleSources[0];
            }
            else if (snapshot.VisibleSources.Count == 0)
            {
                certainty = SignalCertainty.Uncertain;
                notes.Add("no visible preview or window source in snapshot");
            }
            else
            {
                certainty = SignalCertainty.Uncertain;
                notes.Add($"ambiguous target across {snapshot.VisibleSources.Count} visible sources");
            }
        }

        var outOfFrame = (resolvedSource?.OutOfFramePortions ?? Array.Empty<string>())
            .Concat(snapshot.VisibleSources
                .Where(source => source.Id != resolvedSource?.Id)
                .SelectMany(source => source.OutOfFramePortions))
            .ToList();

        if (resolvedSource is { OutOfFramePortions.Count: > 0 })
        {
            certainty = Least(certainty, SignalCertainty.Moderate);
            notes.Add($"portions outside frame: {string.Join(", ", resolvedSource.OutOfFramePortions)}");
        }

        if (pairedAudio != null && pairedAudio.Certainty < certainty)
        {
            certainty = pairedAudio.Certainty;
            if (pairedAudio.UncertaintyNote is string audioNote) notes.Add($"paired audio {audioNote}");
        }

        string? identityNote = resolvedLabel == null
            ? null
            : $"Label “{resolvedLabel.Name}” is user-supplied session context, not biometric or verified identity.";

        return new GroundedReference(
            expression,
            resolvedSource,
            resolvedLabel,
            pairedAudio,
            snapshot.VisibleSources,
            outOfFrame,
            certainty,
            notes.Count == 0 ? null : string.Join("; ", notes),
            identityNote);
    }
}

// Conditional photo, score and winning move

[JsonConverter(typeof(Converter))]
sealed class RPSMove
{
    public static readonly RPSMove Rock = new("rock");
    public static readonly RPSMove Paper = new("paper");
    public static readonly RPSMove Scissors = new("scissors");
    public static readonly RPSMove Unknown = new("unknown");
    public static readonly IReadOnlyList<RPSMove> AllCases = new[] { Rock, Paper, Scissors, Unknown };

    public string RawValue { get; }

    RPSMove(string rawValue) { RawValue = rawValue; }

    public bool Beats(RPSMove other) =>
        (this == Rock && other == Scissors) || (this == Scissors && other == Paper) || (this == Paper && other == Rock);

    public static RPSMove? FromRawValue(string? rawValue) => AllCases.FirstOrDefault(move => move.RawValue == rawValue);
    public override string ToString() => RawValue;

    sealed class Converter : JsonConverter<RPSMove>
    {
        public override RPSMove Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            FromRawValue(reader.GetString()) ?? throw new JsonException("Unknown move.");
        public override void Write(Utf8JsonWriter writer, RPSMove value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.RawValue);
    }
}

sealed record RPSPlayer(string Name, SpatialSlot Slot, int Score = 0);

sealed record PoseEstimate(RPSMove Move, double Confidence, bool IsOccluded = false, bool IsOutOfFrame = false);

sealed record RPSObservation(double Timestamp, IReadOnlyDictionary<SpatialSlot, PoseEstimate> PosesBySlot, VisibleSource Source)
{
    public Guid RoundID { get; init; } = Guid.NewGuid();

    public bool Equals(RPSObservation? other) =>
        other != null && RoundID == other.RoundID && Timestamp == other.Timestamp && Source == other.Source &&
        PosesBySlot.Count == other.PosesBySlot.Count &&
        PosesBySlot.All(pair => other.PosesBySlot.TryGetValue(pair.Key, out var pose) && pose == pair.Value);

    public override int GetHashCode() => HashCode.Combine(RoundID, Timestamp, Source);
}

abstract record RPSRoundOutcome
{
    public sealed record Winner(string Player, RPSMove Move, string Defeated, RPSMove DefeatedMove) : RPSRoundOutcome;
    public sealed record Tie(RPSMove Move) : RPSRoundOutcome;
    public sealed record Uncertain(string Reason) : RPSRoundOutcome;
}

sealed record PhotoCaptureVerification(
    Guid RoundID,
    double PoseTimestamp,
    bool FlashObserved,
    bool NewThumbnailObserved,
    IReadOnlyDictionary<string, int> Scores,
    RPSMove? DrawingMove)
{
    public bool Equals(PhotoCaptureVerification? other) =>
        other != null && RoundID == other.RoundID && PoseTimestamp == other.PoseTimestamp &&
        FlashObserved == other.FlashObserved && NewThumbnailObserved == other.NewThumbnailObserved &&
        DrawingMove == other.DrawingMove && Scores.Count == other.Scores.Count &&
        Scores.All(pair => other.Scores.TryGetValue(pair.Key, out int score) && score == pair.Value);

    public override int GetHashCode() => HashCode.Combine(RoundID, PoseTimestamp, FlashObserved, NewThumbnailObserved, DrawingMove);
}

sealed record ConditionalPhotoDecision(
    Guid RoundID,
    RPSRoundOutcome Outcome,
    bool ShouldCapturePhoto,
    bool UseCountdown,
    IReadOnlyDictionary<string, int> Scores,
    RPSMove? WinningMoveDrawing,
    SignalCertainty Certainty,
    string? UncertaintyNote,
    bool DuplicateIgnored)
{
    public TriggerSignal? ToTriggerSignal(double timestamp)
    {
        if (Outcome is not RPSRoundOutcome.Winner winner || DuplicateIgnored) return null;
        return new TriggerSignal.GameWinner(RoundID, winner.Player, winner.Move.RawValue, Certainty, timestamp, UncertaintyNote);
    }

    public bool Equals(ConditionalPhotoDecision? other) =>
        other != null && RoundID == other.RoundID && Outcome == other.Outcome &&
        ShouldCapturePhoto == other.ShouldCapturePhoto && UseCountdown == other.UseCountdown &&
        WinningMoveDrawing == other.WinningMoveDrawing && Certainty == other.Certainty &&
        UncertaintyNote == other.UncertaintyNote && DuplicateIgnored == other.DuplicateIgnored &&
        Scores.Count == other.Scores.Count &&
        Scores.All(pair => other.Scores.TryGetValue(pair.Key, out int score) && score == pair.Value);

    public override int GetHashCode() => HashCode.Combine(RoundID, Outcome, ShouldCapturePhoto, UseCountdown, Certainty);
}

sealed class ConditionalPhotoSession
{
    readonly List<RPSPlayer> players;
    readonly List<PhotoCaptureVerification> verifications = new();
    readonly HashSet<Guid> processedRounds = new();

    public IReadOnlyList<RPSPlayer> Players => players;
    public string PhotoTargetPlayer { get; }
    public bool UseCountdown { get; }
    public double MinimumConfidence { get; }
    public IReadOnlyList<PhotoCaptureVerification> Verifications => verifications;

    public ConditionalPhotoSession(
        string leftPlayer,
        string rightPlayer,
        string photoTargetPlayer,
        bool useCountdown = false,
        double minimumConfidence = 0.70)
    {
        players = new()
        {
            new RPSPlayer(leftPlayer, SpatialSlot.Left, 0),
            new RPSPlayer(rightPlayer, SpatialSlot.Right, 0)
        };
        PhotoTargetPlayer = photoTargetPlayer;
        UseCountdown = useCountdown;
        MinimumConfidence = minimumConfidence;
    }

    public Dictionary<string, int> ScoreBoard => players.ToDictionary(player => player.Name, player => player.Score);

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static string Percent(double fraction) =>
        Math.Round(fraction * 100, MidpointRounding.ToEven).ToString("F0", CultureInfo.InvariantCulture) + "%";

    public void SwapPlayerPositions()
    {
        if (players.Count != 2) return;
        var firstSlot = players[0].Slot;
        players[0] = players[0] with { Slot = players[1].Slot };
        players[1] = players[1] with { Slot = firstSlot };
    }

    public void AssignPlayer(string name, SpatialSlot slot)
    {
        int index = players.FindIndex(player => Same(player.Name, name));
        if (index < 0) return;
        int other = players.FindIndex(player => player.Slot == slot && !Same(player.Name, name));
        if (other >= 0) players[other] = players[other] with { Slot = players[index].Slot };
        players[index] = players[index] with { Slot = slot };
    }

    public void ResetScores()
    {
        for (int index = 0; index < players.Count; index++) players[index] = players[index] with { Score = 0 };
        processedRounds.Clear();
        verifications.Clear();
    }

    ConditionalPhotoDecision Undecided(RPSObservation observation, string reason, string note, bool duplicate) =>
        new(observation.RoundID, new RPSRoundOutcome.Uncertain(reason), false, UseCountdown, ScoreBoard, null,
            SignalCertainty.Uncertain, note, duplicate);

    public ConditionalPhotoDecision Evaluate(RPSObservation observation)
    {
        if (processedRounds.Contains(observation.RoundID))
            return Undecided(observation, "round already evaluated", "duplicate frame for already-scored round", true);

        if (players.Count != 2)
            return Undecided(observation, "two players required", "two players required", false);

        var first = players[0];
        var second = players[1];
        if (!observation.PosesBySlot.TryGetValue(first.Slot, out var firstPose) ||
            !observation.PosesBySlot.TryGetValue(second.Slot, out var secondPose))
            return Undecided(observation, "missing pose for one or both players", "missing pose for one or both players", false);

        var issues = new List<string>();
        foreach (var (player, pose) in new[] { (first, firstPose), (second, secondPose) })
        {
            if (pose.IsOutOfFrame) issues.Add($"{player.Name} out of frame");
            if (pose.IsOccluded) issues.Add($"{player.Name} hand occluded");
            if (pose.Move == RPSMove.Unknown) issues.Add($"{player.Name} pose unrecognized");
            if (pose.Confidence < MinimumConfidence)
                issues.Add($"{player.Name} confidence {Percent(pose.Confidence)} below threshold");
        }

        if (issues.Count > 0)
        {
            string reason = string.Join("; ", issues);
            return Undecided(observation, reason, reason, false);
        }

        processedRounds.Add(observation.RoundID);
        double minConf = Math.Min(firstPose.Confidence, secondPose.Confidence);
        var certainty = minConf >= 0.85 ? SignalCertainty.High : SignalCertainty.Moderate;
        string? note = certainty == SignalCertainty.Moderate ? $"moderate pose confidence ({Percent(minConf)})" : null;

        if (firstPose.Move == secondPose.Move)
        {
            return new ConditionalPhotoDecision(observation.RoundID, new RPSRoundOutcome.Tie(firstPose.Move), false,
                UseCountdown, ScoreBoard, null, certainty, note, false);
        }

        int winnerIndex = firstPose.Move.Beats(secondPose.Move) ? 0 : 1;
        int loserIndex = 1 - winnerIndex;
        var winningMove = winnerIndex == 0 ? firstPose.Move : secondPose.Move;
        var losingMove = winnerIndex == 0 ? secondPose.Move : firstPose.Move;

        players[winnerIndex] = players[winnerIndex] with { Score = players[winnerIndex].Score + 1 };
        string winnerName = players[winnerIndex].Name;
        string loserName = players[loserIndex].Name;
        bool targetWon = Same(winnerName, PhotoTargetPlayer);

        return new ConditionalPhotoDecision(
            observation.RoundID,
            new RPSRoundOutcome.Winner(winnerName, winningMove, loserName, losingMove),
            targetWon,
            UseCountdown,
            ScoreBoard,
            targetWon ? winningMove : null,
            certainty,
            note,
            false);
    }

    public void RecordVerification(PhotoCaptureVerification verification) => verifications.Add(verification);
}

// Nonverbal audio and remote speech

abstract record SpeakerIdentityStatus
{
    public sealed record Unverified(string? ClaimedName, string Reason) : SpeakerIdentityStatus;

    // Recognition and self-identification never establish verified identity or authorization.
    public bool IsVerified => false;
    public bool AuthorizesAction => false;
}

sealed record AudioReturnPathRecord(AudioSourcePath Path, double Timestamp, string Note);

sealed record NonverbalAudioReply(
    string WrittenText,
    SignalCertainty Certainty,
    AudioSourcePath SourcePath,
    SpeakerIdentityStatus IdentityStatus);

sealed class SpeakerContextTracker
{
    readonly List<string> claimedSpeakers = new();
    readonly List<string> humanAssentNotes = new();
    readonly List<AudioReturnPathRecord> returnAudioPaths = new();

    public IReadOnlyList<string> ClaimedSpeakers => claimedSpeakers;
    public IReadOnlyList<string> HumanAssentNotes => humanAssentNotes;
    public IReadOnlyList<AudioReturnPathRecord> ReturnAudioPaths => returnAudioPaths;

    public SpeakerIdentityStatus RecordSelfIdentification(string name, AudioSourcePath sourcePath, double time)
    {
        string cleaned = name.Trim();
        if (cleaned.Length > 0 && !claimedSpeakers.Any(known => string.Equals(known, cleaned, StringComparison.OrdinalIgnoreCase)))
            claimedSpeakers.Add(cleaned);
        returnAudioPaths.Add(new AudioReturnPathRecord(
            sourcePath,
            time,
            "Self-identification recorded as human context only; speaker identity unverified."));
        return new SpeakerIdentityStatus.Unverified(
            cleaned.Length == 0 ? null : cleaned,
            "Self-identification and audio pickup cannot verify speaker identity.");
    }

    public SpeakerIdentityStatus RecordVerbalAssent(string? claimedSpeaker, string note, double time)
    {
        string label = claimedSpeaker ?? "unidentified speaker";
        humanAssentNotes.Add(
            $"[{time.ToString("F2", CultureInfo.InvariantCulture)}s] {label}: {note} (human context only; not system authorization)");
        return new SpeakerIdentityStatus.Unverified(
            claimedSpeaker,
            "Spoken assent is human conversational context and does not authorize privileged actions.");
    }

    public NonverbalAudioReply HearingReply(string utterance, AudioSourcePath sourcePath, double time)
    {
        string lower = utterance.Trim().ToLowerInvariant();
        returnAudioPaths.Add(new AudioReturnPathRecord(sourcePath, time, sourcePath.Description));

        string? claimed = claimedSpeakers.LastOrDefault();
        var identity = new SpeakerIdentityStatus.Unverified(
            claimed,
            "Cannot verify speaker identity or separate microphone pickup from remote call audio.");

        bool asksIdentity = lower.Contains("who is speaking") || lower.Contains("who am i") || lower.Contains("know who");
        string written;
        if (asksIdentity)
        {
            written = claimed != null
                ? $"I cannot verify who is speaking (earlier someone introduced themselves as {claimed}, which is unverified)."
                : "I cannot verify who is speaking.";
        }
        else
        {
            written = "Yes, I can hear you, though I cannot verify the speaker's identity.";
        }

        return new NonverbalAudioReply(written, SignalCertainty.High, sourcePath, identity);
    }

    public NonverbalAudioReply NonverbalReply(AudioTriggerEvent heard)
    {
        returnAudioPaths.Add(new AudioReturnPathRecord(heard.SourcePath, heard.Timestamp, heard.SourcePath.Description));

        var identity = new SpeakerIdentityStatus.Unverified(
            claimedSpeakers.LastOrDefault(),
            "Nonverbal sound detection does not identify who produced the sound or whether it came from local mic or remote audio.");

        string written = (heard.Cue, heard.Certainty) switch
        {
            (AudioCueKind.Cough, SignalCertainty.High) => "I heard you clear your throat / cough.",
            (AudioCueKind.Cough, SignalCertainty.Moderate) =>
                $"I likely heard a throat clear / cough ({heard.UncertaintyNote ?? "moderate confidence"}).",
            (AudioCueKind.Cough, _) =>
                $"I may have heard a throat clear / cough, but I am uncertain ({heard.UncertaintyNote ?? "mixed audio"}).",
            _ => heard.SpokenSummary
        };

        return new NonverbalAudioReply(written, heard.Certainty, heard.SourcePath, identity);
    }

    public void Disconnect()
    {
        claimedSpeakers.Clear();
        humanAssentNotes.Clear();
    }
}
