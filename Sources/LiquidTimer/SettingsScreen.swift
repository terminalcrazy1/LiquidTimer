// SettingsScreen.swift — Editable settings mirroring Liquid Glass layout (iOS 26)
// TODO: Confirm iOS 26 Liquid Glass API signatures on a Mac.

import SwiftUI

struct SettingsScreen: View {
    @EnvironmentObject private var appSettings: AppSettings
    @State private var editedName = ""
    @State private var selectedDuration: Int = 600   // 10 min default
    @State private var selectedAccent: AccentColor = .violet
    @State private var showingAlert = false

    var body: some View {
        NavigationStack {
            GlassEffectContainer {
                Form {
                    // --- Name row ---
                    Section(header: Text("Timer Name")) {
                        TextField("Enter name", text: $editedName)
                            .textFieldStyle(.plain)
                            .glassEffect()
                            .disableAutocorrection(true)
                    }

                    // --- Duration picker: 1 min – 7 days, 1‑min steps ---
                    Section(header: Text("Duration (minutes)")) {
                        Stepper("\(selectedDuration) min",
                                value: $selectedDuration,
                                in: 1...604800,
                                step: 1)
                        .glassEffect()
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
                        .glassEffect()
                    }

                    // --- Reset defaults button ---
                    Section {
                        Button("Reset to Defaults", role: .destructive) {
                            appSettings.defaults = Limit.default
                            editedName = ""
                            selectedDuration = 600
                            selectedAccent = .violet
                        }
                        .glassEffect()
                        .foregroundColor(.red)
                    }
                }
                .scrollContentBackground(.hidden)
                .background(Color(UIColor.systemGroupedBackground))
                .navigationTitle("Settings")
                .toolbar {
                    ToolbarItem(placement: .confirmationAction) {
                        Button("Done") {
                            // Persist edited name into the first default limit
                            if !editedName.isEmpty {
                                appSettings.defaults[0].name = editedName
                            }
                            showingAlert = true
                        }
                    }
                }
                .alert("Changes not saved", isPresented: $showingAlert) {
                    Button("Keep Changes", role: .cancel) { }
                    Button("Discard", role: .destructive) { }
                } message: {
                    Text("Your edits will be lost if you leave without saving.")
                }
            }
        }
    }
}

// MARK: - Preview
// TODO: @Previewable when iOS 26 preview infrastructure is stable