# LiquidTimer architecture

LiquidTimer is a single iOS target with no external dependencies. SwiftUI views render state held by one `@MainActor` store, and all timer math comes from timestamps stored in `TimerUnit`.

## Layers and files

| Path | Role |
| --- | --- |
| `Sources/LiquidTimer/App/LiquidTimerApp.swift` | `@main` app entry. Creates the shared `TimerStore` and injects it as an environment object (`LiquidTimerApp.swift:3-13`). |
| `Sources/LiquidTimer/Models/Models.swift` | Codable model types, reset scheduling math, and time formatting. |
| `Sources/LiquidTimer/Services/TimerStore.swift` | Single source of truth: persistence, ticker, timer folding, alarms, resets, notifications. |
| `Sources/LiquidTimer/Services/AlarmPlayer.swift` | Foreground alarm audio session, haptics, and looping WAV playback. |
| `Sources/LiquidTimer/Services/NotificationDelegate.swift` | `UNUserNotificationCenterDelegate` and notification auth state mapping. |
| `Sources/LiquidTimer/Views/ContentView.swift` | Ambient background, tab bar, scene-phase hooks, alarm overlay. |
| `Sources/LiquidTimer/Views/TimersView.swift` | Timer cards, global Start/Stop, add/edit entry points. |
| `Sources/LiquidTimer/Views/TimerEditorSheet.swift` | Add/edit form, target pickers, reset-rule editor, confirmed delete. |
| `Sources/LiquidTimer/Views/AdjustTimerSheet.swift` | Adjust sheet: add/subtract duration with a result preview. |
| `Sources/LiquidTimer/Views/HistoryView.swift` | Newest-first history list and clear action. |
| `Sources/LiquidTimer/Views/SettingsView.swift` | Notification permission, alarm sound toggle, app info. |
| `Sources/LiquidTimer/Resources/` | `alarm.wav` and the `Assets.xcassets` catalog. |
| `project.yml` | XcodeGen project definition. |
| `.github/workflows/ios-build.yml` | Unsigned IPA CI build. |

## Data model and persistence

### Types

- `TimerKind` is `standaloneUp`, `standaloneDown`, or `linkedPair` (`Models.swift:3-30`). `isCountdown` is true for `standaloneDown` and `linkedPair`.
- `ResetRule` is a Codable enum: `.none`, `.daily(hour:minute:)`, `.weekly(weekday:hour:minute:)`, `.monthly(day:hour:minute:)`, `.custom(intervalSeconds:anchor:)` (`Models.swift:44-143`).
- `TimerUnit` holds identity, name, kind, `targetSeconds`, `accumulatedSeconds`, optional `startedAt`, `cycleStart`, `resetRule`, `alarmFired`, `isEnabled`, and optional `pairID` (`Models.swift:145-157`).
- `HistoryEntry` stores `unitID`, `unitName`, `resetType` (`.manual` or `.scheduled`), `periodStart`, `periodEnd`, `finalElapsed`, and `finalRemaining` (`Models.swift:159-168`, `Models.swift:32-42`).
- `AppState` holds `units`, `history`, `isRunning`, `soundEnabled` (default true), and `hasSeeded` (`Models.swift:170-176`).
- `TimeFormat` formats `H:MM:SS` clocks and durations; negative clocks get a leading minus (`Models.swift:178-212`).

### Storage

`TimerStore` persists the full `AppState` as pretty-printed JSON with ISO 8601 dates at `Application Support/LiquidTimer/state.json`, written atomically (`TimerStore.swift:34-61`). Load failures fall back to an empty `AppState`; init then takes the seed path, which writes a fresh state (`TimerStore.swift:18-30`).

Seeding runs once when there are no units and `hasSeeded` is false. It creates a linked pair with `pairID`: Screen Time at 20h and Violent / FPS at 5h (`TimerStore.swift:63-92`).

## Timer semantics

### Timestamp truth

Elapsed time is always derived from the current date, never from a counter (`TimerStore.swift:100-112`):

```text
elapsed(at)   = accumulatedSeconds + max(0, at - startedAt)   when startedAt != nil
              = accumulatedSeconds                           otherwise
remaining(at) = targetSeconds - elapsed(at)                  (no clamp)
```

Countdowns keep counting negative past zero, shown in red in the UI (`TimersView.swift:231-237`).

A unit is "live" when `state.isRunning`, `isEnabled`, and `startedAt != nil` are all true (`TimerStore.swift:114-120`).

### Start and Stop

`start()` is a no-op if `state.isRunning` is already true. It sets `isRunning = true` and stamps `startedAt = now` on enabled units that are not already started (`TimerStore.swift:155-166`).

`stop()` folds elapsed time into `accumulatedSeconds` for every unit with a `startedAt`, clears `startedAt`, and sets `isRunning = false` (`TimerStore.swift:168-179`). Both call `save()`, reschedule notifications, and `start` also runs a `tick`.

### Enable toggle and pair sync

`setEnabled(id:enabled:)` reads the unit's `pairID`. If set, every unit with that `pairID` is updated together; otherwise only the target unit changes (`TimerStore.swift:183-211`).

- Enabling while globally running stamps `startedAt = now` on units that have none.
- Disabling folds active time and clears `startedAt`.
- Disabled units keep their accumulated time but are skipped by global Start/Stop and by alarms.
- Manual reset and adjust build the same `pairID` target set before changing units.

### Ticker and display refresh

`TimerStore` starts a `@MainActor` task that sleeps 250 ms and calls `tick(now:)` (`TimerStore.swift:129-138`). Views use `TimelineView(.periodic(from:by: 0.25))` so displayed values update from the same date source without mutating state (`TimersView.swift:127-131`).

`tick` checks alarms first, then scheduled resets, so a target crossing that happened earlier in a cycle is reported even if a reset is also due. On change it saves state and reschedules notifications (`TimerStore.swift:140-151`).

### Editing

- `addStandalone` trims names with fallbacks ("Timer", "Countdown"), clamps targets to 0, and coerces `linkedPair` to `standaloneDown` (`TimerStore.swift:407-424`).
- `addPair` creates two `linkedPair` units sharing a new `pairID`; each gets its own target and reset rule (`TimerStore.swift:426-464`).
- `updateUnit` changes name, target, and rule. Changing the target clears `alarmFired`. Changing the rule sets `cycleStart = now` so new schedules do not generate retroactive catch-up history. It then ticks and reschedules notifications (`TimerStore.swift:466-484`).
- `deleteUnit` removes the unit and every member of its pair, then reschedules notifications (`TimerStore.swift:486-495`).
- `pairPartner(of:)` returns the other member of a unit's pair, if any (`TimerStore.swift:497-500`).

## Alarms

A countdown alarms when remaining crosses `<= 0` and has not already fired this cycle. `checkAlarms` requires the unit to be enabled, globally running, started, a countdown, with `targetSeconds > 0` and `alarmFired == false`. Matching units set `alarmFired = true`; if any matched, `activateAlarm` shows the overlay and starts audio (`TimerStore.swift:364-386`).

The overlay (`AlarmOverlayView`) lists the fired timer names and offers Stop Alarm, which clears the overlay and stops the player (`TimerStore.swift:388-398`, `ContentView.swift:76-125`). Timers keep running after dismissal; `alarmFired` prevents a second alert until a reset, target edit, or adjust back under target clears it.

### AlarmPlayer

`AlarmPlayer.start(soundEnabled:)` configures an `AVAudioSession` in `.playback` with `.defaultToSpeaker`, fires a notification-error haptic plus `kSystemSoundID_Vibrate`, and returns early if sound is disabled. With sound enabled it plays system sound 1005, then tries to loop the bundled `alarm.wav` at volume 1.0. Missing resources are ignored and playback errors fall back to system sound 1005 (`AlarmPlayer.swift:6-31`, `AlarmPlayer.swift:39-47`). `stop()` stops the player and deactivates the audio session (`AlarmPlayer.swift:33-37`).

### Local notifications

`rescheduleNotifications` removes all pending requests, then, only while globally running, schedules one time-interval request for each enabled, started, countdown unit with a positive target and remaining time, not yet fired. Requests use identifier `deadline-<unitID>`, a time-sensitive interruption level, default sound when `soundEnabled` is on, and a trigger of `max(1, remaining)` seconds. If permission is not determined, authorization is requested first (`TimerStore.swift:558-588`). Permission is requested with `.alert`, `.sound`, and `.badge` (`TimerStore.swift:538-545`).

`NotificationDelegate` is set on `UNUserNotificationCenter.current()` during store init (`TimerStore.swift:14`, `TimerStore.swift:21`). Its `willPresent` handler lets notifications show as banner, list, and sound while the app is foregrounded (`NotificationDelegate.swift:4-20`). `NotificationAuthState` maps `UNAuthorizationStatus` for display in Settings (`NotificationDelegate.swift:22-51`).

### Catch-up

`processCatchUp` runs `checkAlarms(trigger: true)`, then `processScheduledResets`, saves if anything changed, and reschedules notifications (`TimerStore.swift:525-534`). It is called on store init (launch) and whenever `scenePhase` becomes `.active` (`TimerStore.swift:29`, `ContentView.swift:66-72`). This catches alarms and scheduled resets missed while the app was suspended or terminated, because `isRunning`, `startedAt`, and saved state restore on launch. Backgrounding saves state and reschedules notifications (`TimerStore.swift:520-523`).

## Resets

### Manual reset

`manualReset(id:)` targets the unit and, if it has a `pairID`, every member of the pair. For each target it snapshots elapsed and remaining at `now` and appends a `.manual` history entry covering that member's `cycleStart` to `now`. It then zeroes accumulated time, sets `cycleStart = now`, clears `alarmFired`, and restarts `startedAt = now` if the member was live; paused members get `startedAt = nil`. It saves and reschedules notifications (`TimerStore.swift:215-249`).

### Manual adjust

`adjust(id:elapsedDelta:now:)` reads the anchor's elapsed time at `now`, computes `max(0, currentElapsed + elapsedDelta)`, and writes that same value to every member of its pair (or just the unit when standalone). Live members restart at `now`; paused members store the new elapsed as `accumulatedSeconds` and clear `startedAt`. Countdowns whose new elapsed is under target clear `alarmFired`, which re-arms the alarm. `cycleStart` and history are not touched, and the method has no early return for a zero delta. It saves, reschedules notifications, and ticks (`TimerStore.swift:253-278`).

The caller passes an elapsed delta, not a displayed delta. For countdowns, adding displayed time means subtracting elapsed time, so `AdjustTimerSheet` negates the signed amount before calling the store (`AdjustTimerSheet.swift:65-71`).

### Scheduled resets

`ResetRule.nextDue(after:)` returns the first occurrence strictly after a date (`Models.swift:52-103`):

- `daily` / `weekly` use `Calendar.nextDate` with `.nextTime` matching.
- `monthly` clamps the chosen day to the month length and scans forward month by month, up to 48 months.
- `custom` requires `intervalSeconds >= 1` and returns the anchor or the next anchor-aligned step after the date.
- `none` returns nil.

`processScheduledResets` groups units by `pairID`, with unpaired units in their own single-member groups. Within each group it loops up to 500 times per call: it takes `nextDue(after: cycleStart)` for every member with a non-`none` rule, picks the earliest due date, and stops when there is none or it is after `now` (`TimerStore.swift:282-352`).

At each due date every member of the group resets, including a pair partner whose own rule is `.none`. For each member it records elapsed and remaining at `dueDate`, zeroes accumulated time, sets `cycleStart = dueDate`, clears `alarmFired`, and restarts from `dueDate` only if the member was live at that moment (`TimerStore.swift:316-336`). Because the tick and catch-up paths call this repeatedly, missed occurrences are replayed in order on the next tick, foreground, or launch.

Entries from all groups are sorted by `periodEnd` before appending, so history interleaves groups chronologically; entries at the same instant keep their selection order (`TimerStore.swift:341-348`). `appendHistory` trims the oldest entries beyond `historyLimit` (1000) (`TimerStore.swift:12`, `TimerStore.swift:354-360`). `clearHistory` empties the list (`TimerStore.swift:400-403`).

## UI and Liquid Glass

`ContentView` layers an `AmbientBackground` (light/dark gradients with blurred color circles) behind a three-tab `TabView`: Timers, History, Settings. The alarm overlay sits on top with a higher z-index and fade/scale animation (`ContentView.swift:3-74`). Views use native Liquid Glass APIs: `GlassEffectContainer`, `.glassEffect(_:in:)`, `.buttonStyle(.glass)`, and `.buttonStyle(.glassProminent)` throughout `TimersView`, `ContentView`, `HistoryView`, and `SettingsView`.

- **Timers tab:** cards show the timer name, mode badge, pair badge, enable toggle, large value block, status pill (Disabled, Running, Paused, Ready), reset-rule summary, and three action buttons: Reset (manual reset), Adjust (opens `AdjustTimerSheet`), and Edit (opens the editor). The add button sits in the top toolbar. Global Start/Stop sits in a bottom glass bar and acts on enabled timers; each button is disabled when the action would be a no-op (`TimersView.swift:83-118`, `TimersView.swift:149-226`). `AdjustTimerSheet` shows the current displayed value, an Add/Subtract picker, hour/minute/second steppers, and a result preview; Apply is disabled for a zero delta (`AdjustTimerSheet.swift:22-140`).
- **Editor:** add mode picks a kind and shows one or two sets of name/target steppers plus reset-rule editors; edit mode loads the unit and its pair partner and offers a destructive Delete button with a confirmation dialog. Confirming removes a standalone timer or both members of a linked pair and cancels their pending notifications (`TimerEditorSheet.swift:209-225`, `TimerEditorSheet.swift:177-185`). Rule kinds are None, Daily, Weekly, Monthly, and Custom Interval (`TimerEditorSheet.swift:245-277`). Rule changes apply from save time.
- **History tab:** renders `state.history.reversed()` newest first, with period range, reset-type badge, final elapsed, and final remaining; negative remaining is red. Toolbar clears history (`HistoryView.swift:3-64`, `HistoryView.swift:66-121`).
- **Settings tab:** shows notification permission label with Allow / Open System Settings and Refresh buttons, the loud in-app alarm toggle, and an info card with timer/history counts and hardcoded version text "1.0" (`SettingsView.swift:33-163`).

## Assets and project config

- `AppIcon.appiconset/Contents.json` maps a single `AppIcon-1024.png` for default, dark, and tinted appearances (`Resources/Assets.xcassets/AppIcon.appiconset/Contents.json`). The PNG is 1024x1024 RGB with no alpha channel.
- `alarm.wav` is a RIFF WAVE file (about 176 KB) loaded from the bundle by filename `alarm` (`AlarmPlayer.swift:18-20`).
- `Assets.xcassets` contains an `AccentColor` colorset; `project.yml` sets `ASSETCATALOG_COMPILER_APPICON_NAME: AppIcon` and `ASSETCATALOG_COMPILER_GLOBAL_ACCENT_COLOR_NAME: AccentColor`.
- `project.yml` defines app target `LiquidTimer` with recursive source path `Sources/LiquidTimer`, bundle ID `com.terminalcrazy1.LiquidTimer`, iOS 26.0 deployment, Swift 6.0, `SWIFT_STRICT_CONCURRENCY: complete`, device family 1,2, portrait orientation, and generated Info.plist. The scheme is `LiquidTimer` (`project.yml:1-41`).

## Concurrency

The code targets Swift 6 with complete strict concurrency checking.

- `TimerStore` and `AlarmPlayer` are `@MainActor` classes; the ticker is a `@MainActor` `Task` holding `[weak self]` and checking cancellation each loop (`TimerStore.swift:5`, `TimerStore.swift:129-138`).
- `NotificationDelegate` conforms to `UNUserNotificationCenterDelegate` with `nonisolated` methods and is stored as `nonisolated(unsafe)` alongside the store (`NotificationDelegate.swift:4-20`, `TimerStore.swift:14`).
- Notification callbacks from `UNUserNotificationCenter` hop back to the main actor with `Task { @MainActor in ... }` before touching published state (`TimerStore.swift:466-483`).
- Model types are `Sendable` value types (`Models.swift:3`, `Models.swift:145`, `Models.swift:159`, `Models.swift:170`).

## Verification limits

What is confirmed:

- Static review of all source, model, view, resource, `project.yml`, and workflow files.
- Asset checks: icon PNG dimensions/color type from file bytes; `alarm.wav` has a RIFF WAVE header.

What is not confirmed:

- No local `xcodebuild`, `swiftc`, simulator run, or device run was performed. CI compiles the app only; there are no unit, UI, or runtime tests.
- Notification delivery, background wake-up, haptics, audio session behavior, and exact alarm timing have not been exercised at runtime.
- Whether the Swift 6 strict-concurrency build passes and whether the iOS 26 Liquid Glass APIs compile as written can only be confirmed by the CI build or a local Xcode build.
