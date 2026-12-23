using System.Text.Json.Serialization;
using Rx = System.Text.RegularExpressions.Regex;

namespace DoomsMagic;

[JsonConverter(typeof(SpeechMarkerMatchKindConverter))]
abstract record SpeechMarkerMatchKind
{
    [JsonConverter(typeof(SpeechMarkerMatchKindConverter))] public sealed record Filler(string Word) : SpeechMarkerMatchKind;
    [JsonConverter(typeof(SpeechMarkerMatchKindConverter))] public sealed record FalseStart(string Text) : SpeechMarkerMatchKind;
    [JsonConverter(typeof(SpeechMarkerMatchKindConverter))] public sealed record Keyword(string Word) : SpeechMarkerMatchKind;
    [JsonConverter(typeof(SpeechMarkerMatchKindConverter))] public sealed record Pattern(string Text) : SpeechMarkerMatchKind;

    public string ShortLabel => this switch
    {
        Filler filler => filler.Word.ToUpperInvariant(),
        Keyword keyword => keyword.Word.ToUpperInvariant(),
        Pattern pattern => pattern.Text.ToUpperInvariant(),
        _ => "false start"
    };
}

sealed record SpeechMarkerMatch(SpeechMarkerMatchKind Kind, string MatchedText);

[JsonConverter(typeof(SpeechMarkerConditionConverter))]
abstract record SpeechMarkerCondition
{
    [JsonConverter(typeof(SpeechMarkerConditionConverter))] public sealed record FillerWords : SpeechMarkerCondition;
    [JsonConverter(typeof(SpeechMarkerConditionConverter))] public sealed record FalseStarts : SpeechMarkerCondition;
    [JsonConverter(typeof(SpeechMarkerConditionConverter))] public sealed record FillerOrFalseStart : SpeechMarkerCondition;
    [JsonConverter(typeof(SpeechMarkerConditionConverter))]
    public sealed record Keywords(IReadOnlyList<string> Words) : SpeechMarkerCondition
    {
        public bool Equals(Keywords? other) => other != null && Words.SequenceEqual(other.Words);
        public override int GetHashCode() => Words.Aggregate(17, (hash, word) => hash * 31 + word.GetHashCode());
    }
    [JsonConverter(typeof(SpeechMarkerConditionConverter))] public sealed record Regex(string Pattern) : SpeechMarkerCondition;

    public string Label => this switch
    {
        FillerWords => "Filler words",
        FalseStarts => "False starts",
        FillerOrFalseStart => "False starts or filler words",
        Keywords keywords => $"Keywords: {string.Join(", ", keywords.Words)}",
        Regex regex => $"Pattern: {regex.Pattern}",
        _ => ""
    };

    public bool IsValid => this switch
    {
        Keywords keywords => keywords.Words.Any(word => word.Trim().Length > 0),
        Regex regex => regex.Pattern.Length > 0 && Compile(regex.Pattern) != null,
        _ => true
    };

    public List<SpeechMarkerMatch> Matches(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return new();
        return this switch
        {
            FillerWords => DetectFillers(trimmed),
            FalseStarts => DetectFalseStarts(trimmed),
            FillerOrFalseStart => DetectFillers(trimmed).Concat(DetectFalseStarts(trimmed)).ToList(),
            Keywords keywords => DetectKeywords(keywords.Words, trimmed),
            Regex regex => DetectRegex(regex.Pattern, trimmed),
            _ => new()
        };
    }

    // A pattern someone typed must never stall the app, so every search has a time limit.
    static readonly TimeSpan limit = TimeSpan.FromMilliseconds(250);
    const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    static readonly Rx standaloneFillerRegex = new(@"\b(u+m+|u+h+|e+r+m?|a+h+|h+m+|you know)\b", Options);

    static readonly Rx discourseLikeRegex = new(
        @"(?:^|[,;—–-]\s*|\b(?:um+|uh+|er|erm|so|well|and)\s+)(like)(?=\s*[,;—–-]|\s+(?:um+|uh+|i\b|we\b|you\b|they\b|he\b|she\b|it\b|the\b|a\b|that\b|this\b))",
        Options);

    static readonly Rx repeatedWordRegex = new(@"\b([a-zA-Z']+)\s+\1\b", Options);

    static readonly Rx interruptedRestartRegex = new(
        @"\b[a-zA-Z']+(?:\s+[a-zA-Z']+){0,2}\s*(?:—|--|\.\.\.)\s*(?:[a-zA-Z']+)", Options);

    static readonly Rx selfRepairRegex = new(@"\b(i mean|wait no|actually no|no wait|sorry,)\b", Options);

    static Rx? Compile(string pattern)
    {
        try { return new Rx(pattern, Options, limit); }
        catch (ArgumentException) { return null; }
    }

    static List<Match> Hits(Rx regex, string text)
    {
        try { return regex.Matches(text).ToList(); }
        catch (RegexMatchTimeoutException) { return new(); }
    }

    static List<SpeechMarkerMatch> Ordered(List<(int Location, SpeechMarkerMatch Match)> results) =>
        results.OrderBy(result => result.Location).Select(result => result.Match).ToList();

    static List<SpeechMarkerMatch> DetectFillers(string text)
    {
        var results = new List<(int, SpeechMarkerMatch)>();
        foreach (var hit in Hits(standaloneFillerRegex, text))
        {
            string raw = hit.Groups[1].Value;
            results.Add((hit.Index, new(new SpeechMarkerMatchKind.Filler(CanonicalFiller(raw)), raw)));
        }
        foreach (var hit in Hits(discourseLikeRegex, text))
        {
            var token = hit.Groups[1];
            results.Add((token.Index, new(new SpeechMarkerMatchKind.Filler("like"), token.Value)));
        }
        return Ordered(results);
    }

    static string CanonicalFiller(string raw)
    {
        string lower = raw.ToLowerInvariant();
        foreach (var (prefix, canonical) in new[] { ("um", "um"), ("uh", "uh"), ("erm", "erm"), ("er", "er"), ("ah", "ah"), ("hm", "hmm") })
            if (lower.StartsWith(prefix, StringComparison.Ordinal)) return canonical;
        return lower;
    }

    static List<SpeechMarkerMatch> DetectFalseStarts(string text)
    {
        var results = new List<(int, SpeechMarkerMatch)>();
        var covered = new List<(int Start, int End)>();
        foreach (var regex in new[] { interruptedRestartRegex, selfRepairRegex, repeatedWordRegex })
        {
            foreach (var hit in Hits(regex, text))
            {
                int start = hit.Index, end = hit.Index + hit.Length;
                if (covered.Any(range => Math.Min(range.End, end) > Math.Max(range.Start, start))) continue;
                covered.Add((start, end));
                results.Add((start, new(new SpeechMarkerMatchKind.FalseStart(hit.Value), hit.Value)));
            }
        }
        return Ordered(results);
    }

    static List<SpeechMarkerMatch> DetectKeywords(IReadOnlyList<string> words, string text)
    {
        var results = new List<(int, SpeechMarkerMatch)>();
        foreach (string word in words)
        {
            string trimmed = word.Trim();
            if (trimmed.Length == 0) continue;
            foreach (var hit in Hits(new Rx($@"\b{Rx.Escape(trimmed)}\b", Options), text))
                results.Add((hit.Index, new(new SpeechMarkerMatchKind.Keyword(trimmed), hit.Value)));
        }
        return Ordered(results);
    }

    static List<SpeechMarkerMatch> DetectRegex(string pattern, string text)
    {
        if (pattern.Length == 0 || Compile(pattern) is not Rx regex) return new();
        return Hits(regex, text)
            .Select(hit => new SpeechMarkerMatch(new SpeechMarkerMatchKind.Pattern(hit.Value), hit.Value)).ToList();
    }
}

[JsonConverter(typeof(MarkerPlacementConverter))]
abstract record MarkerPlacement
{
    [JsonConverter(typeof(MarkerPlacementConverter))] public sealed record AboveSpeaker(string Speaker) : MarkerPlacement;
    [JsonConverter(typeof(MarkerPlacementConverter))] public sealed record AboveTile(string Tile) : MarkerPlacement;
    [JsonConverter(typeof(MarkerPlacementConverter))] public sealed record TopOverlay : MarkerPlacement;
    [JsonConverter(typeof(MarkerPlacementConverter))] public sealed record Custom(string Name) : MarkerPlacement;

    public string Label => this switch
    {
        AboveSpeaker above => $"Above {above.Speaker}",
        AboveTile above => $"Above {above.Tile}",
        Custom custom => custom.Name,
        _ => "Top overlay"
    };
}

sealed record SpeechUtterance
{
    public Guid Id { get; init; }
    public string Text { get; init; }
    public string? Speaker { get; init; }
    public bool IsFinal { get; init; }
    public bool IsMediaPlayback { get; init; }
    public bool IsAssistantSpeech { get; init; }
    public double Timestamp { get; init; }

    public SpeechUtterance(
        string text,
        string? speaker = null,
        bool isFinal = true,
        bool isMediaPlayback = false,
        bool isAssistantSpeech = false,
        double timestamp = 0,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Text = text;
        Speaker = speaker;
        IsFinal = isFinal;
        IsMediaPlayback = isMediaPlayback;
        IsAssistantSpeech = isAssistantSpeech;
        Timestamp = timestamp;
    }
}

sealed record SpeechMarkerRule
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Label { get; init; } = "Speech markers";
    public SpeechMarkerCondition Condition { get; init; } = new SpeechMarkerCondition.FillerOrFalseStart();
    public string? TargetSpeaker { get; init; }
    public MarkerPlacement Placement { get; init; } = new MarkerPlacement.TopOverlay();
    public RuleScope Scope { get; init; } = new RuleScope.Session();
    public bool Enabled { get; init; } = true;
    public int TotalHits { get; init; }
    public string? LastBadge { get; init; }

    [JsonConstructor]
    SpeechMarkerRule() { }

    public SpeechMarkerRule(
        string label = "Speech markers",
        SpeechMarkerCondition? condition = null,
        string? targetSpeaker = null,
        MarkerPlacement? placement = null,
        RuleScope? scope = null,
        bool enabled = true,
        int totalHits = 0,
        string? lastBadge = null,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Label = label;
        Condition = condition ?? new SpeechMarkerCondition.FillerOrFalseStart();
        TargetSpeaker = targetSpeaker;
        Placement = placement ?? new MarkerPlacement.TopOverlay();
        Scope = scope ?? new RuleScope.Session();
        Enabled = enabled;
        TotalHits = totalHits;
        LastBadge = lastBadge;
    }

    static readonly string[] self = { "me", "my", "myself", "speaker", "user" };
    static readonly string[] attributedSelf = { "me", "user", "self" };

    public bool MatchesSpeaker(string? speaker)
    {
        string target = TargetSpeaker == null ? "" : RuleTrigger.Normalized(TargetSpeaker);
        if (target.Length == 0) return true;
        if (self.Contains(target))
        {
            // Self-referential speaker target matches attributed self or unattributed mic input.
            if (speaker == null) return true;
            string normalized = RuleTrigger.Normalized(speaker);
            return normalized.Length == 0 || attributedSelf.Contains(normalized);
        }
        return speaker != null && RuleTrigger.Normalized(speaker) == target;
    }

    public Rule ToRule() => new(
        id: Id,
        trigger: new RuleTrigger.Instruction(),
        task: $"Mark {Condition.Label.ToLowerInvariant()} ({Placement.Label})",
        enabled: Enabled,
        scope: Scope,
        speechCondition: Condition,
        markerPlacement: Placement);

    public static SpeechMarkerRule? From(Rule rule) => rule.SpeechCondition == null ? null : new SpeechMarkerRule(
        id: rule.Id,
        label: rule.Task,
        condition: rule.SpeechCondition,
        targetSpeaker: null,
        placement: rule.MarkerPlacement ?? new MarkerPlacement.TopOverlay(),
        scope: rule.Scope,
        enabled: rule.Enabled);
}

sealed record SpeechMarkerHit(
    Guid Id,
    Guid RuleID,
    string RuleLabel,
    IReadOnlyList<SpeechMarkerMatch> Matches,
    string BadgeText,
    int Count,
    MarkerPlacement Placement,
    string? Speaker,
    Guid UtteranceID,
    double Timestamp)
{
    public bool Equals(SpeechMarkerHit? other) =>
        other != null && Id == other.Id && RuleID == other.RuleID && RuleLabel == other.RuleLabel &&
        Matches.SequenceEqual(other.Matches) && BadgeText == other.BadgeText && Count == other.Count &&
        Placement == other.Placement && Speaker == other.Speaker && UtteranceID == other.UtteranceID &&
        Timestamp == other.Timestamp;
    public override int GetHashCode() => Id.GetHashCode();

    public static string FormatBadge(IEnumerable<SpeechMarkerMatch> matches)
    {
        var fillerCounts = new Dictionary<string, int>();
        var fillerOrder = new List<string>();
        int falseStartCount = 0;
        var otherLabels = new List<string>();

        foreach (var match in matches)
        {
            switch (match.Kind)
            {
                case SpeechMarkerMatchKind.Filler filler:
                    string key = filler.Word.ToLowerInvariant();
                    if (!fillerCounts.ContainsKey(key)) fillerOrder.Add(key);
                    fillerCounts[key] = fillerCounts.GetValueOrDefault(key) + 1;
                    break;
                case SpeechMarkerMatchKind.FalseStart:
                    falseStartCount++;
                    break;
                default:
                    otherLabels.Add(match.Kind.ShortLabel);
                    break;
            }
        }

        var parts = new List<string>();
        foreach (string filler in fillerOrder)
        {
            int count = fillerCounts[filler];
            parts.Add(count > 1 ? $"{filler[..1].ToUpperInvariant()}{filler[1..]} ×{count}" : filler.ToUpperInvariant());
        }
        if (falseStartCount > 0) parts.Add(falseStartCount > 1 ? $"false start ×{falseStartCount}" : "false start");
        parts.AddRange(otherLabels);
        return string.Join(" · ", parts);
    }
}

sealed class SpeechMarkerEngine
{
    public static readonly SpeechMarkerEngine Shared = new();

    readonly List<SpeechMarkerRule> rules;
    readonly Dictionary<Guid, SpeechMarkerHit> activeMarkers = new();
    readonly List<SpeechMarkerHit> history = new();

    // Prevents reentrant double-counting when streaming partial transcripts revise the same utterance.
    Dictionary<string, int> processedCounts = new();

    public IReadOnlyList<SpeechMarkerRule> Rules => rules;
    public IReadOnlyDictionary<Guid, SpeechMarkerHit> ActiveMarkers => activeMarkers;
    public IReadOnlyList<SpeechMarkerHit> History => history;
    public event Action? Changed;

    public SpeechMarkerEngine(IEnumerable<SpeechMarkerRule>? rules = null) =>
        this.rules = rules?.ToList() ?? new();

    public SpeechMarkerRule AddRule(SpeechMarkerRule rule)
    {
        int index = rules.FindIndex(existing => existing.Id == rule.Id);
        if (index >= 0) rules[index] = rule;
        else rules.Add(rule);
        Changed?.Invoke();
        return rule;
    }

    public void SetEnabled(bool enabled, Guid id)
    {
        int index = rules.FindIndex(rule => rule.Id == id);
        if (index < 0) return;
        rules[index] = rules[index] with { Enabled = enabled };
        Changed?.Invoke();
    }

    public void Pause(Guid id) => SetEnabled(false, id);
    public void Resume(Guid id) => SetEnabled(true, id);

    public void Remove(Guid id)
    {
        rules.RemoveAll(rule => rule.Id == id);
        activeMarkers.Remove(id);
        string prefix = id.ToString();
        processedCounts = processedCounts.Where(entry => !entry.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(entry => entry.Key, entry => entry.Value);
        Changed?.Invoke();
    }

    public void StopAll(RuleScope? scope = null)
    {
        if (scope != null)
        {
            var removed = rules.Where(rule => rule.Scope == scope).Select(rule => rule.Id).ToHashSet();
            rules.RemoveAll(rule => removed.Contains(rule.Id));
            foreach (var id in removed) activeMarkers.Remove(id);
        }
        else
        {
            rules.Clear();
            activeMarkers.Clear();
            processedCounts.Clear();
        }
        Changed?.Invoke();
    }

    public bool Reposition(MarkerPlacement placement) => Reposition(null, placement);

    public bool Reposition(Guid? ruleID, MarkerPlacement placement)
    {
        int index;
        if (ruleID is Guid wanted) index = rules.FindIndex(rule => rule.Id == wanted);
        else
        {
            index = rules.FindLastIndex(rule => rule.Enabled);
            if (index < 0) index = rules.Count - 1;
        }
        if (index < 0) return false;
        rules[index] = rules[index] with { Placement = placement };
        var id = rules[index].Id;
        if (activeMarkers.TryGetValue(id, out var existing))
            activeMarkers[id] = existing with { Id = Guid.NewGuid(), Placement = placement };
        Changed?.Invoke();
        return true;
    }

    /// Evaluates an utterance against all enabled speech-marker rules simultaneously.
    /// Suppresses false positives from media playback or assistant speech output.
    public List<SpeechMarkerHit> Evaluate(SpeechUtterance utterance)
    {
        var emitted = new List<SpeechMarkerHit>();
        if (utterance.IsMediaPlayback || utterance.IsAssistantSpeech) return emitted;

        for (int index = 0; index < rules.Count; index++)
        {
            var rule = rules[index];
            if (!rule.Enabled || !rule.MatchesSpeaker(utterance.Speaker)) continue;
            var allMatches = rule.Condition.Matches(utterance.Text);
            if (allMatches.Count == 0) continue;

            string key = $"{rule.Id}:{utterance.Id}";
            int previousCount = processedCounts.GetValueOrDefault(key);
            if (allMatches.Count <= previousCount) continue;

            int delta = allMatches.Count - previousCount;
            processedCounts[key] = allMatches.Count;
            string badge = SpeechMarkerHit.FormatBadge(allMatches);
            rules[index] = rule with { TotalHits = rule.TotalHits + delta, LastBadge = badge };

            var hit = new SpeechMarkerHit(
                Id: Guid.NewGuid(),
                RuleID: rule.Id,
                RuleLabel: rule.Label,
                Matches: allMatches,
                BadgeText: badge,
                Count: allMatches.Count,
                Placement: rule.Placement,
                Speaker: utterance.Speaker,
                UtteranceID: utterance.Id,
                Timestamp: utterance.Timestamp);
            activeMarkers[rule.Id] = hit;
            history.Add(hit);
            emitted.Add(hit);
        }

        if (emitted.Count > 0) Changed?.Invoke();
        return emitted;
    }

    public void ResetCounts()
    {
        for (int index = 0; index < rules.Count; index++)
            rules[index] = rules[index] with { TotalHits = 0, LastBadge = null };
        activeMarkers.Clear();
        history.Clear();
        processedCounts.Clear();
        Changed?.Invoke();
    }
}

sealed class SpeechMarkerMatchKindConverter : RuleCaseConverter<SpeechMarkerMatchKind>
{
    protected override SpeechMarkerMatchKind? Decode(string name, JsonObject body, JsonSerializerOptions options) => name switch
    {
        "filler" => new SpeechMarkerMatchKind.Filler(Text(body)),
        "falseStart" => new SpeechMarkerMatchKind.FalseStart(Text(body)),
        "keyword" => new SpeechMarkerMatchKind.Keyword(Text(body)),
        "pattern" => new SpeechMarkerMatchKind.Pattern(Text(body)),
        _ => null
    };
    protected override (string, JsonObject) Encode(SpeechMarkerMatchKind value, JsonSerializerOptions options) => value switch
    {
        SpeechMarkerMatchKind.Filler filler => ("filler", Payload(filler.Word)),
        SpeechMarkerMatchKind.FalseStart start => ("falseStart", Payload(start.Text)),
        SpeechMarkerMatchKind.Keyword keyword => ("keyword", Payload(keyword.Word)),
        SpeechMarkerMatchKind.Pattern pattern => ("pattern", Payload(pattern.Text)),
        _ => throw new JsonException("Unknown match kind.")
    };
}

sealed class SpeechMarkerConditionConverter : RuleCaseConverter<SpeechMarkerCondition>
{
    protected override SpeechMarkerCondition? Decode(string name, JsonObject body, JsonSerializerOptions options) => name switch
    {
        "fillerWords" => new SpeechMarkerCondition.FillerWords(),
        "falseStarts" => new SpeechMarkerCondition.FalseStarts(),
        "fillerOrFalseStart" => new SpeechMarkerCondition.FillerOrFalseStart(),
        "keywords" => new SpeechMarkerCondition.Keywords(body["_0"].Deserialize<string[]>(options) ?? Array.Empty<string>()),
        "regex" => new SpeechMarkerCondition.Regex(Text(body)),
        _ => null
    };
    protected override (string, JsonObject) Encode(SpeechMarkerCondition value, JsonSerializerOptions options) => value switch
    {
        SpeechMarkerCondition.FillerWords => ("fillerWords", new()),
        SpeechMarkerCondition.FalseStarts => ("falseStarts", new()),
        SpeechMarkerCondition.FillerOrFalseStart => ("fillerOrFalseStart", new()),
        SpeechMarkerCondition.Keywords keywords =>
            ("keywords", new() { ["_0"] = new JsonArray(keywords.Words.Select(word => (JsonNode?)word).ToArray()) }),
        SpeechMarkerCondition.Regex regex => ("regex", Payload(regex.Pattern)),
        _ => throw new JsonException("Unknown condition.")
    };
}

sealed class MarkerPlacementConverter : RuleCaseConverter<MarkerPlacement>
{
    protected override MarkerPlacement? Decode(string name, JsonObject body, JsonSerializerOptions options) => name switch
    {
        "aboveSpeaker" => new MarkerPlacement.AboveSpeaker(Text(body)),
        "aboveTile" => new MarkerPlacement.AboveTile(Text(body)),
        "topOverlay" => new MarkerPlacement.TopOverlay(),
        "custom" => new MarkerPlacement.Custom(Text(body, "label")),
        _ => null
    };
    protected override (string, JsonObject) Encode(MarkerPlacement value, JsonSerializerOptions options) => value switch
    {
        MarkerPlacement.AboveSpeaker above => ("aboveSpeaker", Payload(above.Speaker)),
        MarkerPlacement.AboveTile above => ("aboveTile", Payload(above.Tile)),
        MarkerPlacement.Custom custom => ("custom", new() { ["label"] = custom.Name }),
        _ => ("topOverlay", new())
    };
}
