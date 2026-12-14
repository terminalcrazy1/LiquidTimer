import SwiftUI

@main
struct LiquidTimerApp: App {
    var body: some Scene {
        WindowGroup {
            TimerScreen()
        }
    }
}
// If '@main' error about top-level code persists, replace @main with explicit main entry point.
// Currently the module has no top-level code outside type definitions.