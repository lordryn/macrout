using System.Diagnostics;
using System.Globalization;
using Macrout.Core.Engine;
using Macrout.Core.Input;
using Macrout.Core.Models;
using Macrout.Core.Sensors;
using Macrout.Core.Timeline;

namespace Macrout.Core.Blueprints;

public sealed record BlueprintPlaybackProgress(
    bool IsPlaying,
    Guid? ActiveNodeId,
    Guid? ActiveEdgeId,
    int ActiveTimelineEventIndex,
    int CurrentLoop,
    int TargetLoops,
    double ElapsedSeconds,
    Guid? LastEvaluatedSensorNodeId = null,
    SensorSample? LastSensorSample = null);

/// <summary>
/// Conditional visual node graph execution engine with pure dataflow evaluation
/// (Sensor Source -> TextCondition / NumberCompare / LogicGate -> Branch / WaitUntil / SwitchText),
/// per-tick sensor sample caching, corner fail-safe protection, and automatic held-input cleanup.
/// </summary>
public sealed class BlueprintGraphPlayer
{
    private readonly IInputSimulator _input;
    private readonly ISensorEvaluator _sensors;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _runTask;

    public BlueprintGraphPlayer(IInputSimulator input, ISensorEvaluator sensors)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _sensors = sensors ?? throw new ArgumentNullException(nameof(sensors));
    }

    public const int DefaultMaxLoopNestingDepth = 64;
    public const int DefaultMaxNodeStepsPerPass = 50_000;

    public bool IsPlaying { get; private set; }

    public bool EnableCornerFailSafe { get; set; } = true;

    public int MaxLoopNestingDepth { get; set; } = DefaultMaxLoopNestingDepth;

    public int MaxNodeStepsPerPass { get; set; } = DefaultMaxNodeStepsPerPass;

    public event Action<BlueprintPlaybackProgress>? ProgressChanged;

    public event Action<PlaybackFinishedResult>? PlaybackFinished;

    public Task StartAsync(
        MacroDocument documentSnapshot,
        int loops = 1,
        int? randomSeed = null)
    {
        ArgumentNullException.ThrowIfNull(documentSnapshot);

        lock (_sync)
        {
            if (IsPlaying)
            {
                return _runTask ?? Task.CompletedTask;
            }

            var clonedGraph = documentSnapshot.Graph.Clone();
            var clonedEvents = documentSnapshot.Events.Select(e => e.Clone()).ToList();
            var clonedSensors = documentSnapshot.Sensors.Select(s => s.Clone()).ToDictionary(s => s.Id);

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            IsPlaying = true;

            _runTask = Task.Run(() => RunGraphLoopsAsync(clonedGraph, clonedEvents, clonedSensors, loops, randomSeed, token));
            return _runTask;
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            cts = _cts;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task RunGraphLoopsAsync(
        BlueprintGraph graph,
        List<MacroEvent> timelineEvents,
        Dictionary<Guid, SensorDefinition> sensorMap,
        int targetLoops,
        int? randomSeed,
        CancellationToken token)
    {
        var totalSw = Stopwatch.StartNew();
        var completedLoops = 0;
        var stopReason = PlaybackStopReason.Completed;
        string? errorMessage = null;

        var startNode = graph.Nodes.FirstOrDefault(n => n.Kind == BlueprintNodeKind.Start);
        if (startNode is null || graph.Nodes.Count == 0)
        {
            Complete(PlaybackStopReason.EmptyTimeline, 0, 0.0, null);
            return;
        }

        var timeline = new MacroTimeline();
        timeline.Load(timelineEvents);
        var sections = timeline.GetSections();

        var rng = randomSeed.HasValue ? new Random(randomSeed.Value) : new Random();
        var runtimeContext = new SensorRuntimeContext();
        foreach (var s in sensorMap.Values)
        {
            runtimeContext.PrimeFileTailToCurrentEnd(s);
        }

        var nodeMap = graph.Nodes.ToDictionary(n => n.Id);
        var initialPos = _input.GetCursorPosition();
        var failSafeArmed = !IsInCorner(initialPos);

        try
        {
            while (targetLoops == 0 || completedLoops < targetLoops)
            {
                if (token.IsCancellationRequested)
                {
                    stopReason = PlaybackStopReason.StoppedByUser;
                    break;
                }

                if (CheckFailSafe(ref failSafeArmed))
                {
                    stopReason = PlaybackStopReason.EmergencyFailSafe;
                    break;
                }

                var currentLoopNumber = completedLoops + 1;
                var outcome = await ExecuteSingleGraphPassAsync(
                    startNode,
                    graph,
                    nodeMap,
                    timelineEvents,
                    sections,
                    sensorMap,
                    runtimeContext,
                    rng,
                    currentLoopNumber,
                    targetLoops,
                    totalSw,
                    () => CheckFailSafe(ref failSafeArmed),
                    token).ConfigureAwait(false);

                if (outcome != PlaybackStopReason.Completed)
                {
                    stopReason = outcome;
                    break;
                }

                completedLoops++;

                if (targetLoops == 0 || completedLoops < targetLoops)
                {
                    await Task.Delay(5, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            stopReason = PlaybackStopReason.StoppedByUser;
        }
        catch (Exception ex)
        {
            stopReason = PlaybackStopReason.Error;
            errorMessage = ex.Message;
        }
        finally
        {
            _input.ReleaseAllHeldInputs();
            totalSw.Stop();
            Complete(stopReason, completedLoops, totalSw.Elapsed.TotalSeconds, errorMessage);
        }
    }

    private async Task<PlaybackStopReason> ExecuteSingleGraphPassAsync(
        BlueprintNode startNode,
        BlueprintGraph graph,
        Dictionary<Guid, BlueprintNode> nodeMap,
        List<MacroEvent> timelineEvents,
        IReadOnlyList<TimelineSectionSlice> sections,
        Dictionary<Guid, SensorDefinition> sensorMap,
        SensorRuntimeContext runtimeContext,
        Random rng,
        int currentLoopNumber,
        int targetLoops,
        Stopwatch totalSw,
        Func<bool> isFailSafeTriggered,
        CancellationToken token)
    {
        var resumeStack = new Stack<(BlueprintNode LoopNode, int RemainingIterations)>();
        var activePressCoords = new Dictionary<string, (int BaseX, int BaseY, int ActualX, int ActualY)>(StringComparer.OrdinalIgnoreCase);
        var recentSensorCache = new Dictionary<Guid, (SensorSample Sample, long ElapsedMsAtCapture)>();

        BlueprintNode? current = startNode;
        Guid? incomingEdgeId = null;
        var stepsSinceYield = 0;
        var executedNodeSteps = 0;
        var maxNodeSteps = Math.Max(1, MaxNodeStepsPerPass);
        var maxLoopDepth = Math.Max(1, MaxLoopNestingDepth);

        while (true)
        {
            while (current is not null)
            {
                if (token.IsCancellationRequested) return PlaybackStopReason.StoppedByUser;
                if (isFailSafeTriggered()) return PlaybackStopReason.EmergencyFailSafe;

                executedNodeSteps++;
                if (executedNodeSteps > maxNodeSteps)
                {
                    throw new InvalidOperationException($"Blueprint graph exceeded safety ceiling of {maxNodeSteps:N0} node steps per execution (cyclic graph aborted).");
                }

                ReportProgress(current.Id, incomingEdgeId, -1, currentLoopNumber, targetLoops, totalSw.Elapsed.TotalSeconds);

                string? nextOutPin = null;

                switch (current.Kind)
                {
                    case BlueprintNodeKind.Start:
                        nextOutPin = "exec_out";
                        break;

                    case BlueprintNodeKind.StopMacro:
                        return PlaybackStopReason.Completed;

                    case BlueprintNodeKind.WaitDelay:
                    {
                        var waitRes = await WaitInterruptibleAsync(current.DurationSeconds, token, isFailSafeTriggered).ConfigureAwait(false);
                        if (waitRes != PlaybackStopReason.Completed) return waitRes;
                        stepsSinceYield = 0;
                        nextOutPin = "exec_out";
                        break;
                    }

                    case BlueprintNodeKind.ClickAction:
                    {
                        var waitRes = await WaitInterruptibleAsync(current.DurationSeconds, token, isFailSafeTriggered).ConfigureAwait(false);
                        if (waitRes != PlaybackStopReason.Completed) return waitRes;
                        if (isFailSafeTriggered()) return PlaybackStopReason.EmergencyFailSafe;

                        int clickX = current.TargetX;
                        int clickY = current.TargetY;

                        if (graph.Edges.Any(e => e.TargetNodeId == current.Id && e.TargetPinId == "target_in"))
                        {
                            // Reuse very recent sensor sample (< 400ms, e.g. right after Wait Until Condition succeeded), otherwise sample fresh
                            var stepCache = BuildFreshSnapshotCache(recentSensorCache, totalSw.ElapsedMilliseconds, maxAgeMs: 400);
                            var dynamicPt = await EvaluatePointPinInputAsync(
                                current,
                                "target_in",
                                graph,
                                nodeMap,
                                sensorMap,
                                runtimeContext,
                                stepCache,
                                [],
                                (sNodeId, sSample) =>
                                {
                                    recentSensorCache[sNodeId] = (sSample, totalSw.ElapsedMilliseconds);
                                    ReportProgress(current.Id, incomingEdgeId, -1, currentLoopNumber, targetLoops, totalSw.Elapsed.TotalSeconds, sNodeId, sSample);
                                },
                                token).ConfigureAwait(false);

                            if (dynamicPt.HasValue)
                            {
                                clickX = dynamicPt.Value.X + current.OffsetX;
                                clickY = dynamicPt.Value.Y + current.OffsetY;
                            }
                        }

                        _input.MoveAndClick(clickX, clickY, current.MouseButton);
                        stepsSinceYield = 0;
                        nextOutPin = "exec_out";
                        break;
                    }

                    case BlueprintNodeKind.KeyAction:
                    {
                        var waitRes = await WaitInterruptibleAsync(current.DurationSeconds, token, isFailSafeTriggered).ConfigureAwait(false);
                        if (waitRes != PlaybackStopReason.Completed) return waitRes;
                        if (isFailSafeTriggered()) return PlaybackStopReason.EmergencyFailSafe;
                        _input.KeyDown(current.KeyCode);
                        await Task.Delay(20, token).ConfigureAwait(false);
                        _input.KeyUp(current.KeyCode);
                        stepsSinceYield = 0;
                        nextOutPin = "exec_out";
                        break;
                    }

                    case BlueprintNodeKind.RunSection:
                    {
                        var slice = ResolveSectionSlice(current.SectionName, sections, timelineEvents.Count);
                        for (var idx = slice.Start; idx < slice.End; idx++)
                        {
                            if (token.IsCancellationRequested) return PlaybackStopReason.StoppedByUser;
                            if (isFailSafeTriggered()) return PlaybackStopReason.EmergencyFailSafe;

                            var ev = timelineEvents[idx];
                            ReportProgress(current.Id, incomingEdgeId, idx, currentLoopNumber, targetLoops, totalSw.Elapsed.TotalSeconds);

                            var delay = ev.ComputeActualDelaySeconds(rng);
                            if (delay > 0.0)
                            {
                                var w = await WaitInterruptibleAsync(delay, token, isFailSafeTriggered).ConfigureAwait(false);
                                if (w != PlaybackStopReason.Completed) return w;
                            }

                            if (isFailSafeTriggered()) return PlaybackStopReason.EmergencyFailSafe;
                            ExecuteTimelineEvent(ev, rng, activePressCoords);
                        }
                        stepsSinceYield = 0;
                        nextOutPin = "exec_out";
                        break;
                    }

                    case BlueprintNodeKind.Branch:
                    {
                        var tickCache = new Dictionary<Guid, SensorSample>();
                        var condResult = await EvaluateConditionForFlowNodeAsync(
                            current,
                            graph,
                            nodeMap,
                            sensorMap,
                            runtimeContext,
                            tickCache,
                            (sensorNodeId, sample) =>
                            {
                                recentSensorCache[sensorNodeId] = (sample, totalSw.ElapsedMilliseconds);
                                ReportProgress(current.Id, incomingEdgeId, -1, currentLoopNumber, targetLoops, totalSw.Elapsed.TotalSeconds, sensorNodeId, sample);
                            },
                            token).ConfigureAwait(false);

                        nextOutPin = condResult ? "true_out" : "false_out";
                        break;
                    }

                    case BlueprintNodeKind.WaitUntilSensor:
                    {
                        var matched = false;
                        var timeoutSec = Math.Max(0.05, current.DurationSeconds);
                        var pollSec = Math.Clamp(current.PollIntervalSeconds, 0.02, 10.0);
                        var waitSw = Stopwatch.StartNew();

                        while (true)
                        {
                            if (token.IsCancellationRequested) return PlaybackStopReason.StoppedByUser;
                            if (isFailSafeTriggered()) return PlaybackStopReason.EmergencyFailSafe;

                            var pollCache = new Dictionary<Guid, SensorSample>();
                            var ok = await EvaluateConditionForFlowNodeAsync(
                                current,
                                graph,
                                nodeMap,
                                sensorMap,
                                runtimeContext,
                                pollCache,
                                (sensorNodeId, sample) =>
                                {
                                    recentSensorCache[sensorNodeId] = (sample, totalSw.ElapsedMilliseconds);
                                    ReportProgress(current.Id, incomingEdgeId, -1, currentLoopNumber, targetLoops, totalSw.Elapsed.TotalSeconds, sensorNodeId, sample);
                                },
                                token).ConfigureAwait(false);

                            if (ok)
                            {
                                matched = true;
                                break;
                            }

                            var rem = timeoutSec - waitSw.Elapsed.TotalSeconds;
                            if (rem <= 0.0)
                            {
                                break;
                            }

                            var sleepSec = Math.Min(pollSec, rem);
                            var w = await WaitInterruptibleAsync(sleepSec, token, isFailSafeTriggered).ConfigureAwait(false);
                            if (w != PlaybackStopReason.Completed) return w;
                        }

                        stepsSinceYield = 0;
                        nextOutPin = matched ? "match_out" : "timeout_out";
                        break;
                    }

                    case BlueprintNodeKind.SwitchText:
                    {
                        var tickCache = new Dictionary<Guid, SensorSample>();
                        var visited = new HashSet<Guid>();
                        var textVal = await EvaluateStringPinInputAsync(
                            current,
                            "text_in",
                            graph,
                            nodeMap,
                            sensorMap,
                            runtimeContext,
                            tickCache,
                            visited,
                            (sensorNodeId, sample) => ReportProgress(current.Id, incomingEdgeId, -1, currentLoopNumber, targetLoops, totalSw.Elapsed.TotalSeconds, sensorNodeId, sample),
                            token).ConfigureAwait(false);

                        var matchOp = current.ConditionOperator is SensorComparisonOperator.Equals or SensorComparisonOperator.MatchesRegex or SensorComparisonOperator.StartsWith
                            ? current.ConditionOperator
                            : SensorComparisonOperator.Contains;

                        if (!string.IsNullOrEmpty(current.ExpectedValue) &&
                            CoreSensorEvaluator.ApplyComparison(textVal, matchOp, current.ExpectedValue).IsMatch)
                        {
                            nextOutPin = "case1_out";
                        }
                        else if (!string.IsNullOrEmpty(current.SecondaryValue) &&
                                 CoreSensorEvaluator.ApplyComparison(textVal, matchOp, current.SecondaryValue).IsMatch)
                        {
                            nextOutPin = "case2_out";
                        }
                        else
                        {
                            nextOutPin = "default_out";
                        }
                        break;
                    }

                    case BlueprintNodeKind.LoopCount:
                    {
                        var totalIters = Math.Max(0, current.LoopIterations);
                        if (totalIters > 0)
                        {
                            if (resumeStack.Count >= maxLoopDepth)
                            {
                                throw new InvalidOperationException($"Blueprint LoopCount nesting depth exceeded safety cap of {maxLoopDepth} (cyclic LoopCount graph aborted).");
                            }
                            resumeStack.Push((current, totalIters - 1));
                            nextOutPin = "body_out";
                        }
                        else
                        {
                            nextOutPin = "done_out";
                        }
                        break;
                    }
                }

                stepsSinceYield++;
                if (stepsSinceYield >= 32)
                {
                    stepsSinceYield = 0;
                    await Task.Delay(5, token).ConfigureAwait(false);
                }

                if (nextOutPin is null)
                {
                    current = null;
                    incomingEdgeId = null;
                }
                else
                {
                    var outEdge = graph.Edges.FirstOrDefault(e => e.SourceNodeId == current.Id && e.SourcePinId == nextOutPin);
                    if (outEdge is not null && nodeMap.TryGetValue(outEdge.TargetNodeId, out var nextNode))
                    {
                        incomingEdgeId = outEdge.Id;
                        current = nextNode;
                    }
                    else
                    {
                        current = null;
                        incomingEdgeId = null;
                    }
                }
            }

            if (resumeStack.Count == 0)
            {
                break;
            }

            var (loopNode, remaining) = resumeStack.Pop();
            if (remaining > 0)
            {
                resumeStack.Push((loopNode, remaining - 1));
                var bodyEdge = graph.Edges.FirstOrDefault(e => e.SourceNodeId == loopNode.Id && e.SourcePinId == "body_out");
                if (bodyEdge is not null && nodeMap.TryGetValue(bodyEdge.TargetNodeId, out var bodyStart))
                {
                    incomingEdgeId = bodyEdge.Id;
                    current = bodyStart;
                    continue;
                }
            }
            else
            {
                var doneEdge = graph.Edges.FirstOrDefault(e => e.SourceNodeId == loopNode.Id && e.SourcePinId == "done_out");
                if (doneEdge is not null && nodeMap.TryGetValue(doneEdge.TargetNodeId, out var afterLoop))
                {
                    incomingEdgeId = doneEdge.Id;
                    current = afterLoop;
                    continue;
                }
            }
        }

        return PlaybackStopReason.Completed;
    }

    // =========================================================================
    // Pure Relational Dataflow Evaluation (Sensors -> Conditions -> Logic -> Flow)
    // =========================================================================

    private async Task<bool> EvaluateConditionForFlowNodeAsync(
        BlueprintNode flowNode,
        BlueprintGraph graph,
        Dictionary<Guid, BlueprintNode> nodeMap,
        Dictionary<Guid, SensorDefinition> sensorMap,
        SensorRuntimeContext runtimeContext,
        Dictionary<Guid, SensorSample> tickCache,
        Action<Guid, SensorSample> onSensorSample,
        CancellationToken token)
    {
        var hasIncomingWire = graph.Edges.Any(e => e.TargetNodeId == flowNode.Id && e.TargetPinId == "cond_in");
        if (hasIncomingWire)
        {
            var visited = new HashSet<Guid>();
            return await EvaluateBoolPinInputAsync(
                flowNode,
                "cond_in",
                graph,
                nodeMap,
                sensorMap,
                runtimeContext,
                tickCache,
                visited,
                onSensorSample,
                token).ConfigureAwait(false);
        }

        // Legacy fallback if a SensorId was assigned directly on Branch / WaitUntilSensor without a cond_in wire
        if (flowNode.SensorId.HasValue && sensorMap.TryGetValue(flowNode.SensorId.Value, out var directSensor))
        {
            var sample = await EvaluateOrGetCachedSensorAsync(flowNode.Id, directSensor, runtimeContext, tickCache, onSensorSample, token).ConfigureAwait(false);
            return sample.Succeeded && sample.IsMatch;
        }

        return flowNode.Kind == BlueprintNodeKind.Branch && flowNode.DefaultCondition;
    }

    private async Task<bool> EvaluateBoolPinInputAsync(
        BlueprintNode consumerNode,
        string inputPinId,
        BlueprintGraph graph,
        Dictionary<Guid, BlueprintNode> nodeMap,
        Dictionary<Guid, SensorDefinition> sensorMap,
        SensorRuntimeContext runtimeContext,
        Dictionary<Guid, SensorSample> tickCache,
        HashSet<Guid> visitedGuard,
        Action<Guid, SensorSample> onSensorSample,
        CancellationToken token)
    {
        var edge = graph.Edges.FirstOrDefault(e => e.TargetNodeId == consumerNode.Id && e.TargetPinId == inputPinId);
        if (edge is null || !nodeMap.TryGetValue(edge.SourceNodeId, out var srcNode) || !visitedGuard.Add(srcNode.Id))
        {
            return false;
        }

        try
        {
            switch (srcNode.Kind)
            {
                case BlueprintNodeKind.ReadSensor:
                {
                    if (!srcNode.SensorId.HasValue || !sensorMap.TryGetValue(srcNode.SensorId.Value, out var sensor))
                    {
                        return false;
                    }
                    var sample = await EvaluateOrGetCachedSensorAsync(srcNode.Id, sensor, runtimeContext, tickCache, onSensorSample, token).ConfigureAwait(false);
                    if (!sample.Succeeded) return false;
                    return sensor.Kind is SensorKind.PixelColor or SensorKind.ImageTemplate
                        ? sample.IsMatch
                        : (!string.IsNullOrWhiteSpace(sample.RawText) && sample.IsMatch);
                }

                case BlueprintNodeKind.FindOcrText:
                {
                    var (found, pt, matched) = await EvaluateFindOcrNodeAsync(
                        srcNode, graph, nodeMap, sensorMap, runtimeContext, tickCache, visitedGuard, onSensorSample, token).ConfigureAwait(false);
                    var desc = found && pt.HasValue ? $"{matched} @ {pt.Value}" : "not found";
                    onSensorSample(srcNode.Id, new SensorSample(true, found, desc, null, null, 0, MatchPoint: pt));
                    return found;
                }

                case BlueprintNodeKind.TextCondition:
                {
                    var inputText = await EvaluateStringPinInputAsync(
                        srcNode, "text_in", graph, nodeMap, sensorMap, runtimeContext, tickCache, visitedGuard, onSensorSample, token).ConfigureAwait(false);
                    var eval = CoreSensorEvaluator.ApplyComparison(inputText, srcNode.ConditionOperator, srcNode.ExpectedValue);

                    if (eval.IsMatch && !string.IsNullOrWhiteSpace(srcNode.CaptureVariableName))
                    {
                        var captured = eval.Captures is not null && eval.Captures.TryGetValue("1", out var g1) ? g1 : inputText;
                        runtimeContext.Variables[srcNode.CaptureVariableName.Trim()] = captured;
                    }

                    onSensorSample(srcNode.Id, new SensorSample(true, eval.IsMatch, inputText, eval.NumericValue, eval.Captures, 0));
                    return eval.IsMatch;
                }

                case BlueprintNodeKind.NumberCompare:
                {
                    var inputNum = await EvaluateNumberPinInputAsync(
                        srcNode, "num_in", graph, nodeMap, sensorMap, runtimeContext, tickCache, visitedGuard, onSensorSample, token).ConfigureAwait(false);

                    var ok = false;
                    if (inputNum.HasValue)
                    {
                        var t = srcNode.ThresholdNumber;
                        ok = srcNode.ConditionOperator switch
                        {
                            SensorComparisonOperator.NumberGreaterThan => inputNum.Value > t,
                            SensorComparisonOperator.NumberGreaterOrEqual => inputNum.Value >= t,
                            SensorComparisonOperator.NumberLessThan => inputNum.Value < t,
                            SensorComparisonOperator.NumberLessOrEqual => inputNum.Value <= t,
                            SensorComparisonOperator.NumberEquals or SensorComparisonOperator.Equals => Math.Abs(inputNum.Value - t) < 0.0001,
                            _ => inputNum.Value > t
                        };
                    }

                    var label = inputNum.HasValue ? inputNum.Value.ToString("0.##", CultureInfo.InvariantCulture) : "NaN";
                    onSensorSample(srcNode.Id, new SensorSample(true, ok, label, inputNum, null, 0));
                    return ok;
                }

                case BlueprintNodeKind.LogicGate:
                {
                    var a = await EvaluateBoolPinInputAsync(
                        srcNode, "a_in", graph, nodeMap, sensorMap, runtimeContext, tickCache, visitedGuard, onSensorSample, token).ConfigureAwait(false);

                    bool res;
                    if (srcNode.GateMode == BlueprintLogicGateMode.Not)
                    {
                        res = !a;
                    }
                    else
                    {
                        var b = await EvaluateBoolPinInputAsync(
                            srcNode, "b_in", graph, nodeMap, sensorMap, runtimeContext, tickCache, visitedGuard, onSensorSample, token).ConfigureAwait(false);
                        res = srcNode.GateMode == BlueprintLogicGateMode.Or ? (a || b) : (a && b);
                    }

                    onSensorSample(srcNode.Id, new SensorSample(true, res, res ? "TRUE" : "FALSE", null, null, 0));
                    return res;
                }

                default:
                    return false;
            }
        }
        finally
        {
            visitedGuard.Remove(srcNode.Id);
        }
    }

    private async Task<string> EvaluateStringPinInputAsync(
        BlueprintNode consumerNode,
        string inputPinId,
        BlueprintGraph graph,
        Dictionary<Guid, BlueprintNode> nodeMap,
        Dictionary<Guid, SensorDefinition> sensorMap,
        SensorRuntimeContext runtimeContext,
        Dictionary<Guid, SensorSample> tickCache,
        HashSet<Guid> visitedGuard,
        Action<Guid, SensorSample> onSensorSample,
        CancellationToken token)
    {
        var edge = graph.Edges.FirstOrDefault(e => e.TargetNodeId == consumerNode.Id && e.TargetPinId == inputPinId);
        if (edge is null || !nodeMap.TryGetValue(edge.SourceNodeId, out var srcNode) || !visitedGuard.Add(srcNode.Id))
        {
            return string.Empty;
        }

        try
        {
            switch (srcNode.Kind)
            {
                case BlueprintNodeKind.ReadSensor:
                {
                    if (!srcNode.SensorId.HasValue || !sensorMap.TryGetValue(srcNode.SensorId.Value, out var sensor))
                    {
                        return string.Empty;
                    }
                    var sample = await EvaluateOrGetCachedSensorAsync(srcNode.Id, sensor, runtimeContext, tickCache, onSensorSample, token).ConfigureAwait(false);
                    return sample.Succeeded ? sample.RawText : string.Empty;
                }

                case BlueprintNodeKind.TextCondition:
                {
                    var upstreamText = await EvaluateStringPinInputAsync(
                        srcNode, "text_in", graph, nodeMap, sensorMap, runtimeContext, tickCache, visitedGuard, onSensorSample, token).ConfigureAwait(false);
                    var eval = CoreSensorEvaluator.ApplyComparison(upstreamText, srcNode.ConditionOperator, srcNode.ExpectedValue);
                    if (!eval.IsMatch) return string.Empty;
                    if (eval.Captures is not null && eval.Captures.TryGetValue("1", out var g1)) return g1;
                    return upstreamText;
                }

                case BlueprintNodeKind.FindOcrText:
                {
                    var (_, _, matched) = await EvaluateFindOcrNodeAsync(
                        srcNode, graph, nodeMap, sensorMap, runtimeContext, tickCache, visitedGuard, onSensorSample, token).ConfigureAwait(false);
                    return matched;
                }

                default:
                    return string.Empty;
            }
        }
        finally
        {
            visitedGuard.Remove(srcNode.Id);
        }
    }

    private async Task<double?> EvaluateNumberPinInputAsync(
        BlueprintNode consumerNode,
        string inputPinId,
        BlueprintGraph graph,
        Dictionary<Guid, BlueprintNode> nodeMap,
        Dictionary<Guid, SensorDefinition> sensorMap,
        SensorRuntimeContext runtimeContext,
        Dictionary<Guid, SensorSample> tickCache,
        HashSet<Guid> visitedGuard,
        Action<Guid, SensorSample> onSensorSample,
        CancellationToken token)
    {
        var edge = graph.Edges.FirstOrDefault(e => e.TargetNodeId == consumerNode.Id && e.TargetPinId == inputPinId);
        if (edge is null || !nodeMap.TryGetValue(edge.SourceNodeId, out var srcNode) || !visitedGuard.Add(srcNode.Id))
        {
            return null;
        }

        try
        {
            if (srcNode.Kind == BlueprintNodeKind.ReadSensor &&
                srcNode.SensorId.HasValue &&
                sensorMap.TryGetValue(srcNode.SensorId.Value, out var sensor))
            {
                var sample = await EvaluateOrGetCachedSensorAsync(srcNode.Id, sensor, runtimeContext, tickCache, onSensorSample, token).ConfigureAwait(false);
                if (!sample.Succeeded) return null;
                if (sample.NumericValue.HasValue) return sample.NumericValue;

                var (_, parsed, _) = CoreSensorEvaluator.ApplyComparison(sample.RawText, SensorComparisonOperator.Contains, string.Empty);
                return parsed;
            }

            return null;
        }
        finally
        {
            visitedGuard.Remove(srcNode.Id);
        }
    }

    private async Task<ScreenPoint?> EvaluatePointPinInputAsync(
        BlueprintNode consumerNode,
        string inputPinId,
        BlueprintGraph graph,
        Dictionary<Guid, BlueprintNode> nodeMap,
        Dictionary<Guid, SensorDefinition> sensorMap,
        SensorRuntimeContext runtimeContext,
        Dictionary<Guid, SensorSample> tickCache,
        HashSet<Guid> visitedGuard,
        Action<Guid, SensorSample> onSensorSample,
        CancellationToken token)
    {
        var edge = graph.Edges.FirstOrDefault(e => e.TargetNodeId == consumerNode.Id && e.TargetPinId == inputPinId);
        if (edge is null || !nodeMap.TryGetValue(edge.SourceNodeId, out var srcNode) || !visitedGuard.Add(srcNode.Id))
        {
            return null;
        }

        try
        {
            switch (srcNode.Kind)
            {
                case BlueprintNodeKind.FindOcrText:
                {
                    var (found, pt, matched) = await EvaluateFindOcrNodeAsync(
                        srcNode, graph, nodeMap, sensorMap, runtimeContext, tickCache, visitedGuard, onSensorSample, token).ConfigureAwait(false);
                    var desc = found && pt.HasValue ? $"{matched} @ {pt.Value}" : "not found";
                    onSensorSample(srcNode.Id, new SensorSample(true, found, desc, null, null, 0, MatchPoint: pt));
                    return found ? pt : null;
                }

                case BlueprintNodeKind.ReadSensor:
                {
                    if (!srcNode.SensorId.HasValue || !sensorMap.TryGetValue(srcNode.SensorId.Value, out var sensor))
                    {
                        return null;
                    }

                    var sample = await EvaluateOrGetCachedSensorAsync(srcNode.Id, sensor, runtimeContext, tickCache, onSensorSample, token).ConfigureAwait(false);
                    if (!sample.Succeeded) return null;

                    if (sensor.Kind == SensorKind.ImageTemplate)
                    {
                        return sample.IsMatch ? sample.MatchPoint : null;
                    }

                    return sample.MatchPoint;
                }

                default:
                    return null;
            }
        }
        finally
        {
            visitedGuard.Remove(srcNode.Id);
        }
    }

    private async Task<(bool Found, ScreenPoint? TargetPoint, string MatchedText)> EvaluateFindOcrNodeAsync(
        BlueprintNode findNode,
        BlueprintGraph graph,
        Dictionary<Guid, BlueprintNode> nodeMap,
        Dictionary<Guid, SensorDefinition> sensorMap,
        SensorRuntimeContext runtimeContext,
        Dictionary<Guid, SensorSample> tickCache,
        HashSet<Guid> visitedGuard,
        Action<Guid, SensorSample> onSensorSample,
        CancellationToken token)
    {
        var edge = graph.Edges.FirstOrDefault(e => e.TargetNodeId == findNode.Id && e.TargetPinId == "text_in");
        SensorDefinition? ocrSensor = null;
        Guid? sourceNodeId = null;

        if (edge is not null &&
            nodeMap.TryGetValue(edge.SourceNodeId, out var upstream) &&
            upstream.Kind == BlueprintNodeKind.ReadSensor &&
            upstream.SensorId.HasValue &&
            sensorMap.TryGetValue(upstream.SensorId.Value, out var wiredSensor))
        {
            ocrSensor = wiredSensor;
            sourceNodeId = upstream.Id;
        }
        else if (findNode.SensorId.HasValue && sensorMap.TryGetValue(findNode.SensorId.Value, out var directSensor))
        {
            ocrSensor = directSensor;
            sourceNodeId = findNode.Id;
        }

        if (ocrSensor is null || !sourceNodeId.HasValue)
        {
            return (false, null, string.Empty);
        }

        var sample = await EvaluateOrGetCachedSensorAsync(sourceNodeId.Value, ocrSensor, runtimeContext, tickCache, onSensorSample, token).ConfigureAwait(false);
        if (!sample.Succeeded)
        {
            return (false, null, string.Empty);
        }

        var loc = CoreSensorEvaluator.LocateOcrTextOnScreen(
            sample.Words,
            findNode.ExpectedValue,
            findNode.ConditionOperator,
            findNode.OffsetX,
            findNode.OffsetY);

        if (loc.Found && !string.IsNullOrWhiteSpace(findNode.CaptureVariableName))
        {
            runtimeContext.Variables[findNode.CaptureVariableName.Trim()] = loc.MatchedText;
        }

        return loc;
    }

    private static Dictionary<Guid, SensorSample> BuildFreshSnapshotCache(
        Dictionary<Guid, (SensorSample Sample, long ElapsedMsAtCapture)> recentCache,
        long nowMs,
        long maxAgeMs)
    {
        var fresh = new Dictionary<Guid, SensorSample>();
        foreach (var (nodeId, entry) in recentCache)
        {
            if (nowMs - entry.ElapsedMsAtCapture <= maxAgeMs)
            {
                fresh[nodeId] = entry.Sample;
            }
        }
        return fresh;
    }

    private async Task<SensorSample> EvaluateOrGetCachedSensorAsync(
        Guid sensorNodeId,
        SensorDefinition sensor,
        SensorRuntimeContext runtimeContext,
        Dictionary<Guid, SensorSample> tickCache,
        Action<Guid, SensorSample> onSensorSample,
        CancellationToken token)
    {
        if (tickCache.TryGetValue(sensorNodeId, out var cached))
        {
            return cached;
        }

        var sample = await _sensors.EvaluateAsync(sensor, runtimeContext, token).ConfigureAwait(false);
        tickCache[sensorNodeId] = sample;
        onSensorSample(sensorNodeId, sample);
        return sample;
    }

    private static (int Start, int End) ResolveSectionSlice(
        string? requestedName,
        IReadOnlyList<TimelineSectionSlice> sections,
        int totalEventCount)
    {
        if (totalEventCount == 0)
        {
            return (0, 0);
        }

        if (!string.IsNullOrWhiteSpace(requestedName) &&
            !string.Equals(requestedName, "*All*", StringComparison.OrdinalIgnoreCase))
        {
            var match = sections.FirstOrDefault(s => string.Equals(s.Name, requestedName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return (Math.Clamp(match.StartEngineIndex, 0, totalEventCount), Math.Clamp(match.ExclusiveEndEngineIndex, 0, totalEventCount));
            }
        }

        return (0, totalEventCount);
    }

    private void ExecuteTimelineEvent(
        MacroEvent ev,
        Random rng,
        Dictionary<string, (int BaseX, int BaseY, int ActualX, int ActualY)> activePressCoords)
    {
        switch (ev)
        {
            case MousePressEvent mp:
            {
                var (tx, ty) = mp.ComputeJitteredPoint(rng);
                activePressCoords[mp.Button] = (mp.X, mp.Y, tx, ty);
                _input.MoveAndMouseDown(tx, ty, mp.Button);
                break;
            }
            case MouseReleaseEvent mr:
            {
                int tx;
                int ty;
                if (mr.VariancePixels == 0 &&
                    activePressCoords.TryGetValue(mr.Button, out var pressInfo) &&
                    pressInfo.BaseX == mr.X &&
                    pressInfo.BaseY == mr.Y)
                {
                    tx = pressInfo.ActualX;
                    ty = pressInfo.ActualY;
                }
                else
                {
                    (tx, ty) = mr.ComputeJitteredPoint(rng);
                }
                activePressCoords.Remove(mr.Button);
                _input.MoveAndMouseUp(tx, ty, mr.Button);
                break;
            }
            case ClickEvent click:
            {
                var (tx, ty) = click.ComputeJitteredPoint(rng);
                _input.MoveAndClick(tx, ty, click.Button);
                break;
            }
            case KeyMacroEvent key:
                if (key.Action == "release") _input.KeyUp(key.KeyCode);
                else _input.KeyDown(key.KeyCode);
                break;
        }
    }

    private static async Task<PlaybackStopReason> WaitInterruptibleAsync(
        double seconds,
        CancellationToken token,
        Func<bool> isFailSafeTriggered)
    {
        if (seconds <= 0.0)
        {
            return PlaybackStopReason.Completed;
        }

        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (token.IsCancellationRequested) return PlaybackStopReason.StoppedByUser;
            if (isFailSafeTriggered()) return PlaybackStopReason.EmergencyFailSafe;

            var rem = seconds - sw.Elapsed.TotalSeconds;
            if (rem <= 0.0) return PlaybackStopReason.Completed;

            if (rem > 0.020)
            {
                try
                {
                    var ms = (int)Math.Min(20.0, (rem - 0.004) * 1000.0);
                    if (ms > 0) await Task.Delay(ms, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return PlaybackStopReason.StoppedByUser;
                }
            }
            else if (rem > 0.002)
            {
                Thread.Sleep(1);
            }
            else
            {
                Thread.SpinWait(64);
            }
        }
    }

    private bool CheckFailSafe(ref bool armed)
    {
        if (!EnableCornerFailSafe) return false;
        var pos = _input.GetCursorPosition();
        var inCorner = IsInCorner(pos);
        if (!armed)
        {
            if (!inCorner) armed = true;
            return false;
        }
        return inCorner;
    }

    private static bool IsInCorner((int X, int Y) pos) =>
        pos.X <= MacroPlayer.FailSafeCornerThresholdPixels &&
        pos.Y <= MacroPlayer.FailSafeCornerThresholdPixels;

    private void ReportProgress(
        Guid? activeNodeId,
        Guid? activeEdgeId,
        int activeEventIndex,
        int currentLoop,
        int targetLoops,
        double elapsedSeconds,
        Guid? sensorNodeId = null,
        SensorSample? sample = null)
    {
        ProgressChanged?.Invoke(new BlueprintPlaybackProgress(
            IsPlaying: true,
            ActiveNodeId: activeNodeId,
            ActiveEdgeId: activeEdgeId,
            ActiveTimelineEventIndex: activeEventIndex,
            CurrentLoop: currentLoop,
            TargetLoops: targetLoops,
            ElapsedSeconds: elapsedSeconds,
            LastEvaluatedSensorNodeId: sensorNodeId,
            LastSensorSample: sample));
    }

    private void Complete(PlaybackStopReason reason, int completedLoops, double elapsedSeconds, string? errorMessage)
    {
        lock (_sync)
        {
            IsPlaying = false;
            _cts?.Dispose();
            _cts = null;
            _runTask = null;
        }

        ProgressChanged?.Invoke(new BlueprintPlaybackProgress(
            IsPlaying: false,
            ActiveNodeId: null,
            ActiveEdgeId: null,
            ActiveTimelineEventIndex: -1,
            CurrentLoop: completedLoops,
            TargetLoops: 0,
            ElapsedSeconds: elapsedSeconds));

        PlaybackFinished?.Invoke(new PlaybackFinishedResult(reason, completedLoops, elapsedSeconds, errorMessage));
    }
}
