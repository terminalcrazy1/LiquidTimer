// Package.swift — SPM manifest for LiquidTimer (iOS 26, Liquid Glass)
// swift-tools-version:6.0
// To build on a Mac: swift package resolve && swift build

import PackageDescription

let package = Package(
    name: "LiquidTimer",
    platforms: [
        .iOS("26.0"),
        .macOS("26.0")
    ],
    products: [
        .executable(name: "LiquidTimer", targets: ["LiquidTimer"])
    ],
    targets: [
        .target(
            name: "LiquidTimer",
            path: "Sources/LiquidTimer"
        )
    ]
)