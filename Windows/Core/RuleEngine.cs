namespace DoomsMagic;

enum RuleConflictKind
{
    DomainPreference,
    Polarity,
    DuplicateTrigger
}

sealed record RuleConflict
{
    public string Id { get; }
    public RuleConflictKind Kind { get; }
    public Rule Winner { get; }
    public Rule Loser { get; }
    public string? Domain { get; }
    public string Reason { get; }

    public RuleConflict(RuleConflictKind kind, Rule winner, Rule loser, string? domain = null, string reason = "")
    {
        string name = kind.ToString();
        Id = $"{char.ToLowerInvariant(name[0])}{name[1..]}:{Upper(winner.Id)}:{Upper(loser.Id)}";
        Kind = kind;
        Winner = winner;
        Loser = loser;
        Domain = domain;
        Reason = reason;
    }

    static string Upper(Guid id) => id.ToString().ToUpperInvariant();
}

sealed record DomainPreference(string Domain, string Value);

sealed record ResolvedRuleSet(
    IReadOnlyList<Rule> ActiveInstructions,
    IReadOnlyList<RuleConflict> Conflicts,
    IReadOnlyDictionary<string, DomainPreference> DomainPreferences)
{
    public string? PreferredValue(string domain) =>
        DomainPreferences.TryGetValue(RuleConflictDetector.CanonicalDomain(domain), out var preference) ? preference.Value : null;

    public bool Equals(ResolvedRuleSet? other) =>
        other != null && ActiveInstructions.SequenceEqual(other.ActiveInstructions) &&
        Conflicts.SequenceEqual(other.Conflicts) && DomainPreferences.Count == other.DomainPreferences.Count &&
        DomainPreferences.All(entry => other.DomainPreferences.TryGetValue(entry.Key, out var value) && value == entry.Value);
    public override int GetHashCode() => HashCode.Combine(ActiveInstructions.Count, Conflicts.Count, DomainPreferences.Count);
}

static class RuleConflictDetector
{
    static readonly Regex domainRegex = new(
        @"(?i)\b(?:always\s+)?(?:use|prefer|open|send\s+with|draft\s+in)\s+(.+?)\s+(?:for|as\s+(?:my\s+)?(?:default\s+)?)\s*(.+?)[.!?]*$", RegexOptions.CultureInvariant);

    static readonly Regex polarityAlwaysRegex = new(@"(?i)^(?:always|please\s+always)\s+(.+?)[.!?]*$", RegexOptions.CultureInvariant);

    static readonly Regex polarityNeverRegex = new(@"(?i)^(?:never|do\s+not|don't|dont)\s+(.+?)[.!?]*$", RegexOptions.CultureInvariant);

    public static string CanonicalDomain(string raw)
    {
        string cleaned = string.Join(" ", Regex.Replace(RuleTrigger.Normalized(raw), @"\b(my|the|all|default|app|client)\b", "", RegexOptions.CultureInvariant)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return cleaned switch
        {
            "email" or "emails" or "mail" or "e-mail" or "drafting email" or "email drafts" => "email",
            "browser" or "web" or "web browsing" or "links" => "browser",
            "calendar" or "events" or "scheduling" or "meetings" => "calendar",
            "notes" or "note taking" or "writing notes" => "notes",
            "music" or "audio" or "songs" or "playlists" => "music",
            "units" or "measurements" or "temperature" => "units",
            _ => cleaned
        };
    }

    public static DomainPreference? ExtractDomainPreference(string task)
    {
        var match = domainRegex.Match(task.Trim());
        if (!match.Success) return null;
        string value = match.Groups[1].Value.Trim().Trim('“', '”', '"').Trim();
        string domain = CanonicalDomain(match.Groups[2].Value);
        return value.Length == 0 || domain.Length == 0 ? null : new DomainPreference(domain, value);
    }

    public static (bool Positive, string Subject)? ExtractPolarity(string task)
    {
        string trimmed = task.Trim();
        foreach (var (regex, positive) in new[] { (polarityAlwaysRegex, true), (polarityNeverRegex, false) })
        {
            var match = regex.Match(trimmed);
            if (!match.Success) continue;
            string subject = RuleTrigger.Normalized(match.Groups[1].Value);
            return subject.Length == 0 ? null : (positive, subject);
        }
        return null;
    }

    public static IReadOnlyList<RuleConflict> Detect(IEnumerable<Rule> rules, string? activeApp = null) =>
        RuleResolver.Resolve(rules, activeApp, null).Conflicts;
}

static class RuleResolver
{
    /// Resolves enabled instruction rules with deterministic precedence:
    /// 1. More specific scope (session > app > durable) wins.
    /// 2. Higher revision wins; if equal, later position in the list wins.
    public static ResolvedRuleSet Resolve(IEnumerable<Rule> rules, string? activeApp = null, string? request = null)
    {
        var indexed = rules.Select((rule, index) => (Index: index, Rule: rule))
            .Where(entry => entry.Rule.Enabled && entry.Rule.Scope.Applies(activeApp)).ToList();

        var conflicts = new List<RuleConflict>();
        var losers = new HashSet<Guid>();

        // 1. Domain preference conflicts among instruction rules (e.g. "Use Outlook for email" vs "Use Gmail for email").
        var byDomain = new Groups<(int Index, Rule Rule, DomainPreference Pref)>();
        // 2. Direct polarity conflicts ("Always X" vs "Never X").
        var bySubject = new Groups<(int Index, Rule Rule, bool Positive)>();
        // 3. Duplicate non-instruction triggers (e.g. two enabled rules for the same phrase/app/sound).
        var nonInstruction = new List<(int Index, Rule Rule)>();

        foreach (var (index, rule) in indexed)
        {
            if (rule.Trigger is RuleTrigger.Instruction)
            {
                if (rule.IsSpeechMarker) continue;
                if (RuleConflictDetector.ExtractDomainPreference(rule.Task) is DomainPreference pref)
                    byDomain.Add(pref.Domain, (index, rule, pref));
                if (RuleConflictDetector.ExtractPolarity(rule.Task) is (bool positive, string subject))
                    bySubject.Add(subject, (index, rule, positive));
            }
            else nonInstruction.Add((index, rule));
        }

        var resolvedDomains = new Dictionary<string, DomainPreference>();

        foreach (var (domain, group) in byDomain.Items)
        {
            var sorted = group.OrderByDescending(entry => Rank(entry.Rule, entry.Index)).ToList();
            var top = sorted[0];
            resolvedDomains[domain] = top.Pref;
            foreach (var challenger in sorted.Skip(1))
            {
                if (RuleTrigger.Normalized(challenger.Pref.Value) == RuleTrigger.Normalized(top.Pref.Value)) continue;
                losers.Add(challenger.Rule.Id);
                conflicts.Add(new RuleConflict(RuleConflictKind.DomainPreference, top.Rule, challenger.Rule, domain,
                    $"“{top.Pref.Value}” overrides “{challenger.Pref.Value}” for {domain}."));
            }
        }

        foreach (var (subject, group) in bySubject.Items)
        {
            if (!group.Any(entry => entry.Positive) || !group.Any(entry => !entry.Positive)) continue;
            var sorted = group.OrderByDescending(entry => Rank(entry.Rule, entry.Index)).ToList();
            var top = sorted[0];
            foreach (var challenger in sorted.Skip(1).Where(entry => entry.Positive != top.Positive))
            {
                losers.Add(challenger.Rule.Id);
                conflicts.Add(new RuleConflict(RuleConflictKind.Polarity, top.Rule, challenger.Rule, subject,
                    $"“{top.Rule.Task}” contradicts and overrides “{challenger.Rule.Task}”."));
            }
        }

        for (int i = 0; i < nonInstruction.Count; i++)
        {
            for (int j = i + 1; j < nonInstruction.Count; j++)
            {
                var first = nonInstruction[i];
                var second = nonInstruction[j];
                if (!first.Rule.Trigger.Matches(second.Rule.Trigger)) continue;
                bool secondWins = Rank(second.Rule, second.Index).CompareTo(Rank(first.Rule, first.Index)) > 0;
                var winner = secondWins ? second.Rule : first.Rule;
                var loser = secondWins ? first.Rule : second.Rule;
                conflicts.Add(new RuleConflict(RuleConflictKind.DuplicateTrigger, winner, loser, winner.Trigger.Label,
                    $"Multiple enabled rules share trigger “{winner.Trigger.Label}”."));
            }
        }

        // Single-turn request override for domain preferences (e.g. "Draft an email in Gmail").
        if (request != null && ExtractExplicitRequestOverride(request) is DomainPreference stated)
            resolvedDomains[stated.Domain] = stated;

        var activeInstructions = indexed.Select(entry => entry.Rule)
            .Where(rule => rule.Trigger is RuleTrigger.Instruction && !rule.IsSpeechMarker && !losers.Contains(rule.Id)).ToList();

        return new ResolvedRuleSet(activeInstructions, conflicts, resolvedDomains);
    }

    static (int Specificity, int Revision, int Index) Rank(Rule rule, int index) =>
        (rule.Scope.Specificity, rule.Revision, index);

    static readonly Regex explicitInAppRegex = new(
        @"(?i)\b(?:draft|send|write|compose|open)\s+(?:an?\s+)?(email|mail|message|note|event|link)\b.*?\b(?:in|using|with|via)\s+([A-Za-z][A-Za-z0-9 .+-]{1,30})(?:[.!?]|$)", RegexOptions.CultureInvariant);

    static DomainPreference? ExtractExplicitRequestOverride(string request)
    {
        var match = explicitInAppRegex.Match(request.Trim());
        if (!match.Success) return null;
        string domain = RuleConflictDetector.CanonicalDomain(match.Groups[1].Value);
        string app = match.Groups[2].Value.Trim();
        return domain.Length == 0 || app.Length == 0 ? null : new DomainPreference(domain, app);
    }

    /// Groups in the order their keys first appeared, so conflicts are reported the same way every time.
    sealed class Groups<T>
    {
        public readonly List<(string Key, List<T> Group)> Items = new();
        public void Add(string key, T value)
        {
            int index = Items.FindIndex(item => item.Key == key);
            if (index < 0) Items.Add((key, new List<T> { value }));
            else Items[index].Group.Add(value);
        }
    }
}

abstract record RuleDirective
{
    public sealed record Save(Rule Rule) : RuleDirective;
    public sealed record SaveSpeechMarker(SpeechMarkerRule Rule) : RuleDirective;
    public sealed record RepositionMarker(string? Target, MarkerPlacement Placement) : RuleDirective;
    public sealed record Pause(string Query) : RuleDirective;
    public sealed record Resume(string Query) : RuleDirective;
    public sealed record Replace(string Target, string NewTask) : RuleDirective;
    public sealed record Delete(string Query) : RuleDirective;
    public sealed record StopMarkers(RuleScope? Scope) : RuleDirective;
    public sealed record ClearSessionRules : RuleDirective;
    public sealed record Memory(TaskMemoryCommand Command) : RuleDirective;
    public sealed record List : RuleDirective;

    static readonly string[] clearing =
        { "clear session rules", "forget session rules", "forget all session rules", "remove session rules" };
    static readonly string[] kinds = { "rule", "preference", "marker", "markers" };

    public static RuleDirective? Parse(string input)
    {
        string raw = input.Trim();
        if (raw.Length == 0) return null;
        string stripped = Regex.Replace(raw, @"(?i)^please\s+", "", RegexOptions.CultureInvariant);
        string normalized = RuleTrigger.Normalized(stripped);

        // 1. Memory commands
        if (TaskMemoryCommand.Parse(stripped) is TaskMemoryCommand memory) return new Memory(memory);

        // 2. Clear session rules
        if (clearing.Contains(normalized)) return new ClearSessionRules();

        // 3. Stop speech markers
        if (Regex.IsMatch(normalized,
                @"^stop (?:marking |the )?(?:speech markers?|filler words?|false starts?)(?: and (?:filler words?|false starts?))?\z", RegexOptions.CultureInvariant))
            return new StopMarkers(null);

        // 4. Reposition live speech marker
        var move = Regex.Match(stripped,
            @"^(?i)(?:move|put|place|reposition) (?:the )?(?:speech )?(?:mark|marker|label)(?:s)? (?:above|on top of|over) (?:the )?(.+?)[.!?]*\z", RegexOptions.CultureInvariant);
        if (move.Success)
        {
            string destination = move.Groups[1].Value.Trim();
            if (destination.Length > 0) return new RepositionMarker(null, Anchor(destination));
        }

        // 5. Conditional speech marker creation
        if (ParseSpeechMarkerRule(stripped) is SpeechMarkerRule markerRule) return new SaveSpeechMarker(markerRule);

        // 6. Pause / disable rule
        if (Named(normalized, "pause|disable|mute|suspend") is string paused) return new Pause(paused);

        // 7. Resume / enable rule
        if (Named(normalized, "resume|enable|unmute|reactivate") is string resumed) return new Resume(resumed);

        // 8. Replace / update rule
        var replace = Regex.Match(stripped,
            @"^(?i)(?:change|replace|update) (?:the |my )?(.+?) (?:rule|preference) (?:to|with) (.+?)[.!?]*\z", RegexOptions.CultureInvariant);
        if (replace.Success)
        {
            string target = RuleTrigger.Normalized(replace.Groups[1].Value);
            string newTask = replace.Groups[2].Value.Trim();
            if (target.Length > 0 && newTask.Length > 0) return new Replace(target, newTask);
        }

        // 9. Session-scoped rule prefix ("For this session, ..." / "Just for now, ...")
        var session = Regex.Match(stripped,
            @"^(?i)(?:for this session|just for now|temporarily|this session only)(?:\s*[:,]\s*|\s+)(.+)\z", RegexOptions.CultureInvariant);
        if (session.Success)
        {
            string inner = session.Groups[1].Value.Trim();
            var scope = new RuleScope.Session();
            if (ParseSpeechMarkerRule(inner, scope) is SpeechMarkerRule marker) return new SaveSpeechMarker(marker);
            if (RuleCommand.From(inner) is RuleCommand.Save save) return new Save(new Rule(save.Trigger, save.Task, scope: scope));
            if (inner.Length > 0 && !inner.EndsWith('?'))
                return new Save(new Rule(new RuleTrigger.Instruction(), inner, scope: scope));
        }

        // 10. Fall back to the plain rule commands
        return RuleCommand.From(stripped) switch
        {
            RuleCommand.Save save => new Save(new Rule(save.Trigger, save.Task, scope: new RuleScope.Durable())),
            RuleCommand.Forget forget => new Delete(forget.Name),
            RuleCommand.List => new List(),
            _ => null
        };
    }

    static string? Named(string normalized, string verbs)
    {
        var match = Regex.Match(normalized, $@"^(?:{verbs}) (?:the |my )?(?:rule (.+)|(.+) rule|(.+) preference|(.+))\z", RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        string name = match.Groups.Cast<Group>().Skip(1).First(group => group.Success).Value.Trim();
        return name.Length > 0 && (kinds.Any(normalized.Contains) || name is "snap" or "clap") ? name : null;
    }

    static MarkerPlacement Anchor(string target) => target.ToLowerInvariant().Contains("tile")
        ? new MarkerPlacement.AboveTile(target)
        : new MarkerPlacement.AboveSpeaker(target);

    static SpeechMarkerRule? ParseSpeechMarkerRule(string text, RuleScope? defaultScope = null)
    {
        string lower = text.ToLowerInvariant();
        bool isConditional = lower.Contains("every time") || lower.Contains("whenever") ||
            lower.Contains("when i say") || lower.Contains("each time");
        bool mentionsMark = lower.Contains("mark it") || lower.Contains("mark them") ||
            lower.Contains("put a mark") || lower.Contains("show a marker") || lower.Contains("speech marker");
        if (!isConditional || !mentionsMark) return null;

        bool hasFalseStart = lower.Contains("false start");
        bool hasFiller = lower.Contains("filler");
        SpeechMarkerCondition condition;
        if (hasFalseStart && hasFiller) condition = new SpeechMarkerCondition.FillerOrFalseStart();
        else if (hasFalseStart) condition = new SpeechMarkerCondition.FalseStarts();
        else if (hasFiller) condition = new SpeechMarkerCondition.FillerWords();
        else if (Regex.Match(text, @"(?i)say\s+[“""]([^”""]+)[”""]", RegexOptions.CultureInvariant) is { Success: true } keyword)
            condition = new SpeechMarkerCondition.Keywords(new[] { keyword.Groups[1].Value });
        else return null;

        MarkerPlacement placement = new MarkerPlacement.TopOverlay();
        var place = Regex.Match(text, @"(?i)(?:on top of|above|over)\s+(?:the\s+)?([^?.!]+)", RegexOptions.CultureInvariant);
        if (place.Success && place.Groups[1].Value.Trim() is { Length: > 0 } target) placement = Anchor(target);

        string? targetSpeaker = lower.Contains("that i say") || lower.Contains("when i say") || lower.Contains("my head")
            ? "me"
            : null;

        RuleScope scope = lower.Contains("always") || lower.Contains("from now on") || lower.Contains("remember")
            ? new RuleScope.Durable()
            : defaultScope ?? new RuleScope.Session();

        return new SpeechMarkerRule(
            label: "Speech markers",
            condition: condition,
            targetSpeaker: targetSpeaker,
            placement: placement,
            scope: scope,
            enabled: true);
    }
}

abstract record RuleDirectiveResult
{
    public sealed record Saved(Rule Rule) : RuleDirectiveResult;
    public sealed record SavedSpeechMarker(SpeechMarkerRule Rule) : RuleDirectiveResult;
    public sealed record RepositionedMarker(MarkerPlacement Placement) : RuleDirectiveResult;
    public sealed record Paused(IReadOnlyList<Rule> Rules) : RuleDirectiveResult
    {
        public bool Equals(Paused? other) => other != null && Rules.SequenceEqual(other.Rules);
        public override int GetHashCode() => Rules.Count;
    }
    public sealed record Resumed(IReadOnlyList<Rule> Rules) : RuleDirectiveResult
    {
        public bool Equals(Resumed? other) => other != null && Rules.SequenceEqual(other.Rules);
        public override int GetHashCode() => Rules.Count;
    }
    public sealed record Replaced(Rule Rule) : RuleDirectiveResult;
    public sealed record Deleted(IReadOnlyList<Rule> Rules) : RuleDirectiveResult
    {
        public bool Equals(Deleted? other) => other != null && Rules.SequenceEqual(other.Rules);
        public override int GetHashCode() => Rules.Count;
    }
    public sealed record StoppedMarkers : RuleDirectiveResult;
    public sealed record ClearedSessionRules(int Count) : RuleDirectiveResult;
    public sealed record MemoryUpdated(string Message) : RuleDirectiveResult;
    public sealed record OpenRules : RuleDirectiveResult;
    public sealed record NotFound(string Query) : RuleDirectiveResult;
}

/// Complete callable store for rules, preferences, conflict resolution, speech markers, and session memory.
sealed class RuleStore
{
    List<Rule> rules;
    IReadOnlyList<RuleConflict> conflicts = Array.Empty<RuleConflict>();

    public IReadOnlyList<Rule> Rules => rules;
    public IReadOnlyList<RuleConflict> Conflicts => conflicts;
    public event Action? Changed;

    public UserDefaults Defaults { get; }
    public SpeechMarkerEngine Markers { get; }
    public TaskMemoryStore Memory { get; }

    int nextRevision;
    readonly HashSet<Guid> activeTriggerGuard = new();

    public RuleStore(UserDefaults? defaults = null, SpeechMarkerEngine? markers = null, TaskMemoryStore? memory = null)
    {
        Defaults = defaults ?? UserDefaults.Standard;
        Markers = markers ?? new SpeechMarkerEngine();
        Memory = memory ?? new TaskMemoryStore();
        rules = Rule.Load(Defaults);
        nextRevision = (rules.Count == 0 ? 0 : rules.Max(rule => rule.Revision)) + 1;
        foreach (var rule in rules)
            if (SpeechMarkerRule.From(rule) is SpeechMarkerRule markerRule) Markers.AddRule(markerRule);
        RecomputeConflicts();
    }

    public List<Rule> DurableRules => rules.Where(rule => rule.Scope.IsPersistent).ToList();
    public List<Rule> SessionRules => rules.Where(rule => !rule.Scope.IsPersistent).ToList();

    public Rule Save(Rule rule)
    {
        var incoming = rule with { Task = rule.Task.Trim(), Revision = nextRevision++ };

        var updated = rules.ToList();
        int duplicate = updated.FindIndex(existing =>
            existing.Id != incoming.Id &&
            existing.Scope == incoming.Scope &&
            existing.Trigger.Matches(incoming.Trigger) &&
            (incoming.Trigger is not RuleTrigger.Instruction ||
                RuleTrigger.Normalized(existing.Task) == RuleTrigger.Normalized(incoming.Task)));

        int index = updated.FindIndex(existing => existing.Id == incoming.Id);
        if (index >= 0)
        {
            updated[index] = incoming;
            if (duplicate >= 0 && duplicate != index) updated.RemoveAt(duplicate);
        }
        else if (duplicate >= 0)
        {
            incoming = updated[duplicate] with
            {
                Task = incoming.Task,
                Enabled = incoming.Enabled,
                Revision = incoming.Revision,
                SpeechCondition = incoming.SpeechCondition,
                MarkerPlacement = incoming.MarkerPlacement
            };
            updated[duplicate] = incoming;
        }
        else updated.Add(incoming);

        if (SpeechMarkerRule.From(incoming) is SpeechMarkerRule markerRule) Markers.AddRule(markerRule);
        Commit(updated);
        return incoming;
    }

    public void SetEnabled(bool enabled, Guid id)
    {
        int index = rules.FindIndex(rule => rule.Id == id);
        if (index < 0) return;
        var updated = rules.ToList();
        updated[index] = updated[index] with { Enabled = enabled, Revision = nextRevision++ };
        Markers.SetEnabled(enabled, id);
        Commit(updated);
    }

    public void Pause(Guid id) => SetEnabled(false, id);
    public void Resume(Guid id) => SetEnabled(true, id);

    public void Remove(Guid id)
    {
        Markers.Remove(id);
        Commit(rules.Where(rule => rule.Id != id).ToList());
    }

    public int ClearSessionRules()
    {
        int removedCount = SessionRules.Count;
        Markers.StopAll(new RuleScope.Session());
        Commit(DurableRules);
        return removedCount;
    }

    public List<Rule> MatchingRules(string query)
    {
        string needle = RuleTrigger.Normalized(query);
        if (needle.Length == 0) return new();
        return rules.Where(rule =>
        {
            string task = RuleTrigger.Normalized(rule.Task);
            return rule.Trigger switch
            {
                RuleTrigger.Phrase phrase => RuleTrigger.Normalized(phrase.Text) == needle || task.Contains(needle),
                RuleTrigger.Application app => RuleTrigger.Normalized(app.Name) == needle || task.Contains(needle),
                RuleTrigger.Sound sound => sound.Cue.Name == needle || task.Contains(needle),
                _ => task.Contains(needle) ||
                    RuleConflictDetector.ExtractDomainPreference(rule.Task)?.Domain == RuleConflictDetector.CanonicalDomain(needle)
            };
        }).ToList();
    }

    /// Returns all enabled rules matching the event (supports simultaneous triggers) while preventing reentrant loops.
    public List<Rule> MatchingTriggers(RuleTrigger trigger, string? activeApp = null) =>
        rules.Where(rule =>
            rule.Enabled &&
            !activeTriggerGuard.Contains(rule.Id) &&
            rule.Scope.Applies(activeApp) &&
            rule.Trigger.Matches(trigger)).ToList();

    public List<Rule> FireSimultaneousTriggers(RuleTrigger trigger, Action<Rule> handler) =>
        FireSimultaneousTriggers(trigger, null, handler);

    /// Executes a callback for every simultaneously matching rule while guarding against reentrant self-triggering.
    public List<Rule> FireSimultaneousTriggers(RuleTrigger trigger, string? activeApp, Action<Rule> handler)
    {
        var matched = MatchingTriggers(trigger, activeApp);
        foreach (var rule in matched) activeTriggerGuard.Add(rule.Id);
        try
        {
            foreach (var rule in matched) handler(rule);
        }
        finally
        {
            foreach (var rule in matched) activeTriggerGuard.Remove(rule.Id);
        }
        return matched;
    }

    public string? PreferredApp(string domain, string? activeApp = null, string? request = null) =>
        RuleResolver.Resolve(rules, activeApp, request).PreferredValue(domain);

    public string ModelRequest(string request, string? activeApp = null, string? taskID = null) =>
        Rule.ModelRequest(request, rules, activeApp, taskID == null ? Memory.Items : Memory.ItemsFor(taskID));

    public RuleDirectiveResult Apply(RuleDirective directive)
    {
        switch (directive)
        {
            case RuleDirective.Save save:
                return new RuleDirectiveResult.Saved(Save(save.Rule));
            case RuleDirective.SaveSpeechMarker marker:
                var savedMarker = Markers.AddRule(marker.Rule);
                Save(savedMarker.ToRule());
                return new RuleDirectiveResult.SavedSpeechMarker(savedMarker);
            case RuleDirective.RepositionMarker move:
                Guid? id = move.Target == null ? null : Markers.Rules
                    .Where(rule => RuleTrigger.Normalized(rule.Label).Contains(RuleTrigger.Normalized(move.Target)))
                    .Select(rule => (Guid?)rule.Id).FirstOrDefault();
                if (!Markers.Reposition(id, move.Placement)) return new RuleDirectiveResult.NotFound("speech marker");
                if ((id ?? Markers.Rules.LastOrDefault()?.Id) is Guid targetID &&
                    rules.FindIndex(rule => rule.Id == targetID) is >= 0 and int position)
                {
                    var moved = rules.ToList();
                    moved[position] = moved[position] with { MarkerPlacement = move.Placement };
                    Commit(moved);
                }
                return new RuleDirectiveResult.RepositionedMarker(move.Placement);
            case RuleDirective.Pause pause:
                var pausing = MatchingRules(pause.Query);
                if (pausing.Count == 0) return new RuleDirectiveResult.NotFound(pause.Query);
                foreach (var rule in pausing) Pause(rule.Id);
                return new RuleDirectiveResult.Paused(pausing);
            case RuleDirective.Resume resume:
                var resuming = MatchingRules(resume.Query);
                if (resuming.Count == 0) return new RuleDirectiveResult.NotFound(resume.Query);
                foreach (var rule in resuming) Resume(rule.Id);
                return new RuleDirectiveResult.Resumed(resuming);
            case RuleDirective.Replace replace:
                var replacing = MatchingRules(replace.Target);
                if (replacing.Count == 0) return new RuleDirectiveResult.NotFound(replace.Target);
                return new RuleDirectiveResult.Replaced(Save(replacing[0] with { Task = replace.NewTask }));
            case RuleDirective.Delete delete:
                var deleting = MatchingRules(delete.Query);
                if (deleting.Count == 0) return new RuleDirectiveResult.NotFound(delete.Query);
                foreach (var rule in deleting) Remove(rule.Id);
                return new RuleDirectiveResult.Deleted(deleting);
            case RuleDirective.StopMarkers stop:
                Markers.StopAll(stop.Scope);
                Commit(rules.Where(rule => !rule.IsSpeechMarker || (stop.Scope != null && rule.Scope != stop.Scope)).ToList());
                return new RuleDirectiveResult.StoppedMarkers();
            case RuleDirective.ClearSessionRules:
                return new RuleDirectiveResult.ClearedSessionRules(ClearSessionRules());
            case RuleDirective.Memory memory:
                return new RuleDirectiveResult.MemoryUpdated(Memory.Apply(memory.Command));
            default:
                return new RuleDirectiveResult.OpenRules();
        }
    }

    void Commit(List<Rule> updated)
    {
        rules = updated;
        try { Rule.Save(updated, Defaults); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        RecomputeConflicts();
        Changed?.Invoke();
    }

    void RecomputeConflicts() => conflicts = RuleConflictDetector.Detect(rules);
}
