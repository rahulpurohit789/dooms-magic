import AppKit

/// A search or a site for a browser, said in one breath: "open the browser and search for lanternhouse.in", "google cats",
/// "go to example.com". Every word of what to do is there, so it opens at once, with no model, no screenshot and no typing.
struct WebRequest: Equatable {
    enum Goal: Equatable {
        case site(URL)
        case search(String)
    }

    let goal: Goal
    /// The browser named, or nil for the one the Mac opens links in.
    let browser: String?

    private static let named = [
        "google chrome": "com.google.Chrome", "chrome": "com.google.Chrome", "safari": "com.apple.Safari",
        "firefox": "org.mozilla.firefox", "microsoft edge": "com.microsoft.edgemac", "edge": "com.microsoft.edgemac",
        "brave": "com.brave.Browser"
    ]

    init?(_ prompt: String) {
        let polite = #"^(?:(?:please|now|hey|ok|okay|can you|could you|would you)[, ]+)*"#
        let names = Self.named.keys.sorted { $0.count > $1.count }.joined(separator: "|")
        let browser = #"(?:(?:the|my|a|an|your) )?(?:(?:default |web |internet )?browser|"# + names + ")"
        let find = #"(?:search (?:the web |the internet |online |google |on google )?(?:for |up )?|google (?:for )?|look up |look for |find )"#
        let visit = #"(?:go to |open(?: up)? |visit |navigate to )"#
        let forms = [
            // "open Chrome and search for cats", "go to my browser, then open example.com"
            polite + #"(?:open|launch|start|go to|switch to|use)(?: up)? (?<browser>"# + browser
                + #")(?:,? and then |,? then |,? and |, | to )(?:(?<find>"# + find + ")|" + visit + #"|type(?: in)? )(?<words>.+)$"#,
            // "search for cats in Chrome"
            polite + "(?<find>" + find + #")(?<words>.+?) (?:on|in|using|with) (?<browser>"# + browser
                + #"|google|the web|the internet)$"#,
            // "google cats", "search the web for cats"
            polite + #"(?<find>google (?:for )?|search (?:the web|the internet|online|google|on google) for )(?<words>.+)$"#,
            // "go to example.com"
            polite + visit + #"(?<words>\S+)$"#
        ]
        let said = CommandPhrase.droppingClosers(prompt.split(whereSeparator: \.isWhitespace).joined(separator: " "))
            .trimmingCharacters(in: CharacterSet(charactersIn: " .!?,"))
        let whole = NSRange(said.startIndex..., in: said)
        for (index, form) in forms.enumerated() {
            guard let match = try? NSRegularExpression(pattern: form, options: .caseInsensitive).firstMatch(in: said, range: whole) else { continue }
            func part(_ name: String) -> String? {
                guard form.contains("(?<\(name)>"), let range = Range(match.range(withName: name), in: said) else { return nil }
                return String(said[range])
            }
            guard let words = part("words")?.trimmingCharacters(in: CharacterSet(charactersIn: " \"“”")), !words.isEmpty,
                  !Self.goesOn(words) else { return nil }
            let place = part("browser")?.lowercased() ?? ""
            self.browser = Self.named.first { place == $0.key || place.hasSuffix(" " + $0.key) }?.value
            if let site = Self.site(words) {
                goal = .site(site)
            } else if index < 3, part("find") != nil {
                goal = .search(words)
            } else {
                // "Open Chrome and open the first bookmark" needs the screen.
                return nil
            }
            return
        }
        return nil
    }

    /// True when something is to be done after the search, which needs a look at the page.
    private static func goesOn(_ words: String) -> Bool {
        words.range(of: #"(?i)(?:,| and| then) (?:then )?(?:open|click|press|play|tell|show|read|send|copy|write|type|scroll|find|buy|"#
                        + #"add|book|order|download|save|summari[sz]e|give|make|check|go|select|choose|pick|compare|share|message|email|see|let|say) ?"#,
                    options: .regularExpression) != nil
    }

    /// The address when the words are one, as "lanternhouse.in" is. A file's name, as "report.pdf", is none.
    static func site(_ words: String) -> URL? {
        let address = words.lowercased().hasPrefix("http://") || words.lowercased().hasPrefix("https://") ? words : "https://" + words
        guard !words.contains(where: \.isWhitespace), let url = URL(string: address), let host = url.host?.lowercased(),
              url.user == nil, url.password == nil,
              host.range(of: #"^(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+[a-z]{2,24}$"#, options: .regularExpression) != nil,
              let ending = host.split(separator: ".").last.map(String.init), !fileEndings.contains(ending),
              !["com", "org", "net", "io"].contains(host.split(separator: ".").first.map(String.init) ?? "") else { return nil }
        return url
    }

    private static let fileEndings: Set<String> = [
        "pdf", "txt", "rtf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "csv", "json", "xml", "html", "htm", "md", "png", "jpg",
        "jpeg", "gif", "heic", "svg", "webp", "mp", "mov", "wav", "zip", "dmg", "pkg", "app", "swift", "py", "js", "ts", "css", "sh",
        "key", "pages", "numbers", "psd", "ai", "sketch", "fig", "log", "local"
    ]

    var url: URL {
        switch goal {
        case .site(let url): return url
        case .search(let words):
            var address = URLComponents(string: "https://www.google.com/search")!
            address.queryItems = [URLQueryItem(name: "q", value: words)]
            // A plus sign means a space in a query, so one that was said is written out.
            address.percentEncodedQuery = address.percentEncodedQuery?.replacingOccurrences(of: "+", with: "%2B")
            return address.url!
        }
    }

    func done(in app: String) -> String {
        switch goal {
        case .site(let url): return "Opened \(url.host ?? url.absoluteString) in \(app)"
        case .search(let words): return "Searched for “\(words)” in \(app)"
        }
    }

    /// The browser to open it in. A browser that was named and is not installed is not replaced by another one.
    @MainActor
    func app() throws -> URL {
        if let browser {
            if let found = NSWorkspace.shared.urlForApplication(withBundleIdentifier: browser) { return found }
            let name = Self.named.filter { $0.value == browser }.keys.max { $0.count < $1.count } ?? "That browser"
            throw UserIssue("\(name.capitalized) isn’t installed.")
        }
        guard let found = NSWorkspace.shared.urlForApplication(toOpen: URL(string: "https://example.com")!) else {
            throw UserIssue("No browser is set to open links.")
        }
        return found
    }

    /// Opens the address as a click on a link does, and returns the browser once it has it.
    @MainActor
    func open(in app: URL) async throws -> NSRunningApplication {
        let how = NSWorkspace.OpenConfiguration()
        how.activates = true
        return try await NSWorkspace.shared.open([url], withApplicationAt: app, configuration: how)
    }
}
