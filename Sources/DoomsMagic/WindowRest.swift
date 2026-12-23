import CoreGraphics

/// macOS slides a window into place after its app comes to the front: across from a full-screen space, or up from the
/// Stage Manager strip. That takes up to about a second. A place read meanwhile is wrong by the time a click gets there.
enum WindowRest {
    /// The last steps of the slide are a point or so, which moves no control out from under a click.
    static let tolerance: CGFloat = 2

    static func same(_ first: CGRect, _ second: CGRect) -> Bool {
        abs(first.minX - second.minX) <= tolerance && abs(first.minY - second.minY) <= tolerance
            && abs(first.maxX - second.maxX) <= tolerance && abs(first.maxY - second.maxY) <= tolerance
    }

    /// Returns once the window has stayed in one place for `rest`, or at the deadline. True when it came to rest.
    @MainActor
    @discardableResult
    static func wait(rest: Duration = .milliseconds(150), poll: Duration = .milliseconds(30),
                     timeout: Duration = .milliseconds(1500), frame: @MainActor () -> CGRect?) async throws -> Bool {
        let deadline = ContinuousClock.now + timeout
        var place = frame()
        var since = ContinuousClock.now
        while ContinuousClock.now < deadline {
            try await Task.sleep(for: poll)
            let next = frame()
            if let place, let next, same(place, next) {
                if ContinuousClock.now - since >= rest { return true }
            } else {
                place = next
                since = .now
            }
        }
        return false
    }
}
