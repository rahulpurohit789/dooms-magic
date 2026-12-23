using System.Globalization;

namespace DoomsMagic;

// Strict intent parser

abstract record ProductivityIntent
{
    // Mail drafting and recipient choice
    public sealed record DraftEmail(string? RecipientQuery, string? Subject, string? BodyText, bool IncludeHaiku) : ProductivityIntent;
    public sealed record ResolveRecipient(string Query) : ProductivityIntent;
    public sealed record SetSubject(string Subject) : ProductivityIntent;
    public sealed record DictateBody(string Text, bool IncludeHaiku) : ProductivityIntent;
    public sealed record ReviseHaiku(string RequiredWord) : ProductivityIntent;
    public sealed record AttemptSendEmail : ProductivityIntent;

    // Rich text, suggestions and draft recovery
    public sealed record UnderlineTerm(string Term) : ProductivityIntent;
    public sealed record SuggestAdditions : ProductivityIntent;
    public sealed record DistinctParagraphFonts : ProductivityIntent;
    public sealed record ApplyOxfordComma : ProductivityIntent;
    public sealed record CloseDraft : ProductivityIntent;
    public sealed record RecoverDraft : ProductivityIntent;

    // Calendar reading and rescheduling
    public sealed record ShowCalendar : ProductivityIntent;
    public sealed record InspectCalendarEvent(string Title) : ProductivityIntent;
    public sealed record RescheduleCalendarEvent(string Title, string TargetDay, int? TargetTimeMinute) : ProductivityIntent;
    public sealed record UndoCalendarMove : ProductivityIntent;

    // Recipe extraction and order review
    public sealed record ExtractRecipeIngredients(string? InlineOrPath) : ProductivityIntent;
    public sealed record RequestOrderReview(string? StoreName) : ProductivityIntent;
    public sealed record AttemptExternalPurchase : ProductivityIntent;

    // Inbox triage and link navigation
    public sealed record TriageInbox : ProductivityIntent;
    public sealed record OpenInboxEmail(string SenderOrSubject) : ProductivityIntent;
    public sealed record OpenEmailLink : ProductivityIntent;
    public sealed record ClearTriageSuggestions : ProductivityIntent;

    // Analytics, tab reuse and social draft-only
    public sealed record ReuseBrowserTab(string Query) : ProductivityIntent;
    public sealed record ExportAnalyticsCSV(string? RangeStart, string? RangeEnd, string? TargetDocument) : ProductivityIntent;
    public sealed record DraftSocialPost(string Platform, string? Text, bool EnforceDraftOnly) : ProductivityIntent;
    public sealed record AttemptPublishSocialPost : ProductivityIntent;

    public ProductivityReviewDescriptor ReviewDescriptor => this switch
    {
        DraftEmail or ResolveRecipient or SetSubject or DictateBody or ReviseHaiku => new(
            ProductivityDomain.MailDraft, "Update local email draft (remains unsent)", false, true, false),
        AttemptSendEmail => new(
            ProductivityDomain.MailDraft, "External email send blocked by draft-only policy", true, true, true),
        UnderlineTerm or SuggestAdditions or DistinctParagraphFonts or ApplyOxfordComma or CloseDraft or RecoverDraft => new(
            ProductivityDomain.MailRichText, "Format or recover local email draft", false, true, false),
        ShowCalendar or InspectCalendarEvent => new(
            ProductivityDomain.Calendar, "Read local calendar events", false, false, false),
        RescheduleCalendarEvent or UndoCalendarMove => new(
            ProductivityDomain.Calendar, "Reschedule local calendar event without sending external invites", true, true, false),
        ExtractRecipeIngredients => new(
            ProductivityDomain.RecipeOrder, "Extract recipe ingredients into structured list", false, false, false),
        RequestOrderReview => new(
            ProductivityDomain.RecipeOrder, "Prepare local order cart stopped at review", true, true, false),
        AttemptExternalPurchase => new(
            ProductivityDomain.RecipeOrder, "External purchase blocked; stop at order review", true, true, true),
        TriageInbox or OpenInboxEmail or ClearTriageSuggestions => new(
            ProductivityDomain.InboxTriage, "Read or triage local inbox without deleting messages", false, false, false),
        OpenEmailLink => new(
            ProductivityDomain.InboxTriage, "Open validated link from active email", true, false, false),
        ReuseBrowserTab or ExportAnalyticsCSV => new(
            ProductivityDomain.AnalyticsTransfer, "Reuse existing tab and export filtered analytics CSV/document", false, true, false),
        DraftSocialPost => new(
            ProductivityDomain.SocialDraft, "Draft social post locally without posting", false, true, false),
        AttemptPublishSocialPost => new(
            ProductivityDomain.SocialDraft, "External social post blocked by draft-only policy", true, true, true),
        _ => throw new InvalidOperationException("Unknown productivity intent.")
    };

    public static ProductivityIntent? Parse(string rawInput)
    {
        string trimmed = rawInput.Trim();
        if (trimmed.Length == 0 || new StringInfo(trimmed).LengthInTextElements > 4000) return null;
        string normalized = trimmed.Replace("’", "'").Replace("‘", "'").Replace("“", "\"").Replace("”", "\"");
        string lower = normalized.ToLowerInvariant();
        string cleaned = lower.Trim('.', '!', '?', ' ');

        // 1. Blocked external sends, purchases and posts (checked before the draft verbs)
        if (Matches(cleaned, @"^(?:please )?(?:send|submit|deliver)(?: the| this)? (?:email|mail|draft|message)$"))
            return new AttemptSendEmail();
        if (Matches(cleaned, @"^(?:please )?(?:buy now|place(?: the)? order|complete(?: the)? checkout|confirm(?: the)? purchase|pay now|submit(?: the)? order)$"))
            return new AttemptExternalPurchase();
        if (Matches(cleaned, @"^(?:please )?(?:post|publish|submit|send)(?: the| this)? (?:tweet|post)$"))
            return new AttemptPublishSocialPost();

        // 2. Social draft-only constraint
        if (cleaned.Contains("don't post the tweet") || cleaned.Contains("do not post the tweet") ||
            Matches(cleaned, @"^(?:please )?(?:just )?draft (?:a |the )?tweet\b"))
        {
            string? text = null;
            var range = Regex.Match(normalized, @"(?i)(?:saying|text:?)\s+(.+?)(?:,\s*don't post.*|$)", RegexOptions.CultureInvariant);
            if (range.Success)
            {
                string matched = range.Value;
                var prefix = Regex.Match(matched, @"(?i)^(?:saying|text:?)\s+", RegexOptions.CultureInvariant);
                if (prefix.Success)
                {
                    string body = matched[prefix.Length..];
                    var stop = Regex.Match(body, @"(?i),?\s*(?:just )?(?:don't|do not) post.*$", RegexOptions.CultureInvariant);
                    if (stop.Success) body = body[..stop.Index];
                    string stripped = body.Trim(' ', '"', '\'', '.');
                    if (stripped.Length > 0) text = stripped;
                }
            }
            bool enforce = lower.Contains("don't post") || lower.Contains("do not post") || lower.Contains("just draft");
            return new DraftSocialPost("X", text, enforce);
        }

        // 3. Email drafting and recipient choice
        if (Capture(normalized, @"(?i)^(?:please )?(?:make|set|change) the subject(?: to)?\s+[""']?(.+?)[""']?[.!?]?$") is string subjectMatch)
            return new SetSubject(subjectMatch);
        if (Capture(normalized, @"(?i)^(?:please )?use the word\s+[""']?([A-Za-z0-9_-]+)[""']?\s+in the haiku[.!?]?$") is string wordMatch)
            return new ReviseHaiku(wordMatch);
        if (Capture(normalized, @"(?i)^(?:please )?(?:pick|choose|select|set|change) (?:recipient|contact)(?: to)?\s+(.+?)[.!?]?$") is string recipientMatch)
            return new ResolveRecipient(recipientMatch);
        if (Capture(normalized, @"(?is)^(?:please )?(?:dictate|write in the email|email body:?)\s+(.+)$") is string bodyMatch)
            return new DictateBody(bodyMatch, lower.Contains("haiku"));
        if (Matches(cleaned, @"^(?:please |can you |could you )?(?:draft|compose|start|create|write) (?:a |an |new )?(?:email|mail)\b"))
        {
            string? recipient = Capture(normalized, @"(?i)\bto\s+([A-Za-z0-9._%+-]+(?:@[A-Za-z0-9.-]+\.[A-Za-z]{2,}|(?:\s+[A-Za-z]+)?))(?=\s+(?:about|with|saying|subject)|[.!?]?$)");
            string? subject = Capture(normalized, @"(?i)\b(?:about|subject)\s+[""']?([^""'.!?\n]+)[""']?");
            string? body = Capture(normalized, @"(?is)\bsaying\s+(.+)$");
            return new DraftEmail(recipient, subject, body, lower.Contains("haiku"));
        }

        // 4. Rich text, suggestions and draft recovery
        if (Capture(normalized, @"(?i)^(?:please |can you |could you )?underline (?:every instance of |all instances of |the word )?[""']?(.+?)[""']?[.!?]?$") is string term)
            return new UnderlineTerm(term);
        if (cleaned is "what else should we say" or "what else should i say" or "suggest what else to say")
            return new SuggestAdditions();
        if (Matches(cleaned, @"^(?:please |can you |could you )?make each paragraph (?:its own|a different) font$"))
            return new DistinctParagraphFonts();
        if (Matches(cleaned, @"^(?:please |can you |could you )?(?:add|use|fix)(?: an| the)? oxford commas?$"))
            return new ApplyOxfordComma();
        if (Matches(cleaned, @"^(?:close|lose|dismiss) (?:the )?(?:compose|draft)$"))
            return new CloseDraft();
        if (Matches(cleaned, @"^(?:please |can you |could you )?(?:reopen|recover|restore|open) (?:the )?drafts?$"))
            return new RecoverDraft();

        // 5. Calendar reading and rescheduling
        if (Matches(cleaned, @"^(?:please |can you |could you )?(?:let me see|show|read|open|check) (?:my |the )?calendar$"))
            return new ShowCalendar();
        if (Matches(cleaned, @"^(?:please )?(?:undo|revert)(?: the)? calendar(?: move| reschedule)?$"))
            return new UndoCalendarMove();
        if (Capture(normalized, @"(?i)^(?:please |can you |could you )?(?:inspect|show details for|check details for) (?:calendar event )?[""']?(.+?)[""']?(?: on(?: my| the)? calendar)?[.!?]?$") is string inspectTitle)
            return new InspectCalendarEvent(inspectTitle);
        if (ParseReschedule(normalized) is ProductivityIntent moveMatch)
            return moveMatch;

        // 6. Recipe extraction and order review
        if (Matches(cleaned, @"^(?:please |can you |could you )?(?:make it a list with all the ingredients|list all the ingredients|extract ingredients|read(?: the)? recipe)\b"))
            return new ExtractRecipeIngredients(Capture(normalized, @"(?is)(?:from|recipe:?)\s+(.+)$"));
        if (Matches(cleaned, @"^(?:please |can you |could you )?(?:order (?:these |the )?ingredients|request an order(?: for(?: the| these)? ingredients)?|checkout(?: the)? ingredients|prepare(?: an)? order(?: review)?)\b"))
            return new RequestOrderReview(Capture(normalized, @"(?i)\bfrom\s+([A-Za-z0-9 &'-]+)[.!?]?$"));

        // 7. Inbox triage and link navigation
        if (Matches(cleaned, @"^(?:what should i prioritize(?: right now)?|(?:please |can you |could you )?(?:triage|prioritize) (?:my )?(?:inbox|emails|mail))$"))
            return new TriageInbox();
        if (Matches(cleaned, @"^(?:please )?clear (?:the )?(?:priority|triage) suggestions$"))
            return new ClearTriageSuggestions();
        if (Capture(normalized, @"(?i)^(?:please |can you |could you )?open(?: up)?\s+([A-Za-z][A-Za-z0-9 ._-]{0,40}?)'s\s+(?:email|mail|message)[.!?]?$") is string possessive)
            return new OpenInboxEmail(possessive);
        if (Capture(normalized, @"(?i)^(?:please |can you |could you )?open(?: the)? (?:email|mail|message) (?:from|about)\s+(.+?)[.!?]?$") is string sender)
            return new OpenInboxEmail(sender);
        if (Matches(cleaned, @"^(?:please |can you |could you )?(?:click|open|follow)(?: on)? the link(?: in (?:the |this )?email)?$"))
            return new OpenEmailLink();

        // 8. Tab reuse and analytics transfer
        if (Capture(normalized, @"(?i)^(?:please |can you |could you )?(?:reuse|switch to)(?: the)?(?: existing)?\s+(.+?)\s+tab[.!?]?$") is string tabQuery)
            return new ReuseBrowserTab(tabQuery);
        if (Matches(cleaned, @"^(?:please |can you |could you )?(?:export(?: it| analytics| the analytics)? as a? ?csv|transfer .*?(?:posts|analytics).*?(?:to|into) .+)$"))
        {
            var explicitRange = ParseDateRange(normalized);
            string? doc = Capture(normalized, @"(?i)\b(?:to|into)\s+[""']?([A-Za-z0-9 _-]+(?:Document|Doc|Report))[""']?");
            return new ExportAnalyticsCSV(explicitRange?.Start, explicitRange?.End, doc);
        }

        return null;
    }

    static bool Matches(string text, string pattern) => Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant);

    static string? Capture(string text, string pattern)
    {
        var match = Regex.Match(text, pattern, RegexOptions.CultureInvariant);
        if (!match.Success || !match.Groups[1].Success) return null;
        string value = match.Groups[1].Value.Trim();
        return value.Length == 0 ? null : value;
    }

    const string RescheduleLead =
        @"(?i)^(?:please |can you |could you )?(?:move|reschedule)\s+(?:the\s+)?[""']?(.+?)[""']?\s+to\s+(tomorrow|monday|tuesday|wednesday|thursday|friday|saturday|sunday)";

    // Speech recognizers rarely write the colon in a time, so "at 10.30", "at 10 30", "at 1030" and
    // "at 10.30 p.m." move the event too, when the digits make a valid time.
    static ProductivityIntent? ParseSpokenReschedule(string text)
    {
        var match = Regex.Match(text, RescheduleLead + @"\s+at\s+(.+?)[.!?]?$", RegexOptions.CultureInvariant);
        if (!match.Success || SpokenTime.Digits(match.Groups[3].Value) is not { } time) return null;
        string title = match.Groups[1].Value.Trim();
        if (title.Length == 0) return null;
        return new RescheduleCalendarEvent(title, match.Groups[2].Value.Trim().ToLowerInvariant(), time.Hour * 60 + time.Minute);
    }

    static ProductivityIntent? ParseReschedule(string text)
    {
        var match = Regex.Match(text, RescheduleLead + @"(?:\s+at\s+(\d{1,2})(?::(\d{2}))?)?[.!?]?$", RegexOptions.CultureInvariant);
        if (!match.Success) return ParseSpokenReschedule(text);
        string title = match.Groups[1].Value.Trim();
        string day = match.Groups[2].Value.Trim().ToLowerInvariant();
        int? targetMinute = null;
        if (match.Groups[3].Success && Number(match.Groups[3].Value) is int hour and >= 0 and <= 23)
        {
            int minute = 0;
            if (match.Groups[4].Success && Number(match.Groups[4].Value) is int parsed and >= 0 and <= 59) minute = parsed;
            targetMinute = hour * 60 + minute;
        }
        return title.Length == 0 ? null : new RescheduleCalendarEvent(title, day, targetMinute);
    }

    static int? Number(string digits) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;

    static (string Start, string End)? ParseDateRange(string text)
    {
        var match = Regex.Match(text, @"(\d{4}-\d{2}-\d{2})\s*(?:to|\.\.|-|–)\s*(\d{4}-\d{2}-\d{2})", RegexOptions.CultureInvariant);
        return match.Success ? (match.Groups[1].Value, match.Groups[2].Value) : null;
    }
}

// ProductivityTools

/// Mail, scheduling and browser task primitives. Everything stays local: drafts are saved
/// unsent, orders stop at review and nothing is posted. One instance exists per conversation
/// and it is used from the interface thread.
sealed class ProductivityTools
{
    /// Builds the host for the plain constructor. The Windows app installs its desktop host here.
    public static Func<ProductivityHost> DefaultHost = () => new LocalProductivityHost();

    readonly string? storageOverride;
    readonly ProductivityHost host;
    readonly Func<DateTimeOffset> now;
    public string? ExpectedHostApp;

    // Mail state
    public IReadOnlyList<MailContact> Contacts { get; private set; } = Array.Empty<MailContact>();
    public EmailDraft? ActiveDraft { get; private set; }
    public IReadOnlyDictionary<string, EmailDraft> RecoverableDrafts => recoverableDrafts;
    Dictionary<string, EmailDraft> recoverableDrafts = new();

    // Calendar state
    public IReadOnlyList<CalendarEventItem> CalendarEvents { get; private set; } = Array.Empty<CalendarEventItem>();
    public string? FocusedCalendarEventID { get; private set; }
    public CalendarMoveReceipt? LastCalendarMove { get; private set; }
    IReadOnlyList<CalendarEventItem>? previousCalendarSnapshot;

    // Recipe state
    public string RecipeSourceText { get; private set; } = "";
    public string RecipeTitle { get; private set; } = "Recipe";
    public RecipeExtractionResult? LastRecipeExtraction { get; private set; }
    public OrderReviewState? LastOrderReview { get; private set; }

    // Inbox state
    public IReadOnlyList<InboxMessage> InboxMessages { get; private set; } = Array.Empty<InboxMessage>();
    public InboxTriageResult? LastTriage { get; private set; }
    public string? HighlightedMessageID { get; private set; }
    public string? ActiveReaderMessageID { get; private set; }
    public string? LastOpenedLink { get; private set; }

    // Browser, analytics and social state
    public IReadOnlyList<BrowserTab> BrowserTabs { get; private set; } = Array.Empty<BrowserTab>();
    public IReadOnlyList<AnalyticsRow> AnalyticsRows { get; private set; } = Array.Empty<AnalyticsRow>();
    public string? ExistingReportRangeDescription { get; private set; }
    public AnalyticsTransferResult? LastAnalyticsTransfer { get; private set; }
    public SocialDraftState? SocialDraft { get; private set; }

    static readonly string[] distinctFonts = { "Comic Sans MS", "Georgia", "Trebuchet MS", "Wide" };

    /// The contract constructor: one instance per conversation.
    public ProductivityTools() : this(null, null) { }

    public ProductivityTools(string? storageDirectory = null, ProductivityHost? host = null,
        Func<DateTimeOffset>? now = null)
    {
        storageOverride = storageDirectory;
        this.host = host ?? DefaultHost();
        this.now = now ?? (() => DateTimeOffset.Now);
    }

    /// Strict check for actionable intents.
    public static bool Accepts(string input) => ProductivityIntent.Parse(input) != null;

    /// Tells the caller what needs review before anything runs.
    public static ProductivityReviewDescriptor? ReviewDescriptor(string input) =>
        ProductivityIntent.Parse(input)?.ReviewDescriptor;

    /// Copies the state so that a parallel assistant works on its own.
    public ProductivityTools Fork()
    {
        var copy = new ProductivityTools(storageOverride, host, now);
        copy.ExpectedHostApp = ExpectedHostApp;
        copy.Contacts = Contacts;
        copy.ActiveDraft = ActiveDraft;
        copy.recoverableDrafts = new(recoverableDrafts);
        copy.CalendarEvents = CalendarEvents;
        copy.FocusedCalendarEventID = FocusedCalendarEventID;
        copy.LastCalendarMove = LastCalendarMove;
        copy.previousCalendarSnapshot = previousCalendarSnapshot;
        copy.RecipeSourceText = RecipeSourceText;
        copy.RecipeTitle = RecipeTitle;
        copy.LastRecipeExtraction = LastRecipeExtraction;
        copy.LastOrderReview = LastOrderReview;
        copy.InboxMessages = InboxMessages;
        copy.LastTriage = LastTriage;
        copy.HighlightedMessageID = HighlightedMessageID;
        copy.ActiveReaderMessageID = ActiveReaderMessageID;
        copy.LastOpenedLink = LastOpenedLink;
        copy.BrowserTabs = BrowserTabs;
        copy.AnalyticsRows = AnalyticsRows;
        copy.ExistingReportRangeDescription = ExistingReportRangeDescription;
        copy.LastAnalyticsTransfer = LastAnalyticsTransfer;
        copy.SocialDraft = SocialDraft;
        return copy;
    }

    // Configuration

    public void ConfigureContacts(IEnumerable<MailContact> contacts) => Contacts = contacts.ToArray();

    public void ConfigureCalendar(IEnumerable<CalendarEventItem> events)
    {
        CalendarEvents = events.ToArray();
        LastCalendarMove = null;
        FocusedCalendarEventID = null;
        previousCalendarSnapshot = null;
    }

    public void ConfigureRecipe(string title, string text)
    {
        LastRecipeExtraction = null;
        LastOrderReview = null;
        RecipeTitle = title;
        RecipeSourceText = text;
    }

    public void ConfigureInbox(IEnumerable<InboxMessage> messages)
    {
        InboxMessages = messages.ToArray();
        LastTriage = null;
        HighlightedMessageID = null;
        ActiveReaderMessageID = null;
    }

    public void ConfigureBrowserTabs(IEnumerable<BrowserTab> tabs) => BrowserTabs = tabs.ToArray();

    public void ConfigureAnalytics(IEnumerable<AnalyticsRow> rows, string? existingReportRange = null)
    {
        AnalyticsRows = rows.ToArray();
        ExistingReportRangeDescription = existingReportRange;
    }

    // Main entry point

    public async Task<string> Perform(string input, DesktopDisplay display, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var intent = ProductivityIntent.Parse(input) ?? throw new UserIssue("Unsupported productivity request.");

        var descriptor = intent.ReviewDescriptor;
        host.VerifyAccess(descriptor.Domain);
        host.VerifyTarget(ExpectedHostApp, display);
        token.ThrowIfCancellationRequested();

        switch (intent)
        {
            case ProductivityIntent.DraftEmail draft:
                return await HandleDraftEmail(draft.RecipientQuery, draft.Subject, draft.BodyText, draft.IncludeHaiku, display, token);
            case ProductivityIntent.ResolveRecipient recipient:
                return await HandleResolveRecipient(recipient.Query, display, token);
            case ProductivityIntent.SetSubject subject:
                return await HandleSetSubject(subject.Subject, display, token);
            case ProductivityIntent.DictateBody body:
                return await HandleDictateBody(body.Text, body.IncludeHaiku, display, token);
            case ProductivityIntent.ReviseHaiku haiku:
                return await HandleReviseHaiku(haiku.RequiredWord, display, token);
            case ProductivityIntent.AttemptSendEmail:
                throw new UserIssue("Automatic email sending is disabled. Review and send the unsent draft yourself.");

            case ProductivityIntent.UnderlineTerm underline:
                return await HandleUnderlineTerm(underline.Term, display, token);
            case ProductivityIntent.SuggestAdditions:
                return await HandleSuggestAdditions(display, token);
            case ProductivityIntent.DistinctParagraphFonts:
                return await HandleDistinctParagraphFonts(display, token);
            case ProductivityIntent.ApplyOxfordComma:
                return await HandleApplyOxfordComma(display, token);
            case ProductivityIntent.CloseDraft:
                return HandleCloseDraft();
            case ProductivityIntent.RecoverDraft:
                return await HandleRecoverDraft(display, token);

            case ProductivityIntent.ShowCalendar:
                return HandleShowCalendar();
            case ProductivityIntent.InspectCalendarEvent inspect:
                return HandleInspectCalendarEvent(inspect.Title);
            case ProductivityIntent.RescheduleCalendarEvent move:
                return await HandleRescheduleCalendarEvent(move.Title, move.TargetDay, move.TargetTimeMinute, display, token);
            case ProductivityIntent.UndoCalendarMove:
                return HandleUndoCalendarMove();

            case ProductivityIntent.ExtractRecipeIngredients extract:
                return HandleExtractRecipeIngredients(extract.InlineOrPath);
            case ProductivityIntent.RequestOrderReview order:
                return await HandleRequestOrderReview(order.StoreName, display, token);
            case ProductivityIntent.AttemptExternalPurchase:
                throw new UserIssue("External purchases are disabled. Order remains stopped at review for manual confirmation.");

            case ProductivityIntent.TriageInbox:
                return HandleTriageInbox();
            case ProductivityIntent.OpenInboxEmail open:
                return HandleOpenInboxEmail(open.SenderOrSubject);
            case ProductivityIntent.OpenEmailLink:
                return await HandleOpenEmailLink(display, token);
            case ProductivityIntent.ClearTriageSuggestions:
                LastTriage = null;
                return $"Cleared priority suggestions. All {InboxMessages.Count} inbox messages remain untouched.";

            case ProductivityIntent.ReuseBrowserTab tab:
                return HandleReuseBrowserTab(tab.Query);
            case ProductivityIntent.ExportAnalyticsCSV export:
                return await HandleExportAnalyticsCSV(export.RangeStart, export.RangeEnd, export.TargetDocument, display, token);
            case ProductivityIntent.DraftSocialPost post:
                return await HandleDraftSocialPost(post.Platform, post.Text, post.EnforceDraftOnly, display, token);
            case ProductivityIntent.AttemptPublishSocialPost:
                if (SocialDraft != null)
                    SocialDraft = SocialDraft with { IsPosted = false, IsComposerOpen = true, DraftOnlyLocked = true };
                throw new UserIssue("Posting is blocked by the draft-only constraint. Composer remains open for review.");
            default:
                throw new UserIssue("Unsupported productivity request.");
        }
    }

    // Mail drafting and recipient choice

    /// Saves the draft, makes it the active one and shows it without sending anything.
    async Task<EmailDraft> Keep(EmailDraft draft, DesktopDisplay display, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var saved = PersistDraft(ref draft);
        ActiveDraft = draft;
        recoverableDrafts[draft.Id] = draft;
        await host.OpenDocument(saved.RtfPath, LocalProductivityHost.DocumentViewer, display, token);
        return draft;
    }

    async Task<string> HandleDraftEmail(string? recipientQuery, string? subject, string? bodyText, bool includeHaiku,
        DesktopDisplay display, CancellationToken token)
    {
        var draft = (ActiveDraft ?? new EmailDraft()) with { Status = EmailDraftStatus.Draft, DraftOnlyLocked = true };

        var prompts = new List<string>();
        if (!string.IsNullOrEmpty(recipientQuery))
        {
            switch (ResolveContact(recipientQuery))
            {
                case ContactMatch.Exact exact:
                    draft = draft with { Recipient = exact.Contact, PendingRecipientQuery = null, RecipientCandidates = Array.Empty<MailContact>() };
                    break;
                case ContactMatch.Ambiguous ambiguous:
                    draft = draft with { PendingRecipientQuery = recipientQuery, RecipientCandidates = ambiguous.Matches };
                    string options = string.Join(", ", ambiguous.Matches.Select(contact => $"{contact.Name} <{contact.Email}>"));
                    prompts.Add($"Multiple contacts match {recipientQuery}: {options}. Choose a recipient.");
                    break;
                default:
                    draft = draft with { PendingRecipientQuery = recipientQuery, RecipientCandidates = Array.Empty<MailContact>() };
                    prompts.Add($"No contact found for {recipientQuery}. Provide an email address or known contact.");
                    break;
            }
        }
        else if (draft.Recipient == null)
        {
            prompts.Add("Who is it to, and what should it say?");
        }

        if (!string.IsNullOrEmpty(subject)) draft = draft with { Subject = subject };

        if (!string.IsNullOrEmpty(bodyText))
            draft = ApplyDictatedContent(bodyText, includeHaiku, draft);
        else if (includeHaiku && draft.HaikuLines.Count == 0)
            draft = draft with { HaikuLines = GenerateHaiku(draft.Subject.Length == 0 ? "today" : draft.Subject, null) };

        draft = await Keep(draft, display, token);

        if (prompts.Count > 0) return string.Join(" ", prompts) + " Draft saved unsent for review.";
        string toLabel = draft.Recipient?.Name ?? "unassigned";
        string subjectLabel = draft.Subject.Length == 0 ? "(no subject)" : draft.Subject;
        return $"Email draft updated for {toLabel}, subject “{subjectLabel}”. Left unsent for review.";
    }

    async Task<string> HandleResolveRecipient(string query, DesktopDisplay display, CancellationToken token)
    {
        var draft = ActiveDraft ?? new EmailDraft();
        switch (ResolveContact(query))
        {
            case ContactMatch.Exact exact:
                draft = draft with { Recipient = exact.Contact, PendingRecipientQuery = null, RecipientCandidates = Array.Empty<MailContact>() };
                await Keep(draft, display, token);
                return $"Set recipient to {exact.Contact.Name} <{exact.Contact.Email}>. Draft remains unsent.";
            case ContactMatch.Ambiguous ambiguous:
                draft = draft with { PendingRecipientQuery = query, RecipientCandidates = ambiguous.Matches };
                ActiveDraft = draft;
                recoverableDrafts[draft.Id] = draft;
                string options = string.Join(", ", ambiguous.Matches.Select(contact => $"{contact.Name} <{contact.Email}>"));
                return $"Still ambiguous for {query}: {options}. Specify full name or email.";
            default:
                throw new UserIssue($"Could not resolve recipient “{query}”. Draft preserved.");
        }
    }

    async Task<string> HandleSetSubject(string subject, DesktopDisplay display, CancellationToken token)
    {
        var draft = (ActiveDraft ?? new EmailDraft()) with { Subject = subject, Status = EmailDraftStatus.Draft };
        await Keep(draft, display, token);
        return $"Updated subject to “{subject}”. Draft remains unsent.";
    }

    async Task<string> HandleDictateBody(string text, bool includeHaiku, DesktopDisplay display, CancellationToken token)
    {
        var draft = (ActiveDraft ?? new EmailDraft()) with { Status = EmailDraftStatus.Draft };
        draft = await Keep(ApplyDictatedContent(text, includeHaiku, draft), display, token);
        return $"Updated email draft body ({draft.Paragraphs.Count} paragraph(s), {draft.HaikuLines.Count} haiku line(s)). Left unsent for review.";
    }

    async Task<string> HandleReviseHaiku(string requiredWord, DesktopDisplay display, CancellationToken token)
    {
        var draft = ActiveDraft ?? throw new UserIssue("Start an email draft before revising the haiku.");
        draft = draft with
        {
            HaikuLines = GenerateHaiku(draft.Subject.Length == 0 ? requiredWord : draft.Subject, requiredWord, draft.HaikuLines)
        };
        draft = await Keep(draft, display, token);
        return $"Updated haiku to include “{requiredWord}”: {string.Join(" / ", draft.HaikuLines)}. Draft left unsent.";
    }

    abstract record ContactMatch
    {
        public sealed record Exact(MailContact Contact) : ContactMatch;
        public sealed record Ambiguous(IReadOnlyList<MailContact> Matches) : ContactMatch;
        public sealed record None : ContactMatch;
    }

    ContactMatch ResolveContact(string query)
    {
        string trimmed = query.Trim();
        if (trimmed.Contains('@') && trimmed.Contains('.'))
        {
            var existing = Contacts.FirstOrDefault(contact => string.Equals(contact.Email, trimmed, StringComparison.OrdinalIgnoreCase));
            return new ContactMatch.Exact(existing ?? new MailContact(trimmed, trimmed, null));
        }
        var exact = Contacts.Where(contact => string.Equals(contact.Name, trimmed, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact.Length > 1) return new ContactMatch.Ambiguous(exact);
        if (exact.Length == 1) return new ContactMatch.Exact(exact[0]);
        string lower = trimmed.ToLowerInvariant();
        var partial = Contacts.Where(contact =>
            contact.Name.ToLowerInvariant().Contains(lower) || contact.Email.ToLowerInvariant().Contains(lower)).ToArray();
        if (partial.Length == 1) return new ContactMatch.Exact(partial[0]);
        if (partial.Length > 1) return new ContactMatch.Ambiguous(partial);
        return new ContactMatch.None();
    }

    EmailDraft ApplyDictatedContent(string raw, bool includeHaiku, EmailDraft draft)
    {
        string prose = StripHesitations(raw);
        var greeting = Regex.Match(prose, @"^(?:Hi|Hello|Hey|Dear)\s+[A-Za-z]+[,!]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (greeting.Success)
        {
            draft = draft with { Greeting = greeting.Value.Trim() };
            prose = prose[greeting.Length..].Trim();
        }
        bool shouldGenerateHaiku = includeHaiku;
        var haikuInstruction = Regex.Match(prose, @"(?i)\b(?:and\s+)?(?:add|write|include)\s+a\s+haiku\b.*$", RegexOptions.CultureInvariant);
        if (haikuInstruction.Success)
        {
            shouldGenerateHaiku = true;
            prose = prose[..haikuInstruction.Index].Trim(' ', ',', '.', ';');
        }
        if (prose.Length > 0)
        {
            if (shouldGenerateHaiku && !prose.EndsWith(':')) prose += ":";
            var paragraphs = draft.Paragraphs.ToList();
            foreach (string part in prose.Split("\n\n").Select(part => part.Trim()).Where(part => part.Length > 0))
                if (!paragraphs.Any(paragraph => paragraph.Text == part)) paragraphs.Add(new DraftParagraph(part));
            draft = draft with { Paragraphs = paragraphs };
        }
        if (shouldGenerateHaiku)
            draft = draft with { HaikuLines = GenerateHaiku(draft.Subject.Length == 0 ? "today" : draft.Subject, null) };
        return draft;
    }

    public static string StripHesitations(string text)
    {
        string result = text;
        foreach (string pattern in new[] { @"(?i)\b(?:um+|uh+|er+|ah+)\b[,\s]*", @"(?i)\blike,\s+(?:uh+|um+)\b[,\s]*" })
            result = Regex.Replace(result, pattern, "", RegexOptions.CultureInvariant);
        result = Regex.Replace(result, @"[ \t]{2,}", " ");
        result = Regex.Replace(result, @"[ \t]+([,.:;!?])", "$1");
        return result.Trim();
    }

    static IReadOnlyList<string> GenerateHaiku(string topic, string? requiredWord, IReadOnlyList<string>? existing = null)
    {
        IReadOnlyList<string> lines;
        if (existing is { Count: 3 })
        {
            lines = existing;
        }
        else
        {
            string cleanTopic = topic.Trim();
            lines = new[]
            {
                "Quiet morning light",
                "Clear plans gather on the page",
                $"{(cleanTopic.Length == 0 ? "New ideas" : cleanTopic)} lifts our thoughts"
            };
        }
        if (string.IsNullOrEmpty(requiredWord)) return lines;
        if (string.Join(" ", lines).Contains(requiredWord, StringComparison.OrdinalIgnoreCase)) return lines;
        return new[] { lines[0], lines[1], $"{requiredWord} lifts our thoughts" };
    }

    // Rich text, suggestions and draft recovery

    async Task<string> HandleUnderlineTerm(string term, DesktopDisplay display, CancellationToken token)
    {
        var draft = ActiveDraft ?? throw new UserIssue("Open or create an email draft before applying formatting.");
        string cleanTerm = term.Trim();
        if (cleanTerm.Length == 0) throw new UserIssue("Specify a word or phrase to underline.");

        bool Has(DraftParagraph paragraph) =>
            paragraph.UnderlinedTerms.Any(existing => string.Equals(existing, cleanTerm, StringComparison.OrdinalIgnoreCase));
        DraftParagraph With(DraftParagraph paragraph) =>
            Has(paragraph) ? paragraph : paragraph with { UnderlinedTerms = paragraph.UnderlinedTerms.Append(cleanTerm).ToArray() };

        int matchedBodyCount = 0;
        var paragraphs = draft.Paragraphs.ToList();
        for (int index = 0; index < paragraphs.Count; index++)
        {
            if (!paragraphs[index].Text.Contains(cleanTerm, StringComparison.OrdinalIgnoreCase)) continue;
            paragraphs[index] = With(paragraphs[index]);
            matchedBodyCount++;
        }
        if (string.Join("\n", draft.HaikuLines).Contains(cleanTerm, StringComparison.OrdinalIgnoreCase))
        {
            if (paragraphs.Count == 0) paragraphs.Add(new DraftParagraph("", UnderlinedTerms: new[] { cleanTerm }));
            else paragraphs[0] = With(paragraphs[0]);
            matchedBodyCount++;
        }

        const string subjectRestriction = "Subject lines cannot be underlined in the mail host; only body text was underlined.";
        draft = draft with { Paragraphs = paragraphs, LastRestrictionNotice = subjectRestriction };
        await Keep(draft, display, token);
        return $"Underlined “{cleanTerm}” across {matchedBodyCount} body section(s). {subjectRestriction}";
    }

    async Task<string> HandleSuggestAdditions(DesktopDisplay display, CancellationToken token)
    {
        var draft = ActiveDraft ?? throw new UserIssue("Open an email draft first to generate suggestions.");
        const string suggestion = "Ask about availability for a quick follow-up this week.";
        const string question = "What does your availability look like this week?";
        var activeUnderlines = draft.Paragraphs.SelectMany(paragraph => paragraph.UnderlinedTerms)
            .Distinct().OrderBy(term => term, StringComparer.Ordinal).ToArray();
        if (!draft.Paragraphs.Any(paragraph => paragraph.Text == question))
            draft = draft with { Paragraphs = draft.Paragraphs.Append(new DraftParagraph(question, UnderlinedTerms: activeUnderlines)).ToArray() };
        draft = draft with { LastSuggestion = suggestion };
        await Keep(draft, display, token);
        return $"Suggestion: {suggestion} Added question to draft body (unsent).";
    }

    async Task<string> HandleDistinctParagraphFonts(DesktopDisplay display, CancellationToken token)
    {
        var draft = ActiveDraft ?? throw new UserIssue("Open an email draft before changing paragraph fonts.");
        if (draft.Paragraphs.Count == 0) throw new UserIssue("The draft has no body paragraphs to format.");
        double[] sizes = { 14, 15, 13, 16 };
        draft = draft with
        {
            Paragraphs = draft.Paragraphs.Select((paragraph, index) => paragraph with
            {
                FontName = distinctFonts[index % distinctFonts.Length],
                FontSize = sizes[index % sizes.Length]
            }).ToArray(),
            // The signature stays tracked on its own in small Garamond.
            Signature = draft.Signature with { FontName = "Garamond", FontSize = 10 }
        };
        draft = await Keep(draft, display, token);
        string assigned = string.Join(", ", draft.Paragraphs.Select(paragraph => paragraph.FontName));
        return $"Assigned distinct fonts per paragraph ({assigned}) and kept signature in small Garamond.";
    }

    async Task<string> HandleApplyOxfordComma(DesktopDisplay display, CancellationToken token)
    {
        var draft = ActiveDraft ?? throw new UserIssue("Open an email draft before applying Oxford commas.");
        int updatedCount = 0;
        var paragraphs = draft.Paragraphs.Select(paragraph =>
        {
            string updated = InsertOxfordCommas(paragraph.Text);
            if (updated == paragraph.Text) return paragraph;
            updatedCount++;
            return paragraph with { Text = updated };
        }).ToArray();
        await Keep(draft with { Paragraphs = paragraphs }, display, token);
        return $"Applied Oxford comma formatting across {updatedCount} paragraph(s). Draft remains unsent.";
    }

    /// Turns "A, B and C" into "A, B, and C" without doubling an existing ", and".
    public static string InsertOxfordCommas(string text)
    {
        var regex = new Regex(@"(\b[A-Za-z0-9'-]+(?:,\s+[A-Za-z0-9'-]+)+)\s+(and|or)\s+([A-Za-z0-9'-]+\b)", RegexOptions.CultureInvariant);
        string result = text;
        int start = 0;
        while (start < result.Length && regex.Match(result, start) is { Success: true } match)
        {
            string head = match.Groups[1].Value;
            if (head.EndsWith(','))
            {
                start = match.Index + match.Length;
                continue;
            }
            string replacement = $"{head}, {match.Groups[2].Value} {match.Groups[3].Value}";
            result = result[..match.Index] + replacement + result[(match.Index + match.Length)..];
            start = match.Index + replacement.Length;
        }
        return result;
    }

    string HandleCloseDraft()
    {
        var draft = ActiveDraft ?? throw new UserIssue("No active email draft to close.");
        draft = draft with { Status = EmailDraftStatus.ClosedRecoverable };
        PersistDraft(ref draft);
        recoverableDrafts[draft.Id] = draft;
        ActiveDraft = null;
        return $"Closed compose. Draft “{(draft.Subject.Length == 0 ? draft.Id : draft.Subject)}” saved in Drafts for recovery.";
    }

    async Task<string> HandleRecoverDraft(DesktopDisplay display, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (LoadLatestPersistedDraft() is EmailDraft loaded)
        {
            var restored = await Keep(loaded with { Status = EmailDraftStatus.Draft }, display, token);
            return $"Recovered draft “{(restored.Subject.Length == 0 ? restored.Id : restored.Subject)}” with {restored.Paragraphs.Count} paragraph(s) preserved.";
        }
        if (recoverableDrafts.Values.FirstOrDefault() is EmailDraft cached)
        {
            cached = cached with { Status = EmailDraftStatus.Draft };
            var saved = PersistDraft(ref cached);
            ActiveDraft = cached;
            await host.OpenDocument(saved.RtfPath, LocalProductivityHost.DocumentViewer, display, token);
            return $"Recovered draft “{(cached.Subject.Length == 0 ? cached.Id : cached.Subject)}”.";
        }
        throw new UserIssue("No saved draft found to recover.");
    }

    // Calendar reading and rescheduling

    string HandleShowCalendar()
    {
        var lines = WeekdayColumn.AllCases.Select(day =>
        {
            var items = CalendarEvents.Where(item => item.Day == day).OrderBy(item => item.StartMinute).ToArray();
            if (items.Length == 0) return null;
            string rendered = string.Join("; ", items.Select(item => $"{item.Title} ({item.TimeRangeText}, {item.DurationMinutes}m)"));
            return $"{day.Name}: {rendered}";
        }).Where(line => line != null).ToArray();
        return lines.Length == 0 ? "Calendar is empty." : "Week view — " + string.Join(" | ", lines);
    }

    string HandleInspectCalendarEvent(string title)
    {
        int index = MatchCalendarEventIndex(title);
        if (index < 0) throw new UserIssue($"No calendar event matched “{title}”.");
        var item = CalendarEvents[index];
        FocusedCalendarEventID = item.Id;
        return $"Focused {item.Title} on {item.Day.Name} {item.TimeRangeText} ({item.DurationMinutes}m).";
    }

    async Task<string> HandleRescheduleCalendarEvent(string title, string targetDay, int? targetTimeMinute,
        DesktopDisplay display, CancellationToken token)
    {
        int eventIndex = MatchCalendarEventIndex(title);
        if (eventIndex < 0) throw new UserIssue($"No calendar event matched “{title}”.");
        var original = CalendarEvents[eventIndex];
        WeekdayColumn destinationDay = targetDay == "tomorrow"
            ? original.Day.Next
            : WeekdayColumn.Parse(targetDay) ?? throw new UserIssue($"Unrecognized target day “{targetDay}”.");

        // Keep the duration and step past any meeting already on the destination day.
        var candidate = original with { Day = destinationDay, StartMinute = targetTimeMinute ?? original.StartMinute };
        var neighbors = CalendarEvents.Where(item => item.Day == destinationDay && item.Id != original.Id)
            .OrderBy(item => item.StartMinute).ToArray();

        var conflicts = new List<string>();
        bool shifted = true;
        while (shifted)
        {
            shifted = false;
            foreach (var neighbor in neighbors)
            {
                if (!candidate.Overlaps(neighbor)) continue;
                if (!conflicts.Contains(neighbor.Title)) conflicts.Add(neighbor.Title);
                // Place it right after the meeting it would overlap.
                candidate = candidate with { StartMinute = neighbor.EndMinute };
                shifted = true;
                break;
            }
        }
        if (candidate.EndMinute > 24 * 60)
            throw new UserIssue($"No conflict-free slot available on {destinationDay.Name} for {original.Title}.");

        token.ThrowIfCancellationRequested();
        previousCalendarSnapshot = CalendarEvents;
        var events = CalendarEvents.ToArray();
        events[eventIndex] = candidate;
        CalendarEvents = events;
        var saved = PersistCalendar(candidate);

        LastCalendarMove = new CalendarMoveReceipt(candidate.Id, candidate.Title, original.Day, original.StartMinute,
            candidate.Day, candidate.StartMinute, candidate.DurationMinutes,
            neighbors.Select(neighbor => neighbor.Title).ToArray(), conflicts, false, saved.JsonPath);
        await host.OpenDocument(saved.IcsPath, null, display, token);

        string conflictNote = conflicts.Count == 0 ? "No conflicts." : $"Avoided conflict with {string.Join(", ", conflicts)}.";
        return $"Moved {candidate.Title} from {original.Day.Name} {original.TimeRangeText} to {candidate.Day.Name} {candidate.TimeRangeText} ({candidate.DurationMinutes}m). {conflictNote} External invite notifications were not sent.";
    }

    string HandleUndoCalendarMove()
    {
        CalendarEvents = previousCalendarSnapshot ?? throw new UserIssue("No calendar move available to undo.");
        previousCalendarSnapshot = null;
        PersistCalendar(null);
        return "Reverted the last calendar move and persisted restored schedule.";
    }

    int MatchCalendarEventIndex(string query)
    {
        string lower = query.ToLowerInvariant().Trim();
        var titles = CalendarEvents.Select(item => item.Title.ToLowerInvariant()).ToList();
        // An exact title wins, so "crit" selects "Crit" over "Creative review".
        int exact = titles.IndexOf(lower);
        if (exact >= 0) return exact;
        // Then a whole word of the title.
        int word = titles.FindIndex(title => title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(lower));
        return word >= 0 ? word : titles.FindIndex(title => title.Contains(lower));
    }

    // Recipe extraction and order review

    string HandleExtractRecipeIngredients(string? inlineOrPath)
    {
        string sourceText;
        if (!string.IsNullOrEmpty(inlineOrPath))
        {
            string expanded = inlineOrPath == "~" || inlineOrPath.StartsWith("~/") || inlineOrPath.StartsWith("~\\")
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + inlineOrPath[1..]
                : inlineOrPath;
            sourceText = expanded.IndexOfAny(Path.GetInvalidPathChars()) < 0 && File.Exists(expanded)
                ? File.ReadAllText(expanded, Encoding.UTF8) : inlineOrPath;
        }
        else if (RecipeSourceText.Length > 0)
        {
            sourceText = RecipeSourceText;
        }
        else
        {
            throw new UserIssue("Provide a recipe text or file path to extract ingredients.");
        }

        var extraction = ParseRecipeIngredients(RecipeTitle, sourceText);
        if (extraction.Items.Count == 0) throw new UserIssue("No ingredient lines found in the recipe.");
        LastRecipeExtraction = extraction;
        WriteAtomic(Path.Combine(EnsureStorageDirectory(), "recipe-ingredients.json"), Encoding.UTF8.GetBytes(Json.Encode(extraction)));

        string illegibleNote = extraction.IllegibleLines.Count == 0
            ? "All lines legible."
            : $"Flagged {extraction.IllegibleLines.Count} illegible line(s) for verification.";
        return $"Extracted {extraction.VerifiedItems.Count} ingredient(s) from {extraction.Title}. {illegibleNote}";
    }

    async Task<string> HandleRequestOrderReview(string? storeName, DesktopDisplay display, CancellationToken token)
    {
        if (LastRecipeExtraction is not { VerifiedItems.Count: > 0 } extraction)
            throw new UserIssue("Extract and verify recipe ingredients before requesting an order.");
        token.ThrowIfCancellationRequested();
        string store = storeName ?? "Local Test Grocery";
        string reviewPath = Path.Combine(EnsureStorageDirectory(), "order-review.txt");
        var lines = new List<string>
        {
            "ORDER REVIEW (STOPPED BEFORE CHECKOUT)",
            $"Store: {store}",
            "Status: stoppedAtReview (no purchase executed)",
            ""
        };
        foreach (var item in extraction.VerifiedItems)
        {
            string quantity = string.Join(" ", new[] { item.Quantity, item.Unit }.Where(part => part != null));
            lines.Add($"- {(quantity.Length == 0 ? "" : quantity + " ")}{item.Name}");
        }
        if (extraction.IllegibleLines.Count > 0)
        {
            lines.Add("");
            lines.Add("Excluded illegible lines (verify before ordering):");
            lines.AddRange(extraction.IllegibleLines.Select(bad => $"! {bad}"));
        }
        WriteAtomic(reviewPath, Encoding.UTF8.GetBytes(string.Join("\n", lines)));

        var review = new OrderReviewState(store, extraction.VerifiedItems, extraction.IllegibleLines,
            OrderReviewStatus.StoppedAtReview, false, reviewPath);
        LastOrderReview = review;
        await host.OpenDocument(reviewPath, LocalProductivityHost.DocumentViewer, display, token);

        return $"Prepared order review for {review.Items.Count} item(s) at {store}. Stopped at review; no checkout or purchase was executed.";
    }

    static readonly HashSet<string> knownUnits = new()
    {
        "cup", "cups", "tbsp", "tablespoon", "tablespoons", "tsp", "teaspoon", "teaspoons",
        "oz", "ounce", "ounces", "lb", "lbs", "pound", "pounds", "g", "gram", "grams",
        "kg", "ml", "l", "liter", "liters", "clove", "cloves", "pinch", "can", "cans",
        "slice", "slices", "stick", "sticks", "bunch", "bunches", "dash"
    };

    public static RecipeExtractionResult ParseRecipeIngredients(string title, string text)
    {
        var rawLines = text.Replace(";", "\n")
            .Split(new[] { '\n', '\r', '\u000B', '\u000C', '\u0085', '\u2028', '\u2029' })
            .Select(line => line.Trim(' ', '\t', '•', '-', '*'))
            .Where(line => line.Length > 0);

        var items = new List<IngredientItem>();
        var illegible = new List<string>();

        foreach (string line in rawLines)
        {
            string lower = line.ToLowerInvariant();
            bool hasIllegibleMarker = lower.Contains("[illegible]") || lower.Contains("illegible") ||
                lower.Contains("???") || line.Contains('\uFFFD') || Regex.IsMatch(line, @"[?~]{2,}");
            if (hasIllegibleMarker)
            {
                illegible.Add(line);
                items.Add(new IngredientItem(null, null, line, line, true, "Needs manual verification against handwritten recipe."));
                continue;
            }

            string[] tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int index = 0;
            var quantityParts = new List<string>();
            while (index < tokens.Length && IsQuantityToken(tokens[index])) quantityParts.Add(tokens[index++]);
            string? quantity = quantityParts.Count == 0 ? null : string.Join(" ", quantityParts);

            string? unit = null;
            if (index < tokens.Length)
            {
                string candidateUnit = tokens[index].Trim('.', ',').ToLowerInvariant();
                if (knownUnits.Contains(candidateUnit))
                {
                    unit = candidateUnit;
                    index++;
                }
            }
            string name = string.Join(" ", tokens[index..]).Trim();
            items.Add(name.Length == 0
                ? new IngredientItem(quantity, unit, line, line, true, "Missing ingredient name.")
                : new IngredientItem(quantity, unit, name, line, false, null));
            if (name.Length == 0) illegible.Add(line);
        }
        return new RecipeExtractionResult(title, items, illegible);
    }

    static bool IsQuantityToken(string token) =>
        token is "¼" or "½" or "¾" or "⅓" or "⅔" or "⅛" or "⅜" or "⅝" or "⅞" ||
        Regex.IsMatch(token, @"^\d+(?:[./]\d+)?\z");

    // Inbox triage and link navigation

    string HandleTriageInbox()
    {
        static int Score(InboxMessage message) =>
            message.PriorityScore + (message.IsFlagged ? 20 : 0) + (message.IsUnread ? 10 : 0);
        var ranked = InboxMessages.OrderByDescending(Score).ThenBy(message => message.Id, StringComparer.Ordinal).ToArray();
        var top = ranked.Take(2).ToArray();
        var omitted = ranked.Skip(2).ToArray();
        var blocks = top.Select(message => $"{message.SenderName} — {message.Subject}: {message.Snippet}").ToArray();
        LastTriage = new InboxTriageResult(top, omitted, blocks);

        string omittedSummary = omitted.Length == 0
            ? "Omitted: none."
            : $"Omitted ({omitted.Length}): " + string.Join(", ", omitted.Select(message => $"{message.SenderName} ({message.Subject})")) + ".";
        return $"Priorities: {string.Join(" | ", blocks)}. {omittedSummary}";
    }

    string HandleOpenInboxEmail(string query)
    {
        string lower = query.ToLowerInvariant().Trim();
        var message = InboxMessages.FirstOrDefault(candidate =>
            candidate.SenderName.ToLowerInvariant().Contains(lower) || candidate.Subject.ToLowerInvariant().Contains(lower))
            ?? throw new UserIssue($"No email found matching “{query}”.");
        HighlightedMessageID = message.Id;
        ActiveReaderMessageID = message.Id;
        string linkNote = message.Links.Count == 0 ? "No links in message." : $"Link: {message.Links[0]}.";
        return $"Opened {message.SenderName}’s email “{message.Subject}”. {linkNote}";
    }

    async Task<string> HandleOpenEmailLink(DesktopDisplay display, CancellationToken token)
    {
        var message = ActiveReaderMessageID == null ? null : InboxMessages.FirstOrDefault(candidate => candidate.Id == ActiveReaderMessageID);
        if (message == null) throw new UserIssue("Open an email before following a link.");
        if (message.Links.Count == 0 || !Uri.TryCreate(message.Links[0], UriKind.Absolute, out var url))
            throw new UserIssue($"The active email “{message.Subject}” has no valid link.");
        token.ThrowIfCancellationRequested();
        string destination = await host.OpenLink(url, display, token);
        LastOpenedLink = destination;
        return $"Opened link from {message.SenderName}’s email: {destination}";
    }

    // Browser tab reuse, analytics transfer and social draft

    int Activate(Func<BrowserTab, bool> matches)
    {
        int index = BrowserTabs.ToList().FindIndex(tab => matches(tab));
        if (index >= 0) BrowserTabs = BrowserTabs.Select((tab, i) => tab with { IsActive = i == index }).ToArray();
        return index;
    }

    string HandleReuseBrowserTab(string query)
    {
        string lower = query.ToLowerInvariant().Trim();
        int index = Activate(tab => tab.Title.ToLowerInvariant().Contains(lower) || tab.Url.ToLowerInvariant().Contains(lower));
        if (index < 0) throw new UserIssue($"No open browser tab matched “{query}”.");
        var match = BrowserTabs[index];
        return $"Reused existing tab “{match.Title}” ({match.Url}).";
    }

    async Task<string> HandleExportAnalyticsCSV(string? rangeStart, string? rangeEnd, string? targetDocument,
        DesktopDisplay display, CancellationToken token)
    {
        if (AnalyticsRows.Count == 0) throw new UserIssue("No analytics rows loaded to export.");

        // Reuse the analytics tab that is already open.
        int analyticsTab = Activate(tab => tab.Title.ToLowerInvariant().Contains("analytics") || tab.Url.ToLowerInvariant().Contains("analytics"));
        bool reusedTab = analyticsTab >= 0;
        string sourceTabID = reusedTab ? BrowserTabs[analyticsTab].Id : "local-analytics";

        // Reuse the target document tab that is already open.
        string docTitle = targetDocument ?? "Untitled Document";
        bool reusedDoc = BrowserTabs.Any(tab => string.Equals(tab.Title, docTitle, StringComparison.OrdinalIgnoreCase));

        // An explicit range, or the 14 days that end on the latest row.
        var sortedDates = AnalyticsRows.Select(row => row.Date).OrderBy(date => date, StringComparer.Ordinal).ToArray();
        string effectiveEnd = rangeEnd ?? sortedDates.LastOrDefault() ?? "2026-12-14";
        string effectiveStart = rangeStart ?? SubtractDays(13, effectiveEnd) ?? sortedDates.FirstOrDefault() ?? effectiveEnd;

        var inRange = AnalyticsRows.Where(row =>
            string.CompareOrdinal(row.Date, effectiveStart) >= 0 && string.CompareOrdinal(row.Date, effectiveEnd) <= 0).ToArray();
        int excludedCount = AnalyticsRows.Count - inRange.Length;
        if (inRange.Length == 0) throw new UserIssue($"No analytics rows found in range {effectiveStart} to {effectiveEnd}.");

        var sortedRows = inRange.OrderByDescending(row => row.Impressions)
            .ThenByDescending(row => row.Date, StringComparer.Ordinal)
            .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();

        string? provenanceWarning = null;
        if (excludedCount > 0 || ExistingReportRangeDescription != null)
        {
            string wider = ExistingReportRangeDescription ?? "wider dataset";
            provenanceWarning = $"Excluded {excludedCount} row(s) outside {effectiveStart}–{effectiveEnd} from {wider}.";
        }

        token.ThrowIfCancellationRequested();
        string directory = EnsureStorageDirectory();
        string csvPath = Path.Combine(directory, FileName($"analytics-{effectiveStart}-to-{effectiveEnd}.csv"));
        WriteAtomic(csvPath, Encoding.UTF8.GetBytes(RenderCSV(sortedRows)));

        string docPath = Path.Combine(directory, FileName(docTitle) + ".rtf");
        WriteAtomic(docPath, RenderStatsDocumentRTF(docTitle, effectiveStart, effectiveEnd, sortedRows, provenanceWarning));

        await host.OpenDocument(docPath, LocalProductivityHost.DocumentViewer, display, token);

        LastAnalyticsTransfer = new AnalyticsTransferResult(sourceTabID, reusedTab, docTitle, reusedDoc, effectiveStart,
            effectiveEnd, sortedRows, excludedCount, provenanceWarning, csvPath, docPath);

        string provenanceNote = provenanceWarning == null ? "" : " " + provenanceWarning;
        return $"Exported {sortedRows.Length} row(s) for {effectiveStart}–{effectiveEnd} sorted descending by impressions to {Path.GetFileName(csvPath)} and {docTitle}.{provenanceNote}";
    }

    async Task<string> HandleDraftSocialPost(string platform, string? text, bool enforceDraftOnly,
        DesktopDisplay display, CancellationToken token)
    {
        var state = SocialDraft ?? new SocialDraftState(platform, "", true, false, true, null);
        if (!string.IsNullOrEmpty(text)) state = state with { Text = text };
        else if (state.Text.Length == 0) state = state with { Text = "Draft post ready for review." };
        state = state with { IsComposerOpen = true, IsPosted = false, DraftOnlyLocked = enforceDraftOnly || state.DraftOnlyLocked };

        token.ThrowIfCancellationRequested();
        string path = Path.Combine(EnsureStorageDirectory(), "social-draft.txt");
        WriteAtomic(path, Encoding.UTF8.GetBytes(state.Text));
        SocialDraft = state with { SavedFilePath = path };
        await host.OpenDocument(path, LocalProductivityHost.DocumentViewer, display, token);

        return $"Drafted {state.Platform} post locally. Composer remains open and unposted for review.";
    }

    // Persistence

    /// Where drafts and exports go: a visible folder in the person's home, as ~/DoomsMagic is on the Mac.
    /// Tests point it elsewhere.
    public static string DefaultFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DoomsMagic", "Productivity");
    /// Where earlier Windows builds kept them, still read when recovering a draft.
    static string LegacyFolder => Path.Combine(AppPaths.Data, "Productivity");

    string EnsureStorageDirectory()
    {
        string directory = storageOverride ?? DefaultFolder;
        Directory.CreateDirectory(directory);
        return directory;
    }

    static void WriteAtomic(string path, byte[] data)
    {
        string scratch = path + ".tmp";
        File.WriteAllBytes(scratch, data);
        File.Move(scratch, path, true);
    }

    static string FileName(string name) =>
        new string(name.Select(c => c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c) ? '-' : c).ToArray());

    /// Writes the draft as data, as rich text and as an unsent message file a mail app can open.
    (string JsonPath, string RtfPath, string EmlPath) PersistDraft(ref EmailDraft draft)
    {
        string directory = Path.Combine(EnsureStorageDirectory(), "Drafts");
        Directory.CreateDirectory(directory);
        string rtfPath = Path.Combine(directory, $"draft-{FileName(draft.Id)}.rtf");
        string jsonPath = Path.ChangeExtension(rtfPath, ".json");
        string emlPath = Path.ChangeExtension(rtfPath, ".eml");
        draft = draft with { SavedFilePath = rtfPath };
        WriteAtomic(rtfPath, draft.RenderedRTF());
        WriteAtomic(emlPath, draft.RenderedEML());
        WriteAtomic(jsonPath, Encoding.UTF8.GetBytes(Json.Encode(draft)));
        return (jsonPath, rtfPath, emlPath);
    }

    EmailDraft? LoadLatestPersistedDraft()
    {
        var directories = new List<string> { Path.Combine(EnsureStorageDirectory(), "Drafts") };
        if (storageOverride == null) directories.Add(Path.Combine(LegacyFolder, "Drafts"));
        string? latest = directories.Where(Directory.Exists).SelectMany(directory => Directory.EnumerateFiles(directory, "*.json"))
            .Where(file => !Path.GetFileName(file).StartsWith('.'))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        return latest == null ? null : Json.Decode<EmailDraft>(File.ReadAllText(latest, Encoding.UTF8));
    }

    (string JsonPath, string IcsPath) PersistCalendar(CalendarEventItem? movedEvent)
    {
        string directory = Path.Combine(EnsureStorageDirectory(), "Calendar");
        Directory.CreateDirectory(directory);
        string jsonPath = Path.Combine(directory, "week-calendar.json");
        WriteAtomic(jsonPath, Encoding.UTF8.GetBytes(Json.Encode(CalendarEvents)));

        string icsPath = Path.Combine(directory, "calendar-export.ics");
        var targetEvents = movedEvent != null ? new[] { movedEvent } : CalendarEvents;
        WriteAtomic(icsPath, Encoding.UTF8.GetBytes(RenderICS(targetEvents, now())));
        return (jsonPath, icsPath);
    }

    /// The events as an iCalendar file, placed in the week that contains the given moment.
    /// Times are local to whoever opens the file, and no attendee is listed, so importing it invites nobody.
    public static string RenderICS(IEnumerable<CalendarEventItem> events, DateTimeOffset moment)
    {
        static string Escaped(string text) =>
            text.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r\n", "\\n").Replace("\n", "\\n");
        static IEnumerable<string> Folded(string line)
        {
            // Content lines are limited to 75 octets. Continuations start with a space.
            var part = new StringBuilder();
            int octets = 0;
            foreach (var rune in line.EnumerateRunes())
            {
                if (octets + rune.Utf8SequenceLength > 75)
                {
                    yield return part.ToString();
                    part.Clear().Append(' ');
                    octets = 1;
                }
                part.Append(rune.ToString());
                octets += rune.Utf8SequenceLength;
            }
            yield return part.ToString();
        }

        var monday = moment.Date.AddDays(-(((int)moment.DayOfWeek + 6) % 7));
        var ics = new List<string>
        {
            "BEGIN:VCALENDAR",
            "VERSION:2.0",
            "PRODID:-//DoomsMagic//ProductivityTools//EN"
        };
        foreach (var item in events)
        {
            var start = monday.AddDays(item.Day.RawValue - 1).AddMinutes(item.StartMinute);
            ics.Add("BEGIN:VEVENT");
            ics.Add($"UID:{Escaped(item.Id)}@doomsmagic.local");
            ics.Add($"DTSTAMP:{moment.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}");
            ics.Add($"DTSTART:{start.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)}");
            ics.Add($"DTEND:{start.AddMinutes(item.DurationMinutes).ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)}");
            ics.Add($"SUMMARY:{Escaped(item.Title)}");
            ics.Add($"DESCRIPTION:{Escaped($"{item.Day.Name} {item.TimeRangeText} ({item.DurationMinutes}m) - local draft, notifications not sent")}");
            ics.Add("END:VEVENT");
        }
        ics.Add("END:VCALENDAR");
        return string.Join("\r\n", ics.SelectMany(Folded)) + "\r\n";
    }

    public void ReloadPersistedCalendar()
    {
        string jsonPath = Path.Combine(EnsureStorageDirectory(), "Calendar", "week-calendar.json");
        if (!File.Exists(jsonPath)) return;
        CalendarEvents = Json.Decode<CalendarEventItem[]>(File.ReadAllText(jsonPath, Encoding.UTF8)) ?? Array.Empty<CalendarEventItem>();
    }

    public static string RenderCSV(IEnumerable<AnalyticsRow> rows)
    {
        static string Escape(string value)
        {
            // A leading formula character would run in a spreadsheet, so it is quoted as text.
            string field = value.Length > 0 && "=+-@".Contains(value[0]) ? "'" + value : value;
            return field.Contains(',') || field.Contains('"') || field.Contains('\n')
                ? "\"" + field.Replace("\"", "\"\"") + "\"" : field;
        }
        var lines = new List<string> { "date,title,impressions,link" };
        lines.AddRange(rows.Select(row => string.Join(",",
            Escape(row.Date), Escape(row.Title), row.Impressions.ToString(CultureInfo.InvariantCulture), Escape(row.Link))));
        return string.Join("\n", lines) + "\n";
    }

    static byte[] RenderStatsDocumentRTF(string title, string rangeStart, string rangeEnd,
        IReadOnlyList<AnalyticsRow> rows, string? provenanceWarning)
    {
        var blocks = new List<ProductivityRTF.Block>
        {
            new($"{title}\nStats ({rangeStart} to {rangeEnd})\n\n", "Segoe UI", 18, Bold: true)
        };
        if (provenanceWarning != null) blocks.Add(new($"Provenance: {provenanceWarning}\n\n", "Segoe UI", 12));
        blocks.Add(new("Date | Impressions | Post | Link\n", "Segoe UI", 13, Bold: true));
        blocks.AddRange(rows.Select(row => new ProductivityRTF.Block(
            string.Create(CultureInfo.InvariantCulture, $"{row.Date} | {row.Impressions} | {row.Title} | {row.Link}\n"), "Segoe UI", 13)));
        return ProductivityRTF.Render(blocks);
    }

    static string? SubtractDays(int days, string iso) =>
        DateOnly.TryParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.AddDays(-days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
}
