import AppKit

/// Observe a small set of local changes without taking a screenshot or
/// forwarding the contents of an accessibility tree to a model.
struct ControlObservation: Equatable {
    private let app: pid_t
    private let window: WindowState?
    private let value: String?
    private let enabled: Bool?
    private let expanded: Bool?
    private let selected: Bool?

    init(_ control: NativeControl, workspace: Workspace) {
        app = workspace.front
        window = workspace.windows.first { $0.pid == workspace.front }
        var result: CFArray?
        let attributes = [kAXValueAttribute, kAXEnabledAttribute, kAXExpandedAttribute, kAXSelectedAttribute]
        AXUIElementCopyMultipleAttributeValues(control.element, attributes as CFArray, [], &result)
        let values = result as? [Any] ?? []
        value = values.count > 0 ? values[0] as? String : nil
        enabled = values.count > 1 ? values[1] as? Bool : nil
        expanded = values.count > 2 ? values[2] as? Bool : nil
        selected = values.count > 3 ? values[3] as? Bool : nil
    }
}
