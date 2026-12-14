// TimerScreen.swift — Liquid Glass timer UI (iOS 26)
// TODO: Confirm iOS 26 Liquid Glass GlassEffectContainer/API signatures on a Mac.

import SwiftUI

struct TimerScreen: View {
    @StateObject private var engine = TimerEngine()
    @State private var selectedLimitIndex = 0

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
                            .glassEffect()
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
                    .glassEffect()
                    .disabled(engine.alarmActive && !engine.isRunning) // greyed out during alarm silent state

                    // ROW 3: Two bottom counters counting up
                    HStack(spacing: 12) {
                        ForEach(0..<2) { idx in
                            CounterView(seconds: engine.timers[idx].elapsedSeconds)
                                .glassEffect()
                        }
                    }

                    // Bottom bar: Timer label + Reset (confirmation‑gated) + Settings NavLink
                    HStack(spacing: 12) {
                        Text("Timer")
                            .font(.subheadline)
                            .glassEffect()

                        Button("Reset") {
                            // TODO: confirmation gate (alert) on iOS 26
                            engine.resetToCaps()
                        }
                        .glassEffect()
                        .foregroundColor(.red)

                        NavigationLink("Settings") {
                            SettingsScreen()
                                .navigationTitle("Settings")
                        }
                        .glassEffect()
                    }
                }
                .padding(16)
            }
            .navigationTitle("LiquidTimer")
            .onAppear { engine.timers = Limit.default.map { TimerState(name: $0.name, capSeconds: Double($0.capSeconds)) } }
            .background(Color(.systemGroupedBackground))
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
                .redactedReason(timer.enabled ? [] : .placeholder)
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
        .glassEffect()
        .background(Color(.systemFill).opacity(isEnabled ? 0.2 : 0.05))
        .cornerRadius(16)
        .onTapGesture(perform: onTap)
        .disabled(!isEnabled) // dimmed interaction when disabled
    }

    private func formatDurationDDHH(_ seconds: Double) -> String {
        let total = Int(seconds)
        let days = total / 86400
        let hours = (total % 86400) / 3600
        return "\(days):\(hours >= 10 ? "" : "0")\(hours)"
    }

    private func formatDurationMMSS(_ seconds: Double) -> String {
        let total = Int(seconds)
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
        .glassEffect()
        .background(Color(.systemFill).opacity(0.15))
        .cornerRadius(16)
    }

    private func formatDurationDDHH(_ seconds: Double) -> String {
        let total = Int(seconds)
        let days = total / 86400
        let hours = (total % 86400) / 3600
        return "\(days):\(hours >= 10 ? "" : "0")\(hours)"
    }

    private func formatDurationMMSS(_ seconds: Double) -> String {
        let total = Int(seconds)
        let mins = (total % 3600) / 60
        let secs = total % 60
        return "\(mins >= 10 ? "" : "0")\(mins):\(secs >= 10 ? "" : "0")\(secs)"
    }
}

// MARK: - Glass-effect container

struct GlassEffectContainer: View {
    let content: () -> View

    init(@ViewBuilder content: @escaping () -> View) {
        self.content = content
    }

    var body: some View {
        // TODO: Replace with iOS 26 Liquid Glass GlassEffectView when API is confirmed
        RoundedRectangle(cornerRadius: 20)
            .fill(.ultraThinMaterial)
            .overlay(content().padding(20))
    }
}

// TODO: Extend .glassEffect() modifier on View when iOS 26 SDK stabilises