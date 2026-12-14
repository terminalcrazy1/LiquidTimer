// LiquidTimerApp.swift — @main entry point (iOS 26, Liquid Glass)
// TODO: Confirm @main struct + NavigationStack API on iOS 26 Mac.

import SwiftUI

@main
struct LiquidTimerApp: App {
    // Global app state injected once
    @StateObject private var appSettings = AppSettings()

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(appSettings)
        }
    }
}

// Lightweight root view that decides TimerScreen vs. initial onboarding
struct ContentView: View {
    @EnvironmentObject private var appSettings: AppSettings
    @StateObject private var engine = TimerEngine()

    var body: some View {
        Group {
            if appSettings.defaults.isEmpty {
                // No defaults yet — prompt for first setup (TimerScreen embeds settings flow)
                TimerScreen()
                    .environmentObject(appSettings)
                    .environmentObject(engine)
            } else {
                TimerScreen()
                    .environmentObject(appSettings)
                    .environmentObject(engine)
            }
        }
    }
}

// TODO: When iOS 26 SDK stabilises, verify WindowGroup availability and @main semantics