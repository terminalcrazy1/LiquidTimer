# Sync

LiquidTimer can sync timers and history between the iOS app and the Windows desktop app through your own free Firebase project. Both apps talk to Firebase Realtime Database over its REST API, signed in as an anonymous Firebase user, and share one document per sync code.

There is no backend server to run. You bring the Firebase project, and both apps bring the same API key, database URL, and sync code.

Source: `mobile/Sources/LiquidTimer/Services/SyncManager.swift`, `desktop/LiquidTimer.Core/SyncService.cs`, `StateMerge.cs`, `HistoryMerge.cs`, and `SseParser.cs`.

## Firebase setup (Spark free plan)

The Spark plan is free and needs no billing account. It has usage quotas, so keep an eye on them if you poll from many devices or store large histories.

1. Create a project at the Firebase console.
2. Create a Realtime Database. Copy the database URL it shows. It must be an `https://` URL; both apps reject anything else.
3. Open Authentication, get started, and enable the Anonymous sign-in provider.
4. Copy the Web API key from project settings.
5. Set database rules so only signed-in clients can read and write, and enforce the current sync schema:

   ```json
   {
     "rules": {
       "sync": {
         "$code": {
           ".read": "auth != null",
           ".write": "auth != null && newData.child('schema').val() === 2"
         }
       }
     }
   }
   ```

   The `schema` check makes Firebase reject writes from out-of-date clients that still send schema `1`, so an old client cannot keep overwriting the document. If you set up rules before schema `2`, update them in the Firebase console to add this check.

   These are prototype rules. Any anonymous user who knows the project can reach the database, so the sync code is the only thing separating one timer set from another.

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
  "schema": 2,
  "updatedAt": 1765781400123,
  "changedAt": 1765781399450,
  "deviceId": "A1B2C3D4-...",
  "state": { "units": [], "history": [], "isRunning": false, "soundEnabled": true, "hasSeeded": true }
}
```

- `schema` is `2` for every push. Clients also accept legacy schema `1` documents and promote them to `2` with a conditional push. Any other value is rejected with `Unsupported sync schema <N>`. Older clients that only accept schema `1` reject schema `2` documents.
- `updatedAt` is milliseconds since the Unix epoch. It is the revision of the push: a push never reuses an older value; it uses now, or the last known remote value plus one.
- `changedAt` is milliseconds since the Unix epoch of when the local state last changed. A clean initial push with no local change sends `0`. Envelopes from older app versions have no `changedAt`; the app falls back to `updatedAt` for those. It does not pick a whole-state winner. It is compared with the local dirty timestamp to choose which side's runtime state wins.
- `deviceId` is the app's own UUID, generated once per install. It lets the app recognize its own writes.
- `state` is the whole `AppState`, identical in shape on both apps.

JSON matches Swift's `Codable` layout. Dates are ISO 8601 UTC with second precision, like `2026-12-14T09:30:00Z`. UUIDs are uppercase strings. `ResetRule` is a single-key object: `{"none":true}`, `{"daily":{"hour":h,"minute":m}}`, `{"weekly":{"weekday":w,"hour":h,"minute":m}}`, `{"monthly":{"day":d,"hour":h,"minute":m}}`, or `{"custom":{"intervalSeconds":n,"anchor":"...Z"}}`. Timer `kind` values are `standaloneUp`, `standaloneDown`, `linkedUp`, and `linkedDown`.

An unset reset rule is encoded as `{"none":true}`, not `{"none":{}}`. Firebase Realtime Database drops empty objects, and a dropped `resetRule` used to break decoding on iOS.

Both apps decode the document defensively, because Firebase can drop empty or missing nodes and turn arrays into objects with numeric keys:

- A `resetRule` that is missing, empty, or written as legacy `{"none":{}}` or `{"none":null}` decodes as `none`. So does a missing or empty `resetRule` inside a timer unit.
- `units` and `history` that are missing, `null`, empty, or numeric-key objects decode as lists. Object entries are ordered by ascending numeric key. Both apps write them back as JSON arrays.
- Missing optional timer fields fall back to defaults: `accumulatedSeconds` `0`, `alarmFired` and `isEnabled` `false`, `resetRule` `none`, and `pairID` and `startedAt` `nil`.
- Missing `AppState` fields fall back to defaults: `units` and `history` empty, `isRunning` `false`, `soundEnabled` `true`, `hasSeeded` `false`.

## Transport

While sync is enabled and the app is active, both apps open an SSE stream to

```text
<databaseUrl>/sync/<syncCode>.json?auth=<idToken>
```

with `Accept: text/event-stream`. `put` and `patch` events do not apply the payload directly. They trigger a coalesced reconcile cycle that runs the normal GET, merge, and push steps below. `keep-alive` events refresh liveness.

The stream reconnects on EOF or error with backoff: 1s, 2s, 5s, 10s, then 30s cap. Backoff resets on connect or on an event. A 401 refreshes the token and re-signs once. When the ID token nears expiry (`expires` minus 60s), the app closes the stream and reconnects. A watchdog treats a stream silent for about 75 seconds as dead. The stream stops on disable, background, inactive, and dispose.

A 10 second safety poll runs the whole time sync is enabled and the app is active, whether or not the stream is connected. The stream stays the fast path, but a connected stream can still miss or stall events, so the poll catches them. Both stop when sync is disabled or the app is not active. "Sync Now" still runs a cycle on demand.

## Sync algorithm

Every sync runs the same pull-merge-push cycle against a persisted base snapshot: the last state the app synced or adopted (`lastSyncedState` on iOS, `lastSyncedStateJson` on desktop). Both apps do this:

1. `GET` the document with `X-Firebase-ETag: true`.
2. If the document is missing or `null`, push the local state with no `If-Match`.
3. If the remote `schema` is neither `2` nor legacy `1`, fail with `Unsupported sync schema <N>`.
4. If the remote `updatedAt` is at or below the last value seen, the app already handled that revision. If local changes are pending, it pushes them conditionally: when a base snapshot exists it sends local state as-is, which keeps local history deletions and clears (such as Clear History). Without a base snapshot, or when the remote write is another device's, it first merges remote history into local with the union fallback. Otherwise it records the remote as the base snapshot, promotes a legacy schema `1` document to `2` with a conditional push, or reports `Synced`.
5. If the remote `deviceId` is the app's own, it records the revision, ETag, and base snapshot but never applies or merges the payload. This handles an echo of the app's own write. Pending local changes are still pushed; a clean legacy document is promoted to schema `2`.
6. Otherwise it merges base, local snapshot, and remote state. The local state and dirty metadata are snapshotted before the fetch, and a local save that races the fetch re-runs the cycle once with a fresh snapshot.
7. If the local state is clean, the app adopts the merged state. If the merge differs from the remote state, or the remote was legacy schema `1`, it pushes the merged state conditionally with the remote `changedAt`.
8. If the local state is dirty and the remote is newer, the app merges remote changes into local and pushes the merged state conditionally with `If-Match: <etag>`, using `max(local dirtyAt, remote changedAt)` as `changedAt`. The merge picks the preferred runtime by comparing each side with the base snapshot (see the runtime rule under [Three-way state merge](#three-way-state-merge)). There is no `changedAt`/`deviceId` winner race.
9. On HTTP 412 the app re-pulls once and retries. A second 412 reports a conflict error.

### Three-way state merge

The merge is deterministic and shared between iOS `SyncManager.mergeStates` and desktop `StateMerge.Merge`. Inputs are not mutated.

- **History:** resolved by lowercase entry `id` over base, local, and remote, the same way as timer units. If both sides have the same entry, it stays. If only remote changed it from base, local wins; if only local changed, remote wins. If local deleted the entry, remote's copy wins; if remote deleted it, the deletion wins, so Clear History propagates across devices. If both changed it, or the entry is new, remote wins. When there is no base snapshot, the merge falls back to the union of remote and local entries with remote copies winning duplicate ids. Entries sort by `periodEnd` ascending, then lowercase `id` ascending, and the newest 1000 are kept (`HistoryLimit`).
- **Timer units:** resolved by id over base, local, and remote. If only one side changed a field from base, that change is kept. If both sides changed the same field, or the field is new, remote wins. If local deleted the unit, remote's copy wins; if remote deleted it, the deletion wins.
- **Scalars (`soundEnabled`, `hasSeeded`):** the same field pick. A side that differs from base wins; if both differ, remote wins.
- **Runtime (`isRunning`, plus each unit's `accumulatedSeconds` and `startedAt`):** taken as one coherent set from the preferred side instead of per field. A clean local state prefers the remote side. A dirty local state compares runtime against the base snapshot, where runtime equality means the same `isRunning` and the same per-unit `accumulatedSeconds` and `startedAt`, ignoring idle zero units (0 seconds and no `startedAt`):
  - If only local runtime differs from base, local is preferred.
  - If only remote runtime differs from base, remote is preferred.
  - If both differ from base, local is preferred when `local dirtyAt >= remote changedAt`; otherwise remote is preferred.
  - If there is no base snapshot, the timestamp comparison alone decides.

  Because only runtime counts toward this comparison, an unrelated local edit (name, history, settings) no longer makes local runtime win, so a Stop on another device is not overwritten. If the preferred side has no copy of a unit, the other side's runtime is used for that unit.
- **Stopped invariant:** when the merged `isRunning` is false, every unit's `startedAt` is cleared. This stops a stale or missing base from reviving a stopped timer. On both apps, `TimerStore` counts `startedAt` toward elapsed only while `isRunning` is true, and `applyRemote` clears `startedAt` on any stopped snapshot it applies.
- **Unit order:** when a base exists, units follow base order and units new since base sort by lowercase id. Without a base, local units keep their order, then remote-only units follow.

An own echo or a remote already matching the merged state does not trigger an extra push, so merges do not loop.

### When sync runs

- Every local save marks the state dirty, persists `dirty` and `dirtyAtMs`, and schedules a coalesced sync after about 50ms. If a cycle is already running, a pending flag runs one more cycle after it.
- While sync is enabled and the app is active, the app keeps an SSE stream open and runs the 10 second safety poll. SSE is the fast path; the poll is the backstop. Both stop when sync is disabled or the app goes to the background.
- The app flushes pending changes when it goes to the background: an iOS background task on iOS, a window-deactivated flush on desktop. Dirty state survives suspension.
- Sync also runs on launch and when the app returns to the foreground, which also restarts the stream.
- "Sync Now" runs a cycle on demand.

### Status

The apps report one of: Disabled, Idle, Syncing…, Synced, or Error with a message. Errors include invalid configuration, HTTP failures, an unknown schema, a conflict that survives the retry, and decode failures. On iOS a decode failure reports the coding path where decoding failed, such as a missing key or a type mismatch, after `Could not decode sync data:`. A failed sync does not clear the dirty flag, so the next cycle tries again.

## Config storage

Synced `AppState` never carries sync settings. They live apart from it on each device.

| | iOS | Desktop |
| --- | --- | --- |
| Sync settings | `UserDefaults` keys `enabled`, `apiKey`, `databaseUrl`, `syncCode` | `%LOCALAPPDATA%\LiquidTimer\sync.json` |
| Refresh token and remote bookmarks | `UserDefaults` keys `refreshToken`, `deviceId`, `lastRemoteUpdatedAt`, `lastRemoteETag` | Same file, `refreshToken` / `deviceId` / `lastRemoteUpdatedAt` / `lastRemoteETag` fields |
| Base snapshot for merge | `UserDefaults` key `lastSyncedState` | Same file, `lastSyncedStateJson` field |
| Pending local changes | `UserDefaults` keys `dirty`, `dirtyAtMs` | Same file, `dirty` / `dirtyAtMs` fields |
| Timer state | `Application Support/LiquidTimer/state.json` | `%LOCALAPPDATA%\LiquidTimer\state.json` |

Each device keeps its own `deviceId`, refresh token, last remote `updatedAt`, last remote ETag, merged base snapshot, and pending dirty state. Dirty state survives restarts: it is restored on launch and cleared when a push commits against an unchanged dirty snapshot or the app adopts a remote state.

Changing the database URL or sync code points at a different remote document, so both apps reset the last remote `updatedAt`, ETag, and base snapshot. Pending dirty state is kept. On both apps, changing the API key, database URL, or sync code while sync is enabled and the app is active restarts the stream and runs a reconcile. On iOS, a database URL or sync code change also clears the refresh token.

## Limitations

- Concurrent edits to the same non-runtime timer field or scalar resolve to the remote value. Edits to different fields survive, and edits to different timers survive. Runtime state (`isRunning`, `accumulatedSeconds`, `startedAt`) comes whole from one side, so a concurrent Start on one device and Stop on the other can still flip which runtime survives.
- There is no running-control lock or first-join guard yet. A device that syncs into a shared running session adopts the merged runtime, and nothing prevents two devices from issuing Start or Stop at the same moment.
- History entries merge by `id` over base, with remote winning conflicts and deletions. Deletes from one device only fail to propagate when there is no base snapshot; the union fallback then brings the entry back. The merged list keeps the newest 1000.
- Dirty state persists across restarts, so an edit made while offline is pushed once the app syncs again.
- The sync code is a shared secret. Anyone with the code, the database URL, and the API key can read and write the document.
- Anonymous auth creates users, not accounts tied to a person. The database rules above allow any anonymous user; they do not grant ownership per user or per sync code.
- The schema check in the rules blocks writes from clients that send anything other than schema `2`. Old clients still accept only schema `1`, so they fail on documents written by schema-2 clients until updated.
- The Spark plan's free quotas apply to auth requests, bandwidth, and storage. This doc does not list current numbers; check Firebase's pricing page.
