using Macrout.Core.Engine;
using Macrout.Core.Input;
using Macrout.Core.Interop;
using Macrout.Core.Models;
using Macrout.Core.Timeline;

namespace Macrout.Tests;

public class TimelineAndEngineTests
{
    [Fact]
    public void Timeline_SmartDelete_RemovesPairedMouseAndKeyReleases()
    {
        var timeline = new MacroTimeline();
        timeline.Load([
            new MousePressEvent(10, 20, "left", 0.1),
            new KeyMacroEvent("w", "press", 0.1),
            new MouseReleaseEvent(10, 20, "left", 0.1),
            new KeyMacroEvent("w", "release", 0.1),
            new WaitEvent(0.5)
        ]);

        var removed = timeline.DeleteByEngineIndices([0], smartDelete: true);

        Assert.Equal(2, removed);
        Assert.Equal(3, timeline.Count);
        Assert.All(timeline.Events, ev => Assert.False(ev is MouseMacroEvent));
    }

    [Fact]
    public void Timeline_SyncCoordinates_UpdatesPartnerMouseRelease()
    {
        var timeline = new MacroTimeline();
        var press = new MousePressEvent(100, 150, "left", 0.1);
        var release = new MouseReleaseEvent(100, 150, "left", 0.05);
        timeline.Load([press, new WaitEvent(0.2), release]);

        timeline.UpdateMouseCoordinates(0, newX: 420, newY: 880, syncCoordinates: true);

        Assert.Equal(420, press.X);
        Assert.Equal(880, press.Y);
        Assert.Equal(420, release.X);
        Assert.Equal(880, release.Y);
    }

    [Fact]
    public void Timeline_CopyCutPasteDuplicate_WorkWithHiddenPartners()
    {
        var timeline = new MacroTimeline();
        timeline.Load([
            new FlagEvent("--- START ---"),
            new MousePressEvent(50, 60, "left", 0.1),
            new MouseReleaseEvent(50, 60, "left", 0.05)
        ]);

        // Duplicate just index 1 (MousePress) while includeHiddenPartners = true (Hide Release Events mode)
        var dupIds = timeline.DuplicateByEngineIndices([1], includeHiddenPartners: true);
        Assert.Equal(2, dupIds.Count);
        Assert.Equal(5, timeline.Count);
        Assert.IsType<MousePressEvent>(timeline.Events[3]);
        Assert.IsType<MouseReleaseEvent>(timeline.Events[4]);

        // Cut first press pair and paste at end
        var cut = timeline.CutByEngineIndices([1], smartCut: true);
        Assert.Equal(2, cut.Count);
        Assert.Equal(3, timeline.Count);

        var pasted = timeline.PasteAfterOrAtEnd(anchorEngineIndex: -1, cut);
        Assert.Equal(2, pasted.Count);
        Assert.Equal(5, timeline.Count);
    }

    [Fact]
    public void Timeline_MoveRowsWithHiddenPartners_DoesNotSplitTargetPressReleasePair()
    {
        var timeline = new MacroTimeline();
        var p1 = new MousePressEvent(10, 10, "left", 0.1);
        var r1 = new MouseReleaseEvent(10, 10, "left", 0.05);
        var p2 = new MousePressEvent(90, 90, "right", 0.1);
        var r2 = new MouseReleaseEvent(90, 90, "right", 0.05);
        timeline.Load([p1, r1, p2, r2]);

        // Move pair 1 (index 0) BELOW p2 (index 2) while releases are hidden:
        // Should land AFTER r2 so p2->r2 remains intact!
        timeline.MoveByEngineIndices([0], targetEngineIndex: 2, InsertPosition.Below, includePartners: true);

        Assert.Equal([p2.Id, r2.Id, p1.Id, r1.Id], timeline.Events.Select(e => e.Id).ToArray());
    }

    [Fact]
    public void Timeline_ResolveVisibleRowForEngineIndex_MapsCorrectlyWhenReleasesHidden()
    {
        var timeline = new MacroTimeline();
        timeline.Load([
            new FlagEvent("Section 1"),               // engine 0 -> visible 0
            new MousePressEvent(1, 2, "left", 0.1),   // engine 1 -> visible 1
            new MouseReleaseEvent(1, 2, "left", 0.1), // engine 2 -> hidden (maps to visible 1)
            new WaitEvent(0.5)                        // engine 3 -> visible 2
        ]);

        Assert.Equal(0, timeline.ResolveVisibleRowForEngineIndex(0, showReleases: false));
        Assert.Equal(1, timeline.ResolveVisibleRowForEngineIndex(1, showReleases: false));
        Assert.Equal(1, timeline.ResolveVisibleRowForEngineIndex(2, showReleases: false));
        Assert.Equal(2, timeline.ResolveVisibleRowForEngineIndex(3, showReleases: false));
    }

    [Fact]
    public void Recorder_FiltersOwnWindowClicks_KeyRepeats_AndTrailingStopHotkeyModifiers()
    {
        var recorder = new MacroRecorder
        {
            IgnoreOwnWindowClicks = true,
            ActiveRecordHotkey = HotkeyBinding.DefaultRecord // Ctrl+Alt+R
        };

        recorder.Start(captureKeys: true);

        // Click on Macrout's own Stop button -> ignored
        recorder.HandleMouseHook(new MouseHookEventArgs(100, 100, "left", IsPressed: true, BelongsToCurrentProcess: true));

        // Real external click -> recorded
        recorder.HandleMouseHook(new MouseHookEventArgs(500, 400, "left", IsPressed: true, BelongsToCurrentProcess: false));
        recorder.HandleMouseHook(new MouseHookEventArgs(500, 400, "left", IsPressed: false, BelongsToCurrentProcess: false));

        // Held 'w' key with OS repeat -> only 1 press and 1 release recorded
        recorder.HandleKeyHook(new KeyHookEventArgs('W', "w", IsPressed: true, IsRepeat: false));
        recorder.HandleKeyHook(new KeyHookEventArgs('W', "w", IsPressed: true, IsRepeat: true));
        recorder.HandleKeyHook(new KeyHookEventArgs('W', "w", IsPressed: true, IsRepeat: true));
        recorder.HandleKeyHook(new KeyHookEventArgs('W', "w", IsPressed: false, IsRepeat: false));

        // User presses Ctrl + Alt right before pressing R to stop recording -> trailing modifiers stripped
        recorder.HandleKeyHook(new KeyHookEventArgs(0xA2, "ctrl_l", IsPressed: true, IsRepeat: false));
        recorder.HandleKeyHook(new KeyHookEventArgs(0xA4, "alt_l", IsPressed: true, IsRepeat: false));

        var captured = recorder.Stop();

        Assert.Equal(4, captured.Count);
        Assert.IsType<MousePressEvent>(captured[0]);
        Assert.IsType<MouseReleaseEvent>(captured[1]);
        var kp = Assert.IsType<KeyMacroEvent>(captured[2]);
        var kr = Assert.IsType<KeyMacroEvent>(captured[3]);
        Assert.Equal("press", kp.Action);
        Assert.Equal("release", kr.Action);
    }

    [Fact]
    public async Task Player_SupportsStartFromIndex_PairedJitter_AndFailSafeCleanup()
    {
        var sim = new FakeInputSimulator();
        var player = new MacroPlayer(sim) { EnableCornerFailSafe = true };

        var events = new List<MacroEvent>
        {
            new KeyMacroEvent("a", "press", 0.0),      // index 0 (skipped on loop 1!)
            new KeyMacroEvent("a", "release", 0.0),    // index 1 (skipped on loop 1!)
            new MousePressEvent(300, 300, "left", 0.0, variancePixels: 10),
            new MouseReleaseEvent(300, 300, "left", 0.0, variancePixels: 0)
        };

        PlaybackFinishedResult? finished = null;
        player.PlaybackFinished += r => finished = r;

        await player.StartAsync(events, loops: 2, startFromIndex: 2, randomSeed: 42);

        Assert.NotNull(finished);
        Assert.Equal(PlaybackStopReason.Completed, finished!.Reason);
        Assert.Equal(2, finished.CompletedLoops);

        // Loop 1 ran MouseDown + MouseUp; Loop 2 ran KeyDown(a) + KeyUp(a) + MouseDown + MouseUp = 6 actions
        Assert.Equal(6, sim.Log.Count);

        // Verify paired press & release on Loop 1 landed at the exact same jittered pixel
        Assert.Equal(sim.MouseDownPoints[0], sim.MouseUpPoints[0]);

        // Now test Emergency Fail-Safe releases held inputs
        sim.Reset();
        var failSafeEvents = new List<MacroEvent>
        {
            new KeyMacroEvent("w", "press", 0.0),
            new WaitEvent(2.0)
        };

        sim.OnKeyDown = _ => sim.CursorPosition = (0, 0); // Move cursor to top-left corner right after W is held!

        await player.StartAsync(failSafeEvents, loops: 1);

        Assert.NotNull(finished);
        Assert.Equal(PlaybackStopReason.EmergencyFailSafe, finished!.Reason);
        Assert.True(sim.ReleaseAllCalled);
    }

    private sealed class FakeInputSimulator : IInputSimulator
    {
        public (int X, int Y) CursorPosition { get; set; } = (500, 500);
        public List<string> Log { get; } = [];
        public List<(int X, int Y)> MouseDownPoints { get; } = [];
        public List<(int X, int Y)> MouseUpPoints { get; } = [];
        public bool ReleaseAllCalled { get; private set; }
        public Action<string>? OnKeyDown { get; set; }

        public (int X, int Y) GetCursorPosition() => CursorPosition;

        public void MoveAndMouseDown(int x, int y, string button)
        {
            MouseDownPoints.Add((x, y));
            Log.Add($"MouseDown:{button}@{x},{y}");
        }

        public void MoveAndMouseUp(int x, int y, string button)
        {
            MouseUpPoints.Add((x, y));
            Log.Add($"MouseUp:{button}@{x},{y}");
        }

        public void MoveAndClick(int x, int y, string button) => Log.Add($"Click:{button}@{x},{y}");

        public void KeyDown(string keyCode)
        {
            Log.Add($"KeyDown:{keyCode}");
            OnKeyDown?.Invoke(keyCode);
        }

        public void KeyUp(string keyCode) => Log.Add($"KeyUp:{keyCode}");

        public void ReleaseAllHeldInputs() => ReleaseAllCalled = true;

        public void Reset()
        {
            CursorPosition = (500, 500);
            Log.Clear();
            MouseDownPoints.Clear();
            MouseUpPoints.Clear();
            ReleaseAllCalled = false;
            OnKeyDown = null;
        }
    }
}
