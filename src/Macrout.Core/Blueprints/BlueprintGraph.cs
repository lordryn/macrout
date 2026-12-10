using Macrout.Core.Sensors;
using Macrout.Core.Timeline;

namespace Macrout.Core.Blueprints;

public enum BlueprintNodeKind
{
    Start,
    RunSection,
    ClickAction,
    KeyAction,
    WaitDelay,
    ReadSensor,
    FindOcrText,
    TextCondition,
    NumberCompare,
    LogicGate,
    Branch,
    WaitUntilSensor,
    SwitchText,
    LoopCount,
    StopMacro
}

public enum BlueprintLogicGateMode
{
    And,
    Or,
    Not
}

public enum BlueprintPinDirection
{
    Input,
    Output
}

public enum BlueprintPinType
{
    Exec,
    Bool,
    String,
    Number,
    Point
}

public sealed record BlueprintPin(
    string Id,
    string Label,
    BlueprintPinDirection Direction,
    BlueprintPinType PinType);

public sealed class BlueprintNode
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public BlueprintNodeKind Kind { get; set; }

    public string Title { get; set; } = string.Empty;

    public double X { get; set; }

    public double Y { get; set; }

    // Action / Flow parameters
    public string SectionName { get; set; } = "Main Sequence";

    public Guid? SensorId { get; set; }

    public bool DefaultCondition { get; set; } = true;

    public double DurationSeconds { get; set; } = 1.0;

    public double PollIntervalSeconds { get; set; } = 0.20;

    public int LoopIterations { get; set; } = 3;

    public int TargetX { get; set; } = 500;

    public int TargetY { get; set; } = 500;

    public int OffsetX { get; set; }

    public int OffsetY { get; set; }

    public string MouseButton { get; set; } = "left";

    public string KeyCode { get; set; } = "space";

    // Relational Condition & Switch parameters (set directly on Condition/Switch nodes!)
    public SensorComparisonOperator ConditionOperator { get; set; } = SensorComparisonOperator.Contains;

    public string ExpectedValue { get; set; } = string.Empty;

    public string SecondaryValue { get; set; } = string.Empty;

    public double ThresholdNumber { get; set; }

    public string CaptureVariableName { get; set; } = string.Empty;

    public BlueprintLogicGateMode GateMode { get; set; } = BlueprintLogicGateMode.And;

    public IReadOnlyList<BlueprintPin> GetPins() => GetPinsForKind(Kind, GateMode);

    public BlueprintNode Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        Title = Title,
        X = X,
        Y = Y,
        SectionName = SectionName,
        SensorId = SensorId,
        DefaultCondition = DefaultCondition,
        DurationSeconds = DurationSeconds,
        PollIntervalSeconds = PollIntervalSeconds,
        LoopIterations = LoopIterations,
        TargetX = TargetX,
        TargetY = TargetY,
        OffsetX = OffsetX,
        OffsetY = OffsetY,
        MouseButton = MouseButton,
        KeyCode = KeyCode,
        ConditionOperator = ConditionOperator,
        ExpectedValue = ExpectedValue,
        SecondaryValue = SecondaryValue,
        ThresholdNumber = ThresholdNumber,
        CaptureVariableName = CaptureVariableName,
        GateMode = GateMode
    };

    public static string GetDefaultTitle(BlueprintNodeKind kind) => kind switch
    {
        BlueprintNodeKind.Start => "On Macro Start",
        BlueprintNodeKind.RunSection => "Run Timeline Section",
        BlueprintNodeKind.ClickAction => "Mouse Click",
        BlueprintNodeKind.KeyAction => "Key Tap",
        BlueprintNodeKind.WaitDelay => "Delay / Wait",
        BlueprintNodeKind.ReadSensor => "Sensor Source",
        BlueprintNodeKind.FindOcrText => "Find OCR Text",
        BlueprintNodeKind.TextCondition => "Text Condition",
        BlueprintNodeKind.NumberCompare => "Number Compare",
        BlueprintNodeKind.LogicGate => "Boolean Logic",
        BlueprintNodeKind.Branch => "Branch (If / Else)",
        BlueprintNodeKind.WaitUntilSensor => "Wait Until Condition",
        BlueprintNodeKind.SwitchText => "Switch on Text",
        BlueprintNodeKind.LoopCount => "Loop N Times",
        BlueprintNodeKind.StopMacro => "Stop Macro",
        _ => kind.ToString()
    };

    public static IReadOnlyList<BlueprintPin> GetPinsForKind(
        BlueprintNodeKind kind,
        BlueprintLogicGateMode gateMode = BlueprintLogicGateMode.And) => kind switch
    {
        BlueprintNodeKind.Start =>
        [
            new BlueprintPin("exec_out", "Start", BlueprintPinDirection.Output, BlueprintPinType.Exec)
        ],
        BlueprintNodeKind.RunSection or BlueprintNodeKind.KeyAction or BlueprintNodeKind.WaitDelay =>
        [
            new BlueprintPin("exec_in", "In", BlueprintPinDirection.Input, BlueprintPinType.Exec),
            new BlueprintPin("exec_out", "Then", BlueprintPinDirection.Output, BlueprintPinType.Exec)
        ],
        BlueprintNodeKind.ClickAction =>
        [
            new BlueprintPin("exec_in", "In", BlueprintPinDirection.Input, BlueprintPinType.Exec),
            new BlueprintPin("target_in", "Target (X,Y)", BlueprintPinDirection.Input, BlueprintPinType.Point),
            new BlueprintPin("exec_out", "Then", BlueprintPinDirection.Output, BlueprintPinType.Exec)
        ],
        BlueprintNodeKind.ReadSensor =>
        [
            new BlueprintPin("text_out", "Text", BlueprintPinDirection.Output, BlueprintPinType.String),
            new BlueprintPin("num_out", "Number", BlueprintPinDirection.Output, BlueprintPinType.Number),
            new BlueprintPin("match_out", "Detected", BlueprintPinDirection.Output, BlueprintPinType.Bool),
            new BlueprintPin("point_out", "Location", BlueprintPinDirection.Output, BlueprintPinType.Point)
        ],
        BlueprintNodeKind.FindOcrText =>
        [
            new BlueprintPin("text_in", "OCR Source", BlueprintPinDirection.Input, BlueprintPinType.String),
            new BlueprintPin("found_out", "Found", BlueprintPinDirection.Output, BlueprintPinType.Bool),
            new BlueprintPin("point_out", "Coordinates", BlueprintPinDirection.Output, BlueprintPinType.Point),
            new BlueprintPin("matched_out", "Matched", BlueprintPinDirection.Output, BlueprintPinType.String)
        ],
        BlueprintNodeKind.TextCondition =>
        [
            new BlueprintPin("text_in", "Text", BlueprintPinDirection.Input, BlueprintPinType.String),
            new BlueprintPin("result_out", "Result", BlueprintPinDirection.Output, BlueprintPinType.Bool),
            new BlueprintPin("capture_out", "Captured", BlueprintPinDirection.Output, BlueprintPinType.String)
        ],
        BlueprintNodeKind.NumberCompare =>
        [
            new BlueprintPin("num_in", "Value", BlueprintPinDirection.Input, BlueprintPinType.Number),
            new BlueprintPin("result_out", "Result", BlueprintPinDirection.Output, BlueprintPinType.Bool)
        ],
        BlueprintNodeKind.LogicGate => gateMode == BlueprintLogicGateMode.Not
            ? [
                new BlueprintPin("a_in", "Input", BlueprintPinDirection.Input, BlueprintPinType.Bool),
                new BlueprintPin("result_out", "Not", BlueprintPinDirection.Output, BlueprintPinType.Bool)
            ]
            : [
                new BlueprintPin("a_in", "A", BlueprintPinDirection.Input, BlueprintPinType.Bool),
                new BlueprintPin("b_in", "B", BlueprintPinDirection.Input, BlueprintPinType.Bool),
                new BlueprintPin("result_out", "Result", BlueprintPinDirection.Output, BlueprintPinType.Bool)
            ],
        BlueprintNodeKind.Branch =>
        [
            new BlueprintPin("exec_in", "In", BlueprintPinDirection.Input, BlueprintPinType.Exec),
            new BlueprintPin("cond_in", "Condition", BlueprintPinDirection.Input, BlueprintPinType.Bool),
            new BlueprintPin("true_out", "True", BlueprintPinDirection.Output, BlueprintPinType.Exec),
            new BlueprintPin("false_out", "False", BlueprintPinDirection.Output, BlueprintPinType.Exec)
        ],
        BlueprintNodeKind.WaitUntilSensor =>
        [
            new BlueprintPin("exec_in", "In", BlueprintPinDirection.Input, BlueprintPinType.Exec),
            new BlueprintPin("cond_in", "Condition", BlueprintPinDirection.Input, BlueprintPinType.Bool),
            new BlueprintPin("match_out", "On True", BlueprintPinDirection.Output, BlueprintPinType.Exec),
            new BlueprintPin("timeout_out", "On Timeout", BlueprintPinDirection.Output, BlueprintPinType.Exec)
        ],
        BlueprintNodeKind.SwitchText =>
        [
            new BlueprintPin("exec_in", "In", BlueprintPinDirection.Input, BlueprintPinType.Exec),
            new BlueprintPin("text_in", "Text", BlueprintPinDirection.Input, BlueprintPinType.String),
            new BlueprintPin("case1_out", "Case 1", BlueprintPinDirection.Output, BlueprintPinType.Exec),
            new BlueprintPin("case2_out", "Case 2", BlueprintPinDirection.Output, BlueprintPinType.Exec),
            new BlueprintPin("default_out", "Default", BlueprintPinDirection.Output, BlueprintPinType.Exec)
        ],
        BlueprintNodeKind.LoopCount =>
        [
            new BlueprintPin("exec_in", "In", BlueprintPinDirection.Input, BlueprintPinType.Exec),
            new BlueprintPin("body_out", "Loop Body", BlueprintPinDirection.Output, BlueprintPinType.Exec),
            new BlueprintPin("done_out", "Completed", BlueprintPinDirection.Output, BlueprintPinType.Exec)
        ],
        BlueprintNodeKind.StopMacro =>
        [
            new BlueprintPin("exec_in", "Stop", BlueprintPinDirection.Input, BlueprintPinType.Exec)
        ],
        _ => []
    };
}

public sealed class BlueprintEdge
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid SourceNodeId { get; set; }

    public string SourcePinId { get; set; } = string.Empty;

    public Guid TargetNodeId { get; set; }

    public string TargetPinId { get; set; } = string.Empty;

    public BlueprintEdge Clone() => new()
    {
        Id = Id,
        SourceNodeId = SourceNodeId,
        SourcePinId = SourcePinId,
        TargetNodeId = TargetNodeId,
        TargetPinId = TargetPinId
    };
}

public sealed class BlueprintGraph
{
    public List<BlueprintNode> Nodes { get; set; } = [];

    public List<BlueprintEdge> Edges { get; set; } = [];

    public BlueprintGraph Clone() => new()
    {
        Nodes = Nodes.Select(n => n.Clone()).ToList(),
        Edges = Edges.Select(e => e.Clone()).ToList()
    };

    public BlueprintNode EnsureStartNode()
    {
        var existing = Nodes.FirstOrDefault(n => n.Kind == BlueprintNodeKind.Start);
        if (existing is not null)
        {
            return existing;
        }

        var start = new BlueprintNode
        {
            Kind = BlueprintNodeKind.Start,
            Title = BlueprintNode.GetDefaultTitle(BlueprintNodeKind.Start),
            X = 60,
            Y = 140
        };
        Nodes.Insert(0, start);
        return start;
    }

    public BlueprintEdge? ConnectPins(Guid sourceNodeId, string sourcePinId, Guid targetNodeId, string targetPinId)
    {
        if (sourceNodeId == targetNodeId)
        {
            return null;
        }

        var srcNode = Nodes.FirstOrDefault(n => n.Id == sourceNodeId);
        var dstNode = Nodes.FirstOrDefault(n => n.Id == targetNodeId);
        if (srcNode is null || dstNode is null)
        {
            return null;
        }

        var srcPin = srcNode.GetPins().FirstOrDefault(p => p.Id == sourcePinId && p.Direction == BlueprintPinDirection.Output);
        var dstPin = dstNode.GetPins().FirstOrDefault(p => p.Id == targetPinId && p.Direction == BlueprintPinDirection.Input);
        if (srcPin is null || dstPin is null || srcPin.PinType != dstPin.PinType)
        {
            return null;
        }

        // Prevent exact duplicate edge
        Edges.RemoveAll(e =>
            e.SourceNodeId == sourceNodeId && e.SourcePinId == sourcePinId &&
            e.TargetNodeId == targetNodeId && e.TargetPinId == targetPinId);

        // Exec output pin holds 1 outgoing execution flow; Data output pin can fan out to multiple conditions!
        if (srcPin.PinType == BlueprintPinType.Exec)
        {
            Edges.RemoveAll(e => e.SourceNodeId == sourceNodeId && e.SourcePinId == sourcePinId);
        }
        else
        {
            Edges.RemoveAll(e => e.TargetNodeId == targetNodeId && e.TargetPinId == targetPinId);
        }

        var edge = new BlueprintEdge
        {
            SourceNodeId = sourceNodeId,
            SourcePinId = sourcePinId,
            TargetNodeId = targetNodeId,
            TargetPinId = targetPinId
        };
        Edges.Add(edge);
        return edge;
    }

    public int DisconnectPin(Guid nodeId, string pinId) =>
        Edges.RemoveAll(e =>
            (e.SourceNodeId == nodeId && e.SourcePinId == pinId) ||
            (e.TargetNodeId == nodeId && e.TargetPinId == pinId));

    public void RemoveNode(Guid nodeId)
    {
        var node = Nodes.FirstOrDefault(n => n.Id == nodeId);
        if (node is null || node.Kind == BlueprintNodeKind.Start)
        {
            return;
        }

        Nodes.Remove(node);
        Edges.RemoveAll(e => e.SourceNodeId == nodeId || e.TargetNodeId == nodeId);
    }

    public static BlueprintGraph CreateFromTimelineSections(
        IReadOnlyList<TimelineSectionSlice> sections,
        SensorDefinition? primarySensor = null)
    {
        var graph = new BlueprintGraph();
        var start = graph.EnsureStartNode();

        Guid prevNodeId = start.Id;
        string prevPinId = "exec_out";
        double x = 310;
        const double y = 130;

        if (sections.Count == 0)
        {
            var runMain = new BlueprintNode
            {
                Kind = BlueprintNodeKind.RunSection,
                Title = "Run Timeline Section",
                SectionName = "Main Sequence",
                X = x,
                Y = y
            };
            graph.Nodes.Add(runMain);
            graph.ConnectPins(prevNodeId, prevPinId, runMain.Id, "exec_in");
            prevNodeId = runMain.Id;
            prevPinId = "exec_out";
            x += 265;
        }
        else
        {
            foreach (var sec in sections)
            {
                var secNode = new BlueprintNode
                {
                    Kind = BlueprintNodeKind.RunSection,
                    Title = "Run Timeline Section",
                    SectionName = sec.Name,
                    X = x,
                    Y = y
                };
                graph.Nodes.Add(secNode);
                graph.ConnectPins(prevNodeId, prevPinId, secNode.Id, "exec_in");
                prevNodeId = secNode.Id;
                prevPinId = "exec_out";
                x += 265;
            }
        }

        if (primarySensor is not null)
        {
            // Spawn pure Sensor Source -> TextCondition -> Branch chain illustrating relational Blueprint dataflow!
            var sensorNode = new BlueprintNode
            {
                Kind = BlueprintNodeKind.ReadSensor,
                Title = $"{primarySensor.Kind}: {primarySensor.Name}",
                SensorId = primarySensor.Id,
                X = x - 240,
                Y = y + 175
            };
            var textCond = new BlueprintNode
            {
                Kind = BlueprintNodeKind.TextCondition,
                Title = "Text Condition",
                ConditionOperator = SensorComparisonOperator.Contains,
                ExpectedValue = string.IsNullOrWhiteSpace(primarySensor.ExpectedValue) ? "Ready" : primarySensor.ExpectedValue,
                X = x + 15,
                Y = y + 175
            };
            var branch = new BlueprintNode
            {
                Kind = BlueprintNodeKind.Branch,
                Title = "Branch (If / Else)",
                X = x + 270,
                Y = y
            };

            graph.Nodes.AddRange([sensorNode, textCond, branch]);
            graph.ConnectPins(prevNodeId, prevPinId, branch.Id, "exec_in");
            graph.ConnectPins(sensorNode.Id, "text_out", textCond.Id, "text_in");
            graph.ConnectPins(textCond.Id, "result_out", branch.Id, "cond_in");
        }

        return graph;
    }
}
