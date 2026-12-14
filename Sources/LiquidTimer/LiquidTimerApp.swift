// LiquidTimerApp.swift — helper struct (entry point moved to main.swift)

import SwiftUI

// Helper struct — no @main / App conformance; entry point is now in main.swift
struct LiquidTimerRootView: View {
    var body: some View {
        // Kept as a plain view helper; main app entry is in main.swift
        Text("LiquidTimer")
    }
}

// Lightweight root view that decides TimerScreen vs. initial onboarding
struct ContentView: View {
    var body: some View {
        TimerScreen()
    }
}