import Foundation
import Combine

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
    case decoding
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
        case .decoding:
            return "Could not decode sync data"
        case .conflict:
            return "Sync conflict"
        case .unsupportedSchema(let version):
            return "Unsupported sync schema \(version)"
        }
    }
}

/// Free sync over Firebase Realtime Database REST (anonymous auth + pairing code).
/// Wire protocol is shared with the desktop client; see implementer-MEMORY.md.
@MainActor
final class SyncManager: ObservableObject {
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

    // In-memory auth token cache.
    private var idToken: String?
    private var tokenExpiresAt: Date?

    // Dirty tracking.
    private var dirty = false
    private var dirtyAtMs: Int64 = 0

    // Loop control.
    private var isSyncing = false
    private var pendingResync = false
    private var pollTask: Task<Void, Never>?
    private var debounceTask: Task<Void, Never>?

    private enum Key {
        static let enabled = "enabled"
        static let apiKey = "apiKey"
        static let databaseUrl = "databaseUrl"
        static let syncCode = "syncCode"
        static let deviceId = "deviceId"
        static let refreshToken = "refreshToken"
        static let lastRemoteUpdatedAt = "lastRemoteUpdatedAt"
        static let lastRemoteETag = "lastRemoteETag"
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
            stopPolling()
            debounceTask?.cancel()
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
    }

    func setDatabaseUrl(_ raw: String) {
        let normalized = Self.normalizeDatabaseURL(raw)
        guard normalized != databaseUrl else { return }
        databaseUrl = normalized
        persistConfig()
        invalidateAuth(clearRefresh: true)
        resetRemoteBookmarks()
    }

    func setSyncCode(_ raw: String) {
        let normalized = Self.normalizeSyncCode(raw)
        guard normalized != syncCode else { return }
        syncCode = normalized
        persistConfig()
        resetRemoteBookmarks()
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
        guard enabled else {
            status = .disabled
            return
        }
        startPolling()
        syncNow()
    }

    func handleBackground() {
        stopPolling()
        debounceTask?.cancel()
        if enabled, dirty, configurationError() == nil {
            syncNow()
        }
    }

    /// Manual "Sync Now" and debounced push entry point. Serializes network work.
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
        Task { @MainActor [weak self] in
            guard let self else { return }
            await self.runCycle()
            self.isSyncing = false
            if self.pendingResync {
                self.pendingResync = false
                if self.enabled, self.configurationError() == nil {
                    self.syncNow()
                }
            }
        }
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

    private func resetRemoteBookmarks() {
        lastRemoteUpdatedAt = 0
        lastRemoteETag = nil
        persistBookmarks()
    }

    private func invalidateAuth(clearRefresh: Bool) {
        idToken = nil
        tokenExpiresAt = nil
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
        guard enabled else { return }
        scheduleDebouncedPush()
    }

    private func scheduleDebouncedPush() {
        debounceTask?.cancel()
        debounceTask = Task { @MainActor [weak self] in
            do {
                try await Task.sleep(for: .milliseconds(1000))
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
                guard let self, !Task.isCancelled, self.enabled else { break }
                self.syncNow()
            }
        }
    }

    private func stopPolling() {
        pollTask?.cancel()
        pollTask = nil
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
        let fetched = try await fetchRemote()
        guard let remote = fetched.envelope else {
            // Remote document is null -> push local state.
            try await pushLocal(ifMatch: nil, remoteUpdatedAt: nil)
            return
        }
        guard remote.schema == 1 else {
            throw SyncError.unsupportedSchema(remote.schema)
        }
        let isOwnEcho = remote.deviceId == deviceId

        if remote.updatedAt <= lastRemoteUpdatedAt {
            // Already seen this revision. Push any pending local changes.
            if dirty {
                try await pushOrRetry(
                    etag: fetched.etag ?? lastRemoteETag,
                    remoteUpdatedAt: remote.updatedAt,
                    retryDepth: retryDepth
                )
            } else {
                status = .synced
            }
            return
        }

        if isOwnEcho {
            // Newer echo of our own write (e.g. local bookmarks were lost); record, never apply.
            lastRemoteUpdatedAt = remote.updatedAt
            lastRemoteETag = fetched.etag
            persistBookmarks()
            if dirty {
                // Local changes made after the echoed write are still pending; push them.
                try await pushOrRetry(
                    etag: fetched.etag ?? lastRemoteETag,
                    remoteUpdatedAt: remote.updatedAt,
                    retryDepth: retryDepth
                )
            } else {
                status = .synced
            }
            return
        }

        let remoteChangedAt = remote.changedAt ?? remote.updatedAt
        let localDeviceId = deviceId.lowercased()
        let remoteDeviceId = remote.deviceId.lowercased()
        let remoteWins = remoteChangedAt > dirtyAtMs
            || (remoteChangedAt == dirtyAtMs && remoteDeviceId > localDeviceId)

        if !dirty || remoteWins {
            adoptRemote(remote, etag: fetched.etag)
            return
        }

        // Local state is dirty and wins on (changedAt, deviceId) -> conditional PUT.
        try await pushOrRetry(
            etag: fetched.etag,
            remoteUpdatedAt: remote.updatedAt,
            retryDepth: retryDepth
        )
    }

    private func pushOrRetry(etag: String?, remoteUpdatedAt: Int64, retryDepth: Int) async throws {
        do {
            try await pushLocal(ifMatch: etag, remoteUpdatedAt: remoteUpdatedAt)
        } catch SyncError.conflict {
            guard retryDepth == 0 else {
                throw SyncError.conflict
            }
            // Re-pull once and retry with the fresh revision.
            try await pullAndReconcile(retryDepth: 1)
        }
    }

    private func adoptRemote(_ remote: SyncEnvelope, etag: String?) {
        lastRemoteUpdatedAt = remote.updatedAt
        lastRemoteETag = etag
        persistBookmarks()
        dirty = false
        dirtyAtMs = 0
        persistDirtyState()
        debounceTask?.cancel()
        store.applyRemote(state: remote.state)
        status = .synced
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
            throw SyncError.decoding
        }
    }

    private func pushLocal(ifMatch etag: String?, remoteUpdatedAt: Int64?) async throws {
        let capturedDirtyAt = dirtyAtMs
        let sentChangedAt = dirty ? capturedDirtyAt : 0
        let sentUpdatedAt = max(
            Self.nowMs(),
            max(capturedDirtyAt, max(lastRemoteUpdatedAt + 1, (remoteUpdatedAt ?? 0) + 1))
        )
        let envelope = SyncEnvelope(
            schema: 1,
            updatedAt: sentUpdatedAt,
            changedAt: sentChangedAt,
            deviceId: deviceId,
            state: store.state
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
            throw SyncError.decoding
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
            throw SyncError.decoding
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
