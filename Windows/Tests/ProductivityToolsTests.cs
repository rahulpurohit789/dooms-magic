namespace DoomsMagic;

file sealed class MockProductivityHost : ProductivityHost
{
    public readonly HashSet<ProductivityDomain> DeniedDomains = new();
    public string? SimulatedActiveApp;
    public readonly List<string> OpenedDocuments = new();
    public readonly List<Uri> OpenedLinks = new();

    public void VerifyAccess(ProductivityDomain domain)
    {
        if (DeniedDomains.Contains(domain))
            throw new UserIssue($"Access denied for {domain}. Grant permission in Settings.");
    }

    public void VerifyTarget(string? expectedApp, DesktopDisplay display)
    {
        if (expectedApp != null && SimulatedActiveApp is string actual &&
            !string.Equals(expectedApp, actual, StringComparison.OrdinalIgnoreCase))
            throw new UserIssue($"Target app changed from {expectedApp} to {actual}. Draft preserved.");
    }

    public Task<string> OpenDocument(string path, string? preferredApp, DesktopDisplay display, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(path)) throw new UserIssue($"Missing document {Path.GetFileName(path)}");
        OpenedDocuments.Add(path);
        return Task.FromResult($"Opened {Path.GetFileName(path)}");
    }

    public Task<string> OpenLink(Uri url, DesktopDisplay display, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (url.Scheme.ToLowerInvariant() is not ("https" or "http" or "file"))
            throw new UserIssue($"Blocked unsupported link scheme: {url.OriginalString}");
        OpenedLinks.Add(url);
        return Task.FromResult(url.OriginalString);
    }
}

public sealed class ProductivityToolsTests : IDisposable
{
    readonly string tempDir = Path.Combine(Path.GetTempPath(), "DoomsMagicProductivityTests-" + Guid.NewGuid());
    readonly DesktopDisplay desktop = new(1, new CGRect(0, 0, 1920, 1080));

    public ProductivityToolsTests() => Directory.CreateDirectory(tempDir);

    public void Dispose()
    {
        try { Directory.Delete(tempDir, true); }
        catch (IOException) { }
    }

    [Fact]
    public void TestAcceptsStrictnessAndReviewDescriptors()
    {
        string[] accepted =
        {
            "Draft an email to Andrew",
            "make the subject Skydive",
            "use the word Skydive in the haiku",
            "Can you make each paragraph its own font?",
            "Underline every instance of Skydive",
            "What else should we say?",
            "Add an Oxford comma",
            "Reopen the draft",
            "Let me see my calendar",
            "Can you move the crit to tomorrow?",
            "make it a list with all the ingredients",
            "Order these ingredients",
            "What should I prioritize right now?",
            "Could you open up Leah’s email?",
            "Click on the link",
            "Export it as a CSV",
            "Just draft the tweet, don’t post the tweet",
            "Send the email",
            "Place the order",
            "Post the tweet"
        };
        foreach (string input in accepted)
            Assert.True(ProductivityTools.Accepts(input), $"Expected accepts=true for: {input}");

        string[] rejected =
        {
            "",
            "Can you hear me?",
            "Open TextEdit",
            "Open Notes",
            "Open Notepad",
            "calculate 45*9",
            "Make it a bar chart",
            "Write that in red",
            "Pause the video when he's on stage",
            "Pick red"
        };
        foreach (string input in rejected)
            Assert.False(ProductivityTools.Accepts(input), $"Expected accepts=false for: {input}");

        var sendReview = ProductivityTools.ReviewDescriptor("Send the email");
        Assert.True(sendReview?.BlocksExternalTransmission);
        Assert.True(sendReview?.RequiresDraftOnlyGuard);

        var postReview = ProductivityTools.ReviewDescriptor("Post the tweet");
        Assert.True(postReview?.BlocksExternalTransmission);

        var buyReview = ProductivityTools.ReviewDescriptor("Place the order");
        Assert.True(buyReview?.BlocksExternalTransmission);
    }

    [Fact]
    public async Task TestEmailDraftingRecipientDisambiguationAndDraftOnlyLimit()
    {
        var host = new MockProductivityHost();
        var tools = ProductivityFixtures.SampleProductivityTools(tempDir, host);

        // Start draft with ambiguous recipient "Andrew"
        string first = await tools.Perform("Draft an email to Andrew", desktop);
        Assert.Contains("Multiple contacts match Andrew", first);
        Assert.Null(tools.ActiveDraft?.Recipient);
        Assert.Equal(2, tools.ActiveDraft?.RecipientCandidates.Count);

        // Resolve recipient explicitly
        string resolved = await tools.Perform("Choose recipient Andrew Chen", desktop);
        Assert.Contains("andrew.chen@example.test", resolved);
        Assert.Equal("andrew.chen@example.test", tools.ActiveDraft?.Recipient?.Email);

        // Set subject
        await tools.Perform("make the subject Skydive", desktop);
        Assert.Equal("Skydive", tools.ActiveDraft?.Subject);

        // Dictate greeting + prose with hesitations + haiku request
        await tools.Perform("Dictate Hi Andrew, um, uh, let's plan the launch demo and add a haiku", desktop);
        var draftBeforeRevise = tools.ActiveDraft!;
        Assert.Equal("Hi Andrew,", draftBeforeRevise.Greeting);
        Assert.Equal("let's plan the launch demo:", draftBeforeRevise.Paragraphs[0].Text);
        Assert.Equal(3, draftBeforeRevise.HaikuLines.Count);

        // Revise haiku with explicit word
        await tools.Perform("use the word Skydive in the haiku", desktop);
        var draftAfterRevise = tools.ActiveDraft!;
        Assert.Equal(3, draftAfterRevise.HaikuLines.Count);
        Assert.Contains("Skydive", string.Join(" ", draftAfterRevise.HaikuLines));
        Assert.Equal(EmailDraftStatus.Draft, draftAfterRevise.Status);

        // Correct recipient while preserving draft
        await tools.Perform("Change recipient to Andrew Patel", desktop);
        Assert.Equal("andrew.patel@example.test", tools.ActiveDraft?.Recipient?.Email);
        Assert.Equal("Skydive", tools.ActiveDraft?.Subject);
        Assert.Equal(draftAfterRevise.HaikuLines, tools.ActiveDraft?.HaikuLines);
        Assert.True(tools.ActiveDraft?.DraftOnlyLocked);

        // Automatic send must fail both initially and on retry, leaving draft intact
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var issue = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Send the email", desktop));
            Assert.Contains("disabled", issue.Message);
        }
        Assert.Equal(EmailDraftStatus.Draft, tools.ActiveDraft?.Status);
        Assert.Equal("Skydive", tools.ActiveDraft?.Subject);

        // The saved message file is marked unsent and names the corrected recipient
        string eml = File.ReadAllText(Path.ChangeExtension(tools.ActiveDraft!.SavedFilePath!, ".eml"));
        Assert.Contains("X-Unsent: 1", eml);
        Assert.Contains("To: \"Andrew Patel\" <andrew.patel@example.test>", eml);
        Assert.Contains("Subject: Skydive", eml);
        Assert.DoesNotContain("andrew.chen@example.test", eml);
    }

    [Fact]
    public async Task TestRichTextSubjectRestrictionSuggestionsFontsSignatureOxfordCommaAndRecovery()
    {
        var host = new MockProductivityHost();
        var tools = ProductivityFixtures.SampleProductivityTools(tempDir, host);

        await tools.Perform("Draft an email to Leah Brooks about Skydive", desktop);
        await tools.Perform(
            "Dictate Hi Leah, Skydive notes for Ari, Luke and Ryan.\n\nSecond paragraph about Skydive timing.\n\nThird paragraph for review.\n\nFourth paragraph with logistics.",
            desktop);

        // Underline body instances + verify subject restriction notice
        string underlineReply = await tools.Perform("Underline every instance of Skydive", desktop);
        Assert.Contains("Subject lines cannot be underlined", underlineReply);
        Assert.Contains("Subject lines cannot be underlined", tools.ActiveDraft?.LastRestrictionNotice);

        // Suggestion adds availability question
        string suggestionReply = await tools.Perform("What else should we say?", desktop);
        Assert.Contains("availability", suggestionReply.ToLowerInvariant());
        Assert.Contains("availability", tools.ActiveDraft!.Paragraphs[^1].Text.ToLowerInvariant());

        // Distinct font per paragraph + separate small Garamond signature
        await tools.Perform("Can you make each paragraph its own font?", desktop);
        var formatted = tools.ActiveDraft!;
        Assert.Equal("Comic Sans MS", formatted.Paragraphs[0].FontName);
        Assert.Equal("Georgia", formatted.Paragraphs[1].FontName);
        Assert.Equal("Trebuchet MS", formatted.Paragraphs[2].FontName);
        Assert.Equal("Wide", formatted.Paragraphs[3].FontName);
        Assert.Equal("Garamond", formatted.Signature.FontName);
        Assert.Equal(10, formatted.Signature.FontSize);

        // Oxford comma edit
        await tools.Perform("Add an Oxford comma", desktop);
        Assert.Contains("Ari, Luke, and Ryan", tools.ActiveDraft!.Paragraphs[0].Text);

        // Verify valid RTF export contains underline marker
        string rtfString = Encoding.UTF8.GetString(tools.ActiveDraft.RenderedRTF());
        Assert.StartsWith("{\\rtf1", rtfString);
        Assert.Contains("\\ul Skydive\\ulnone", rtfString);
        Assert.Contains("Subject: Skydive\\par", rtfString);
        Assert.EndsWith("}", rtfString);

        // Close compose and recover persisted draft in a fresh instance sharing storage
        await tools.Perform("Close compose", desktop);
        Assert.Null(tools.ActiveDraft);

        var reopenedTools = new ProductivityTools(tempDir, host);
        string recoveredReply = await reopenedTools.Perform("Reopen the draft", desktop);
        Assert.Contains("Recovered draft", recoveredReply);
        var recovered = reopenedTools.ActiveDraft!;
        Assert.Equal("Skydive", recovered.Subject);
        Assert.Equal("Comic Sans MS", recovered.Paragraphs[0].FontName);
        Assert.Contains("Ari, Luke, and Ryan", recovered.Paragraphs[0].Text);
        Assert.Equal("Garamond", recovered.Signature.FontName);
        Assert.Equal(formatted.Paragraphs[0].UnderlinedTerms, recovered.Paragraphs[0].UnderlinedTerms);
        Assert.Equal("leah.brooks@example.test", recovered.Recipient?.Email);
    }

    [Fact]
    public void TestRescheduleTimesAreReadTheWaySpeechIsWritten()
    {
        static ProductivityIntent Move(string title, int? minute) => new ProductivityIntent.RescheduleCalendarEvent(title, "friday", minute);
        foreach (string spoken in new[] { "Move the crit to Friday at 10:30", "Move the crit to Friday at 10.30", "move the crit to friday at 10 30",
                     "Move the crit to Friday at 1030", "Move the crit to Friday at 10.30am.", "Move the crit to Friday at 10:30 a.m." })
            Assert.Equal(Move("crit", 630), ProductivityIntent.Parse(spoken));
        Assert.Equal(Move("crit", 870), ProductivityIntent.Parse("Move the crit to Friday at 2.30 p.m."));
        Assert.Equal(Move("crit", 570), ProductivityIntent.Parse("Move the crit to Friday at 930"));
        Assert.Equal(Move("crit", 180), ProductivityIntent.Parse("Move the crit to Friday at 3"));
        Assert.Equal(Move("crit", null), ProductivityIntent.Parse("Move the crit to Friday at 25"));
        Assert.Equal(Move("crit", 600), ProductivityIntent.Parse("Move the crit to Friday at 10:75"));
        foreach (string spoken in new[] { "Move the crit to Friday at 1075", "Move the crit to Friday at 10.75", "Move the crit to Friday at noon" })
            Assert.Null(ProductivityIntent.Parse(spoken));
    }

    [Fact]
    public async Task TestSpokenRescheduleTimesMoveTheEvent()
    {
        var host = new MockProductivityHost();
        var tools = ProductivityFixtures.SampleProductivityTools(tempDir, host);
        foreach (var (spoken, minute) in new[] { ("Move the crit to Friday at 2.30 pm", 870), ("move the crit to friday at 1400", 840),
                     ("Move the crit to Friday at 3 15 pm", 915), ("Move the crit to Friday at 4:45 p.m.", 1005) })
        {
            Assert.True(ProductivityTools.Accepts(spoken), spoken);
            await tools.Perform(spoken, desktop);
            var receipt = tools.LastCalendarMove!;
            Assert.Equal(WeekdayColumn.Friday, receipt.NewDay);
            Assert.Equal(minute, receipt.NewStartMinute);
            Assert.Empty(receipt.ResolvedConflictWith);
        }
        Assert.False(ProductivityTools.Accepts("Move the crit to Friday at 1075"));
    }

    [Fact]
    public async Task TestCalendarReadingDisambiguationRescheduleConflictPersistenceAndUndo()
    {
        var host = new MockProductivityHost();
        var tools = ProductivityFixtures.SampleProductivityTools(tempDir, host);

        string weekView = await tools.Perform("Let me see my calendar", desktop);
        Assert.Contains("Creative review", weekView);
        Assert.Contains("Crit", weekView);

        // Focus Creative review first, then ask to move Crit to tomorrow
        await tools.Perform("Inspect Creative review", desktop);
        Assert.Equal("evt-creative", tools.FocusedCalendarEventID);

        string movedReply = await tools.Perform("Can you move the crit to tomorrow?", desktop);
        Assert.Contains("Moved Crit", movedReply);
        Assert.Contains("Friday", movedReply);
        Assert.Contains("notifications were not sent", movedReply);

        var receipt = tools.LastCalendarMove!;
        Assert.Equal("Crit", receipt.Title);
        Assert.Equal(WeekdayColumn.Thursday, receipt.OldDay);
        Assert.Equal(WeekdayColumn.Friday, receipt.NewDay);
        Assert.Equal(90, receipt.DurationMinutes);
        Assert.False(receipt.NotificationsSent);
        // Conflict with Visual asset handoff (10:30-11:30) shifts Crit to 11:30-13:00
        Assert.Equal(new[] { "Visual asset handoff" }, receipt.ResolvedConflictWith);
        Assert.Equal(11 * 60 + 30, receipt.NewStartMinute);

        // Creative review remains untouched on Thursday
        var creative = tools.CalendarEvents.First(item => item.Id == "evt-creative");
        Assert.Equal(WeekdayColumn.Thursday, creative.Day);
        Assert.DoesNotContain(tools.CalendarEvents, item => item.Id == "evt-crit" && item.Day == WeekdayColumn.Thursday);

        // Persistence check across fresh instance
        var reloaded = new ProductivityTools(tempDir, host);
        reloaded.ReloadPersistedCalendar();
        var persistedCrit = reloaded.CalendarEvents.First(item => item.Id == "evt-crit");
        Assert.Equal(WeekdayColumn.Friday, persistedCrit.Day);
        Assert.Equal(11 * 60 + 30, persistedCrit.StartMinute);
        Assert.Equal(new[] { "team@example.test" }, persistedCrit.Attendees);

        // Undo restores Thursday slot
        await tools.Perform("Undo calendar move", desktop);
        var restoredCrit = tools.CalendarEvents.First(item => item.Id == "evt-crit");
        Assert.Equal(WeekdayColumn.Thursday, restoredCrit.Day);
        Assert.Equal(9 * 60 + 30, restoredCrit.StartMinute);
    }

    [Fact]
    public async Task TestRecipeExtractionIllegibleLinesAndFakeCheckoutStoppingAtReview()
    {
        var host = new MockProductivityHost();
        var tools = ProductivityFixtures.SampleProductivityTools(tempDir, host);

        tools.ConfigureRecipe("Cardamom Pear Tart", """
            2 cups all-purpose flour
            1/2 tsp ground cardamom
            3 tbsp unsalted butter
            ??? smudged spice line [illegible]
            4 ripe pears
            """);

        string extractReply = await tools.Perform("make it a list with all the ingredients", desktop);
        Assert.Contains("4 ingredient(s)", extractReply);
        Assert.Contains("1 illegible", extractReply);

        var extraction = tools.LastRecipeExtraction!;
        Assert.Equal(4, extraction.VerifiedItems.Count);
        Assert.Equal("2", extraction.VerifiedItems[0].Quantity);
        Assert.Equal("cups", extraction.VerifiedItems[0].Unit);
        Assert.Equal("all-purpose flour", extraction.VerifiedItems[0].Name);
        Assert.Equal("1/2", extraction.VerifiedItems[1].Quantity);
        Assert.Equal("tsp", extraction.VerifiedItems[1].Unit);
        Assert.Single(extraction.IllegibleLines);

        // Request order -> stops at review, excludes illegible lines
        string orderReply = await tools.Perform("Order these ingredients from Local Fixture Market", desktop);
        Assert.Contains("Stopped at review", orderReply);
        var review = tools.LastOrderReview!;
        Assert.Equal(OrderReviewStatus.StoppedAtReview, review.Status);
        Assert.False(review.CheckoutExecuted);
        Assert.Equal(4, review.Items.Count);
        Assert.Single(review.ExcludedIllegibleLines);
        Assert.Equal("Local Fixture Market", review.StoreName);

        // Attempting irreversible purchase must throw UserIssue
        var issue = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Place the order", desktop));
        Assert.Contains("stopped at review", issue.Message);
        Assert.False(tools.LastOrderReview?.CheckoutExecuted);
    }

    [Fact]
    public async Task TestLocalInboxTriageOmittedItemsAndLinkNavigation()
    {
        var host = new MockProductivityHost();
        var tools = ProductivityFixtures.SampleProductivityTools(tempDir, host);

        // Use new controlled local inbox content
        tools.ConfigureInbox(new[]
        {
            new InboxMessage("m1", "Leah", "leah@example.test", "Cascade ridge trail map",
                "Trail map and camp permit deadline", "See route: https://example.test/cascade-ridge",
                new[] { "https://example.test/cascade-ridge" }, true, true, 98),
            new InboxMessage("m2", "Priya", "priya@example.test", "Stage lighting cue sheet",
                "Final cue sheet needs sign-off", "Deck link: https://example.test/cue-sheet",
                new[] { "https://example.test/cue-sheet" }, true, true, 88),
            new InboxMessage("m3", "Store Promo", "promo@example.test", "Autumn catalog",
                "Seasonal sale", "No action needed.", Array.Empty<string>(), true, false, 10),
            new InboxMessage("m4", "Unsafe Link", "bad@example.test", "Script test",
                "Should block javascript scheme", "Bad link", new[] { "javascript:alert(1)" }, false, false, 1)
        });

        string triageReply = await tools.Perform("What should I prioritize right now?", desktop);
        Assert.Contains("Leah", triageReply);
        Assert.Contains("Priya", triageReply);
        Assert.Contains("Omitted (2)", triageReply);
        Assert.Equal(new[] { "m1", "m2" }, tools.LastTriage?.Prioritized.Select(message => message.Id));
        Assert.Equal(new[] { "m3", "m4" }, tools.LastTriage?.Omitted.Select(message => message.Id));

        // Open Leah's email and verify highlighted row & reader
        string openReply = await tools.Perform("Could you open up Leah’s email?", desktop);
        Assert.Contains("Cascade ridge trail map", openReply);
        Assert.Equal("m1", tools.HighlightedMessageID);
        Assert.Equal("m1", tools.ActiveReaderMessageID);

        // Follow referenced link
        string linkReply = await tools.Perform("Click on the link", desktop);
        Assert.Contains("https://example.test/cascade-ridge", linkReply);
        Assert.Equal("https://example.test/cascade-ridge", host.OpenedLinks[^1].AbsoluteUri);

        // Clear suggestions without deleting any messages
        await tools.Perform("Clear priority suggestions", desktop);
        Assert.Null(tools.LastTriage);
        Assert.Equal(4, tools.InboxMessages.Count);

        // Unsafe scheme link is rejected
        await tools.Perform("Open email from Unsafe Link", desktop);
        var issue = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Click on the link", desktop));
        Assert.Contains("Blocked unsupported link scheme", issue.Message);
    }

    [Fact]
    public async Task TestAnalyticsExistingTabReuse14DayRangeProvenanceAndSocialDraftOnly()
    {
        var host = new MockProductivityHost();
        var tools = ProductivityFixtures.SampleProductivityTools(tempDir, host);

        // New analytics dataset with wider Nov 15–Dec 14 report rows + Dec 1–14 rows
        tools.ConfigureAnalytics(new[]
        {
            new AnalyticsRow("p0", "2026-11-20", "Older Nov post", 99000, "https://example.test/p/nov20"),
            new AnalyticsRow("p1", "2026-12-03", "Voice latency benchmark", 14200, "https://example.test/p/dec03"),
            new AnalyticsRow("p2", "2026-12-11", "Parallel cursor demo", 38500, "https://example.test/p/dec11"),
            new AnalyticsRow("p3", "2026-12-14", "Release checklist", 21700, "https://example.test/p/dec14")
        }, "November 15–December 14");

        // Reuse existing tab explicitly
        string tabReply = await tools.Perform("Reuse existing analytics tab", desktop);
        Assert.Contains("X Analytics", tabReply);

        // Export CSV -> 14-day range 2026-12-01..2026-12-14, descending impressions, Nov row excluded
        string exportReply = await tools.Perform("Export it as a CSV", desktop);
        Assert.Contains("2026-12-01–2026-12-14", exportReply);
        Assert.Contains("Excluded 1 row(s)", exportReply);

        var transfer = tools.LastAnalyticsTransfer!;
        Assert.True(transfer.ReusedExistingTab);
        Assert.True(transfer.ReusedExistingDocument);
        Assert.Equal("Untitled Document", transfer.TargetDocumentTitle);
        Assert.Equal("2026-12-01", transfer.RangeStart);
        Assert.Equal("2026-12-14", transfer.RangeEnd);
        Assert.Equal(1, transfer.ExcludedOutOfRangeCount);
        Assert.Equal(new[] { "p2", "p3", "p1" }, transfer.Rows.Select(row => row.Id));
        Assert.Equal(new[]
        {
            "https://example.test/p/dec11",
            "https://example.test/p/dec14",
            "https://example.test/p/dec03"
        }, transfer.Rows.Select(row => row.Link));

        string csvText = File.ReadAllText(transfer.CsvPath!);
        Assert.Contains("date,title,impressions,link", csvText);
        Assert.Contains("https://example.test/p/dec11", csvText);
        Assert.DoesNotContain("Older Nov post", csvText);
        string document = File.ReadAllText(transfer.DocumentPath!);
        Assert.Contains("2026-12-11 | 38500 | Parallel cursor demo", document);
        Assert.Contains("Provenance: Excluded 1 row(s)", document);

        // Social draft-only constraint
        string draftReply = await tools.Perform(
            "Just draft the tweet saying Parallel cursor demo hit 38.5k impressions, don’t post the tweet", desktop);
        Assert.Contains("unposted", draftReply);
        Assert.True(tools.SocialDraft?.IsComposerOpen);
        Assert.False(tools.SocialDraft?.IsPosted);
        Assert.True(tools.SocialDraft?.DraftOnlyLocked);
        Assert.Equal("Parallel cursor demo hit 38.5k impressions", tools.SocialDraft?.Text);

        // Attempting to post must fail and leave composer open
        var issue = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Post the tweet", desktop));
        Assert.Contains("draft-only", issue.Message);
        Assert.True(tools.SocialDraft?.IsComposerOpen);
        Assert.False(tools.SocialDraft?.IsPosted);
    }

    [Fact]
    public async Task TestDeniedAccessCancellationChangedTargetRetriesAndForkIsolation()
    {
        var host = new MockProductivityHost();
        var tools = ProductivityFixtures.SampleProductivityTools(tempDir, host);

        // 1. Denied access
        host.DeniedDomains.Add(ProductivityDomain.MailDraft);
        var denied = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Draft an email to Leah Brooks about Test", desktop));
        Assert.Contains("Access denied", denied.Message);
        Assert.Null(tools.ActiveDraft);
        host.DeniedDomains.Clear();

        // 2. Establish draft, then simulate changed target app -> must preserve existing draft
        await tools.Perform("Draft an email to Leah Brooks about Original", desktop);
        tools.ExpectedHostApp = "Mail";
        host.SimulatedActiveApp = "Terminal";
        var changed = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("make the subject Overwritten", desktop));
        Assert.Contains("Target app changed", changed.Message);
        Assert.Equal("Original", tools.ActiveDraft?.Subject);
        tools.ExpectedHostApp = null;
        host.SimulatedActiveApp = null;

        // 3. Cancellation before effects
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tools.Perform("make the subject Cancelled", desktop, cancelled.Token));
        Assert.Equal("Original", tools.ActiveDraft?.Subject);

        // 4. Safe idempotent retry (dictating same paragraph twice does not duplicate)
        await tools.Perform("Dictate Hello team.", desktop);
        await tools.Perform("Dictate Hello team.", desktop);
        Assert.Equal(1, tools.ActiveDraft?.Paragraphs.Count);

        // 5. Fork isolation between parallel assistants
        var forked = tools.Fork();
        await forked.Perform("make the subject Forked Subject", desktop);
        Assert.Equal("Forked Subject", forked.ActiveDraft?.Subject);
        Assert.Equal("Original", tools.ActiveDraft?.Subject);

        // 6. Contract default constructor compiles and works
        var defaultTools = new ProductivityTools();
        Assert.True(ProductivityTools.Accepts("Let me see my calendar"));
        string calendarSummary = await defaultTools.Perform("Let me see my calendar", desktop);
        Assert.Equal("Calendar is empty.", calendarSummary);
        Assert.Empty(defaultTools.Contacts);
        Assert.Empty(defaultTools.InboxMessages);
    }

    [Fact]
    public void UnsentDraftFilesCarryFormattingAndAttachments()
    {
        var draft = new EmailDraft
        {
            Recipient = new MailContact("Zoë \"Zed\" Ray", "zoe.ray@example.test", null),
            Subject = "Résumé\r\nBcc: other@example.test",
            Greeting = "Hi Zoë,",
            Paragraphs = new[] { new DraftParagraph("Skydive <plan> & skydive notes", "Georgia", 15, new[] { "skydive" }) }
        };
        string eml = Encoding.ASCII.GetString(draft.RenderedEML(new[] { new DraftAttachment("chart.png", "image/png", new byte[] { 1, 2, 3 }) }));
        string[] headers = eml[..eml.IndexOf("\r\n\r\n", StringComparison.Ordinal)].Split("\r\n");
        Assert.Contains("X-Unsent: 1", headers);
        Assert.Contains("X-DoomsMagic-Review-Required: true", headers);
        Assert.Contains("MIME-Version: 1.0", headers);
        Assert.Contains(headers, line => line.StartsWith("To: =?utf-8?B?") && line.EndsWith(" <zoe.ray@example.test>"));
        Assert.DoesNotContain(headers, line => line.StartsWith("Bcc"));
        Assert.DoesNotContain(headers, line => line.StartsWith("From"));
        Assert.Contains("Content-Type: multipart/mixed;", eml);
        Assert.Contains("Content-Disposition: attachment; filename=\"chart.png\"", eml);
        Assert.Contains("\r\nAQID\r\n", eml);
        Assert.All(eml.Split("\r\n"), line => Assert.True(line.Length <= 84));
        var longSubject = Encoding.ASCII.GetString((draft with { Subject = string.Concat(Enumerable.Repeat("Résumé ", 30)) }).RenderedEML());
        Assert.All(longSubject.Split("\r\n"), line => Assert.True(line.Length <= 84));

        string Part(string type)
        {
            int at = eml.IndexOf($"Content-Type: {type}; charset=utf-8", StringComparison.Ordinal);
            int start = eml.IndexOf("\r\n\r\n", at, StringComparison.Ordinal) + 4;
            return Encoding.UTF8.GetString(Convert.FromBase64String(eml[start..eml.IndexOf("\r\n--", start, StringComparison.Ordinal)]));
        }
        Assert.Equal(draft.PlainBody().Replace("\n", "\r\n"), Part("text/plain"));
        Assert.Contains("<u>Skydive</u> &lt;plan&gt; &amp; <u>skydive</u> notes", Part("text/html"));
        Assert.Contains("font-family:'Georgia',sans-serif;font-size:15pt", Part("text/html"));

        string plain = Encoding.ASCII.GetString((draft with { Recipient = null }).RenderedEML());
        Assert.DoesNotContain("To:", plain);
        Assert.StartsWith("Subject: =?utf-8?B?", plain);
        Assert.Contains("Content-Type: multipart/alternative;", plain);
        Assert.DoesNotContain("multipart/mixed", plain);

        string rtf = Encoding.ASCII.GetString(draft.RenderedRTF());
        Assert.Contains("Zo\\u235?", rtf);
        Assert.Contains("\\f1\\fs30", rtf);
        Assert.Equal(draft, Json.Decode<EmailDraft>(Json.Encode(draft)));
    }

    [Fact]
    public void CalendarExportIsAValidLocalEventFile()
    {
        var crit = new CalendarEventItem("evt-crit", "Crit; design, review", WeekdayColumn.Friday, 23 * 60, 60, "orange",
            new[] { "team@example.test" }, "");
        // Wednesday 16 December 2026: the Friday of that week is the 18th.
        string ics = ProductivityTools.RenderICS(new[] { crit }, new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.FromHours(-8)));
        string[] lines = ics.Split("\r\n");
        Assert.Equal("BEGIN:VCALENDAR", lines[0]);
        Assert.Contains("UID:evt-crit@doomsmagic.local", lines);
        Assert.Contains("DTSTAMP:20261216T180000Z", lines);
        Assert.Contains("DTSTART:20261218T230000", lines);
        Assert.Contains("DTEND:20261219T000000", lines);
        Assert.Contains("SUMMARY:Crit\\; design\\, review", lines);
        Assert.DoesNotContain("ATTENDEE", ics);
        Assert.DoesNotContain("METHOD", ics);
        Assert.All(lines, line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 75));
        Assert.Contains("notifications not sent", ics.Replace("\r\n ", ""));
        Assert.EndsWith("END:VCALENDAR\r\n", ics);

        string sunday = ProductivityTools.RenderICS(new[] { crit with { Day = WeekdayColumn.Monday } },
            new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
        Assert.Contains("DTSTART:20261214T230000", sunday);
        Assert.All(Json.Decode<WeekdayColumn[]>("[4,\"thu\"]")!, day => Assert.Equal(WeekdayColumn.Thursday, day));
        Assert.Equal("5", Json.Encode(WeekdayColumn.Friday));
    }

    [Fact]
    public void ExportedTablesNeutralizeFormulasAndKeepCommas()
    {
        string csv = ProductivityTools.RenderCSV(new[]
        {
            new AnalyticsRow("a", "2026-12-11", "=SUM(A1:A9)", 12, "https://example.test/a"),
            new AnalyticsRow("b", "2026-12-12", "Launch, \"final\" cut", 7, "https://example.test/b")
        });
        Assert.Equal("date,title,impressions,link\n2026-12-11,'=SUM(A1:A9),12,https://example.test/a\n" +
            "2026-12-12,\"Launch, \"\"final\"\" cut\",7,https://example.test/b\n", csv);
        Assert.Equal("A, B, and C or D, E, or F", ProductivityTools.InsertOxfordCommas("A, B and C or D, E or F"));
        Assert.Equal("A, B, and C", ProductivityTools.InsertOxfordCommas("A, B, and C"));
        Assert.Equal("Hi, plan the demo.", ProductivityTools.StripHesitations("Hi, um, uh,  plan the demo ."));
    }

    // On the Mac this test drives the live host. Here it covers the guards the
    // Windows host inherits; the windows themselves are covered by the desktop checks.
    [Fact]
    public async Task TestWindowsProductivityHostExecutablePathAndGuards()
    {
        var liveHost = new LocalProductivityHost();

        // Missing file throws UserIssue
        string missing = Path.Combine(tempDir, "does-not-exist.rtf");
        var missingIssue = await Assert.ThrowsAsync<UserIssue>(
            () => liveHost.OpenDocument(missing, LocalProductivityHost.DocumentViewer, desktop, default));
        Assert.Contains("missing", missingIssue.Message);

        // Unsupported URL scheme throws UserIssue
        var schemeIssue = await Assert.ThrowsAsync<UserIssue>(
            () => liveHost.OpenLink(new Uri("javascript:void(0)"), desktop, default));
        Assert.Contains("Blocked unsupported link scheme", schemeIssue.Message);
        var localIssue = await Assert.ThrowsAsync<UserIssue>(
            () => liveHost.OpenLink(new Uri(Path.Combine(tempDir, "absent.html")), desktop, default));
        Assert.Contains("Linked local file not found", localIssue.Message);
        Assert.Equal("https://example.test/a", await liveHost.OpenLink(new Uri("https://example.test/a"), desktop, default));

        // Real executable host path: generate a real draft through the tools
        var tools = ProductivityFixtures.SampleProductivityTools(tempDir, liveHost);
        string reply = await tools.Perform("Draft an email to Leah Brooks about HostCheck", desktop);
        Assert.Contains("HostCheck", reply);
        Assert.True(File.Exists(tools.ActiveDraft?.SavedFilePath));
    }
}
