// AlarmPlayer.swift — Looping alarm while alarmActive (iOS 26)
// TODO: Confirm AudioServicesPlaySystemSystemSoundWithFlag API on iOS 26 Mac.

import AudioToolbox

@MainActor
class AlarmPlayer {
    static let shared = AlarmPlayer()

    private init() {}

    /// Start looping alarm. Call repeatedly while alarmActive is true.
    func start() {
        // kAudioServicesFlagLoop causes the sound to loop indefinitely
        AudioServicesPlaySystemSoundWithFlag(1000, kAudioServicesFlagLoop) // 1000 = default system sound ID; replace with custom UID
    }

    /// Silence the alarm.
    func stop() {
        AudioServicesDisposeSystemSoundID(1000) // TODO: track actual soundID
        AudioServicesPlaySystemSound(0) // neutral flag stops playback
    }
}

// MARK: - Preview
// TODO: integrate with TimerEngine alarmActive flag when iOS 26 API is confirmed