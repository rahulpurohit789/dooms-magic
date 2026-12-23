import Foundation

enum SpeechMarkerMatchKind: Hashable, Codable, Equatable {
    case filler(String)
    case falseStart(String)
    case keyword(String)
    case pattern(String)

    var shortLabel: String {
        switch self {
        case .filler(let word): return word.uppercased()
        case .falseStart: return "false start"
        case .keyword(let word): return word.uppercased()
        case .pattern(let text): return text.uppercased()
        }
    }
}

struct SpeechMarkerMatch: Hashable, Codable, Equatable {
    let kind: SpeechMarkerMatchKind
    let matchedText: String
}

enum SpeechMarkerCondition: Hashable, Codable, Equatable {
    case fillerWords
    case falseStarts
    case fillerOrFalseStart
    case keywords([String])
    case regex(String)

    var label: String {
        switch self {
        case .fillerWords: return "Filler words"
        case .falseStarts: return "False starts"
        case .fillerOrFalseStart: return "False starts or filler words"
        case .keywords(let words):
            return "Keywords: \(words.joined(separator: ", "))"
        case .regex(let pattern):
            return "Pattern: \(pattern)"
        }
    }

    var isValid: Bool {
        switch self {
        case .keywords(let words):
            return !words.map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }.isEmpty
        case .regex(let pattern):
            guard !pattern.isEmpty else { return false }
            return (try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive])) != nil
        default:
            return true
        }
    }

    func matches(in text: String) -> [SpeechMarkerMatch] {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return [] }
        switch self {
        case .fillerWords:
            return Self.detectFillers(in: trimmed)
        case .falseStarts:
            return Self.detectFalseStarts(in: trimmed)
        case .fillerOrFalseStart:
            return Self.detectFillers(in: trimmed) + Self.detectFalseStarts(in: trimmed)
        case .keywords(let words):
            return Self.detectKeywords(words, in: trimmed)
        case .regex(let pattern):
            return Self.detectRegex(pattern, in: trimmed)
        }
    }

    private static let standaloneFillerRegex = try! NSRegularExpression(
        pattern: #"\b(u+m+|u+h+|e+r+m?|a+h+|h+m+|you know)\b"#,
        options: [.caseInsensitive]
    )

    private static let discourseLikeRegex = try! NSRegularExpression(
        pattern: #"(?:^|[,;—–-]\s*|\b(?:um+|uh+|er|erm|so|well|and)\s+)(like)(?=\s*[,;—–-]|\s+(?:um+|uh+|i\b|we\b|you\b|they\b|he\b|she\b|it\b|the\b|a\b|that\b|this\b))"#,
        options: [.caseInsensitive]
    )

    private static let repeatedWordRegex = try! NSRegularExpression(
        pattern: #"\b([a-zA-Z']+)\s+\1\b"#,
        options: [.caseInsensitive]
    )

    private static let interruptedRestartRegex = try! NSRegularExpression(
        pattern: #"\b[a-zA-Z']+(?:\s+[a-zA-Z']+){0,2}\s*(?:—|--|\.\.\.)\s*(?:[a-zA-Z']+)"#,
        options: [.caseInsensitive]
    )

    private static let selfRepairRegex = try! NSRegularExpression(
        pattern: #"\b(i mean|wait no|actually no|no wait|sorry,)\b"#,
        options: [.caseInsensitive]
    )

    private static func detectFillers(in text: String) -> [SpeechMarkerMatch] {
        let ns = text as NSString
        let range = NSRange(location: 0, length: ns.length)
        var results: [(Int, SpeechMarkerMatch)] = []

        for hit in standaloneFillerRegex.matches(in: text, range: range) {
            let raw = ns.substring(with: hit.range(at: 1))
            let canonical = canonicalFiller(raw)
            results.append((hit.range.location, SpeechMarkerMatch(kind: .filler(canonical), matchedText: raw)))
        }
        for hit in discourseLikeRegex.matches(in: text, range: range) {
            let tokenRange = hit.range(at: 1)
            let raw = ns.substring(with: tokenRange)
            results.append((tokenRange.location, SpeechMarkerMatch(kind: .filler("like"), matchedText: raw)))
        }

        return results.sorted { $0.0 < $1.0 }.map(\.1)
    }

    private static func canonicalFiller(_ raw: String) -> String {
        let lower = raw.lowercased()
        if lower.hasPrefix("um") { return "um" }
        if lower.hasPrefix("uh") { return "uh" }
        if lower.hasPrefix("erm") { return "erm" }
        if lower.hasPrefix("er") { return "er" }
        if lower.hasPrefix("ah") { return "ah" }
        if lower.hasPrefix("hm") { return "hmm" }
        return lower
    }

    private static func detectFalseStarts(in text: String) -> [SpeechMarkerMatch] {
        let ns = text as NSString
        let range = NSRange(location: 0, length: ns.length)
        var results: [(Int, SpeechMarkerMatch)] = []
        var coveredRanges: [NSRange] = []

        for regex in [interruptedRestartRegex, selfRepairRegex, repeatedWordRegex] {
            for hit in regex.matches(in: text, range: range) {
                let overlapped = coveredRanges.contains { NSIntersectionRange($0, hit.range).length > 0 }
                if overlapped { continue }
                coveredRanges.append(hit.range)
                let raw = ns.substring(with: hit.range)
                results.append((hit.range.location, SpeechMarkerMatch(kind: .falseStart(raw), matchedText: raw)))
            }
        }
        return results.sorted { $0.0 < $1.0 }.map(\.1)
    }

    private static func detectKeywords(_ words: [String], in text: String) -> [SpeechMarkerMatch] {
        let ns = text as NSString
        let range = NSRange(location: 0, length: ns.length)
        var results: [(Int, SpeechMarkerMatch)] = []
        for word in words {
            let trimmed = word.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty else { continue }
            let escaped = NSRegularExpression.escapedPattern(for: trimmed)
            guard let regex = try? NSRegularExpression(pattern: "\\b\(escaped)\\b", options: [.caseInsensitive]) else { continue }
            for hit in regex.matches(in: text, range: range) {
                let raw = ns.substring(with: hit.range)
                results.append((hit.range.location, SpeechMarkerMatch(kind: .keyword(trimmed), matchedText: raw)))
            }
        }
        return results.sorted { $0.0 < $1.0 }.map(\.1)
    }

    private static func detectRegex(_ pattern: String, in text: String) -> [SpeechMarkerMatch] {
        guard !pattern.isEmpty,
              let regex = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]) else { return [] }
        let ns = text as NSString
        let range = NSRange(location: 0, length: ns.length)
        return regex.matches(in: text, range: range).map { hit in
            let raw = ns.substring(with: hit.range)
            return SpeechMarkerMatch(kind: .pattern(raw), matchedText: raw)
        }
    }
}

enum MarkerPlacement: Hashable, Codable, Equatable {
    case aboveSpeaker(String)
    case aboveTile(String)
    case topOverlay
    case custom(label: String)

    var label: String {
        switch self {
        case .aboveSpeaker(let speaker): return "Above \(speaker)"
        case .aboveTile(let tile): return "Above \(tile)"
        case .topOverlay: return "Top overlay"
        case .custom(let label): return label
        }
    }
}

struct SpeechUtterance: Equatable {
    let id: UUID
    let text: String
    let speaker: String?
    let isFinal: Bool
    let isMediaPlayback: Bool
    let isAssistantSpeech: Bool
    let timestamp: TimeInterval

    init(
        id: UUID = UUID(),
        text: String,
        speaker: String? = nil,
        isFinal: Bool = true,
        isMediaPlayback: Bool = false,
        isAssistantSpeech: Bool = false,
        timestamp: TimeInterval = 0
    ) {
        self.id = id
        self.text = text
        self.speaker = speaker
        self.isFinal = isFinal
        self.isMediaPlayback = isMediaPlayback
        self.isAssistantSpeech = isAssistantSpeech
        self.timestamp = timestamp
    }
}

struct SpeechMarkerRule: Identifiable, Codable, Equatable {
    var id: UUID
    var label: String
    var condition: SpeechMarkerCondition
    var targetSpeaker: String?
    var placement: MarkerPlacement
    var scope: RuleScope
    var enabled: Bool
    var totalHits: Int
    var lastBadge: String?

    init(
        id: UUID = UUID(),
        label: String = "Speech markers",
        condition: SpeechMarkerCondition = .fillerOrFalseStart,
        targetSpeaker: String? = nil,
        placement: MarkerPlacement = .topOverlay,
        scope: RuleScope = .session,
        enabled: Bool = true,
        totalHits: Int = 0,
        lastBadge: String? = nil
    ) {
        self.id = id
        self.label = label
        self.condition = condition
        self.targetSpeaker = targetSpeaker
        self.placement = placement
        self.scope = scope
        self.enabled = enabled
        self.totalHits = totalHits
        self.lastBadge = lastBadge
    }

    func matchesSpeaker(_ speaker: String?) -> Bool {
        guard let target = targetSpeaker, !RuleTrigger.normalized(target).isEmpty else { return true }
        let normalizedTarget = RuleTrigger.normalized(target)
        if ["me", "my", "myself", "speaker", "user"].contains(normalizedTarget) {
            // Self-referential speaker target matches attributed self or unattributed mic input.
            guard let speaker else { return true }
            let normalizedSpeaker = RuleTrigger.normalized(speaker)
            return normalizedSpeaker.isEmpty || ["me", "user", "self"].contains(normalizedSpeaker)
        }
        guard let speaker else { return false }
        return RuleTrigger.normalized(speaker) == normalizedTarget
    }

    func toRule() -> Rule {
        Rule(
            id: id,
            trigger: .instruction,
            task: "Mark \(condition.label.lowercased()) (\(placement.label))",
            enabled: enabled,
            scope: scope,
            speechCondition: condition,
            markerPlacement: placement
        )
    }

    init?(from rule: Rule) {
        guard let condition = rule.speechCondition else { return nil }
        self.id = rule.id
        self.label = rule.task
        self.condition = condition
        self.targetSpeaker = nil
        self.placement = rule.markerPlacement ?? .topOverlay
        self.scope = rule.scope
        self.enabled = rule.enabled
        self.totalHits = 0
        self.lastBadge = nil
    }
}

struct SpeechMarkerHit: Identifiable, Equatable {
    let id: UUID
    let ruleID: UUID
    let ruleLabel: String
    let matches: [SpeechMarkerMatch]
    let badgeText: String
    let count: Int
    let placement: MarkerPlacement
    let speaker: String?
    let utteranceID: UUID
    let timestamp: TimeInterval

    static func formatBadge(for matches: [SpeechMarkerMatch]) -> String {
        var fillerCounts: [String: Int] = [:]
        var fillerOrder: [String] = []
        var falseStartCount = 0
        var otherLabels: [String] = []

        for match in matches {
            switch match.kind {
            case .filler(let word):
                let key = word.lowercased()
                if fillerCounts[key] == nil { fillerOrder.append(key) }
                fillerCounts[key, default: 0] += 1
            case .falseStart:
                falseStartCount += 1
            case .keyword(let word):
                otherLabels.append(word.uppercased())
            case .pattern(let text):
                otherLabels.append(text.uppercased())
            }
        }

        var parts: [String] = []
        for filler in fillerOrder {
            let count = fillerCounts[filler, default: 1]
            if count > 1 {
                let titled = filler.prefix(1).uppercased() + filler.dropFirst()
                parts.append("\(titled) ×\(count)")
            } else {
                parts.append(filler.uppercased())
            }
        }
        if falseStartCount > 0 {
            parts.append(falseStartCount > 1 ? "false start ×\(falseStartCount)" : "false start")
        }
        parts.append(contentsOf: otherLabels)
        return parts.joined(separator: " · ")
    }
}

@MainActor
final class SpeechMarkerEngine: ObservableObject {
    static let shared = SpeechMarkerEngine()

    @Published private(set) var rules: [SpeechMarkerRule] = []
    @Published private(set) var activeMarkers: [UUID: SpeechMarkerHit] = [:]
    @Published private(set) var history: [SpeechMarkerHit] = []

    // Prevents reentrant double-counting when streaming partial transcripts revise the same utterance.
    private var processedCounts: [String: Int] = [:]

    init(rules: [SpeechMarkerRule] = []) {
        self.rules = rules
    }

    @discardableResult
    func addRule(_ rule: SpeechMarkerRule) -> SpeechMarkerRule {
        if let index = rules.firstIndex(where: { $0.id == rule.id }) {
            rules[index] = rule
        } else {
            rules.append(rule)
        }
        return rule
    }

    func setEnabled(_ enabled: Bool, for id: UUID) {
        guard let index = rules.firstIndex(where: { $0.id == id }) else { return }
        rules[index].enabled = enabled
    }

    func pause(id: UUID) { setEnabled(false, for: id) }
    func resume(id: UUID) { setEnabled(true, for: id) }

    func remove(id: UUID) {
        rules.removeAll { $0.id == id }
        activeMarkers.removeValue(forKey: id)
        processedCounts = processedCounts.filter { !$0.key.hasPrefix(id.uuidString) }
    }

    func stopAll(scope: RuleScope? = nil) {
        if let scope {
            let removedIDs = Set(rules.filter { $0.scope == scope }.map(\.id))
            rules.removeAll { removedIDs.contains($0.id) }
            for id in removedIDs { activeMarkers.removeValue(forKey: id) }
        } else {
            rules.removeAll()
            activeMarkers.removeAll()
            processedCounts.removeAll()
        }
    }

    @discardableResult
    func reposition(ruleID: UUID? = nil, placement: MarkerPlacement) -> Bool {
        let targetIndex: Int?
        if let ruleID {
            targetIndex = rules.firstIndex(where: { $0.id == ruleID })
        } else {
            targetIndex = rules.lastIndex(where: { $0.enabled }) ?? rules.indices.last
        }
        guard let index = targetIndex else { return false }
        rules[index].placement = placement
        let id = rules[index].id
        if let existing = activeMarkers[id] {
            activeMarkers[id] = SpeechMarkerHit(
                id: UUID(),
                ruleID: existing.ruleID,
                ruleLabel: existing.ruleLabel,
                matches: existing.matches,
                badgeText: existing.badgeText,
                count: existing.count,
                placement: placement,
                speaker: existing.speaker,
                utteranceID: existing.utteranceID,
                timestamp: existing.timestamp
            )
        }
        return true
    }

    /// Evaluates an utterance against all enabled speech-marker rules simultaneously.
    /// Suppresses false positives from media playback or assistant speech output.
    @discardableResult
    func evaluate(_ utterance: SpeechUtterance) -> [SpeechMarkerHit] {
        guard !utterance.isMediaPlayback, !utterance.isAssistantSpeech else { return [] }
        var emitted: [SpeechMarkerHit] = []

        for index in rules.indices {
            guard rules[index].enabled else { continue }
            guard rules[index].matchesSpeaker(utterance.speaker) else { continue }
            let allMatches = rules[index].condition.matches(in: utterance.text)
            guard !allMatches.isEmpty else { continue }

            let key = "\(rules[index].id.uuidString):\(utterance.id.uuidString)"
            let previousCount = processedCounts[key, default: 0]
            guard allMatches.count > previousCount else { continue }

            let delta = allMatches.count - previousCount
            processedCounts[key] = allMatches.count
            rules[index].totalHits += delta
            let badge = SpeechMarkerHit.formatBadge(for: allMatches)
            rules[index].lastBadge = badge

            let hit = SpeechMarkerHit(
                id: UUID(),
                ruleID: rules[index].id,
                ruleLabel: rules[index].label,
                matches: allMatches,
                badgeText: badge,
                count: allMatches.count,
                placement: rules[index].placement,
                speaker: utterance.speaker,
                utteranceID: utterance.id,
                timestamp: utterance.timestamp
            )
            activeMarkers[rules[index].id] = hit
            history.append(hit)
            emitted.append(hit)
        }

        return emitted
    }

    func resetCounts() {
        for index in rules.indices {
            rules[index].totalHits = 0
            rules[index].lastBadge = nil
        }
        activeMarkers.removeAll()
        history.removeAll()
        processedCounts.removeAll()
    }
}
