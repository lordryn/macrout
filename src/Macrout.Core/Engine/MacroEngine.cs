using System.Diagnostics;
using Macrout.Core.Input;
using Macrout.Core.Interop;
using Macrout.Core.Models;

namespace Macrout.Core.Engine;

public enum PlaybackStopReason
{
    Completed,
    StoppedByUser,
    EmergencyFailSafe,
    EmptyTimeline,
    Error
}

public sealed record PlaybackProgress(
    bool IsPlaying,
    int ActiveEventIndex,
    int CurrentLoop,
    int TargetLoops,
    double TotalElapsedSeconds,
    double? EstimatedRemainingSeconds);

public sealed record PlaybackFinishedResult(
    PlaybackStopReason Reason,
    int CompletedLoops,
    double TotalElapsedSeconds,
    string? ErrorMessage = null);

/// <summary>
/// Captures mouse and keyboard input events with high-precision Stopwatch intervals,
/// filtering hotkey modifier pollution, OS key-repeat spam, and clicks inside Macrout itself.
/// </summary>
public sealed class MacroRecorder
{
    private readonly object _lock = new();
    private readonly List<MacroEvent> _buffer = [];
    private readonly Stopwatch _stopwatch = new();

    public bool IsRecording { get; private set; }

    public bool CaptureKeys { get; private set; } = true;

    public bool IgnoreOwnWindowClicks { get; set; } = true;

    public HotkeyBinding ActiveRecordHotkey { get; set; } = HotkeyBinding.DefaultRecord;

    public int BufferedCount
    {
        get
        {
            lock (_lock)
            {
                return _buffer.Count;
            }
        }
    }

    public void Start(bool captureKeys = true)
    {
        lock (_lock)
        {
            _buffer.Clear();
            CaptureKeys = captureKeys;
            _stopwatch.Restart();
            IsRecording = true;
        }
    }

    public List<MacroEvent> Stop()
    {
        lock (_lock)
        {
            if (!IsRecording)
            {
                return [];
            }

            IsRecording = false;
            _stopwatch.Stop();

            // Trim any trailing orphaned modifier presses belonging to the stop-record hotkey chord
            // (e.g., Ctrl down + Alt down right before R triggered the stop hotkey).
            while (_buffer.Count > 0 &&
                   _buffer[^1] is KeyMacroEvent { Action: "press" } trailingKey &&
                   KeyMapper.TryGetVirtualKey(trailingKey.KeyCode, out var vk) &&
                   ActiveRecordHotkey.UsesVirtualKey(vk))
            {
                _buffer.RemoveAt(_buffer.Count - 1);
            }

            var result = new List<MacroEvent>(_buffer);
            _buffer.Clear();
            return result;
        }
    }

    public void HandleMouseHook(MouseHookEventArgs e)
    {
        lock (_lock)
        {
            if (!IsRecording)
            {
                return;
            }

            if (IgnoreOwnWindowClicks && e.BelongsToCurrentProcess)
            {
                return;
            }

            var delay = NextDelaySeconds();
            MacroEvent ev = e.IsPressed
                ? new MousePressEvent(e.X, e.Y, e.Button, delay)
                : new MouseReleaseEvent(e.X, e.Y, e.Button, delay);

            _buffer.Add(ev);
        }
    }

    public void HandleKeyHook(KeyHookEventArgs e)
    {
        lock (_lock)
        {
            if (!IsRecording || !CaptureKeys)
            {
                return;
            }

            // Ignore OS auto-repeat presses so holding a key records a clean atomic Press -> Release pair.
            if (e.IsPressed && e.IsRepeat)
            {
                return;
            }

            var delay = NextDelaySeconds();
            _buffer.Add(new KeyMacroEvent(e.KeyCode, e.IsPressed ? "press" : "release", delay));
        }
    }

    private double NextDelaySeconds()
    {
        var elapsed = _stopwatch.Elapsed.TotalSeconds;
        _stopwatch.Restart();
        return Math.Max(0.0, Math.Round(elapsed, 4));
    }
}

/// <summary>
/// High-precision, cancellable macro playback engine with top-left corner emergency fail-safe,
/// start-from-row support, paired press/release jitter consistency, and stuck-input cleanup.
/// </summary>
public sealed class MacroPlayer
{
    public const int FailSafeCornerThresholdPixels = 5;

    private readonly IInputSimulator _input;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _playbackTask;

    public MacroPlayer(IInputSimulator input)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
    }

    public bool IsPlaying { get; private set; }

    public bool EnableCornerFailSafe { get; set; } = true;

    public event Action<PlaybackProgress>? ProgressChanged;

    public event Action<PlaybackFinishedResult>? PlaybackFinished;

    public Task StartAsync(
        IReadOnlyList<MacroEvent> eventsSnapshot,
        int loops = 1,
        int startFromIndex = 0,
        int? randomSeed = null)
    {
        ArgumentNullException.ThrowIfNull(eventsSnapshot);

        lock (_sync)
        {
            if (IsPlaying)
            {
                return _playbackTask ?? Task.CompletedTask;
            }

            // Clone snapshot so timeline edits (if any) cannot mutate active playback state
            var snapshot = eventsSnapshot.Select(e => e.Clone()).ToList();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            IsPlaying = true;

            _playbackTask = Task.Run(() => RunPlaybackLoopAsync(snapshot, loops, startFromIndex, randomSeed, token));
            return _playbackTask;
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

    private async Task RunPlaybackLoopAsync(
        List<MacroEvent> events,
        int targetLoops,
        int startFromIndex,
        int? randomSeed,
        CancellationToken token)
    {
        var totalStopwatch = Stopwatch.StartNew();
        var completedLoops = 0;
        var stopReason = PlaybackStopReason.Completed;
        string? errorMessage = null;

        if (events.Count == 0)
        {
            CompletePlayback(PlaybackStopReason.EmptyTimeline, 0, 0.0, null);
            return;
        }

        var rng = randomSeed.HasValue ? new Random(randomSeed.Value) : new Random();
        var singleLoopEstimatedSeconds = events.Sum(e => Math.Max(0.0, e.DelaySeconds));
        var clampedStart = Math.Clamp(startFromIndex, 0, events.Count - 1);

        // Remember jittered target coordinates from MousePress so stationary MouseRelease lands at the same pixel
        var activePressCoords = new Dictionary<string, (int BaseX, int BaseY, int ActualX, int ActualY)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            // Disarm fail-safe if cursor ALREADY starts in top-left corner until it leaves the corner once,
            // OR check fail-safe only if cursor enters top-left during playback.
            var initialPos = _input.GetCursorPosition();
            var failSafeArmed = !IsInFailSafeCorner(initialPos);

            while (targetLoops == 0 || completedLoops < targetLoops)
            {
                if (token.IsCancellationRequested)
                {
                    stopReason = PlaybackStopReason.StoppedByUser;
                    break;
                }

                var firstIndex = completedLoops == 0 ? clampedStart : 0;

                for (var idx = firstIndex; idx < events.Count; idx++)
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

                    var ev = events[idx];
                    var currentLoopNumber = completedLoops + 1;

                    ReportProgress(
                        isPlaying: true,
                        activeEventIndex: idx,
                        currentLoop: currentLoopNumber,
                        targetLoops: targetLoops,
                        elapsedSeconds: totalStopwatch.Elapsed.TotalSeconds,
                        singleLoopDuration: singleLoopEstimatedSeconds,
                        events: events);

                    var actualDelay = ev.ComputeActualDelaySeconds(rng);
                    if (actualDelay > 0.0)
                    {
                        var delayOutcome = await WaitWithFailSafeAsync(actualDelay, token, () => CheckFailSafe(ref failSafeArmed)).ConfigureAwait(false);
                        if (delayOutcome != PlaybackStopReason.Completed)
                        {
                            stopReason = delayOutcome;
                            break;
                        }
                    }

                    if (CheckFailSafe(ref failSafeArmed))
                    {
                        stopReason = PlaybackStopReason.EmergencyFailSafe;
                        break;
                    }

                    ExecuteEvent(ev, rng, activePressCoords);
                }

                if (stopReason != PlaybackStopReason.Completed)
                {
                    break;
                }

                // Ensure any inputs held across loop boundary or end are tracked cleanly
                completedLoops++;

                // Yield briefly between infinite zero-delay loops so we never spin-starve a CPU core
                if (singleLoopEstimatedSeconds <= 0.001 && (targetLoops == 0 || completedLoops < targetLoops))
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
            totalStopwatch.Stop();
            CompletePlayback(stopReason, completedLoops, totalStopwatch.Elapsed.TotalSeconds, errorMessage);
        }
    }

    private void ExecuteEvent(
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
            {
                if (key.Action == "release")
                {
                    _input.KeyUp(key.KeyCode);
                }
                else
                {
                    _input.KeyDown(key.KeyCode);
                }
                break;
            }

            case WaitEvent:
            case FlagEvent:
                // Wait delay already executed above; Flag is non-executable section comment.
                break;
        }
    }

    private static async Task<PlaybackStopReason> WaitWithFailSafeAsync(
        double seconds,
        CancellationToken token,
        Func<bool> isFailSafeTriggered)
    {
        var sw = Stopwatch.StartNew();
        var targetSeconds = Math.Max(0.0, seconds);

        while (true)
        {
            if (token.IsCancellationRequested)
            {
                return PlaybackStopReason.StoppedByUser;
            }

            if (isFailSafeTriggered())
            {
                return PlaybackStopReason.EmergencyFailSafe;
            }

            var remaining = targetSeconds - sw.Elapsed.TotalSeconds;
            if (remaining <= 0.0)
            {
                return PlaybackStopReason.Completed;
            }

            if (remaining > 0.020)
            {
                try
                {
                    var sliceMs = (int)Math.Min(20.0, (remaining - 0.004) * 1000.0);
                    if (sliceMs > 0)
                    {
                        await Task.Delay(sliceMs, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    return PlaybackStopReason.StoppedByUser;
                }
            }
            else if (remaining > 0.002)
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
        if (!EnableCornerFailSafe)
        {
            return false;
        }

        var pos = _input.GetCursorPosition();
        var inCorner = IsInFailSafeCorner(pos);

        if (!armed)
        {
            if (!inCorner)
            {
                armed = true;
            }
            return false;
        }

        return inCorner;
    }

    private static bool IsInFailSafeCorner((int X, int Y) pos) =>
        pos.X <= FailSafeCornerThresholdPixels && pos.Y <= FailSafeCornerThresholdPixels;

    private void ReportProgress(
        bool isPlaying,
        int activeEventIndex,
        int currentLoop,
        int targetLoops,
        double elapsedSeconds,
        double singleLoopDuration,
        List<MacroEvent> events)
    {
        double? remainingEst = null;
        if (targetLoops > 0 && activeEventIndex >= 0 && activeEventIndex < events.Count)
        {
            var remainingInCurrentLoop = 0.0;
            for (var i = activeEventIndex; i < events.Count; i++)
            {
                remainingInCurrentLoop += Math.Max(0.0, events[i].DelaySeconds);
            }

            var futureLoops = Math.Max(0, targetLoops - currentLoop);
            remainingEst = remainingInCurrentLoop + futureLoops * singleLoopDuration;
        }

        ProgressChanged?.Invoke(new PlaybackProgress(
            IsPlaying: isPlaying,
            ActiveEventIndex: activeEventIndex,
            CurrentLoop: currentLoop,
            TargetLoops: targetLoops,
            TotalElapsedSeconds: elapsedSeconds,
            EstimatedRemainingSeconds: remainingEst));
    }

    private void CompletePlayback(PlaybackStopReason reason, int completedLoops, double elapsedSeconds, string? errorMessage)
    {
        lock (_sync)
        {
            IsPlaying = false;
            _cts?.Dispose();
            _cts = null;
            _playbackTask = null;
        }

        ProgressChanged?.Invoke(new PlaybackProgress(
            IsPlaying: false,
            ActiveEventIndex: -1,
            CurrentLoop: completedLoops,
            TargetLoops: 0,
            TotalElapsedSeconds: elapsedSeconds,
            EstimatedRemainingSeconds: null));

        PlaybackFinished?.Invoke(new PlaybackFinishedResult(reason, completedLoops, elapsedSeconds, errorMessage));
    }
}
