// TimerEngine.swift — ObservableObject countdown engine (iOS 26, Liquid Glass)
// TODO: Confirm iOS 26 Timer.scheduledTimer API and @MainActor behavior on a Mac.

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
    private var systemTimer: Timer?  // Timer.scheduledTimer for 1‑sec ticks

    // MARK: - Lifecycle

    deinit {
        systemTimer?.invalidate()
        systemTimer = nil
        timerWorkItem?.cancel()
        timerWorkItem = nil
    }

    // MARK: - Actions

    /// Start the engine: both timers count down when enabled, bottom counters count up.
    func start() {
        isRunning = true
        alarmActive = false
        // Schedule 1‑sec ticks if not already scheduled
        if systemTimer == nil {
            systemTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
                self?.onSecondTick()
            }
        }
        // Ensure timers are enabled by default (toggle on first start)
        if timers.first(where: { $0.id != nil }) == nil {
            toggleEnabled(0)
            toggleEnabled(1)
        }
    }

    /// Pause the engine (freezes all countdown/countup).
    func pause() {
        isRunning = false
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
        // --- Countdown for enabled timers (no clamp at zero) ---
        for i in timers.indices where timers[i].enabled {
            timers[i].remainingSeconds -= 1
            timers[i].elapsedSeconds += 1

            // Trigger alarm when crossing zero (negative allowed)
            if timers[i].remainingSeconds <= 0 && !alarmActive {
                alarmActive = true
                // TODO: Fire alarm on iOS 26 (AudioServicesPlaySystemSoundWithFlag)
            }
        }

        // --- Count-up for bottom counters matching their enabled timer ---
        // elapsedSeconds already increments at line 90 (countdown loop);
        // bottom counter is derived: capSeconds - remainingSeconds.
        for i in timers.indices where timers[i].enabled {
        }
    }
}

// MARK: - Previews placeholder
// TODO: Wrap in @Previewable when iOS 26 preview APIs solidify