import SwiftUI

@main
struct LiquidTimerApp: App {
    @StateObject private var store: TimerStore
    @StateObject private var sync: SyncManager

    init() {
        let store = TimerStore()
        _store = StateObject(wrappedValue: store)
        _sync = StateObject(wrappedValue: SyncManager(store: store))
    }

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(store)
                .environmentObject(sync)
        }
    }
}
