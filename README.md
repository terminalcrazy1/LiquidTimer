# LiquidTimer

A SwiftUI timer app for iOS 26, built with native Liquid Glass. Timers are driven by wall-clock timestamps rather than tick counters, so values stay accurate across pauses, resets, backgrounding, and relaunches.

## Features

- **Standalone timers** — count up or count down. A standalone countup timer shows elapsed time; a countdown shows remaining time and counts past zero instead of clamping.
- **Linked groups** — two or more timers that share one `pairID` (the group ID). Each member keeps its own name, direction (count-up or countdown), target, and reset schedule. Enable/disable, manual reset, scheduled reset, and manual adjust change every member together, and groups can mix directions. The card badge shows the group's member count.
- **Global Start / Stop** — runs or pauses every enabled timer together. Disabled timers are left alone.
- **Per-timer controls** — enable toggle, Reset, Adjust, and Edit on each card. Edit opens the timer editor.
- **Timer editor** — add a standalone timer or a linked group, or edit an existing one. A linked group starts with two members; each member has its own name, direction, target, and reset rule. You can add members freely and remove one only while more than two exist. Editing a group loads all its members, and delete asks for confirmation before removing a standalone timer or the whole group.
- **Adjust** — add or subtract time from the value shown on the card: remaining for countdowns, elapsed for count-up timers. The sheet previews the result and applies it without resetting, so `cycleStart` and history stay untouched. Linked group members adjust together. Bringing a countdown back under its target re-arms the alarm.
- **Alarms** — when a countdown reaches zero, an in-app overlay appears with a looping bundled alarm sound and haptic feedback. The alarm fires once per cycle. Enabled countdowns also schedule a local notification for their deadline so you are alerted while the app is in the background.
- **Resets** — manual, or scheduled as daily, weekly, monthly, or custom interval. Each reset writes a history entry with the date range, reset type, final elapsed, and final remaining. Missed scheduled resets are caught up on the next tick, foreground, or launch.
- **History** — newest-first list of reset entries, capped at 1000. Clearable from the toolbar.
- **Settings** — notification permission status with request/refresh actions, alarm sound toggle, and app info.
- **Seeded data** — on first launch the app seeds a linked group with two countdowns: Screen Time (20h) and Violent / FPS (5h).

## Requirements

- Xcode 26
- iOS 26 SDK and deployment target
- [XcodeGen](https://github.com/yonaskolb/XcodeGen) to generate the Xcode project (`brew install xcodegen`)

There is no `Package.swift`. The project is defined by `project.yml`.

## Quick start

```sh
xcodegen generate
open LiquidTimer.xcodeproj
```

Then pick the `LiquidTimer` scheme and run on an iOS 26 simulator or device. You can also build unsigned from the command line:

```sh
xcodegen generate
xcodebuild \
  -project LiquidTimer.xcodeproj \
  -scheme LiquidTimer \
  -configuration Release \
  -sdk iphoneos \
  -destination "generic/platform=iOS" \
  -derivedDataPath build/DerivedData \
  CODE_SIGNING_ALLOWED=NO \
  CODE_SIGNING_REQUIRED=NO \
  CODE_SIGN_IDENTITY="" \
  AD_HOC_CODE_SIGNING_ALLOWED=YES \
  build
```

## Project layout

```text
LiquidTimer/
├── .github/workflows/ios-build.yml
├── .gitignore
├── docs/
│   ├── ARCHITECTURE.md
│   └── SPEC.md
├── project.yml
├── README.md
└── Sources/LiquidTimer/
    ├── App/LiquidTimerApp.swift
    ├── Models/Models.swift
    ├── Services/
    │   ├── AlarmPlayer.swift
    │   ├── NotificationDelegate.swift
    │   └── TimerStore.swift
    ├── Views/
    │   ├── AdjustTimerSheet.swift
    │   ├── ContentView.swift
    │   ├── HistoryView.swift
    │   ├── SettingsView.swift
    │   ├── TimerEditorSheet.swift
    │   └── TimersView.swift
    └── Resources/
        ├── alarm.wav
        └── Assets.xcassets/
```

## CI

`.github/workflows/ios-build.yml` builds an unsigned IPA on a `macos-latest` runner. It runs on `workflow_dispatch`, `push`, and `pull_request`.

The job installs XcodeGen, runs `xcodegen generate`, builds the `LiquidTimer` scheme in Release for `iphoneos` with signing disabled, zips the `.app` into `LiquidTimer-unsigned.ipa`, and uploads:

- `LiquidTimer-unsigned-<sha>` — the IPA, kept for 14 days
- `LiquidTimer-build-log-<sha>` — `build.log`, uploaded even if the build fails

## Verification

There are no unit, UI, or simulator tests in the repo. CI compiles the app only, and local builds were not run while authoring these docs. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the static verification limits.

## Docs

- [Architecture](docs/ARCHITECTURE.md) — layers, timer semantics, alarms, resets, assets, and concurrency.
- [Spec](docs/SPEC.md) — original requirements.
