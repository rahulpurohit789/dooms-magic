namespace DoomsMagic;

static class ProductivityFixtures
{
    internal static ProductivityTools SampleProductivityTools(string storageDirectory, ProductivityHost host)
    {
        var tools = new ProductivityTools(storageDirectory, host);
        // Controlled synthetic defaults (no real accounts, credentials, or external endpoints).
        tools.ConfigureContacts(new[]
        {
            new MailContact("Andrew Chen", "andrew.chen@example.test", "Design"),
            new MailContact("Andrew Patel", "andrew.patel@example.test", "Engineering"),
            new MailContact("Leah Brooks", "leah.brooks@example.test", "Outdoors"),
            new MailContact("Kate Rivera", "kate.rivera@example.test", "Visuals")
        });
        tools.ConfigureCalendar(new[]
        {
            new CalendarEventItem("evt-creative", "Creative review", WeekdayColumn.Thursday, 9 * 60, 60, "blue",
                new[] { "design@example.test" }, "Weekly creative check-in"),
            new CalendarEventItem("evt-crit", "Crit", WeekdayColumn.Thursday, 9 * 60 + 30, 90, "orange",
                new[] { "team@example.test" }, "Design critique session"),
            new CalendarEventItem("evt-handoff", "Visual asset handoff", WeekdayColumn.Friday, 10 * 60 + 30, 60, "green",
                new[] { "assets@example.test" }, "Deliver final visual assets")
        });
        tools.ConfigureInbox(new[]
        {
            new InboxMessage("msg-leah", "Leah", "leah.brooks@example.test", "Oregon hike route",
                "Check the trail elevation and route map before Saturday.",
                "Hi! Here is the Oregon hike route we discussed: https://example.test/oregon-hike-route",
                new[] { "https://example.test/oregon-hike-route" }, true, true, 95),
            new InboxMessage("msg-kate", "Kate", "kate.rivera@example.test", "Concert visuals check",
                "Need feedback on the stage visuals deck tonight.",
                "Please review the concert visuals draft: https://example.test/concert-visuals",
                new[] { "https://example.test/concert-visuals" }, true, true, 90),
            new InboxMessage("msg-newsletter", "Weekly Digest", "digest@example.test", "Monthly tools roundup",
                "Optional reading for the weekend.",
                "Read more at https://example.test/digest",
                new[] { "https://example.test/digest" }, true, false, 20)
        });
        tools.ConfigureBrowserTabs(new[]
        {
            new BrowserTab("tab-analytics", "X Analytics", "https://analytics.example.test/posts", true),
            new BrowserTab("tab-doc", "Untitled Document", "https://docs.example.test/document/untitled", false)
        });
        return tools;
    }
}
