// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "PrinterShare",
    platforms: [.macOS(.v14)],
    products: [
        .executable(name: "PrinterShare", targets: ["PrinterShare"]),
    ],
    targets: [
        // UI-free logic: API client with certificate pinning, models, page ranges, Keychain, persistence.
        .target(name: "PrinterShareCore"),
        // SwiftUI menu-bar app.
        .executableTarget(name: "PrinterShare", dependencies: ["PrinterShareCore"]),
        .testTarget(name: "PrinterShareCoreTests", dependencies: ["PrinterShareCore"]),
    ]
)
