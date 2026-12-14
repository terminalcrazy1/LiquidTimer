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
- Per-timer enable toggle + reset + schedule; global Start / Stop controls act only on enabled timers.
- Tabs/screens: Timers, History, Settings.
- Pair sync: linked timers stay in sync when started or stopped.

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

## Alarms

- Alarm fires when remaining crosses `<= 0`. Once per cycle only.
- Foreground: loud in-app overlay + loop `alarm.wav` + haptic.
- Background: local notification per enabled active countdown. Schedule at deadline.
- Foreground + launch: catch-up check so missed alarm still shown.

## Resets

- Manual reset available.
- Scheduled reset rules: daily, weekly, monthly, custom.
- History entry records date range, reset type, final values.
- Missed scheduled occurrence: catch-up on next wake/launch.

## Screens

- History: list past reset/cycle entries, newest first.
- Settings: notification permission/status, alarm sound toggle, app info.
- Reset rules configured per timer in the timer editor.

## Verification

- Reviewer static audit of code + spec.
- Manager commit, push, then CI build + IPA artifact.

## Out of scope

- No source, config or test changes in this doc pass.
- Workflow file untouched.
