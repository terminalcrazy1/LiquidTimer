using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiquidTimer.Core;

/// <summary>Shared JSON options matching Swift's Codable / JSONEncoder layout.</summary>
public static class JsonCodec
{
    public static readonly JsonSerializerOptions Compact = Create(false);
    public static readonly JsonSerializerOptions Pretty = Create(true);

    private static JsonSerializerOptions Create(bool indented)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNameCaseInsensitive = false,
        };
        options.Converters.Add(new Iso8601SecondsConverter());
        options.Converters.Add(new UppercaseGuidConverter());
        options.Converters.Add(new TimerKindJsonConverter());
        options.Converters.Add(new ResetTypeJsonConverter());
        options.Converters.Add(new ResetRuleJsonConverter());
        options.Converters.Add(new FlexibleListConverter<TimerUnit>());
        options.Converters.Add(new FlexibleListConverter<HistoryEntry>());
        return options;
    }

    public static string SerializeState(AppState state, bool pretty = false) =>
        JsonSerializer.Serialize(state, pretty ? Pretty : Compact);

    public static AppState DeserializeState(string json) =>
        JsonSerializer.Deserialize<AppState>(json, Compact) ?? new AppState();

    public static string SerializeEnvelope(SyncEnvelope envelope) =>
        JsonSerializer.Serialize(envelope, Compact);

    public static SyncEnvelope DeserializeEnvelope(string json) =>
        JsonSerializer.Deserialize<SyncEnvelope>(json, Compact)
        ?? throw new JsonException("Envelope was null.");
}

/// <summary>Swift .iso8601: UTC with second precision, e.g. 2026-12-14T09:30:00Z.</summary>
public sealed class Iso8601SecondsConverter : JsonConverter<DateTimeOffset>
{
    public const string Format = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.GetString() ?? throw new JsonException("Expected ISO8601 date string.");
        if (!DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            throw new JsonException($"Invalid ISO8601 date: {raw}");
        }
        return parsed.ToUniversalTime();
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        var utc = value.ToUniversalTime();
        var whole = new DateTimeOffset(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        writer.WriteStringValue(whole.ToString(Format, CultureInfo.InvariantCulture));
    }

    public static string ToWire(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        var whole = new DateTimeOffset(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        return whole.ToString(Format, CultureInfo.InvariantCulture);
    }

    public static DateTimeOffset ParseWire(string raw) =>
        DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal).ToUniversalTime();
}

/// <summary>Swift UUID encodes as an uppercase UUID string.</summary>
public sealed class UppercaseGuidConverter : JsonConverter<Guid>
{
    public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected UUID string.");
        }
        var raw = reader.GetString();
        if (!Guid.TryParse(raw, out var value))
        {
            throw new JsonException($"Invalid UUID: {raw}");
        }
        return value;
    }

    public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString("D").ToUpperInvariant());
    }
}

public sealed class TimerKindJsonConverter : JsonConverter<TimerKind>
{
    public override TimerKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.GetString();
        return raw switch
        {
            "standaloneUp" => TimerKind.StandaloneUp,
            "standaloneDown" => TimerKind.StandaloneDown,
            "linkedUp" => TimerKind.LinkedUp,
            "linkedDown" => TimerKind.LinkedDown,
            "linkedPair" => TimerKind.LinkedDown, // legacy migration
            _ => throw new JsonException($"Unknown TimerKind: {raw}"),
        };
    }

    public override void Write(Utf8JsonWriter writer, TimerKind value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.RawValue());
    }
}

public sealed class ResetTypeJsonConverter : JsonConverter<ResetType>
{
    public override ResetType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.GetString();
        return raw switch
        {
            "manual" => ResetType.Manual,
            "scheduled" => ResetType.Scheduled,
            _ => throw new JsonException($"Unknown ResetType: {raw}"),
        };
    }

    public override void Write(Utf8JsonWriter writer, ResetType value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value == ResetType.Manual ? "manual" : "scheduled");
    }
}

/// <summary>
/// Swift Codable single-key enum shape:
/// {"none":true}, {"daily":{"hour":h,"minute":m}},
/// {"weekly":{"weekday":w,"hour":h,"minute":m}},
/// {"monthly":{"day":d,"hour":h,"minute":m}},
/// {"custom":{"intervalSeconds":n,"anchor":"...Z"}}.
/// Legacy/empty {"none":{}}, empty root {}, and null all decode to None.
/// </summary>
public sealed class ResetRuleJsonConverter : JsonConverter<ResetRule>
{
    public override bool HandleNull => true;

    public override ResetRule Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return ResetRule.None();
        }
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("ResetRule must be an object.");
        }
        using var enumerator = root.EnumerateObject();
        if (!enumerator.MoveNext())
        {
            return ResetRule.None();
        }
        var prop = enumerator.Current;
        var name = prop.Name;
        var body = prop.Value;
        switch (name)
        {
            case "none":
                return ResetRule.None();
            case "daily":
                return ResetRule.Daily(
                    GetInt(body, "hour"),
                    GetInt(body, "minute"));
            case "weekly":
                return ResetRule.Weekly(
                    GetInt(body, "weekday"),
                    GetInt(body, "hour"),
                    GetInt(body, "minute"));
            case "monthly":
                return ResetRule.Monthly(
                    GetInt(body, "day"),
                    GetInt(body, "hour"),
                    GetInt(body, "minute"));
            case "custom":
                return ResetRule.Custom(
                    GetDouble(body, "intervalSeconds"),
                    GetDate(body, "anchor"));
            default:
                throw new JsonException($"Unknown ResetRule case: {name}");
        }
    }

    public override void Write(Utf8JsonWriter writer, ResetRule value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        switch (value.Kind)
        {
            case ResetRuleKind.None:
                writer.WritePropertyName("none");
                writer.WriteBooleanValue(true);
                break;
            case ResetRuleKind.Daily:
                writer.WritePropertyName("daily");
                writer.WriteStartObject();
                writer.WriteNumber("hour", value.Hour);
                writer.WriteNumber("minute", value.Minute);
                writer.WriteEndObject();
                break;
            case ResetRuleKind.Weekly:
                writer.WritePropertyName("weekly");
                writer.WriteStartObject();
                writer.WriteNumber("weekday", value.Weekday);
                writer.WriteNumber("hour", value.Hour);
                writer.WriteNumber("minute", value.Minute);
                writer.WriteEndObject();
                break;
            case ResetRuleKind.Monthly:
                writer.WritePropertyName("monthly");
                writer.WriteStartObject();
                writer.WriteNumber("day", value.Day);
                writer.WriteNumber("hour", value.Hour);
                writer.WriteNumber("minute", value.Minute);
                writer.WriteEndObject();
                break;
            case ResetRuleKind.Custom:
                writer.WritePropertyName("custom");
                writer.WriteStartObject();
                writer.WriteNumber("intervalSeconds", value.IntervalSeconds);
                writer.WriteString("anchor", Iso8601SecondsConverter.ToWire(value.Anchor));
                writer.WriteEndObject();
                break;
        }
        writer.WriteEndObject();
    }

    private static int GetInt(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var prop))
        {
            throw new JsonException($"Missing {name}.");
        }
        return prop.GetInt32();
    }

    private static double GetDouble(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var prop))
        {
            throw new JsonException($"Missing {name}.");
        }
        return prop.GetDouble();
    }

    private static DateTimeOffset GetDate(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var prop))
        {
            throw new JsonException($"Missing {name}.");
        }
        return Iso8601SecondsConverter.ParseWire(prop.GetString() ?? throw new JsonException($"Invalid {name}."));
    }
}

/// <summary>
/// Firebase-safe list decoding: accepts a JSON array, a numeric-key object
/// (Firebase list-as-object, sorted ascending by integer key), or null/empty
/// object -> empty list. Writes a normal JSON array.
/// </summary>
public sealed class FlexibleListConverter<T> : JsonConverter<List<T>>
{
    public override bool HandleNull => true;

    public override List<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return [];
        }
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var list = new List<T>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var item = JsonSerializer.Deserialize<T>(ref reader, options);
                if (item is not null)
                {
                    list.Add(item);
                }
            }
            if (reader.TokenType != JsonTokenType.EndArray)
            {
                throw new JsonException("Unexpected end of array.");
            }
            return list;
        }
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var entries = new List<(int Key, JsonElement Value)>();
            using var doc = JsonDocument.ParseValue(ref reader);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var key))
                {
                    throw new JsonException($"Expected numeric list key, got: {prop.Name}");
                }
                entries.Add((key, prop.Value.Clone()));
            }
            entries.Sort((a, b) => a.Key.CompareTo(b.Key));
            var list = new List<T>(entries.Count);
            foreach (var entry in entries)
            {
                var item = entry.Value.Deserialize<T>(options);
                if (item is not null)
                {
                    list.Add(item);
                }
            }
            return list;
        }
        throw new JsonException("Expected array or object for list.");
    }

    public override void Write(Utf8JsonWriter writer, List<T> value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartArray();
        foreach (var item in value)
        {
            JsonSerializer.Serialize(writer, item, options);
        }
        writer.WriteEndArray();
    }
}
