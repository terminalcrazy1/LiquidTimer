// TimerScreen.swift — Liquid Glass timer UI (iOS 26)

import SwiftUI

struct TimerScreen: View {
    @StateObject private var engine = TimerEngine()
    @EnvironmentObject private var appSettings: AppSettings
    @State private var showingResetConfirmation = false

    var body: some View {
        NavigationStack {
            GlassEffectContainer {
                VStack(spacing: 12) {
                    // ROW 1: Two side‑by‑side timer cards
                    HStack(spacing: 12) {
                        ForEach(0..<2) { idx in
                            TimerCardView(
                                timer: $engine.timers[idx],
                                isEnabled: engine.timers[idx].enabled,
                                onTap: { engine.toggleEnabled(idx) }
                            )
                            .liquidGlass()
                        }
                    }

                    // ROW 2: Central control button
                    Button(action: {
                        if engine.isRunning {
                            if engine.alarmActive {
                                engine.stop() // STOP (red) when alarmActive
                            } else {
                                engine.pause() // PAUSE when running
                            }
                        } else {
                            engine.start() // START otherwise
                        }
                    }) {
                        Text(engine.isRunning ? (engine.alarmActive ? "STOP" : "PAUSE") : "START")
                            .font(.headline)
                            .foregroundColor(.primary)
                            .frame(maxWidth: .infinity, minHeight: 44)
                            .background(engine.alarmActive ? Color.red : Color.accentColor)
                            .clipShape(RoundedRectangle(cornerRadius: 12))
                    }
                    .liquidGlass()
                    .disabled(engine.alarmActive && !engine.isRunning)

                    // ROW 3: Two bottom counters counting up
                    HStack(spacing: 12) {
                        ForEach(0..<2) { idx in
                            CounterView(seconds: engine.timers[idx].elapsedSeconds)
                                .liquidGlass()
                        }
                    }

                    // Bottom bar: Timer label + Reset (confirmation‑gated) + Settings NavLink
                    HStack(spacing: 12) {
                        Text("Timer")
                            .font(.subheadline)
                            .liquidGlass()

                        Button("Reset") {
                            showingResetConfirmation = true
                        }
                        .liquidGlass()
                        .foregroundColor(.red)

                        NavigationLink("Settings") {
                            SettingsScreen()
                                .navigationTitle("Settings")
                        }
                        .liquidGlass()
                    }
                }
                .padding(16)
            }
            .navigationTitle("LiquidTimer")
            .onAppear { engine.syncLimits(appSettings.defaults) }
            .onChange(of: appSettings.defaults) { _, newLimits in
                engine.syncLimits(newLimits)
            }
            .background(Color.white)
            .alert("Reset timers?", isPresented: $showingResetConfirmation) {
                Button("Reset", role: .destructive) {
                    engine.resetToCaps()
                }
                Button("Cancel", role: .cancel) {}
            }
        }
    }
}

// MARK: - Timer Card (DD:HH above MM:SS, tap‑to‑toggle enabled, dimmed when disabled)

struct TimerCardView: View {
    @Binding var timer: TimerState
    var isEnabled: Bool
    var onTap: () -> Void

    var body: some View {
        VStack(spacing: 6) {
            Text(formatDurationDDHH(timer.remainingSeconds))
                .font(.system(.title, design: .monospaced))
                .foregroundColor(timer.enabled ? Color.primary : Color.primary.opacity(0.4))
                .opacity(timer.enabled ? 1.0 : 0.4)

            HStack(spacing: 4) {
                Text(formatDurationMMSS(timer.remainingSeconds))
                    .font(.system(.headline, design: .monospaced))
                    .foregroundColor(timer.enabled ? Color.primary : Color.primary.opacity(0.4))

                // Indicator dot showing enabled/disabled
                Circle()
                    .fill(timer.enabled ? Color.accentColor : Color.gray.opacity(0.3))
                    .frame(width: 6, height: 6)
            }
        }
        .padding(12)
        .liquidGlass()
        .background(Color(.systemFill).opacity(isEnabled ? 0.2 : 0.05))
        .cornerRadius(16)
        .onTapGesture(perform: onTap)
    }

    private func formatDurationDDHH(_ seconds: Double) -> String {
        let total = max(0, Int(seconds))
        let days = total / 86400
        let hours = (total % 86400) / 3600
        return "\(days):\(hours >= 10 ? "" : "0")\(hours)"
    }

    private func formatDurationMMSS(_ seconds: Double) -> String {
        let total = max(0, Int(seconds))
        let mins = (total % 3600) / 60
        let secs = total % 60
        return "\(mins >= 10 ? "" : "0")\(mins):\(secs >= 10 ? "" : "0")\(secs)"
    }
}

// MARK: - Bottom counter (DD:HH / MM:SS counting up)

struct CounterView: View {
    var seconds: Double

    var body: some View {
        VStack(spacing: 6) {
            Text(formatDurationDDHH(seconds))
                .font(.system(.title2, design: .monospaced))
                .foregroundColor(Color.primary.opacity(0.9))

            HStack(spacing: 4) {
                Text(formatDurationMMSS(seconds))
                    .font(.system(.headline, design: .monospaced))
                    .foregroundColor(Color.primary.opacity(0.9))

                Circle()
                    .fill(Color.accentColor.opacity(0.5))
                    .frame(width: 6, height: 6)
            }
        }
        .padding(12)
        .liquidGlass()
        .background(Color(.systemFill).opacity(0.15))
        .cornerRadius(16)
    }

    private func formatDurationDDHH(_ seconds: Double) -> String {
        let total = max(0, Int(seconds))
        let days = total / 86400
        let hours = (total % 86400) / 3600
        return "\(days):\(hours >= 10 ? "" : "0")\(hours)"
    }

    private func formatDurationMMSS(_ seconds: Double) -> String {
        let total = max(0, Int(seconds))
        let mins = (total % 3600) / 60
        let secs = total % 60
        return "\(mins >= 10 ? "" : "0")\(mins):\(secs >= 10 ? "" : "0")\(secs)"
    }
}

// MARK: - Glass-effect container

struct GlassEffectContainer<Content: View>: View {
    let content: Content

    init(@ViewBuilder content: () -> Content) {
        self.content = content()
    }

    var body: some View {
        RoundedRectangle(cornerRadius: 20)
            .fill(.ultraThinMaterial)
            .overlay(content.padding(20))
    }
}

extension View {
    func liquidGlass() -> some View {
        self.background(.ultraThinMaterial)
    }
}