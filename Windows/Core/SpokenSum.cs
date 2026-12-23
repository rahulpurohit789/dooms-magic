using System.Globalization;

namespace DoomsMagic;

/// Arithmetic the way people say it and a recognizer writes it: "add 2 and 2", "what is 84 times 36",
/// "open Calculator and add two and two". Gives the whole-number expression that "calculate 84*36"
/// takes, or nothing when the words are anything but a sum.
static class SpokenSum
{
    static readonly Dictionary<string, int> Numbers = new()
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7,
        ["eight"] = 8, ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14,
        ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19, ["twenty"] = 20,
        ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90
    };

    const string LeadIn = @"^(?:please |can you |could you )?(?:(?:open|use|start|launch) (?:the )?calculator(?: and then| and| then| to|,)? )?" +
        @"(?:(?:calculate|compute|work out|what is|what's|whats|how much is) )?";
    const string Number = @"(\d+)";

    /// True when the words ask for the Calculator itself, as in "open Calculator and add 2 and 2".
    public static bool NamesCalculator(string words) =>
        Expression(words) != null && Regex.IsMatch(words, @"(?i)\bcalculator\b", RegexOptions.CultureInvariant);

    public static string? Expression(string words)
    {
        string text = Regex.Replace(words.ToLowerInvariant().Trim('.', '!', '?', ' '), @"\s+", " ");
        text = Regex.Replace(text, LeadIn, "", RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"(?: (?:in|on|with) (?:the )?calculator)$", "", RegexOptions.CultureInvariant);
        text = Digits(text);
        // "Add 2 and 2 and 5", "add 2 to 2", "the sum of 2 and 2".
        var match = Regex.Match(text, $@"^(?:add|sum|(?:the )?sum of) {Number}((?:(?: and| to| plus|,) {Number})+)$", RegexOptions.CultureInvariant);
        if (match.Success) return Checked(match.Groups[1].Value + Regex.Replace(match.Groups[2].Value, @"(?: and| to| plus|,) ", "+"));
        match = Regex.Match(text, $@"^subtract {Number} from {Number}$", RegexOptions.CultureInvariant);
        if (match.Success) return Checked(match.Groups[2].Value + "-" + match.Groups[1].Value);
        match = Regex.Match(text, $@"^multiply {Number} (?:by|and|times) {Number}$", RegexOptions.CultureInvariant);
        if (match.Success) return Checked(match.Groups[1].Value + "*" + match.Groups[2].Value);
        match = Regex.Match(text, $@"^divide {Number} by {Number}$", RegexOptions.CultureInvariant);
        if (match.Success) return Checked(match.Groups[1].Value + "/" + match.Groups[2].Value);
        // "84 times 36", "7 x 8", "10 divided by 2", "5 plus 3 minus 1".
        string infix = Regex.Replace(text, @" ?(?:multiplied by|times|x|×) ?| ?\* ?", "*");
        infix = Regex.Replace(infix, @" ?(?:divided by|over|÷) ?| ?/ ?", "/");
        infix = Regex.Replace(infix, @" ?plus ?| ?\+ ?", "+");
        infix = Regex.Replace(infix, @" ?minus ?| ?- ?", "-");
        return infix == text.Replace(" ", "") ? null : Checked(infix);
    }

    static string? Checked(string expression) =>
        expression.Length <= 32 && Regex.IsMatch(expression, @"\A[0-9]+([+*/-][0-9]+)+\z", RegexOptions.CultureInvariant) ? expression : null;

    /// "twenty one" and "two hundred" as 21 and 200. Words that are not numbers stay as they are.
    static string Digits(string text)
    {
        var parts = new List<string>();
        int? value = null;
        void Flush()
        {
            if (value is { } number) parts.Add(number.ToString(CultureInfo.InvariantCulture));
            value = null;
        }
        foreach (string word in text.Split(' '))
        {
            int? number = Value(word);
            if (number is { } units && units < 10 && value is >= 20 and < 100 && value % 10 == 0) value += units;
            else if (word == "hundred" && value is >= 1 and < 10) value *= 100;
            else
            {
                Flush();
                if (number != null) value = number;
                else parts.Add(word);
            }
        }
        Flush();
        return string.Join(" ", parts);
    }

    // One number word, or two joined by a hyphen as in "twenty-one".
    static int? Value(string word)
    {
        int total = 0;
        foreach (string piece in word.Split('-'))
        {
            if (!Numbers.TryGetValue(piece, out int part)) return null;
            total += part;
        }
        return word.Length == 0 ? null : total;
    }
}
