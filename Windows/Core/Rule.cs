using System.Text.Json.Serialization;

namespace DoomsMagic;

[JsonConverter(typeof(SoundCueConverter))]
sealed class SoundCue
{
    public static readonly SoundCue Snap = new("finger_snapping", "snap");
    public static readonly SoundCue Clap = new("clapping", "clap");
    public static readonly IReadOnlyList<SoundCue> AllCases = new[] { Snap, Clap };

    public string RawValue { get; }
    public string Name { get; }
    public string LegacyKey => "soundRule." + RawValue;

    SoundCue(string rawValue, string name) { RawValue = rawValue; Name = name; }

    public static SoundCue? FromRawValue(string? rawValue) => AllCases.FirstOrDefault(cue => cue.RawValue == rawValue);
    public override string ToString() => Name;
}

[JsonConverter(typeof(RuleScopeConverter))]
abstract record RuleScope
{
    [JsonConverter(typeof(RuleScopeConverter))] public sealed record Durable : RuleScope;
    [JsonConverter(typeof(RuleScopeConverter))] public sealed record Session : RuleScope;
    [JsonConverter(typeof(RuleScopeConverter))] public sealed record Application(string Name) : RuleScope;

    public bool IsPersistent => this is not Session;

    public int Specificity => this switch { Durable => 0, Application => 1, _ => 2 };

    public string Label => this switch
    {
        Durable => "Durable",
        Application app => $"In {app.Name}",
        _ => "This session"
    };

    public bool Applies(string? activeApp) =>
        this is not Application target ||
        (activeApp != null && RuleTrigger.Normalized(activeApp) == RuleTrigger.Normalized(target.Name));
}

[JsonConverter(typeof(RuleTriggerConverter))]
abstract record RuleTrigger
{
    [JsonConverter(typeof(RuleTriggerConverter))] public sealed record Instruction : RuleTrigger;
    [JsonConverter(typeof(RuleTriggerConverter))] public sealed record Phrase(string Text) : RuleTrigger;
    [JsonConverter(typeof(RuleTriggerConverter))] public sealed record Application(string Name) : RuleTrigger;
    [JsonConverter(typeof(RuleTriggerConverter))] public sealed record Sound(SoundCue Cue) : RuleTrigger;

    const string Punctuation = "“”\".,!?";

    public static string Normalized(string text)
    {
        string lower = text.ToLowerInvariant();
        int start = 0, end = lower.Length;
        while (start < end && Trimmed(lower[start])) start++;
        while (end > start && Trimmed(lower[end - 1])) end--;
        return string.Join(" ", lower[start..end].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    static bool Trimmed(char c) => char.IsWhiteSpace(c) || Punctuation.Contains(c);

    public string Label => this switch
    {
        Phrase phrase => $"Say “{phrase.Text}”",
        Application app => $"Open {app.Name}",
        Sound sound => char.ToUpperInvariant(sound.Cue.Name[0]) + sound.Cue.Name[1..],
        _ => "Model instruction"
    };

    public bool Matches(RuleTrigger other) => (this, other) switch
    {
        (Phrase a, Phrase b) => Normalized(a.Text) == Normalized(b.Text),
        (Application a, Application b) => Normalized(a.Name) == Normalized(b.Name),
        _ => this == other
    };
}

[JsonConverter(typeof(RuleConverter))]
sealed record Rule
{
    public Guid Id { get; init; }
    public RuleTrigger Trigger { get; init; }
    public string Task { get; init; }
    public bool Enabled { get; init; }
    public RuleScope Scope { get; init; }
    public SpeechMarkerCondition? SpeechCondition { get; init; }
    public MarkerPlacement? MarkerPlacement { get; init; }
    public int Revision { get; init; }

    public Rule(
        RuleTrigger trigger,
        string task,
        bool enabled = true,
        RuleScope? scope = null,
        SpeechMarkerCondition? speechCondition = null,
        MarkerPlacement? markerPlacement = null,
        int revision = 0,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Trigger = trigger;
        Task = task;
        Enabled = enabled;
        Scope = scope ?? new RuleScope.Durable();
        SpeechCondition = speechCondition;
        MarkerPlacement = markerPlacement;
        Revision = revision;
    }

    public bool IsSpeechMarker => SpeechCondition != null;

    public string Summary => Trigger switch
    {
        RuleTrigger.Instruction => Task,
        RuleTrigger.Sound sound => $"{Task} on {sound.Cue.Name}",
        _ => $"{Trigger.Label} → {Task}"
    };

    public const string StorageKey = "doomsmagic.rules.v1";

    public static List<Rule> Load(UserDefaults defaults)
    {
        if (defaults.Data(StorageKey) is byte[] data)
        {
            // Damaged rules of any kind load as none, as on the Mac: one bad entry empties the whole list.
            try { return (JsonSerializer.Deserialize<List<Rule>>(data, Json.Options) ?? new()).Where(rule => rule.Scope.IsPersistent).ToList(); }
            catch (Exception) { return new(); }
        }
        var migrated = new List<Rule>();
        foreach (var cue in SoundCue.AllCases)
            if (defaults.String(cue.LegacyKey) is string action)
                migrated.Add(new Rule(new RuleTrigger.Sound(cue), action));
        return migrated;
    }

    public static List<Rule> Save(IEnumerable<Rule> rules, UserDefaults defaults)
    {
        var durable = rules.Where(rule => rule.Scope.IsPersistent).ToList();
        defaults.Set(JsonSerializer.SerializeToUtf8Bytes(durable, Json.Options), StorageKey);
        foreach (var cue in SoundCue.AllCases) defaults.RemoveObject(cue.LegacyKey);
        return durable;
    }

    public static string ModelRequest(
        string request,
        IEnumerable<Rule> rules,
        string? activeApp = null,
        IEnumerable<TaskMemoryItem>? taskContext = null)
    {
        var resolved = RuleResolver.Resolve(rules, activeApp, request);
        var preferences = resolved.ActiveInstructions.Select(rule => rule.Task).ToList();
        var contextLines = (taskContext ?? Array.Empty<TaskMemoryItem>())
            .Select(item => $"{item.Kind.Label} ({item.Key}): {item.Value}").ToList();
        if (preferences.Count == 0 && contextLines.Count == 0) return request;

        var sections = new List<string>();
        if (preferences.Count > 0)
            sections.Add("Standing user instructions, when relevant to this request:\n" + string.Join("\n", preferences));
        if (contextLines.Count > 0)
            sections.Add("Temporary session context (current task only):\n" + string.Join("\n", contextLines));
        sections.Add("Preserve the required response format. The current request takes precedence.");
        sections.Add($"Current request: {request}");
        return string.Join("\n", sections);
    }
}

abstract record RuleCommand
{
    public sealed record Save(RuleTrigger Trigger, string Task) : RuleCommand;
    public sealed record Forget(string Name) : RuleCommand;
    public sealed record List : RuleCommand;

    static readonly string[] listing =
        { "show rules", "show my rules", "list rules", "show sound rules", "what are my rules", "manage rules" };
    static readonly string[] sounds = { "snap", "clap", "snapping", "clapping" };

    const string Prefix =
        @"(?i)^(?:remember(?: that)?|(?:save |add |new )?(?:a )?rule|from now on|custom instruction)(?:\s*[:,]\s*|\s+)";
    // Keep the task verbatim, including capitalization and punctuation in note contents.
    const string Event =
        @"^(?i)(?:when|whenever|if) I (say|type|open|activate|switch to) (.+?)(?:\s*[,=:]\s*(?:then )?|\s+then\s+|[”""]\s+)(.+)\z";

    public static RuleCommand? From(string input)
    {
        string text = Regex.Replace(input.Trim(), @"(?i)^please\s+", "", RegexOptions.CultureInvariant);
        string normalized = RuleTrigger.Normalized(text);
        if (listing.Contains(normalized)) return new List();
        var forget = Regex.Match(normalized, @"^(?:forget|remove|delete) (?:the |my )?(?:rule (.+)|(.+) rule|(snap|clap))\z", RegexOptions.CultureInvariant);
        if (forget.Success)
            return new Forget(forget.Groups.Cast<Group>().Skip(1).First(group => group.Success).Value);

        string body = Regex.Replace(text, Prefix, "", RegexOptions.CultureInvariant);
        bool isExplicit = body != text;
        if (body.Length == 0) return null;

        var happened = Regex.Match(body, Event, RegexOptions.CultureInvariant);
        if (happened.Success)
        {
            string name = happened.Groups[2].Value.Trim(' ', '“', '”', '"');
            if (RuleTrigger.Normalized(name).Length == 0) return null;
            bool phrase = happened.Groups[1].Value.ToLowerInvariant() is "say" or "type";
            return new Save(phrase ? new RuleTrigger.Phrase(name) : new RuleTrigger.Application(name), happened.Groups[3].Value);
        }
        var separator = Regex.Match(body, " +=>? +", RegexOptions.CultureInvariant);
        if (isExplicit && separator.Success && Regex.IsMatch(text, @"(?i)^(?:(?:save |add |new )?(?:a )?rule)\b", RegexOptions.CultureInvariant))
        {
            string key = body[..separator.Index];
            string task = body[(separator.Index + separator.Length)..];
            if (key.Length > 0 && task.Length > 0 && !sounds.Contains(key.ToLowerInvariant()))
                return new Save(new RuleTrigger.Phrase(key), task);
        }

        if (normalized.Contains("snap") || normalized.Contains("clap"))
        {
            foreach (var cue in SoundCue.AllCases)
            {
                string sound = cue == SoundCue.Snap ? "snap(?:ping| my fingers| my finger| fingers)?" : "clap(?:ping| my hands)?";
                const string condition = "(?:on (?:a )?|(?:when|whenever|if) (?:i |you hear (?:a |me )?))";
                string before = $@"(?i)^{condition}?{sound}[,.:!=\s]+(?:then |means |to |please |i want you to )?(.+)\z";
                string after = $@"(?i)^(.+) {condition}{sound}[.!?]*\z";
                foreach (string pattern in new[] { before, after })
                {
                    var match = Regex.Match(body, pattern, RegexOptions.CultureInvariant);
                    if (!match.Success) continue;
                    string command = match.Groups[1].Value;
                    var native = NativeRuleAction.From(command);
                    if (!isExplicit && native == null && !Regex.IsMatch(body, "(?i)^(when|whenever|if|on) |=", RegexOptions.CultureInvariant)) continue;
                    return new Save(new RuleTrigger.Sound(cue), native?.RawValue ?? command);
                }
            }
        }
        bool conditional = normalized.StartsWith("when ", StringComparison.Ordinal) && normalized.Contains(',') && !body.EndsWith('?');
        bool standingPreference = normalized.StartsWith("prefer ", StringComparison.Ordinal) && !body.EndsWith('?');
        if (isExplicit || conditional || standingPreference || normalized.StartsWith("always ", StringComparison.Ordinal) ||
            normalized.StartsWith("never ", StringComparison.Ordinal) || normalized.StartsWith("whenever ", StringComparison.Ordinal))
            return new Save(new RuleTrigger.Instruction(), body);
        return null;
    }
}

// These state changes are handled locally. All other tasks use the normal request router.
sealed class NativeRuleAction
{
    public static readonly NativeRuleAction Exit = new("Exit full screen");
    public static readonly NativeRuleAction Enter = new("Enter full screen");
    public static readonly NativeRuleAction Dismiss = new("Dismiss reply");
    public static readonly NativeRuleAction Stop = new("Stop listening");

    public string RawValue { get; }
    NativeRuleAction(string rawValue) => RawValue = rawValue;

    public static NativeRuleAction? FromRawValue(string? rawValue) =>
        new[] { Exit, Enter, Dismiss, Stop }.FirstOrDefault(action => action.RawValue == rawValue);

    public static NativeRuleAction? From(string task) =>
        RuleTrigger.Normalized(task).Replace("-", " ").Replace("fullscreen", "full screen") switch
        {
            "exit full screen" or "exit full screen mode" or "leave full screen" or "un full screen" or
                "unfull screen" or "get out of full screen" => Exit,
            "enter full screen" or "go full screen" or "full screen" => Enter,
            "dismiss reply" or "dismiss the reply" or "hide the reply" => Dismiss,
            "stop listening" => Stop,
            _ => null
        };

    public override string ToString() => RawValue;
}

/// Reads and writes enums with payloads in the shape the Mac app stores them,
/// for example {"phrase":{"_0":"morning"}}, so saved rules mean the same on both.
abstract class RuleCaseConverter<T> : JsonConverter<T> where T : class
{
    protected abstract T? Decode(string name, JsonObject body, JsonSerializerOptions options);
    protected abstract (string Name, JsonObject Body) Encode(T value, JsonSerializerOptions options);

    public override bool CanConvert(Type type) => typeof(T).IsAssignableFrom(type);

    public override T? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (JsonNode.Parse(ref reader) is JsonObject outer && outer.Count == 1)
        {
            var (name, body) = outer.First();
            if (Decode(name, body as JsonObject ?? new JsonObject(), options) is T value) return value;
        }
        throw new JsonException($"Unknown {typeof(T).Name}.");
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        var (name, body) = Encode(value, options);
        writer.WriteStartObject();
        writer.WritePropertyName(name);
        body.WriteTo(writer, options);
        writer.WriteEndObject();
    }

    protected static JsonObject Payload(string? value) => new() { ["_0"] = value };
    protected static string Text(JsonObject body, string key = "_0") =>
        body[key]?.GetValue<string>() ?? throw new JsonException("Missing value.");
}

sealed class SoundCueConverter : JsonConverter<SoundCue>
{
    public override SoundCue Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        SoundCue.FromRawValue(reader.GetString()) ?? throw new JsonException("Unknown sound.");
    public override void Write(Utf8JsonWriter writer, SoundCue value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.RawValue);
}

sealed class RuleScopeConverter : RuleCaseConverter<RuleScope>
{
    protected override RuleScope? Decode(string name, JsonObject body, JsonSerializerOptions options) => name switch
    {
        "durable" => new RuleScope.Durable(),
        "session" => new RuleScope.Session(),
        "application" => new RuleScope.Application(Text(body)),
        _ => null
    };
    protected override (string, JsonObject) Encode(RuleScope value, JsonSerializerOptions options) => value switch
    {
        RuleScope.Application app => ("application", Payload(app.Name)),
        RuleScope.Session => ("session", new()),
        _ => ("durable", new())
    };
}

sealed class RuleTriggerConverter : RuleCaseConverter<RuleTrigger>
{
    protected override RuleTrigger? Decode(string name, JsonObject body, JsonSerializerOptions options) => name switch
    {
        "instruction" => new RuleTrigger.Instruction(),
        "phrase" => new RuleTrigger.Phrase(Text(body)),
        "application" => new RuleTrigger.Application(Text(body)),
        "sound" => SoundCue.FromRawValue(Text(body)) is SoundCue cue ? new RuleTrigger.Sound(cue) : null,
        _ => null
    };
    protected override (string, JsonObject) Encode(RuleTrigger value, JsonSerializerOptions options) => value switch
    {
        RuleTrigger.Phrase phrase => ("phrase", Payload(phrase.Text)),
        RuleTrigger.Application app => ("application", Payload(app.Name)),
        RuleTrigger.Sound sound => ("sound", Payload(sound.Cue.RawValue)),
        _ => ("instruction", new())
    };
}

sealed class RuleConverter : JsonConverter<Rule>
{
    public override Rule Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (JsonNode.Parse(ref reader) is not JsonObject o) throw new JsonException("A rule is an object.");
        return new Rule(
            id: o["id"] is JsonNode id ? Guid.Parse(id.GetValue<string>()) : null,
            trigger: o["trigger"].Deserialize<RuleTrigger>(options) ?? throw new JsonException("Missing trigger."),
            task: o["task"]?.GetValue<string>() ?? throw new JsonException("Missing task."),
            enabled: o["enabled"]?.GetValue<bool>() ?? true,
            scope: o["scope"].Deserialize<RuleScope>(options),
            speechCondition: o["speechCondition"].Deserialize<SpeechMarkerCondition>(options),
            markerPlacement: o["markerPlacement"].Deserialize<MarkerPlacement>(options),
            revision: o["revision"]?.GetValue<int>() ?? 0);
    }

    public override void Write(Utf8JsonWriter writer, Rule value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("id", value.Id.ToString().ToUpperInvariant());
        writer.WritePropertyName("trigger");
        JsonSerializer.Serialize(writer, value.Trigger, options);
        writer.WriteString("task", value.Task);
        writer.WriteBoolean("enabled", value.Enabled);
        writer.WritePropertyName("scope");
        JsonSerializer.Serialize(writer, value.Scope, options);
        if (value.SpeechCondition != null)
        {
            writer.WritePropertyName("speechCondition");
            JsonSerializer.Serialize(writer, value.SpeechCondition, options);
        }
        if (value.MarkerPlacement != null)
        {
            writer.WritePropertyName("markerPlacement");
            JsonSerializer.Serialize(writer, value.MarkerPlacement, options);
        }
        writer.WriteNumber("revision", value.Revision);
        writer.WriteEndObject();
    }
}
