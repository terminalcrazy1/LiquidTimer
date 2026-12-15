import Foundation
import Combine
import UIKit

enum SyncStatus: Equatable, Sendable {
    case disabled
    case idle
    case syncing
    case synced
    case error(String)

    var label: String {
        switch self {
        case .disabled: return "Disabled"
        case .idle: return "Idle"
        case .syncing: return "Syncing…"
        case .synced: return "Synced"
        case .error(let message): return "Error: \(message)"
        }
    }
}

enum SyncError: Error, Equatable, LocalizedError {
    case configuration(String)
    case invalidResponse
    case http(Int, String)
    case encoding
    case decoding(String)
    case conflict
    case unsupportedSchema(Int)

    var errorDescription: String? {
        switch self {
        case .configuration(let message):
            return message
        case .invalidResponse:
            return "Invalid server response"
        case .http(let status, let message):
            return message.isEmpty ? "HTTP \(status)" : "HTTP \(status): \(message)"
        case .encoding:
            return "Could not encode sync data"
        case .decoding(let detail):
            return detail.isEmpty ? "Could not decode sync data" : "Could not decode sync data: \(detail)"
        case .conflict:
            return "Sync conflict"
        case .unsupportedSchema(let version):
            return "Unsupported sync schema \(version)"
        }
    }
}

/// One Server-Sent Event frame (event name + newline-joined data lines).
struct SseEvent: Equatable, Sendable {
    var event: String
    var data: String
}

/// Incremental SSE line parser matching the desktop C# implementation.
/// Feed newline-stripped lines; comments and unknown fields are ignored,
/// a blank line dispatches the accumulated event (default name "message").
struct SseParser: Sendable {
    private var eventName = ""
    private var dataLines: [String] = []
    private var hasData = false

    mutating func feed(line rawLine: String) -> [SseEvent] {
        var line = rawLine
        if line.hasSuffix("\r") {
            line.removeLast()
        }
        if line.isEmpty {
            return dispatch()
        }
        if line.hasPrefix(":") {
            return []
        }
        guard let colonIndex = line.firstIndex(of: ":") else {
            switch line {
            case "data":
                appendData("")
            case "event":
                eventName = ""
            default:
                break
            }
            return []
        }
        let field = String(line[..<colonIndex])
        var value = String(line[line.index(after: colonIndex)...])
        if value.hasPrefix(" ") {
            value.removeFirst()
        }
        switch field {
        case "event":
            eventName = value
        case "data":
            appendData(value)
        default:
            break
        }
        return []
    }

    private mutating func appendData(_ value: String) {
        dataLines.append(value)
        hasData = true
    }

    private mutating func dispatch() -> [SseEvent] {
        defer {
            eventName = ""
            dataLines.removeAll(keepingCapacity: true)
            hasData = false
        }
        guard hasData else { return [] }
        let name = eventName.isEmpty ? "message" : eventName
        return [SseEvent(event: name, data: dataLines.joined(separator: "\n"))]
    }
}

/// Free sync over Firebase Realtime Database REST (anonymous auth + pairing code).
/// Wire protocol is shared with the desktop client; see implementer-MEMORY.md.
@MainActor
final class SyncManager: ObservableObject {
    static let currentSchema = 2
    static let legacySchema = 1

    @Published private(set) var status: SyncStatus

    @Published private(set) var enabled: Bool = false
    @Published private(set) var apiKey: String = ""
    @Published private(set) var databaseUrl: String = ""
    @Published private(set) var syncCode: String = ""

    private let store: TimerStore
    private let defaults: UserDefaults
    private let deviceId: String

    // Local-only sync metadata (kept outside synced AppState).
    private var refreshToken: String?
    private var lastRemoteUpdatedAt: Int64 = 0
    private var lastRemoteETag: String?
    private var lastSyncedState: AppState?

    // In-memory auth token cache.
    private var idToken: String?
    private var tokenExpiresAt: Date?

    // Dirty tracking.
    private var dirty = false
    private var dirtyAtMs: Int64 = 0

    // Loop control.
    private var isActive = true
    private var isSyncing = false
    private var pendingResync = false
    private var syncTask: Task<Void, Never>?
    private var pollTask: Task<Void, Never>?
    private var debounceTask: Task<Void, Never>?

    // SSE stream state.
    private enum StreamAttempt: Sendable, Equatable {
        case connected
        case disconnected
        case unauthorized
        case failed
    }

    private var streamTask: Task<Void, Never>?
    private var streamConnectionTask: Task<StreamAttempt, Never>?
    private var streamWatchdogTask: Task<Void, Never>?
    private var streamGeneration = 0
    private var streamConnected = false
    private var streamLastActivity = Date()

    // Auth request coalescing.
    private var authTask: Task<String, Error>?

    // Background flush task identifier.
    private var backgroundTaskID: UIBackgroundTaskIdentifier = .invalid

    private enum Key {
        static let enabled = "enabled"
        static let apiKey = "apiKey"
        static let databaseUrl = "databaseUrl"
        static let syncCode = "syncCode"
        static let deviceId = "deviceId"
        static let refreshToken = "refreshToken"
        static let lastRemoteUpdatedAt = "lastRemoteUpdatedAt"
        static let lastRemoteETag = "lastRemoteETag"
        static let lastSyncedState = "lastSyncedState"
        static let dirty = "dirty"
        static let dirtyAtMs = "dirtyAtMs"
    }

    private struct SyncEnvelope: Codable, Sendable {
        var schema: Int
        var updatedAt: Int64
        var changedAt: Int64?
        var deviceId: String
        var state: AppState
    }

    private struct FlexibleString: Decodable, Sendable {
        let value: String

        init(from decoder: Decoder) throws {
            let container = try decoder.singleValueContainer()
            if let string = try? container.decode(String.self) {
                value = string
                return
            }
            if let number = try? container.decode(Double.self) {
                value = String(number)
                return
            }
            throw DecodingError.typeMismatch(
                String.self,
                DecodingError.Context(
                    codingPath: container.codingPath,
                    debugDescription: "Expected string or number"
                )
            )
        }
    }

    private struct SignUpResponse: Decodable, Sendable {
        let idToken: String
        let refreshToken: String
        let expiresIn: FlexibleString
    }

    private struct RefreshResponse: Decodable, Sendable {
        let idToken: String
        let refreshToken: String
        let expiresIn: FlexibleString

        enum CodingKeys: String, CodingKey {
            case idToken = "id_token"
            case refreshToken = "refresh_token"
            case expiresIn = "expires_in"
        }
    }

    init(store: TimerStore, defaults: UserDefaults = .standard) {
        self.store = store
        self.defaults = defaults

        let storedDeviceId: String
        if let existing = defaults.string(forKey: Key.deviceId), !existing.isEmpty {
            storedDeviceId = existing
        } else {
            storedDeviceId = UUID().uuidString
            defaults.set(storedDeviceId, forKey: Key.deviceId)
        }
        self.deviceId = storedDeviceId

        let loadedEnabled = defaults.bool(forKey: Key.enabled)
        let loadedApiKey = defaults.string(forKey: Key.apiKey) ?? ""
        let loadedDatabaseUrl = Self.normalizeDatabaseURL(defaults.string(forKey: Key.databaseUrl) ?? "")
        let loadedSyncCode = Self.normalizeSyncCode(defaults.string(forKey: Key.syncCode) ?? "")
        let loadedRefreshToken = defaults.string(forKey: Key.refreshToken)
        let loadedLastUpdated = Int64(defaults.integer(forKey: Key.lastRemoteUpdatedAt))
        let loadedETag = defaults.string(forKey: Key.lastRemoteETag)
        let loadedLastSyncedState: AppState? = {
            guard let json = defaults.string(forKey: Key.lastSyncedState),
                  let data = json.data(using: .utf8) else { return nil }
            return try? Self.makeDecoder().decode(AppState.self, from: data)
        }()
        let loadedDirty = defaults.bool(forKey: Key.dirty)
        let loadedDirtyAt = loadedDirty ? Int64(defaults.integer(forKey: Key.dirtyAtMs)) : 0
        let loadedStatus: SyncStatus = loadedEnabled ? .idle : .disabled

        self.enabled = loadedEnabled
        self.apiKey = loadedApiKey
        self.databaseUrl = loadedDatabaseUrl
        self.syncCode = loadedSyncCode
        self.refreshToken = loadedRefreshToken
        self.lastRemoteUpdatedAt = loadedLastUpdated
        self.lastRemoteETag = loadedETag
        self.lastSyncedState = loadedLastSyncedState
        self.dirty = loadedDirty
        self.dirtyAtMs = loadedDirtyAt
        self.status = loadedStatus

        store.onLocalSave = { [weak self] in
            self?.noteLocalSave()
        }
        if store.takeLaunchPendingChange() {
            noteLocalSave()
        }
    }

    // MARK: - Config mutations (called from Settings UI bindings)

    func setEnabled(_ value: Bool) {
        guard value != enabled else { return }
        enabled = value
        persistConfig()
        if value {
            handleForeground()
        } else {
            stopStream()
            stopPolling()
            debounceTask?.cancel()
            debounceTask = nil
            pendingResync = false
            status = .disabled
        }
    }

    func setApiKey(_ raw: String) {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed != apiKey else { return }
        apiKey = trimmed
        persistConfig()
        invalidateAuth(clearRefresh: true)
        restartStream()
        if enabled && isActive {
            syncNow()
        }
    }

    func setDatabaseUrl(_ raw: String) {
        let normalized = Self.normalizeDatabaseURL(raw)
        guard normalized != databaseUrl else { return }
        databaseUrl = normalized
        persistConfig()
        invalidateAuth(clearRefresh: true)
        resetRemoteBookmarks()
        restartStream()
        if enabled && isActive {
            syncNow()
        }
    }

    func setSyncCode(_ raw: String) {
        let normalized = Self.normalizeSyncCode(raw)
        guard normalized != syncCode else { return }
        syncCode = normalized
        persistConfig()
        resetRemoteBookmarks()
        restartStream()
        if enabled && isActive {
            syncNow()
        }
    }

    // MARK: - Public actions

    /// Generates a fresh lowercase pairing code.
    func generateSyncCode() {
        let alphabet = Array("abcdefghjkmnpqrstuvwxyz23456789")
        var rng = SystemRandomNumberGenerator()
        var result = ""
        for _ in 0..<12 {
            let index = Int.random(in: 0..<alphabet.count, using: &rng)
            result.append(alphabet[index])
        }
        setSyncCode(result)
    }

    func handleForeground() {
        isActive = true
        guard enabled else {
            status = .disabled
            return
        }
        startPolling()
        startStream()
        syncNow()
    }

    /// App became inactive (transiently not visible): stop stream + fallback poll without flushing.
    func handleInactive() {
        isActive = false
        stopStream()
        stopPolling()
        debounceTask?.cancel()
        debounceTask = nil
    }

    func handleBackground() {
        isActive = false
        stopStream()
        stopPolling()
        debounceTask?.cancel()
        debounceTask = nil
        if enabled, configurationError() == nil, dirty || isSyncing {
            beginBackgroundFlush()
        }
    }

    /// Manual "Sync Now" and coalesced push/reconcile entry point. Serializes network work.
    func syncNow() {
        if isSyncing {
            pendingResync = true
            return
        }
        guard enabled else {
            status = .disabled
            return
        }
        if let error = configurationError() {
            status = .error(error.localizedDescription)
            return
        }
        isSyncing = true
        syncTask = Task { @MainActor [weak self] in
            guard let self else { return }
            await self.runSerializedCycles()
        }
    }

    private func runSerializedCycles() async {
        repeat {
            pendingResync = false
            await runCycle()
        } while pendingResync && enabled && configurationError() == nil && !Task.isCancelled
        pendingResync = false
        isSyncing = false
        syncTask = nil
    }

    // MARK: - Config helpers

    private static func normalizeDatabaseURL(_ raw: String) -> String {
        var value = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if let schemeRange = value.range(of: "://") {
            let prefix = String(value[..<schemeRange.upperBound])
            var remainder = String(value[schemeRange.upperBound...])
            while remainder.hasSuffix("/") {
                remainder.removeLast()
            }
            value = prefix + remainder
        } else {
            while value.hasSuffix("/") {
                value.removeLast()
            }
        }
        return value
    }

    private static func normalizeSyncCode(_ raw: String) -> String {
        raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    }

    private func persistConfig() {
        defaults.set(enabled, forKey: Key.enabled)
        defaults.set(apiKey, forKey: Key.apiKey)
        defaults.set(databaseUrl, forKey: Key.databaseUrl)
        defaults.set(syncCode, forKey: Key.syncCode)
    }

    private func persistBookmarks() {
        defaults.set(Int(lastRemoteUpdatedAt), forKey: Key.lastRemoteUpdatedAt)
        if let etag = lastRemoteETag {
            defaults.set(etag, forKey: Key.lastRemoteETag)
        } else {
            defaults.removeObject(forKey: Key.lastRemoteETag)
        }
    }

    private func persistDirtyState() {
        defaults.set(dirty, forKey: Key.dirty)
        defaults.set(Int(dirtyAtMs), forKey: Key.dirtyAtMs)
    }

    private func setLastSyncedState(_ state: AppState) {
        lastSyncedState = state
        guard let data = try? Self.makeEncoder().encode(state),
              let json = String(data: data, encoding: .utf8) else { return }
        defaults.set(json, forKey: Key.lastSyncedState)
    }

    private func resetRemoteBookmarks() {
        lastRemoteUpdatedAt = 0
        lastRemoteETag = nil
        lastSyncedState = nil
        defaults.removeObject(forKey: Key.lastSyncedState)
        persistBookmarks()
    }

    private func invalidateAuth(clearRefresh: Bool) {
        idToken = nil
        tokenExpiresAt = nil
        authTask?.cancel()
        authTask = nil
        if clearRefresh {
            refreshToken = nil
            defaults.removeObject(forKey: Key.refreshToken)
        }
    }

    private func configurationError() -> SyncError? {
        let key = apiKey.trimmingCharacters(in: .whitespacesAndNewlines)
        if key.isEmpty {
            return .configuration("API key required")
        }
        guard let url = URL(string: databaseUrl),
              url.scheme?.lowercased() == "https",
              let host = url.host,
              !host.isEmpty else {
            return .configuration("Database URL must be a valid HTTPS URL")
        }
        let code = Self.normalizeSyncCode(syncCode)
        if code.isEmpty {
            return .configuration("Sync code required")
        }
        if code.rangeOfCharacter(from: CharacterSet(charactersIn: "/?#")) != nil {
            return .configuration("Sync code contains invalid characters")
        }
        return nil
    }

    // MARK: - Local dirty tracking + debounce/poll

    private func noteLocalSave() {
        dirty = true
        dirtyAtMs = Self.nowMs()
        persistDirtyState()
        guard enabled, isActive else { return }
        scheduleCoalescedSync()
    }

    /// Coalesces local saves and remote stream events into one quick reconcile (~50ms).
    private func scheduleCoalescedSync() {
        debounceTask?.cancel()
        debounceTask = Task { @MainActor [weak self] in
            do {
                try await Task.sleep(for: .milliseconds(50))
            } catch {
                return
            }
            guard let self, !Task.isCancelled, self.enabled else { return }
            guard self.configurationError() == nil else { return }
            self.syncNow()
        }
    }

    private func startPolling() {
        pollTask?.cancel()
        guard enabled else { return }
        pollTask = Task { @MainActor [weak self] in
            while !Task.isCancelled {
                do {
                    try await Task.sleep(for: .seconds(10))
                } catch {
                    break
                }
                guard let self, !Task.isCancelled, self.enabled, self.isActive else { break }
                // Safety net: always poll while active and enabled. SSE remains the fast path,
                // but a connected stream can still miss or stall events.
                self.syncNow()
            }
        }
    }

    private func stopPolling() {
        pollTask?.cancel()
        pollTask = nil
    }

    // MARK: - SSE stream

    private static let streamLivenessTimeout: TimeInterval = 75
    private static let reconnectBackoffs: [Duration] = [
        .seconds(1), .seconds(2), .seconds(5), .seconds(10), .seconds(30)
    ]

    private func restartStream() {
        guard enabled, isActive, configurationError() == nil else {
            stopStream()
            return
        }
        startStream()
    }

    private func startStream() {
        stopStream()
        guard enabled, isActive, configurationError() == nil else { return }
        streamGeneration += 1
        let generation = streamGeneration
        streamTask = Task { @MainActor [weak self] in
            guard let self else { return }
            await self.runStreamLoop(generation: generation)
        }
    }

    private func stopStream() {
        streamGeneration += 1
        streamWatchdogTask?.cancel()
        streamWatchdogTask = nil
        streamConnectionTask?.cancel()
        streamConnectionTask = nil
        streamTask?.cancel()
        streamTask = nil
        streamConnected = false
    }

    private func runStreamLoop(generation: Int) async {
        var backoffIndex = 0
        while !Task.isCancelled, generation == streamGeneration, enabled, isActive {
            if let error = configurationError() {
                status = .error(error.localizedDescription)
                break
            }
            let outcome = await runStreamConnection(generation: generation)
            if generation != streamGeneration || Task.isCancelled || !enabled || !isActive {
                break
            }
            streamConnected = false
            if outcome == .connected || outcome == .disconnected {
                backoffIndex = 0
            }
            let delay = Self.reconnectBackoffs[min(backoffIndex, Self.reconnectBackoffs.count - 1)]
            backoffIndex += 1
            do {
                try await Task.sleep(for: delay)
            } catch {
                break
            }
        }
        if generation == streamGeneration {
            streamConnected = false
        }
    }

    private func runStreamConnection(generation: Int) async -> StreamAttempt {
        var authRetried = false
        while !Task.isCancelled, generation == streamGeneration {
            let token: String
            do {
                token = try await ensureToken(forceRefresh: false)
            } catch {
                status = .error(error.localizedDescription)
                return .failed
            }
            let url: URL
            do {
                url = try docURL(token: token)
            } catch {
                status = .error(error.localizedDescription)
                return .failed
            }
            var request = URLRequest(url: url)
            request.httpMethod = "GET"
            request.setValue("text/event-stream", forHTTPHeaderField: "Accept")
            request.timeoutInterval = 120
            let outcome = await openStream(request: request, generation: generation)
            if generation != streamGeneration || Task.isCancelled {
                return outcome
            }
            switch outcome {
            case .unauthorized:
                streamConnected = false
                if !authRetried {
                    authRetried = true
                    invalidateAuth(clearRefresh: false)
                    continue
                }
                return .failed
            case .connected, .disconnected, .failed:
                return outcome
            }
        }
        return .failed
    }

    private func openStream(request: URLRequest, generation: Int) async -> StreamAttempt {
        streamLastActivity = Date()
        let expiryDeadline = tokenExpiresAt?.addingTimeInterval(-60)
        let connection = Task { @MainActor [weak self] in
            guard let self else { return StreamAttempt.failed }
            return await self.readStream(request: request)
        }
        streamConnectionTask = connection
        let watchdog = Task { @MainActor [weak self] in
            while !Task.isCancelled {
                do {
                    try await Task.sleep(for: .milliseconds(500))
                } catch {
                    return
                }
                guard let self else { return }
                let now = Date()
                if now.timeIntervalSince(self.streamLastActivity) >= Self.streamLivenessTimeout {
                    connection.cancel()
                    return
                }
                if let expiryDeadline, now >= expiryDeadline {
                    connection.cancel()
                    return
                }
            }
        }
        streamWatchdogTask = watchdog
        let outcome = await connection.value
        watchdog.cancel()
        if generation == streamGeneration {
            streamConnectionTask = nil
            streamWatchdogTask = nil
        }
        return outcome
    }

    private func readStream(request: URLRequest) async -> StreamAttempt {
        do {
            let (bytes, response) = try await URLSession.shared.bytes(for: request)
            guard let http = response as? HTTPURLResponse else {
                return .failed
            }
            if http.statusCode == 401 {
                return .unauthorized
            }
            guard (200..<300).contains(http.statusCode) else {
                status = .error(SyncError.http(http.statusCode, "").localizedDescription)
                return .failed
            }
            streamConnected = true
            streamLastActivity = Date()
            var parser = SseParser()
            for try await line in bytes.lines {
                if Task.isCancelled {
                    streamConnected = false
                    return .disconnected
                }
                streamLastActivity = Date()
                for event in parser.feed(line: line) {
                    handleStreamEvent(event)
                }
            }
            // EOF: leave the connected state immediately and let the loop reconnect with backoff.
            if streamConnected {
                streamConnected = false
                return .disconnected
            }
            return .failed
        } catch is CancellationError {
            if streamConnected {
                // Watchdog liveness/expiry abort or task cancellation after connect.
                streamConnected = false
                return .disconnected
            }
            return .failed
        } catch {
            if streamConnected {
                streamConnected = false
                return .disconnected
            }
            return .failed
        }
    }

    private func handleStreamEvent(_ event: SseEvent) {
        switch event.event {
        case "put", "patch":
            // Never apply payloads directly: coalesce into the GET/ETag reconcile cycle.
            scheduleRemoteReconcile()
        case "keep-alive":
            // Liveness already updated on line receipt.
            break
        default:
            break
        }
    }

    private func scheduleRemoteReconcile() {
        guard enabled, isActive else { return }
        scheduleCoalescedSync()
    }

    // MARK: - Background flush

    private func beginBackgroundFlush() {
        endBackgroundTask()
        backgroundTaskID = UIApplication.shared.beginBackgroundTask(withName: "LiquidTimer.SyncFlush") { [weak self] in
            Task { @MainActor in
                self?.endBackgroundTask()
            }
        }
        Task { @MainActor [weak self] in
            guard let self else { return }
            await self.flushAwait()
            self.endBackgroundTask()
        }
    }

    private func endBackgroundTask() {
        guard backgroundTaskID != .invalid else { return }
        let taskID = backgroundTaskID
        backgroundTaskID = .invalid
        UIApplication.shared.endBackgroundTask(taskID)
    }

    private func flushAwait() async {
        while let task = syncTask {
            await task.value
        }
        guard enabled, configurationError() == nil, dirty else { return }
        syncNow()
        while let task = syncTask {
            await task.value
        }
    }

    // MARK: - Sync cycle

    private func runCycle() async {
        guard enabled else {
            status = .disabled
            return
        }
        if let error = configurationError() {
            status = .error(error.localizedDescription)
            return
        }
        status = .syncing
        do {
            try await pullAndReconcile(retryDepth: 0)
        } catch let error as SyncError {
            status = .error(error.localizedDescription)
        } catch {
            status = .error(error.localizedDescription)
        }
    }

    private func pullAndReconcile(retryDepth: Int) async throws {
        // Snapshot local state and dirty metadata before the network fetch so a concurrent
        // local save cannot be overwritten by an adopt/merge or have its dirty flag cleared.
        let dirtyAtFetchStart = dirtyAtMs
        let wasDirtyAtFetchStart = dirty
        let localAtFetchStart = store.state
        let fetched = try await fetchRemote()
        guard let remote = fetched.envelope else {
            // Remote document is null -> push local state.
            try await pushLocal(ifMatch: nil, remoteUpdatedAt: nil)
            return
        }
        guard remote.schema == Self.legacySchema || remote.schema == Self.currentSchema else {
            throw SyncError.unsupportedSchema(remote.schema)
        }
        let isOwnEcho = remote.deviceId == deviceId

        if remote.updatedAt <= lastRemoteUpdatedAt {
            // Already seen this revision. Push any pending local changes.
            if dirty {
                // With a known base the remote is unchanged, so push local state as-is
                // (preserving local history deletions/clears). Without a base keep the union fallback.
                if !isOwnEcho, lastSyncedState == nil {
                    let merged = Self.mergeHistory(
                        base: nil,
                        local: store.state.history,
                        remote: remote.state.history
                    )
                    applyLocalHistoryMerge(merged)
                }
                try await pushOrRetry(
                    etag: fetched.etag ?? lastRemoteETag,
                    remoteUpdatedAt: remote.updatedAt,
                    retryDepth: retryDepth
                )
            } else {
                if lastSyncedState == nil {
                    setLastSyncedState(remote.state)
                }
                if remote.schema == Self.legacySchema {
                    try await pushOrRetry(
                        etag: fetched.etag ?? lastRemoteETag,
                        remoteUpdatedAt: remote.updatedAt,
                        retryDepth: retryDepth,
                        stateOverride: store.state,
                        changedAtOverride: remote.changedAt ?? remote.updatedAt
                    )
                } else {
                    status = .synced
                }
            }
            return
        }

        if isOwnEcho {
            // Newer echo of our own write (e.g. local bookmarks were lost); record, never apply/merge.
            lastRemoteUpdatedAt = remote.updatedAt
            lastRemoteETag = fetched.etag
            persistBookmarks()
            setLastSyncedState(remote.state)
            if dirty {
                // Local changes made after the echoed write are still pending; push them.
                try await pushOrRetry(
                    etag: fetched.etag ?? lastRemoteETag,
                    remoteUpdatedAt: remote.updatedAt,
                    retryDepth: retryDepth
                )
            } else if remote.schema == Self.legacySchema {
                try await pushOrRetry(
                    etag: fetched.etag ?? lastRemoteETag,
                    remoteUpdatedAt: remote.updatedAt,
                    retryDepth: retryDepth,
                    stateOverride: remote.state,
                    changedAtOverride: remote.changedAt ?? remote.updatedAt
                )
            } else {
                status = .synced
            }
            return
        }

        let remoteChangedAt = remote.changedAt ?? remote.updatedAt

        // A local save raced the fetch: re-run once with a fresh snapshot, then fall back to
        // the current local state so the retry stays bounded.
        var snapshotDirtyAt = dirtyAtFetchStart
        var snapshotWasDirty = wasDirtyAtFetchStart
        var localSnapshot = localAtFetchStart
        if dirty != wasDirtyAtFetchStart || dirtyAtMs != dirtyAtFetchStart {
            if retryDepth == 0 {
                try await pullAndReconcile(retryDepth: 1)
                return
            }
            snapshotDirtyAt = dirtyAtMs
            snapshotWasDirty = dirty
            localSnapshot = store.state
        }

        let preferLocalRuntime: Bool
        if !snapshotWasDirty {
            preferLocalRuntime = false
        } else if let base = lastSyncedState {
            let localChanged = !Self.runtimeEqual(base, localSnapshot)
            let remoteChanged = !Self.runtimeEqual(base, remote.state)
            if localChanged && !remoteChanged {
                preferLocalRuntime = true
            } else if !localChanged && remoteChanged {
                preferLocalRuntime = false
            } else if localChanged && remoteChanged {
                preferLocalRuntime = snapshotDirtyAt >= remoteChangedAt
            } else {
                preferLocalRuntime = false
            }
        } else {
            preferLocalRuntime = snapshotDirtyAt >= remoteChangedAt
        }
        let merged = Self.mergeStates(
            base: lastSyncedState,
            local: localSnapshot,
            remote: remote.state,
            preferLocalRuntime: preferLocalRuntime
        )

        if !snapshotWasDirty {
            if !Self.statesEqual(merged, remote.state) || remote.schema == Self.legacySchema {
                // Local is clean but contributed extras (or legacy promotion): defer base/bookmark
                // updates until the push commits so a 412 re-pull merges against the old base.
                if !Self.statesEqual(store.state, merged) {
                    store.applyRemote(state: merged)
                }
                try await pushOrRetry(
                    etag: fetched.etag ?? lastRemoteETag,
                    remoteUpdatedAt: remote.updatedAt,
                    retryDepth: retryDepth,
                    stateOverride: merged,
                    changedAtOverride: remoteChangedAt
                )
            } else {
                // Local is clean and contributed nothing: adopt remote state.
                adoptRemoteState(
                    merged,
                    updatedAt: remote.updatedAt,
                    etag: fetched.etag,
                    dirtyAtSnapshot: snapshotDirtyAt
                )
            }
            return
        }

        // Local dirty and remote newer: always merge remote changes into local, then push
        // the merged state conditionally (no changedAt/deviceId winner race).
        if !Self.statesEqual(store.state, merged) {
            store.applyRemote(state: merged)
        }
        let mergedChangedAt = max(snapshotDirtyAt, remoteChangedAt)
        try await pushOrRetry(
            etag: fetched.etag,
            remoteUpdatedAt: remote.updatedAt,
            retryDepth: retryDepth,
            stateOverride: merged,
            changedAtOverride: mergedChangedAt
        )
    }

    private func pushOrRetry(
        etag: String?,
        remoteUpdatedAt: Int64,
        retryDepth: Int,
        stateOverride: AppState? = nil,
        changedAtOverride: Int64? = nil
    ) async throws {
        do {
            try await pushLocal(
                ifMatch: etag,
                remoteUpdatedAt: remoteUpdatedAt,
                stateOverride: stateOverride,
                changedAtOverride: changedAtOverride
            )
        } catch SyncError.conflict {
            guard retryDepth == 0 else {
                throw SyncError.conflict
            }
            // Re-pull once and retry with the fresh revision.
            try await pullAndReconcile(retryDepth: 1)
        }
    }

    private func adoptRemoteState(
        _ state: AppState,
        updatedAt: Int64,
        etag: String?,
        dirtyAtSnapshot: Int64
    ) {
        lastRemoteUpdatedAt = updatedAt
        lastRemoteETag = etag
        persistBookmarks()
        setLastSyncedState(state)
        if dirtyAtMs == dirtyAtSnapshot {
            dirty = false
            dirtyAtMs = 0
            persistDirtyState()
        } else {
            // Newer local save raced the adopt: preserve dirty and re-run reconcile.
            pendingResync = true
        }
        debounceTask?.cancel()
        store.applyRemote(state: state)
        status = .synced
    }

    /// Suppressed apply of a local-wins history union: does not mark dirty or touch dirtyAtMs.
    private func applyLocalHistoryMerge(_ merged: [HistoryEntry]) {
        guard merged != store.state.history else { return }
        var mergedState = store.state
        mergedState.history = merged
        store.applyRemote(state: mergedState)
    }

    // MARK: - Three-way state merge

    /// Deterministic three-way merge shared with desktop StateMerge.Merge.
    /// History is resolved three-way by entry id over base/remote/local (remote wins conflicts
    /// and deletions, base-nil falls back to the remote-primary union); units are resolved over
    /// base/local/remote by id with field-wise conflict resolution (remote wins ties/new
    /// conflicts); scalars use the same field pick. Runtime (global isRunning plus per-unit accumulatedSeconds/startedAt)
    /// is applied coherently from the preferred side, and a stopped result never carries
    /// startedAt. Output ordering is deterministic and inputs are not mutated.
    nonisolated static func mergeStates(
        base: AppState?,
        local: AppState,
        remote: AppState,
        preferLocalRuntime: Bool = false
    ) -> AppState {
        var baseUnits: [String: TimerUnit] = [:]
        var localUnits: [String: TimerUnit] = [:]
        var remoteUnits: [String: TimerUnit] = [:]
        for unit in base?.units ?? [] {
            baseUnits[unitKey(unit.id)] = unit
        }
        for unit in local.units {
            localUnits[unitKey(unit.id)] = unit
        }
        for unit in remote.units {
            remoteUnits[unitKey(unit.id)] = unit
        }

        var resolved: [String: TimerUnit] = [:]
        var keys = Set<String>()
        keys.formUnion(baseUnits.keys)
        keys.formUnion(localUnits.keys)
        keys.formUnion(remoteUnits.keys)
        for key in keys {
            if let merged = resolveUnit(
                base: baseUnits[key],
                local: localUnits[key],
                remote: remoteUnits[key]
            ) {
                resolved[key] = merged
            }
        }

        // Runtime fields are applied as one coherent set from the preferred side; if that
        // side lacks a unit, fall back to the other side's runtime for that unit.
        let isRunning = preferLocalRuntime ? local.isRunning : remote.isRunning
        let runtimeUnits = preferLocalRuntime ? localUnits : remoteUnits
        let fallbackRuntimeUnits = preferLocalRuntime ? remoteUnits : localUnits
        for key in resolved.keys {
            guard var merged = resolved[key] else { continue }
            if let runtimeSource = runtimeUnits[key] ?? fallbackRuntimeUnits[key] {
                merged.accumulatedSeconds = runtimeSource.accumulatedSeconds
                merged.startedAt = runtimeSource.startedAt
            }
            if !isRunning {
                merged.startedAt = nil
            }
            resolved[key] = merged
        }

        let units = orderUnits(base: base, local: local, remote: remote, resolved: resolved)
        let hasBase = base != nil
        return AppState(
            units: units,
            history: mergeHistory(
                base: base?.history,
                local: local.history,
                remote: remote.history
            ),
            isRunning: isRunning,
            soundEnabled: pickField(
                hasBase: hasBase,
                base: base?.soundEnabled ?? true,
                local: local.soundEnabled,
                remote: remote.soundEnabled
            ),
            hasSeeded: pickField(
                hasBase: hasBase,
                base: base?.hasSeeded ?? false,
                local: local.hasSeeded,
                remote: remote.hasSeeded
            )
        )
    }

    /// Runtime equality: global isRunning plus per-unit accumulatedSeconds/startedAt,
    /// ignoring idle zero-runtime units (0 accumulated and nil startedAt).
    nonisolated static func runtimeEqual(_ a: AppState, _ b: AppState) -> Bool {
        guard a.isRunning == b.isRunning else { return false }
        func runtimeUnits(_ state: AppState) -> [String: (Double, Date?)] {
            var map: [String: (Double, Date?)] = [:]
            for unit in state.units {
                if unit.accumulatedSeconds == 0 && unit.startedAt == nil { continue }
                map[unitKey(unit.id)] = (unit.accumulatedSeconds, unit.startedAt)
            }
            return map
        }
        let left = runtimeUnits(a)
        let right = runtimeUnits(b)
        guard left.count == right.count else { return false }
        for (key, lhs) in left {
            guard let rhs = right[key], lhs.0 == rhs.0, lhs.1 == rhs.1 else { return false }
        }
        return true
    }

    nonisolated static func statesEqual(_ a: AppState, _ b: AppState) -> Bool {
        a.units == b.units
            && a.history == b.history
            && a.isRunning == b.isRunning
            && a.soundEnabled == b.soundEnabled
            && a.hasSeeded == b.hasSeeded
    }

    nonisolated private static func unitKey(_ id: UUID) -> String {
        id.uuidString.lowercased()
    }

    nonisolated private static func resolveUnit(
        base: TimerUnit?,
        local: TimerUnit?,
        remote: TimerUnit?
    ) -> TimerUnit? {
        if local == remote { return local }
        if remote == base { return local }
        if local == base { return remote }
        if local == nil { return remote }
        if remote == nil { return nil }
        guard let local, let remote else { return nil }
        return mergeUnitFields(base: base, local: local, remote: remote)
    }

    nonisolated private static func mergeUnitFields(
        base: TimerUnit?,
        local: TimerUnit,
        remote: TimerUnit
    ) -> TimerUnit {
        let hasBase = base != nil
        var merged = local
        merged.name = pickField(
            hasBase: hasBase,
            base: base?.name ?? "",
            local: local.name,
            remote: remote.name
        )
        merged.kind = pickField(
            hasBase: hasBase,
            base: base?.kind ?? .standaloneUp,
            local: local.kind,
            remote: remote.kind
        )
        merged.targetSeconds = pickField(
            hasBase: hasBase,
            base: base?.targetSeconds ?? 0,
            local: local.targetSeconds,
            remote: remote.targetSeconds
        )
        merged.accumulatedSeconds = pickField(
            hasBase: hasBase,
            base: base?.accumulatedSeconds ?? 0,
            local: local.accumulatedSeconds,
            remote: remote.accumulatedSeconds
        )
        merged.startedAt = pickField(
            hasBase: hasBase,
            base: base?.startedAt,
            local: local.startedAt,
            remote: remote.startedAt
        )
        merged.cycleStart = pickField(
            hasBase: hasBase,
            base: base?.cycleStart ?? local.cycleStart,
            local: local.cycleStart,
            remote: remote.cycleStart
        )
        merged.resetRule = pickField(
            hasBase: hasBase,
            base: base?.resetRule ?? .none,
            local: local.resetRule,
            remote: remote.resetRule
        )
        merged.alarmFired = pickField(
            hasBase: hasBase,
            base: base?.alarmFired ?? false,
            local: local.alarmFired,
            remote: remote.alarmFired
        )
        merged.isEnabled = pickField(
            hasBase: hasBase,
            base: base?.isEnabled ?? false,
            local: local.isEnabled,
            remote: remote.isEnabled
        )
        merged.pairID = pickField(
            hasBase: hasBase,
            base: base?.pairID,
            local: local.pairID,
            remote: remote.pairID
        )
        return merged
    }

    nonisolated private static func pickField<T: Equatable>(
        hasBase: Bool,
        base: T,
        local: T,
        remote: T
    ) -> T {
        if local == remote { return local }
        if hasBase && local == base { return remote }
        if hasBase && remote == base { return local }
        return remote
    }

    nonisolated private static func orderUnits(
        base: AppState?,
        local: AppState,
        remote: AppState,
        resolved: [String: TimerUnit]
    ) -> [TimerUnit] {
        var ordered: [TimerUnit] = []
        var added = Set<String>()
        if let base {
            var baseKeys = Set<String>()
            for unit in base.units {
                let key = unitKey(unit.id)
                if !baseKeys.insert(key).inserted { continue }
                if let merged = resolved[key], added.insert(key).inserted {
                    ordered.append(merged)
                }
            }
            let newKeys = resolved.keys.filter { !baseKeys.contains($0) }.sorted()
            for key in newKeys {
                if added.insert(key).inserted, let merged = resolved[key] {
                    ordered.append(merged)
                }
            }
        } else {
            for unit in local.units {
                let key = unitKey(unit.id)
                if added.insert(key).inserted, let merged = resolved[key] {
                    ordered.append(merged)
                }
            }
            for unit in remote.units {
                let key = unitKey(unit.id)
                if added.insert(key).inserted, let merged = resolved[key] {
                    ordered.append(merged)
                }
            }
        }
        return ordered
    }

    /// Deterministic three-way history merge matching the desktop C# algorithm:
    /// entries are resolved over base/remote/local by lowercase id (remote wins conflicts and
    /// deletions; base nil falls back to the remote-primary union), sort ascending by
    /// periodEnd (ms) then id, keep the newest `limit` entries.
    nonisolated static func mergeHistory(
        base: [HistoryEntry]?,
        local: [HistoryEntry],
        remote: [HistoryEntry],
        limit: Int = 1000
    ) -> [HistoryEntry] {
        func mapById(_ entries: [HistoryEntry]?) -> [String: HistoryEntry] {
            var map: [String: HistoryEntry] = [:]
            for entry in entries ?? [] {
                let key = entry.id.uuidString.lowercased()
                if map[key] == nil {
                    map[key] = entry
                }
            }
            return map
        }

        let baseMap = mapById(base)
        let localMap = mapById(local)
        let remoteMap = mapById(remote)
        var keys = Set<String>()
        keys.formUnion(baseMap.keys)
        keys.formUnion(localMap.keys)
        keys.formUnion(remoteMap.keys)

        func resolveEntry(
            base: HistoryEntry?,
            local: HistoryEntry?,
            remote: HistoryEntry?
        ) -> HistoryEntry? {
            if local == remote { return local }
            if remote == base { return local }
            if local == base { return remote }
            if local == nil { return remote }
            if remote == nil { return nil }
            return remote
        }

        var merged: [HistoryEntry] = []
        merged.reserveCapacity(keys.count)
        for key in keys {
            if let entry = resolveEntry(
                base: baseMap[key],
                local: localMap[key],
                remote: remoteMap[key]
            ) {
                merged.append(entry)
            }
        }
        merged.sort { lhs, rhs in
            let lhsMs = Self.epochMs(lhs.periodEnd)
            let rhsMs = Self.epochMs(rhs.periodEnd)
            if lhsMs != rhsMs {
                return lhsMs < rhsMs
            }
            return lhs.id.uuidString.lowercased() < rhs.id.uuidString.lowercased()
        }
        if merged.count > limit {
            merged.removeFirst(merged.count - limit)
        }
        return merged
    }

    nonisolated static func epochMs(_ date: Date) -> Int64 {
        Int64((date.timeIntervalSince1970 * 1000).rounded(.down))
    }

    // MARK: - Doc URL + HTTP

    private func docURL(token: String) throws -> URL {
        guard let baseURL = URL(string: databaseUrl), baseURL.scheme?.lowercased() == "https" else {
            throw SyncError.configuration("Database URL must be a valid HTTPS URL")
        }
        let code = Self.normalizeSyncCode(syncCode)
        let docURL = baseURL
            .appendingPathComponent("sync")
            .appendingPathComponent("\(code).json")
        var components = URLComponents(url: docURL, resolvingAgainstBaseURL: false)
        components?.queryItems = [URLQueryItem(name: "auth", value: token)]
        guard let url = components?.url else {
            throw SyncError.configuration("Invalid sync document URL")
        }
        return url
    }

    private func fetchRemote() async throws -> (envelope: SyncEnvelope?, etag: String?) {
        let result = try await performAuthorized { token in
            var request = URLRequest(url: try self.docURL(token: token))
            request.httpMethod = "GET"
            request.setValue("true", forHTTPHeaderField: "X-Firebase-ETag")
            request.setValue("application/json", forHTTPHeaderField: "Accept")
            return try await self.send(request)
        }
        let (data, http) = result
        guard (200..<300).contains(http.statusCode) else {
            throw SyncError.http(http.statusCode, Self.errorMessage(from: data))
        }
        let etag = http.value(forHTTPHeaderField: "ETag")
        let text = String(data: data, encoding: .utf8)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        if text.isEmpty || text == "null" {
            return (nil, etag)
        }
        do {
            let envelope = try Self.makeDecoder().decode(SyncEnvelope.self, from: data)
            return (envelope, etag)
        } catch {
            throw SyncError.decoding(Self.describeDecodingError(error))
        }
    }

    private func pushLocal(
        ifMatch etag: String?,
        remoteUpdatedAt: Int64?,
        stateOverride: AppState? = nil,
        changedAtOverride: Int64? = nil
    ) async throws {
        let capturedDirtyAt = dirtyAtMs
        let sentChangedAt = changedAtOverride ?? (dirty ? capturedDirtyAt : 0)
        let sentUpdatedAt = max(
            Self.nowMs(),
            max(max(capturedDirtyAt, sentChangedAt), max(lastRemoteUpdatedAt + 1, (remoteUpdatedAt ?? 0) + 1))
        )
        let envelope = SyncEnvelope(
            schema: Self.currentSchema,
            updatedAt: sentUpdatedAt,
            changedAt: sentChangedAt,
            deviceId: deviceId,
            state: stateOverride ?? store.state
        )
        let body: Data
        do {
            body = try Self.makeEncoder().encode(envelope)
        } catch {
            throw SyncError.encoding
        }

        let result = try await performAuthorized { token in
            var request = URLRequest(url: try self.docURL(token: token))
            request.httpMethod = "PUT"
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.setValue("true", forHTTPHeaderField: "X-Firebase-ETag")
            if let etag, !etag.isEmpty {
                request.setValue(etag, forHTTPHeaderField: "If-Match")
            }
            request.httpBody = body
            return try await self.send(request)
        }
        let (data, http) = result
        if http.statusCode == 412 {
            throw SyncError.conflict
        }
        guard (200..<300).contains(http.statusCode) else {
            throw SyncError.http(http.statusCode, Self.errorMessage(from: data))
        }

        lastRemoteUpdatedAt = sentUpdatedAt
        if let newEtag = http.value(forHTTPHeaderField: "ETag") {
            lastRemoteETag = newEtag
        }
        setLastSyncedState(envelope.state)
        persistBookmarks()
        if dirtyAtMs == capturedDirtyAt {
            dirty = false
            dirtyAtMs = 0
            persistDirtyState()
        } else {
            pendingResync = true
        }
        status = .synced
    }

    private func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let (data, response) = try await URLSession.shared.data(for: request)
        guard let http = response as? HTTPURLResponse else {
            throw SyncError.invalidResponse
        }
        return (data, http)
    }

    /// Runs a request with the cached anonymous token; on 401 refreshes/re-signs once and retries.
    private func performAuthorized(
        _ operation: @MainActor (String) async throws -> (Data, HTTPURLResponse)
    ) async throws -> (Data, HTTPURLResponse) {
        let token = try await ensureToken(forceRefresh: false)
        let first = try await operation(token)
        if first.1.statusCode == 401 {
            invalidateAuth(clearRefresh: false)
            let refreshed = try await ensureToken(forceRefresh: true)
            return try await operation(refreshed)
        }
        return first
    }

    private static func describeDecodingError(_ error: any Error) -> String {
        guard let decodingError = error as? DecodingError else {
            return error.localizedDescription
        }
        func path(_ codingPath: [any CodingKey], adding key: (any CodingKey)? = nil) -> String {
            var keys = codingPath.map { $0.stringValue }
            if let key {
                keys.append(key.stringValue)
            }
            return keys.isEmpty ? "root" : keys.joined(separator: ".")
        }
        switch decodingError {
        case .keyNotFound(let key, let context):
            return "missing \(path(context.codingPath, adding: key))"
        case .typeMismatch(let type, let context):
            return "type mismatch at \(path(context.codingPath)) for \(type)"
        case .valueNotFound(let type, let context):
            return "missing value at \(path(context.codingPath)) for \(type)"
        case .dataCorrupted(let context):
            return "invalid data at \(path(context.codingPath)): \(context.debugDescription)"
        @unknown default:
            return String(describing: decodingError)
        }
    }

    private nonisolated static func errorMessage(from data: Data) -> String {
        if let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let error = object["error"] as? [String: Any],
           let message = error["message"] as? String {
            return message
        }
        let text = String(data: data, encoding: .utf8)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return String(text.prefix(200))
    }

    private static func nowMs() -> Int64 {
        Int64(Date().timeIntervalSince1970 * 1000)
    }

    private static func makeEncoder() -> JSONEncoder {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        return encoder
    }

    private static func makeDecoder() -> JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return decoder
    }

    // MARK: - Auth

    private func ensureToken(forceRefresh: Bool) async throws -> String {
        if !forceRefresh,
           let token = idToken,
           let expiry = tokenExpiresAt,
           Date() < expiry.addingTimeInterval(-60) {
            return token
        }
        if let inFlight = authTask {
            return try await inFlight.value
        }
        let task = Task { @MainActor [weak self] in
            guard let self else {
                throw SyncError.configuration("Sync manager unavailable")
            }
            return try await self.fetchFreshToken()
        }
        authTask = task
        do {
            let token = try await task.value
            authTask = nil
            return token
        } catch {
            authTask = nil
            throw error
        }
    }

    private func fetchFreshToken() async throws -> String {
        if let refresh = refreshToken, !refresh.isEmpty {
            do {
                return try await refreshAuthToken(refresh)
            } catch SyncError.http(let status, _) where status == 400 || status == 401 || status == 403 {
                refreshToken = nil
                defaults.removeObject(forKey: Key.refreshToken)
            }
        }
        return try await signUpAnonymous()
    }

    private func signUpAnonymous() async throws -> String {
        guard let url = identityURL(path: "signUp") else {
            throw SyncError.configuration("Invalid API key")
        }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = Data("{\"returnSecureToken\":true}".utf8)

        let response = try await send(request)
        let (data, http) = response
        guard (200..<300).contains(http.statusCode) else {
            throw SyncError.http(http.statusCode, Self.errorMessage(from: data))
        }
        let decoded: SignUpResponse
        do {
            decoded = try JSONDecoder().decode(SignUpResponse.self, from: data)
        } catch {
            throw SyncError.decoding(Self.describeDecodingError(error))
        }
        storeAuth(idToken: decoded.idToken, refreshToken: decoded.refreshToken, expiresIn: decoded.expiresIn.value)
        return decoded.idToken
    }

    private func refreshAuthToken(_ refresh: String) async throws -> String {
        guard let url = refreshURL() else {
            throw SyncError.configuration("Invalid API key")
        }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        let allowed = CharacterSet(charactersIn: "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~")
        let encodedRefresh = refresh.addingPercentEncoding(withAllowedCharacters: allowed) ?? refresh
        let form = "grant_type=refresh_token&refresh_token=\(encodedRefresh)"
        request.httpBody = Data(form.utf8)

        let response = try await send(request)
        let (data, http) = response
        guard (200..<300).contains(http.statusCode) else {
            throw SyncError.http(http.statusCode, Self.errorMessage(from: data))
        }
        let decoded: RefreshResponse
        do {
            decoded = try JSONDecoder().decode(RefreshResponse.self, from: data)
        } catch {
            throw SyncError.decoding(Self.describeDecodingError(error))
        }
        storeAuth(idToken: decoded.idToken, refreshToken: decoded.refreshToken, expiresIn: decoded.expiresIn.value)
        return decoded.idToken
    }

    private func storeAuth(idToken: String, refreshToken: String, expiresIn: String) {
        self.idToken = idToken
        self.tokenExpiresAt = Date().addingTimeInterval(max(60, Double(expiresIn) ?? 3600))
        self.refreshToken = refreshToken
        defaults.set(refreshToken, forKey: Key.refreshToken)
    }

    private func identityURL(path: String) -> URL? {
        var components = URLComponents()
        components.scheme = "https"
        components.host = "identitytoolkit.googleapis.com"
        components.path = "/v1/accounts:\(path)"
        components.queryItems = [
            URLQueryItem(name: "key", value: apiKey.trimmingCharacters(in: .whitespacesAndNewlines))
        ]
        return components.url
    }

    private func refreshURL() -> URL? {
        var components = URLComponents()
        components.scheme = "https"
        components.host = "securetoken.googleapis.com"
        components.path = "/v1/token"
        components.queryItems = [
            URLQueryItem(name: "key", value: apiKey.trimmingCharacters(in: .whitespacesAndNewlines))
        ]
        return components.url
    }
}
