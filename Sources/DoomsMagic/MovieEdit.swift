import Foundation

enum Adjustment: String, CaseIterable, Equatable {
    case zoom, saturation, exposure, volume

    var range: ClosedRange<Double> {
        switch self {
        case .zoom: return 100...400
        case .saturation: return 0...300
        case .exposure: return -3...3
        case .volume: return -60...12
        }
    }

    var unit: String {
        switch self {
        case .zoom, .saturation: return "%"
        case .exposure: return " EV"
        case .volume: return " dB"
        }
    }
}

enum MovieEdit: Equatable {
    case open, cut, undo, play
    case seek(Double)
    case adjust(Adjustment, Double, relative: Bool)
    case export(String)
    case cancelExport
    case verifyExport

    static func parse(_ words: String, last: Adjustment?) -> MovieEdit? {
        let clauses = splitClauses(words)
        if clauses.count > 1 {
            // Allow accessible undo phrased after a rejection clause, e.g. "No, I don't like that. Go back."
            if let trailing = clauses.last, isUndoPhrase(normalizeClause(trailing)) {
                return .undo
            }
            // Allow "Let's export this and title it ... I Love Me"
            if let combined = parseExport(normalizeClause(words)) {
                return combined
            }
        }
        return parseSingleClause(words, last: last)
    }

    static func parseSequence(_ words: String, last: Adjustment?) -> [MovieEdit] {
        if let single = parse(words, last: last) {
            // Check if a compound adjustment like "saturation 130 and exposure one" was spoken.
            let parts = words.components(separatedBy: " and ")
            if parts.count > 1 {
                var runningLast = last
                var results = [MovieEdit]()
                for part in parts {
                    guard let edit = parseSingleClause(part, last: runningLast) else {
                        results.removeAll()
                        break
                    }
                    if case .adjust(let key, _, _) = edit { runningLast = key }
                    results.append(edit)
                }
                if results.count > 1 { return results }
            }
            return [single]
        }
        let clauses = splitClauses(words)
        guard clauses.count > 1 else { return [] }
        var runningLast = last
        var results = [MovieEdit]()
        for clause in clauses {
            if let edit = parseSingleClause(clause, last: runningLast) {
                if case .adjust(let key, _, _) = edit { runningLast = key }
                results.append(edit)
            }
        }
        return results
    }

    private static func splitClauses(_ words: String) -> [String] {
        let unified = words
            .replacingOccurrences(of: "...", with: ".")
            .replacingOccurrences(of: "…", with: ".")
            .replacingOccurrences(of: ";", with: ".")
            .replacingOccurrences(of: "—", with: ".")
        return unified
            .split(separator: ".")
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
    }

    private static func normalizeClause(_ words: String) -> String {
        words
            .replacingOccurrences(of: #"[,!?“”"]"#, with: "", options: .regularExpression)
            .replacingOccurrences(of: #"\b(um+|uh+|er+|hmm+)\b"#, with: "", options: [.regularExpression, .caseInsensitive])
            .replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression)
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(.punctuationCharacters))
            .lowercased()
    }

    private static func isUndoPhrase(_ s: String) -> Bool {
        ["undo", "go back", "actually go back", "undo that", "revert", "revert that"].contains(s)
    }

    private static func parseExport(_ s: String) -> MovieEdit? {
        if ["cancel export", "cancel the export", "abort export", "stop export", "stop the export"].contains(s) {
            return .cancelExport
        }
        if ["verify export", "reopen export", "check export", "inspect export", "verify the export", "reopen the export"].contains(s) {
            return .verifyExport
        }
        let triggers = [
            "export this and title it ",
            "let's export this and title it ",
            "lets export this and title it ",
            "export and title it ",
            "export this as ",
            "let's export this as ",
            "lets export this as ",
            "retry export as ",
            "retry export titled ",
            "title it ",
            "export as "
        ]
        for trigger in triggers {
            if let range = s.range(of: trigger) {
                let raw = String(s[range.upperBound...]).trimmingCharacters(in: .whitespacesAndNewlines)
                let cleaned = sanitizeTitle(raw)
                return .export(cleaned.isEmpty ? "Sequence" : cleaned)
            }
        }
        if s.hasPrefix("export") || s.hasPrefix("let's export") || s.hasPrefix("lets export") {
            let name = s.range(of: " as ").map { String(s[$0.upperBound...]) }
                ?? s.range(of: " titled ").map { String(s[$0.upperBound...]) }
                ?? s.range(of: " named ").map { String(s[$0.upperBound...]) }
                ?? "Sequence"
            let cleaned = sanitizeTitle(name)
            return .export(cleaned.isEmpty ? "Sequence" : cleaned)
        }
        return nil
    }

    static func sanitizeTitle(_ raw: String) -> String {
        let stripped = raw
            .replacingOccurrences(of: ".mp4", with: "", options: .caseInsensitive)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let allowed = stripped.filter { $0.isLetter || $0.isNumber || $0 == " " || $0 == "-" || $0 == "_" }
        let collapsed = allowed
            .replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !collapsed.isEmpty else { return "" }
        return String(collapsed.split(separator: " ").map { word in
            word.prefix(1).uppercased() + word.dropFirst()
        }.joined(separator: " ").prefix(64))
    }

    private static func parseSingleClause(_ words: String, last: Adjustment?) -> MovieEdit? {
        let s = normalizeClause(words)
        guard !s.isEmpty else { return nil }
        let tokens = s.split(separator: " ").map(String.init)
        if isUndoPhrase(s) { return .undo }
        if let exportEdit = parseExport(s) {
            if ["don't", "dont", "never", "not"].contains(where: tokens.contains) { return nil }
            return exportEdit
        }
        if ["stop", "don't", "dont", "never", "not"].contains(where: tokens.contains) { return nil }
        if s.hasSuffix("open the editor") || s == "open editor" || s == "open video editor" || s == "open movie editor" {
            return .open
        }
        if ["cut there", "cut here", "trim to playhead", "cut at the playhead", "trim here"].contains(s) {
            return .cut
        }
        if ["play", "play it", "play the clip", "play that", "play the export", "open that clip"].contains(s) {
            return .play
        }
        if let timecode = parseTimecode(in: tokens),
           s.contains("playhead") || s.hasPrefix("seek ") || s.hasPrefix("jump to ") || s.hasPrefix("go to ") || tokens.count == 1 {
            return .seek(timecode)
        }
        let numbers = extractNumbers(from: tokens)
        if s.contains("playhead") || s.hasPrefix("seek ") || s.hasPrefix("jump to ") || s.hasPrefix("go to ") {
            guard let first = numbers.first, first >= 0 else { return nil }
            let seconds = s.contains("minute") ? first * 60 + (numbers.dropFirst().first ?? 0) : first
            return .seek(seconds)
        }
        let named = matchAdjustment(in: tokens)
        let followUp = tokens.contains("more") || tokens.contains("less") || s.contains("put it at") || s.contains("set it to")
        guard let control = named ?? (followUp ? last : nil) else { return nil }
        let decrease = ["down", "less", "lower", "out", "decrease", "reduce", "quieter"].contains(where: tokens.contains)
        let increase = ["up", "more", "raise", "increase", "boost", "louder"].contains(where: tokens.contains)
        let zoomIn = control == .zoom && (s.contains("zoom in") || s.hasPrefix("zoom on "))
        let relative = !tokens.contains("to") && !tokens.contains("at") &&
            (increase || decrease || tokens.contains("by") || zoomIn)
        guard let amount = numbers.first ?? (control == .zoom && relative ? 15 : nil) else { return nil }
        let sign = decrease || tokens.contains("minus") || tokens.contains("negative") ? -1.0 : 1.0
        return .adjust(control, sign * amount, relative: relative)
    }

    private static func matchAdjustment(in tokens: [String]) -> Adjustment? {
        if let direct = Adjustment.allCases.first(where: { tokens.contains($0.rawValue) }) {
            return direct
        }
        if tokens.contains("audio") || tokens.contains("sound") || tokens.contains("gain") {
            return .volume
        }
        if tokens.contains("scale") {
            return .zoom
        }
        return nil
    }

    private static func parseTimecode(in tokens: [String]) -> Double? {
        for token in tokens {
            let parts = token.split(separator: ":")
            guard parts.count == 2 || parts.count == 3 else { continue }
            let values = parts.compactMap { Double($0) }
            guard values.count == parts.count, values.allSatisfy({ $0.isFinite && $0 >= 0 }) else { continue }
            if values.count == 2 {
                guard values[1] < 60 else { continue }
                return values[0] * 60 + values[1]
            } else {
                guard values[1] < 60, values[2] < 60 else { continue }
                return values[0] * 3600 + values[1] * 60 + values[2]
            }
        }
        return nil
    }

    private static func extractNumbers(from tokens: [String]) -> [Double] {
        let wordValues: [String: Double] = [
            "zero": 0, "one": 1, "two": 2, "three": 3, "four": 4, "five": 5,
            "six": 6, "seven": 7, "eight": 8, "nine": 9, "ten": 10,
            "eleven": 11, "twelve": 12, "thirteen": 13, "fourteen": 14, "fifteen": 15,
            "sixteen": 16, "seventeen": 17, "eighteen": 18, "nineteen": 19,
            "twenty": 20, "thirty": 30, "forty": 40, "fifty": 50, "sixty": 60,
            "seventy": 70, "eighty": 80, "ninety": 90, "hundred": 100, "half": 0.5
        ]
        var result = [Double]()
        var i = 0
        while i < tokens.count {
            let word = tokens[i]
            let digits = word.replacingOccurrences(of: "%", with: "")
                .replacingOccurrences(of: "db", with: "")
                .replacingOccurrences(of: "ev", with: "")
            if let value = Double(digits), value.isFinite {
                result.append(value)
                i += 1
                continue
            }
            if let value = wordValues[word] {
                if i + 2 < tokens.count, tokens[i + 1] == "point", let frac = wordValues[tokens[i + 2]], frac < 10 {
                    result.append(value + frac / 10.0)
                    i += 3
                    continue
                }
                result.append(value)
            }
            i += 1
        }
        return result
    }
}

struct MovieState: Equatable {
    var position = 0.0
    var start = 0.0
    var zoom = 100.0
    var saturation = 100.0
    var exposure = 0.0
    var volume = 0.0
    var last: Adjustment?

    subscript(_ setting: Adjustment) -> Double {
        get {
            switch setting {
            case .zoom: return zoom
            case .saturation: return saturation
            case .exposure: return exposure
            case .volume: return volume
            }
        }
        set {
            switch setting {
            case .zoom: zoom = newValue
            case .saturation: saturation = newValue
            case .exposure: exposure = newValue
            case .volume: volume = newValue
            }
        }
    }

    mutating func apply(_ edit: MovieEdit, duration: Double) throws -> String {
        switch edit {
        case .seek(let seconds):
            guard seconds >= start, seconds < duration else { throw UserIssue("Outside this clip.") }
            position = seconds
            return "Playhead at \(seconds.formatted()) seconds"
        case .cut:
            guard position > start else { throw UserIssue("Move the playhead forward first.") }
            start = position
            return "Trimmed to \((duration - start).formatted(.number.precision(.fractionLength(1)))) seconds"
        case .adjust(let key, let amount, let relative):
            let value = amount + (relative ? self[key] : 0)
            guard key.range.contains(value) else {
                throw UserIssue("Use \(key.range.lowerBound.formatted()) to \(key.range.upperBound.formatted()) for \(key.rawValue).")
            }
            self[key] = value
            last = key
            return "\(key.rawValue.capitalized)  \(value.formatted())\(key.unit)"
        default: throw UserIssue("Choose a timeline or color adjustment.")
        }
    }

    var filter: String {
        let scale = zoom / 100
        var filters = ["scale=ceil(iw*\(scale)/2)*2:ceil(ih*\(scale)/2)*2",
                       "crop=round(iw/\(scale)/2)*2:round(ih/\(scale)/2)*2",
                       "eq=saturation=\(saturation / 100)"]
        if exposure != 0 { filters.append("exposure=exposure=\(exposure)") }
        return filters.joined(separator: ",")
    }
}
