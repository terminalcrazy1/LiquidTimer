using System.Text.Json;

namespace LiquidTimer.Core;

public interface IStateStore
{
    AppState? LoadState();
    void SaveState(AppState state);
}

public sealed class InMemoryStateStore : IStateStore
{
    private string? _json;

    public AppState? LoadState() => _json is null ? null : JsonCodec.DeserializeState(_json);

    public void SaveState(AppState state) => _json = JsonCodec.SerializeState(state, pretty: true);
}

public sealed class JsonStateFileStore : IStateStore
{
    public string FilePath { get; }

    public JsonStateFileStore(string? filePath = null)
    {
        FilePath = filePath ?? DefaultPath();
    }

    public static string AppDataFolder()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(baseDir, "LiquidTimer");
    }

    public static string DefaultPath() => Path.Combine(AppDataFolder(), "state.json");

    public AppState? LoadState()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }
            var json = File.ReadAllText(FilePath);
            return JsonCodec.DeserializeState(json);
        }
        catch
        {
            return null;
        }
    }

    public void SaveState(AppState state)
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonCodec.SerializeState(state, pretty: true);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // Persistence failure is non-fatal.
        }
    }
}

/// <summary>Desktop sync configuration persisted separately from synced AppState.</summary>
public sealed class SyncConfig
{
    public bool Enabled { get; set; }
    public string ApiKey { get; set; } = string.Empty;
    public string DatabaseUrl { get; set; } = string.Empty;
    public string SyncCode { get; set; } = string.Empty;
    public Guid DeviceId { get; set; } = Guid.NewGuid();
    public string? RefreshToken { get; set; }
    public long LastRemoteUpdatedAt { get; set; }
    public string? LastRemoteETag { get; set; }
    public bool Dirty { get; set; }
    public long DirtyAtMs { get; set; }
    public string? LastSyncedStateJson { get; set; }

    /// <summary>Last synced base state used for three-way merge; null when absent/corrupt.</summary>
    public AppState? BaseState()
    {
        if (string.IsNullOrEmpty(LastSyncedStateJson))
        {
            return null;
        }
        try
        {
            return JsonCodec.DeserializeState(LastSyncedStateJson);
        }
        catch
        {
            return null;
        }
    }

    public void SetBaseState(AppState? state)
    {
        LastSyncedStateJson = state is null ? null : JsonCodec.SerializeState(state);
    }

    /// <summary>Same charset as iOS SyncManager.generateSyncCode (excludes confusing 0/1/i/l/o).</summary>
    public const string SyncCodeAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";
    public const int SyncCodeLength = 12;

    public void Normalize()
    {
        ApiKey = (ApiKey ?? string.Empty).Trim();
        DatabaseUrl = NormalizeDatabaseUrl(DatabaseUrl);
        SyncCode = NormalizeSyncCode(SyncCode);
        if (DeviceId == Guid.Empty)
        {
            DeviceId = Guid.NewGuid();
        }
    }

    /// <summary>Mirrors iOS SyncManager.normalizeDatabaseURL: trim and drop trailing slashes.</summary>
    public static string NormalizeDatabaseUrl(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        var schemeIndex = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            var prefix = value[..(schemeIndex + 3)];
            var remainder = value[(schemeIndex + 3)..];
            return prefix + remainder.TrimEnd('/');
        }
        return value.TrimEnd('/');
    }

    /// <summary>Mirrors iOS SyncManager.normalizeSyncCode: trim and lowercase.</summary>
    public static string NormalizeSyncCode(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>Mirrors iOS SyncManager.configurationError: returns message or null when valid.</summary>
    public static string? ConfigurationError(SyncConfig config)
    {
        var key = (config.ApiKey ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            return "API key required";
        }
        if (!IsValidHttpsDatabaseUrl(NormalizeDatabaseUrl(config.DatabaseUrl)))
        {
            return "Database URL must be a valid HTTPS URL";
        }
        var code = NormalizeSyncCode(config.SyncCode);
        if (code.Length == 0)
        {
            return "Sync code required";
        }
        if (code.IndexOfAny(['/', '?', '#']) >= 0 || code.Any(char.IsWhiteSpace))
        {
            return "Sync code contains invalid characters";
        }
        return null;
    }

    public static bool IsValidHttpsDatabaseUrl(string? normalizedUrl)
    {
        if (string.IsNullOrWhiteSpace(normalizedUrl))
        {
            return false;
        }
        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return !string.IsNullOrEmpty(uri.Host);
    }

    public static string GenerateSyncCode()
    {
        var chars = new char[SyncCodeLength];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = SyncCodeAlphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(SyncCodeAlphabet.Length)];
        }
        return new string(chars);
    }
}

public interface ISyncConfigStore
{
    SyncConfig Load();
    void Save(SyncConfig config);
}

public static class SyncConfigJson
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new UppercaseGuidConverter());
        return options;
    }

    public static string Serialize(SyncConfig config) => JsonSerializer.Serialize(config, Options);

    public static SyncConfig Deserialize(string json)
    {
        var config = JsonSerializer.Deserialize<SyncConfig>(json, Options) ?? new SyncConfig();
        config.Normalize();
        return config;
    }
}

public sealed class JsonSyncConfigStore : ISyncConfigStore
{
    public string FilePath { get; }

    public JsonSyncConfigStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(JsonStateFileStore.AppDataFolder(), "sync.json");
    }

    public SyncConfig Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new SyncConfig();
            }
            var config = SyncConfigJson.Deserialize(File.ReadAllText(FilePath));
            return config;
        }
        catch
        {
            return new SyncConfig();
        }
    }

    public void Save(SyncConfig config)
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, SyncConfigJson.Serialize(config));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // Persistence failure is non-fatal.
        }
    }
}

public sealed class InMemorySyncConfigStore : ISyncConfigStore
{
    private string? _json;

    public SyncConfig Load() => _json is null ? new SyncConfig() : SyncConfigJson.Deserialize(_json);

    public void Save(SyncConfig config) => _json = SyncConfigJson.Serialize(config);
}
