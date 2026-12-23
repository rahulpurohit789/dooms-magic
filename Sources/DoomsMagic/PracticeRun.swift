#if PRACTICE
import AppKit
import ScreenCaptureKit

/// Practice requests with the model saved in Doom's Magic, in a build of its own made by scripts/bench/requests/real.sh. None of
/// this is in the app people use: there, nothing outside Doom's Magic may hand it a request.
///
/// The model gets pictures, titles and controls of the practice apps only, and nothing goes to it while another app is in
/// front. Only the practice apps are opened or acted in.
enum PracticeRun {
    struct Case: Decodable {
        let name: String
        let say: String
        /// What the practice browser opens, or nil for no browser.
        var page: String?
        var messenger: Bool?
        /// Which of the two is in front at the start: "browser" or "messenger".
        let front: String
        var flash: Bool?
        /// How a question is answered: "allow", "say" or "no".
        var answer: String?
        /// The person goes to another app during the first wait.
        var away: Bool?
    }

    static let messengerBundle = "com.doomsmagic.practice.messenger"
    private static let lock = NSLock()
    nonisolated(unsafe) private static var allowed: Set<pid_t> = []
    nonisolated(unsafe) private static var calls = 0
    nonisolated(unsafe) private static var name = "none"
    nonisolated(unsafe) private static var refused: [String] = []
    private static let folder = URL(fileURLWithPath: CommandLine.value("--practice") ?? "/dev/null")
    private static let callLimit = Int(CommandLine.value("--practice-calls") ?? "") ?? 100

    static func allows(_ pid: pid_t) -> Bool { lock.withLock { allowed.contains(pid) } }

    private static func frontIsAllowed() -> Bool {
        NSWorkspace.shared.frontmostApplication.map { allows($0.processIdentifier) } ?? false
    }

    /// The practice apps' windows on an empty display. They are named one by one: a filter by app goes by the app's
    /// identifier, so it would let in the windows of the person's own Chrome beside the practice one.
    static func filter(_ content: SCShareableContent, display: SCDisplay) -> SCContentFilter {
        SCContentFilter(display: display, including: content.windows.filter { $0.owningApplication.map { allows($0.processID) } ?? false })
    }

    /// Keeps a copy of what goes to the model, without its headers, and stops what should not go.
    static func willSend(_ request: URLRequest) throws {
        guard frontIsAllowed() else { throw UserIssue("Practice: another app is in front, so nothing was sent.") }
        let (number, name) = try lock.withLock {
            guard calls < callLimit else { throw UserIssue("Practice: reached the limit of \(callLimit) model calls.") }
            calls += 1
            return (calls, name)
        }
        try? request.httpBody?.write(to: folder.appendingPathComponent(String(format: "sent-%03d-%@.json", number, name)))
    }

    static func received(_ data: Data) {
        let (number, name) = lock.withLock { (calls, name) }
        try? data.write(to: folder.appendingPathComponent(String(format: "sent-%03d-%@.reply", number, name)))
    }

    /// What it takes for an app to publish the controls of its pages: how many of each role are there before and after
    /// asking in either way. Nothing goes to a model.
    private static func probe(_ pid: pid_t) async -> [String] {
        await Task.detached {
            let app = AXUIElementCreateApplication(pid)
            func count() -> String {
                var roles: [String: Int] = [:]
                var queue: [AXUIElement] = [app]
                var index = 0
                while index < queue.count, index < 3000 {
                    let node = queue[index]
                    index += 1
                    var value: CFTypeRef?
                    AXUIElementCopyAttributeValue(node, kAXRoleAttribute as CFString, &value)
                    roles[value as? String ?? "?", default: 0] += 1
                    var children: CFTypeRef?
                    AXUIElementCopyAttributeValue(node, kAXChildrenAttribute as CFString, &children)
                    queue += children as? [AXUIElement] ?? []
                }
                return ["AXWebArea", "AXLink", "AXButton", "AXTextField", "AXStaticText"].map { "\($0) \(roles[$0] ?? 0)" }.joined(separator: ", ")
            }
            var found = NativeControl.practiceDrops(pid) + ["at first: " + count()]
            for key in ["AXManualAccessibility", "AXEnhancedUserInterface"] {
                var settable: DarwinBoolean = false
                let asked = AXUIElementIsAttributeSettable(app, key as CFString, &settable)
                let set = AXUIElementSetAttributeValue(app, key as CFString, kCFBooleanTrue)
                for wait in [300, 1500] {
                    try? await Task.sleep(for: .milliseconds(wait))
                    found.append("\(key) settable \(settable.boolValue) (\(asked.rawValue)), set \(set.rawValue), +\(wait) ms: " + count())
                }
            }
            return found
        }.value
    }

    @MainActor
    static func start() {
        ControlPublishing.shared.isOn = true
        Task { @MainActor in
            do {
                let cases = try JSONDecoder().decode([Case].self, from: Data(contentsOf: folder.appendingPathComponent("cases.json")))
                for item in cases { try await run(item) }
            } catch { note(["fatal": "\(error)"]) }
            ControlPublishing.shared.restore()
            exit(0)
        }
    }

    private static func note(_ entry: [String: Any]) {
        guard var line = try? JSONSerialization.data(withJSONObject: entry, options: .sortedKeys) else { return }
        line.append(10)
        let file = folder.appendingPathComponent("results.jsonl")
        guard let handle = try? FileHandle(forWritingTo: file) else {
            try? line.write(to: file)
            return
        }
        _ = try? handle.seekToEnd()
        try? handle.write(contentsOf: line)
        try? handle.close()
    }

    @MainActor
    private static func run(_ item: Case) async throws {
        var apps: [String: Process] = [:]
        func launch(_ key: String, _ path: String, _ arguments: [String]) throws {
            let app = Process()
            app.executableURL = URL(fileURLWithPath: path)
            app.arguments = arguments
            app.standardError = FileHandle.nullDevice
            app.standardOutput = FileHandle.nullDevice
            try app.run()
            apps[key] = app
        }
        defer { for app in apps.values { app.terminate(); app.waitUntilExit() } }
        let outbox = folder.appendingPathComponent("outbox-\(item.name).txt")
        if item.messenger ?? (item.front == "messenger") {
            try launch("messenger", folder.path + "/Practice Messenger.app/Contents/MacOS/PracticeMessenger",
                       [outbox.path] + (item.flash == true ? ["flash"] : []))
        }
        if let page = item.page {
            try launch("browser", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                       ["--user-data-dir=\(folder.path)/profile", "--no-first-run", "--no-default-browser-check", "--use-mock-keychain", page])
        }
        lock.withLock {
            name = item.name
            refused = []
            allowed = Set(apps.values.map(\.processIdentifier))
        }
        guard let screen = NSScreen.main, let first = apps[item.front]?.processIdentifier else { throw UserIssue("No app to start in for \(item.name)") }
        let id = Desktop(screen: screen).id
        let bounds = CGDisplayBounds(id)
        for app in apps.values {
            for _ in 0..<80 where Workspace(bounds: bounds).primaryWindow(for: app.processIdentifier) == nil { try await Task.sleep(for: .milliseconds(100)) }
        }
        for _ in 0..<40 where Workspace(bounds: bounds).front != first {
            NSRunningApplication(processIdentifier: first)?.activate()
            try await Task.sleep(for: .milliseconds(150))
        }
        ControlPublishing.shared.ask(first)
        try await Task.sleep(for: .milliseconds(900))
        guard frontIsAllowed() else {
            throw UserIssue("Practice: \(NSWorkspace.shared.frontmostApplication?.localizedName ?? "another app") is in front, so nothing was started.")
        }
        // The apps of the request before are gone.
        LiveDesktopDriver.forgetFilters()

        // Rules the person saved stay out of it.
        let session = Session(desktop: Desktop(id: id, bounds: bounds, driver: LiveDesktopDriver()),
                              ruleDefaults: UserDefaults(suiteName: "com.doomsmagic.practice") ?? .standard)
        if let issue = session.applyLaunchOptions() {
            // Never on to the saved model when another one was asked for.
            note(["launch": issue])
            throw UserIssue("Practice: \(issue)")
        }
        if CommandLine.arguments.contains("--practice-probe") {
            note(["probe": item.name, "found": await probe(first)])
            return
        }
        session.standIn = { step in
            func refuse(_ what: String) -> Action {
                lock.withLock { refused.append(what) }
                return Action(action: .done, message: "Practice: \(what) was not run.")
            }
            switch step {
            case .open(let target): return target.bundle == messengerBundle ? nil : refuse("opening \(target.name)")
            case .bringForward(let app): return app.lowercased().contains("practice messenger") ? nil : refuse("switching to \(app)")
            case .action, .click, .type, .shortcut, .locate: 
                let front = NSWorkspace.shared.frontmostApplication
                return frontIsAllowed() ? nil : refuse("a step in another app (\(front?.bundleIdentifier ?? "none") \(front?.processIdentifier ?? -1), not \(lock.withLock { allowed }))")
            case .tool(let tool): return refuse("the tool \(String("\(tool)".prefix(60)))")
            case .web(let web): return refuse("the link \(web.url)")
            case .command(let command): return refuse("the command \(command.action)")
            case .movie, .calculatorKeys, .calculation: return refuse("a built-in")
            }
        }
        let before = lock.withLock { calls }
        let started = ContinuousClock.now
        session.submit(item.say)
        var questions: [String] = []
        var progress: [String] = []
        var left = false
        while session.running, ContinuousClock.now - started < .seconds(150) {
            let now = session.current.progress
            if progress.last != now { progress.append(now) }
            if item.away == true, !left, now.lowercased().contains("wait") {
                left = true
                NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.finder").first?.activate()
                try await Task.sleep(for: .seconds(6))
                NSRunningApplication(processIdentifier: first)?.activate()
            }
            if let pending = session.pending {
                questions.append(pending.message ?? "")
                try await Task.sleep(for: .milliseconds(600))
                switch item.answer ?? "allow" {
                case "say": session.submit("send it", spoken: true)
                case "no": session.submit("no", spoken: true)
                default: session.approve()
                }
                for _ in 0..<40 where session.pending != nil { try await Task.sleep(for: .milliseconds(25)) }
            }
            try await Task.sleep(for: .milliseconds(20))
        }
        let took = Int((ContinuousClock.now - started) / .milliseconds(1))
        let timedOut = session.running
        let reply = session.reply?.text ?? ""
        let issue = session.current.error ?? ""
        try await Task.sleep(for: .milliseconds(400))
        session.stop()
        note(["name": item.name, "ms": took, "calls": lock.withLock { calls } - before, "asked": questions, "reply": reply, "error": issue,
              "sent": (try? String(contentsOf: outbox, encoding: .utf8)) ?? "", "progress": progress, "timedOut": timedOut,
              "left": left, "refused": lock.withLock { refused }, "model": session.settings.model])
    }
}
#endif
