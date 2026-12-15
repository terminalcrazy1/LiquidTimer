import SwiftUI

struct AmbientBackground: View {
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        ZStack {
            LinearGradient(
                colors: colorScheme == .dark
                    ? [Color(red: 0.02, green: 0.06, blue: 0.12), Color(red: 0.03, green: 0.10, blue: 0.16), Color(red: 0.01, green: 0.03, blue: 0.08)]
                    : [Color(red: 0.85, green: 0.95, blue: 1.0), Color(red: 0.90, green: 0.94, blue: 1.0), Color(red: 0.80, green: 0.92, blue: 0.98)],
                startPoint: .topLeading,
                endPoint: .bottomTrailing
            )
            Circle()
                .fill(Color.cyan.opacity(colorScheme == .dark ? 0.22 : 0.28))
                .frame(width: 420, height: 420)
                .blur(radius: 90)
                .offset(x: -140, y: -220)
            Circle()
                .fill(Color.blue.opacity(colorScheme == .dark ? 0.20 : 0.22))
                .frame(width: 380, height: 380)
                .blur(radius: 100)
                .offset(x: 160, y: 260)
            Circle()
                .fill(Color.teal.opacity(colorScheme == .dark ? 0.14 : 0.18))
                .frame(width: 300, height: 300)
                .blur(radius: 80)
                .offset(x: 120, y: -80)
        }
        .ignoresSafeArea()
    }
}

struct ContentView: View {
    @EnvironmentObject private var store: TimerStore
    @EnvironmentObject private var sync: SyncManager
    @Environment(\.scenePhase) private var scenePhase

    var body: some View {
        ZStack {
            AmbientBackground()

            TabView {
                TimersView()
                    .tabItem {
                        Label("Timers", systemImage: "timer")
                    }
                HistoryView()
                    .tabItem {
                        Label("History", systemImage: "clock.arrow.circlepath")
                    }
                SettingsView()
                    .tabItem {
                        Label("Settings", systemImage: "gearshape")
                    }
            }
            .tint(.cyan)

            if store.showAlarmOverlay {
                AlarmOverlayView()
                    .transition(.opacity.combined(with: .scale(scale: 0.95)))
                    .zIndex(10)
            }
        }
        .animation(.easeInOut(duration: 0.2), value: store.showAlarmOverlay)
        .onAppear {
            sync.handleForeground()
        }
        .onChange(of: scenePhase) { _, newPhase in
            if newPhase == .active {
                store.handleForeground()
                sync.handleForeground()
            } else if newPhase == .inactive {
                sync.handleInactive()
            } else if newPhase == .background {
                store.handleBackground()
                sync.handleBackground()
            }
        }
    }
}

struct AlarmOverlayView: View {
    @EnvironmentObject private var store: TimerStore

    var body: some View {
        ZStack {
            Color.black.opacity(0.45)
                .ignoresSafeArea()

            GlassEffectContainer(spacing: 20) {
                VStack(spacing: 18) {
                    Image(systemName: "alarm.fill")
                        .font(.system(size: 52, weight: .bold))
                        .foregroundStyle(.white)
                        .symbolEffect(.pulse)

                    Text("Time's Up")
                        .font(.system(size: 34, weight: .heavy, design: .rounded))
                        .foregroundStyle(.white)

                    VStack(spacing: 6) {
                        ForEach(Array(store.activeAlarmNames.enumerated()), id: \.offset) { _, name in
                            Text(name)
                                .font(.system(size: 20, weight: .semibold, design: .rounded))
                                .foregroundStyle(.white.opacity(0.95))
                        }
                    }

                    Button {
                        store.dismissAlarm()
                    } label: {
                        Label("Stop Alarm", systemImage: "bell.slash.fill")
                            .font(.headline)
                            .padding(.horizontal, 10)
                            .padding(.vertical, 4)
                    }
                    .buttonStyle(.glassProminent)
                    .tint(.red)
                    .padding(.top, 4)
                }
                .padding(30)
                .frame(maxWidth: 360)
                .glassEffect(
                    .regular.tint(Color.red.opacity(0.35)).interactive(),
                    in: RoundedRectangle(cornerRadius: 32, style: .continuous)
                )
            }
            .padding(24)
        }
    }
}
