// TimerEngine.swift — ObservableObject countdown engine (iOS 26, Liquid Glass)

import Foundation
import SwiftUI

@MainActor
class TimerEngine: ObservableObject {
    // MARK: - Published state

    @Published var isRunning: Bool = false
    @Published var alarmActive: Bool = false
    @Published var timers: [TimerState] = Limit.default.map { TimerState(name: $0.name, capSeconds: Double($0.capSeconds)) }

    // MARK: - Internal state

    private var timerWorkItem: DispatchWorkItem?
    private var systemTimer: Timer?

    // MARK: - Lifecycle

    deinit {
        // Timer cleanup is performed by pause(), stop(), and resetToCaps().
    }

    // MARK: - Actions

    /// Start the engine: both timers count down when enabled, bottom counters count up.
    func start() {
        isRunning = true
        alarmActive = false
        AlarmPlayer.shared.stop()
        // Schedule 1‑sec ticks if not already scheduled
        if systemTimer == nil {
            systemTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
                Task { @MainActor [weak self] in
                    self?.onSecondTick()
                }
            }
        }
        // Starting the engine enables both countdowns.
        for i in timers.indices {
            timers[i].enabled = true
        }
    }

    /// Pause the engine (freezes all countdown/countup).
    func pause() {
        isRunning = false
        AlarmPlayer.shared.stop()
        systemTimer?.invalidate()
        systemTimer = nil
        timerWorkItem?.cancel()
        timerWorkItem = nil
    }

    /// Stop the engine and reset to caps.
    func stop() {
        pause()
        alarmActive = false
        for i in timers.indices {
            timers[i].remainingSeconds = timers[i].capSeconds
            timers[i].elapsedSeconds = 0
        }
    }

    /// Reset both timers back to their respective caps.
    func resetToCaps() {
        for i in timers.indices {
            timers[i].remainingSeconds = timers[i].capSeconds
            timers[i].elapsedSeconds = 0
        }
        alarmActive = false
        AlarmPlayer.shared.stop()
    }

    func syncLimits(_ limits: [Limit]) {
        guard limits.count == timers.count else { return }
        for i in timers.indices {
            timers[i].name = limits[i].name
            timers[i].capSeconds = Double(limits[i].capSeconds)
            timers[i].remainingSeconds = timers[i].capSeconds
            timers[i].elapsedSeconds = 0
        }
        alarmActive = false
        AlarmPlayer.shared.stop()
    }

    /// Tap-to-toggle enabled state for the timer at `timerIndex`.
    func toggleEnabled(_ timerIndex: Int) {
        guard timers.indices.contains(timerIndex) else { return }
        timers[timerIndex].enabled.toggle()
        // When enabling and engine is running, start that timer's countdown from cap
        if timers[timerIndex].enabled && isRunning {
            timers[timerIndex].remainingSeconds = timers[timerIndex].capSeconds
        }
    }

    // MARK: - 1‑sec tick (engine loop)

    private func onSecondTick() {
        guard isRunning else { return }
        // --- Countdown for enabled timers (no clamp at zero) ---
        for i in timers.indices where timers[i].enabled {
            timers[i].remainingSeconds -= 1
            timers[i].elapsedSeconds += 1

            // Trigger alarm when crossing zero (negative allowed)
            if timers[i].remainingSeconds <= 0 && !alarmActive {
                alarmActive = true
                AlarmPlayer.shared.start()
            }
        }
    }
}
