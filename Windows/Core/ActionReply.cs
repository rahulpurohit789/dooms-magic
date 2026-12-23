namespace DoomsMagic;

/// What a model said when its reply was words, or JSON that is no action Doom's Magic knows, instead of one action.
/// It travels as the inner exception of the UserIssue that reports the reply.
sealed class ModelWords : Exception
{
    public string Words { get; }
    /// True for words; false for JSON that holds no valid action, or more than one.
    public bool Prose { get; }

    public ModelWords(string words, bool prose) : base(prose ? "The model answered in words." : "The model returned no valid action.")
    {
        Words = words;
        Prose = prose;
    }
}

/// Reads the one action in the text of a model reply: the whole text, or the only valid action object
/// that words, a code fence or a reasoning block are wrapped around.
static class ActionReply
{
    public const string Incomplete = "Expected a complete JSON action. Check model or response path.";

    /// The step a reply holds, checked against the contract of the planner that asked for it.
    public static Step Read(string text, bool tools, JsonSerializerOptions options)
    {
        string clean = Regex.Replace(text, @"(?is)<think>.*?</think>", "").Trim();
        if (clean.Length == 0) throw new UserIssue(Incomplete);
        UserIssue? invalid = null;
        if (Parse(clean) is JsonObject whole)
        {
            try { return Checked(whole, tools, options); }
            catch (UserIssue issue) { invalid = issue; }
        }
        var found = Objects(clean).Select(item => Valid(item, tools, options)).Where(step => step != null).Distinct().ToList();
        if (found.Count == 1) return found[0]!;
        if (invalid != null) throw new UserIssue(invalid.Message, new ModelWords(clean, false));
        bool json = found.Count > 1 || Objects(clean).Any();
        throw new UserIssue(json ? "Invalid action from model. Try again." : Incomplete, new ModelWords(clean, !json));
    }

    static JsonNode? Parse(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    static Step? Valid(JsonObject item, bool tools, JsonSerializerOptions options)
    {
        try { return Checked(item, tools, options); }
        catch (UserIssue) { return null; }
    }

    static Step Checked(JsonObject item, bool tools, JsonSerializerOptions options)
    {
        Step? step;
        try { step = JsonSerializer.Deserialize<Step>(Normalized(item).ToJsonString(), options); }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or NotSupportedException) { step = null; }
        if (step == null) throw new UserIssue(Incomplete);
        return Keyed(step).Validate(tools);
    }

    static string? Word(JsonObject item, string name) =>
        item[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    // The names models use for the same fields: {"action":"hotkey","keys":"ctrl+w"} is a shortcut with text.
    static JsonObject Normalized(JsonObject item)
    {
        var copy = (JsonObject)item.DeepClone();
        if (Word(copy, "action") is not { } raw) return copy;
        string action = raw.Trim().ToLowerInvariant();
        if (action is "hotkey" or "keyboard_shortcut" or "key_combination" or "keys" or "press") action = "shortcut";
        copy["action"] = action;
        if (action is "shortcut" or "key" or "open" or "click" or "type" && Word(copy, "text") == null && copy["control"] == null && copy["x"] == null)
            foreach (string alias in new[] { "keys", "key", "name", "shortcut", "app", "label" })
                if (Word(copy, alias) is { } value)
                {
                    copy["text"] = value;
                    break;
                }
        return copy;
    }

    // A key chord is a listed shortcut, and a listed shortcut that is one plain key stays a key step.
    static Step Keyed(Step step)
    {
        if (step.Action == "key" && step.Text is { } key && !Step.Keys.ContainsKey(key))
        {
            string named = key.Trim().ToLowerInvariant() switch { "enter" => "return", "esc" => "escape", "backspace" => "delete", var other => other };
            if (Step.Keys.ContainsKey(named)) return step with { Text = named };
            if (Shortcut.Find(key) is { } chord) return chord.AsStep() with { Message = step.Message };
        }
        if (step.Action == "shortcut" && Shortcut.Find(step.Text) is { } shortcut)
            return shortcut.AsStep() with { Message = step.Message };
        return step;
    }

    /// Every top-level JSON object in a text, in order.
    static IEnumerable<JsonObject> Objects(string text)
    {
        int depth = 0, start = -1;
        bool quoted = false, escaped = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') quoted = false;
                continue;
            }
            if (c == '"' && depth > 0) quoted = true;
            else if (c == '{')
            {
                if (depth++ == 0) start = i;
            }
            else if (c == '}' && depth > 0 && --depth == 0 && Parse(text[start..(i + 1)]) is JsonObject item)
                yield return item;
        }
    }

    /// Added to a request whose reply was words or an unknown action, before it is asked once more.
    public static string Strict(bool tools) =>
        "Your last reply was not one valid action. Output only one JSON object from the examples, no prose and no markdown. Allowed actions: " +
        string.Join(", ", (tools ? Array.Empty<string>() : new[] { "done", "point", "highlight", "click", "scroll", "type", "key" })
            .Concat(new[] { "shortcut", "type", "click", "open" }).Concat(Tools.Actions).Distinct()) + ".";

    /// Added before the strict line when a desktop request got only words that read like a result.
    public const string NotDone = "Nothing was done on the PC yet: a message does not act.";

    /// The switch or model to pick when a model answered a desktop request without an action.
    public const string Follows = "Choose a model that follows JSON instructions in Manage Models (grid button or tray).";
    public const string FollowsVision = "For clicks and typing, choose a vision model that follows JSON instructions in Manage Models (grid button or tray).";

    /// The words of a reply that holds no action on the PC: a done message or an answer. Nothing for anything else.
    public static string? Spoken(Step step) => step.Action switch
    {
        "done" when step.Dismiss != true && step.Restyle != true => step.Message,
        "answer" => step.Text ?? "",
        _ => null
    };

    /// What the person reads when a desktop request got only words from the model, so Doom's Magic did nothing.
    /// The words are framed as the model's, never as a result.
    public static string Unacted(string words, string request, string hint)
    {
        string said = Characters.Prefix(Regex.Replace(words.ReplaceLineEndings(" "), @"\s+", " ").Trim(), 300);
        string what = said.Length == 0 ? "The model answered without an action."
            : Echoes(said, request) ? "The model only repeated your request."
            : "The model only answered in words: “" + said + "”";
        return "Doom's Magic did nothing on your PC. " + what + (hint.Length == 0 ? "" : " " + hint);
    }

    /// What the person reads when a step a model chose can't be done because what it names isn't there, so nothing
    /// was done: a control not found or not one, an app not found or not one, or no field to type in. Nothing for
    /// any other failure, which keeps its own words.
    public static string? Missed(Step step, UserIssue issue, string app)
    {
        string named = "“" + Characters.Prefix(step.Text, 60) + "”";
        string? what = step.Action switch
        {
            "click" when issue.InnerException is MissingTarget missing =>
                $"The model chose to click {named}, " + (missing.Found > 1 ? $"which {app} shows more than once." : $"which isn’t in {app}."),
            "open" when issue.InnerException is MissingTarget missing =>
                $"The model chose to open {named}, " + (missing.Found > 1 ? "which matches more than one installed app." : "which isn’t an installed app."),
            "type" when issue.Message == FocusedEdit.NoField => $"The model chose to type {named}, but {app} has no text field ready for typing.",
            _ => null
        };
        return what == null ? null : "Doom's Magic did nothing on your PC. " + what;
    }

    /// What the person reads when the model answered twice without an action.
    public static string Explain(ModelWords words, string request, string hint) => words.Prose ? Unacted(words.Words, request, hint)
        : "Doom's Magic did nothing on your PC. The model didn’t answer with an action Doom's Magic knows." + (hint.Length == 0 ? "" : " " + hint);

    // The same words as the request, give or take punctuation, case and a polite word.
    static bool Echoes(string said, string request)
    {
        static string Plain(string text) => Regex.Replace(Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim(), @"^(?:please|okay|ok) ", "");
        string a = Plain(said), b = Plain(request);
        if (a.Length == 0 || b.Length == 0) return false;
        if (a == b) return true;
        var (shorter, longer) = a.Length < b.Length ? (a, b) : (b, a);
        return longer.Contains(shorter, StringComparison.Ordinal) && shorter.Length * 10 >= longer.Length * 6;
    }
}

/// Carried by a failure that found no single control or app by the name asked for: how many it found.
sealed class MissingTarget : Exception
{
    public int Found { get; }
    public MissingTarget(int found) : base(found == 0 ? "Nothing has that name." : "More than one thing has that name.") => Found = found;
}
