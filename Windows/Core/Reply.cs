using System.Text.Json.Serialization;

namespace DoomsMagic;

enum ReplyPlacement { Top, Bottom, Left, Right, Center, TopLeft, TopRight, BottomLeft, BottomRight }

/// Placements travel as the same text the Mac uses: "top", "bottom-left" and so on.
sealed class ReplyPlacementText : JsonConverter<ReplyPlacement>
{
    static readonly string[] names =
        { "top", "bottom", "left", "right", "center", "top-left", "top-right", "bottom-left", "bottom-right" };

    public static string RawValue(ReplyPlacement placement) => names[(int)placement];

    public static ReplyPlacement? Parse(string? text)
    {
        int index = Array.IndexOf(names, text);
        return index < 0 ? null : (ReplyPlacement)index;
    }

    public override ReplyPlacement Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        (reader.TokenType == JsonTokenType.String ? Parse(reader.GetString()) : null)
            ?? throw new JsonException("Unknown reply placement.");

    public override void Write(Utf8JsonWriter writer, ReplyPlacement value, JsonSerializerOptions options) =>
        writer.WriteStringValue(RawValue(value));
}

/// What a whole follow-up such as "make it bigger" or "get rid of that" asks for.
record ReplyFollowUp
{
    public bool Dismiss { get; init; }
    public bool ClearAll { get; init; }
    public ReplyStyle Style { get; init; } = new();
    public bool SyncArrowColor { get; init; }

    public Step AsAction() => Dismiss || ClearAll
        ? new Step("done", Dismiss: true)
        : new Step("done", Style: Style, Restyle: true);
}

record ReplyStyle
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Color { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Background { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? Scale { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Bold { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Italic { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(ReplyPlacementText))]
    public ReplyPlacement? Placement { get; init; }
    /// Windows models may also underline a reply.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Underline { get; init; }

    [JsonConstructor] public ReplyStyle() { }

    public ReplyStyle(string? color = null, string? background = null, double? scale = null, bool? bold = null,
        bool? italic = null, ReplyPlacement? placement = null, bool? underline = null)
    {
        Color = color; Background = background; Scale = scale; Bold = bold; Italic = italic;
        Placement = placement; Underline = underline;
    }

    static readonly Dictionary<string, string> colors = new(StringComparer.Ordinal)
    {
        ["white"] = "FFFFFF", ["black"] = "000000", ["red"] = "FF334F", ["orange"] = "FF9F0A",
        ["yellow"] = "FFDA34", ["green"] = "38DB79", ["mint"] = "68F5C2", ["teal"] = "34CEC0",
        ["cyan"] = "58DBFF", ["blue"] = "479DFF", ["purple"] = "BF85FF", ["pink"] = "FF66B3",
        ["gold"] = "FFCC46", ["gray"] = "AAAAAA", ["grey"] = "AAAAAA", ["navy"] = "142340",
        ["indigo"] = "867AFF", ["crimson"] = "D91E36", ["amber"] = "FFBF00", ["magenta"] = "FF3EA5",
        ["sky"] = "5AC8FA", ["dark green"] = "1E8E4E", ["light green"] = "7CEB9F",
        ["白色"] = "FFFFFF", ["白"] = "FFFFFF", ["黑色"] = "000000", ["黑"] = "000000",
        ["红色"] = "FF334F", ["红"] = "FF334F", ["橙色"] = "FF9F0A", ["橘色"] = "FF9F0A",
        ["黄色"] = "FFDA34", ["黄"] = "FFDA34", ["绿色"] = "38DB79", ["绿"] = "38DB79",
        ["青色"] = "58DBFF", ["蓝色"] = "479DFF", ["蓝"] = "479DFF", ["紫色"] = "BF85FF",
        ["紫"] = "BF85FF", ["粉色"] = "FF66B3", ["金色"] = "FFCC46", ["灰色"] = "AAAAAA"
    };

    public static uint? Rgb(string? value)
    {
        if (value == null) return null;
        string trimmed = value.Trim();
        string hex = colors.TryGetValue(trimmed.ToLowerInvariant(), out var named) ? named
            : colors.TryGetValue(trimmed, out named) ? named
            : trimmed.StartsWith('#') ? trimmed[1..] : trimmed;
        if (hex.Length != 6 || !hex.All(char.IsAsciiHexDigit)) return null;
        return Convert.ToUInt32(hex, 16);
    }

    [JsonIgnore] public double Size => Math.Min(4, Math.Max(0.75, Scale ?? 1));

    /// Layers a patch over this style. Colors that cannot be read are left as they were.
    public ReplyStyle Apply(ReplyStyle patch)
    {
        var updated = this with
        {
            Color = Rgb(patch.Color) != null ? patch.Color : Color,
            Background = Rgb(patch.Background) != null ? patch.Background : Background,
            Scale = patch.Scale != null ? patch.Size : Scale,
            Bold = patch.Bold ?? Bold,
            Italic = patch.Italic ?? Italic,
            Placement = patch.Placement ?? Placement,
            Underline = patch.Underline ?? Underline
        };
        return updated;
    }

    [JsonIgnore] public uint Fill => Rgb(Background) ?? 0;

    [JsonIgnore]
    public uint Ink
    {
        get
        {
            uint preferred = Rgb(Color) ?? 0xffffff;
            if (Math.Abs(Brightness(preferred) - Brightness(Fill)) >= 55) return preferred;
            return Brightness(Fill) > 135 ? 0u : 0xffffff;
        }
    }

    public static double Brightness(uint rgb)
    {
        double red = rgb >> 16;
        double green = (rgb >> 8) & 255;
        return 0.299 * red + 0.587 * green + 0.114 * (rgb & 255);
    }

    /// The style part of a whole follow-up, with named colors written as #RRGGBB.
    /// Dismissals and anything longer than a follow-up give nothing.
    public static ReplyStyle? Edit(string words)
    {
        if (Reply.ParseFollowUp(words, 1.0) is not { Dismiss: false, ClearAll: false } followUp)
            return Regex.IsMatch(words.Trim().ToLowerInvariant(),
                @"^(?:(?:okay|ok|please|actually|can you|could you|would you|make|show|that|this|it|the|text|reply|answer) )*underlined?(?: please)?[.!?]*$")
                ? new ReplyStyle(underline: true) : null;
        static string? Hex(string? color) => Rgb(color) is uint rgb ? $"#{rgb:X6}" : null;
        return followUp.Style with { Color = Hex(followUp.Style.Color), Background = Hex(followUp.Style.Background) };
    }
}

record Reply(string Text)
{
    public ReplyStyle Style { get; init; } = new();
    [JsonIgnore] public Guid Reveal { get; init; } = Guid.NewGuid();
    [JsonIgnore] public DateTimeOffset ZoomStart { get; init; } = DateTimeOffset.MinValue;
    [JsonIgnore] public double ZoomFrom { get; init; } = 1.0;

    public double DisplaySize(DateTimeOffset now)
    {
        double t = Math.Min(1, Math.Max(0, (now - ZoomStart).TotalSeconds / 0.36));
        double eased = t * t * (3 - 2 * t);
        return ZoomFrom + (Style.Size - ZoomFrom) * eased;
    }

    public Reply Styled(ReplyStyle patch, Func<DateTimeOffset>? now = null)
    {
        var updated = this with { Style = Style.Apply(patch) };
        if (Style.Ink != updated.Style.Ink || Style.Fill != updated.Style.Fill)
            updated = updated with { Reveal = Guid.NewGuid() };
        if (Style.Size != updated.Style.Size)
        {
            var start = (now ?? (() => DateTimeOffset.Now))();
            updated = updated with { ZoomStart = start, ZoomFrom = DisplaySize(start) };
        }
        return updated;
    }

    // Match whole follow-ups only. Longer requests still reach the planner.
    public Step? Edit(string request) => ParseFollowUp(request)?.AsAction();

    public ReplyFollowUp? ParseFollowUp(string request) => ParseFollowUp(request, Style.Size);

    public static ReplyFollowUp? ParseFollowUp(string request, double currentSize)
    {
        string trimmed = request.Trim();
        if (trimmed.Length == 0) return null;
        return ParseMandarinFollowUp(trimmed, currentSize) ?? ParseEnglishFollowUp(trimmed, currentSize);
    }

    static ReplyFollowUp? ParseMandarinFollowUp(string raw, double currentSize)
    {
        string cleaned = Regex.Replace(raw, @"[。，、！？?!.,“”「」\s]+", " ").Trim();
        if (cleaned.Length == 0 || !cleaned.Any(c => c >= 0x4E00 && c <= 0x9FFF)) return null;
        string compact = cleaned.Replace(" ", "");
        foreach (string negation in new[] { "不要", "别", "不用", "先别", "不要把" })
            if (compact.StartsWith(negation, StringComparison.Ordinal)) return null;
        foreach (string forbidden in new[] { "文档", "邮件", "图表", "文件", "照片", "视频", "窗口", "时钟" })
            if (compact.Contains(forbidden, StringComparison.Ordinal)) return null;
        string[] clearAllPhrases =
        {
            "清屏", "清屏就可以了", "清屏吧", "清一下屏", "清除屏幕", "清空屏幕",
            "把屏幕清掉", "清除所有", "全部清除", "清除标注", "清掉所有", "清空标注"
        };
        if (clearAllPhrases.Contains(compact)) return new ReplyFollowUp { Dismiss = true, ClearAll = true };
        string[] dismissPhrases =
        {
            "清掉", "去掉", "隐藏", "隐藏掉", "关掉", "关闭标注", "删掉", "去掉这个", "把这个去掉"
        };
        if (dismissPhrases.Contains(compact)) return new ReplyFollowUp { Dismiss = true };

        string[] rawParts = cleaned.Replace("并且", " ").Replace("而且", " ").Replace("然后", " ")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (rawParts.Length == 0) return null;

        var style = new ReplyStyle();
        bool syncArrowColor = false, matchedAny = false;
        foreach (string rawPart in rawParts)
        {
            string part = rawPart;
            foreach (string prefix in new[] { "请", "可以", "能不能", "帮我", "麻烦", "稍微", "再", "把" })
                if (part.StartsWith(prefix, StringComparison.Ordinal) && part.Length > prefix.Length)
                    part = part[prefix.Length..];
            bool Is(params string[] phrases) => phrases.Contains(part);
            if (Is("小一点", "小一点儿", "小一些", "小点", "小点儿", "缩小", "字小一点", "字小一点儿", "文字小一点", "文字小一点儿", "调小", "变小"))
                style = style with { Scale = currentSize / 1.5 };
            else if (Is("小很多", "更小", "最小", "缩小很多"))
                style = style with { Scale = currentSize / 2.25 };
            else if (Is("大一点", "大一点儿", "大一些", "大点", "大点儿", "放大", "字大一点", "字大一点儿", "文字大一点", "文字大一点儿", "调大", "变大", "写大一点"))
                style = style with { Scale = currentSize * 1.5 };
            else if (Is("大很多", "超级大", "很大", "特大", "写大很多"))
                style = style with { Scale = currentSize * 3 };
            else if (Is("正常大小", "恢复原样", "默认大小", "原来的大小"))
                style = style with { Scale = 1 };
            else if (Is("放到下面", "移到底部", "放到底部", "放下面", "往下移", "底部"))
                style = style with { Placement = ReplyPlacement.Bottom };
            else if (Is("放到上面", "移到顶部", "放到顶部", "放上面", "往上移", "顶部"))
                style = style with { Placement = ReplyPlacement.Top };
            else if (Is("放到左边", "移到左边", "放左边", "左边"))
                style = style with { Placement = ReplyPlacement.Left };
            else if (Is("放到右边", "移到右边", "放右边", "右边"))
                style = style with { Placement = ReplyPlacement.Right };
            else if (Is("居中", "放到中间", "移到中间", "中间"))
                style = style with { Placement = ReplyPlacement.Center };
            else if (ExtractMandarinColor(part, "背景改成", "文字背景改成", "背景换成", "背景变成", "背景调成", "背景改为") is string bg)
            {
                style = style with { Background = bg };
                syncArrowColor = true;
            }
            else if (ExtractMandarinColor(part, "用", "改成", "换成", "变成", "文字改成", "字改成", "颜色改成") is string fg)
                style = style with { Color = fg };
            else return null;
            matchedAny = true;
        }
        return matchedAny ? new ReplyFollowUp { Style = style, SyncArrowColor = syncArrowColor } : null;
    }

    static string? ExtractMandarinColor(string part, params string[] prefixes)
    {
        foreach (string prefix in prefixes)
        {
            if (!part.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string candidate = part[prefix.Length..];
            if (candidate.EndsWith('写')) candidate = candidate[..^1];
            if (candidate.EndsWith('的')) candidate = candidate[..^1];
            if (ReplyStyle.Rgb(candidate) != null) return candidate;
        }
        return null;
    }

    static ReplyFollowUp? ParseEnglishFollowUp(string raw, double currentSize)
    {
        string words = string.Join(" ", Regex.Replace(raw.ToLowerInvariant(), @"[?!.,]+", "")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (words.Length == 0) return null;

        foreach (string negation in new[] { "don't ", "dont ", "do not ", "never " })
            if (words.StartsWith(negation, StringComparison.Ordinal) || words.Contains(" " + negation, StringComparison.Ordinal))
                return null;

        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (string prefix in new[] { "okay nice ", "okay ", "ok ", "um ", "uh ", "so ", "can you ", "could you ", "would you ", "please ", "actually ", "just " })
            {
                if (!words.StartsWith(prefix, StringComparison.Ordinal)) continue;
                words = words[prefix.Length..];
                changed = true;
            }
        }
        foreach (string suffix in new[] { " please", " thanks", " thank you" })
            if (words.EndsWith(suffix, StringComparison.Ordinal)) words = words[..^suffix.Length];

        string[] clearAllPhrases =
        {
            "clear screen", "clear the screen", "clear all", "clear all annotations",
            "clear annotations", "clear drawings", "clear the overlay", "clear overlays",
            "remove all annotations", "dismiss all"
        };
        if (clearAllPhrases.Contains(words)) return new ReplyFollowUp { Dismiss = true, ClearAll = true };
        string[] dismissPhrases =
        {
            "get rid of that", "get rid of it", "dismiss", "dismiss that", "dismiss it",
            "clear the reply", "clear reply", "hide it", "hide that",
            "remove that", "remove it", "close that", "close it"
        };
        if (dismissPhrases.Contains(words)) return new ReplyFollowUp { Dismiss = true };

        foreach (string prefix in new[] { "make ", "write ", "show ", "turn ", "change ", "set ", "put ", "move ", "place ", "reposition " })
        {
            if (!words.StartsWith(prefix, StringComparison.Ordinal)) continue;
            words = words[prefix.Length..];
            break;
        }
        foreach (string prefix in new[] { "the response ", "the reply ", "the text ", "the answer ", "your answer ", "the callout ", "the label ", "the annotation ", "the note ", "it ", "that ", "this " })
        {
            if (!words.StartsWith(prefix, StringComparison.Ordinal)) continue;
            words = words[prefix.Length..];
            break;
        }

        var style = new ReplyStyle();
        bool syncArrowColor = false;
        string[] parts = words.Split(" and ").Select(part => part.Trim(' ')).ToArray();
        if (parts.Length == 0 || parts.Any(part => part.Length == 0)) return null;

        foreach (string original in parts)
        {
            string part = original;
            switch (part)
            {
                case "bigger" or "larger" or "a little bigger" or "a bit bigger" or "slightly bigger" or "make it bigger":
                    style = style with { Scale = currentSize * 1.5 };
                    break;
                case "huge" or "way bigger" or "much bigger" or "really big" or "super big" or "extra large":
                    style = style with { Scale = currentSize * 3 };
                    break;
                case "double the size" or "twice as big":
                    style = style with { Scale = currentSize * 2 };
                    break;
                case "smaller" or "a little smaller" or "a bit smaller" or "slightly smaller" or "tiny" or "make it smaller":
                    style = style with { Scale = currentSize / 1.5 };
                    break;
                case "way smaller" or "much smaller" or "half the size":
                    style = style with { Scale = currentSize / 2 };
                    break;
                case "normal size" or "the original size" or "default size" or "reset size":
                    style = style with { Scale = 1 };
                    break;
                case "bold":
                    style = style with { Bold = true };
                    break;
                case "italic" or "italics":
                    style = style with { Italic = true };
                    break;
                case "regular":
                    style = style with { Bold = false, Italic = false };
                    break;
                default:
                    if (ParsePlacement(part) is ReplyPlacement placement)
                        style = style with { Placement = placement };
                    else if (ParseBackgroundColor(part) is string background)
                    {
                        style = style with { Background = background };
                        syncArrowColor = true;
                    }
                    else if (ParseTextColor(part) is string foreground)
                        style = style with { Color = foreground };
                    else
                    {
                        if (part.StartsWith("in ", StringComparison.Ordinal)) part = part[3..];
                        if (part.StartsWith("to ", StringComparison.Ordinal)) part = part[3..];
                        string[] pair = part.Split(" on ");
                        if (pair.Length > 2 || ReplyStyle.Rgb(pair[0]) == null) return null;
                        style = style with { Color = pair[0] };
                        if (pair.Length == 2)
                        {
                            if (ReplyStyle.Rgb(pair[1]) == null) return null;
                            style = style with { Background = pair[1] };
                            syncArrowColor = true;
                        }
                    }
                    break;
            }
        }
        return new ReplyFollowUp { Style = style, SyncArrowColor = syncArrowColor };
    }

    static ReplyPlacement? ParsePlacement(string part) => part switch
    {
        "top" or "on top" or "on the top" or "at the top" or "to the top" or "up" => ReplyPlacement.Top,
        "bottom" or "on bottom" or "on the bottom" or "at the bottom" or "to the bottom" or "down" => ReplyPlacement.Bottom,
        "left" or "on the left" or "at the left" or "to the left" => ReplyPlacement.Left,
        "right" or "on the right" or "at the right" or "to the right" => ReplyPlacement.Right,
        "center" or "centered" or "in the center" or "at the center" or "to the center" or "middle" or "in the middle" => ReplyPlacement.Center,
        "top left" or "on the top left" or "at the top left" or "in the top left" or "to the top left" => ReplyPlacement.TopLeft,
        "top right" or "on the top right" or "at the top right" or "in the top right" or "to the top right" => ReplyPlacement.TopRight,
        "bottom left" or "on the bottom left" or "at the bottom left" or "in the bottom left" or "to the bottom left" => ReplyPlacement.BottomLeft,
        "bottom right" or "on the bottom right" or "at the bottom right" or "in the bottom right" or "to the bottom right" => ReplyPlacement.BottomRight,
        _ => null
    };

    static string? ParseBackgroundColor(string part)
    {
        string[] prefixes =
        {
            "the background of the text to ", "background of the text to ",
            "the background of the reply to ", "background of the reply to ",
            "the background of it to ", "the background of that to ",
            "the background color to ", "background color to ",
            "the background to ", "background to ",
            "the background ", "background ",
            "with a ", "with "
        };
        const string ending = " background";
        foreach (string prefix in prefixes)
        {
            if (!part.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string candidate = part[prefix.Length..];
            if (prefix.StartsWith("with", StringComparison.Ordinal))
            {
                if (!candidate.EndsWith(ending, StringComparison.Ordinal)) continue;
                candidate = candidate[..^ending.Length];
            }
            if (ReplyStyle.Rgb(candidate) != null) return candidate;
        }
        if (part.EndsWith(ending, StringComparison.Ordinal))
        {
            string candidate = part[..^ending.Length];
            if (ReplyStyle.Rgb(candidate) != null) return candidate;
        }
        return null;
    }

    static string? ParseTextColor(string part)
    {
        string[] prefixes =
        {
            "the text color to ", "text color to ",
            "the font color to ", "font color to ",
            "the color to ", "color to "
        };
        foreach (string prefix in prefixes)
        {
            if (!part.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string candidate = part[prefix.Length..];
            if (ReplyStyle.Rgb(candidate) != null) return candidate;
        }
        return null;
    }
}

/// Measures text for layout. The Windows app measures with its real fonts.
/// Everywhere else an estimate from character widths stands in.
interface TextMeasuring
{
    /// The size of text at a font size and weight (400 regular to 700 bold), wrapped to a width.
    CGSize Measure(string text, double fontSize, int weight, double maxWidth);
}

sealed class EstimatedText : TextMeasuring
{
    static double Advance(char c) =>
        c >= 0x2E80 ? 1.0 : c == ' ' ? 0.28 : char.IsUpper(c) ? 0.66 : char.IsDigit(c) ? 0.6 :
        c is 'i' or 'l' or 'j' or '.' or ',' or '\'' or '!' or ':' or ';' ? 0.26 : c is 'm' or 'w' ? 0.8 : 0.53;

    public CGSize Measure(string text, double fontSize, int weight, double maxWidth)
    {
        double em = fontSize * (weight >= 700 ? 1.05 : weight >= 600 ? 1.03 : 1.0);
        double lineHeight = Math.Ceiling(fontSize * 1.2), widest = 0;
        int lines = 0;
        foreach (string paragraph in text.Split('\n'))
        {
            double line = 0, word = 0;
            lines++;
            void Break() { widest = Math.Max(widest, line); line = 0; lines++; }
            foreach (char c in paragraph)
            {
                double advance = Advance(c) * em;
                bool breakable = c == ' ' || c >= 0x2E80;
                if (line + advance > maxWidth && line > 0)
                {
                    // Carry the unfinished word to the next line when it fits there.
                    if (!breakable && word > 0 && word < line && word + advance <= maxWidth)
                    {
                        line -= word;
                        Break();
                        line = word;
                    }
                    else
                    {
                        Break();
                        word = 0;
                        if (c == ' ') continue;
                    }
                }
                line += advance;
                word = breakable ? 0 : word + advance;
            }
            widest = Math.Max(widest, line);
        }
        return new CGSize(Math.Min(widest, maxWidth), lines * lineHeight);
    }
}

/// The size of the reply bubble before it is on screen. The view is Bubble.
static class ReplyBubble
{
    public static TextMeasuring Text = new EstimatedText();

    public static int Weight(ReplyStyle style) => style.Bold == true ? 700 : 500;

    /// The widest and tallest the reply text may be on a display of this size.
    public static CGSize TextLimit(Reply reply, CGSize screen)
    {
        double size = reply.Style.Size;
        double measured = Text.Measure(reply.Text, 19 * size, Weight(reply.Style), double.PositiveInfinity).Width;
        double availableWidth = Math.Max(120, screen.Width - 120 - 30 * size);
        double maxWidth = Math.Min(Math.Min(availableWidth, 480 * size), Math.Ceiling(measured) + 2 * size);
        double maxHeight = Math.Max(44, Math.Min(360, screen.Height * 0.40));
        return new CGSize(maxWidth, maxHeight);
    }

    public static CGSize EstimatedSize(Reply reply, CGSize screen)
    {
        double size = reply.Style.Size;
        var limit = TextLimit(reply, screen);
        var bounding = Text.Measure(reply.Text, 19 * size, Weight(reply.Style), Math.Max(1, limit.Width));
        double width = limit.Width + 30 * size;
        double height = Math.Min(limit.Height, Math.Ceiling(bounding.Height)) + 18 * size;
        return new CGSize(width, height);
    }
}
