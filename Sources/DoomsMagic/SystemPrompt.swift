import AppKit

/// macOS's own windows that ask the person for a password, a fingerprint or a permission, as it does when an app reads
/// a saved key or first looks at the screen.
/// They come in front of everything and are the person's alone: Doom's Magic neither looks at them nor types, and goes on
/// with the app it was in once they are gone.
enum SystemPrompt {
    static let limit: Duration = .seconds(180)

    static func isOne(_ bundle: String?) -> Bool {
        ["com.apple.securityagent", "com.apple.localauthentication.uiagent", "com.apple.loginwindow",
         "com.apple.usernotificationcenter"].contains(bundle?.lowercased() ?? "")
    }

    /// Returns once no prompt is in front, and whether there was one. `waiting` is called when there is.
    @MainActor
    static func wait(limit: Duration = limit, poll: Duration = .milliseconds(100), waiting: @MainActor () -> Void = {},
                     front: @MainActor () -> String?) async throws -> Bool {
        guard isOne(front()) else { return false }
        waiting()
        let deadline = ContinuousClock.now + limit
        // One prompt can follow another, so it has to stay away for a moment.
        var clear = 0
        while clear < 3 {
            guard ContinuousClock.now < deadline else {
                throw UserIssue("A macOS dialog is still open. Answer it, then ask again.")
            }
            try await Task.sleep(for: poll)
            clear = isOne(front()) ? 0 : clear + 1
        }
        return true
    }
}
