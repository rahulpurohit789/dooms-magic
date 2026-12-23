// swift-tools-version: 5.10
import PackageDescription

let package = Package(
    name: "DoomsMagic",
    platforms: [.macOS(.v14)],
    targets: [
        .executableTarget(name: "DoomsMagic"),
        .testTarget(name: "DoomsMagicTests", dependencies: ["DoomsMagic"])
    ]
)
