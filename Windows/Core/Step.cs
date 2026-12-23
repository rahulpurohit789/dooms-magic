using System.Globalization;
using System.Text.Json.Serialization;

namespace DoomsMagic;

/// How quickly approved desktop input follows the pointer. Saved with the other defaults.
sealed class ActionPace
{
    public static readonly ActionPace Responsive = new("Responsive");
    public static readonly ActionPace Normal = new("Standard");
    public static readonly ActionPace Guided = new("Slow · follow pointer");
    public static readonly IReadOnlyList<ActionPace> AllCases = new[] { Responsive, Normal, Guided };

    public string RawValue { get; }
    ActionPace(string rawValue) => RawValue = rawValue;
    public override string ToString() => RawValue;

    public static ActionPace? FromRawValue(string? rawValue) => AllCases.FirstOrDefault(pace => pace.RawValue == rawValue);

    public static ActionPace Current
    {
        get => FromRawValue(UserDefaults.Standard.String("actionPace") ?? "") ?? Normal;
        set => UserDefaults.Standard.Set(value.RawValue, "actionPace");
    }

    public async Task BeforeInput(CancellationToken token = default, Func<TimeSpan, CancellationToken, Task>? sleep = null)
    {
        if (this == Guided) await (sleep ?? Task.Delay)(TimeSpan.FromMilliseconds(750), token);
        token.ThrowIfCancellationRequested();
    }

    public TimeSpan ObservationDelay(Step step)
    {
        if (this == Responsive) return TimeSpan.FromMilliseconds(step.Action == "type" ? 100 : 200);
        if (this == Normal) return TimeSpan.FromMilliseconds(step.Action == "type" ? 160 : 440);
        return TimeSpan.FromMilliseconds(800);
    }
}

record Step(string Action, string Message = "", double? X = null, double? Y = null, double? Width = null,
    double? Height = null,int? Pixels = null,string Text = "",ReplyStyle? Style = null,string? Title = null,
    string[]? Labels = null,double[]? Values = null,int? Control = null,bool? Restyle = null,bool? Dismiss = null)
{
    // A model that writes "text": null or "message": null means the field is absent, as the Mac reads it.
    public string Message { get; init; } = Message ?? "";
    public string Text { get; init; } = Text ?? "";
    /// Who chose this step. Never part of what a model reads or writes.
    [JsonIgnore] public ActionSource Source { get; init; }

    public static readonly Dictionary<string,ushort> Keys = new()
    {
        ["return"]=13,["tab"]=9,["escape"]=27,["left"]=37,["right"]=39,["up"]=38,["down"]=40,["delete"]=8
    };
    public bool Input => Action is "type" or "click" or "scroll" or "key" or "shortcut" or "open";
    public bool NeedsInput => Input;

    public string Label => Action switch
    {
        "click" => "Click at the pointer",
        "scroll" => ScrollLabel(Pixels),
        "type" => $"Type “{Text}”",
        "key" => $"Press {Text}",
        "shortcut" => Shortcut.Find(Text)?.Review(null) ?? $"Press {Text}",
        "open" => $"Open {Text}",
        "done" => Message is { Length: > 0 } ? Message : "Done",
        _ => Message is { Length: > 0 } ? Message : "Here"
    };

    /// Windows has no pixel wheel unit: the amount is a wheel delta, 120 for one notch, and each app decides how far a notch goes.
    public static string ScrollLabel(int? amount) => string.Create(CultureInfo.InvariantCulture, $"Scroll {amount ?? 0} (wheel delta, 120 per notch)");

    static UserIssue Malformed => new("Invalid action from model. Try again.");

    // Control and format characters, the set the Mac calls control characters.
    internal static bool HasControlCharacters(string text) => text.Any(c =>
        char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format);

    bool Shaped()
    {
        bool point = X is >=0 and <=1 && Y is >=0 and <=1;
        return Action switch
        {
            "point" or "click" => point,
            "highlight" => point && Width > 0 && Height > 0 && X+Width <= 1 && Y+Height <= 1,
            "scroll" => point && Pixels is >=-1200 and <=1200 and not 0,
            "type" => Text is {Length: >0 and <=240} && !HasControlCharacters(Text),
            "key" => Text != null && Keys.ContainsKey(Text),
            "done" => true,
            _ => false
        };
    }

    /// The rules the Mac applies to a model action: one control number for a click, or a shape that fits its kind.
    public Step Validated()
    {
        if (TooLong(Message)) throw Malformed;
        if (Control is int control)
        {
            if (Action != "click" || control is <1 or >48 || X != null || Y != null) throw Malformed;
            return this;
        }
        if (!Shaped()) throw Malformed;
        return this;
    }

    /// Like Validated, and a control number may also place a pointer on Windows.
    public Step Validate(bool tools)
    {
        if (Control != null && (Control is <1 or >48 || Action is not ("click" or "point") || X!=null || Y!=null))
            throw Malformed;
        // Local tools and the actions that need no screenshot are valid on every provider.
        bool valid = Tools.Actions.Contains(Action) || Shortcut.Plain(this) || !tools && (Action == "screen" || Control != null || Shaped());
        if (!valid || TooLong(Message)) throw Malformed;
        return this;
    }

    // The Mac counts characters as a person sees them, not UTF-16 units.
    static bool TooLong(string message) => new StringInfo(message).LengthInTextElements > 2048;

    public CGPoint Position(CGSize size) =>
        new(Math.Min(size.Width - 1, (X ?? 0) * size.Width), Math.Min(size.Height - 1, (Y ?? 0) * size.Height));
}

record Result(string Message, ReplyStyle? Style = null);
