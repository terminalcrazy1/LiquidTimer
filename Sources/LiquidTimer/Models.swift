// Models.swift — Data models for LiquidTimer (iOS 26, Liquid Glass)
// TODO: Confirm iOS 26 Liquid Glass API signatures on a Mac

import Foundation
import SwiftUI

/// A reusable timer limit definition (name, duration in seconds, associated accent color).
struct IdentifiableString: Identifiable, Hashable {
    let id = UUID()
    let value: String
}

struct Limit: Identifiable, Hashable {
    let id: UUID
    var name: String
    let capSeconds: Int
    let accentColor: AccentColor
}

extension Limit {
    static var `default`: [Limit] {
        [
            Limit(id: UUID(), name: "Short", capSeconds: 600, accentColor: AccentColor.violet),
            Limit(id: UUID(), name: "Long", capSeconds: 28800, accentColor: AccentColor.cyan),
        ]
    }
}

/// Accent color palette matching the Liquid Glass spectrum.
enum AccentColor: String, CaseIterable, Identifiable {
    case violet = "Violet"
    case cyan = "Cyan"
    case mint = "Mint"
    case amber = "Amber"
    case rose = "Rose"
    case indigo = "Indigo"

    var id: String { rawValue }

    /// Map to SwiftUI Color (placeholder; adapt to Liquid Glass semantic colors on Mac).
    var color: Color {
        switch self {
        case .violet:   return Color(red: 0.6, green: 0.2, blue: 0.8)
        case .cyan:     return Color(red: 0.0, green: 0.8, blue: 0.9)
        case .mint:     return Color(red: 0.0, green: 0.9, blue: 0.7)
        case .amber:    return Color(red: 1.0, green: 0.75, blue: 0.0)
        case .rose:     return Color(red: 1.0, green: 0.4, blue: 0.6)
        case .indigo:   return Color(red: 0.4, green: 0.3, blue: 0.8)
        }
    }
}

/// Global app settings managed on @MainActor, holding two default limits.
@MainActor
class AppSettings: ObservableObject {
    @Published var defaults: [Limit] = Limit.default

    init() {
        // Ensure exactly two default limits (populated above).
        if defaults.count != 2 {
            defaults = Limit.default
        }
    }
}

/// Core timer state, persisted and driven by TimerEngine.
struct TimerState: Identifiable, Hashable {
    let id: UUID
    var name: String
    var enabled: Bool
    var remainingSeconds: Double
    var elapsedSeconds: Double
    var capSeconds: Double

    init(name: String, capSeconds: Double) {
        self.id = UUID()
        self.name = name
        self.enabled = false
        self.remainingSeconds = capSeconds
        self.elapsedSeconds = 0
        self.capSeconds = capSeconds
    }
}