// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "PowerXSS",
    platforms: [
        .macOS(.v14)
    ],
    products: [
        .executable(name: "PowerXSS", targets: ["PowerXSS"])
    ],
    targets: [
        .target(
            name: "PowerUIBridge",
            path: "Sources/PowerUIBridge",
            publicHeadersPath: "include",
            cSettings: [
                .unsafeFlags(["-fobjc-arc"])
            ]
        ),
        .executableTarget(
            name: "PowerXSS",
            dependencies: ["PowerUIBridge"],
            path: "Sources/PowerXSS",
            swiftSettings: [
                .swiftLanguageMode(.v5)
            ],
            linkerSettings: [
                .linkedFramework("SwiftUI"),
                .linkedFramework("AppKit"),
                .linkedFramework("IOKit"),
                .linkedFramework("AppIntents"),
                .linkedFramework("ServiceManagement"),
                .linkedLibrary("sqlite3")
            ]
        )
    ]
)
