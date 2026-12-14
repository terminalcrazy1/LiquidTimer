import Foundation
import AVFoundation
import AudioToolbox
import UIKit

@MainActor
final class AlarmPlayer {
    private var player: AVAudioPlayer?

    func start(soundEnabled: Bool) {
        configureSession()
        UINotificationFeedbackGenerator().notificationOccurred(.error)
        AudioServicesPlayAlertSound(kSystemSoundID_Vibrate)

        guard soundEnabled else { return }
        AudioServicesPlayAlertSound(1005)

        guard let url = Bundle.main.url(forResource: "alarm", withExtension: "wav") else {
            return
        }
        do {
            let audio = try AVAudioPlayer(contentsOf: url)
            audio.numberOfLoops = -1
            audio.volume = 1.0
            audio.prepareToPlay()
            audio.play()
            player = audio
        } catch {
            AudioServicesPlayAlertSound(1005)
        }
    }

    func stop() {
        player?.stop()
        player = nil
        try? AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation)
    }

    private func configureSession() {
        do {
            let session = AVAudioSession.sharedInstance()
            try session.setCategory(.playback, mode: .default, options: [.defaultToSpeaker])
            try session.setActive(true)
        } catch {
            // Audio session configuration failure is non-fatal; fallback sounds still play.
        }
    }
}
