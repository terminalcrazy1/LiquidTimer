import SwiftUI

struct TimersView: View {
    @EnvironmentObject private var store: TimerStore
    @State private var showAddSheet = false
    @State private var editingUnit: TimerUnit?

    var body: some View {
        NavigationStack {
            ScrollView {
                LazyVStack(spacing: 16) {
                    if store.state.units.isEmpty {
                        emptyState
                    } else {
                        ForEach(store.state.units) { unit in
                            TimerCardView(unit: unit) {
                                editingUnit = unit
                            }
                        }
                    }
                }
                .padding(.horizontal, 16)
                .padding(.top, 8)
                .padding(.bottom, 24)
            }
            .scrollContentBackground(.hidden)
            .background(Color.clear)
            .navigationTitle("LiquidTimer")
            .toolbar {
                ToolbarItem(placement: .topBarTrailing) {
                    Button {
                        showAddSheet = true
                    } label: {
                        Label("Add Timer", systemImage: "plus")
                    }
                }
            }
            .safeAreaInset(edge: .bottom) {
                bottomControls
            }
            .sheet(isPresented: $showAddSheet) {
                TimerEditorSheet(mode: .add)
                    .environmentObject(store)
            }
            .sheet(item: $editingUnit) { unit in
                TimerEditorSheet(mode: .edit(unit.id))
                    .environmentObject(store)
            }
        }
    }

    private var emptyState: some View {
        VStack(spacing: 14) {
            Image(systemName: "timer")
                .font(.system(size: 46, weight: .semibold))
                .foregroundStyle(.cyan)
            Text("No Timers Yet")
                .font(.title2.weight(.bold))
            Text("Tap the plus button to add a standalone timer or a linked group.")
                .font(.subheadline)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
            Button {
                showAddSheet = true
            } label: {
                Label("Add Timer", systemImage: "plus")
                    .font(.headline)
                    .padding(.horizontal, 8)
            }
            .buttonStyle(.glassProminent)
            .tint(.cyan)
            .padding(.top, 4)
        }
        .padding(28)
        .frame(maxWidth: .infinity)
        .glassEffect(
            .regular.tint(Color.cyan.opacity(0.18)),
            in: RoundedRectangle(cornerRadius: 24, style: .continuous)
        )
        .padding(.top, 60)
    }

    private var bottomControls: some View {
        GlassEffectContainer(spacing: 14) {
            HStack(spacing: 14) {
                Button {
                    store.start()
                } label: {
                    Label("Start", systemImage: "play.fill")
                        .font(.headline)
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 6)
                }
                .buttonStyle(.glassProminent)
                .tint(.cyan)
                .disabled(store.state.isRunning)

                Button {
                    store.stop()
                } label: {
                    Label("Stop", systemImage: "stop.fill")
                        .font(.headline)
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 6)
                }
                .buttonStyle(.glass)
                .disabled(!store.state.isRunning)
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 10)
            .glassEffect(
                .regular.tint(Color.cyan.opacity(0.22)).interactive(),
                in: RoundedRectangle(cornerRadius: 28, style: .continuous)
            )
            .padding(.horizontal, 16)
            .padding(.bottom, 6)
        }
    }
}

struct TimerCardView: View {
    @EnvironmentObject private var store: TimerStore
    let unit: TimerUnit
    let onEdit: () -> Void
    @State private var showAdjustSheet = false

    var body: some View {
        TimelineView(.periodic(from: .now, by: 0.25)) { context in
            card(at: context.date)
        }
        .sheet(isPresented: $showAdjustSheet) {
            AdjustTimerSheet(unitID: unit.id)
                .environmentObject(store)
        }
    }

    private func card(at date: Date) -> some View {
        let current = store.unit(withID: unit.id) ?? unit
        let elapsedNow = store.elapsed(for: current, at: date)
        let remainingNow = current.targetSeconds - elapsedNow
        let live = store.unitIsLive(current)
        let enabledBinding = Binding<Bool>(
            get: { store.unit(withID: current.id)?.isEnabled ?? current.isEnabled },
            set: { newValue in
                store.setEnabled(id: current.id, enabled: newValue)
            }
        )

        return VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .center, spacing: 8) {
                VStack(alignment: .leading, spacing: 4) {
                    Text(current.name)
                        .font(.system(size: 20, weight: .bold, design: .rounded))
                        .foregroundStyle(.primary)
                        .lineLimit(1)
                    HStack(spacing: 6) {
                        modeBadge(current)
                        if current.kind.isLinked, let pairID = current.pairID {
                            let memberCount = store.state.units.filter { $0.pairID == pairID }.count
                            Label("Linked ×\(memberCount)", systemImage: "link")
                                .font(.caption2.weight(.semibold))
                                .foregroundStyle(.secondary)
                        }
                    }
                }
                Spacer(minLength: 8)
                Toggle("", isOn: enabledBinding)
                    .labelsHidden()
                    .tint(.cyan)
            }

            valueBlock(current: current, elapsedNow: elapsedNow, remainingNow: remainingNow, live: live)

            HStack(spacing: 6) {
                Label("\(current.resetRule.shortLabel) reset", systemImage: "calendar.badge.clock")
                    .font(.caption.weight(.medium))
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                Spacer(minLength: 0)
            }

            HStack(spacing: 8) {
                Button {
                    store.manualReset(id: current.id)
                } label: {
                    Label("Reset", systemImage: "arrow.counterclockwise")
                        .font(.caption.weight(.semibold))
                        .lineLimit(1)
                }
                .buttonStyle(.glass)
                .controlSize(.small)

                Button {
                    showAdjustSheet = true
                } label: {
                    Label("Adjust", systemImage: "plusminus")
                        .font(.caption.weight(.semibold))
                        .lineLimit(1)
                }
                .buttonStyle(.glass)
                .controlSize(.small)

                Button {
                    onEdit()
                } label: {
                    Label("Edit", systemImage: "pencil")
                        .font(.caption.weight(.semibold))
                        .lineLimit(1)
                }
                .buttonStyle(.glass)
                .controlSize(.small)
            }

            if current.resetRule != .none {
                Text(current.resetRule.detailLabel)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .glassEffect(
            .regular.tint(tintColor(for: current).opacity(0.22)).interactive(),
            in: RoundedRectangle(cornerRadius: 24, style: .continuous)
        )
        .opacity(current.isEnabled ? 1.0 : 0.82)
    }

    @ViewBuilder
    private func valueBlock(current: TimerUnit, elapsedNow: Double, remainingNow: Double, live: Bool) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            if current.kind.isCountdown {
                Text(TimeFormat.clock(remainingNow))
                    .font(.system(size: 44, weight: .bold, design: .monospaced))
                    .foregroundStyle(remainingNow <= 0 ? Color.red : Color.primary)
                    .minimumScaleFactor(0.5)
                    .lineLimit(1)
                    .contentTransition(.numericText())
                HStack(spacing: 8) {
                    statusPill(current: current, live: live)
                    if remainingNow > 0 {
                        Text("remaining of \(TimeFormat.duration(current.targetSeconds))")
                            .font(.caption.weight(.medium))
                            .foregroundStyle(.secondary)
                    } else if current.isEnabled && store.state.isRunning {
                        Text("over by \(TimeFormat.duration(-remainingNow))")
                            .font(.caption.weight(.semibold))
                            .foregroundStyle(.red)
                    } else {
                        Text("target \(TimeFormat.duration(current.targetSeconds))")
                            .font(.caption.weight(.medium))
                            .foregroundStyle(.secondary)
                    }
                }
                Text("Elapsed \(TimeFormat.clock(elapsedNow))")
                    .font(.caption.monospacedDigit())
                    .foregroundStyle(.secondary)
            } else {
                Text(TimeFormat.clock(elapsedNow))
                    .font(.system(size: 44, weight: .bold, design: .monospaced))
                    .foregroundStyle(.primary)
                    .minimumScaleFactor(0.5)
                    .lineLimit(1)
                    .contentTransition(.numericText())
                HStack(spacing: 8) {
                    statusPill(current: current, live: live)
                    Text("target \(TimeFormat.duration(current.targetSeconds))")
                        .font(.caption.weight(.medium))
                        .foregroundStyle(.secondary)
                }
            }
        }
    }

    private func statusPill(current: TimerUnit, live: Bool) -> some View {
        let label: String
        let color: Color
        if !current.isEnabled {
            label = "Disabled"
            color = .gray
        } else if live {
            label = "Running"
            color = .green
        } else if current.startedAt != nil || current.accumulatedSeconds > 0 {
            label = "Paused"
            color = .orange
        } else {
            label = "Ready"
            color = .cyan
        }
        return Text(label)
            .font(.caption2.weight(.bold))
            .foregroundStyle(color)
            .padding(.horizontal, 8)
            .padding(.vertical, 3)
            .background(color.opacity(0.16), in: Capsule())
    }

    private func modeBadge(_ current: TimerUnit) -> some View {
        Label(current.kind.label, systemImage: current.kind.symbolName)
            .font(.caption2.weight(.bold))
            .foregroundStyle(tintColor(for: current))
            .padding(.horizontal, 8)
            .padding(.vertical, 3)
            .background(tintColor(for: current).opacity(0.16), in: Capsule())
    }

    private func tintColor(for current: TimerUnit) -> Color {
        switch current.kind {
        case .standaloneUp: return .teal
        case .standaloneDown: return .cyan
        case .linkedUp: return .blue
        case .linkedDown: return .indigo
        }
    }
}
