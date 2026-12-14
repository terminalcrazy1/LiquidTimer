// SettingsScreen.swift — Editable settings mirroring Liquid Glass layout (iOS 26)

import SwiftUI

struct SettingsScreen: View {
    @EnvironmentObject private var appSettings: AppSettings
    @State private var editedName = ""
    @State private var selectedDuration: Int = 10
    @State private var selectedAccent: AccentColor = .violet
    var body: some View {
        NavigationStack {
            GlassEffectContainer {
                Form {
                    // --- Name row ---
                    Section(header: Text("Timer Name")) {
                        TextField("Enter name", text: $editedName)
                            .textFieldStyle(.plain)
                            .liquidGlass()
                            .disableAutocorrection(true)
                    }

                    // --- Duration picker: 1 min – 7 days, 1‑min steps ---
                    Section(header: Text("Duration (minutes)")) {
                        Stepper("\(selectedDuration) min",
                                value: $selectedDuration,
                                in: 1...10080,
                                step: 1)
                        .liquidGlass()
                    }

                    // --- Accent color segmented picker ---
                    Section(header: Text("Accent Color")) {
                        Picker("Color", selection: $selectedAccent) {
                            ForEach(AccentColor.allCases) { color in
                                HStack {
                                    Circle()
                                        .fill(color.color)
                                        .frame(width: 12, height: 12)
                                    Text(color.rawValue)
                                }
                                .tag(color)
                            }
                        }
                        .pickerStyle(.segmented)
                        .liquidGlass()
                    }

                    // --- Reset defaults button ---
                    Section {
                        Button("Reset to Defaults", role: .destructive) {
                            appSettings.defaults = Limit.default
                            editedName = ""
                            selectedDuration = 10
                            selectedAccent = .violet
                        }
                        .liquidGlass()
                        .foregroundColor(.red)
                    }
                }
                .scrollContentBackground(.hidden)
                .background(Color.gray.opacity(0.1))
                .navigationTitle("Settings")
                .toolbar {
                    ToolbarItem(placement: .confirmationAction) {
                        Button("Done") {
                            saveChanges()
                        }
                    }
                }
            }
        }
        .onAppear {
            guard let first = appSettings.defaults.first else { return }
            editedName = first.name
            selectedDuration = max(1, first.capSeconds / 60)
            selectedAccent = first.accentColor
        }
    }

    private func saveChanges() {
        guard !appSettings.defaults.isEmpty else { return }
        appSettings.defaults[0].name = editedName.isEmpty ? "Short" : editedName
        appSettings.defaults[0].capSeconds = selectedDuration * 60
        appSettings.defaults[0].accentColor = selectedAccent
    }
}