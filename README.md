# LiquidTimer

A timer app with an iOS 26 SwiftUI client built with native Liquid Glass, plus a Windows desktop client built with WPF and the .NET 10 Fluent theme. Timers are driven by wall-clock timestamps rather than tick counters, so values stay accurate across pauses, resets, backgrounding, and relaunches.

Both clients can sync timers and history through your own free Firebase project. See [docs/SYNC.md](docs/SYNC.md).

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

The Windows desktop client has the same features: timer cards, linked groups, global Start / Stop, the timer editor, adjust dialog, history capped at 1000, settings, alarms, and the same seeded timers. It persists to `%LOCALAPPDATA%\LiquidTimer\state.json` and uses native Windows light/dark theming with a Mica backdrop. The Timers footer shows a Running/Stopped pill, the active Start or Stop button is emphasized while the other is dimmed, and the active tab is marked with an accent pill and underline. Its app icon is a multi-size `AppIcon.ico` (7 sizes, 16 to 256 px) built from the iOS glass icon, embedded in the exe, the window, and the installer.

## Requirements

iOS:

- Xcode 26
- iOS 26 SDK and deployment target
- [XcodeGen](https://github.com/yonaskolb/XcodeGen) to generate the Xcode project (`brew install xcodegen`)

There is no `Package.swift`. The project is defined by `mobile/project.yml`.

Windows desktop:

- Windows 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download)

The desktop solution lives at `desktop/LiquidTimer.Desktop.sln` and uses no third-party packages beyond .NET.

## Quick start

```sh
cd mobile
xcodegen generate
open LiquidTimer.xcodeproj
```

Then pick the `LiquidTimer` scheme and run on an iOS 26 simulator or device. You can also build unsigned from the command line:

```sh
cd mobile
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

Windows desktop, from the repo root:

```sh
dotnet test desktop/LiquidTimer.Core.Tests/LiquidTimer.Core.Tests.csproj -c Release
dotnet build desktop/LiquidTimer.Desktop/LiquidTimer.Desktop.csproj -c Release
```

Then launch `desktop/LiquidTimer.Desktop/bin/Release/net10.0-windows/LiquidTimer.Desktop.exe`. For a debug run you can also use `dotnet run --project desktop/LiquidTimer.Desktop/LiquidTimer.Desktop.csproj`.

### Install on Windows

You can install a prebuilt copy instead of building from source:

- Download `LiquidTimer-Setup.exe` from the `LiquidTimer-Installer` artifact on a successful Desktop Build workflow run, then run it.
- Or grab `LiquidTimer-Portable-win-x64.zip` from the `LiquidTimer-Portable-win-x64` artifact and unzip it anywhere.

To build the installer yourself, you need [Inno Setup 6](https://jrsoftware.org/isdl.php). From the repo root:

```sh
dotnet publish desktop/LiquidTimer.Desktop/LiquidTimer.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o desktop/artifacts/publish
ISCC.exe desktop/installer/LiquidTimer.iss
```

Then run `desktop/artifacts/installer/LiquidTimer-Setup.exe`.

The installer puts the app in `%LOCALAPPDATA%\Programs\LiquidTimer` for the current user, so it needs no admin rights. It adds a Start Menu shortcut and an optional Desktop shortcut (unchecked by default), plus an entry under Apps & Features. Running the installer again over an existing install upgrades it in place: it keeps the same AppId and folder, and closes the running app before replacing files. Uninstalling removes the app and shortcuts but keeps your data in `%LOCALAPPDATA%\LiquidTimer` (`state.json` and `sync.json`).

The installer is not code-signed, so Windows SmartScreen may warn the first time you run it.

## Sync

Sync is optional and off by default. You supply a free Firebase project; the apps use its Realtime Database REST API with anonymous auth and a realtime SSE stream. The stream is the fast path, and a 10 second safety poll keeps running while sync is on and the app is active so missed or stalled stream events are still caught. Both apps need the same API key, database URL, and sync code.

Every sync runs the same pull-merge-push cycle against a persisted base snapshot: the last state each app synced or adopted. Merges are three-way, over base, local, and remote:

- Timer fields merge per field. If only one side changed a field, that change is kept. If both changed the same field, or local deleted a timer that the remote still has, the remote wins. A remote deletion wins.
- History entries merge by `id` over base, local, and remote. If only one side changed an entry, that change is kept. If local deleted an entry, the remote copy comes back; if remote deleted it, the deletion wins, so Clear History reaches every device. Conflicts and new entries go to remote. Without a base snapshot, the lists are unioned with remote copies winning duplicate ids, so a deletion can fail to propagate then. The merged list keeps the newest 1000 entries.
- Setting changes resolve per field the same way: a side that differs from base wins, and the remote breaks a tie.
- Running state (`isRunning` plus each timer's accumulated seconds and start timestamp) moves as one block, not per field. A clean local state takes the remote running state. With a dirty local state and a base snapshot, each side's running state is compared against the base: if only local differs from the base, local wins; if only remote differs, remote wins; if both differ, the later timestamp wins (local dirty time against remote `changedAt`). Without a base snapshot, the timestamp comparison decides. This stops an unrelated local edit from keeping a timer running after another device stopped it. If the merged state is stopped, every timer's start timestamp is cleared.

Both apps write schema `2` documents. They accept legacy schema `1` documents and promote them to `2`, and reject any other schema.

Setup steps, the wire protocol, and limitations are in [docs/SYNC.md](docs/SYNC.md).

## Project layout

```text
LiquidTimer/
├── .github/workflows/
│   ├── desktop-build.yml
│   └── ios-build.yml
├── .gitignore
├── desktop/
│   ├── installer/
│   │   └── LiquidTimer.iss
│   ├── LiquidTimer.Desktop.sln
│   ├── LiquidTimer.Core/
│   │   ├── HistoryMerge.cs
│   │   ├── JsonCodec.cs
│   │   ├── LiquidTimer.Core.csproj
│   │   ├── Models.cs
│   │   ├── SseParser.cs
│   │   ├── StateMerge.cs
│   │   ├── StateStorage.cs
│   │   ├── SyncService.cs
│   │   └── TimerStore.cs
│   ├── LiquidTimer.Core.Tests/
│   │   ├── HistoryMergeTests.cs
│   │   ├── JsonParityTests.cs
│   │   ├── LiquidTimer.Core.Tests.csproj
│   │   ├── SseParserTests.cs
│   │   ├── StateMergeTests.cs
│   │   ├── SyncServiceTests.cs
│   │   ├── SyncUpgradeTests.cs
│   │   ├── TestSupport.cs
│   │   └── TimerStoreTests.cs
│   └── LiquidTimer.Desktop/
│       ├── App.xaml
│       ├── App.xaml.cs
│       ├── app.manifest
│       ├── Assets/AppIcon.ico
│       ├── Controls/TimerCard.cs
│       ├── Dialogs/
│       │   ├── AdjustDialog.cs
│       │   ├── ConfirmDialog.cs
│       │   └── TimerEditorDialog.cs
│       ├── LiquidTimer.Desktop.csproj
│       ├── MainWindow.cs
│       ├── Pages/
│       │   ├── HistoryPage.cs
│       │   ├── SettingsPage.cs
│       │   └── TimersPage.cs
│       ├── Services/AlarmPlayer.cs
│       ├── Theming.cs
│       └── Ui.cs
├── docs/
│   ├── ARCHITECTURE.md
│   ├── SPEC.md
│   └── SYNC.md
├── mobile/
│   ├── project.yml
│   └── Sources/LiquidTimer/
│       ├── App/LiquidTimerApp.swift
│       ├── Models/Models.swift
│       ├── Services/
│       │   ├── AlarmPlayer.swift
│       │   ├── NotificationDelegate.swift
│       │   ├── SyncManager.swift
│       │   └── TimerStore.swift
│       ├── Views/
│       │   ├── AdjustTimerSheet.swift
│       │   ├── ContentView.swift
│       │   ├── HistoryView.swift
│       │   ├── SettingsView.swift
│       │   ├── TimerEditorSheet.swift
│       │   └── TimersView.swift
│       └── Resources/
│           ├── alarm.wav
│           └── Assets.xcassets/
└── README.md
```

The desktop app reuses `mobile/Sources/LiquidTimer/Resources/alarm.wav` as a linked content file.

## CI

`.github/workflows/ios-build.yml` builds an unsigned IPA on a `macos-latest` runner. It runs on `workflow_dispatch`, `push`, and `pull_request`.

The job installs XcodeGen, runs `xcodegen generate`, builds the `LiquidTimer` scheme in Release for `iphoneos` with signing disabled, zips the `.app` into `LiquidTimer-unsigned.ipa`, and uploads:

- `LiquidTimer-unsigned-<sha>` — the IPA, kept for 14 days
- `LiquidTimer-build-log-<sha>` — `build.log`, uploaded even if the build fails

`.github/workflows/desktop-build.yml` runs on `windows-latest`. It triggers on `workflow_dispatch`, and on `push` and `pull_request` when `desktop/**` or the workflow file changes. It installs the .NET 10 SDK, runs the Core tests in Release, builds the WPF desktop project in Release, publishes a self-contained win-x64 build, and builds the Inno Setup installer. It uploads:

- `LiquidTimer-Installer` — `LiquidTimer-Setup.exe`, kept for 30 days
- `LiquidTimer-Portable-win-x64` — the self-contained publish folder zipped, kept for 30 days

## Verification

Desktop:

- `dotnet test desktop/LiquidTimer.Core.Tests/LiquidTimer.Core.Tests.csproj -c Release` — 132 tests pass with 0 warnings.
- `dotnet build desktop/LiquidTimer.Desktop/LiquidTimer.Desktop.csproj -c Release` — builds clean with the embedded `AppIcon.ico`.
- The Release executable was launched locally on Windows 11 and opened a window.
- The self-contained publish and the Inno Setup installer were built locally. A silent install put the exe and `Assets/alarm.wav` in `%LOCALAPPDATA%\Programs\LiquidTimer`, added the Start Menu shortcut, and launched. A silent uninstall removed the install folder and shortcut and left `%LOCALAPPDATA%\LiquidTimer\state.json` in place.

iOS:

- There are no unit, UI, or simulator tests in the repo. CI compiles the app only.
- Local Xcode builds were not run, since no macOS build host was available. The iOS sync code compiles in CI but was not run locally.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the static verification limits.

## Docs

- [Architecture](docs/ARCHITECTURE.md) — layers, timer semantics, alarms, resets, assets, and concurrency.
- [Sync](docs/SYNC.md) — Firebase setup, wire protocol, sync algorithm, and limitations.
- [Spec](docs/SPEC.md) — original requirements.
