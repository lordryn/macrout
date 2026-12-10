using Macrout.Core.Models;

namespace Macrout.Core.Timeline;

public enum InsertPosition
{
    Above,
    Below
}

public sealed record VisibleEventEntry(int EngineIndex, int LineNumber, MacroEvent Event);

public sealed record TimelineSectionSlice(
    string Name,
    int StartEngineIndex,
    int ExclusiveEndEngineIndex,
    double DurationSeconds);

/// <summary>
/// Pure domain model managing the NLE event timeline, smart pairing, clipboard operations, and safe reordering.
/// </summary>
public sealed class MacroTimeline
{
    private readonly List<MacroEvent> _events = [];

    public IReadOnlyList<MacroEvent> Events => _events;

    public int Count => _events.Count;

    public void Load(IEnumerable<MacroEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        _events.Clear();
        _events.AddRange(events);
    }

    public void Clear() => _events.Clear();

    public void Add(MacroEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        _events.Add(ev);
    }

    public void AddRange(IEnumerable<MacroEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        _events.AddRange(events);
    }

    public int IndexOfId(Guid id) => _events.FindIndex(e => e.Id == id);

    public int InsertAt(int engineIndex, MacroEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        var clamped = Math.Clamp(engineIndex, 0, _events.Count);
        _events.Insert(clamped, ev);
        return clamped;
    }

    public double CalculateLoopDurationSeconds()
    {
        var total = 0.0;
        foreach (var ev in _events)
        {
            total += Math.Max(0.0, ev.DelaySeconds);
        }
        return total;
    }

    public IReadOnlyList<VisibleEventEntry> GetVisibleEntries(bool showReleases)
    {
        var list = new List<VisibleEventEntry>(_events.Count);
        for (var i = 0; i < _events.Count; i++)
        {
            var ev = _events[i];
            if (!showReleases && ev.IsReleaseEvent)
            {
                continue;
            }

            list.Add(new VisibleEventEntry(EngineIndex: i, LineNumber: i + 1, Event: ev));
        }

        return list;
    }

    /// <summary>
    /// Maps an active engine index to the visible row index when release events may be hidden.
    /// If the active event is a hidden release event, highlights its preceding visible event (typically its paired press).
    /// </summary>
    public int ResolveVisibleRowForEngineIndex(int engineIndex, bool showReleases)
    {
        if (engineIndex < 0 || engineIndex >= _events.Count)
        {
            return -1;
        }

        if (showReleases)
        {
            return engineIndex;
        }

        var visibleRow = -1;
        for (var i = 0; i <= engineIndex; i++)
        {
            if (!_events[i].IsReleaseEvent)
            {
                visibleRow++;
            }
        }

        return visibleRow;
    }

    public int FindPartnerReleaseIndex(int pressIndex)
    {
        if (pressIndex < 0 || pressIndex >= _events.Count)
        {
            return -1;
        }

        switch (_events[pressIndex])
        {
            case MousePressEvent mousePress:
            {
                var depth = 0;
                for (var i = pressIndex + 1; i < _events.Count; i++)
                {
                    if (_events[i] is MousePressEvent nested &&
                        string.Equals(nested.Button, mousePress.Button, StringComparison.OrdinalIgnoreCase))
                    {
                        depth++;
                    }
                    else if (_events[i] is MouseReleaseEvent release &&
                             string.Equals(release.Button, mousePress.Button, StringComparison.OrdinalIgnoreCase))
                    {
                        if (depth == 0) return i;
                        depth--;
                    }
                }
                break;
            }

            case KeyMacroEvent { Action: "press" } keyPress:
            {
                var depth = 0;
                for (var i = pressIndex + 1; i < _events.Count; i++)
                {
                    if (_events[i] is KeyMacroEvent nextKey &&
                        string.Equals(nextKey.KeyCode, keyPress.KeyCode, StringComparison.OrdinalIgnoreCase))
                    {
                        if (nextKey.Action == "press")
                        {
                            depth++;
                        }
                        else if (nextKey.Action == "release")
                        {
                            if (depth == 0) return i;
                            depth--;
                        }
                    }
                }
                break;
            }
        }

        return -1;
    }

    public bool UpdateMouseCoordinates(int engineIndex, int? newX, int? newY, bool syncCoordinates)
    {
        if (engineIndex < 0 || engineIndex >= _events.Count)
        {
            return false;
        }

        if (_events[engineIndex] is not MouseMacroEvent mouseEvent)
        {
            return false;
        }

        if (newX.HasValue) mouseEvent.X = newX.Value;
        if (newY.HasValue) mouseEvent.Y = newY.Value;

        if (syncCoordinates && mouseEvent is MousePressEvent)
        {
            var partnerIdx = FindPartnerReleaseIndex(engineIndex);
            if (partnerIdx >= 0 && _events[partnerIdx] is MouseReleaseEvent partnerRelease)
            {
                partnerRelease.X = mouseEvent.X;
                partnerRelease.Y = mouseEvent.Y;
            }
        }

        return true;
    }

    public int DeleteByEngineIndices(IEnumerable<int> selectedIndices, bool smartDelete)
    {
        var toRemove = ExpandPairedSelection(selectedIndices, includePartners: smartDelete);
        if (toRemove.Count == 0)
        {
            return 0;
        }

        foreach (var idx in toRemove.OrderByDescending(i => i))
        {
            _events.RemoveAt(idx);
        }

        return toRemove.Count;
    }

    public List<MacroEvent> CopyByEngineIndices(IEnumerable<int> selectedIndices, bool includeHiddenPartners = false)
    {
        var indices = ExpandPairedSelection(selectedIndices, includePartners: includeHiddenPartners);
        return indices.OrderBy(i => i).Select(i => _events[i].Clone()).ToList();
    }

    public List<MacroEvent> CutByEngineIndices(IEnumerable<int> selectedIndices, bool smartCut)
    {
        var indices = ExpandPairedSelection(selectedIndices, includePartners: smartCut);
        var copied = indices.OrderBy(i => i).Select(i => _events[i].Clone()).ToList();

        foreach (var idx in indices.OrderByDescending(i => i))
        {
            _events.RemoveAt(idx);
        }

        return copied;
    }

    public IReadOnlyList<Guid> PasteAfterOrAtEnd(int anchorEngineIndex, IReadOnlyList<MacroEvent> clipboardEvents)
    {
        if (clipboardEvents.Count == 0)
        {
            return [];
        }

        var insertIndex = anchorEngineIndex >= 0 && anchorEngineIndex < _events.Count
            ? anchorEngineIndex + 1
            : _events.Count;

        var clones = clipboardEvents.Select(e => e.Clone()).ToList();
        _events.InsertRange(insertIndex, clones);
        return clones.Select(c => c.Id).ToList();
    }

    public IReadOnlyList<Guid> DuplicateByEngineIndices(IEnumerable<int> selectedIndices, bool includeHiddenPartners = false)
    {
        var indices = ExpandPairedSelection(selectedIndices, includePartners: includeHiddenPartners)
            .OrderBy(i => i)
            .ToList();

        if (indices.Count == 0)
        {
            return [];
        }

        var clones = indices.Select(i => _events[i].Clone()).ToList();
        var insertIndex = Math.Min(_events.Count, indices[^1] + 1);
        _events.InsertRange(insertIndex, clones);
        return clones.Select(c => c.Id).ToList();
    }

    /// <summary>
    /// Safely moves one or more events above or below a target event.
    /// If <paramref name="includePartners"/> is true (e.g. when releases are hidden), paired releases move along with presses.
    /// </summary>
    public IReadOnlyList<Guid> MoveByEngineIndices(
        IEnumerable<int> sourceIndices,
        int targetEngineIndex,
        InsertPosition position,
        bool includePartners = false)
    {
        if (_events.Count == 0)
        {
            return [];
        }

        var clampedTarget = Math.Clamp(targetEngineIndex, 0, _events.Count - 1);
        var targetId = _events[clampedTarget].Id;

        var expandedSourceIndices = ExpandPairedSelection(sourceIndices, includePartners)
            .OrderBy(i => i)
            .ToList();

        if (expandedSourceIndices.Count == 0)
        {
            return [];
        }

        // If the target itself is inside the moving selection and there are no non-selected items to move around, no-op.
        var movingSet = expandedSourceIndices.Select(i => _events[i].Id).ToHashSet();
        var movedItems = expandedSourceIndices.Select(i => _events[i]).ToList();

        if (movingSet.Contains(targetId))
        {
            return movedItems.Select(m => m.Id).ToList();
        }

        // When inserting BELOW a press event while releases are hidden, place after its hidden partner release so we don't split the target pair!
        if (position == InsertPosition.Below && includePartners)
        {
            var targetPartner = FindPartnerReleaseIndex(clampedTarget);
            if (targetPartner >= 0 && !movingSet.Contains(_events[targetPartner].Id))
            {
                targetId = _events[targetPartner].Id;
            }
        }

        _events.RemoveAll(e => movingSet.Contains(e.Id));

        var newTargetIdx = _events.FindIndex(e => e.Id == targetId);
        int insertIndex;
        if (newTargetIdx < 0)
        {
            insertIndex = position == InsertPosition.Above ? 0 : _events.Count;
        }
        else
        {
            insertIndex = position == InsertPosition.Above ? newTargetIdx : newTargetIdx + 1;
        }

        insertIndex = Math.Clamp(insertIndex, 0, _events.Count);
        _events.InsertRange(insertIndex, movedItems);
        return movedItems.Select(m => m.Id).ToList();
    }

    /// <summary>
    /// Scales delays by <paramref name="multiplier"/> on selected events (or all events if selection is empty).
    /// Returns the number of modified events.
    /// </summary>
    public int ScaleDelays(
        IEnumerable<int>? targetIndices,
        double multiplier,
        bool includePartners = false,
        double minSeconds = 0.0)
    {
        if (_events.Count == 0 || multiplier <= 0.0 || double.IsNaN(multiplier) || double.IsInfinity(multiplier))
        {
            return 0;
        }

        var indices = ResolveTargetIndicesOrAll(targetIndices, includePartners);
        var modified = 0;

        foreach (var idx in indices)
        {
            var ev = _events[idx];
            if (ev is FlagEvent)
            {
                continue;
            }

            var scaled = Math.Round(Math.Max(minSeconds, ev.DelaySeconds * multiplier), 4);
            if (Math.Abs(scaled - ev.DelaySeconds) > 0.00001)
            {
                ev.DelaySeconds = scaled;
                modified++;
            }
        }

        return modified;
    }

    /// <summary>
    /// Caps delays above <paramref name="maxSeconds"/> down to <paramref name="maxSeconds"/>.
    /// Ideal for trimming long recording pauses without disturbing fast click holds.
    /// </summary>
    public int ClampMaxDelays(
        IEnumerable<int>? targetIndices,
        double maxSeconds,
        bool includePartners = false)
    {
        if (_events.Count == 0 || maxSeconds < 0.0 || double.IsNaN(maxSeconds))
        {
            return 0;
        }

        var indices = ResolveTargetIndicesOrAll(targetIndices, includePartners);
        var modified = 0;

        foreach (var idx in indices)
        {
            var ev = _events[idx];
            if (ev is FlagEvent)
            {
                continue;
            }

            if (ev.DelaySeconds > maxSeconds)
            {
                ev.DelaySeconds = Math.Round(maxSeconds, 4);
                modified++;
            }
        }

        return modified;
    }

    /// <summary>
    /// Applies batch positional jitter (px) and/or timing jitter (s) to selected events (or all events if selection is empty).
    /// </summary>
    public int ApplyBatchJitter(
        IEnumerable<int>? targetIndices,
        int? posJitterPixels,
        double? timeJitterSeconds,
        bool includePartners = false)
    {
        if (_events.Count == 0 || (posJitterPixels is null && timeJitterSeconds is null))
        {
            return 0;
        }

        var indices = ResolveTargetIndicesOrAll(targetIndices, includePartners);
        var modified = 0;

        foreach (var idx in indices)
        {
            var ev = _events[idx];
            if (ev is FlagEvent)
            {
                continue;
            }

            var changed = false;

            // Keep stationary release variance at 0 when Sync/Paired jitter is desired unless explicitly selecting a release
            if (posJitterPixels.HasValue && ev is MouseMacroEvent mouse && ev is not MouseReleaseEvent)
            {
                var clampedPx = Math.Max(0, posJitterPixels.Value);
                if (mouse.VariancePixels != clampedPx)
                {
                    mouse.VariancePixels = clampedPx;
                    changed = true;
                }
            }

            if (timeJitterSeconds.HasValue)
            {
                var clampedTime = Math.Round(Math.Max(0.0, timeJitterSeconds.Value), 4);
                if (Math.Abs(ev.DelayVarianceSeconds - clampedTime) > 0.00001)
                {
                    ev.DelayVarianceSeconds = clampedTime;
                    changed = true;
                }
            }

            if (changed)
            {
                modified++;
            }
        }

        return modified;
    }

    /// <summary>
    /// Partitions the timeline into Flag-delimited named sections (plus an initial section if events precede the first Flag).
    /// Allows Blueprint nodes to invoke named timeline sections directly as reusable action clips.
    /// </summary>
    public IReadOnlyList<TimelineSectionSlice> GetSections()
    {
        var sections = new List<TimelineSectionSlice>();
        if (_events.Count == 0)
        {
            return sections;
        }

        string currentName = "Main Sequence";
        int sectionStart = 0;
        bool hasExecutableInCurrent = false;
        double duration = 0.0;

        for (var i = 0; i < _events.Count; i++)
        {
            if (_events[i] is FlagEvent flag)
            {
                if (hasExecutableInCurrent || i > sectionStart)
                {
                    if (i > sectionStart)
                    {
                        sections.Add(new TimelineSectionSlice(currentName, sectionStart, i, duration));
                    }
                }

                currentName = CleanSectionTitle(flag.Text, sections.Count + 1);
                sectionStart = i + 1;
                hasExecutableInCurrent = false;
                duration = 0.0;
            }
            else
            {
                hasExecutableInCurrent = true;
                duration += Math.Max(0.0, _events[i].DelaySeconds);
            }
        }

        if (sectionStart <= _events.Count && (_events.Count > sectionStart || sections.Count == 0))
        {
            sections.Add(new TimelineSectionSlice(currentName, sectionStart, _events.Count, duration));
        }

        return sections;
    }

    private static string CleanSectionTitle(string raw, int fallbackNumber)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return $"Section {fallbackNumber}";
        }

        var trimmed = raw.Trim().Trim('-', '=', ' ', '\t');
        return string.IsNullOrWhiteSpace(trimmed) ? $"Section {fallbackNumber}" : trimmed;
    }

    private List<int> ResolveTargetIndicesOrAll(IEnumerable<int>? targetIndices, bool includePartners)
    {
        if (targetIndices is not null)
        {
            var expanded = ExpandPairedSelection(targetIndices, includePartners);
            if (expanded.Count > 0)
            {
                return expanded.OrderBy(i => i).ToList();
            }
        }

        return Enumerable.Range(0, _events.Count).ToList();
    }

    private HashSet<int> ExpandPairedSelection(IEnumerable<int> indices, bool includePartners)
    {
        var set = new HashSet<int>();
        foreach (var idx in indices)
        {
            if (idx < 0 || idx >= _events.Count)
            {
                continue;
            }

            set.Add(idx);
            if (includePartners)
            {
                var partner = FindPartnerReleaseIndex(idx);
                if (partner >= 0)
                {
                    set.Add(partner);
                }
            }
        }

        return set;
    }
}
