import SwiftUI

@main
struct LiquidTimerApp: App {
    @StateObject private var store = TimerStore()

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(store)
        }
    }
}
