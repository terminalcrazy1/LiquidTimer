using System.Text;

namespace LiquidTimer.Core;

public enum SseEventKind
{
    Put,
    Patch,
    KeepAlive,
}

/// <summary>A dispatched Server-Sent Events frame from the Firebase RTDB stream.</summary>
public sealed record SseEvent(SseEventKind Kind, string Data);

/// <summary>
/// Incremental Server-Sent Events line parser for Firebase RTDB REST streaming.
/// Feed one line at a time; a blank line dispatches the frame. Comments (<c>:</c>)
/// and unknown fields/events are ignored. Multi-line <c>data</c> fields join with
/// <c>\n</c>, matching the SSE spec.
/// </summary>
public sealed class SseParser
{
    private readonly List<string> _dataLines = [];
    private string? _eventName;

    /// <summary>Feeds a single line (with or without trailing CR/LF). Returns a frame on a blank line.</summary>
    public SseEvent? FeedLine(string? line)
    {
        if (line is null)
        {
            return null;
        }
        if (line.EndsWith('\r'))
        {
            line = line[..^1];
        }
        if (line.Length == 0)
        {
            return Dispatch();
        }
        if (line[0] == ':')
        {
            return null;
        }

        string field;
        string value;
        var colon = line.IndexOf(':');
        if (colon < 0)
        {
            field = line;
            value = string.Empty;
        }
        else
        {
            field = line[..colon];
            value = line[(colon + 1)..];
            if (value.Length > 0 && value[0] == ' ')
            {
                value = value[1..];
            }
        }

        switch (field)
        {
            case "event":
                _eventName = value;
                break;
            case "data":
                _dataLines.Add(value);
                break;
            default:
                // Unknown fields ignored.
                break;
        }
        return null;
    }

    /// <summary>Dispatches any pending frame (useful at end-of-stream); normally blank lines dispatch.</summary>
    public SseEvent? Flush() => Dispatch();

    private SseEvent? Dispatch()
    {
        var name = _eventName;
        var data = _dataLines.Count == 0 ? string.Empty : string.Join("\n", _dataLines);
        _eventName = null;
        _dataLines.Clear();
        if (name is null)
        {
            return null;
        }
        return name switch
        {
            "put" => new SseEvent(SseEventKind.Put, data),
            "patch" => new SseEvent(SseEventKind.Patch, data),
            "keep-alive" => new SseEvent(SseEventKind.KeepAlive, data),
            _ => null,
        };
    }
}
