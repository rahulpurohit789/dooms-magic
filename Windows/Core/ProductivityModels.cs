using System.Globalization;
using System.Text.Json.Serialization;

namespace DoomsMagic;

// Review and intent descriptors

enum ProductivityDomain
{
    MailDraft,
    MailRichText,
    Calendar,
    RecipeOrder,
    InboxTriage,
    AnalyticsTransfer,
    SocialDraft
}

sealed record ProductivityReviewDescriptor(
    ProductivityDomain Domain,
    string Summary,
    bool IsConsequential,
    bool RequiresDraftOnlyGuard,
    bool BlocksExternalTransmission);

// Host bridge

/// What the productivity tasks need from the desktop.
interface ProductivityHost
{
    void VerifyAccess(ProductivityDomain domain);
    void VerifyTarget(string? expectedApp, DesktopDisplay display);
    Task<string> OpenDocument(string path, string? preferredApp, DesktopDisplay display, CancellationToken token);
    Task<string> OpenLink(Uri url, DesktopDisplay display, CancellationToken token);
}

/// The guards every host shares: local files must exist and only web and file links
/// are followed. On its own it opens nothing, which suits a session without a desktop.
/// The Windows host adds the windows and the default handlers on top.
class LocalProductivityHost : ProductivityHost
{
    /// Names the view Doom's Magic keeps for drafts and reviews, as opposed to the system default handler.
    public const string DocumentViewer = "Doom's Magic";

    public virtual void VerifyAccess(ProductivityDomain domain)
    {
        // Local file-backed drafts and read-only inspection need no permission.
    }

    public virtual void VerifyTarget(string? expectedApp, DesktopDisplay display) { }

    public async Task<string> OpenDocument(string path, string? preferredApp, DesktopDisplay display, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(path))
            throw new UserIssue($"Expected local file is missing at {Path.GetFileName(path)}.");
        return await Show(path, preferredApp, display, token);
    }

    public async Task<string> OpenLink(Uri url, DesktopDisplay display, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string scheme = url.IsAbsoluteUri ? url.Scheme.ToLowerInvariant() : "";
        if (scheme is not ("https" or "http" or "file"))
            throw new UserIssue($"Blocked unsupported link scheme for {url.OriginalString}.");
        if (scheme == "file" && !File.Exists(url.LocalPath))
            throw new UserIssue($"Linked local file not found: {Path.GetFileName(url.LocalPath)}.");
        await Browse(url, display, token);
        return url.OriginalString;
    }

    protected virtual Task<string> Show(string path, string? preferredApp, DesktopDisplay display, CancellationToken token) =>
        Task.FromResult($"Saved {Path.GetFileName(path)}");

    protected virtual Task Browse(Uri url, DesktopDisplay display, CancellationToken token) => Task.CompletedTask;
}

// Mail contacts, drafts and rich text

sealed record MailContact(string Name, string Email, string? Note);

sealed record DraftParagraph(string Text, string FontName = "Helvetica", double FontSize = 14,
    IReadOnlyList<string> UnderlinedTerms = null!)
{
    public IReadOnlyList<string> UnderlinedTerms { get; init; } = UnderlinedTerms ?? Array.Empty<string>();

    public bool Equals(DraftParagraph? other) => other != null && Text == other.Text && FontName == other.FontName &&
        FontSize == other.FontSize && Same.Items(UnderlinedTerms, other.UnderlinedTerms);
    public override int GetHashCode() => HashCode.Combine(Text, FontName, FontSize);
}

sealed record DraftSignature(string Text = "Best,\nSender", string FontName = "Garamond", double FontSize = 10);

enum EmailDraftStatus
{
    Draft,
    ClosedRecoverable
}

/// A file that travels with an unsent draft.
sealed record DraftAttachment(string FileName, string ContentType, byte[] Data);

sealed record EmailDraft
{
    public string Id { get; init; } = Guid.NewGuid().ToString().ToUpperInvariant();
    public MailContact? Recipient { get; init; }
    public string? PendingRecipientQuery { get; init; }
    public IReadOnlyList<MailContact> RecipientCandidates { get; init; } = Array.Empty<MailContact>();
    public string Subject { get; init; } = "";
    public string Greeting { get; init; } = "";
    public IReadOnlyList<DraftParagraph> Paragraphs { get; init; } = Array.Empty<DraftParagraph>();
    public IReadOnlyList<string> HaikuLines { get; init; } = Array.Empty<string>();
    public DraftSignature Signature { get; init; } = new();
    public EmailDraftStatus Status { get; init; } = EmailDraftStatus.Draft;
    public bool DraftOnlyLocked { get; init; } = true;
    public string? LastRestrictionNotice { get; init; }
    public string? LastSuggestion { get; init; }
    public string? SavedFilePath { get; init; }

    public bool Equals(EmailDraft? other) => other != null && Id == other.Id && Recipient == other.Recipient &&
        PendingRecipientQuery == other.PendingRecipientQuery &&
        Same.Items(RecipientCandidates, other.RecipientCandidates) && Subject == other.Subject &&
        Greeting == other.Greeting && Same.Items(Paragraphs, other.Paragraphs) &&
        Same.Items(HaikuLines, other.HaikuLines) && Signature == other.Signature && Status == other.Status &&
        DraftOnlyLocked == other.DraftOnlyLocked && LastRestrictionNotice == other.LastRestrictionNotice &&
        LastSuggestion == other.LastSuggestion && SavedFilePath == other.SavedFilePath;
    public override int GetHashCode() => HashCode.Combine(Id, Subject, Greeting, Status);

    public string PlainBody()
    {
        var blocks = new List<string>();
        if (Greeting.Length > 0) blocks.Add(Greeting);
        blocks.AddRange(Paragraphs.Select(paragraph => paragraph.Text));
        if (HaikuLines.Count > 0) blocks.Add(string.Join("\n", HaikuLines));
        if (Signature.Text.Length > 0) blocks.Add(Signature.Text);
        return string.Join("\n\n", blocks);
    }

    IEnumerable<ProductivityRTF.Block> BodyBlocks()
    {
        if (Greeting.Length > 0)
            yield return new(Greeting, Paragraphs.Count > 0 ? Paragraphs[0].FontName : "Helvetica", 14);
        foreach (var paragraph in Paragraphs)
            yield return new(paragraph.Text, paragraph.FontName, paragraph.FontSize, paragraph.UnderlinedTerms);
        if (HaikuLines.Count > 0)
            yield return new(string.Join("\n", HaikuLines), "Georgia", 14,
                Paragraphs.SelectMany(paragraph => paragraph.UnderlinedTerms).ToArray());
        if (Signature.Text.Length > 0)
            yield return new(Signature.Text, Signature.FontName, Signature.FontSize);
    }

    public byte[] RenderedRTF()
    {
        string recipientLine = Recipient != null ? $"{Recipient.Name} <{Recipient.Email}>" : "(unassigned)";
        // The subject stays plain text: mail hosts do not underline subject lines.
        var blocks = new List<ProductivityRTF.Block>
        {
            new($"To: {recipientLine}\nSubject: {Subject}", "Helvetica", 13, Bold: true)
        };
        blocks.AddRange(BodyBlocks());
        return ProductivityRTF.Render(blocks.Select(block => block with { Text = block.Text + "\n\n" }));
    }

    /// The draft as a message file that mail apps open for editing instead of as received mail.
    /// It carries a plain and a formatted body and is never handed to a mail server.
    public byte[] RenderedEML(IReadOnlyList<DraftAttachment>? attachments = null)
    {
        string boundary = "DoomsMagicDraft-" + new string(Id.Where(char.IsAsciiLetterOrDigit).Take(12).ToArray());
        string alternative = boundary + "-body";
        var lines = new List<string>();
        if (Recipient != null) lines.Add("To: " + Mailbox(Recipient));
        lines.Add("Subject: " + Encoded(Header(Subject)));
        lines.Add("MIME-Version: 1.0");
        lines.Add("X-Unsent: 1");
        lines.Add("X-DoomsMagic-Review-Required: true");
        bool mixed = attachments is { Count: > 0 };
        if (mixed)
        {
            lines.Add($"Content-Type: multipart/mixed; boundary=\"{boundary}\"");
            lines.Add("");
            lines.Add("--" + boundary);
        }
        lines.Add($"Content-Type: multipart/alternative; boundary=\"{alternative}\"");
        lines.Add("");
        foreach (var (type, text) in new[] { ("text/plain", PlainBody()), ("text/html", RenderedHTML()) })
        {
            lines.Add("--" + alternative);
            lines.Add($"Content-Type: {type}; charset=utf-8");
            lines.Add("Content-Transfer-Encoding: base64");
            lines.Add("");
            lines.Add(Wrapped(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n"))));
            lines.Add("");
        }
        lines.Add("--" + alternative + "--");
        if (mixed)
        {
            foreach (var attachment in attachments!)
            {
                string name = Header(attachment.FileName).Replace("\"", "");
                lines.Add("");
                lines.Add("--" + boundary);
                lines.Add($"Content-Type: {Header(attachment.ContentType)}; name=\"{Encoded(name)}\"");
                lines.Add("Content-Transfer-Encoding: base64");
                lines.Add($"Content-Disposition: attachment; filename=\"{Encoded(name)}\"");
                lines.Add("");
                lines.Add(Wrapped(attachment.Data));
            }
            lines.Add("--" + boundary + "--");
        }
        return Encoding.ASCII.GetBytes(string.Join("\r\n", lines) + "\r\n");
    }

    string RenderedHTML()
    {
        var html = new StringBuilder("<html><body>");
        foreach (var block in BodyBlocks())
        {
            html.Append("<p style=\"font-family:'").Append(Escaped(block.FontName.Replace("'", "")))
                .Append("',sans-serif;font-size:")
                .Append(block.FontSize.ToString("0.##", CultureInfo.InvariantCulture)).Append("pt\">");
            var underlined = ProductivityRTF.Underlined(block.Text, block.UnderlinedTerms);
            for (int i = 0; i < block.Text.Length; )
            {
                int end = i;
                while (end < block.Text.Length && underlined[end] == underlined[i]) end++;
                string run = Escaped(block.Text[i..end]).Replace("\n", "<br>");
                html.Append(underlined[i] ? "<u>" + run + "</u>" : run);
                i = end;
            }
            html.Append("</p>");
        }
        return html.Append("</body></html>").ToString();
    }

    static string Escaped(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    static string Header(string value) =>
        new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();

    /// Text outside ASCII travels as encoded words, each short enough for one header line.
    static string Encoded(string value)
    {
        if (value.All(char.IsAscii)) return value;
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            if (Encoding.UTF8.GetByteCount(word.ToString()) + rune.Utf8SequenceLength > 42)
            {
                words.Add(word.ToString());
                word.Clear();
            }
            word.Append(rune.ToString());
        }
        words.Add(word.ToString());
        return string.Join("\r\n ", words.Select(part => "=?utf-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(part)) + "?="));
    }

    static string Mailbox(MailContact contact)
    {
        string email = new string(Header(contact.Email).Where(c => c is not ('<' or '>' or ' ')).ToArray());
        string name = Header(contact.Name);
        if (name.Length == 0 || name == email) return email;
        string shown = name.All(char.IsAscii)
            ? "\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : Encoded(name);
        return $"{shown} <{email}>";
    }

    static string Wrapped(byte[] data) =>
        Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks);
}

/// Writes the small subset of rich text the drafts and reports need: fonts, sizes, bold and underline.
static class ProductivityRTF
{
    public sealed record Block(string Text, string FontName, double FontSize,
        IReadOnlyList<string>? UnderlinedTerms = null, bool Bold = false);

    /// Marks every character that belongs to a case-insensitive occurrence of one of the terms.
    public static bool[] Underlined(string text, IReadOnlyList<string>? terms)
    {
        var marks = new bool[text.Length];
        foreach (string term in terms ?? Array.Empty<string>())
        {
            if (term.Length == 0) continue;
            for (int at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase); at >= 0;
                 at = text.IndexOf(term, at + term.Length, StringComparison.OrdinalIgnoreCase))
                Array.Fill(marks, true, at, term.Length);
        }
        return marks;
    }

    public static byte[] Render(IEnumerable<Block> blocks)
    {
        var list = blocks.ToList();
        var fonts = list.Select(block => block.FontName).Distinct().ToList();
        var rtf = new StringBuilder(@"{\rtf1\ansi\ansicpg1252\deff0\uc1{\fonttbl");
        for (int i = 0; i < fonts.Count; i++)
            rtf.Append(@"{\f").Append(i).Append(@"\fnil ")
                .Append(new string(fonts[i].Where(c => c is not (';' or '{' or '}' or '\\') && char.IsAscii(c)).ToArray()))
                .Append(";}");
        rtf.Append("}\n");
        foreach (var block in list)
        {
            int size = (int)Math.Round(block.FontSize * 2);
            rtf.Append(@"\pard\f").Append(fonts.IndexOf(block.FontName)).Append(@"\fs").Append(size)
                .Append(block.Bold ? @"\b " : @"\b0 ");
            var underlined = Underlined(block.Text, block.UnderlinedTerms);
            bool on = false;
            for (int i = 0; i < block.Text.Length; i++)
            {
                char c = block.Text[i];
                if (underlined[i] != on && c != '\n')
                {
                    on = underlined[i];
                    rtf.Append(on ? @"\ul " : @"\ulnone ");
                }
                if (c == '\n') rtf.Append("\\par\n");
                else if (c is '\\' or '{' or '}') rtf.Append('\\').Append(c);
                else if (c == '\t') rtf.Append(@"\tab ");
                else if (c is >= ' ' and < (char)127) rtf.Append(c);
                else if (c >= ' ') rtf.Append(@"\u").Append(((short)c).ToString(CultureInfo.InvariantCulture)).Append('?');
            }
            if (on) rtf.Append(@"\ulnone ");
        }
        return Encoding.ASCII.GetBytes(rtf.Append('}').ToString());
    }
}

// Calendar reading and rescheduling

[JsonConverter(typeof(WeekdayColumnConverter))]
readonly record struct WeekdayColumn(int RawValue) : IComparable<WeekdayColumn>
{
    public static readonly WeekdayColumn Monday = new(1), Tuesday = new(2), Wednesday = new(3), Thursday = new(4),
        Friday = new(5), Saturday = new(6), Sunday = new(7);
    public static readonly IReadOnlyList<WeekdayColumn> AllCases =
        new[] { Monday, Tuesday, Wednesday, Thursday, Friday, Saturday, Sunday };

    public int CompareTo(WeekdayColumn other) => RawValue.CompareTo(other.RawValue);
    public static bool operator <(WeekdayColumn lhs, WeekdayColumn rhs) => lhs.RawValue < rhs.RawValue;
    public static bool operator >(WeekdayColumn lhs, WeekdayColumn rhs) => lhs.RawValue > rhs.RawValue;

    public string Name => RawValue switch
    {
        1 => "Monday", 2 => "Tuesday", 3 => "Wednesday", 4 => "Thursday",
        5 => "Friday", 6 => "Saturday", _ => "Sunday"
    };

    public WeekdayColumn Next => new(RawValue == 7 ? 1 : RawValue + 1);

    public static WeekdayColumn? Parse(string token)
    {
        string lower = token.ToLowerInvariant().Trim();
        foreach (var day in AllCases)
        {
            string name = day.Name.ToLowerInvariant();
            if (name == lower || name[..3] == lower) return day;
        }
        return null;
    }

    public override string ToString() => Name;
}

sealed class WeekdayColumnConverter : JsonConverter<WeekdayColumn>
{
    public override WeekdayColumn Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        WeekdayColumn? day = reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw is >= 1 and <= 7
            ? new WeekdayColumn(raw)
            : reader.TokenType == JsonTokenType.String ? WeekdayColumn.Parse(reader.GetString() ?? "") : null;
        return day ?? throw new JsonException("Unknown weekday.");
    }

    public override void Write(Utf8JsonWriter writer, WeekdayColumn value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value.RawValue);
}

sealed record CalendarEventItem(string Id, string Title, WeekdayColumn Day, int StartMinute, int DurationMinutes,
    string ColorLabel, IReadOnlyList<string> Attendees, string Notes)
{
    /// Minutes from midnight (09:30 is 570).
    [JsonIgnore] public int EndMinute => StartMinute + DurationMinutes;

    [JsonIgnore] public string TimeRangeText => $"{Format(StartMinute)}–{Format(EndMinute)}";

    public bool Overlaps(CalendarEventItem other)
    {
        if (Day != other.Day || Id == other.Id) return false;
        return StartMinute < other.EndMinute && other.StartMinute < EndMinute;
    }

    public static string Format(int minute)
    {
        int clamped = Math.Max(0, Math.Min(24 * 60, minute));
        return string.Create(CultureInfo.InvariantCulture, $"{clamped / 60:00}:{clamped % 60:00}");
    }

    public bool Equals(CalendarEventItem? other) => other != null && Id == other.Id && Title == other.Title &&
        Day == other.Day && StartMinute == other.StartMinute && DurationMinutes == other.DurationMinutes &&
        ColorLabel == other.ColorLabel && Same.Items(Attendees, other.Attendees) && Notes == other.Notes;
    public override int GetHashCode() => HashCode.Combine(Id, Title, Day, StartMinute, DurationMinutes);
}

sealed record CalendarMoveReceipt(string EventID, string Title, WeekdayColumn OldDay, int OldStartMinute,
    WeekdayColumn NewDay, int NewStartMinute, int DurationMinutes, IReadOnlyList<string> NeighboringTitles,
    IReadOnlyList<string> ResolvedConflictWith, bool NotificationsSent, string? PersistedPath)
{
    public bool Equals(CalendarMoveReceipt? other) => other != null && EventID == other.EventID &&
        Title == other.Title && OldDay == other.OldDay && OldStartMinute == other.OldStartMinute &&
        NewDay == other.NewDay && NewStartMinute == other.NewStartMinute &&
        DurationMinutes == other.DurationMinutes && Same.Items(NeighboringTitles, other.NeighboringTitles) &&
        Same.Items(ResolvedConflictWith, other.ResolvedConflictWith) &&
        NotificationsSent == other.NotificationsSent && PersistedPath == other.PersistedPath;
    public override int GetHashCode() => HashCode.Combine(EventID, NewDay, NewStartMinute);
}

// Recipe extraction and order review

sealed record IngredientItem(string? Quantity, string? Unit, string Name, string RawLine, bool IsIllegible, string? Note);

sealed record RecipeExtractionResult(string Title, IReadOnlyList<IngredientItem> Items, IReadOnlyList<string> IllegibleLines)
{
    [JsonIgnore] public IReadOnlyList<IngredientItem> VerifiedItems => Items.Where(item => !item.IsIllegible).ToArray();

    public bool Equals(RecipeExtractionResult? other) => other != null && Title == other.Title &&
        Same.Items(Items, other.Items) && Same.Items(IllegibleLines, other.IllegibleLines);
    public override int GetHashCode() => HashCode.Combine(Title, Items.Count);
}

enum OrderReviewStatus
{
    StoppedAtReview
}

sealed record OrderReviewState(string StoreName, IReadOnlyList<IngredientItem> Items,
    IReadOnlyList<string> ExcludedIllegibleLines, OrderReviewStatus Status, bool CheckoutExecuted, string? ReviewFilePath)
{
    public bool Equals(OrderReviewState? other) => other != null && StoreName == other.StoreName &&
        Same.Items(Items, other.Items) && Same.Items(ExcludedIllegibleLines, other.ExcludedIllegibleLines) &&
        Status == other.Status && CheckoutExecuted == other.CheckoutExecuted && ReviewFilePath == other.ReviewFilePath;
    public override int GetHashCode() => HashCode.Combine(StoreName, Items.Count, Status);
}

// Local inbox triage and link navigation

sealed record InboxMessage(string Id, string SenderName, string SenderEmail, string Subject, string Snippet,
    string Body, IReadOnlyList<string> Links, bool IsUnread, bool IsFlagged, int PriorityScore)
{
    public bool Equals(InboxMessage? other) => other != null && Id == other.Id && SenderName == other.SenderName &&
        SenderEmail == other.SenderEmail && Subject == other.Subject && Snippet == other.Snippet &&
        Body == other.Body && Same.Items(Links, other.Links) && IsUnread == other.IsUnread &&
        IsFlagged == other.IsFlagged && PriorityScore == other.PriorityScore;
    public override int GetHashCode() => HashCode.Combine(Id, Subject, PriorityScore);
}

sealed record InboxTriageResult(IReadOnlyList<InboxMessage> Prioritized, IReadOnlyList<InboxMessage> Omitted,
    IReadOnlyList<string> SummaryBlocks)
{
    public bool Equals(InboxTriageResult? other) => other != null && Same.Items(Prioritized, other.Prioritized) &&
        Same.Items(Omitted, other.Omitted) && Same.Items(SummaryBlocks, other.SummaryBlocks);
    public override int GetHashCode() => HashCode.Combine(Prioritized.Count, Omitted.Count);
}

// Browser tabs, analytics transfer and social draft

sealed record BrowserTab(string Id, string Title, string Url, bool IsActive);

/// The date is an ISO day, YYYY-MM-DD.
sealed record AnalyticsRow(string Id, string Date, string Title, int Impressions, string Link);

sealed record AnalyticsTransferResult(string SourceTabID, bool ReusedExistingTab, string TargetDocumentTitle,
    bool ReusedExistingDocument, string RangeStart, string RangeEnd, IReadOnlyList<AnalyticsRow> Rows,
    int ExcludedOutOfRangeCount, string? ProvenanceWarning, string? CsvPath, string? DocumentPath)
{
    public bool Equals(AnalyticsTransferResult? other) => other != null && SourceTabID == other.SourceTabID &&
        ReusedExistingTab == other.ReusedExistingTab && TargetDocumentTitle == other.TargetDocumentTitle &&
        ReusedExistingDocument == other.ReusedExistingDocument && RangeStart == other.RangeStart &&
        RangeEnd == other.RangeEnd && Same.Items(Rows, other.Rows) &&
        ExcludedOutOfRangeCount == other.ExcludedOutOfRangeCount && ProvenanceWarning == other.ProvenanceWarning &&
        CsvPath == other.CsvPath && DocumentPath == other.DocumentPath;
    public override int GetHashCode() => HashCode.Combine(SourceTabID, RangeStart, RangeEnd, Rows.Count);
}

sealed record SocialDraftState(string Platform, string Text, bool IsComposerOpen, bool IsPosted,
    bool DraftOnlyLocked, string? SavedFilePath);

file static class Same
{
    public static bool Items<T>(IReadOnlyList<T> a, IReadOnlyList<T> b) => a.SequenceEqual(b);
}
