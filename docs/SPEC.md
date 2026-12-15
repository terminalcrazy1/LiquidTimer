# LiquidTimer spec

## Repo + CI

- No `Package.swift`. XcodeGen `project.yml` generate `.xcodeproj`.
- Scheme name `LiquidTimer`. CI runs `xcodegen generate`, then `xcodebuild` Release unsigned, then zip IPA.
- Targets iOS 26, Swift 6.
- `.github/workflows/ios-build.yml` stay unchanged. Existing workflow builds unsigned IPA.
- App entry point `@main` App struct.

## UI — native Liquid Glass

- Built with native Liquid Glass. Use `GlassEffectContainer`, `.glassEffect`, glass button style.
- Glass cards for timer rows + panels.
- Per-timer enable toggle + Reset + Adjust + Edit; global Start / Stop controls act only on enabled timers.
- Tabs/screens: Timers, History, Settings.
- Pair sync: linked timers stay in sync when started or stopped. Sync also covers enable/disable, manual reset, scheduled reset, and manual adjust.
- Toolbar polish: the plus button and the History delete (clear history) button use native toolbar button styling only, with no extra `.glass` button style that would draw a double outline.

## App icon

- Valid `.appiconset` in asset catalog.
- One 1024x1024 PNG. Opaque, no alpha channel.
- Art: glass droplet.

## Data model

- `Codable` model. Persist `AppState` as JSON.
- Types: `TimerUnit`, mode, `ResetRule`, `HistoryEntry`, `AppState`.
- Seed one linked pair with two timers:
  - Screen Time — 20h
  - Violent / FPS — 5h

## Timer logic

- Truth is timestamp. Elapsed comes from stored start timestamp formula, not tick counters.
- Global Start sets start timestamp for enabled timers. Global Stop clears active state.
- Per-timer toggle enables/disables a timer; linked pair members sync.
- Manual reset on either linked pair member resets both members together. Each member logs a manual history entry with its final values at the reset instant. Both restart from 0 and keep running if they were active.
- Manual Adjust: the card's Adjust action opens an adjust sheet to add or subtract duration from the displayed value (remaining for countdowns, elapsed for count-up) without resetting. The displayed delta is converted to an elapsed delta (adding remaining reduces elapsed; subtracting remaining increases elapsed, so remaining may go negative) and applied in place: resulting elapsed = max(0, current elapsed + elapsed delta), identical for the anchor and all linked pair members. Adjust does not change `cycleStart` or create a history entry. Live timers restart at now from the adjusted elapsed; paused timers store it as accumulated seconds. Countdown alarms re-arm if the adjusted elapsed is below target, and state is saved, notifications rescheduled, and a tick run.

## Alarms

- Alarm fires when remaining crosses `<= 0`. Once per cycle only.
- Foreground: loud in-app overlay + loop `alarm.wav` + haptic.
- Background: local notification per enabled active countdown. Schedule at deadline.
- Foreground + launch: catch-up check so missed alarm still shown.

## Resets

- Manual reset available on every timer. For a linked pair, resetting either member resets all members together and records a manual history entry per member.
- Scheduled reset rules: daily, weekly, monthly, custom. Linked pair members stay in sync on scheduled resets.
- History entry records date range, reset type, final values.
- Manual Adjust changes elapsed time without resetting: it is not a reset, leaves `cycleStart` unchanged, and adds no history entry. It stays in sync across linked pair members.
- Missed scheduled occurrence: catch-up on next wake/launch.

## Screens

- Timer card: enable toggle, Reset, Adjust, and a clear Edit affordance on every card. Edit is labeled clearly and is not hidden behind a Schedule label.
- Timer editor: edits name, target duration, and scheduled reset rule. In edit mode, a Delete action with confirmation removes a standalone timer or both members of a linked pair and cancels pending notifications.
- History: list past reset/cycle entries, newest first.
- Settings: notification permission/status, alarm sound toggle, app info.
- Reset rules configured per timer in the timer editor.
- Toolbar buttons use native toolbar styling; do not layer an extra `.glass` button style on the plus or clear-history buttons.

## Verification

- Reviewer static audit of code + spec.
- Manager commit, push, then CI build + IPA artifact.

## Out of scope

- No source, config or test changes in this doc pass.
- Workflow file untouched.
