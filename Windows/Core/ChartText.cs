using System.Globalization;

namespace DoomsMagic;

/// Chart data written as text: a table selected in another app, or labels and numbers said aloud.
static class ChartText
{
    public const string NoNumbers = "The selection has no numbers to chart. Select rows with a label and a number, such as “May 32”.";
    public const string RowCount = "Select two to eight rows with a label and a number each.";

    static string NoPair(string row) =>
        $"“{Characters.Prefix(Regex.Replace(row.Trim(), @"\s+", " "), 40)}” needs a label and a number. Select rows such as “May 32”.";

    const string Amount = @"[-+]?[$€£]?(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?\s*%?";
    static readonly Regex amount = new(@"\A" + Amount + @"\z", RegexOptions.CultureInvariant);
    // A label, a separator and one number that ends the row: "May 32", "May, 32", "May: 1,234.5", "Live 45%".
    static readonly Regex pair = new(@"\A(?<label>.*?\S)(?:\s*[,;:|=]\s*|\s+)(?<value>" + Amount + @")\z", RegexOptions.CultureInvariant);

    /// A number as a table or a person writes it, with thousands commas, a currency sign or a percent sign.
    public static double? Number(string text)
    {
        string cell = text.Trim();
        if (!amount.IsMatch(cell)) return null;
        string digits = new(cell.Where(c => c is not (',' or '$' or '€' or '£' or '%') && !char.IsWhiteSpace(c)).ToArray());
        return double.TryParse(digits, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
            out double value) && double.IsFinite(value) ? value : null;
    }

    /// A selected table as a bar chart. Each row holds a label and a number, split by tabs, or by a comma,
    /// semicolon, colon or spaces before the number. A first row without a number is the heading, and the
    /// heading of the number column names the chart.
    public static Step Table(string text)
    {
        var lines = text.Split(new[] { '\n', '\r', '\u000B', '\u000C', '\u0085', (char)0x2028, (char)0x2029 },
            StringSplitOptions.RemoveEmptyEntries).Where(line => line.Trim().Length > 0).ToList();
        if (lines.Count == 0) throw new UserIssue("Select some text first.");
        if (!lines.Any(line => line.Any(char.IsAsciiDigit))) throw new UserIssue(NoNumbers);
        var rows = lines.Select(Cells).ToList();
        // The number column is the first after the labels with a number on every row below the first.
        int width = rows.Max(cells => cells.Length);
        int column = Enumerable.Range(1, width - 1).FirstOrDefault(index =>
            rows.Skip(1).All(cells => index < cells.Length && Number(cells[index]) != null));
        if (column == 0)
        {
            int first = lines[0].Any(char.IsAsciiDigit) ? 0 : 1;
            int missing = Enumerable.Range(first, rows.Count - first)
                .FirstOrDefault(index => rows[index].Length < 2 || Number(rows[index][1]) == null);
            throw new UserIssue(NoPair(lines[missing]));
        }
        // A first row without any number is the heading. Every other row needs its label and number.
        bool heading = rows[0].All(cell => Number(cell) == null);
        var data = rows.Skip(heading ? 1 : 0).ToList();
        if (data.FirstOrDefault(cells => cells[0].Length == 0 || Number(cells.ElementAtOrDefault(column) ?? "") == null) is { } bad)
            throw new UserIssue(NoPair(string.Join(" ", bad)));
        if (data.Count is < 2 or > 8) throw new UserIssue(RowCount);
        string? title = heading ? Heading(lines[0], rows[0], column) : null;
        return new Step("bar", Title: string.IsNullOrWhiteSpace(title) ? "Selected table" : title,
            Labels: data.Select(cells => cells[0]).ToArray(), Values: data.Select(cells => Number(cells[column])!.Value).ToArray());
    }

    // Tabs split a row into columns. Without tabs, the number at the end is split from the label before it.
    static string[] Cells(string line)
    {
        if (line.Contains('\t')) return line.Split('\t').Select(cell => cell.Trim()).ToArray();
        var match = pair.Match(line.Trim());
        return match.Success ? new[] { match.Groups["label"].Value.Trim(), match.Groups["value"].Value } : new[] { line.Trim() };
    }

    // The name of the number column from a heading split by tabs or commas, or else the whole heading.
    static string? Heading(string line, string[] cells, int column)
    {
        if (line.Contains('\t')) return cells.ElementAtOrDefault(column);
        string[] parts = Regex.Split(line.Trim(), @"\s*[,;|]\s*");
        return parts.Length == 1 ? parts[0] : parts.Length == column + 1 ? parts[column] : null;
    }

    // A new chart said aloud: "make a bar chart with Live 2, Fixture 44", "a pie chart of …", "chart … as a donut".
    static readonly Regex request = new(@"\A(?:(?:make|create|draw|show|build|plot|give)(?: me| it| us)? )?(?:a |an |the )?" +
        @"(?<kind>bar|pie|donut|doughnut) (?:chart|graph)(?<rest>(?:[ ,:].*)?)\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    static readonly Regex chartAs = new(@"\A(?:(?:make|create|draw|show|build|plot)(?: me| us)? (?:a |an )?)?(?:chart|graph|plot) " +
        @"(?:of |with |for |showing )?(?<data>.+?),? as an? (?<kind>bar|pie|donut|doughnut)(?: (?:chart|graph))?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    static readonly Regex titledFirst = new(@"\A[ ,]*(?:titled|called|named) (?<title>.+?),? (?:with|of|for|showing|using)[ :]+(?<data>.+)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    static readonly Regex titledLast = new(@"\A[ ,:]*(?:(?:with|of|for|showing|using)[ :]+)?(?<data>.+?)(?:,? (?:titled|called|named) (?<title>.+))?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    const string Word = @"[\p{L}](?:[\p{L}\p{M}\p{N}'’&./-]*[\p{L}\p{M}\p{N}])?";
    // One label and its number, after a comma, semicolon or "and": "Live 2", "Live: 2", "Live at 2", "Live is 2".
    static readonly Regex spokenPair = new(@"\G\s*(?:(?:,|;|&|\band\b)\s*)*(?<label>" + Word + @"(?:\s+" + Word + @")*?)" +
        @"(?:\s*[:=-]\s*|\s+(?:(?:at|is|was|equals|of)\s+)?)(?<value>\d{1,3}(?:,\d{3})+(?:\.\d+)?|\d+(?:\.\d+)?)(?:\s*(?:%|percent\b))?(?=[\s,;&]|\z)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// A bar, pie or donut chart from labels and numbers said in the request, or nothing when the request
    /// does not hold at least two of them and nothing else, so that the model can read it instead.
    public static Step? Spoken(string words)
    {
        string text = Regex.Replace(words.Trim().TrimEnd('.', '!', '?', ' '), @"\s+", " ");
        text = Regex.Replace(text, @"\A(?:(?:please|can you|could you|would you|will you)[ ,]+)+|[ ,]+please\z", "", RegexOptions.IgnoreCase);
        string kind, rest;
        if (request.Match(text) is { Success: true } asked) (kind, rest) = (asked.Groups["kind"].Value, asked.Groups["rest"].Value);
        else if (chartAs.Match(text) is { Success: true } shaped) (kind, rest) = (shaped.Groups["kind"].Value, " of " + shaped.Groups["data"].Value);
        else return null;
        var parts = titledFirst.Match(rest) is { Success: true } first ? first : titledLast.Match(rest);
        if (!parts.Success) return null;
        string data = Numerals(parts.Groups["data"].Value).TrimEnd(' ', ',', ';');
        var labels = new List<string>();
        var values = new List<double>();
        int at = 0;
        for (var pair = spokenPair.Match(data); pair.Success && pair.Index == at; pair = spokenPair.Match(data, at))
        {
            string label = pair.Groups["label"].Value;
            labels.Add(char.ToUpper(label[0], CultureInfo.CurrentCulture) + label[1..]);
            values.Add(double.Parse(pair.Groups["value"].Value.Replace(",", ""), CultureInfo.InvariantCulture));
            at = pair.Index + pair.Length;
        }
        if (labels.Count < 2 || data[at..].Trim().Length > 0) return null;
        string? title = parts.Groups["title"].Success ? parts.Groups["title"].Value.Trim(' ', '"', '“', '”', '\'', ',') : null;
        string action = kind.ToLowerInvariant() switch { "bar" => "bar", "pie" => "pie", _ => "donut" };
        return new Step(action, Title: string.IsNullOrEmpty(title) ? null : char.ToUpper(title[0], CultureInfo.CurrentCulture) + title[1..],
            Labels: labels.ToArray(), Values: values.ToArray());
    }

    static readonly string[] small = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
        "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen" };
    static readonly string[] tens = { "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety" };
    static readonly string numberWord = "(?:" + string.Join("|", small.Concat(tens.Skip(2)).Append("hundred").Append("thousand")) + ")";
    // A run of number words. "And" joins only after hundred or thousand, so "two and three" stays two numbers.
    static readonly Regex spelled = new(@"\b" + numberWord + @"(?:(?:[ -]|(?<=hundred|thousand) and | point )" + numberWord + @")*\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// Numbers written out in words, as a speech recognizer may hear them, become digits: "forty four" is 44.
    /// Words that do not make one number are left as they are.
    public static string Numerals(string text) => spelled.Replace(text, match => Spelled(match.Value) is { } number
        ? number.ToString(CultureInfo.InvariantCulture) : match.Value);

    static double? Spelled(string words)
    {
        double total = 0, current = 0, fraction = 0, scale = 1;
        string last = "";
        bool point = false;
        foreach (string word in words.ToLowerInvariant().Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int value = Array.IndexOf(small, word), ten = Array.IndexOf(tens, word);
            if (point)
            {
                if (value is < 0 or > 9) return null;
                fraction += value * (scale /= 10);
                continue;
            }
            string kind = value is >= 1 and <= 9 ? "unit" : value >= 0 ? "teen" : ten >= 2 ? "tens" : word;
            switch (kind)
            {
                case "unit" when last is "" or "tens" or "hundred" or "thousand" or "and":
                case "teen" when last is "" or "hundred" or "thousand" or "and":
                    current += value;
                    break;
                case "tens" when last is "" or "hundred" or "thousand" or "and":
                    current += ten * 10;
                    break;
                case "hundred" when last is "unit" or "teen" && current is > 0 and < 20:
                    current *= 100;
                    break;
                case "thousand" when last is not ("" or "thousand" or "and") && total == 0:
                    total = current * 1000;
                    current = 0;
                    break;
                case "and" when last is "hundred" or "thousand":
                    break;
                case "point" when last is "unit" or "teen" or "tens":
                    point = true;
                    break;
                default:
                    return null;
            }
            last = kind;
        }
        return point && scale == 1 || last == "and" ? null : total + current + fraction;
    }
}
