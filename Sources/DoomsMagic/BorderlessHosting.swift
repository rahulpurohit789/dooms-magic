import AppKit
import SwiftUI

/// Hosting views for borderless panels. The app sizes these panels itself, so the hosting
/// view must never resize its window or react to safe-area insets: on macOS 26 a window
/// resize from SwiftUI during layout changes the safe-area corner insets, which asks for
/// another constraints pass inside the same display cycle, and AppKit throws.
@MainActor
enum BorderlessHosting {
    static func view<Content: View>(_ root: Content) -> NSHostingView<some View> {
        let view = NSHostingView(rootView: root.ignoresSafeArea())
        configure(view)
        return view
    }

    static func configure<Content: View>(_ view: NSHostingView<Content>) {
        view.sizingOptions = []
        view.safeAreaRegions = []
    }
}
