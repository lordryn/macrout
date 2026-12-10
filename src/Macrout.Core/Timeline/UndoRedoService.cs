using Macrout.Core.Blueprints;
using Macrout.Core.Models;
using Macrout.Core.Sensors;

namespace Macrout.Core.Timeline;

public sealed record TimelineSnapshot(
    IReadOnlyList<MacroEvent> Events,
    int StartEngineIndex,
    string Description,
    BlueprintGraph? Graph = null,
    IReadOnlyList<SensorDefinition>? Sensors = null);

/// <summary>
/// Bounded snapshot history providing multi-step Undo and Redo across timeline and Blueprint graph edits.
/// </summary>
public sealed class UndoRedoService
{
    private readonly LinkedList<TimelineSnapshot> _undoStack = new();
    private readonly Stack<TimelineSnapshot> _redoStack = new();

    public UndoRedoService(int maxDepth = 60)
    {
        MaxDepth = Math.Max(1, maxDepth);
    }

    public int MaxDepth { get; }

    public bool CanUndo => _undoStack.Count > 0;

    public bool CanRedo => _redoStack.Count > 0;

    public string? NextUndoDescription => _undoStack.Last?.Value.Description;

    public string? NextRedoDescription => _redoStack.Count > 0 ? _redoStack.Peek().Description : null;

    public event Action? StateChanged;

    public void Clear()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        StateChanged?.Invoke();
    }

    public void RecordBeforeMutation(
        IEnumerable<MacroEvent> currentEvents,
        int currentStartIndex,
        string description,
        BlueprintGraph? currentGraph = null,
        IEnumerable<SensorDefinition>? currentSensors = null)
    {
        ArgumentNullException.ThrowIfNull(currentEvents);

        var snapshot = CreateSnapshot(currentEvents, currentStartIndex, description, currentGraph, currentSensors);
        _undoStack.AddLast(snapshot);

        while (_undoStack.Count > MaxDepth)
        {
            _undoStack.RemoveFirst();
        }

        _redoStack.Clear();
        StateChanged?.Invoke();
    }

    public bool TryUndo(
        IEnumerable<MacroEvent> currentEvents,
        int currentStartIndex,
        out TimelineSnapshot? restored,
        BlueprintGraph? currentGraph = null,
        IEnumerable<SensorDefinition>? currentSensors = null)
    {
        if (_undoStack.Last is null)
        {
            restored = null;
            return false;
        }

        var target = _undoStack.Last.Value;
        _undoStack.RemoveLast();

        _redoStack.Push(CreateSnapshot(currentEvents, currentStartIndex, target.Description, currentGraph, currentSensors));
        restored = CloneSnapshot(target);

        StateChanged?.Invoke();
        return true;
    }

    public bool TryRedo(
        IEnumerable<MacroEvent> currentEvents,
        int currentStartIndex,
        out TimelineSnapshot? restored,
        BlueprintGraph? currentGraph = null,
        IEnumerable<SensorDefinition>? currentSensors = null)
    {
        if (_redoStack.Count == 0)
        {
            restored = null;
            return false;
        }

        var target = _redoStack.Pop();

        _undoStack.AddLast(CreateSnapshot(currentEvents, currentStartIndex, target.Description, currentGraph, currentSensors));
        while (_undoStack.Count > MaxDepth)
        {
            _undoStack.RemoveFirst();
        }

        restored = CloneSnapshot(target);

        StateChanged?.Invoke();
        return true;
    }

    private static TimelineSnapshot CreateSnapshot(
        IEnumerable<MacroEvent> events,
        int startIndex,
        string description,
        BlueprintGraph? graph,
        IEnumerable<SensorDefinition>? sensors)
    {
        return new TimelineSnapshot(
            events.Select(ClonePreservingId).ToList(),
            Math.Max(0, startIndex),
            string.IsNullOrWhiteSpace(description) ? "Edit" : description,
            graph?.Clone(),
            sensors?.Select(s => s.Clone()).ToList());
    }

    private static TimelineSnapshot CloneSnapshot(TimelineSnapshot src) =>
        new(
            src.Events.Select(ClonePreservingId).ToList(),
            src.StartEngineIndex,
            src.Description,
            src.Graph?.Clone(),
            src.Sensors?.Select(s => s.Clone()).ToList());

    private static MacroEvent ClonePreservingId(MacroEvent source)
    {
        return source switch
        {
            MousePressEvent mp => new MousePressEvent(mp.X, mp.Y, mp.Button, mp.DelaySeconds, mp.VariancePixels, mp.DelayVarianceSeconds) { Id = mp.Id },
            MouseReleaseEvent mr => new MouseReleaseEvent(mr.X, mr.Y, mr.Button, mr.DelaySeconds, mr.VariancePixels, mr.DelayVarianceSeconds) { Id = mr.Id },
            ClickEvent click => new ClickEvent(click.X, click.Y, click.Button, click.DelaySeconds, click.VariancePixels, click.DelayVarianceSeconds) { Id = click.Id },
            KeyMacroEvent key => new KeyMacroEvent(key.KeyCode, key.Action, key.DelaySeconds, key.DelayVarianceSeconds) { Id = key.Id },
            WaitEvent wait => new WaitEvent(wait.DurationSeconds, wait.DelayVarianceSeconds) { Id = wait.Id },
            FlagEvent flag => new FlagEvent(flag.Text) { Id = flag.Id },
            _ => source.Clone()
        };
    }
}
