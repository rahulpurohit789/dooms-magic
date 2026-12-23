import AppKit

/// How words get into a text field.
///
/// Accessibility can place them all at once, exactly as given. In a native app that is as good as typing, and no
/// autocorrection touches them. A browser and an app made of one only show such text: the address bar does not take it for
/// something typed, so Return after it opens nothing, and a page may not learn of it. An app brought over from iPad says it
/// took the words and did not. Those get real key strokes, one letter after another.
enum TypingWay {
    @MainActor private static var known: [String: Bool] = [:]

    @MainActor
    static func needsKeys(pid: pid_t) -> Bool {
        guard let app = NSRunningApplication(processIdentifier: pid) else { return true }
        let path = app.bundleURL?.path ?? "\(pid)"
        if let answer = known[path] { return answer }
        let answer = needsKeys(bundle: app.bundleIdentifier, at: app.bundleURL)
        known[path] = answer
        return answer
    }

    static func needsKeys(bundle: String?, at url: URL?) -> Bool {
        if ShortcutRequest.isBrowser(bundle) { return true }
        guard let url else { return false }
        if carriesWebEngine(url) { return true }
        // UIDeviceFamily is written only for apps that also belong on an iPhone or iPad.
        return Bundle(url: url)?.object(forInfoDictionaryKey: "UIDeviceFamily") != nil
    }

    /// Every app built on Chromium, under whatever name, brings the helper that draws its pages: beside its frameworks, as
    /// Electron apps do, or inside the engine's own framework, as browsers do.
    static func carriesWebEngine(_ app: URL) -> Bool {
        let files = FileManager.default
        func list(_ folder: URL) -> [URL] {
            (try? files.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? []
        }
        func draws(_ item: URL) -> Bool { item.lastPathComponent.hasSuffix("(Renderer).app") }
        let frameworks = list(app.appendingPathComponent("Contents/Frameworks"))
        if frameworks.contains(where: draws) { return true }
        return frameworks.filter { $0.pathExtension == "framework" }.contains { framework in
            framework.lastPathComponent.hasPrefix("Electron Framework") || framework.lastPathComponent.hasPrefix("QtWebEngine")
                || framework.lastPathComponent == "Squirrel.framework" // Electron's updater, in apps that fetch the rest later
                || list(framework.appendingPathComponent("Helpers")).contains(where: draws)
                || list(framework.appendingPathComponent("Versions")).contains { list($0.appendingPathComponent("Helpers")).contains(where: draws) }
        }
    }
}
