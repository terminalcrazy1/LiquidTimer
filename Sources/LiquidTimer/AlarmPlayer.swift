// AlarmPlayer.swift — Looping alarm while alarmActive (iOS 26)

import Foundation
import AudioToolbox

@MainActor
class AlarmPlayer {
    static let shared = AlarmPlayer()

    private init() {}
    private var alarmTimer: Timer?

    /// Start looping alarm. Call repeatedly while alarmActive is true.
    func start() {
        guard alarmTimer == nil else { return }
        playAlert()
        alarmTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.playAlert()
            }
        }
    }

    /// Silence the alarm.
    func stop() {
        alarmTimer?.invalidate()
        alarmTimer = nil
    }

    private func playAlert() {
        AudioServicesPlaySystemSound(1005)
    }
}