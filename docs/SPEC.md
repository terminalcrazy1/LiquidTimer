# LiquidTimer spec

## Repo + CI

- No `Package.swift`. XcodeGen `mobile/project.yml` generates `mobile/LiquidTimer.xcodeproj`.
- Scheme name `LiquidTimer`. CI runs `xcodegen generate`, then `xcodebuild` Release unsigned, then zip IPA.
- Targets iOS 26, Swift 6.
- `.github/workflows/ios-build.yml` builds the app from `mobile/` and produces the unsigned IPA.
- App entry point `@main` App struct.

## UI — native Liquid Glass

- Built with native Liquid Glass. Use `GlassEffectContainer`, `.glassEffect`, glass button style.
- Glass cards for timer rows + panels.
- Per-timer enable toggle + Reset + Adjust + Edit; global Start / Stop controls act only on enabled timers.
- Tabs/screens: Timers, History, Settings.
- Linked group sync: members of a linked group stay in sync when started or stopped. Sync also covers enable/disable, manual reset, scheduled reset, and manual adjust. These actions apply to every member of the group together.
- Toolbar polish: the plus button and the History delete (clear history) button use native toolbar button styling only, with no extra `.glass` button style that would draw a double outline.

## App icon

- Valid `.appiconset` in asset catalog.
- One 1024x1024 PNG. Opaque, no alpha channel.
- Art: glass droplet.

## Data model

- `Codable` model. Persist `AppState` as JSON.
- Types: `TimerUnit`, mode, `ResetRule`, `HistoryEntry`, `AppState`.
- Timer mode values: `standaloneUp`, `standaloneDown`, `linkedUp`, `linkedDown`. Standalone timers are count-up or countdown.
- A linked group has 2 or more members, with no fixed upper limit: pairs, triplets, quadruplets, and so on. Members share a group ID.
- Each member has its own direction, either count-up or countdown. A group can mix both, for example a countdown member and a count-up member.
- Each member keeps its own name, target duration (used by countdowns), and scheduled reset rule.
- Legacy migration: a persisted `linkedPair` decodes and migrates to `linkedDown`, preserving its group.
- Seed one linked group with two countdown members:
  - Screen Time — 20h
  - Violent / FPS — 5h

## Timer logic

- Truth is timestamp. Elapsed comes from stored start timestamp formula, not tick counters.
- Global Start sets start timestamp for enabled timers. Global Stop clears active state.
- Per-timer toggle enables/disables a timer. In a linked group, enabling or disabling any member applies to all members together.
- Manual reset on any linked group member resets all members of that group together. Each member logs a manual history entry with its final values at the reset instant. All members restart from 0 and keep running if they were active.
- Manual Adjust: the card's Adjust action opens an adjust sheet to add or subtract duration from the displayed value (remaining for countdowns, elapsed for count-up) without resetting. The displayed delta is converted to an elapsed delta (adding remaining reduces elapsed; subtracting remaining increases elapsed, so remaining may go negative) and applied in place: resulting elapsed = max(0, current elapsed + elapsed delta), identical for the anchor and all members of its linked group. Adjust does not change `cycleStart` or create a history entry. Live timers restart at now from the adjusted elapsed; paused timers store it as accumulated seconds. Countdown alarms re-arm if the adjusted elapsed is below target, and state is saved, notifications rescheduled, and a tick run.

## Alarms

- Alarm fires when remaining crosses `<= 0`. Once per cycle only.
- Foreground: loud in-app overlay + loop `alarm.wav` + haptic.
- Background: local notification per enabled active countdown member (including countdown members of a mixed group). Schedule at deadline.
- Foreground + launch: catch-up check so missed alarm still shown.

## Resets

- Manual reset available on every timer. For a linked group, resetting any member resets all members together and records a manual history entry per member.
- Scheduled reset rules: daily, weekly, monthly, custom. Each member of a linked group keeps its own rule; a due reset on any member resets the whole group together.
- History entry records date range, reset type, final values, and is recorded per member.
- Manual Adjust changes elapsed time without resetting: it is not a reset, leaves `cycleStart` unchanged, and adds no history entry. It stays in sync across all members of a linked group.
- Missed scheduled occurrence: catch-up on next wake/launch.

## Screens

- Timer card: enable toggle, Reset, Adjust, and a clear Edit affordance on every card. Edit is labeled clearly and is not hidden behind a Schedule label. Mode badges and labels show linked group plus the member count.
- Timer editor: edits name, target duration, direction, and scheduled reset rule. For a linked group, it shows a section per member, each with its own direction picker (count-up or countdown), and controls to add a member or remove a member. A new linked group starts with two members. Edit mode loads all members of the group.
- Removing members keeps at least 2 members in a linked group.
- In edit mode, a Delete action with confirmation removes a standalone timer, or deletes a linked group and all of its members, and cancels pending notifications.
- History: list past reset/cycle entries, newest first.
- Settings: notification permission/status, alarm sound toggle, app info.
- Reset rules configured per timer in the timer editor.
- Toolbar buttons use native toolbar styling; do not layer an extra `.glass` button style on the plus or clear-history buttons.

## Verification

- Reviewer static audit of code + spec.
- iOS CI only compiles and packages; it does not run unit tests.
- Manager commit, push, then CI build + IPA artifact.
- Desktop: `.github/workflows/desktop-build.yml` runs the 132 Core tests, a WPF Release build, a self-contained `win-x64` publish, and the Inno Setup installer. See `docs/SYNC.md` for sync behavior.

## Sync (summary)

Optional Firebase Realtime Database sync. Anonymous auth. API key, database URL, and 12-char sync code stay local. Full detail in `docs/SYNC.md`.

- Transport: SSE stream while active, plus a 10s safety poll that always runs while active and enabled. SSE stays the fast path.
- Cycle: pull, merge, push against a persisted base snapshot (`lastSyncedState` on iOS, `lastSyncedStateJson` on desktop).
- Merge rules: history merges base-aware three-way per id (remote wins conflicts and deletions; a local deletion is restored when remote still has the entry; Clear History propagates; base-nil falls back to a remote-primary union), sorted by `periodEnd` then id, capped at 1000; units merge per field, remote wins same-field and deletion conflicts; settings (scalars) remote wins ties; runtime (`isRunning` plus each unit's `accumulatedSeconds`/`startedAt`) comes whole from one side.
- Runtime preference: clean local prefers remote. Dirty local with a base snapshot compares each side with base runtime equality (`isRunning` plus per-unit `accumulatedSeconds`/`startedAt`, ignoring idle zero units): only local changed -> local; only remote changed -> remote; both changed -> local if `dirtyAt >= remote changedAt`, else remote. No base -> timestamp comparison. Unrelated local edits no longer keep a device running after the other device stopped.
- Stopped state clears every unit's `startedAt`. `TimerStore` counts `startedAt` toward elapsed only while running, and `applyRemote` sanitizes stopped snapshots.
- HTTP 412: re-pull, merge, retry once. A local save that races a fetch re-runs the cycle. An own echo is never applied.

## DB versioning

- Current schema is 2. All writes use schema 2.
- Legacy schema 1 is accepted and promoted with a conditional push. Any other version fails with `Unsupported sync schema N`.
- Older schema-1-only clients reject schema-2 documents. Recommended Firebase write rule requires `schema` 2.
- Robust decode: `ResetRule.none` is `{"none":true}`. Legacy `{}`, missing `resetRule`, and missing, null, or numeric-key arrays are accepted. iOS decode errors include the coding path.

## Desktop

- WPF client on `net10.0-windows`, parity with iOS. Core logic lives in `desktop/LiquidTimer.Core`.
- `desktop-build.yml` runs the 132 Core tests, WPF Release build, self-contained publish, and Inno Setup installer.
- Desktop UI: Timers footer shows a Running/Stopped pill with Start emphasized when stopped and Stop emphasized when running; disabled buttons are dimmed; the active nav tab uses an accent pill and underline while inactive tabs are muted.
- Multi-size `AppIcon.ico` (16–256) is embedded as the exe icon, used as the WPF `Window.Icon`, and set as `SetupIconFile`.
- Installer: in-place upgrade via the same `AppId`, `CloseApplications`, preserves `%LOCALAPPDATA%` data.
- Not yet: auto-update, downgrade guard, AppMutex.

## Out of scope

- No source, config or test changes in this doc pass.
- Workflow file untouched.
