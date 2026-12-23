import Foundation
@testable import DoomsMagic

@MainActor
func sampleProductivityTools(storageDirectory: URL, host: any ProductivityHost) -> ProductivityTools {
    let tools = ProductivityTools(storageDirectory: storageDirectory, host: host)
    // Controlled synthetic defaults (no real accounts, credentials, or external endpoints).
    tools.configureContacts([
        MailContact(name: "Andrew Chen", email: "andrew.chen@example.test", note: "Design"),
        MailContact(name: "Andrew Patel", email: "andrew.patel@example.test", note: "Engineering"),
        MailContact(name: "Leah Brooks", email: "leah.brooks@example.test", note: "Outdoors"),
        MailContact(name: "Kate Rivera", email: "kate.rivera@example.test", note: "Visuals")
    ])
    tools.configureCalendar([
        CalendarEventItem(
            id: "evt-creative",
            title: "Creative review",
            day: .thursday,
            startMinute: 9 * 60,
            durationMinutes: 60,
            colorLabel: "blue",
            attendees: ["design@example.test"],
            notes: "Weekly creative check-in"
        ),
        CalendarEventItem(
            id: "evt-crit",
            title: "Crit",
            day: .thursday,
            startMinute: 9 * 60 + 30,
            durationMinutes: 90,
            colorLabel: "orange",
            attendees: ["team@example.test"],
            notes: "Design critique session"
        ),
        CalendarEventItem(
            id: "evt-handoff",
            title: "Visual asset handoff",
            day: .friday,
            startMinute: 10 * 60 + 30,
            durationMinutes: 60,
            colorLabel: "green",
            attendees: ["assets@example.test"],
            notes: "Deliver final visual assets"
        )
    ])
    tools.configureInbox([
        InboxMessage(
            id: "msg-leah",
            senderName: "Leah",
            senderEmail: "leah.brooks@example.test",
            subject: "Oregon hike route",
            snippet: "Check the trail elevation and route map before Saturday.",
            body: "Hi! Here is the Oregon hike route we discussed: https://example.test/oregon-hike-route",
            links: ["https://example.test/oregon-hike-route"],
            isUnread: true,
            isFlagged: true,
            priorityScore: 95
        ),
        InboxMessage(
            id: "msg-kate",
            senderName: "Kate",
            senderEmail: "kate.rivera@example.test",
            subject: "Concert visuals check",
            snippet: "Need feedback on the stage visuals deck tonight.",
            body: "Please review the concert visuals draft: https://example.test/concert-visuals",
            links: ["https://example.test/concert-visuals"],
            isUnread: true,
            isFlagged: true,
            priorityScore: 90
        ),
        InboxMessage(
            id: "msg-newsletter",
            senderName: "Weekly Digest",
            senderEmail: "digest@example.test",
            subject: "Monthly tools roundup",
            snippet: "Optional reading for the weekend.",
            body: "Read more at https://example.test/digest",
            links: ["https://example.test/digest"],
            isUnread: true,
            isFlagged: false,
            priorityScore: 20
        )
    ])
    tools.configureBrowserTabs([
        BrowserTab(id: "tab-analytics", title: "X Analytics", url: "https://analytics.example.test/posts", isActive: true),
        BrowserTab(id: "tab-doc", title: "Untitled Document", url: "https://docs.example.test/document/untitled", isActive: false)
    ])
    return tools
}
