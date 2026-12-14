import SwiftUI
import UIKit

struct SettingsView: View {
    @EnvironmentObject private var store: TimerStore
    @Environment(\.openURL) private var openURL

    private var soundBinding: Binding<Bool> {
        Binding(
            get: { store.state.soundEnabled },
            set: { store.setSoundEnabled($0) }
        )
    }

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(spacing: 16) {
                    notificationsCard
                    soundCard
                    infoCard
                }
                .padding(.horizontal, 16)
                .padding(.top, 8)
                .padding(.bottom, 28)
            }
            .scrollContentBackground(.hidden)
            .background(Color.clear)
            .navigationTitle("Settings")
        }
    }

    private var notificationsCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            Label("Notifications", systemImage: "bell.badge")
                .font(.headline)

            HStack {
                Text("Permission")
                    .foregroundStyle(.secondary)
                Spacer()
                Text(store.notificationAuthState.label)
                    .fontWeight(.semibold)
                    .foregroundStyle(authColor)
            }

            Text("Enabled countdown timers schedule a time-sensitive local notification for their deadline, so you are alerted even when LiquidTimer is in the background.")
                .font(.footnote)
                .foregroundStyle(.secondary)

            HStack(spacing: 10) {
                if store.notificationAuthState == .notDetermined || store.notificationAuthState == .denied {
                    Button {
                        if store.notificationAuthState == .denied {
                            if let url = URL(string: UIApplication.openSettingsURLString) {
                                openURL(url)
                            }
                        } else {
                            store.requestNotificationAuthorization()
                        }
                    } label: {
                        Label(
                            LocalizedStringKey(store.notificationAuthState == .denied ? "Open System Settings" : "Allow Notifications"),
                            systemImage: store.notificationAuthState == .denied ? "gearshape" : "bell"
                        )
                        .font(.subheadline.weight(.semibold))
                        .padding(.horizontal, 6)
                    }
                    .buttonStyle(.glassProminent)
                    .tint(.cyan)
                }
                Button {
                    store.refreshNotificationAuthState()
                } label: {
                    Label("Refresh", systemImage: "arrow.clockwise")
                        .font(.subheadline.weight(.semibold))
                        .padding(.horizontal, 6)
                }
                .buttonStyle(.glass)
            }
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .glassEffect(
            .regular.tint(Color.cyan.opacity(0.18)),
            in: RoundedRectangle(cornerRadius: 24, style: .continuous)
        )
    }

    private var authColor: Color {
        switch store.notificationAuthState {
        case .authorized, .provisional, .ephemeral: return .green
        case .denied: return .red
        case .notDetermined, .unknown: return .orange
        }
    }

    private var soundCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            Label("Alarm Sound", systemImage: "speaker.wave.2")
                .font(.headline)

            Toggle(isOn: soundBinding) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Loud in-app alarm")
                        .fontWeight(.semibold)
                    Text("Loops the bundled alarm sound and triggers haptics when a countdown reaches zero.")
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }
            }
            .tint(.cyan)
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .glassEffect(
            .regular.tint(Color.teal.opacity(0.18)),
            in: RoundedRectangle(cornerRadius: 24, style: .continuous)
        )
    }

    private var infoCard: some View {
        VStack(alignment: .leading, spacing: 10) {
            Label("About LiquidTimer", systemImage: "drop.fill")
                .font(.headline)

            Text("LiquidTimer tracks multiple timers on a single timeline. Elapsed and remaining values are always computed from wall-clock timestamps, so resets, pauses, and background catch-up stay accurate.")
                .font(.footnote)
                .foregroundStyle(.secondary)

            Divider()

            HStack {
                Text("Storage")
                    .foregroundStyle(.secondary)
                Spacer()
                Text("\(store.state.units.count) timers · \(store.state.history.count) history entries")
                    .fontWeight(.medium)
            }
            .font(.footnote)

            HStack {
                Text("History limit")
                    .foregroundStyle(.secondary)
                Spacer()
                Text("\(store.historyLimit) entries")
                    .fontWeight(.medium)
            }
            .font(.footnote)

            Text("Version 1.0")
                .font(.footnote)
                .foregroundStyle(.secondary)
                .padding(.top, 2)
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .glassEffect(
            .regular.tint(Color.blue.opacity(0.18)),
            in: RoundedRectangle(cornerRadius: 24, style: .continuous)
        )
    }
}
