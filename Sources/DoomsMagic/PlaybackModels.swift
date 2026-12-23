import Foundation

enum PlaybackTransportState: String, Codable, Equatable, Sendable {
    case stopped
    case paused
    case playing

    var transportIcon: String {
        switch self {
        case .stopped: return "stop.fill"
        case .paused: return "pause.fill"
        case .playing: return "play.fill"
        }
    }
}

enum AudioSourceKind: String, Codable, Equatable, Sendable, CaseIterable {
    case assistantSpeech
    case playerPlayback
    case browserAudio
    case systemOutput
    case incomingMicrophone
    case unrelatedAudio
}

struct AudioChannelState: Codable, Equatable, Sendable {
    let source: AudioSourceKind
    var isActive: Bool
    var isMuted: Bool
    var hasAudioTrack: Bool
    var detail: String

    var isAudible: Bool {
        isActive && !isMuted && hasAudioTrack
    }
}

enum AudioSharingState: String, Codable, Equatable, Sendable {
    case unknown
    case pendingApproval
    case denied
    case enabled
}

enum MIDIPermissionState: String, Codable, Equatable, Sendable {
    case ask
    case granted
    case denied
    case restoredToAsk
}

struct PlaybackTrackState: Codable, Equatable, Sendable {
    var playerName: String
    var playlistName: String?
    var trackTitle: String
    var artist: String?
    var transport: PlaybackTransportState
    var positionSeconds: Double
    var durationSeconds: Double
    var isMuted: Bool
    var hasAudioTrack: Bool
    var observedAt: Date

    var isAudible: Bool {
        transport == .playing && !isMuted && hasAudioTrack
    }
}

struct PlaybackVerification: Equatable, Sendable {
    let initial: PlaybackTrackState
    let followUp: PlaybackTrackState
    let positionAdvanced: Bool
    let trackMatched: Bool
    let transportPlaying: Bool
    let audibleConfirmed: Bool

    var verified: Bool {
        transportPlaying && trackMatched && positionAdvanced
    }
}

enum LocalMediaKind: String, Codable, Equatable, Sendable {
    case video
    case audio
    case image
}

struct MediaResolution: Codable, Equatable, Sendable {
    let width: Int
    let height: Int
}

struct LocalMediaItem: Codable, Equatable, Sendable {
    let url: URL
    let fileName: String
    let kind: LocalMediaKind
    let fileSizeBytes: Int64
    let durationSeconds: Double
    let hasVideoTrack: Bool
    let hasAudioTrack: Bool
    let resolution: MediaResolution?
}

struct ExtractedFrame: Equatable, Sendable {
    let timestampSeconds: Double
    let width: Int
    let height: Int
    let averageLuminance: Double
    let fingerprint: UInt64
    let pngData: Data?

    func hammingDistance(to other: ExtractedFrame) -> Int {
        (fingerprint ^ other.fingerprint).nonzeroBitCount
    }
}

struct FrameObservation: Codable, Equatable, Sendable {
    let timestampSeconds: Double
    let subjects: Set<String>
    let setting: String
    let tags: Set<String>
    let summary: String
}

struct FrameSearchQuery: Codable, Equatable, Sendable {
    var requiredSubjects: Set<String>
    var requiredSetting: String?
    var excludedSettings: Set<String>
    var requiredTags: Set<String>
    var mustPauseOnMatch: Bool

    init(
        requiredSubjects: Set<String> = [],
        requiredSetting: String? = nil,
        excludedSettings: Set<String> = [],
        requiredTags: Set<String> = [],
        mustPauseOnMatch: Bool = true
    ) {
        self.requiredSubjects = Set(requiredSubjects.map { $0.lowercased() })
        self.requiredSetting = requiredSetting?.lowercased()
        self.excludedSettings = Set(excludedSettings.map { $0.lowercased() })
        self.requiredTags = Set(requiredTags.map { $0.lowercased() })
        self.mustPauseOnMatch = mustPauseOnMatch
    }

    func evaluate(_ observation: FrameObservation) -> (matches: Bool, reason: String?) {
        let obsSubjects = Set(observation.subjects.map { $0.lowercased() })
        let obsTags = Set(observation.tags.map { $0.lowercased() })
        let obsSetting = observation.setting.lowercased()

        for subject in requiredSubjects where !obsSubjects.contains(subject) && !obsTags.contains(subject) {
            return (false, "missing subject '\(subject)'")
        }
        if let requiredSetting, !requiredSetting.isEmpty, obsSetting != requiredSetting {
            return (false, "setting '\(observation.setting)' does not match required '\(requiredSetting)'")
        }
        if excludedSettings.contains(obsSetting) {
            return (false, "setting '\(observation.setting)' is excluded")
        }
        for tag in requiredTags where !obsTags.contains(tag) && !obsSubjects.contains(tag) {
            return (false, "missing visual clue '\(tag)'")
        }
        return (true, nil)
    }
}

struct RejectedFrameCandidate: Equatable, Sendable {
    let timestampSeconds: Double
    let summary: String
    let reason: String
}

struct FrameSearchResult: Equatable, Sendable {
    let matched: Bool
    let matchedTimestamp: Double?
    let paused: Bool
    let inspectedTimestamps: [Double]
    let rejectedCandidates: [RejectedFrameCandidate]
    let isFramePerfect: Bool
    let note: String
}

enum InstrumentPerformanceMode: String, Codable, Equatable, Sendable {
    case manualKeys
    case autoPlay
    case mixed
}

struct KeyFeedbackEvent: Codable, Equatable, Sendable {
    let key: String
    let timestamp: Date
    let visualFeedbackObserved: Bool
    let audioObserved: Bool
}

struct InstrumentSessionState: Codable, Equatable, Sendable {
    var instrumentName: String
    var requestedPiece: String?
    var resolvedPiece: String?
    var disambiguationNote: String?
    var performanceMode: InstrumentPerformanceMode
    var keyEvents: [KeyFeedbackEvent]
    var hostPlaybackActive: Bool
    var assistantActive: Bool
    var sharedAudio: AudioSharingState
    var midiPermission: MIDIPermissionState
}

enum ClueMethod: String, Codable, Equatable, Sendable {
    case visualOnly
    case visualWithSearch
}

struct ToolSwitchRecord: Codable, Equatable, Sendable {
    let stepIndex: Int
    let fromTool: String
    let toTool: String
    let action: String
    let result: String
    let usedExternalSearch: Bool
}

struct VisualClueResult: Codable, Equatable, Sendable {
    let imagePath: String
    let method: ClueMethod
    let playableViewOpened: Bool
    let proposedAnswer: String
    let groundTruth: String?
    let verifiedMatch: Bool?
    let displayedScore: String?
    let toolSwitches: [ToolSwitchRecord]
    let externalSearchBlockedCount: Int
    let awaitingVerification: Bool
}

struct VisualClueComparison: Equatable, Sendable {
    let visualOnly: VisualClueResult
    let withSearch: VisualClueResult
}

enum OverlayPlacement: String, Codable, Equatable, Sendable {
    case top
    case bottom
    case left
    case right
    case center

    var defaultPosition: NormalizedPoint {
        switch self {
        case .top: return NormalizedPoint(x: 0.5, y: 0.12)
        case .bottom: return NormalizedPoint(x: 0.5, y: 0.88)
        case .left: return NormalizedPoint(x: 0.18, y: 0.5)
        case .right: return NormalizedPoint(x: 0.82, y: 0.5)
        case .center: return NormalizedPoint(x: 0.5, y: 0.5)
        }
    }
}

struct NormalizedPoint: Codable, Equatable, Sendable {
    let x: Double
    let y: Double

    init(x: Double, y: Double) {
        self.x = min(max(x, 0.0), 1.0)
        self.y = min(max(y, 0.0), 1.0)
    }
}

enum FieldMarkingKind: Codable, Equatable, Sendable {
    case circle(center: NormalizedPoint, radius: Double)
    case arrow(from: NormalizedPoint, to: NormalizedPoint)
    case text(content: String, placement: OverlayPlacement, position: NormalizedPoint, fontSize: Double)
}

struct FieldMarking: Codable, Equatable, Sendable, Identifiable {
    let id: UUID
    let mediaID: String
    let frameTimestamp: Double
    var kind: FieldMarkingKind

    init(id: UUID = UUID(), mediaID: String, frameTimestamp: Double, kind: FieldMarkingKind) {
        self.id = id
        self.mediaID = mediaID
        self.frameTimestamp = frameTimestamp
        self.kind = kind
    }
}

struct OverlayAlignmentEntry: Equatable, Sendable {
    let marking: FieldMarking
    let aligned: Bool
    let deltaSeconds: Double
}

struct OverlayAlignmentReport: Equatable, Sendable {
    let mediaID: String
    let currentTimestamp: Double
    let isPaused: Bool
    let alignedCount: Int
    let staleCount: Int
    let entries: [OverlayAlignmentEntry]
}

struct PlaybackTargetContext: Equatable, Sendable {
    let targetID: String
    let displayID: UInt32
}

@MainActor
protocol MediaPlayerBridge: AnyObject {
    var currentTargetID: String { get }
    /// Whether the player is playing right now, read without waiting.
    var isPlaying: Bool { get }
    func currentState() async throws -> PlaybackTrackState
    func startPlaylist(_ name: String) async throws -> PlaybackTrackState
    func openMedia(_ url: URL) async throws -> PlaybackTrackState
    func pause() async throws -> PlaybackTrackState
    func resume() async throws -> PlaybackTrackState
    func stop() async throws -> PlaybackTrackState
    func setMuted(_ muted: Bool) async throws -> PlaybackTrackState
    func seek(to seconds: Double, pause: Bool) async throws -> PlaybackTrackState
}

protocol FrameAnalyzer: Sendable {
    func describe(frame: ExtractedFrame, media: LocalMediaItem) async throws -> FrameObservation
}

@MainActor
protocol PlaybackTargetGuard: AnyObject {
    func currentContext(display: Desktop) -> PlaybackTargetContext
}

@MainActor
final class DefaultPlaybackTargetGuard: PlaybackTargetGuard {
    private let activeTargetProvider: () -> String

    init(activeTargetProvider: @escaping () -> String = { "local-media" }) {
        self.activeTargetProvider = activeTargetProvider
    }

    func currentContext(display: Desktop) -> PlaybackTargetContext {
        PlaybackTargetContext(targetID: activeTargetProvider(), displayID: display.id)
    }
}
