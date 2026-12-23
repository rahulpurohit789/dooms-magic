using System.Globalization;
using System.Text.Json.Serialization;

namespace DoomsMagic;

[JsonConverter(typeof(TaskMemoryKindConverter))]
sealed class TaskMemoryKind
{
    public static readonly TaskMemoryKind Score = new("score", "Score");
    public static readonly TaskMemoryKind Draft = new("draft", "Draft");
    public static readonly TaskMemoryKind Fact = new("fact", "Task fact");
    public static readonly TaskMemoryKind SessionContext = new("sessionContext", "Session context");
    public static readonly IReadOnlyList<TaskMemoryKind> AllCases = new[] { Score, Draft, Fact, SessionContext };

    public string RawValue { get; }
    public string Label { get; }

    TaskMemoryKind(string rawValue, string label) { RawValue = rawValue; Label = label; }

    public static TaskMemoryKind? FromRawValue(string? rawValue) => AllCases.FirstOrDefault(kind => kind.RawValue == rawValue);
    public override string ToString() => RawValue;
}

sealed record TaskMemoryItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string TaskID { get; init; } = "default";
    public string Key { get; init; } = "";
    public string Value { get; init; } = "";
    public int? NumericValue { get; init; }
    public TaskMemoryKind Kind { get; init; } = TaskMemoryKind.Fact;
    public RuleScope Scope { get; init; } = new RuleScope.Session();
    public int Round { get; init; } = 1;
    public int Revision { get; init; }

    [JsonConstructor]
    TaskMemoryItem() { }

    public TaskMemoryItem(
        string key,
        string value,
        string taskID = "default",
        int? numericValue = null,
        TaskMemoryKind? kind = null,
        RuleScope? scope = null,
        int round = 1,
        int revision = 0,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        TaskID = taskID;
        Key = key;
        Value = value;
        NumericValue = numericValue;
        Kind = kind ?? TaskMemoryKind.Fact;
        Scope = scope ?? new RuleScope.Session();
        Round = round;
        Revision = revision;
    }
}

sealed record ScoreRoundSnapshot(int Round, IReadOnlyDictionary<string, int> Scores)
{
    public bool Equals(ScoreRoundSnapshot? other) =>
        other != null && Round == other.Round && Scores.Count == other.Scores.Count &&
        Scores.All(entry => other.Scores.TryGetValue(entry.Key, out int value) && value == entry.Value);
    public override int GetHashCode() => Round;
}

abstract record TaskMemoryCommand
{
    public sealed record SetScore(IReadOnlyList<string> Participants, int Value, string TaskID) : TaskMemoryCommand
    {
        public bool Equals(SetScore? other) =>
            other != null && Participants.SequenceEqual(other.Participants) && Value == other.Value && TaskID == other.TaskID;
        public override int GetHashCode() => HashCode.Combine(Value, TaskID, Participants.Count);
    }
    public sealed record AdjustScore(string Participant, int Delta, string TaskID) : TaskMemoryCommand;
    public sealed record AdvanceRound(string TaskID) : TaskMemoryCommand;
    public sealed record SaveDraft(string Key, string Text, string TaskID) : TaskMemoryCommand;
    public sealed record SetFact(string Key, string Value, string TaskID) : TaskMemoryCommand;
    public sealed record InspectMemory : TaskMemoryCommand;
    public sealed record ResetMemory : TaskMemoryCommand;

    static readonly string[] reset =
    {
        "reset memory", "reset doomsmagic memory", "reset doomsmagic's memory", "reset skydive memory",
        "reset skydive's memory", "clear memory", "clear session memory", "forget task state"
    };
    static readonly string[] inspect =
    {
        "show memory", "inspect memory", "what is in memory", "what's in memory",
        "show task memory", "show session memory"
    };
    static readonly string[] nextRound = { "next round", "start round 2", "start next round", "new round" };
    static readonly string[] numbers = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten" };

    public static TaskMemoryCommand? Parse(string input, string defaultTaskID = "default")
    {
        string trimmed = Regex.Replace(input.Trim(), @"(?i)^please\s+", "");
        string normalized = RuleTrigger.Normalized(trimmed);
        if (normalized.Length == 0) return null;

        if (reset.Contains(AppName.Folded(normalized))) return new ResetMemory();
        if (inspect.Contains(normalized)) return new InspectMemory();
        if (nextRound.Contains(normalized)) return new AdvanceRound(defaultTaskID);

        // "give us a score of zero", "set our scores to 0", "give us scores of 0"
        var match = Regex.Match(normalized, @"^(?:give us|set (?:us|our|both|everyone)) (?:a )?scores? (?:of|to) ([a-z0-9-]+)\z");
        if (match.Success && ParseIntToken(match.Groups[1].Value) is int everyone)
            return new SetScore(new[] { "Player 1", "Player 2" }, everyone, defaultTaskID);

        // "give Alex a score of 2" / "set Alex's score to 3"
        match = Regex.Match(normalized, @"^(?:give|set) ([a-z0-9 ]+?)(?:'s)? (?:a )?score (?:of|to) ([a-z0-9-]+)\z");
        if (match.Success && ParseIntToken(match.Groups[2].Value) is int value)
        {
            string participant = match.Groups[1].Value.Trim();
            if (participant.Length > 0) return new SetScore(new[] { Capitalized(participant) }, value, defaultTaskID);
        }

        // "add 1 to Alex's score" / "give Alex 1 point"
        match = Regex.Match(normalized, @"^add ([a-z0-9-]+)(?: points?)? to ([a-z0-9 ]+?)(?:'s)? score\z");
        if (match.Success && ParseIntToken(match.Groups[1].Value) is int added)
        {
            string participant = match.Groups[2].Value.Trim();
            if (participant.Length > 0) return new AdjustScore(Capitalized(participant), added, defaultTaskID);
        }
        match = Regex.Match(normalized, @"^give ([a-z0-9 ]+?) ([a-z0-9-]+) points?\z");
        if (match.Success && ParseIntToken(match.Groups[2].Value) is int given)
        {
            string participant = match.Groups[1].Value.Trim();
            if (participant.Length > 0) return new AdjustScore(Capitalized(participant), given, defaultTaskID);
        }

        return null;
    }

    static int? ParseIntToken(string token)
    {
        if (int.TryParse(token, System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out int number)) return number;
        int index = Array.IndexOf(numbers, token.ToLowerInvariant());
        return index < 0 ? null : index;
    }

    static string Capitalized(string text)
    {
        var result = new StringBuilder(text.Length);
        bool start = true;
        foreach (char c in text)
        {
            result.Append(start ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c));
            start = !char.IsLetterOrDigit(c) && c != '\'';
        }
        return result.ToString();
    }
}

/// Session-scoped retained task state, intentionally separate from durable standing rules.
/// A fresh launch creates a fresh store so temporary task context never silently leaks across restarts.
sealed class TaskMemoryStore
{
    public static readonly TaskMemoryStore Shared = new();

    readonly List<TaskMemoryItem> items = new();
    readonly Dictionary<string, List<ScoreRoundSnapshot>> roundHistory = new();
    readonly Dictionary<string, int> currentRound = new();
    readonly Dictionary<string, string> pausedDrafts = new();
    int nextRevision = 1;

    public IReadOnlyList<TaskMemoryItem> Items => items;
    public IReadOnlyDictionary<string, List<ScoreRoundSnapshot>> RoundHistory => roundHistory;
    public IReadOnlyDictionary<string, int> CurrentRound => currentRound;
    public IReadOnlyDictionary<string, string> PausedDrafts => pausedDrafts;
    public event Action? Changed;

    public bool IsEmpty => items.Count == 0 && roundHistory.Count == 0 && pausedDrafts.Count == 0;

    public void SetScore(string participant, int value, string taskID = "default", int? round = null)
    {
        int activeRound = round ?? currentRound.GetValueOrDefault(taskID, 1);
        currentRound[taskID] = activeRound;
        UpsertItem(taskID, participant, value.ToString(System.Globalization.CultureInfo.InvariantCulture), value,
            TaskMemoryKind.Score, activeRound);
        RecordRoundSnapshot(taskID, activeRound);
        Changed?.Invoke();
    }

    public void AdjustScore(string participant, int delta, string taskID = "default", int? round = null) =>
        SetScore(participant, (Score(participant, taskID) ?? 0) + delta, taskID, round);

    public int? Score(string participant, string taskID = "default")
    {
        string target = RuleTrigger.Normalized(participant);
        return items.FirstOrDefault(item =>
            item.TaskID == taskID && item.Kind == TaskMemoryKind.Score && RuleTrigger.Normalized(item.Key) == target)?.NumericValue;
    }

    public Dictionary<string, int> Scores(string taskID = "default")
    {
        var map = new Dictionary<string, int>();
        foreach (var item in items)
            if (item.TaskID == taskID && item.Kind == TaskMemoryKind.Score && item.NumericValue is int numeric)
                map[item.Key] = numeric;
        return map;
    }

    public int AdvanceRound(string taskID = "default")
    {
        int next = currentRound.GetValueOrDefault(taskID, 1) + 1;
        currentRound[taskID] = next;
        RecordRoundSnapshot(taskID, next);
        Changed?.Invoke();
        return next;
    }

    public IReadOnlyList<ScoreRoundSnapshot> ScoreHistory(string taskID = "default") =>
        roundHistory.TryGetValue(taskID, out var history) ? history : Array.Empty<ScoreRoundSnapshot>();

    public void SaveDraft(string text, string key = "draft", string taskID = "default")
    {
        pausedDrafts[$"{taskID}::{key}"] = text;
        UpsertItem(taskID, key, text, null, TaskMemoryKind.Draft, currentRound.GetValueOrDefault(taskID, 1));
        Changed?.Invoke();
    }

    public string? Draft(string key = "draft", string taskID = "default") =>
        pausedDrafts.GetValueOrDefault($"{taskID}::{key}");

    public void SetFact(string key, string value, string taskID = "default")
    {
        UpsertItem(taskID, key, value, null, TaskMemoryKind.Fact, currentRound.GetValueOrDefault(taskID, 1));
        Changed?.Invoke();
    }

    public string? Fact(string key, string taskID = "default")
    {
        string target = RuleTrigger.Normalized(key);
        return items.FirstOrDefault(item =>
            item.TaskID == taskID && item.Kind == TaskMemoryKind.Fact && RuleTrigger.Normalized(item.Key) == target)?.Value;
    }

    public List<TaskMemoryItem> ItemsFor(string taskID) => items.Where(item => item.TaskID == taskID).ToList();

    public string Apply(TaskMemoryCommand command)
    {
        switch (command)
        {
            case TaskMemoryCommand.SetScore set:
                foreach (string participant in set.Participants) SetScore(participant, set.Value, set.TaskID);
                return string.Create(CultureInfo.InvariantCulture, $"Score set to {set.Value} for {string.Join(", ", set.Participants)}.");
            case TaskMemoryCommand.AdjustScore adjust:
                AdjustScore(adjust.Participant, adjust.Delta, adjust.TaskID);
                return string.Create(CultureInfo.InvariantCulture, $"{adjust.Participant} score is now {Score(adjust.Participant, adjust.TaskID) ?? adjust.Delta}.");
            case TaskMemoryCommand.AdvanceRound advance:
                return string.Create(CultureInfo.InvariantCulture, $"Advanced to round {AdvanceRound(advance.TaskID)}.");
            case TaskMemoryCommand.SaveDraft draft:
                SaveDraft(draft.Text, draft.Key, draft.TaskID);
                return $"Saved draft “{draft.Key}”.";
            case TaskMemoryCommand.SetFact fact:
                SetFact(fact.Key, fact.Value, fact.TaskID);
                return $"Noted {fact.Key}: {fact.Value}.";
            case TaskMemoryCommand.InspectMemory:
                return items.Count == 0 ? "Memory is empty." : $"{items.Count} retained task item(s).";
            default:
                ResetMemory();
                return "Session memory cleared.";
        }
    }

    public void ClearTask(string taskID)
    {
        items.RemoveAll(item => item.TaskID == taskID);
        roundHistory.Remove(taskID);
        currentRound.Remove(taskID);
        string prefix = $"{taskID}::";
        foreach (string key in pausedDrafts.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            pausedDrafts.Remove(key);
        Changed?.Invoke();
    }

    /// Resets retained session task state without modifying durable standing rules.
    public void ResetMemory()
    {
        items.Clear();
        roundHistory.Clear();
        currentRound.Clear();
        pausedDrafts.Clear();
        Changed?.Invoke();
    }

    void UpsertItem(string taskID, string key, string value, int? numericValue, TaskMemoryKind kind, int round)
    {
        int revision = nextRevision++;
        string target = RuleTrigger.Normalized(key);
        int index = items.FindIndex(item =>
            item.TaskID == taskID && item.Kind == kind && RuleTrigger.Normalized(item.Key) == target);
        if (index >= 0)
            items[index] = items[index] with { Value = value, NumericValue = numericValue, Round = round, Revision = revision };
        else
            items.Add(new TaskMemoryItem(key, value, taskID, numericValue, kind, new RuleScope.Session(), round, revision));
    }

    void RecordRoundSnapshot(string taskID, int round)
    {
        var snapshot = new ScoreRoundSnapshot(round, Scores(taskID));
        if (!roundHistory.TryGetValue(taskID, out var history)) roundHistory[taskID] = history = new();
        int index = history.FindIndex(entry => entry.Round == round);
        if (index >= 0) history[index] = snapshot;
        else history.Add(snapshot);
    }
}

sealed class TaskMemoryKindConverter : JsonConverter<TaskMemoryKind>
{
    public override TaskMemoryKind Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        TaskMemoryKind.FromRawValue(reader.GetString()) ?? throw new JsonException("Unknown memory kind.");
    public override void Write(Utf8JsonWriter writer, TaskMemoryKind value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.RawValue);
}
