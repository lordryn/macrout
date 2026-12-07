using System.Globalization;
using System.Text.Json;
using Macrout.Core.Models;

namespace Macrout.Core.Serialization;

/// <summary>
/// Serializes and deserializes Macrout event lists.
/// Fully backward-compatible with Macrout Python v2.x JSON files and tolerant of legacy v1 files.
/// </summary>
public static class MacroSerializer
{
    public static string Serialize(IEnumerable<MacroEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartArray();
            foreach (var ev in events)
            {
                WriteEvent(writer, ev);
            }
            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    public static void SaveToFile(string filePath, IEnumerable<MacroEvent> events)
    {
        var json = Serialize(events);
        File.WriteAllText(filePath, json);
    }

    public static List<MacroEvent> LoadFromFile(string filePath)
    {
        var json = File.ReadAllText(filePath);
        return Deserialize(json);
    }

    public static List<MacroEvent> Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });

        JsonElement arrayElement;
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            arrayElement = doc.RootElement;
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                 doc.RootElement.TryGetProperty("events", out var nestedEvents) &&
                 nestedEvents.ValueKind == JsonValueKind.Array)
        {
            arrayElement = nestedEvents;
        }
        else
        {
            throw new JsonException("Macro JSON must be an array of event objects or an object containing an 'events' array.");
        }

        var list = new List<MacroEvent>();
        foreach (var element in arrayElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var ev = ParseEvent(element);
            if (ev is not null)
            {
                list.Add(ev);
            }
        }

        return list;
    }

    private static void WriteEvent(Utf8JsonWriter writer, MacroEvent ev)
    {
        writer.WriteStartObject();
        writer.WriteString("type", ev.JsonType);

        switch (ev)
        {
            case MousePressEvent mp:
                writer.WriteNumber("x", mp.X);
                writer.WriteNumber("y", mp.Y);
                writer.WriteString("button", mp.Button);
                writer.WriteNumber("delay", Math.Round(mp.DelaySeconds, 4));
                writer.WriteNumber("variance", mp.VariancePixels);
                writer.WriteNumber("delay_variance", Math.Round(mp.DelayVarianceSeconds, 4));
                break;

            case MouseReleaseEvent mr:
                writer.WriteNumber("x", mr.X);
                writer.WriteNumber("y", mr.Y);
                writer.WriteString("button", mr.Button);
                writer.WriteNumber("delay", Math.Round(mr.DelaySeconds, 4));
                writer.WriteNumber("variance", mr.VariancePixels);
                writer.WriteNumber("delay_variance", Math.Round(mr.DelayVarianceSeconds, 4));
                break;

            case ClickEvent click:
                writer.WriteNumber("x", click.X);
                writer.WriteNumber("y", click.Y);
                writer.WriteString("button", click.Button);
                writer.WriteNumber("delay", Math.Round(click.DelaySeconds, 4));
                writer.WriteNumber("variance", click.VariancePixels);
                writer.WriteNumber("delay_variance", Math.Round(click.DelayVarianceSeconds, 4));
                break;

            case KeyMacroEvent key:
                writer.WriteString("key_code", key.KeyCode);
                writer.WriteString("action", key.Action);
                writer.WriteNumber("delay", Math.Round(key.DelaySeconds, 4));
                writer.WriteNumber("delay_variance", Math.Round(key.DelayVarianceSeconds, 4));
                break;

            case WaitEvent wait:
                writer.WriteNumber("duration", Math.Round(wait.DurationSeconds, 4));
                writer.WriteNumber("delay_variance", Math.Round(wait.DelayVarianceSeconds, 4));
                break;

            case FlagEvent flag:
                writer.WriteString("text", flag.Text);
                break;
        }

        writer.WriteEndObject();
    }

    private static MacroEvent? ParseEvent(JsonElement obj)
    {
        var rawType = ReadString(obj, "type");
        if (string.IsNullOrWhiteSpace(rawType))
        {
            return null;
        }

        // Legacy v1 flag format: {"type": "Flag: Description Here", ...}
        if (rawType.StartsWith("Flag:", StringComparison.OrdinalIgnoreCase))
        {
            return new FlagEvent(rawType);
        }

        return rawType.Trim().ToLowerInvariant() switch
        {
            "mouse_down" => new MousePressEvent(
                ReadInt(obj, "x"),
                ReadInt(obj, "y"),
                ReadString(obj, "button") ?? "left",
                ReadDouble(obj, "delay", 0.1),
                ReadInt(obj, "variance", 0),
                ReadDouble(obj, "delay_variance", 0.0)),

            "mouse_up" => new MouseReleaseEvent(
                ReadInt(obj, "x"),
                ReadInt(obj, "y"),
                ReadString(obj, "button") ?? "left",
                ReadDouble(obj, "delay", 0.1),
                ReadInt(obj, "variance", 0),
                ReadDouble(obj, "delay_variance", 0.0)),

            "click" => new ClickEvent(
                ReadInt(obj, "x"),
                ReadInt(obj, "y"),
                ReadString(obj, "button") ?? "left",
                ReadDouble(obj, "delay", 0.1),
                ReadInt(obj, "variance", 0),
                ReadDouble(obj, "delay_variance", 0.0)),

            "key" => ParseKeyOrLegacyKey(obj),

            "wait" => new WaitEvent(
                ReadDouble(obj, "duration", ReadDouble(obj, "delay", 1.0)),
                ReadDouble(obj, "delay_variance", 0.0)),

            "flag" => new FlagEvent(ReadString(obj, "text") ?? "--- SECTION ---"),

            // Legacy v1 Mouse entry: {"type": "Mouse", "action": "press"|"release"|"click", "x": "100", "y": "200", "button_key": "left", "delay": "0.1"}
            "mouse" => ParseLegacyMouse(obj),

            _ => null
        };
    }

    private static KeyMacroEvent ParseKeyOrLegacyKey(JsonElement obj)
    {
        var keyCode = ReadString(obj, "key_code") ?? ReadString(obj, "button_key") ?? "space";
        var action = ReadString(obj, "action") ?? "press";
        var delay = ReadDouble(obj, "delay", 0.1);
        var delayVar = ReadDouble(obj, "delay_variance", 0.0);
        return new KeyMacroEvent(keyCode, action, delay, delayVar);
    }

    private static MacroEvent ParseLegacyMouse(JsonElement obj)
    {
        var action = (ReadString(obj, "action") ?? "click").Trim().ToLowerInvariant();
        var x = ReadInt(obj, "x");
        var y = ReadInt(obj, "y");
        var button = ReadString(obj, "button") ?? ReadString(obj, "button_key") ?? "left";
        var delay = ReadDouble(obj, "delay", 0.1);
        var variance = ReadInt(obj, "variance", 0);
        var delayVar = ReadDouble(obj, "delay_variance", 0.0);

        return action switch
        {
            "press" => new MousePressEvent(x, y, button, delay, variance, delayVar),
            "release" => new MouseReleaseEvent(x, y, button, delay, variance, delayVar),
            _ => new ClickEvent(x, y, button, delay, variance, delayVar)
        };
    }

    private static string? ReadString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el))
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            _ => null
        };
    }

    private static int ReadInt(JsonElement obj, string prop, int fallback = 0)
    {
        if (!obj.TryGetProperty(prop, out var el))
        {
            return fallback;
        }

        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out var i)) return i;
            if (el.TryGetDouble(out var d)) return (int)Math.Round(d);
        }
        else if (el.ValueKind == JsonValueKind.String &&
                 double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return (int)Math.Round(parsed);
        }

        return fallback;
    }

    private static double ReadDouble(JsonElement obj, string prop, double fallback = 0.0)
    {
        if (!obj.TryGetProperty(prop, out var el))
        {
            return fallback;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d))
        {
            return d;
        }

        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return fallback;
    }
}
