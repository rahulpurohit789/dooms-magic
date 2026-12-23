import SwiftUI

struct RulesView: View {
    enum SectionTab: String, CaseIterable {
        case rules = "Rules & Preferences"
        case memory = "Memory"
    }

    enum RuleFilter: String, CaseIterable {
        case all = "All"
        case preferences = "Preferences"
        case triggers = "Triggers"
        case speechMarkers = "Speech Markers"
    }

    @ObservedObject var session: Session
    @ObservedObject var memory: TaskMemoryStore
    @ObservedObject var markers: SpeechMarkerEngine

    @State private var tab: SectionTab = .rules
    @State private var filter: RuleFilter = .all
    @State private var draft = Rule(trigger: .instruction, task: "")
    @State private var markerConditionChoice: Int = 0 // 0 = none, 1 = filler+falseStart, 2 = fillers, 3 = falseStarts
    @State private var markerAnchorText: String = "my head"

    @MainActor
    init(
        session: Session,
        memory: TaskMemoryStore? = nil,
        markers: SpeechMarkerEngine? = nil
    ) {
        self.session = session
        self.memory = memory ?? .shared
        self.markers = markers ?? .shared
    }

    private var trigger: Binding<RuleTrigger> {
        Binding(get: {
            switch draft.trigger {
            case .phrase: return .phrase("")
            case .application: return .application("")
            default: return draft.trigger
            }
        }, set: {
            draft.trigger = $0
            if $0 != .instruction {
                markerConditionChoice = 0
                draft.speechCondition = nil
                draft.markerPlacement = nil
            }
        })
    }

    private var detail: Binding<String> {
        Binding(get: {
            switch draft.trigger {
            case .phrase(let name), .application(let name): return name
            default: return ""
            }
        }, set: { value in
            if case .phrase = draft.trigger { draft.trigger = .phrase(value) }
            else { draft.trigger = .application(value) }
        })
    }

    private var scopeSelection: Binding<Bool> {
        Binding(
            get: { draft.scope.isPersistent },
            set: { draft.scope = $0 ? .durable : .session }
        )
    }

    private var filteredRules: [Rule] {
        session.rules.filter { rule in
            switch filter {
            case .all: return true
            case .preferences: return rule.trigger == .instruction && !rule.isSpeechMarker
            case .triggers: return rule.trigger != .instruction
            case .speechMarkers: return rule.isSpeechMarker
            }
        }
    }

    private var conflicts: [RuleConflict] {
        RuleConflictDetector.detect(in: session.rules)
    }

    private var canSave: Bool {
        if markerConditionChoice > 0 { return true }
        guard !draft.task.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return false }
        switch draft.trigger {
        case .phrase, .application: return !RuleTrigger.normalized(detail.wrappedValue).isEmpty
        default: return true
        }
    }

    private var saveTitle: String {
        if session.rules.contains(where: { $0.id != draft.id && $0.trigger.matches(draft.trigger) &&
            (draft.trigger != .instruction || $0.task == draft.task) }) { return "Replace Rule" }
        return session.rules.contains { $0.id == draft.id } ? "Save Changes" : "Add Rule"
    }

    private func reset() {
        draft = Rule(trigger: .instruction, task: "")
        markerConditionChoice = 0
        markerAnchorText = "my head"
    }

    private func loadForEditing(_ rule: Rule) {
        draft = rule
        switch rule.speechCondition {
        case .fillerOrFalseStart: markerConditionChoice = 1
        case .fillerWords: markerConditionChoice = 2
        case .falseStarts: markerConditionChoice = 3
        default: markerConditionChoice = 0
        }
        if let placement = rule.markerPlacement {
            switch placement {
            case .aboveSpeaker(let s): markerAnchorText = s
            case .aboveTile(let t): markerAnchorText = t
            case .custom(let label): markerAnchorText = label
            case .topOverlay: markerAnchorText = "top"
            }
        }
    }

    private func saveDraft() {
        var toSave = draft
        if toSave.trigger == .instruction, markerConditionChoice > 0 {
            let condition: SpeechMarkerCondition
            switch markerConditionChoice {
            case 1: condition = .fillerOrFalseStart
            case 2: condition = .fillerWords
            default: condition = .falseStarts
            }
            let anchor = markerAnchorText.trimmingCharacters(in: .whitespacesAndNewlines)
            let placement: MarkerPlacement = anchor.isEmpty
                ? .topOverlay
                : (anchor.lowercased().contains("tile") ? .aboveTile(anchor) : .aboveSpeaker(anchor))
            toSave.speechCondition = condition
            toSave.markerPlacement = placement
            if toSave.task.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                toSave.task = "Mark \(condition.label.lowercased()) (\(placement.label))"
            }
            if let markerRule = SpeechMarkerRule(from: toSave) {
                markers.addRule(markerRule)
            }
        } else {
            toSave.speechCondition = nil
            toSave.markerPlacement = nil
            toSave.task = toSave.task.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        session.saveRule(toSave)
        reset()
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Text(tab == .rules ? "Rules & Preferences" : "Memory")
                    .font(.title2.bold())
                Spacer()
                Picker("", selection: $tab) {
                    ForEach(SectionTab.allCases, id: \.self) { section in
                        Text(section.rawValue).tag(section)
                    }
                }
                .pickerStyle(.segmented)
                .frame(width: 240)
            }

            if tab == .rules {
                rulesTab
            } else {
                memoryTab
            }
        }
        .textFieldStyle(.roundedBorder)
        .padding(22)
        .frame(width: 580, height: 560)
    }

    @ViewBuilder
    private var rulesTab: some View {
        HStack {
            Picker("Filter", selection: $filter) {
                ForEach(RuleFilter.allCases, id: \.self) { kind in
                    Text(kind.rawValue).tag(kind)
                }
            }
            .labelsHidden()
            .pickerStyle(.segmented)
            Spacer()
            Button("New Rule", systemImage: "plus", action: reset)
        }

        if !conflicts.isEmpty {
            VStack(alignment: .leading, spacing: 4) {
                Label("\(conflicts.count) conflicting rule\(conflicts.count == 1 ? "" : "s") detected",
                      systemImage: "exclamationmark.triangle.fill")
                    .font(.caption.bold())
                    .foregroundStyle(.orange)
                ForEach(conflicts.prefix(2)) { conflict in
                    Text(conflict.reason)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Color.orange.opacity(0.1), in: RoundedRectangle(cornerRadius: 8))
        }

        List(filteredRules) { rule in
            HStack(spacing: 12) {
                Toggle("Enabled", isOn: Binding(get: { rule.enabled }, set: { enabled in
                    var updated = rule
                    updated.enabled = enabled
                    if draft.id == rule.id { draft.enabled = enabled }
                    markers.setEnabled(enabled, for: rule.id)
                    session.saveRule(updated)
                })).labelsHidden().toggleStyle(.switch).controlSize(.small)
                VStack(alignment: .leading, spacing: 3) {
                    HStack(spacing: 6) {
                        Text(rule.isSpeechMarker ? "Speech marker" : rule.trigger.label)
                            .foregroundStyle(.secondary)
                            .font(.caption)
                        Text(rule.scope.label)
                            .font(.caption2)
                            .padding(.horizontal, 5)
                            .padding(.vertical, 1)
                            .background(Color.secondary.opacity(0.15), in: Capsule())
                        if let placement = rule.markerPlacement {
                            Text(placement.label)
                                .font(.caption2)
                                .foregroundStyle(.secondary)
                        }
                    }
                    Text(rule.task).lineLimit(2).help(rule.task)
                }
                Spacer()
                Button("Edit") { loadForEditing(rule) }
                Button {
                    if draft.id == rule.id { reset() }
                    markers.remove(id: rule.id)
                    session.removeRule(rule)
                } label: { Image(systemName: "trash") }.accessibilityLabel("Delete rule")
            }
            .padding(.vertical, 4)
            .buttonStyle(.borderless)
        }
        .overlay {
            if filteredRules.isEmpty {
                ContentUnavailableView("No saved rules", systemImage: "slider.horizontal.3",
                    description: Text("Add a custom instruction, shortcut, or speech marker below."))
            }
        }
        .clipShape(RoundedRectangle(cornerRadius: 10))

        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Picker("When", selection: trigger) {
                    Text("Custom instruction (each request)").tag(RuleTrigger.instruction)
                    Text("I say or type").tag(RuleTrigger.phrase(""))
                    Text("I switch to an app").tag(RuleTrigger.application(""))
                    ForEach(SoundCue.allCases, id: \.self) { cue in
                        Text("I \(cue.name)").tag(RuleTrigger.sound(cue))
                    }
                }
                Picker("Scope", selection: scopeSelection) {
                    Text("Durable").tag(true)
                    Text("This session").tag(false)
                }
                .frame(width: 170)
            }

            switch draft.trigger {
            case .phrase:
                TextField("Exact phrase, e.g. focus mode", text: detail)
            case .application:
                TextField("App name or bundle ID, e.g. TextEdit", text: detail)
            case .instruction:
                HStack {
                    Picker("Speech marker", selection: $markerConditionChoice) {
                        Text("Standard preference").tag(0)
                        Text("Mark false starts & fillers").tag(1)
                        Text("Mark filler words").tag(2)
                        Text("Mark false starts").tag(3)
                    }
                    if markerConditionChoice > 0 {
                        TextField("Placement (e.g. Alex, left tile)", text: $markerAnchorText)
                            .frame(width: 180)
                    }
                }
            case .sound:
                Text("Start Listening to detect this sound on your Mac.")
                    .font(.callout).foregroundStyle(.secondary)
            }

            TextField(
                draft.trigger == .instruction
                    ? "Use Apple Mail for email."
                    : "What should Doom's Magic do?",
                text: $draft.task,
                axis: .vertical
            )
            .lineLimit(2...4)

            HStack {
                Text(draft.scope.isPersistent
                     ? "Saved across restarts."
                     : "Active only until Doom's Magic restarts or session rules are cleared.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Spacer()
                Button(saveTitle, action: saveDraft)
                    .keyboardShortcut(.defaultAction)
                    .disabled(!canSave)
            }
        }
    }

    @ViewBuilder
    private var memoryTab: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Retained task state (scores, drafts, and session context) stays separate from your durable preferences and clears on restart.")
                .font(.callout)
                .foregroundStyle(.secondary)

            List {
                if !memory.items.isEmpty {
                    Section("Retained Task State") {
                        ForEach(memory.items) { item in
                            HStack {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(item.key).font(.body.weight(.medium))
                                    Text("\(item.kind.label) · Round \(item.round) · \(item.taskID)")
                                        .font(.caption)
                                        .foregroundStyle(.secondary)
                                }
                                Spacer()
                                Text(item.value)
                                    .font(.body.monospacedDigit())
                                    .foregroundStyle(.secondary)
                            }
                        }
                    }
                }

                if !markers.activeMarkers.isEmpty {
                    Section("Active Speech Markers") {
                        ForEach(Array(markers.activeMarkers.values)) { hit in
                            HStack {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(hit.badgeText).font(.body.bold())
                                    Text(hit.placement.label)
                                        .font(.caption)
                                        .foregroundStyle(.secondary)
                                }
                                Spacer()
                                Text("×\(hit.count)")
                                    .font(.caption.monospacedDigit())
                                    .foregroundStyle(.secondary)
                            }
                        }
                    }
                }
            }
            .overlay {
                if memory.isEmpty && markers.activeMarkers.isEmpty {
                    ContentUnavailableView(
                        "No retained session memory",
                        systemImage: "brain",
                        description: Text("Scores, temporary drafts, and live markers for active tasks appear here.")
                    )
                }
            }
            .clipShape(RoundedRectangle(cornerRadius: 10))

            HStack {
                Text("Durable preferences in Rules & Preferences are preserved when resetting memory.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Spacer()
                Button("Reset Doom's Magic’s memory", role: .destructive) {
                    memory.resetMemory()
                    markers.resetCounts()
                }
                .disabled(memory.isEmpty && markers.activeMarkers.isEmpty)
            }
        }
    }
}
