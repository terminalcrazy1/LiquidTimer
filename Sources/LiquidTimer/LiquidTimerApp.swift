import SwiftUI

@main
struct LiquidTimerApp: App {
    @StateObject private var appSettings = AppSettings()

    var body: some Scene {
        WindowGroup {
            TimerScreen()
                .environmentObject(appSettings)
        }
    }
}
