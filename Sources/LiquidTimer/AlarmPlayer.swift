// AlarmPlayer.swift — Looping alarm while alarmActive (iOS 26)
// TODO: Confirm AudioServicesPlaySystemSystemSoundWithFlag API on iOS 26 Mac.

@MainActor
class AlarmPlayer {
    static let shared = AlarmPlayer()

    private init() {}

    /// Start looping alarm. Call repeatedly while alarmActive is true.
    func start() {
        print("🔔 Alarm started (looping)")
    }

    /// Silence the alarm.
    func stop() {
        print("🔇 Alarm stopped")
    }
}

// MARK: - Preview
// TODO: integrate with TimerEngine alarmActive flag when iOS 26 API is confirmed