@main
struct LiquidTimerApp: App {
    var body: some Scene {
        WindowGroup {
            TimerScreen()
        }
    }
}

// Helper struct — no @main / App conformance; kept as a plain view helper
struct LiquidTimerRootView: View {
    var body: some View {
        // Kept as a plain view helper; main app entry is in LiquidTimerApp
        Text("LiquidTimer")
    }
}

// Lightweight root view that decides TimerScreen vs. initial onboarding
struct ContentView: View {
    var body: some View {
        TimerScreen()
    }
}