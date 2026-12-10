using System.Globalization;
using System.Text;
using System.Text.Json;
using Macrout.Core.Blueprints;
using Macrout.Core.Models;
using Macrout.Core.Sensors;

namespace Macrout.Core.Serialization;

/// <summary>
/// Serializes and deserializes Macrout event timelines and extended v3.1 Blueprint + Sensor documents.
/// Pure linear timelines continue to serialize as flat JSON arrays for 100% Python v2 / v3.0 backward compatibility.
/// </summary>
public static class MacroSerializer
{
    public static string Serialize(IEnumerable<MacroEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            WriteEventsArray(writer, events);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string SerializeDocument(MacroDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (!document.RequiresExtendedEnvelope)
        {
            return Serialize(document.Events);
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("schemaVersion", "3.1");
            writer.WriteString("mode", document.Mode == MacroWorkspaceMode.Blueprint ? "blueprint" : "timeline");

            writer.WritePropertyName("events");
            WriteEventsArray(writer, document.Events);

            writer.WritePropertyName("sensors");
            writer.WriteStartArray();
            foreach (var s in document.Sensors)
            {
                WriteSensor(writer, s);
            }
            writer.WriteEndArray();

            writer.WritePropertyName("graph");
            WriteGraph(writer, document.Graph);

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static void SaveToFile(string filePath, IEnumerable<MacroEvent> events)
    {
        var json = Serialize(events);
        File.WriteAllText(filePath, json);
    }

    public static void SaveDocumentToFile(string filePath, MacroDocument document)
    {
        var json = SerializeDocument(document);
        File.WriteAllText(filePath, json);
    }

    public static List<MacroEvent> LoadFromFile(string filePath)
    {
        var json = File.ReadAllText(filePath);
        return Deserialize(json);
    }

    public static MacroDocument LoadDocumentFromFile(string filePath)
    {
        var json = File.ReadAllText(filePath);
        return DeserializeDocument(json);
    }

    public static List<MacroEvent> Deserialize(string json) => DeserializeDocument(json).Events;

    public static MacroDocument DeserializeDocument(string json)
    {
        var docModel = new MacroDocument();
        if (string.IsNullOrWhiteSpace(json))
        {
            return docModel;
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

            var modeStr = ReadString(doc.RootElement, "mode");
            if (string.Equals(modeStr, "blueprint", StringComparison.OrdinalIgnoreCase))
            {
                docModel.Mode = MacroWorkspaceMode.Blueprint;
            }

            if (doc.RootElement.TryGetProperty("sensors", out var sensorsArr) &&
                sensorsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var sEl in sensorsArr.EnumerateArray())
                {
                    if (sEl.ValueKind == JsonValueKind.Object)
                    {
                        docModel.Sensors.Add(ParseSensor(sEl));
                    }
                }
            }

            if (doc.RootElement.TryGetProperty("graph", out var graphObj) &&
                graphObj.ValueKind == JsonValueKind.Object)
            {
                docModel.Graph = ParseGraph(graphObj);
            }
        }
        else
        {
            throw new JsonException("Macro JSON must be an array of event objects or an object containing an 'events' array.");
        }

        foreach (var element in arrayElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var ev = ParseEvent(element);
            if (ev is not null)
            {
                docModel.Events.Add(ev);
            }
        }

        return docModel;
    }

    private static void WriteEventsArray(Utf8JsonWriter writer, IEnumerable<MacroEvent> events)
    {
        writer.WriteStartArray();
        foreach (var ev in events)
        {
            WriteEvent(writer, ev);
        }
        writer.WriteEndArray();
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

    private static void WriteSensor(Utf8JsonWriter writer, SensorDefinition s)
    {
        writer.WriteStartObject();
        writer.WriteString("id", s.Id.ToString());
        writer.WriteString("name", s.Name);
        writer.WriteString("kind", s.Kind.ToString());
        writer.WriteNumber("regionX", s.Region.X);
        writer.WriteNumber("regionY", s.Region.Y);
        writer.WriteNumber("regionW", s.Region.Width);
        writer.WriteNumber("regionH", s.Region.Height);
        writer.WriteString("ocrPreprocess", s.OcrPreprocess.ToString());
        writer.WriteString("targetHexColor", s.TargetHexColor);
        writer.WriteNumber("colorTolerance", s.ColorTolerance);
        writer.WriteNumber("templateW", s.TemplateWidth);
        writer.WriteNumber("templateH", s.TemplateHeight);
        if (!string.IsNullOrEmpty(s.TemplateBgraBase64))
        {
            writer.WriteString("templateBgra", s.TemplateBgraBase64);
        }
        writer.WriteNumber("matchConfidence", Math.Round(s.MatchConfidenceThreshold, 4));
        writer.WriteString("filePath", s.FilePath);
        writer.WriteString("fileMode", s.FileMode.ToString());
        writer.WriteString("jsonPath", s.JsonPath);
        writer.WriteString("operator", s.Operator.ToString());
        writer.WriteString("expectedValue", s.ExpectedValue);
        writer.WriteString("captureVar", s.CaptureVariableName);
        writer.WriteEndObject();
    }

    private static SensorDefinition ParseSensor(JsonElement obj)
    {
        var idStr = ReadString(obj, "id");
        var id = Guid.TryParse(idStr, out var parsedId) ? parsedId : Guid.NewGuid();
        _ = Enum.TryParse<SensorKind>(ReadString(obj, "kind"), ignoreCase: true, out var kind);
        _ = Enum.TryParse<OcrPreprocessMode>(ReadString(obj, "ocrPreprocess"), ignoreCase: true, out var pre);
        _ = Enum.TryParse<FileSensorReadMode>(ReadString(obj, "fileMode"), ignoreCase: true, out var fMode);
        _ = Enum.TryParse<SensorComparisonOperator>(ReadString(obj, "operator"), ignoreCase: true, out var op);

        var templateW = ReadInt(obj, "templateW", 0);
        var templateH = ReadInt(obj, "templateH", 0);
        var templateBgra = ReadString(obj, "templateBgra") ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(templateBgra) || templateW != 0 || templateH != 0)
        {
            var maxAllowed = ImageTemplateMatcher.ValidateTemplateDimensions(templateW, templateH, out var expectedBytes);
            if (expectedBytes > maxAllowed)
            {
                throw new InvalidDataException($"Sensor template size {expectedBytes} bytes exceeds maximum {ImageTemplateMatcher.MaxDecompressedTemplateBytes} bytes.");
            }

            if (!string.IsNullOrWhiteSpace(templateBgra))
            {
                _ = ImageTemplateMatcher.DecodeTemplateBase64(templateW, templateH, templateBgra);
            }
        }

        return new SensorDefinition
        {
            Id = id,
            Name = ReadString(obj, "name") ?? "Sensor",
            Kind = kind,
            Region = new ScreenRect(
                ReadInt(obj, "regionX", 100),
                ReadInt(obj, "regionY", 100),
                Math.Max(1, ReadInt(obj, "regionW", 200)),
                Math.Max(1, ReadInt(obj, "regionH", 50))),
            OcrPreprocess = pre,
            TargetHexColor = ReadString(obj, "targetHexColor") ?? "#0EA5E9",
            ColorTolerance = ReadInt(obj, "colorTolerance", 28),
            TemplateWidth = templateW,
            TemplateHeight = templateH,
            TemplateBgraBase64 = templateBgra,
            MatchConfidenceThreshold = ReadDouble(obj, "matchConfidence", 0.88),
            FilePath = ReadString(obj, "filePath") ?? string.Empty,
            FileMode = fMode,
            JsonPath = ReadString(obj, "jsonPath") ?? string.Empty,
            Operator = op,
            ExpectedValue = ReadString(obj, "expectedValue") ?? string.Empty,
            CaptureVariableName = ReadString(obj, "captureVar") ?? string.Empty
        };
    }

    private static void WriteGraph(Utf8JsonWriter writer, BlueprintGraph graph)
    {
        writer.WriteStartObject();

        writer.WritePropertyName("nodes");
        writer.WriteStartArray();
        foreach (var n in graph.Nodes)
        {
            writer.WriteStartObject();
            writer.WriteString("id", n.Id.ToString());
            writer.WriteString("kind", n.Kind.ToString());
            writer.WriteString("title", n.Title);
            writer.WriteNumber("x", Math.Round(n.X, 1));
            writer.WriteNumber("y", Math.Round(n.Y, 1));
            writer.WriteString("sectionName", n.SectionName);
            if (n.SensorId.HasValue)
            {
                writer.WriteString("sensorId", n.SensorId.Value.ToString());
            }
            writer.WriteBoolean("defaultCondition", n.DefaultCondition);
            writer.WriteNumber("duration", Math.Round(n.DurationSeconds, 4));
            writer.WriteNumber("pollInterval", Math.Round(n.PollIntervalSeconds, 4));
            writer.WriteNumber("loopIterations", n.LoopIterations);
            writer.WriteNumber("targetX", n.TargetX);
            writer.WriteNumber("targetY", n.TargetY);
            writer.WriteNumber("offsetX", n.OffsetX);
            writer.WriteNumber("offsetY", n.OffsetY);
            writer.WriteString("mouseButton", n.MouseButton);
            writer.WriteString("keyCode", n.KeyCode);
            writer.WriteString("condOperator", n.ConditionOperator.ToString());
            writer.WriteString("expectedValue", n.ExpectedValue);
            writer.WriteString("secondaryValue", n.SecondaryValue);
            writer.WriteNumber("thresholdNumber", n.ThresholdNumber);
            writer.WriteString("captureVar", n.CaptureVariableName);
            writer.WriteString("gateMode", n.GateMode.ToString());
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WritePropertyName("edges");
        writer.WriteStartArray();
        foreach (var e in graph.Edges)
        {
            writer.WriteStartObject();
            writer.WriteString("id", e.Id.ToString());
            writer.WriteString("sourceNodeId", e.SourceNodeId.ToString());
            writer.WriteString("sourcePinId", e.SourcePinId);
            writer.WriteString("targetNodeId", e.TargetNodeId.ToString());
            writer.WriteString("targetPinId", e.TargetPinId);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteEndObject();
    }

    private static BlueprintGraph ParseGraph(JsonElement graphObj)
    {
        var graph = new BlueprintGraph();

        if (graphObj.TryGetProperty("nodes", out var nodesArr) && nodesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var nObj in nodesArr.EnumerateArray())
            {
                if (nObj.ValueKind != JsonValueKind.Object) continue;
                var id = Guid.TryParse(ReadString(nObj, "id"), out var gid) ? gid : Guid.NewGuid();
                _ = Enum.TryParse<BlueprintNodeKind>(ReadString(nObj, "kind"), ignoreCase: true, out var kind);
                Guid? sensorId = Guid.TryParse(ReadString(nObj, "sensorId"), out var sid) ? sid : null;

                var defaultCond = true;
                if (nObj.TryGetProperty("defaultCondition", out var dcEl) &&
                    (dcEl.ValueKind == JsonValueKind.True || dcEl.ValueKind == JsonValueKind.False))
                {
                    defaultCond = dcEl.GetBoolean();
                }

                _ = Enum.TryParse<SensorComparisonOperator>(ReadString(nObj, "condOperator"), ignoreCase: true, out var condOp);
                _ = Enum.TryParse<BlueprintLogicGateMode>(ReadString(nObj, "gateMode"), ignoreCase: true, out var gateMode);

                graph.Nodes.Add(new BlueprintNode
                {
                    Id = id,
                    Kind = kind,
                    Title = ReadString(nObj, "title") ?? BlueprintNode.GetDefaultTitle(kind),
                    X = ReadDouble(nObj, "x", 100),
                    Y = ReadDouble(nObj, "y", 100),
                    SectionName = ReadString(nObj, "sectionName") ?? "Main Sequence",
                    SensorId = sensorId,
                    DefaultCondition = defaultCond,
                    DurationSeconds = ReadDouble(nObj, "duration", 1.0),
                    PollIntervalSeconds = ReadDouble(nObj, "pollInterval", 0.2),
                    LoopIterations = ReadInt(nObj, "loopIterations", 3),
                    TargetX = ReadInt(nObj, "targetX", 500),
                    TargetY = ReadInt(nObj, "targetY", 500),
                    OffsetX = ReadInt(nObj, "offsetX", 0),
                    OffsetY = ReadInt(nObj, "offsetY", 0),
                    MouseButton = ReadString(nObj, "mouseButton") ?? "left",
                    KeyCode = ReadString(nObj, "keyCode") ?? "space",
                    ConditionOperator = condOp,
                    ExpectedValue = ReadString(nObj, "expectedValue") ?? string.Empty,
                    SecondaryValue = ReadString(nObj, "secondaryValue") ?? string.Empty,
                    ThresholdNumber = ReadDouble(nObj, "thresholdNumber", 0.0),
                    CaptureVariableName = ReadString(nObj, "captureVar") ?? string.Empty,
                    GateMode = gateMode
                });
            }
        }

        if (graphObj.TryGetProperty("edges", out var edgesArr) && edgesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var eObj in edgesArr.EnumerateArray())
            {
                if (eObj.ValueKind != JsonValueKind.Object) continue;
                if (Guid.TryParse(ReadString(eObj, "sourceNodeId"), out var srcId) &&
                    Guid.TryParse(ReadString(eObj, "targetNodeId"), out var dstId))
                {
                    var edgeId = Guid.TryParse(ReadString(eObj, "id"), out var eid) ? eid : Guid.NewGuid();
                    graph.Edges.Add(new BlueprintEdge
                    {
                        Id = edgeId,
                        SourceNodeId = srcId,
                        SourcePinId = ReadString(eObj, "sourcePinId") ?? string.Empty,
                        TargetNodeId = dstId,
                        TargetPinId = ReadString(eObj, "targetPinId") ?? string.Empty
                    });
                }
            }
        }

        return graph;
    }

    private static MacroEvent? ParseEvent(JsonElement obj)
    {
        var rawType = ReadString(obj, "type");
        if (string.IsNullOrWhiteSpace(rawType))
        {
            return null;
        }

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
