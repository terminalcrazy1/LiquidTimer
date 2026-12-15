# LiquidTimer architecture

LiquidTimer has an iOS SwiftUI app and a Windows WPF desktop client in `desktop/`. The iOS target has no external dependencies, and the desktop client uses only .NET 10 and WPF with no third-party packages. SwiftUI views render state held by one `@MainActor` store, and all timer math comes from timestamps stored in `TimerUnit`. Both clients keep the same timer model and sync through a small Firebase Realtime Database protocol (see [Sync architecture](#sync-architecture) and `docs/SYNC.md`).

## Layers and files

| Path | Role |
| --- | --- |
| `mobile/Sources/LiquidTimer/App/LiquidTimerApp.swift` | `@main` app entry. Creates the shared `TimerStore` and `SyncManager` and injects them as environment objects (`LiquidTimerApp.swift:4-20`). |
| `mobile/Sources/LiquidTimer/Models/Models.swift` | Codable model types, reset scheduling math, and time formatting. |
| `mobile/Sources/LiquidTimer/Services/TimerStore.swift` | Single source of truth: persistence, ticker, timer folding, alarms, resets, notifications, sync hooks. |
| `mobile/Sources/LiquidTimer/Services/SyncManager.swift` | Firebase sync: anonymous auth, config, realtime SSE stream, coalesced push, safety polling, pull-merge-push reconcile against a base snapshot, three-way state merge, history merge. |
| `mobile/Sources/LiquidTimer/Services/AlarmPlayer.swift` | Foreground alarm audio session, haptics, and looping WAV playback. |
| `mobile/Sources/LiquidTimer/Services/NotificationDelegate.swift` | `UNUserNotificationCenterDelegate` and notification auth state mapping. |
| `mobile/Sources/LiquidTimer/Views/ContentView.swift` | Ambient background, tab bar, scene-phase hooks including the inactive hook, alarm overlay. |
| `mobile/Sources/LiquidTimer/Views/TimersView.swift` | Timer cards, linked group badge, global Start/Stop, add/edit entry points. |
| `mobile/Sources/LiquidTimer/Views/TimerEditorSheet.swift` | Add/edit form, standalone or linked group choice, per-member direction/target/rule editors, member add/remove, confirmed delete. |
| `mobile/Sources/LiquidTimer/Views/AdjustTimerSheet.swift` | Adjust sheet: add/subtract duration with a result preview. |
| `mobile/Sources/LiquidTimer/Views/HistoryView.swift` | Newest-first history list and clear action. |
| `mobile/Sources/LiquidTimer/Views/SettingsView.swift` | Notification permission, alarm sound toggle, sync settings card, app info. |
| `mobile/Sources/LiquidTimer/Resources/` | `alarm.wav` and the `Assets.xcassets` catalog. |
| `mobile/project.yml` | XcodeGen project definition for the iOS app target. |
| `.github/workflows/ios-build.yml` | Unsigned IPA CI build. |

Desktop files:

| Path | Role |
| --- | --- |
| `desktop/LiquidTimer.Desktop.sln` | Solution for the Core library, WPF client, and Core tests. |
| `desktop/LiquidTimer.Core/` | `net10.0` class library: `Models.cs`, `JsonCodec.cs`, `StateStorage.cs`, `TimerStore.cs`, `SyncService.cs`, `StateMerge.cs`, `HistoryMerge.cs`, `SseParser.cs`. |
| `desktop/LiquidTimer.Desktop/` | `net10.0-windows` WPF `WinExe` client: `App.xaml`, `App.xaml.cs`, `MainWindow.cs`, `Theming.cs`, `Ui.cs`, `Assets/AppIcon.ico`, pages `TimersPage`/`HistoryPage`/`SettingsPage`, `Controls/TimerCard.cs`, dialogs `AdjustDialog.cs`/`TimerEditorDialog.cs`/`ConfirmDialog.cs`, and `Services/AlarmPlayer.cs`. |
| `desktop/LiquidTimer.Core.Tests/` | xunit tests: `TimerStoreTests`, `JsonParityTests`, `SyncServiceTests`, `SseParserTests`, `HistoryMergeTests`, `StateMergeTests`, `SyncUpgradeTests`, plus shared helpers in `TestSupport.cs`. |
| `desktop/installer/LiquidTimer.iss` | Inno Setup 6 script that packages `desktop/artifacts/publish` into `LiquidTimer-Setup.exe`. |
| `.github/workflows/desktop-build.yml` | Windows CI: tests Core, Release builds the WPF app, publishes self-contained win-x64, builds the installer, and uploads installer and portable zip artifacts. |
| `docs/SYNC.md` | Firebase sync setup, database rules, and behavior. |

## Data model and persistence

### Types

- `TimerKind` is `standaloneUp`, `standaloneDown`, `linkedUp`, or `linkedDown` (`Models.swift:3-68`). `isCountdown` is true for `standaloneDown` and `linkedDown`; `isLinked` is true for `linkedUp` and `linkedDown`. A legacy persisted `linkedPair` decodes as `linkedDown` (`Models.swift:9-23`), and `normalized(linked:)` preserves direction while switching families (`Models.swift:53-59`).
- `TimerMemberSpec` carries a member's name, kind, target, and reset rule for creating or adding linked group members (`Models.swift:70-75`).
- `ResetRule` is a Codable enum: `.none`, `.daily(hour:minute:)`, `.weekly(weekday:hour:minute:)`, `.monthly(day:hour:minute:)`, `.custom(intervalSeconds:anchor:)`. On the wire `.none` is `{"none":true}`, because Firebase Realtime Database drops empty objects such as the old `{"none":{}}`. Decoding also maps `{"none":{}}`, `{"none":null}`, and an empty `resetRule` object to `.none` (`Models.swift:89-169`).
- `TimerUnit` holds identity, name, kind, `targetSeconds`, `accumulatedSeconds`, optional `startedAt`, `cycleStart`, `resetRule`, `alarmFired`, `isEnabled`, and optional `pairID` (the linked group ID) (`Models.swift:190-202`). Its custom decoder defaults missing `accumulatedSeconds`, `resetRule`, `alarmFired`, `isEnabled`, `pairID`, and `startedAt` (`Models.swift:309-322`).
- `AppState` decodes `units` and `history` through `FlexibleArray`, which accepts a JSON array, a numeric-key object (Firebase list encoding, sorted by numeric key), or null/empty (`Models.swift:341-376`, `Models.swift:416-423`).
- `HistoryEntry` stores `unitID`, `unitName`, `resetType` (`.manual` or `.scheduled`), `periodStart`, `periodEnd`, `finalElapsed`, and `finalRemaining` (`Models.swift:204-213`, `Models.swift:77-87`).
- `AppState` holds `units`, `history`, `isRunning`, `soundEnabled` (default true), and `hasSeeded` (`Models.swift:215-221`).
- `TimeFormat` formats `H:MM:SS` clocks and durations; negative clocks get a leading minus (`Models.swift:223-257`).

### Storage

`TimerStore` persists the full `AppState` as pretty-printed JSON with ISO 8601 dates at `Application Support/LiquidTimer/state.json`, written atomically (`TimerStore.swift:67-76`). Load failures fall back to an empty `AppState`; init then takes the seed path, which writes a fresh state. Sync config lives separately in `UserDefaults`, not in `state.json` (`SyncManager.swift:85-96`).

Seeding runs once when there are no units and `hasSeeded` is false. It creates a linked group with a shared `pairID` (group ID): Screen Time at 20h and Violent / FPS at 5h, both `linkedDown`.

## Timer semantics

### Timestamp truth

Elapsed time is always derived from the current date, never from a counter (`TimerStore.swift` timestamp helpers):

```text
elapsed(at)   = accumulatedSeconds + max(0, at - startedAt)   when isRunning and startedAt != nil
              = accumulatedSeconds                           otherwise
remaining(at) = targetSeconds - elapsed(at)                  (no clamp)
```

Countdowns keep counting negative past zero, shown in red in the UI (`TimersView.swift:232-235`).

A unit is "live" when `state.isRunning`, `isEnabled`, and `startedAt != nil` are all true (`TimerStore.swift` liveness check).

### Start and Stop

`start()` is a no-op if `state.isRunning` is already true. It sets `isRunning = true` and stamps `startedAt = now` on enabled units that are not already started (`TimerStore.swift:181-192`).

`stop()` folds elapsed time into `accumulatedSeconds` for every unit with a `startedAt`, clears `startedAt`, and sets `isRunning = false` (`TimerStore.swift:194-205`). Both call `save()`, reschedule notifications, and `start` also runs a `tick`.

### Enable toggle and group sync

`groupMembers(of:)` returns every unit sharing the unit's `pairID`, or just the unit when it is standalone (`TimerStore.swift:208-212`). `setEnabled(id:enabled:)` builds that target set and updates all of it together (`TimerStore.swift:216-239`).

- Enabling while globally running stamps `startedAt = now` on units that have none.
- Disabling folds active time and clears `startedAt`.
- Disabled units keep their accumulated time but are skipped by global Start/Stop and by alarms.
- Manual reset and adjust build the same `pairID` target set before changing units.

### Ticker and display refresh

`TimerStore` starts a `@MainActor` task that sleeps 250 ms and calls `tick(now:)` (`TimerStore.swift:155-164`). Views use `TimelineView(.periodic(from:by: 0.25))` so displayed values update from the same date source without mutating state (`TimersView.swift:128-130`).

`tick` checks alarms first, then scheduled resets, so a target crossing that happened earlier in a cycle is reported even if a reset is also due. On change it saves state and reschedules notifications (`TimerStore.swift:166-177`).

### Editing

All editing methods live at `TimerStore.swift:425-557`.

- `addStandalone` trims names with fallbacks ("Timer", "Countdown"), clamps targets to 0, normalizes the kind into the standalone family, and leaves `pairID` nil.
- `addGroup` creates a linked group with two or more members sharing a new group ID. It pads to at least two members, and each member gets its own direction, target, and reset rule.
- `addGroupMember` adds one member to an existing group. It inherits the group's enabled state and current elapsed time from the first member, and starts it at `now` when globally running and enabled.
- `updateUnit` changes name, kind, target, and rule. It keeps the kind in the linked or standalone family based on whether the unit has a `pairID`. Changing the kind or target clears `alarmFired`. Changing the rule sets `cycleStart = now` so new schedules do not generate retroactive catch-up history. It then ticks and reschedules notifications.
- `removeMember` removes a single member only when the group has more than two members.
- `deleteUnit` removes a standalone unit or every member of its linked group, then reschedules notifications.
- `pairPartner(of:)` returns the first other member of a unit's group, if any.

## Alarms

A countdown alarms when remaining crosses `<= 0` and has not already fired this cycle. `checkAlarms` requires the unit to be enabled, globally running, started, a countdown, with `targetSeconds > 0` and `alarmFired == false`. Matching units set `alarmFired = true`; if any matched, `activateAlarm` shows the overlay and starts audio (`TimerStore.swift:384-404`, `TimerStore.swift:406-410`).

The overlay (`AlarmOverlayView`) lists the fired timer names and offers Stop Alarm, which clears the overlay and stops the player (`TimerStore.swift:412-416`, `ContentView.swift:82-131`). Timers keep running after dismissal; `alarmFired` prevents a second alert until a reset, target edit, or adjust back under target clears it.

### AlarmPlayer

`AlarmPlayer.start(soundEnabled:)` configures an `AVAudioSession` in `.playback` with `.defaultToSpeaker`, fires a notification-error haptic plus `kSystemSoundID_Vibrate`, and returns early if sound is disabled. With sound enabled it plays system sound 1005, then tries to loop the bundled `alarm.wav` at volume 1.0. Missing resources are ignored and playback errors fall back to system sound 1005 (`AlarmPlayer.swift:6-31`, `AlarmPlayer.swift:39-47`). `stop()` stops the player and deactivates the audio session (`AlarmPlayer.swift:33-37`).

### Local notifications

`rescheduleNotifications` removes all pending requests, then, only while globally running, schedules one time-interval request for each enabled, started, countdown unit with a positive target and remaining time, not yet fired. Countdown members of mixed linked groups are included because the check uses `kind.isCountdown`. Requests use identifier `deadline-<unitID>`, a time-sensitive interruption level, default sound when `soundEnabled` is on, and a trigger of `max(1, remaining)` seconds. If permission is not determined, authorization is requested first (`TimerStore.swift:597-647`). Permission is requested with `.alert`, `.sound`, and `.badge` (`TimerStore.swift:597-647`).

`NotificationDelegate` is set on `UNUserNotificationCenter.current()` during store init. Its `willPresent` handler lets notifications show as banner, list, and sound while the app is foregrounded (`NotificationDelegate.swift:4-20`). `NotificationAuthState` maps `UNAuthorizationStatus` for display in Settings (`NotificationDelegate.swift:22-51`).

### Catch-up

`processCatchUp` runs `checkAlarms(trigger: true)`, then `processScheduledResets`, saves if anything changed, and reschedules notifications (`TimerStore.swift:572-593`). It is called on store init (launch) and whenever `scenePhase` becomes `.active` (`TimerStore.swift:572-593`, `ContentView.swift:70-78`). This catches alarms and scheduled resets missed while the app was suspended or terminated, because `isRunning`, `startedAt`, and saved state restore on launch. Backgrounding saves state and reschedules notifications (`TimerStore.swift:572-593`).

## Resets

### Manual reset

`manualReset(id:)` targets the unit and, if it has a `pairID`, every member of its group. For each target it snapshots elapsed and remaining at `now` and appends a `.manual` history entry covering that member's `cycleStart` to `now`. It then zeroes accumulated time, sets `cycleStart = now`, clears `alarmFired`, and restarts `startedAt = now` if the member was live; paused members get `startedAt = nil`. It saves and reschedules notifications (`TimerStore.swift:243-272`).

### Manual adjust

`adjust(id:elapsedDelta:now:)` reads the anchor's elapsed time at `now`, computes `max(0, currentElapsed + elapsedDelta)`, and writes that same value to every member of its group (or just the unit when standalone). Live members restart at `now`; paused members store the new elapsed as `accumulatedSeconds` and clear `startedAt`. Countdowns whose new elapsed is under target clear `alarmFired`, which re-arms the alarm. `cycleStart` and history are not touched, and the method has no early return for a zero delta. It saves, reschedules notifications, and ticks (`TimerStore.swift:276-296`).

The caller passes an elapsed delta, not a displayed delta. For countdowns, adding displayed time means subtracting elapsed time, so `AdjustTimerSheet` negates the signed amount before calling the store (`AdjustTimerSheet.swift:65-71`).

### Scheduled resets

`ResetRule.nextDue(after:)` returns the first occurrence strictly after a date (`Models.swift:97-148`):

- `daily` / `weekly` use `Calendar.nextDate` with `.nextTime` matching.
- `monthly` clamps the chosen day to the month length and scans forward month by month, up to 48 months.
- `custom` requires `intervalSeconds >= 1` and returns the anchor or the next anchor-aligned step after the date.
- `none` returns nil.

`processScheduledResets` groups units by `pairID`, with unpaired units in their own single-member groups. Within each group it loops up to 500 times per call: it takes `nextDue(after: cycleStart)` for every member with a non-`none` rule, picks the earliest due date, and stops when there is none or it is after `now` (`TimerStore.swift:301-370`).

At each due date every member of the group resets, including a group member whose own rule is `.none`. For each member it records elapsed and remaining at `dueDate`, zeroes accumulated time, sets `cycleStart = dueDate`, clears `alarmFired`, and restarts from `dueDate` only if the member was live at that moment (`TimerStore.swift:301-370`). Because the tick and catch-up paths call this repeatedly, missed occurrences are replayed in order on the next tick, foreground, or launch.

Entries from all groups are sorted by `periodEnd` before appending, so history interleaves groups chronologically; entries at the same instant keep their selection order (`TimerStore.swift:301-370`). `appendHistory` trims the oldest entries beyond `historyLimit` (1000) (`TimerStore.swift:372-378`). `clearHistory` empties the list (`TimerStore.swift:418-421`).

## UI and Liquid Glass

`ContentView` layers an `AmbientBackground` (light/dark gradients with blurred color circles) behind a three-tab `TabView`: Timers, History, Settings. The alarm overlay sits on top with a higher z-index and fade/scale animation (`ContentView.swift:35-80`). Views use native Liquid Glass APIs: `GlassEffectContainer`, `.glassEffect(_:in:)`, `.buttonStyle(.glass)`, and `.buttonStyle(.glassProminent)` throughout `TimersView`, `ContentView`, `HistoryView`, and `SettingsView`.

- **Timers tab:** cards show the timer name, mode badge, linked group badge with member count (`Linked ×N`), enable toggle, large value block, status pill (Disabled, Running, Paused, Ready), reset-rule summary, and three action buttons: Reset (manual reset), Adjust (opens `AdjustTimerSheet`), and Edit (opens the editor). The add button sits in the top toolbar. Global Start/Stop sits in a bottom glass bar and acts on enabled timers; each button is disabled when the action would be a no-op (`TimersView.swift:83-118`, `TimersView.swift:137-227`, `TimersView.swift:156-164`). `AdjustTimerSheet` shows the current displayed value, an Add/Subtract picker, hour/minute/second steppers, and a result preview; Apply is disabled for a zero delta (`AdjustTimerSheet.swift:22-147`).
- **Editor:** add mode picks a type, Standalone or Linked Group (`TimerEditorSheet.swift:166-177`). A standalone shows one name/direction/target section and one reset-rule editor. A linked group starts with two members, shows a section per member with its own name, Countup/Countdown direction picker, target steppers, and reset-rule editor, and offers Add Member (no upper limit) plus Remove Member while more than two exist (`TimerEditorSheet.swift:179-206`, `TimerEditorSheet.swift:446-450`). Edit mode loads every member of the group (`TimerEditorSheet.swift:292-309`). Saving updates existing members, adds new ones, and removes dropped ones (`TimerEditorSheet.swift:382-434`). Rule kinds are None, Daily, Weekly, Monthly, and Custom Interval (`TimerEditorSheet.swift:8-26`, `TimerEditorSheet.swift:311-344`); rule changes apply from save time. Delete shows a confirmation dialog and removes a standalone timer or the whole linked group, cancelling pending notifications (`TimerEditorSheet.swift:208-216`, `TimerEditorSheet.swift:240-263`).
- **History tab:** renders `state.history.reversed()` newest first, with period range, reset-type badge, final elapsed, and final remaining; negative remaining is red. Toolbar clears history (`HistoryView.swift:3-63`, `HistoryView.swift:65-120`).
- **Settings tab:** shows notification permission label with Allow / Open System Settings and Refresh buttons, the loud in-app alarm toggle, a Firebase sync card, and an info card with timer/history counts and hardcoded version text "1.0". The sync card covers enable, API key, database URL, sync code with Generate, Sync Now, and status (`SettingsView.swift:169-260`); the info card starts at `SettingsView.swift:271`.

## Assets and project config

- `AppIcon.appiconset/Contents.json` maps a single `AppIcon-1024.png` for default, dark, and tinted appearances (`Resources/Assets.xcassets/AppIcon.appiconset/Contents.json`). The PNG is 1024x1024 RGB with no alpha channel.
- `alarm.wav` is a RIFF WAVE file (about 176 KB) loaded from the bundle by filename `alarm` (`AlarmPlayer.swift:18-20`). The desktop project links the same file as content (`desktop/LiquidTimer.Desktop/LiquidTimer.Desktop.csproj:4-6`, `desktop/LiquidTimer.Desktop/LiquidTimer.Desktop.csproj:20-24`).
- `Assets.xcassets` contains an `AccentColor` colorset; `mobile/project.yml` sets `ASSETCATALOG_COMPILER_APPICON_NAME: AppIcon` and `ASSETCATALOG_COMPILER_GLOBAL_ACCENT_COLOR_NAME: AccentColor`.
- `mobile/project.yml` defines app target `LiquidTimer` with recursive source path `Sources/LiquidTimer`, bundle ID `com.terminalcrazy1.LiquidTimer`, iOS 26.0 deployment, Swift 6.0, `SWIFT_STRICT_CONCURRENCY: complete`, device family 1,2, portrait orientation, and generated Info.plist. The scheme is `LiquidTimer` (`mobile/project.yml:1-41`).

## Sync architecture

Both clients sync a whole `AppState` snapshot through Firebase Realtime Database REST with Anonymous Auth. Setup, database rules, and the free Spark plan are documented in `docs/SYNC.md`. No secrets are stored in the repo.

### Wire format and config

- The synced envelope has `schema`, `updatedAt`, `changedAt`, `deviceId`, and `state` fields (`SyncManager.swift:196-202`, `Models.cs:321-338`). Every push writes schema `2`. Both clients accept legacy schema `1` documents and promote them to `2` with a conditional push; any other value fails with `Unsupported sync schema <N>` (`SyncManager.swift:125-126`, `SyncManager.swift:831-832`, `SyncService.cs:31-32`, `SyncService.cs:803-805`). `updatedAt` is a strictly increasing revision timestamp: now, or the last seen revision plus 1. `changedAt` is the Unix millisecond time of the local change (the local dirty timestamp), or 0 for a clean initial push with no local change. Envelopes missing `changedAt` (legacy) fall back to `updatedAt`. `changedAt` stays in the envelope for compatibility and only breaks a tie when both sides changed runtime since the base.
- Both clients write `ResetRule` `.none` as `{"none":true}` and decode legacy `{"none":{}}`, empty or missing reset rules, and missing/null/numeric-key-object lists to defaults (`Models.swift:105-149`, `Models.swift:341-376`, `JsonCodec.cs:155-198`, `JsonCodec.cs:276-328`). The desktop registers `FlexibleListConverter` for `List<TimerUnit>` and `List<HistoryEntry>` (`JsonCodec.cs:26-28`). iOS surfaces decode failures as `SyncError.decoding` with the coding path detail from `describeDecodingError`, for sync fetches and auth responses (`SyncManager.swift:42-43`, `SyncManager.swift:1062-1067`, `SyncManager.swift:1152-1172`, `SyncManager.swift:1256-1261`, `SyncManager.swift:1283-1288`).
- iOS stores API key, database URL, sync code, and the dirty state in `UserDefaults` (`SyncManager.swift`). Desktop stores its config in `%LOCALAPPDATA%\LiquidTimer\sync.json` (`StateStorage.cs:76-110`, `StateStorage.cs:210-213`). Config and refresh tokens stay local and are never part of the synced envelope. Dirty state persists across restarts: iOS `UserDefaults` keys `dirty` (Bool) and `dirtyAtMs` (Int64), desktop `sync.json` fields `dirty` and `dirtyAtMs` (`StateStorage.cs:86-87`). It is restored on init and cleared when a push commits against an unchanged dirty snapshot or when remote state is adopted (`SyncManager.swift`, `SyncService.cs`). Each client also persists a base snapshot for the merge: iOS `UserDefaults` key `lastSyncedState` (`SyncManager.swift:143`, `SyncManager.swift:191`, `SyncManager.swift:460-471`) and desktop `sync.json` field `lastSyncedStateJson` (`StateStorage.cs:88-110`).
- Sync codes are 12 characters from `abcdefghjkmnpqrstuvwxyz23456789` (`SyncManager.swift`). The database URL must use HTTPS, and the code format is validated (`SyncManager.swift`). Desktop config parsing and generation live in `StateStorage.cs:76-170`.
- Auth is Firebase Anonymous Auth: signUp and refresh-token endpoints (`SyncManager.swift`, `SyncService.cs`). A 401 response refreshes the token and retries once (`SyncManager.swift`, `SyncService.cs`).

### Read, write, and conflict handling

- State lives at `/sync/{code}.json`, read with GET and written with PUT. Push requests send `X-Firebase-ETag: true` and `If-Match` (`SyncManager.swift`, `SyncService.cs`).
- Desktop handles an ETag mismatch (412) by re-pulling and retrying once (`SyncService.cs`). iOS reconciles ETag, snapshot state, and echo suppression in `pullAndReconcile` (`SyncManager.swift`).
- Every revision is merged three-way over base, local, and remote, never resolved by a whole-state winner. Timer unit fields and the `soundEnabled`/`hasSeeded` scalars pick per field: a side that differs from base wins, and a remote tie or new conflict wins (`StateMerge.cs:196-212`, `SyncManager.swift:1148-1158`). History merges by id as described below.
- Runtime (`isRunning` plus each unit's `accumulatedSeconds` and `startedAt`) moves as one coherent set from the preferred side (`StateMerge.cs:46-72`, `SyncManager.swift:1078-1112`). A clean local state prefers the remote runtime. With a dirty local state and a base snapshot, runtime preference comes from comparing each side with base runtime equality (`StateMerge.RuntimeEqual` at `StateMerge.cs:89-119`, `SyncManager.runtimeEqual` at `SyncManager.swift:1116-1133`): the same `isRunning` plus per-unit `accumulatedSeconds`/`startedAt`, ignoring idle zero units. If only local changed, local wins; if only remote changed, remote wins; if both changed, the local side wins when `local dirtyAt >= remote changedAt` (`SyncService.cs:888-918`, `SyncManager.swift:914-931`). Without a base snapshot, that timestamp comparison alone decides. This keeps an unrelated local edit from making local runtime win, so a Stop on another device is not overwritten. If the preferred side lacks a unit, the other side supplies that unit's runtime. When the merged `isRunning` is false, every unit's `startedAt` is cleared.
- The stopped invariant is enforced in the stores too: `TimerStore.Elapsed` counts `startedAt` only while `isRunning` is true (`TimerStore.cs:104-111`, `TimerStore.swift:135-136`), and `applyRemote` clears `startedAt` on a stopped snapshot (`TimerStore.swift:80-88`, `TimerStore.cs:677-716`). A missing or stale base can no longer overwrite a Stop with a remote running state.
- A clean local state adopts the merged state when it differs from remote; a dirty local state merges remote changes into local and pushes conditionally. A push with no local change sends `changedAt: 0`. A remote null result pushes the local snapshot, a pending dirty state is pushed even when the remote revision was already seen, and a client ignores its own echoed snapshot.
- Both clients merge history instead of replacing it, using the same rules; desktop's helper is `HistoryMerge` (`HistoryMerge.cs:14-55`). Entries resolve per id (normalized lowercase UUID) as a three-way merge over base, local, and remote: a side that differs from base wins, remote wins conflicts and deletions, a local deletion comes back when remote still has the entry, and Clear History propagates because a remote deletion wins. With no base snapshot, it falls back to a remote-primary union by id. Entries sort ascending by `periodEnd` then id, and the newest 1000 are kept (`HistoryLimit`). The schema does not change. On a dirty local push, remote history is merged into local state before the conditional PUT without touching the dirty snapshot. When the local state is clean, local history is merged into the remote state, and if local had extra entries the merged revision is pushed back with the effective remote `changedAt`, local device id, and monotonic `updatedAt`, without clearing a newer local dirty flag. An older dirty push merges remote history too, and when remote already has a superset there is no extra push. Snapshot guards keep concurrent local edits, and a raced remote-wins fetch re-pulls with a fresh snapshot in a bounded retry.

### Transport, triggers, and background flush

- While sync is enabled and the client is active (iOS foreground; desktop active window), both clients hold an SSE stream on `/sync/{code}.json?auth=idToken` with `Accept: text/event-stream`, parsed by `SseParser`. `put` and `patch` events only trigger a coalesced reconcile cycle; event payloads are never applied directly. `keep-alive` updates liveness. On EOF or error the stream reconnects with backoff 1s, 2s, 5s, 10s, then 30s cap, reset on connect or event; a 401 refreshes and re-signs once; token expiry closes and reconnects; a watchdog treats about 75s of silence as dead. The stream stops on disable, background, inactive, or dispose.
- A 10s safety poll runs whenever sync is enabled and the client is active, connected stream or not (`SyncService.cs:490-514`, `SyncManager.swift:532-548`). The stream stays the fast path, but it can miss or stall events, so the poll catches them. Manual Sync Now still runs a cycle.
- Local saves mark state dirty, persist `dirty` and `dirtyAtMs`, then schedule a coalesced sync in about 50ms. If a cycle is already in flight, a pending flag runs one more cycle after it. Background flush uses an iOS background task or the desktop window-deactivated flush; launch and foreground run an immediate reconcile and restart the stream. Dirty state survives suspend.
- Desktop status values and pull/dispose behavior live in `SyncService.cs`.

### Hooks and UI

- `TimerStore` exposes `onLocalSave` (`TimerStore.swift:18`), saves through `save()` (`TimerStore.swift:67-76`), applies remote state through `applyRemote` (`TimerStore.swift:80-87`), and takes a launch pending change through `takeLaunchPendingChange` (`TimerStore.swift:38-42`).
- `LiquidTimerApp` creates the store and sync manager and injects both (`LiquidTimerApp.swift:4-20`). `ContentView` triggers `handleForeground` on `onAppear` (`ContentView.swift:67-69`) and reacts to `scenePhase` (`ContentView.swift:70-78`).
- The Settings sync card edits API key, database URL, and sync code, offers Generate and Sync Now, and shows status (`SettingsView.swift:169-260`). Its draft state is at `SettingsView.swift:6-54`, it runs sync on appear (`SettingsView.swift:72-76`), and `syncCard` is included in the body (`SettingsView.swift:62`).
- Desktop wires store, config, and sync in `App.xaml.cs:14-19`. `TimerStore` raises `LocalSaved` (`TimerStore.cs:23`, `TimerStore.cs:56-64`) and applies remote snapshots in `ApplyRemote` (`TimerStore.cs:677-699`). Foreground, background, and window-deactivated flush handling are in `MainWindow.cs`.
- Desktop Settings edits call `SyncService.OnConfigChanged`, which compares the normalized database URL and sync code. On a change it clears `LastRemoteUpdatedAt`, `LastRemoteETag`, and the base snapshot while keeping the dirty flag, then saves config (`SyncService.cs:136-157`, `SettingsPage.cs:238-279`). Desktop `PushAsync` just calls `PullAsync`, so it runs the safe pull-merge-push reconcile and never overwrites the remote document (`SyncService.cs:738-742`).
- On iOS, the `setApiKey`, `setDatabaseUrl`, and `setSyncCode` setters persist config and call `syncNow()` when sync is enabled and the app is active; database URL and sync code changes also reset the remote bookmarks and base snapshot (`SyncManager.swift:312-347`, `SyncManager.swift:476-480`).

### Limitations

- Concurrent edits to the same non-runtime timer field or scalar still resolve to the remote value. Runtime state is coherent per side, so a concurrent Start on one device and Stop on the other can still flip which runtime survives. History entries are merged by id instead of dropped.
- There is no running-control lock and no first-join guard yet. Any device joining a shared running document adopts the merged runtime, and nothing serializes simultaneous Start or Stop presses across devices.
- The sync code is a shared secret. With the prototype database rules in `docs/SYNC.md`, any anonymous-authenticated client that knows the code can read and write that path.
- Config and refresh tokens are local only.

## Windows desktop client

`desktop/LiquidTimer.Desktop.sln` contains the `net10.0` Core library, the `net10.0-windows` WPF `WinExe` app (WPF enabled), and the Core test project. The desktop app has feature parity with iOS: timer cards, linked group badges, enable toggle, value block, status, reset rule, global Start/Stop on enabled timers, add/edit/delete for standalone timers and linked groups (two or more members with per-member direction, target, and rule; unlimited add; remove only above two), adjust dialog, newest-first history capped at 1000 with clear, settings, alarms, timestamp-based elapsed math, group sync by `pairID`, and scheduled reset catch-up. Seeding creates Screen Time at 20h and Violent / FPS at 5h (`TimerStore.cs:9` gives `HistoryLimit`).

### UI and theming

- `App.xaml` sets `ThemeMode="System"` (`App.xaml:5`), so WPF Fluent follows Windows light/dark mode and accent. `MainWindow` uses a transparent client area via `WindowChrome` (`MainWindow.cs:37-44`).
- `Theming.cs` detects dark mode (`Theming.cs:24-35`), applies DWM attributes for dark mode, rounded corners, and backdrop (lines 20, 33, and 38), and applies the Mica 2 backdrop with a fallback (`Theming.cs:15-19`, `Theming.cs:38-51`; called from `MainWindow.cs:169-174`). It reapplies theming on `WM_SETTINGCHANGE` (`MainWindow.cs:177-184`). `Ui.cs` holds the semantic theme brushes used by the pages.
- Pages are `TimersPage`, `HistoryPage`, and `SettingsPage`, with `Controls/TimerCard.cs`, dialogs `AdjustDialog.cs`, `TimerEditorDialog.cs`, `ConfirmDialog.cs`, and `Services/AlarmPlayer.cs`.
- The Timers footer holds a Running/Stopped pill next to global Start/Stop. The actionable button is emphasized: Start uses the primary accent when stopped and Stop uses the danger red when running. The disabled button is dimmed with lower opacity and theme disabled brushes (`TimersPage.cs:60-88`, `TimersPage.cs:187-205`, `Ui.cs:130-160`). The active nav tab gets an accent pill and a 2px underline; inactive tabs use muted secondary text and no underline (`MainWindow.cs:145-191`).

### Ticker, storage, and alarms

- A 250 ms `DispatcherTimer` (`MainWindow.cs:130-132`) refreshes card views every tick and calls `Store.Tick` on every fourth tick (about once per second).
- State persists at `%LOCALAPPDATA%\LiquidTimer\state.json` (`StateStorage.cs:29-35`) with atomic writes (`StateStorage.cs:54-72`). Sync config is at `%LOCALAPPDATA%\LiquidTimer\sync.json` (`StateStorage.cs:76-170`, `StateStorage.cs:210`). `JsonCodec.cs` matches the iOS JSON shape, including the flexible list and reset-rule converters; `JsonParityTests` guards it.
- `MainWindow` shows the alarm overlay and drives `AlarmPlayer` (`MainWindow.cs:225-259`). `AlarmPlayer` loops `alarm.wav` through winmm `PlaySound` and stops it (`Services/AlarmPlayer.cs:31-41`). The WPF csproj links the iOS resource as content (`desktop/LiquidTimer.Desktop/LiquidTimer.Desktop.csproj:4-6`, `desktop/LiquidTimer.Desktop/LiquidTimer.Desktop.csproj:20-24`).
- Desktop sync details are in [Sync architecture](#sync-architecture) and `SyncService.cs`. `Models.cs:321-338` defines `SyncEnvelope`; `NextUpdatedAt` is defined in `SyncService.cs`, and `SyncService.cs` exposes the sync lock.

### Packaging and installer

- The build publishes a self-contained win-x64 Release build (`--self-contained true -p:PublishReadyToRun=true`) to `desktop/artifacts/publish`. That folder is gitignored.
- `desktop/installer/LiquidTimer.iss` is an Inno Setup 6 script. It is unsigned and has a stable AppId GUID, app version 1.0.0, and 64-bit x64compatible mode.
- The install is per-user (`PrivilegesRequired=lowest`) into `%LOCALAPPDATA%\Programs\LiquidTimer`. It creates a Start Menu shortcut, an optional Desktop shortcut (unchecked by default), and an Apps & Features uninstall entry. Uninstall removes the install folder and shortcuts but leaves `%LOCALAPPDATA%\LiquidTimer` (`state.json` and `sync.json`) alone.
- Build locally with `ISCC.exe desktop/installer/LiquidTimer.iss` after publishing. The output is `desktop/artifacts/installer/LiquidTimer-Setup.exe`.
- Because the installer is unsigned, SmartScreen may warn on other PCs.

### Tests and CI

- `desktop/LiquidTimer.Core.Tests` contains `TimerStoreTests`, `JsonParityTests`, `SyncServiceTests`, `SseParserTests`, `HistoryMergeTests`, `StateMergeTests`, and `SyncUpgradeTests`, with shared helpers in `TestSupport.cs`. The suite passes in Release (132 tests, 0 warnings), including the runtime merge, Stop, and history merge cases.
- `.github/workflows/desktop-build.yml` runs on `windows-latest`, sets up .NET `10.0.x`, tests the Core project, builds the WPF app in Release, and publishes self-contained win-x64. It locates Inno Setup (`ISCC.exe`) from a preinstalled path or installs it with Chocolatey, builds the installer, zips the publish folder, and uploads the `LiquidTimer-Installer` and `LiquidTimer-Portable-win-x64` artifacts (30-day retention).

## Concurrency

The iOS code targets Swift 6 with complete strict concurrency checking.

- `TimerStore`, `AlarmPlayer`, and `SyncManager` are `@MainActor` classes; `SyncManager` is an `ObservableObject` (`SyncManager.swift:4`). The ticker is a `@MainActor` `Task` holding `[weak self]` and checking cancellation each loop (`TimerStore.swift:155-164`).
- `NotificationDelegate` conforms to `UNUserNotificationCenterDelegate` with `nonisolated` methods and is stored as `nonisolated(unsafe)` alongside the store (`NotificationDelegate.swift:4-20`).
- Notification callbacks from `UNUserNotificationCenter` hop back to the main actor with `Task { @MainActor in ... }` before touching published state (`TimerStore.swift:597-647`).
- Model types are `Sendable` value types (`Models.swift:3`, `Models.swift:190`, `Models.swift:204`, `Models.swift:215`).

## Verification limits

What is confirmed:

- Static review of all iOS source, model, view, resource, `mobile/project.yml`, and `ios-build.yml` files, plus the desktop source and sync implementations.
- Desktop Core tests pass in Release across `TimerStoreTests`, `JsonParityTests`, `SyncServiceTests`, `SseParserTests`, `HistoryMergeTests`, `StateMergeTests`, and `SyncUpgradeTests` (132 tests, 0 warnings). The WPF Release build completes with no errors or warnings, and the desktop exe launch was verified locally on Windows 11.
- The self-contained publish, ISCC build, silent install, launch, and silent uninstall were verified locally on Windows 11. Uninstall kept `%LOCALAPPDATA%\LiquidTimer\state.json`.
- `.github/workflows/desktop-build.yml` is configured for `windows-latest` with .NET `10.0.x` to test Core, Release-build the WPF app, publish, build the installer, and upload artifacts.
- Asset checks: icon PNG dimensions/color type from file bytes; `alarm.wav` has a RIFF WAVE header.
- No secrets are stored in the repo.

What is not confirmed:

- No local `xcodebuild`, `swiftc`, simulator run, or device run was performed for the iOS app. The iOS `SyncManager`, SSE, background flush, history merge, and `ContentView` inactive-hook changes have only been statically reviewed; iOS CI compiles the app only, and there are no iOS unit, UI, or runtime tests.
- Notification delivery, background wake-up, haptics, audio session behavior, and exact alarm timing have not been exercised on iOS at runtime.
- Live Firebase auth, sync, and cross-device interop, including ETag/412 conflict paths against a real project, have not been verified here.
- Whether the Swift 6 strict-concurrency build passes and whether the iOS 26 Liquid Glass APIs compile as written can only be confirmed by the CI build or a local Xcode build.
