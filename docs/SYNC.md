# Sync

LiquidTimer can sync timers and history between the iOS app and the Windows desktop app through your own free Firebase project. Both apps talk to Firebase Realtime Database over its REST API, signed in as an anonymous Firebase user, and share one document per sync code.

There is no backend server to run. You bring the Firebase project, and both apps bring the same API key, database URL, and sync code.

Source: `Sources/LiquidTimer/Services/SyncManager.swift` and `desktop/LiquidTimer.Core/SyncService.cs`.

## Firebase setup (Spark free plan)

The Spark plan is free and needs no billing account. It has usage quotas, so keep an eye on them if you poll from many devices or store large histories.

1. Create a project at the Firebase console.
2. Create a Realtime Database. Copy the database URL it shows. It must be an `https://` URL; both apps reject anything else.
3. Open Authentication, get started, and enable the Anonymous sign-in provider.
4. Copy the Web API key from project settings.
5. Set database rules so only signed-in clients can read and write:

   ```json
   {
     "rules": {
       ".read": "auth != null",
       ".write": "auth != null"
     }
   }
   ```

   This is a prototype rule. Any anonymous user who knows the project can reach the database, so the sync code is the only thing separating one timer set from another.

6. Enter the API key, database URL, and a sync code in Settings on iOS and in Settings on the desktop app. Use the same values on both. Either app can generate a sync code; copy it to the other.

The API key, database URL, sync code, and refresh token are stored locally and never committed to this repo. Keep your own values out of issues, screenshots, and commits.

## Sync code

A sync code is 12 lowercase characters drawn from `abcdefghjkmnpqrstuvwxyz23456789`. The alphabet leaves out `0`, `1`, `i`, `l`, and `o` because they are easy to misread. Both apps trim and lowercase what you type, and reject codes containing `/`, `?`, `#`, or whitespace.

## Wire protocol

For each request the app keeps a short-lived Firebase ID token. It gets one by posting `{ "returnSecureToken": true }` to

```text
https://identitytoolkit.googleapis.com/v1/accounts:signUp?key=<apiKey>
```

and refreshes it by posting form data `grant_type=refresh_token&refresh_token=<token>` to

```text
https://securetoken.googleapis.com/v1/token?key=<apiKey>
```

The refresh token is saved locally. If a request gets HTTP 401, the app refreshes once and retries. Refresh tokens expire on Firebase's schedule, so the app may sign up a fresh anonymous user when refresh fails.

The sync document lives at one path:

```text
<databaseUrl>/sync/<syncCode>.json
```

Requests pass the ID token as `?auth=<idToken>` and send `X-Firebase-ETag: true` so Firebase returns the document's `ETag`.

The document body is an envelope:

```json
{
  "schema": 1,
  "updatedAt": 1765781400123,
  "changedAt": 1765781399450,
  "deviceId": "A1B2C3D4-...",
  "state": { "units": [], "history": [], "isRunning": false, "soundEnabled": true, "hasSeeded": true }
}
```

- `schema` is `1`. An unknown schema is an error.
- `updatedAt` is milliseconds since the Unix epoch. It is the revision of the push: a push never reuses an older value; it uses now, or the last known remote value plus one.
- `changedAt` is milliseconds since the Unix epoch of when the local state last changed. A clean initial push with no local change sends `0`. Envelopes from older app versions have no `changedAt`; the app falls back to `updatedAt` for those.
- `deviceId` is the app's own UUID, generated once per install. It lets the app recognize its own writes.
- `state` is the whole `AppState`, identical in shape on both apps.

JSON matches Swift's `Codable` layout. Dates are ISO 8601 UTC with second precision, like `2026-12-14T09:30:00Z`. UUIDs are uppercase strings. `ResetRule` is a single-key object: `{"none":{}}`, `{"daily":{"hour":h,"minute":m}}`, `{"weekly":{"weekday":w,"hour":h,"minute":m}}`, `{"monthly":{"day":d,"hour":h,"minute":m}}`, or `{"custom":{"intervalSeconds":n,"anchor":"...Z"}}`. Timer `kind` values are `standaloneUp`, `standaloneDown`, `linkedUp`, and `linkedDown`.

## Sync algorithm

Every sync runs the same cycle. Both apps do this:

1. `GET` the document with `X-Firebase-ETag: true`.
2. If the document is missing or `null`, push the local state with no `If-Match`.
3. If the remote `updatedAt` is at or below the last value seen, the app already handled that revision. It pushes pending local changes if any, otherwise reports `Synced`.
4. If the remote `deviceId` is the app's own, it records the revision but never applies it. This handles an echo of the app's own write. If local changes are still pending, it pushes them.
5. If the local state has no pending changes, the app adopts the remote state.
6. If the local state is dirty, it compares two tuples: remote `(changedAt, lowercase deviceId)` against local `(changedAt, lowercase deviceId)`. A higher `changedAt` wins. On equal `changedAt`, the lexicographically larger lowercase `deviceId` wins.
7. If the remote tuple wins, the app adopts the remote state and clears the dirty flag.
8. Otherwise the local tuple wins, so it sends a conditional `PUT` with `If-Match: <etag>`.
9. On HTTP 412 the app re-pulls once and retries. A second 412 reports a conflict error.

This is last-change-wins on the whole state: the latest timer change wins, even if a stale offline push arrives after it. There is no field merge.

### When sync runs

- Every local save marks the state dirty and schedules a push after a 1 second debounce.
- While sync is enabled and the app is active, it polls every 10 seconds. Polls stop when sync is disabled or the app goes to the background.
- Sync also runs on launch and when the app returns to the foreground.
- "Sync Now" runs a cycle on demand.

### Status

The apps report one of: Disabled, Idle, Syncing…, Synced, or Error with a message. Errors include invalid configuration, HTTP failures, an unknown schema, and a conflict that survives the retry. A failed sync does not clear the dirty flag, so the next cycle tries again.

## Config storage

Synced `AppState` never carries sync settings. They live apart from it on each device.

| | iOS | Desktop |
| --- | --- | --- |
| Sync settings | `UserDefaults` keys `enabled`, `apiKey`, `databaseUrl`, `syncCode` | `%LOCALAPPDATA%\LiquidTimer\sync.json` |
| Refresh token and remote bookmarks | `UserDefaults` keys `refreshToken`, `deviceId`, `lastRemoteUpdatedAt`, `lastRemoteETag` | Same file, `refreshToken` / `deviceId` / `lastRemoteUpdatedAt` / `lastRemoteETag` fields |
| Pending local changes | `UserDefaults` keys `dirty`, `dirtyAtMs` | Same file, `dirty` / `dirtyAtMs` fields |
| Timer state | `Application Support/LiquidTimer/state.json` | `%LOCALAPPDATA%\LiquidTimer\state.json` |

Each device keeps its own `deviceId`, refresh token, last remote `updatedAt`, last remote ETag, and pending dirty state. Dirty state survives restarts: it is restored on launch and cleared when a push commits or the app adopts a remote state.

## Limitations

- Last-change-wins covers the whole state. A push overwrites the other device's timers, settings, and history.
- If two devices edit history or timers at the same time, one device's edits can be dropped. The latest change wins: the device whose change has the later `changedAt` wins, with the larger lowercase `deviceId` breaking equal timestamps. A stale offline push cannot overwrite a newer change.
- Dirty state persists across restarts, so an edit made while offline is pushed once the app syncs again.
- The sync code is a shared secret. Anyone with the code, the database URL, and the API key can read and write the document.
- Anonymous auth creates users, not accounts tied to a person. The database rules above allow any anonymous user; they do not grant ownership per user or per sync code.
- The Spark plan's free quotas apply to auth requests, bandwidth, and storage. This doc does not list current numbers; check Firebase's pricing page.
