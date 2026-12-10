using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Macrout.App.Controls;
using Macrout.App.Dialogs;
using Macrout.App.Sensors;
using Macrout.App.Services;
using Macrout.App.ViewModels;
using Macrout.App.Windows;
using Macrout.Core.Blueprints;
using Macrout.Core.Engine;
using Macrout.Core.Input;
using Macrout.Core.Interop;
using Macrout.Core.Models;
using Macrout.Core.Sensors;
using Macrout.Core.Serialization;
using Macrout.Core.Services;
using Macrout.Core.Timeline;
using Microsoft.Win32;

namespace Macrout.App;

public partial class MainWindow : Window
{
    private const string DragPayloadFormat = "Macrout.EventIndices";

    private readonly AppSettings _settings;
    private readonly MacroTimeline _timeline = new();
    private readonly UndoRedoService _undoRedo = new(maxDepth: 60);
    private readonly MacroLibraryCatalog _library = new();
    private readonly Win32InputSimulator _inputSimulator = new();
    private readonly Win32GlobalHookService _hookService = new();
    private readonly MacroRecorder _recorder = new();
    private readonly CoreSensorEvaluator _sensorEvaluator;
    private readonly MacroPlayer _player;
    private readonly BlueprintGraphPlayer _blueprintPlayer;
    private readonly ObservableCollection<EventRowViewModel> _rows = [];
    private readonly DispatcherTimer _telemetryTimer;

    private readonly List<SensorDefinition> _sensors = [];
    private BlueprintGraph _blueprintGraph = new();
    private MacroWorkspaceMode _workspaceMode = MacroWorkspaceMode.Timeline;

    private List<MacroEvent> _clipboard = [];
    private string? _currentFilePath;
    private bool _isDirty;
    private int _startEngineIndex;
    private int _lastHighlightedVisibleRow = -1;
    private int _activeEngineIndex = -1;
    private bool _isEditingCell;
    private bool _suppressUiCallbacks;

    private Point? _dragStartPoint;
    private TimelineDropAdorner? _dropAdorner;
    private (int TargetEngineIndex, InsertPosition Position)? _pendingDropTarget;

    private IntPtr _hwnd;
    private MiniHudWindow? _miniHud;
    private SpatialOverlayWindow? _spatialOverlay;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        _sensorEvaluator = new CoreSensorEvaluator(new WinRtOcrRecognizer());
        _player = new MacroPlayer(_inputSimulator);
        _blueprintPlayer = new BlueprintGraphPlayer(_inputSimulator, _sensorEvaluator);

        _library.LoadState(_settings.RecentFiles, _settings.PinnedFiles, _settings.LibraryFolders);

        TimelineGrid.ItemsSource = _rows;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            _hookService.RegisterProcessWindow(_hwnd);
            Win32WindowInterop.ApplyDarkChromeAndRoundedCorners(_hwnd);
        };

        ApplySettingsToUiAndServices();
        WireEngineAndCanvasEvents();

        _telemetryTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _telemetryTimer.Tick += TelemetryTimer_Tick;
        _telemetryTimer.Start();

        _hookService.Start();

        _blueprintGraph.EnsureStartNode();
        BindBlueprintCanvas();
        RefreshLibrarySidebar();
        RefreshSensorsUi();
        RefreshTimelineView();
        UpdateUndoRedoUi();
    }

    private bool IsAnyPlayerRunning => _player.IsPlaying || _blueprintPlayer.IsPlaying;

    // =========================================================================
    // Initialization & Wiring
    // =========================================================================

    private void ApplySettingsToUiAndServices()
    {
        _suppressUiCallbacks = true;
        try
        {
            if (!HotkeyBinding.TryParse(_settings.RecordHotkey, out var rec) || rec is null)
            {
                rec = HotkeyBinding.DefaultRecord;
            }

            if (!HotkeyBinding.TryParse(_settings.PlayHotkey, out var play) || play is null)
            {
                play = HotkeyBinding.DefaultPlay;
            }

            _hookService.RecordHotkey = rec;
            _hookService.PlayHotkey = play;
            _recorder.ActiveRecordHotkey = rec;
            _recorder.IgnoreOwnWindowClicks = _settings.IgnoreOwnWindowClicks;
            _player.EnableCornerFailSafe = _settings.EnableCornerFailSafe;
            _blueprintPlayer.EnableCornerFailSafe = _settings.EnableCornerFailSafe;

            MenuAlwaysOnTop.IsChecked = _settings.AlwaysOnTop;
            BtnTogglePin.IsChecked = _settings.AlwaysOnTop;
            Topmost = _settings.AlwaysOnTop;

            MenuAutoGhost.IsChecked = _settings.AutoGhostDuringPlayback;
            ChkGhostOnPlay.IsChecked = _settings.AutoGhostDuringPlayback;

            MenuSyncCoords.IsChecked = _settings.SyncCoordinates;
            MenuSmartDelete.IsChecked = _settings.SmartDelete;
            MenuHideReleases.IsChecked = _settings.HideReleaseEvents;
            MenuIgnoreOwnClicks.IsChecked = _settings.IgnoreOwnWindowClicks;
            MenuCornerFailSafe.IsChecked = _settings.EnableCornerFailSafe;
            ChkCaptureKeys.IsChecked = _settings.CaptureKeys;

            MenuViewLibrary.IsChecked = _settings.ShowLeftSidebar;
            BtnToggleLibrary.IsChecked = _settings.ShowLeftSidebar;
            MenuViewInspector.IsChecked = _settings.ShowRightInspector;
            BtnToggleInspector.IsChecked = _settings.ShowRightInspector;

            MenuSpatialReticles.IsChecked = _settings.ShowSpatialReticles;
            BtnToggleReticles.IsChecked = _settings.ShowSpatialReticles;

            ApplyPaneVisibility();
            ApplyWindowOpacity(_settings.WindowOpacityPercent);
            UpdateHotkeyDisplays();
        }
        finally
        {
            _suppressUiCallbacks = false;
        }

        if (_settings.ShowSpatialReticles)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => SetSpatialOverlayEnabled(true));
        }
    }

    private void WireEngineAndCanvasEvents()
    {
        _hookService.MouseButtonActivity += _recorder.HandleMouseHook;
        _hookService.KeyActivity += _recorder.HandleKeyHook;

        _hookService.RecordHotkeyPressed += () =>
            Dispatcher.BeginInvoke(ToggleRecording);

        _hookService.PlayHotkeyPressed += () =>
            Dispatcher.BeginInvoke(TogglePlayback);

        _player.ProgressChanged += progress =>
            Dispatcher.BeginInvoke(() => OnTimelinePlaybackProgress(progress));

        _player.PlaybackFinished += result =>
            Dispatcher.BeginInvoke(() => OnAnyPlaybackFinished(result));

        _blueprintPlayer.ProgressChanged += bpProgress =>
            Dispatcher.BeginInvoke(() => OnBlueprintPlaybackProgress(bpProgress));

        _blueprintPlayer.PlaybackFinished += result =>
            Dispatcher.BeginInvoke(() => OnAnyPlaybackFinished(result));

        _undoRedo.StateChanged += () =>
            Dispatcher.BeginInvoke(UpdateUndoRedoUi);

        BlueprintCanvas.BeforeGraphMutated += desc => RecordUndoState(desc);
        BlueprintCanvas.GraphMutated += () =>
        {
            MarkDirty();
            PopulateSelectedBlueprintNodeInspector(BlueprintCanvas.SelectedNode);
        };
        BlueprintCanvas.SelectedNodeChanged += node =>
        {
            PopulateSelectedBlueprintNodeInspector(node);
        };
        BlueprintCanvas.BuildFromTimelineRequested += RebuildBlueprintFromTimelineSections;
        BlueprintCanvas.PickNewOcrNodeRequested += PickAndSpawnNewOcrNode;
        BlueprintCanvas.PickNewImageNodeRequested += PickAndSpawnNewImageNode;
    }

    private void TelemetryTimer_Tick(object? sender, EventArgs e)
    {
        var (cx, cy) = _inputSimulator.GetCursorPosition();
        CursorPosText.Text = $"({cx}, {cy})";

        if (_recorder.IsRecording)
        {
            var recMsg = $"Captured {_recorder.BufferedCount} event(s)...";
            CountdownText.Text = recMsg;
            _miniHud?.UpdateHudState(isRecording: true, isPlaying: false, recMsg, _hookService.RecordHotkey.ToDisplayString());
        }
    }

    // =========================================================================
    // Undo / Redo Snapshot Management
    // =========================================================================

    private void RecordUndoState(string description)
    {
        _undoRedo.RecordBeforeMutation(
            _timeline.Events,
            _startEngineIndex,
            description,
            _blueprintGraph,
            _sensors);
    }

    private void PerformUndo()
    {
        if (!IsEditableState()) return;

        TimelineGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_undoRedo.TryUndo(_timeline.Events, _startEngineIndex, out var restored, _blueprintGraph, _sensors) &&
            restored is not null)
        {
            ApplyRestoredSnapshot(restored);
            SetStatus($"Undid: {restored.Description}");
        }
    }

    private void PerformRedo()
    {
        if (!IsEditableState()) return;

        TimelineGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_undoRedo.TryRedo(_timeline.Events, _startEngineIndex, out var restored, _blueprintGraph, _sensors) &&
            restored is not null)
        {
            ApplyRestoredSnapshot(restored);
            SetStatus($"Redid: {restored.Description}");
        }
    }

    private void ApplyRestoredSnapshot(TimelineSnapshot snapshot)
    {
        _timeline.Load(snapshot.Events);
        _startEngineIndex = snapshot.StartEngineIndex;

        if (snapshot.Sensors is not null)
        {
            _sensors.Clear();
            _sensors.AddRange(snapshot.Sensors.Select(s => s.Clone()));
        }

        if (snapshot.Graph is not null)
        {
            _blueprintGraph = snapshot.Graph.Clone();
            _blueprintGraph.EnsureStartNode();
        }

        MarkDirty();
        RefreshSensorsUi();
        BindBlueprintCanvas();
        RefreshTimelineView();
    }

    private void UpdateUndoRedoUi()
    {
        var editable = IsEditableState();
        BtnUndo.IsEnabled = editable && _undoRedo.CanUndo;
        BtnRedo.IsEnabled = editable && _undoRedo.CanRedo;
        MenuUndoItem.IsEnabled = BtnUndo.IsEnabled;
        MenuRedoItem.IsEnabled = BtnRedo.IsEnabled;

        BtnUndo.ToolTip = _undoRedo.CanUndo ? $"Undo {_undoRedo.NextUndoDescription} (Ctrl+Z)" : "Undo (Ctrl+Z)";
        BtnRedo.ToolTip = _undoRedo.CanRedo ? $"Redo {_undoRedo.NextRedoDescription} (Ctrl+Y)" : "Redo (Ctrl+Y)";
        MenuUndoItem.Header = _undoRedo.CanUndo ? $"_Undo {_undoRedo.NextUndoDescription}" : "_Undo";
        MenuRedoItem.Header = _undoRedo.CanRedo ? $"_Redo {_undoRedo.NextRedoDescription}" : "_Redo";
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => PerformUndo();

    private void BtnRedo_Click(object sender, RoutedEventArgs e) => PerformRedo();

    // =========================================================================
    // Recording & Playback (Linear Timeline + Blueprint Graph)
    // =========================================================================

    private void ToggleRecording()
    {
        if (IsAnyPlayerRunning)
        {
            return;
        }

        if (!_recorder.IsRecording)
        {
            SetOverlayHandlesUnlocked(false);
            _recorder.IgnoreOwnWindowClicks = _settings.IgnoreOwnWindowClicks;
            _recorder.ActiveRecordHotkey = _hookService.RecordHotkey;
            _recorder.Start(captureKeys: ChkCaptureKeys.IsChecked == true);

            SetTransportUiState(isRecording: true, isPlaying: false);
            var msg = $"Recording ({_hookService.RecordHotkey} to stop)...";
            SetStatus(msg);
            _miniHud?.UpdateHudState(true, false, "Recording input...", _hookService.RecordHotkey.ToDisplayString());
        }
        else
        {
            var captured = _recorder.Stop();
            if (captured.Count > 0)
            {
                RecordUndoState($"Record {captured.Count} Events");
                _timeline.AddRange(captured);
                MarkDirty();
            }

            SetTransportUiState(isRecording: false, isPlaying: false);
            CountdownText.Text = string.Empty;
            RefreshTimelineView();
            SetStatus($"Recorded {captured.Count} new event(s).");
            _miniHud?.UpdateHudState(false, false, $"Ready ({_timeline.Count} events)", _hookService.PlayHotkey.ToDisplayString());
        }
    }

    private void TogglePlayback()
    {
        if (_recorder.IsRecording)
        {
            return;
        }

        if (!IsAnyPlayerRunning)
        {
            SetOverlayHandlesUnlocked(false);
            TimelineGrid.CommitEdit(DataGridEditingUnit.Row, true);
            var loops = ParseLoopsCount();

            if (_workspaceMode == MacroWorkspaceMode.Blueprint)
            {
                _blueprintGraph.EnsureStartNode();
                if (_blueprintGraph.Edges.Count == 0)
                {
                    SetStatus("Blueprint graph has no connected wires — wire 'On Macro Start' to an action or click 'Build from Timeline'.");
                    return;
                }

                _blueprintPlayer.EnableCornerFailSafe = _settings.EnableCornerFailSafe;
                BlueprintCanvas.ClearLiveTelemetry();
                SetTransportUiState(isRecording: false, isPlaying: true);
                ApplyMainWindowPlaybackGhosting(isPlaying: true);
                SetStatus("Running Blueprint conditional graph...");

                var docSnapshot = BuildCurrentMacroDocument();
                _ = _blueprintPlayer.StartAsync(docSnapshot, loops: loops);
            }
            else
            {
                if (_timeline.Count == 0)
                {
                    SetStatus("Timeline is empty — record, pick clicks, or load a macro before playing.");
                    return;
                }

                _player.EnableCornerFailSafe = _settings.EnableCornerFailSafe;
                SetTransportUiState(isRecording: false, isPlaying: true);
                ApplyMainWindowPlaybackGhosting(isPlaying: true);
                SetStatus($"Playing timeline from Line {_startEngineIndex + 1}...");

                _ = _player.StartAsync(_timeline.Events, loops: loops, startFromIndex: _startEngineIndex);
            }
        }
        else
        {
            _player.Stop();
            _blueprintPlayer.Stop();
            SetStatus("Stopping playback...");
        }
    }

    private void OnTimelinePlaybackProgress(PlaybackProgress progress)
    {
        if (!progress.IsPlaying)
        {
            _activeEngineIndex = -1;
            ClearActiveExecutionHighlight();
            RefreshSpatialOverlayScene();
            return;
        }

        _activeEngineIndex = progress.ActiveEventIndex;
        var visibleRow = _timeline.ResolveVisibleRowForEngineIndex(
            progress.ActiveEventIndex,
            showReleases: !_settings.HideReleaseEvents);

        UpdateActiveExecutionHighlight(visibleRow);
        RefreshSpatialOverlayScene();

        var loopLabel = progress.TargetLoops == 0
            ? $"Loop {progress.CurrentLoop}/∞"
            : $"Loop {progress.CurrentLoop}/{progress.TargetLoops}";

        var remLabel = progress.EstimatedRemainingSeconds.HasValue
            ? $" • ~{progress.EstimatedRemainingSeconds.Value:0.0}s left"
            : $" • {progress.TotalElapsedSeconds:0.0}s";

        var summary = loopLabel + remLabel;
        CountdownText.Text = summary;
        _miniHud?.UpdateHudState(false, true, summary, _hookService.PlayHotkey.ToDisplayString());
    }

    private void OnBlueprintPlaybackProgress(BlueprintPlaybackProgress progress)
    {
        if (!progress.IsPlaying)
        {
            _activeEngineIndex = -1;
            ClearActiveExecutionHighlight();
            BlueprintCanvas.ClearLiveTelemetry();
            RefreshSpatialOverlayScene();
            return;
        }

        _activeEngineIndex = progress.ActiveTimelineEventIndex;
        BlueprintCanvas.UpdateLiveExecution(
            progress.ActiveNodeId,
            progress.ActiveEdgeId,
            progress.LastEvaluatedSensorNodeId,
            progress.LastSensorSample);

        if (progress.ActiveTimelineEventIndex >= 0)
        {
            var visibleRow = _timeline.ResolveVisibleRowForEngineIndex(
                progress.ActiveTimelineEventIndex,
                showReleases: !_settings.HideReleaseEvents);
            UpdateActiveExecutionHighlight(visibleRow);
        }

        RefreshSpatialOverlayScene();

        var loopLabel = progress.TargetLoops == 0
            ? $"BP Loop {progress.CurrentLoop}/∞"
            : $"BP Loop {progress.CurrentLoop}/{progress.TargetLoops}";
        var summary = $"{loopLabel} • {progress.ElapsedSeconds:0.0}s";
        CountdownText.Text = summary;
        _miniHud?.UpdateHudState(false, true, summary, _hookService.PlayHotkey.ToDisplayString());
    }

    private void OnAnyPlaybackFinished(PlaybackFinishedResult result)
    {
        _activeEngineIndex = -1;
        ClearActiveExecutionHighlight();
        ApplyMainWindowPlaybackGhosting(isPlaying: false);
        SetTransportUiState(isRecording: false, isPlaying: false);
        CountdownText.Text = string.Empty;
        RefreshSpatialOverlayScene();

        var msg = result.Reason switch
        {
            PlaybackStopReason.Completed =>
                $"Playback completed ({result.CompletedLoops} loop(s) in {result.TotalElapsedSeconds:0.00}s).",
            PlaybackStopReason.StoppedByUser =>
                $"Playback stopped after {result.CompletedLoops} loop(s) ({result.TotalElapsedSeconds:0.00}s).",
            PlaybackStopReason.EmergencyFailSafe =>
                "EMERGENCY STOP: Cursor entered top-left screen corner fail-safe!",
            PlaybackStopReason.Error =>
                $"Playback error: {result.ErrorMessage}",
            _ => "Playback ended."
        };

        SetStatus(msg);
        _miniHud?.UpdateHudState(false, false, $"Ready ({_timeline.Count} events)", _hookService.PlayHotkey.ToDisplayString());
    }

    private void ApplyMainWindowPlaybackGhosting(bool isPlaying)
    {
        var shouldGhost = isPlaying && _settings.AutoGhostDuringPlayback;
        if (_hwnd != IntPtr.Zero)
        {
            Win32WindowInterop.SetClickThrough(_hwnd, shouldGhost);
        }

        var baseOpacity = Math.Clamp(_settings.WindowOpacityPercent, 20, 100) / 100.0;
        Opacity = shouldGhost ? Math.Min(baseOpacity, 0.70) : baseOpacity;
    }

    private void SetTransportUiState(bool isRecording, bool isPlaying)
    {
        var isIdle = !isRecording && !isPlaying;

        BtnRecordLabel.Text = isRecording ? "Stop Rec" : "Record";
        BtnRecordIconPath.Data = (Geometry)FindResource(isRecording ? "IconStop" : "IconRecord");
        BtnRecord.IsEnabled = !isPlaying;

        BtnPlayLabel.Text = isPlaying ? "Stop" : "Play";
        BtnPlayIconPath.Data = (Geometry)FindResource(isPlaying ? "IconStop" : "IconPlay");
        BtnPlay.IsEnabled = !isRecording;

        BtnPickClick.IsEnabled = isIdle;
        BtnSetStart.IsEnabled = isIdle;
        BtnAddFlag.IsEnabled = isIdle;
        BtnAddWait.IsEnabled = isIdle;
        BtnDelete.IsEnabled = isIdle;
        BtnClear.IsEnabled = isIdle;
        ChkCaptureKeys.IsEnabled = isIdle;
        LoopsBox.IsEnabled = isIdle;
        TimelineGrid.IsReadOnly = !isIdle;

        UpdateUndoRedoUi();

        if (isRecording)
        {
            StateBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(0x45, 0x12, 0x16));
            StateBadgeBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
            StateBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            StateBadgeText.Text = "● REC";
        }
        else if (isPlaying)
        {
            StateBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x33, 0x4C));
            StateBadgeBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
            StateBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC));
            StateBadgeText.Text = _workspaceMode == MacroWorkspaceMode.Blueprint ? "▶ BLUEPRINT" : "▶ PLAYING";
        }
        else
        {
            StateBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B));
            StateBadgeBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));
            StateBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            StateBadgeText.Text = "READY";
        }
    }

    private void UpdateActiveExecutionHighlight(int visibleRowIndex)
    {
        if (_lastHighlightedVisibleRow == visibleRowIndex)
        {
            return;
        }

        if (_lastHighlightedVisibleRow >= 0 && _lastHighlightedVisibleRow < _rows.Count)
        {
            _rows[_lastHighlightedVisibleRow].IsActiveExecution = false;
        }

        if (visibleRowIndex >= 0 && visibleRowIndex < _rows.Count)
        {
            var rowVm = _rows[visibleRowIndex];
            rowVm.IsActiveExecution = true;
            TimelineGrid.ScrollIntoView(rowVm);
        }

        _lastHighlightedVisibleRow = visibleRowIndex;
    }

    private void ClearActiveExecutionHighlight()
    {
        if (_lastHighlightedVisibleRow >= 0 && _lastHighlightedVisibleRow < _rows.Count)
        {
            _rows[_lastHighlightedVisibleRow].IsActiveExecution = false;
        }
        _lastHighlightedVisibleRow = -1;
    }

    // =========================================================================
    // Workspace Modes, Panes, Mini-HUD & Spatial Overlay
    // =========================================================================

    private void WorkspaceModeTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressUiCallbacks)
        {
            return;
        }

        var nextMode = TabModeBlueprint.IsChecked == true ? MacroWorkspaceMode.Blueprint : MacroWorkspaceMode.Timeline;
        SetWorkspaceMode(nextMode);
    }

    private void SetWorkspaceMode(MacroWorkspaceMode mode)
    {
        _workspaceMode = mode;

        _suppressUiCallbacks = true;
        TabModeTimeline.IsChecked = mode == MacroWorkspaceMode.Timeline;
        TabModeBlueprint.IsChecked = mode == MacroWorkspaceMode.Blueprint;
        _suppressUiCallbacks = false;

        var isBp = mode == MacroWorkspaceMode.Blueprint;
        TimelineStagePanel.Visibility = isBp ? Visibility.Collapsed : Visibility.Visible;
        BlueprintStagePanel.Visibility = isBp ? Visibility.Visible : Visibility.Collapsed;
        BlueprintQuickPalette.Visibility = isBp ? Visibility.Visible : Visibility.Collapsed;

        TimelineEventInspectorCard.Visibility = isBp ? Visibility.Collapsed : Visibility.Visible;
        BlueprintNodeInspectorCard.Visibility = isBp ? Visibility.Visible : Visibility.Collapsed;

        WorkspaceModeStatusText.Text = isBp ? "MODE: BLUEPRINT" : "MODE: TIMELINE";
        WorkspaceModeStatusText.Foreground = new SolidColorBrush(isBp
            ? Color.FromRgb(0x34, 0xD3, 0x99)
            : Color.FromRgb(0x38, 0xBD, 0xF8));

        if (isBp)
        {
            _blueprintGraph.EnsureStartNode();
            BindBlueprintCanvas();
            PopulateSelectedBlueprintNodeInspector(BlueprintCanvas.SelectedNode);
        }
        else
        {
            PopulateSelectedTimelineEventInspector();
        }
    }

    private void ApplyPaneVisibility()
    {
        if (_settings.ShowLeftSidebar)
        {
            LeftSidebarCol.MinWidth = 170;
            LeftSidebarCol.Width = new GridLength(232);
            LeftSplitterCol.Width = new GridLength(4);
            LeftSidebarPane.Visibility = Visibility.Visible;
            LeftSplitter.Visibility = Visibility.Visible;
        }
        else
        {
            LeftSidebarCol.MinWidth = 0;
            LeftSidebarCol.Width = new GridLength(0);
            LeftSplitterCol.Width = new GridLength(0);
            LeftSidebarPane.Visibility = Visibility.Collapsed;
            LeftSplitter.Visibility = Visibility.Collapsed;
        }

        if (_settings.ShowRightInspector)
        {
            RightInspectorCol.MinWidth = 240;
            RightInspectorCol.Width = new GridLength(308);
            RightSplitterCol.Width = new GridLength(4);
            RightInspectorPane.Visibility = Visibility.Visible;
            RightSplitter.Visibility = Visibility.Visible;
        }
        else
        {
            RightInspectorCol.MinWidth = 0;
            RightInspectorCol.Width = new GridLength(0);
            RightSplitterCol.Width = new GridLength(0);
            RightInspectorPane.Visibility = Visibility.Collapsed;
            RightSplitter.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnToggleLibrary_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowLeftSidebar = BtnToggleLibrary.IsChecked == true;
        MenuViewLibrary.IsChecked = _settings.ShowLeftSidebar;
        ApplyPaneVisibility();
        _settings.Save();
    }

    private void BtnToggleInspector_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowRightInspector = BtnToggleInspector.IsChecked == true;
        MenuViewInspector.IsChecked = _settings.ShowRightInspector;
        ApplyPaneVisibility();
        _settings.Save();
    }

    private void MenuViewPaneToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowLeftSidebar = MenuViewLibrary.IsChecked;
        _settings.ShowRightInspector = MenuViewInspector.IsChecked;
        BtnToggleLibrary.IsChecked = _settings.ShowLeftSidebar;
        BtnToggleInspector.IsChecked = _settings.ShowRightInspector;
        ApplyPaneVisibility();
        _settings.Save();
    }

    private void BtnTogglePin_Click(object sender, RoutedEventArgs e)
    {
        _settings.AlwaysOnTop = BtnTogglePin.IsChecked == true;
        MenuAlwaysOnTop.IsChecked = _settings.AlwaysOnTop;
        Topmost = _settings.AlwaysOnTop;
        _settings.Save();
    }

    private void BtnToggleReticles_Click(object sender, RoutedEventArgs e)
    {
        SetSpatialOverlayEnabled(BtnToggleReticles.IsChecked == true);
    }

    private void MenuSpatialReticles_Click(object sender, RoutedEventArgs e)
    {
        SetSpatialOverlayEnabled(MenuSpatialReticles.IsChecked);
    }

    private void BtnUnlockOverlays_Click(object sender, RoutedEventArgs e)
    {
        SetOverlayHandlesUnlocked(BtnUnlockOverlays.IsChecked == true);
    }

    private void MenuUnlockOverlays_Click(object sender, RoutedEventArgs e)
    {
        SetOverlayHandlesUnlocked(MenuUnlockOverlays.IsChecked);
    }

    private void EnsureSpatialOverlayCreated()
    {
        if (_spatialOverlay is not null)
        {
            return;
        }

        _spatialOverlay = new SpatialOverlayWindow();
        _spatialOverlay.LockRequested += () => SetOverlayHandlesUnlocked(false);
        _spatialOverlay.ReticleDragStarted += engineIdx =>
        {
            RecordUndoState($"Move Target Line #{engineIdx + 1}");
        };
        _spatialOverlay.ReticleMoved += (engineIdx, newX, newY, isFinal) =>
        {
            _timeline.UpdateMouseCoordinates(engineIdx, newX, newY, syncCoordinates: _settings.SyncCoordinates);
            MarkDirty();
            var rowVm = _rows.FirstOrDefault(r => r.EngineIndex == engineIdx);
            rowVm?.NotifyCoordinateRefresh();
            if (_settings.SyncCoordinates)
            {
                var partner = _timeline.FindPartnerReleaseIndex(engineIdx);
                if (partner >= 0)
                {
                    _rows.FirstOrDefault(r => r.EngineIndex == partner)?.NotifyCoordinateRefresh();
                }
            }

            if (isFinal)
            {
                PopulateSelectedTimelineEventInspector();
                RefreshSpatialOverlayScene();
                SetStatus($"Moved Line #{engineIdx + 1} click target to ({newX}, {newY}).");
            }
        };
        _spatialOverlay.SensorRegionDragStarted += sensorId =>
        {
            var s = _sensors.FirstOrDefault(x => x.Id == sensorId);
            RecordUndoState($"Adjust Sensor ROI '{s?.Name ?? "Sensor"}'");
        };
        _spatialOverlay.SensorRegionChanged += (sensorId, newRect, isFinal) =>
        {
            var s = _sensors.FirstOrDefault(x => x.Id == sensorId);
            if (s is null) return;
            s.Region = newRect;
            MarkDirty();

            if (isFinal)
            {
                RefreshSensorsUi(s.Id);
                BlueprintCanvas.RefreshVisuals();
                SetStatus($"Updated '{s.Name}' region to ({newRect.X}, {newRect.Y}) {newRect.Width}×{newRect.Height} px.");
            }
        };
    }

    private void SetOverlayHandlesUnlocked(bool unlocked)
    {
        if (unlocked && !IsEditableState())
        {
            unlocked = false;
        }

        if (unlocked && !_settings.ShowSpatialReticles)
        {
            SetSpatialOverlayEnabled(true);
        }

        BtnUnlockOverlays.IsChecked = unlocked;
        MenuUnlockOverlays.IsChecked = unlocked;

        if (_spatialOverlay is not null)
        {
            _spatialOverlay.IsUnlocked = unlocked;
        }

        if (unlocked)
        {
            SetStatus("Overlay handles UNLOCKED — drag click reticles or sensor boxes directly on screen (click Lock when done).");
        }
    }

    private void SetSpatialOverlayEnabled(bool enabled)
    {
        _settings.ShowSpatialReticles = enabled;
        BtnToggleReticles.IsChecked = enabled;
        MenuSpatialReticles.IsChecked = enabled;
        _settings.Save();

        if (enabled)
        {
            EnsureSpatialOverlayCreated();
            _spatialOverlay!.Show();
            RefreshSpatialOverlayScene();
            SetStatus("On-screen spatial reticle & sensor ROI overlay enabled.");
        }
        else
        {
            BtnUnlockOverlays.IsChecked = false;
            MenuUnlockOverlays.IsChecked = false;
            if (_spatialOverlay is not null)
            {
                _spatialOverlay.IsUnlocked = false;
                _spatialOverlay.Hide();
            }
            SetStatus("On-screen spatial reticle overlay hidden.");
        }
    }

    private void RefreshSpatialOverlayScene()
    {
        if (_spatialOverlay is null || !_spatialOverlay.IsVisible)
        {
            return;
        }

        var selectedIds = TimelineGrid.SelectedItems.OfType<EventRowViewModel>().Select(r => r.EventId).ToHashSet();
        var reticles = new List<SpatialReticlePoint>();

        for (var i = 0; i < _timeline.Count; i++)
        {
            var ev = _timeline.Events[i];
            if (ev is MouseMacroEvent m && !ev.IsReleaseEvent)
            {
                reticles.Add(new SpatialReticlePoint(
                    EngineIndex: i,
                    LineNumber: i + 1,
                    PhysicalX: m.X,
                    PhysicalY: m.Y,
                    VariancePixels: m.VariancePixels,
                    IsSelected: selectedIds.Contains(ev.Id),
                    IsActiveExecution: _activeEngineIndex == i,
                    Label: m.Button));
            }
        }

        var selectedSensor = SensorListCombo.SelectedItem as SensorDefinition;
        var sensorBoxes = new List<SpatialRegionBox>();
        foreach (var s in _sensors)
        {
            if (s.Kind is SensorKind.OcrRegion or SensorKind.PixelColor or SensorKind.ImageTemplate)
            {
                sensorBoxes.Add(new SpatialRegionBox(
                    SensorId: s.Id,
                    Label: s.Name,
                    PhysicalX: s.Region.X,
                    PhysicalY: s.Region.Y,
                    PhysicalWidth: s.Region.Width,
                    PhysicalHeight: s.Region.Height,
                    IsHighlighted: selectedSensor?.Id == s.Id));
            }
        }

        _spatialOverlay.RenderScene(reticles, sensorBoxes);
    }

    private void BtnCollapseMiniHud_Click(object sender, RoutedEventArgs e)
    {
        if (_miniHud is null)
        {
            _miniHud = new MiniHudWindow
            {
                AutoGhostDuringPlayback = _settings.AutoGhostDuringPlayback
            };

            if (_settings.MiniHudLeft.HasValue && _settings.MiniHudTop.HasValue)
            {
                _miniHud.WindowStartupLocation = WindowStartupLocation.Manual;
                _miniHud.Left = _settings.MiniHudLeft.Value;
                _miniHud.Top = _settings.MiniHudTop.Value;
            }
            else
            {
                _miniHud.WindowStartupLocation = WindowStartupLocation.Manual;
                _miniHud.Left = Math.Max(20, SystemParameters.WorkArea.Right - 420);
                _miniHud.Top = 24;
            }

            _miniHud.RecordRequested += ToggleRecording;
            _miniHud.PlayStopRequested += TogglePlayback;
            _miniHud.AutoGhostToggled += enabled =>
            {
                _settings.AutoGhostDuringPlayback = enabled;
                ChkGhostOnPlay.IsChecked = enabled;
                MenuAutoGhost.IsChecked = enabled;
                _settings.Save();
            };
            _miniHud.PositionChanged += (l, t) =>
            {
                _settings.MiniHudLeft = l;
                _settings.MiniHudTop = t;
                _settings.Save();
            };
            _miniHud.ExpandRequested += () =>
            {
                _miniHud?.Hide();
                Show();
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                }
                Activate();
            };
        }

        _miniHud.AutoGhostDuringPlayback = _settings.AutoGhostDuringPlayback;
        _miniHud.UpdateHudState(
            _recorder.IsRecording,
            IsAnyPlayerRunning,
            $"Ready ({_timeline.Count} events)",
            _hookService.PlayHotkey.ToDisplayString());

        _miniHud.Show();
        Hide();
    }

    // =========================================================================
    // Timeline Rendering, Delay Bars & Live Adorner Drag & Drop
    // =========================================================================

    private void RefreshTimelineView(IReadOnlyCollection<Guid>? selectEventIds = null)
    {
        if (_startEngineIndex >= _timeline.Count)
        {
            _startEngineIndex = 0;
        }

        _lastHighlightedVisibleRow = -1;
        _rows.Clear();

        var visibleEntries = _timeline.GetVisibleEntries(showReleases: !_settings.HideReleaseEvents);
        var startVisibleEntry = _timeline.ResolveVisibleRowForEngineIndex(_startEngineIndex, showReleases: !_settings.HideReleaseEvents);

        var maxDelay = 0.001;
        foreach (var entry in visibleEntries)
        {
            if (entry.Event is not FlagEvent && entry.Event.DelaySeconds > maxDelay)
            {
                maxDelay = entry.Event.DelaySeconds;
            }
        }

        // Precompute press<->release partner glyphs
        var pairGlyphByEngineIdx = new Dictionary<int, string>();
        for (var i = 0; i < _timeline.Count; i++)
        {
            if (!_timeline.Events[i].IsReleaseEvent)
            {
                var partner = _timeline.FindPartnerReleaseIndex(i);
                if (partner > i)
                {
                    pairGlyphByEngineIdx[i] = _settings.HideReleaseEvents ? "•" : "┌";
                    pairGlyphByEngineIdx[partner] = "└";
                }
            }
        }

        const double maxBarWidthPx = 88.0;

        for (var i = 0; i < visibleEntries.Count; i++)
        {
            var entry = visibleEntries[i];
            var barWidth = entry.Event is FlagEvent || entry.Event.DelaySeconds <= 0.0
                ? 0.0
                : Math.Clamp(Math.Sqrt(entry.Event.DelaySeconds / maxDelay) * maxBarWidthPx, 3.0, maxBarWidthPx);

            var vm = new EventRowViewModel(
                engineIndex: entry.EngineIndex,
                lineNumber: entry.LineNumber,
                model: entry.Event,
                onCoordinateEdited: HandleRowCoordinateEdited,
                onTimingEdited: () =>
                {
                    RecomputeDelayBarWidths();
                    UpdateEstimates();
                },
                onBeforeMutate: RecordUndoState)
            {
                IsStartRow = (_startEngineIndex > 0 && i == startVisibleEntry),
                DelayBarWidth = barWidth,
                PairRoleGlyph = pairGlyphByEngineIdx.GetValueOrDefault(entry.EngineIndex, string.Empty)
            };
            _rows.Add(vm);
        }

        EmptyStatePanel.Visibility = _timeline.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StartLineText.Text = $"Line {_startEngineIndex + 1}";

        var hiddenCount = _timeline.Count - visibleEntries.Count;
        EventCountText.Text = hiddenCount > 0
            ? $"{_timeline.Count} events ({hiddenCount} hidden)"
            : $"{_timeline.Count} event(s)";

        UpdateWindowAndFileIndicators();
        UpdateEstimates();
        UpdateUndoRedoUi();

        if (selectEventIds is { Count: > 0 })
        {
            TimelineGrid.SelectedItems.Clear();
            EventRowViewModel? firstSelected = null;
            foreach (var row in _rows)
            {
                if (selectEventIds.Contains(row.EventId))
                {
                    TimelineGrid.SelectedItems.Add(row);
                    firstSelected ??= row;
                }
            }

            if (firstSelected is not null)
            {
                TimelineGrid.ScrollIntoView(firstSelected);
            }
        }

        PopulateSelectedTimelineEventInspector();
        UpdateBatchScopeText();
        RefreshSpatialOverlayScene();
    }

    private void RecomputeDelayBarWidths()
    {
        var maxDelay = 0.001;
        foreach (var r in _rows)
        {
            if (!r.IsFlag && r.Model.DelaySeconds > maxDelay)
            {
                maxDelay = r.Model.DelaySeconds;
            }
        }

        const double maxBarWidthPx = 88.0;
        foreach (var r in _rows)
        {
            r.DelayBarWidth = r.IsFlag || r.Model.DelaySeconds <= 0.0
                ? 0.0
                : Math.Clamp(Math.Sqrt(r.Model.DelaySeconds / maxDelay) * maxBarWidthPx, 3.0, maxBarWidthPx);
        }
    }

    private void HandleRowCoordinateEdited(EventRowViewModel editedRow, int? newX, int? newY)
    {
        _timeline.UpdateMouseCoordinates(
            editedRow.EngineIndex,
            newX,
            newY,
            syncCoordinates: _settings.SyncCoordinates);

        MarkDirty();

        if (_settings.SyncCoordinates && editedRow.Model is MousePressEvent)
        {
            var partnerIdx = _timeline.FindPartnerReleaseIndex(editedRow.EngineIndex);
            if (partnerIdx >= 0)
            {
                var partnerVm = _rows.FirstOrDefault(r => r.EngineIndex == partnerIdx);
                partnerVm?.NotifyCoordinateRefresh();
            }
        }

        RefreshSpatialOverlayScene();
    }

    private void UpdateEstimates()
    {
        var loopSec = _timeline.CalculateLoopDurationSeconds();
        var loops = ParseLoopsCount();

        LoopTimeText.Text = $"{loopSec:0.00}s";
        TotalEstText.Text = loops == 0 ? "Infinite" : $"{loopSec * loops:0.00}s";
    }

    private int ParseLoopsCount()
    {
        if (LoopsBox is null)
        {
            return 1;
        }

        return int.TryParse(LoopsBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0
            ? Math.Min(n, 999999)
            : 1;
    }

    private List<int> GetSelectedEngineIndices() =>
        TimelineGrid.SelectedItems
            .OfType<EventRowViewModel>()
            .Select(r => r.EngineIndex)
            .OrderBy(i => i)
            .ToList();

    private int GetInsertionEngineIndex(bool insertAfterSelection = false)
    {
        var selected = GetSelectedEngineIndices();
        if (selected.Count == 0)
        {
            return _timeline.Count;
        }

        if (!insertAfterSelection)
        {
            return selected[0];
        }

        var lastIdx = selected[^1];
        if (_settings.HideReleaseEvents)
        {
            var partner = _timeline.FindPartnerReleaseIndex(lastIdx);
            if (partner > lastIdx)
            {
                lastIdx = partner;
            }
        }

        return Math.Min(_timeline.Count, lastIdx + 1);
    }

    private void TimelineGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        PopulateSelectedTimelineEventInspector();
        UpdateBatchScopeText();
        RefreshSpatialOverlayScene();
    }

    private void TimelineGrid_BeginningEdit(object? sender, DataGridBeginningEditEventArgs e)
    {
        if (!IsEditableState() || e.Row.Item is not EventRowViewModel vm)
        {
            e.Cancel = true;
            return;
        }

        var header = e.Column.Header?.ToString() ?? string.Empty;
        var allowed = header switch
        {
            "TARGET / SECTION LABEL" => vm.CanEditTarget,
            "X" or "Y" => vm.CanEditCoordinates,
            "DELAY (s)" or "TIME JITTER" => vm.CanEditDelay,
            "POS JITTER" => vm.CanEditVariance,
            _ => false
        };

        if (!allowed)
        {
            e.Cancel = true;
            return;
        }

        _isEditingCell = true;
    }

    private void TimelineGrid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        _isEditingCell = false;
        if (e.EditAction == DataGridEditAction.Commit)
        {
            MarkDirty();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                PopulateSelectedTimelineEventInspector();
                RefreshSpatialOverlayScene();
            });
        }
    }

    private void TimelineGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isEditingCell || !IsEditableState())
        {
            _dragStartPoint = null;
            return;
        }

        var row = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        _dragStartPoint = row is not null ? e.GetPosition(TimelineGrid) : null;
    }

    private void TimelineGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStartPoint is null ||
            _isEditingCell ||
            !IsEditableState() ||
            e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var currentPos = e.GetPosition(TimelineGrid);
        var diff = _dragStartPoint.Value - currentPos;

        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var selectedIndices = GetSelectedEngineIndices();
        if (selectedIndices.Count == 0)
        {
            return;
        }

        _dragStartPoint = null;
        var data = new DataObject(DragPayloadFormat, selectedIndices);
        try
        {
            DragDrop.DoDragDrop(TimelineGrid, data, DragDropEffects.Move);
        }
        finally
        {
            RemoveDropAdorner();
        }
    }

    private void TimelineGrid_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragPayloadFormat) || _rows.Count == 0)
        {
            e.Effects = DragDropEffects.None;
            RemoveDropAdorner();
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Move;
        e.Handled = true;

        var row = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row is not null && row.Item is EventRowViewModel rowVm)
        {
            var ptInRow = e.GetPosition(row);
            var pos = ptInRow.Y < row.ActualHeight / 2.0 ? InsertPosition.Above : InsertPosition.Below;
            var rowOriginInGrid = row.TranslatePoint(new Point(0, 0), TimelineGrid);
            var lineY = pos == InsertPosition.Above ? rowOriginInGrid.Y : rowOriginInGrid.Y + row.ActualHeight;

            _pendingDropTarget = (rowVm.EngineIndex, pos);
            ShowOrUpdateDropAdorner(lineY);
        }
        else
        {
            var lastVm = _rows[^1];
            _pendingDropTarget = (lastVm.EngineIndex, InsertPosition.Below);
            ShowOrUpdateDropAdorner(Math.Max(32, TimelineGrid.ActualHeight - 4));
        }
    }

    private void TimelineGrid_DragLeave(object sender, DragEventArgs e)
    {
        RemoveDropAdorner();
    }

    private void TimelineGrid_Drop(object sender, DragEventArgs e)
    {
        var dropTarget = _pendingDropTarget;
        RemoveDropAdorner();

        if (!e.Data.GetDataPresent(DragPayloadFormat) ||
            e.Data.GetData(DragPayloadFormat) is not List<int> sourceEngineIndices ||
            sourceEngineIndices.Count == 0 ||
            _rows.Count == 0)
        {
            return;
        }

        e.Handled = true;

        int targetEngineIndex;
        InsertPosition position;
        if (dropTarget.HasValue)
        {
            (targetEngineIndex, position) = dropTarget.Value;
        }
        else
        {
            var targetRow = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
            var targetVm = targetRow?.Item as EventRowViewModel ?? _rows[^1];
            var ptInRow = targetRow is not null ? e.GetPosition(targetRow) : new Point(0, 999);
            position = targetRow is not null && ptInRow.Y < targetRow.ActualHeight / 2.0 ? InsertPosition.Above : InsertPosition.Below;
            targetEngineIndex = targetVm.EngineIndex;
        }

        ExecuteSafeRowMove(sourceEngineIndices, targetEngineIndex, position);
    }

    private void ShowOrUpdateDropAdorner(double yOffset)
    {
        if (_dropAdorner is null)
        {
            var layer = AdornerLayer.GetAdornerLayer(TimelineGrid);
            if (layer is not null)
            {
                _dropAdorner = new TimelineDropAdorner(TimelineGrid);
                layer.Add(_dropAdorner);
            }
        }

        _dropAdorner?.UpdatePosition(yOffset, TimelineGrid.ActualWidth);
    }

    private void RemoveDropAdorner()
    {
        _pendingDropTarget = null;
        if (_dropAdorner is not null)
        {
            var layer = AdornerLayer.GetAdornerLayer(TimelineGrid);
            layer?.Remove(_dropAdorner);
            _dropAdorner = null;
        }
    }

    private void ExecuteSafeRowMove(List<int> sourceEngineIndices, int targetEngineIndex, InsertPosition position)
    {
        RecordUndoState("Reorder Timeline Events");
        var movedIds = _timeline.MoveByEngineIndices(
            sourceEngineIndices,
            targetEngineIndex,
            position,
            includePartners: _settings.HideReleaseEvents);

        MarkDirty();
        RefreshTimelineView(movedIds);
        SetStatus($"Moved {movedIds.Count} event(s) {position.ToString().ToLowerInvariant()} target line.");
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T typed)
            {
                return typed;
            }
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    // =========================================================================
    // Right Inspector: Timeline Event Properties & Batch NLE Tools
    // =========================================================================

    private void InspectorTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        InspectorPropsPanel.Visibility = TabInspectorProps.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        InspectorBatchPanel.Visibility = TabInspectorBatch.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        InspectorSensorsPanel.Visibility = TabInspectorSensors.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PopulateSelectedTimelineEventInspector()
    {
        if (!IsLoaded) return;

        var selectedRows = TimelineGrid.SelectedItems.OfType<EventRowViewModel>().OrderBy(r => r.EngineIndex).ToList();
        if (selectedRows.Count == 0)
        {
            InspectorNoEventHint.Visibility = Visibility.Visible;
            InspectorEventFieldsPanel.Visibility = Visibility.Collapsed;
            InspectorSelectionTitle.Text = "TIMELINE EVENT";
            return;
        }

        var primary = selectedRows[0];
        InspectorNoEventHint.Visibility = Visibility.Collapsed;
        InspectorEventFieldsPanel.Visibility = Visibility.Visible;
        InspectorSelectionTitle.Text = selectedRows.Count == 1
            ? $"LINE #{primary.LineNumber} • {primary.TypeBadge} {primary.ActionDisplay.ToUpperInvariant()}"
            : $"{selectedRows.Count} EVENTS SELECTED (EDITING #{primary.LineNumber})";

        _suppressUiCallbacks = true;
        try
        {
            InspTargetBox.Text = primary.TargetText;
            InspTargetBox.IsEnabled = primary.CanEditTarget;

            InspCoordsGroup.Visibility = primary.CanEditCoordinates ? Visibility.Visible : Visibility.Collapsed;
            InspXBox.Text = primary.XText;
            InspYBox.Text = primary.YText;

            InspDelayBox.Text = primary.DelayText;
            InspDelayBox.IsEnabled = primary.CanEditDelay;
            InspTimeJitterBox.Text = primary.DelayVarianceText;
            InspTimeJitterBox.IsEnabled = primary.CanEditDelay;

            InspPosJitterGroup.Visibility = primary.CanEditVariance ? Visibility.Visible : Visibility.Collapsed;
            InspPosJitterBox.Text = primary.VarianceText;
        }
        finally
        {
            _suppressUiCallbacks = false;
        }
    }

    private void InspEventField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressUiCallbacks || !IsEditableState()) return;

        var primary = TimelineGrid.SelectedItems.OfType<EventRowViewModel>().OrderBy(r => r.EngineIndex).FirstOrDefault();
        if (primary is null) return;

        if (primary.CanEditTarget) primary.TargetText = InspTargetBox.Text;
        if (primary.CanEditCoordinates)
        {
            primary.XText = InspXBox.Text;
            primary.YText = InspYBox.Text;
        }
        if (primary.CanEditDelay)
        {
            primary.DelayText = InspDelayBox.Text;
            primary.DelayVarianceText = InspTimeJitterBox.Text;
        }
        if (primary.CanEditVariance)
        {
            primary.VarianceText = InspPosJitterBox.Text;
        }

        MarkDirty();
        RefreshSpatialOverlayScene();
    }

    private void BtnInspectorPickCoord_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;

        var primary = TimelineGrid.SelectedItems.OfType<EventRowViewModel>()
            .OrderBy(r => r.EngineIndex)
            .FirstOrDefault(r => r.CanEditCoordinates);

        if (primary is null)
        {
            BtnPickNewClick_Click(sender, e);
            return;
        }

        var picked = RunInteractiveScreenPicker(ScreenPickerMode.PointAndColor, $"Click new target position for Line #{primary.LineNumber} (Esc to cancel)");
        if (picked is not null)
        {
            RecordUndoState("Pick Screen Coordinate");
            _timeline.UpdateMouseCoordinates(primary.EngineIndex, picked.X, picked.Y, syncCoordinates: _settings.SyncCoordinates);
            MarkDirty();
            RefreshTimelineView([primary.EventId]);
            SetStatus($"Updated Line #{primary.LineNumber} coordinate to ({picked.X}, {picked.Y}).");
        }
    }

    private void BtnPickNewClick_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;

        var picked = RunInteractiveScreenPicker(ScreenPickerMode.PointAndColor, "Click anywhere on screen to insert a Click event (Esc to cancel)");
        if (picked is not null)
        {
            RecordUndoState("Insert Picked Click");
            var insertAt = GetInsertionEngineIndex(insertAfterSelection: true);
            var press = new MousePressEvent(picked.X, picked.Y, "left", 0.10);
            var release = new MouseReleaseEvent(picked.X, picked.Y, "left", 0.05);
            _timeline.InsertAt(insertAt, press);
            _timeline.InsertAt(insertAt + 1, release);
            MarkDirty();
            RefreshTimelineView([press.Id, release.Id]);
            SetStatus($"Inserted Left Click pair at ({picked.X}, {picked.Y}).");
        }
    }

    private ScreenPickResult? RunInteractiveScreenPicker(ScreenPickerMode mode, string prompt)
    {
        var wasVisible = IsVisible;
        try
        {
            var picker = new ScreenPickerOverlay(mode, prompt);
            return picker.ShowDialog() == true ? picker.Result : null;
        }
        finally
        {
            if (wasVisible)
            {
                Activate();
            }
        }
    }

    private void UpdateBatchScopeText()
    {
        if (BatchTargetScopeText is null) return;
        var count = TimelineGrid.SelectedItems.Count;
        BatchTargetScopeText.Text = count > 0
            ? $"Applies to: {count} selected row(s)"
            : $"Applies to: All {_timeline.Count} timeline event(s) (select rows to scope)";
    }

    private void BtnQuickScaleDelay_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || sender is not Button btn || btn.Tag is not string s ||
            !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var mult))
        {
            return;
        }

        ApplyBatchDelayMultiplier(mult);
    }

    private void BtnApplyCustomScale_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;
        if (double.TryParse(BatchCustomScaleBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var mult) && mult > 0.01)
        {
            ApplyBatchDelayMultiplier(mult);
        }
        else
        {
            SetStatus("Enter a valid positive delay multiplier (e.g. 0.5 or 1.5).");
        }
    }

    private void ApplyBatchDelayMultiplier(double mult)
    {
        if (_timeline.Count == 0) return;
        var selected = GetSelectedEngineIndices();
        var selIds = TimelineGrid.SelectedItems.OfType<EventRowViewModel>().Select(r => r.EventId).ToList();

        RecordUndoState($"Scale Delays ({mult:0.##}×)");
        var count = _timeline.ScaleDelays(selected, mult, includePartners: _settings.HideReleaseEvents);
        MarkDirty();
        RefreshTimelineView(selIds);
        SetStatus($"Scaled delays by {mult:0.##}× across {count} event(s).");
    }

    private void BtnApplyClampDelay_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || _timeline.Count == 0) return;
        if (!double.TryParse(BatchClampSecondsBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var maxSec) || maxSec < 0.0)
        {
            SetStatus("Enter a valid non-negative clamp threshold in seconds.");
            return;
        }

        var selected = GetSelectedEngineIndices();
        var selIds = TimelineGrid.SelectedItems.OfType<EventRowViewModel>().Select(r => r.EventId).ToList();

        RecordUndoState($"Clamp Delays ≤ {maxSec:0.##}s");
        var count = _timeline.ClampMaxDelays(selected, maxSec, includePartners: _settings.HideReleaseEvents);
        MarkDirty();
        RefreshTimelineView(selIds);
        SetStatus($"Clamped {count} long pause(s) to ≤ {maxSec:0.###}s.");
    }

    private void BtnApplyBatchJitter_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || _timeline.Count == 0) return;

        int? posPx = int.TryParse(BatchPosJitterBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? Math.Max(0, p) : null;
        double? timeSec = double.TryParse(BatchTimeJitterBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? Math.Max(0.0, t) : null;

        if (posPx is null && timeSec is null)
        {
            SetStatus("Enter valid Pos Jitter (px) or Time Jitter (s) values.");
            return;
        }

        var selected = GetSelectedEngineIndices();
        var selIds = TimelineGrid.SelectedItems.OfType<EventRowViewModel>().Select(r => r.EventId).ToList();

        RecordUndoState("Apply Batch Humanization");
        var count = _timeline.ApplyBatchJitter(selected, posPx, timeSec, includePartners: _settings.HideReleaseEvents);
        MarkDirty();
        RefreshTimelineView(selIds);
        SetStatus($"Applied humanization jitter to {count} event(s).");
    }

    // =========================================================================
    // Blueprint Graph & Node Inspector
    // =========================================================================

    private void BindBlueprintCanvas()
    {
        BlueprintCanvas.BindGraph(_blueprintGraph, _sensors);
    }

    private void RebuildBlueprintFromTimelineSections()
    {
        if (!IsEditableState()) return;

        RecordUndoState("Build Blueprint from Timeline");
        var sections = _timeline.GetSections();
        var primarySensor = _sensors.FirstOrDefault();
        _blueprintGraph = BlueprintGraph.CreateFromTimelineSections(sections, primarySensor);
        MarkDirty();
        BindBlueprintCanvas();
        PopulateSelectedBlueprintNodeInspector(BlueprintCanvas.SelectedNode);
        SetStatus($"Built Blueprint graph from {Math.Max(1, sections.Count)} timeline section(s).");
    }

    private void BtnPalettePickOcr_Click(object sender, RoutedEventArgs e)
    {
        PickAndSpawnNewOcrNode(BlueprintCanvas.GetDefaultCenterWorldPoint());
    }

    private void BtnPalettePickImage_Click(object sender, RoutedEventArgs e)
    {
        PickAndSpawnNewImageNode(BlueprintCanvas.GetDefaultCenterWorldPoint());
    }

    private void PickAndSpawnNewImageNode(Point worldPos)
    {
        if (!IsEditableState()) return;

        var picked = RunInteractiveScreenPicker(
            ScreenPickerMode.RegionBox,
            "Drag box tightly around the icon, button, or word image to match on screen (Esc to cancel)");
        if (picked is null)
        {
            return;
        }

        var templateFrame = Win32WindowInterop.CaptureScreenRegionBgra(picked.X, picked.Y, picked.Width, picked.Height);
        if (templateFrame is null)
        {
            SetStatus("Failed to capture template image from screen.");
            return;
        }

        RecordUndoState("Pick & Create Image Template Node");
        var vBounds = Win32WindowInterop.GetVirtualScreenBounds();
        var padX = Math.Max(220, picked.Width * 3);
        var padY = Math.Max(180, picked.Height * 3);
        var searchX = Math.Max(vBounds.Left, picked.X - padX);
        var searchY = Math.Max(vBounds.Top, picked.Y - padY);
        var searchRight = Math.Min(vBounds.Left + vBounds.Width, picked.X + picked.Width + padX);
        var searchBottom = Math.Min(vBounds.Top + vBounds.Height, picked.Y + picked.Height + padY);

        var imgCount = _sensors.Count(s => s.Kind == SensorKind.ImageTemplate) + 1;
        var sensor = new SensorDefinition
        {
            Kind = SensorKind.ImageTemplate,
            Name = $"Image Match #{imgCount}",
            Region = new ScreenRect(searchX, searchY, Math.Max(picked.Width, searchRight - searchX), Math.Max(picked.Height, searchBottom - searchY)),
            MatchConfidenceThreshold = 0.88
        };
        sensor.SetTemplateFrame(templateFrame.Value);
        _sensors.Add(sensor);

        var node = new BlueprintNode
        {
            Kind = BlueprintNodeKind.ReadSensor,
            SensorId = sensor.Id,
            Title = $"IMAGE: {sensor.Name}",
            X = Math.Round(worldPos.X, 0),
            Y = Math.Round(worldPos.Y, 0)
        };
        _blueprintGraph.Nodes.Add(node);

        MarkDirty();
        RefreshSensorsUi(sensor.Id);
        BindBlueprintCanvas();
        BlueprintCanvas.SelectNode(node.Id);
        TabInspectorProps.IsChecked = true;
        SetStatus($"Captured '{sensor.Name}' ({picked.Width}×{picked.Height} px) and added its node (Location pin outputs match coordinates).");
    }

    private void PickAndSpawnNewOcrNode(Point worldPos)
    {
        if (!IsEditableState()) return;

        var picked = RunInteractiveScreenPicker(
            ScreenPickerMode.RegionBox,
            "Drag bounding box over the screen text region for your new OCR Node (Esc to cancel)");
        if (picked is null)
        {
            return;
        }

        RecordUndoState("Pick & Create OCR Region Node");
        var ocrCount = _sensors.Count(s => s.Kind == SensorKind.OcrRegion) + 1;
        var sensor = new SensorDefinition
        {
            Kind = SensorKind.OcrRegion,
            Name = $"OCR Region #{ocrCount}",
            Region = new ScreenRect(picked.X, picked.Y, picked.Width, picked.Height)
        };
        _sensors.Add(sensor);

        var node = new BlueprintNode
        {
            Kind = BlueprintNodeKind.ReadSensor,
            SensorId = sensor.Id,
            Title = $"OCR: {sensor.Name}",
            X = Math.Round(worldPos.X, 0),
            Y = Math.Round(worldPos.Y, 0)
        };
        _blueprintGraph.Nodes.Add(node);

        MarkDirty();
        RefreshSensorsUi(sensor.Id);
        BindBlueprintCanvas();
        BlueprintCanvas.SelectNode(node.Id);
        TabInspectorProps.IsChecked = true;
        SetStatus($"Created '{sensor.Name}' ({picked.Width}×{picked.Height} px) and added its OCR node to the Blueprint graph.");
    }

    private void BtnPaletteSpawnNode_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || sender is not Button btn || btn.Tag is not string kindStr ||
            !Enum.TryParse<BlueprintNodeKind>(kindStr, out var kind))
        {
            return;
        }

        var created = BlueprintCanvas.SpawnNode(kind);
        if (created.Kind == BlueprintNodeKind.ReadSensor &&
            !created.SensorId.HasValue &&
            _sensors.Count > 0)
        {
            created.SensorId = _sensors[0].Id;
            BlueprintCanvas.RefreshVisuals();
            PopulateSelectedBlueprintNodeInspector(created);
        }
    }

    private void PopulateSelectedBlueprintNodeInspector(BlueprintNode? node)
    {
        if (!IsLoaded) return;

        if (node is null)
        {
            InspNoNodeHint.Visibility = Visibility.Visible;
            InspNodeFieldsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        InspNoNodeHint.Visibility = Visibility.Collapsed;
        InspNodeFieldsPanel.Visibility = Visibility.Visible;

        _suppressUiCallbacks = true;
        try
        {
            NodeTitleBox.Text = node.Title;

            // Populate Section choices
            var sectionChoices = new List<string> { "*All*" };
            foreach (var sec in _timeline.GetSections())
            {
                if (!sectionChoices.Contains(sec.Name, StringComparer.OrdinalIgnoreCase))
                {
                    sectionChoices.Add(sec.Name);
                }
            }
            if (!string.IsNullOrWhiteSpace(node.SectionName) && !sectionChoices.Contains(node.SectionName, StringComparer.OrdinalIgnoreCase))
            {
                sectionChoices.Add(node.SectionName);
            }
            NodeSectionCombo.ItemsSource = sectionChoices;
            NodeSectionCombo.SelectedItem = sectionChoices.FirstOrDefault(s => string.Equals(s, node.SectionName, StringComparison.OrdinalIgnoreCase)) ?? sectionChoices[0];

            // Populate Sensor choices (strictly for ReadSensor source nodes!)
            NodeSensorCombo.ItemsSource = null;
            NodeSensorCombo.ItemsSource = _sensors;
            NodeSensorCombo.SelectedValue = node.SensorId;

            // Relational Condition & Logic fields
            SelectComboByTag(NodeTextOpCombo, node.ConditionOperator.ToString());
            NodeExpectedTextBox.Text = node.ExpectedValue;
            NodeSecondaryTextBox.Text = node.SecondaryValue;
            NodeCaptureVarBox.Text = node.CaptureVariableName;

            SelectComboByTag(NodeNumOpCombo, node.ConditionOperator.ToString());
            NodeThresholdNumBox.Text = node.ThresholdNumber.ToString("0.###", CultureInfo.InvariantCulture);

            SelectComboByTag(NodeGateModeCombo, node.GateMode.ToString());

            NodeDefaultCondChk.IsChecked = node.DefaultCondition;
            NodeDurationBox.Text = node.DurationSeconds.ToString("0.00", CultureInfo.InvariantCulture);
            NodePollBox.Text = node.PollIntervalSeconds.ToString("0.00", CultureInfo.InvariantCulture);
            NodeLoopItersBox.Text = node.LoopIterations.ToString(CultureInfo.InvariantCulture);
            NodeClickXBox.Text = node.TargetX.ToString(CultureInfo.InvariantCulture);
            NodeClickYBox.Text = node.TargetY.ToString(CultureInfo.InvariantCulture);
            NodeOffsetXBox.Text = node.OffsetX.ToString(CultureInfo.InvariantCulture);
            NodeOffsetYBox.Text = node.OffsetY.ToString(CultureInfo.InvariantCulture);
            NodeMouseBtnBox.Text = node.MouseButton;
            NodeKeyBox.Text = node.KeyCode;

            NodeSectionGroup.Visibility = node.Kind == BlueprintNodeKind.RunSection ? Visibility.Visible : Visibility.Collapsed;
            NodeSensorGroup.Visibility = node.Kind == BlueprintNodeKind.ReadSensor ? Visibility.Visible : Visibility.Collapsed;

            var isTextRuleNode = node.Kind is BlueprintNodeKind.TextCondition or BlueprintNodeKind.SwitchText or BlueprintNodeKind.FindOcrText;
            NodeTextCondGroup.Visibility = isTextRuleNode ? Visibility.Visible : Visibility.Collapsed;
            NodeExpectedTextLabel.Text = node.Kind switch
            {
                BlueprintNodeKind.SwitchText => "Case 1 Text / Regex",
                BlueprintNodeKind.FindOcrText => "Word / Phrase to Locate",
                _ => "Expected Text / Regex"
            };
            NodeSwitchCase2SubGroup.Visibility = node.Kind == BlueprintNodeKind.SwitchText ? Visibility.Visible : Visibility.Collapsed;
            NodeCaptureVarSubGroup.Visibility = node.Kind is BlueprintNodeKind.TextCondition or BlueprintNodeKind.FindOcrText
                ? Visibility.Visible : Visibility.Collapsed;

            NodeNumberCondGroup.Visibility = node.Kind == BlueprintNodeKind.NumberCompare ? Visibility.Visible : Visibility.Collapsed;
            NodeLogicGateGroup.Visibility = node.Kind == BlueprintNodeKind.LogicGate ? Visibility.Visible : Visibility.Collapsed;
            NodeFallbackBoolGroup.Visibility = node.Kind == BlueprintNodeKind.Branch ? Visibility.Visible : Visibility.Collapsed;

            var usesDuration = node.Kind is BlueprintNodeKind.WaitDelay or BlueprintNodeKind.WaitUntilSensor or BlueprintNodeKind.ClickAction or BlueprintNodeKind.KeyAction;
            NodeDurationGroup.Visibility = usesDuration ? Visibility.Visible : Visibility.Collapsed;
            NodeDurationLabel.Text = node.Kind == BlueprintNodeKind.WaitUntilSensor ? "Timeout (s)" : "Delay / Duration (s)";

            NodePollGroup.Visibility = node.Kind == BlueprintNodeKind.WaitUntilSensor ? Visibility.Visible : Visibility.Collapsed;
            NodeLoopGroup.Visibility = node.Kind == BlueprintNodeKind.LoopCount ? Visibility.Visible : Visibility.Collapsed;
            NodeClickGroup.Visibility = node.Kind == BlueprintNodeKind.ClickAction ? Visibility.Visible : Visibility.Collapsed;
            NodeOffsetGroup.Visibility = node.Kind is BlueprintNodeKind.FindOcrText or BlueprintNodeKind.ClickAction
                ? Visibility.Visible : Visibility.Collapsed;
            NodeKeyGroup.Visibility = node.Kind == BlueprintNodeKind.KeyAction ? Visibility.Visible : Visibility.Collapsed;
            BtnDeleteBpNode.IsEnabled = node.Kind != BlueprintNodeKind.Start;
        }
        finally
        {
            _suppressUiCallbacks = false;
        }
    }

    private void NodeComboField_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiCallbacks) return;
        CommitSelectedBlueprintNodeFields();
    }

    private void NodeField_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiCallbacks) return;
        CommitSelectedBlueprintNodeFields();
    }

    private void CommitSelectedBlueprintNodeFields()
    {
        if (!IsEditableState()) return;
        var node = BlueprintCanvas.SelectedNode;
        if (node is null) return;

        RecordUndoState("Edit Blueprint Node");
        if (!string.IsNullOrWhiteSpace(NodeTitleBox.Text)) node.Title = NodeTitleBox.Text.Trim();
        node.DefaultCondition = NodeDefaultCondChk.IsChecked == true;

        if (node.Kind is BlueprintNodeKind.TextCondition or BlueprintNodeKind.SwitchText or BlueprintNodeKind.FindOcrText)
        {
            if (NodeTextOpCombo.SelectedItem is ComboBoxItem tOp &&
                Enum.TryParse<SensorComparisonOperator>(tOp.Tag?.ToString(), out var parsedTextOp))
            {
                node.ConditionOperator = parsedTextOp;
            }
            node.ExpectedValue = NodeExpectedTextBox.Text ?? string.Empty;
            node.SecondaryValue = NodeSecondaryTextBox.Text ?? string.Empty;
            node.CaptureVariableName = NodeCaptureVarBox.Text?.Trim() ?? string.Empty;
        }
        else if (node.Kind == BlueprintNodeKind.NumberCompare)
        {
            if (NodeNumOpCombo.SelectedItem is ComboBoxItem nOp &&
                Enum.TryParse<SensorComparisonOperator>(nOp.Tag?.ToString(), out var parsedNumOp))
            {
                node.ConditionOperator = parsedNumOp;
            }
            if (double.TryParse(NodeThresholdNumBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var thresh))
            {
                node.ThresholdNumber = thresh;
            }
        }
        else if (node.Kind == BlueprintNodeKind.LogicGate &&
                 NodeGateModeCombo.SelectedItem is ComboBoxItem gItem &&
                 Enum.TryParse<BlueprintLogicGateMode>(gItem.Tag?.ToString(), out var parsedGate))
        {
            if (node.GateMode != parsedGate)
            {
                node.GateMode = parsedGate;
                if (parsedGate == BlueprintLogicGateMode.Not)
                {
                    _blueprintGraph.DisconnectPin(node.Id, "b_in");
                }
            }
        }

        if (double.TryParse(NodeDurationBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var dur))
        {
            node.DurationSeconds = Math.Max(0.0, dur);
        }
        if (double.TryParse(NodePollBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var poll))
        {
            node.PollIntervalSeconds = Math.Clamp(poll, 0.02, 10.0);
        }
        if (int.TryParse(NodeLoopItersBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iters))
        {
            node.LoopIterations = Math.Max(0, iters);
        }
        if (int.TryParse(NodeClickXBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cx))
        {
            node.TargetX = cx;
        }
        if (int.TryParse(NodeClickYBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cy))
        {
            node.TargetY = cy;
        }
        if (int.TryParse(NodeOffsetXBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ox))
        {
            node.OffsetX = ox;
        }
        if (int.TryParse(NodeOffsetYBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var oy))
        {
            node.OffsetY = oy;
        }
        if (!string.IsNullOrWhiteSpace(NodeMouseBtnBox.Text))
        {
            node.MouseButton = NodeMouseBtnBox.Text.Trim().ToLowerInvariant();
        }
        if (!string.IsNullOrWhiteSpace(NodeKeyBox.Text))
        {
            node.KeyCode = KeyMacroEvent.NormalizeKeyCode(NodeKeyBox.Text);
        }

        MarkDirty();
        BlueprintCanvas.RefreshVisuals();
    }

    private void NodeSectionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiCallbacks || !IsEditableState()) return;
        var node = BlueprintCanvas.SelectedNode;
        if (node is null || NodeSectionCombo.SelectedItem is not string sec) return;

        RecordUndoState("Change Node Section");
        node.SectionName = sec;
        MarkDirty();
        BlueprintCanvas.RefreshVisuals();
    }

    private void NodeSensorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiCallbacks || !IsEditableState()) return;
        var node = BlueprintCanvas.SelectedNode;
        if (node is null || NodeSensorCombo.SelectedItem is not SensorDefinition s) return;

        RecordUndoState("Link Node Sensor");
        node.SensorId = s.Id;
        MarkDirty();
        BlueprintCanvas.RefreshVisuals();
    }

    private void BtnNodePickCoord_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;
        var node = BlueprintCanvas.SelectedNode;
        if (node is null) return;

        var picked = RunInteractiveScreenPicker(ScreenPickerMode.PointAndColor, $"Click target coordinate for '{node.Title}' (Esc to cancel)");
        if (picked is not null)
        {
            RecordUndoState("Pick Node Coordinate");
            node.TargetX = picked.X;
            node.TargetY = picked.Y;
            MarkDirty();
            PopulateSelectedBlueprintNodeInspector(node);
            BlueprintCanvas.RefreshVisuals();
        }
    }

    private void BtnDeleteBpNode_Click(object sender, RoutedEventArgs e) => BlueprintCanvas.DeleteSelectedNode();

    private void BtnJumpToSensorsTab_Click(object sender, RoutedEventArgs e)
    {
        TabInspectorSensors.IsChecked = true;
    }

    // =========================================================================
    // Sensor Suite Authoring & Live Test Preview
    // =========================================================================

    private void RefreshSensorsUi(Guid? selectSensorId = null)
    {
        _suppressUiCallbacks = true;
        try
        {
            SensorListCombo.ItemsSource = null;
            SensorListCombo.ItemsSource = _sensors;

            if (_sensors.Count == 0)
            {
                SensorListCombo.Visibility = Visibility.Collapsed;
                NoSensorsHintText.Visibility = Visibility.Visible;
                SensorEditorPanel.Visibility = Visibility.Collapsed;
                return;
            }

            SensorListCombo.Visibility = Visibility.Visible;
            NoSensorsHintText.Visibility = Visibility.Collapsed;
            SensorEditorPanel.Visibility = Visibility.Visible;

            var target = selectSensorId.HasValue
                ? _sensors.FirstOrDefault(s => s.Id == selectSensorId.Value) ?? _sensors[0]
                : (SensorListCombo.SelectedItem as SensorDefinition ?? _sensors[0]);

            SensorListCombo.SelectedItem = target;
            LoadSensorIntoEditorFields(target);
        }
        finally
        {
            _suppressUiCallbacks = false;
        }

        RefreshSpatialOverlayScene();
    }

    private void LoadSensorIntoEditorFields(SensorDefinition s)
    {
        SensorNameBox.Text = s.Name;
        SelectComboByTag(SensorKindCombo, s.Kind.ToString());

        SensorRectXBox.Text = s.Region.X.ToString(CultureInfo.InvariantCulture);
        SensorRectYBox.Text = s.Region.Y.ToString(CultureInfo.InvariantCulture);
        SensorRectWBox.Text = s.Region.Width.ToString(CultureInfo.InvariantCulture);
        SensorRectHBox.Text = s.Region.Height.ToString(CultureInfo.InvariantCulture);

        SelectComboByTag(SensorOcrPreCombo, s.OcrPreprocess.ToString());
        SensorConfidenceBox.Text = s.MatchConfidenceThreshold.ToString("0.00", CultureInfo.InvariantCulture);
        RefreshSensorTemplatePreview(s);

        SensorHexColorBox.Text = s.TargetHexColor;
        SensorToleranceBox.Text = s.ColorTolerance.ToString(CultureInfo.InvariantCulture);
        UpdateSensorHexSwatch(s.TargetHexColor);

        SensorFilePathBox.Text = s.FilePath;
        SelectComboByTag(SensorFileModeCombo, s.FileMode.ToString());
        SensorJsonPathBox.Text = s.JsonPath;

        SelectComboByTag(SensorOperatorCombo, s.Operator.ToString());
        SensorExpectedBox.Text = s.ExpectedValue;
        SensorCaptureVarBox.Text = s.CaptureVariableName;

        ApplySensorKindSubpanelVisibility(s.Kind, s.FileMode);
    }

    private void ApplySensorKindSubpanelVisibility(SensorKind kind, FileSensorReadMode fileMode)
    {
        SensorScreenRegionGroup.Visibility = kind is SensorKind.OcrRegion or SensorKind.PixelColor or SensorKind.ImageTemplate
            ? Visibility.Visible : Visibility.Collapsed;
        SensorOcrGroup.Visibility = kind == SensorKind.OcrRegion ? Visibility.Visible : Visibility.Collapsed;
        SensorImageGroup.Visibility = kind == SensorKind.ImageTemplate ? Visibility.Visible : Visibility.Collapsed;
        SensorPixelGroup.Visibility = kind == SensorKind.PixelColor ? Visibility.Visible : Visibility.Collapsed;
        SensorFileGroup.Visibility = kind == SensorKind.FileStream ? Visibility.Visible : Visibility.Collapsed;
        SensorJsonPathSubGroup.Visibility = kind == SensorKind.FileStream && fileMode == FileSensorReadMode.JsonPathQuery
            ? Visibility.Visible : Visibility.Collapsed;
        SensorComparisonGroup.Visibility = kind == SensorKind.FileStream && fileMode == FileSensorReadMode.TailNewLinesRegex
            ? Visibility.Visible : Visibility.Collapsed;

        BtnSensorPickRegionLabel.Text = kind switch
        {
            SensorKind.PixelColor => "Drag Pixel Sample Box...",
            SensorKind.ImageTemplate => "Drag Search Area Box...",
            _ => "Drag OCR Screen Region..."
        };
    }

    private void RefreshSensorTemplatePreview(SensorDefinition s)
    {
        var frame = s.GetDecodedTemplateFrame();
        if (frame is { Width: > 0, Height: > 0 } f)
        {
            var bmp = new WriteableBitmap(f.Width, f.Height, 96, 96, PixelFormats.Bgra32, null);
            bmp.WritePixels(new Int32Rect(0, 0, f.Width, f.Height), f.BgraPixels, f.Width * 4, 0);
            SensorTemplateThumbImage.Source = bmp;
            SensorTemplateSizeText.Text = $"Template: {f.Width} × {f.Height} px";
            SensorTemplateThumbBorder.Visibility = Visibility.Visible;
        }
        else
        {
            SensorTemplateThumbBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnCaptureSensorTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || SensorListCombo.SelectedItem is not SensorDefinition s) return;

        var picked = RunInteractiveScreenPicker(
            ScreenPickerMode.RegionBox,
            $"Drag tightly around the target image/icon for '{s.Name}' (Esc to cancel)");
        if (picked is null) return;

        var frame = Win32WindowInterop.CaptureScreenRegionBgra(picked.X, picked.Y, picked.Width, picked.Height);
        if (frame is null)
        {
            SetStatus("Failed to capture template image.");
            return;
        }

        RecordUndoState($"Capture Template for '{s.Name}'");
        s.SetTemplateFrame(frame.Value);

        // Expand search region if current region doesn't fit template
        if (s.Region.Width < frame.Value.Width || s.Region.Height < frame.Value.Height)
        {
            var v = Win32WindowInterop.GetVirtualScreenBounds();
            var sx = Math.Max(v.Left, picked.X - 200);
            var sy = Math.Max(v.Top, picked.Y - 160);
            var sr = Math.Min(v.Left + v.Width, picked.X + picked.Width + 200);
            var sb = Math.Min(v.Top + v.Height, picked.Y + picked.Height + 160);
            s.Region = new ScreenRect(sx, sy, Math.Max(picked.Width, sr - sx), Math.Max(picked.Height, sb - sy));
        }

        MarkDirty();
        RefreshSensorsUi(s.Id);
        BlueprintCanvas.RefreshVisuals();
        SetStatus($"Captured {picked.Width}×{picked.Height} px template for '{s.Name}'.");
    }

    private static void SelectComboByTag(ComboBox combo, string tagValue)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), tagValue, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void UpdateSensorHexSwatch(string hex)
    {
        if (SensorDefinition.TryParseHexColor(hex, out var rgb))
        {
            SensorColorPreviewBox.Background = new SolidColorBrush(Color.FromRgb(rgb.R, rgb.G, rgb.B));
        }
    }

    private void BtnAddSensor_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || sender is not Button btn || btn.Tag is not string kindStr ||
            !Enum.TryParse<SensorKind>(kindStr, out var kind))
        {
            return;
        }

        RecordUndoState($"Add {kind} Sensor");
        var sensor = new SensorDefinition
        {
            Kind = kind,
            Name = $"{kind} #{_sensors.Count + 1}",
            ExpectedValue = string.Empty
        };
        _sensors.Add(sensor);
        MarkDirty();
        RefreshSensorsUi(sensor.Id);
        PopulateSelectedBlueprintNodeInspector(BlueprintCanvas.SelectedNode);
        SetStatus($"Created sensor '{sensor.Name}'.");
    }

    private void BtnDeleteSensor_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || SensorListCombo.SelectedItem is not SensorDefinition s) return;

        RecordUndoState($"Delete Sensor '{s.Name}'");
        _sensors.Remove(s);
        foreach (var n in _blueprintGraph.Nodes.Where(n => n.SensorId == s.Id))
        {
            n.SensorId = null;
        }
        MarkDirty();
        SensorTestResultCard.Visibility = Visibility.Collapsed;
        RefreshSensorsUi();
        BlueprintCanvas.RefreshVisuals();
        PopulateSelectedBlueprintNodeInspector(BlueprintCanvas.SelectedNode);
    }

    private void SensorListCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiCallbacks || SensorListCombo.SelectedItem is not SensorDefinition s) return;

        _suppressUiCallbacks = true;
        try
        {
            LoadSensorIntoEditorFields(s);
            SensorTestResultCard.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _suppressUiCallbacks = false;
        }
        RefreshSpatialOverlayScene();
    }

    private void SensorKindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiCallbacks || SensorListCombo.SelectedItem is not SensorDefinition s ||
            SensorKindCombo.SelectedItem is not ComboBoxItem item ||
            !Enum.TryParse<SensorKind>(item.Tag?.ToString(), out var kind))
        {
            return;
        }

        RecordUndoState("Change Sensor Type");
        s.Kind = kind;
        ApplySensorKindSubpanelVisibility(s.Kind, s.FileMode);
        MarkDirty();
        RefreshSpatialOverlayScene();
    }

    private void SensorComboField_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiCallbacks) return;
        CommitSensorFieldsFromUi();
    }

    private void SensorField_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiCallbacks) return;
        CommitSensorFieldsFromUi();
    }

    private void CommitSensorFieldsFromUi()
    {
        if (!IsEditableState() || SensorListCombo.SelectedItem is not SensorDefinition s) return;

        if (!string.IsNullOrWhiteSpace(SensorNameBox.Text))
        {
            s.Name = SensorNameBox.Text.Trim();
        }

        var rx = int.TryParse(SensorRectXBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ? x : s.Region.X;
        var ry = int.TryParse(SensorRectYBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? y : s.Region.Y;
        var rw = int.TryParse(SensorRectWBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) ? Math.Max(1, w) : s.Region.Width;
        var rh = int.TryParse(SensorRectHBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? Math.Max(1, h) : s.Region.Height;
        s.Region = new ScreenRect(rx, ry, rw, rh);

        if (SensorOcrPreCombo.SelectedItem is ComboBoxItem preItem &&
            Enum.TryParse<OcrPreprocessMode>(preItem.Tag?.ToString(), out var pre))
        {
            s.OcrPreprocess = pre;
        }

        if (!string.IsNullOrWhiteSpace(SensorHexColorBox.Text))
        {
            s.TargetHexColor = SensorHexColorBox.Text.Trim();
            UpdateSensorHexSwatch(s.TargetHexColor);
        }

        if (int.TryParse(SensorToleranceBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tol))
        {
            s.ColorTolerance = Math.Clamp(tol, 0, 442);
        }

        if (double.TryParse(SensorConfidenceBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var conf))
        {
            s.MatchConfidenceThreshold = Math.Clamp(conf, 0.10, 1.00);
        }

        s.FilePath = SensorFilePathBox.Text?.Trim() ?? string.Empty;
        if (SensorFileModeCombo.SelectedItem is ComboBoxItem fmItem &&
            Enum.TryParse<FileSensorReadMode>(fmItem.Tag?.ToString(), out var fm))
        {
            s.FileMode = fm;
        }
        s.JsonPath = SensorJsonPathBox.Text?.Trim() ?? string.Empty;

        if (SensorOperatorCombo.SelectedItem is ComboBoxItem opItem &&
            Enum.TryParse<SensorComparisonOperator>(opItem.Tag?.ToString(), out var op))
        {
            s.Operator = op;
        }
        s.ExpectedValue = SensorExpectedBox.Text ?? string.Empty;
        s.CaptureVariableName = SensorCaptureVarBox.Text?.Trim() ?? string.Empty;

        ApplySensorKindSubpanelVisibility(s.Kind, s.FileMode);
        MarkDirty();
        SensorListCombo.Items.Refresh();
        BlueprintCanvas.RefreshVisuals();
        RefreshSpatialOverlayScene();
    }

    private void BtnSensorPickRegion_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || SensorListCombo.SelectedItem is not SensorDefinition s) return;

        var picked = RunInteractiveScreenPicker(ScreenPickerMode.RegionBox, $"Drag region box for sensor '{s.Name}' (Esc to cancel)");
        if (picked is not null)
        {
            RecordUndoState("Pick Sensor Region");
            s.Region = new ScreenRect(picked.X, picked.Y, picked.Width, picked.Height);
            MarkDirty();
            RefreshSensorsUi(s.Id);
            SetStatus($"Updated '{s.Name}' region to ({picked.X}, {picked.Y}) {picked.Width}×{picked.Height} px.");
        }
    }

    private void BtnSensorPickPixelColor_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || SensorListCombo.SelectedItem is not SensorDefinition s) return;

        var picked = RunInteractiveScreenPicker(ScreenPickerMode.PointAndColor, $"Click pixel to sample target color for '{s.Name}' (Esc to cancel)");
        if (picked is not null)
        {
            RecordUndoState("Sample Sensor Pixel Color");
            s.Region = new ScreenRect(picked.X, picked.Y, 3, 3);
            s.TargetHexColor = picked.SampledHexColor;
            MarkDirty();
            RefreshSensorsUi(s.Id);
            SetStatus($"Sampled {picked.SampledHexColor} at ({picked.X}, {picked.Y}) for '{s.Name}'.");
        }
    }

    private void BtnBrowseSensorFile_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || SensorListCombo.SelectedItem is not SensorDefinition s) return;

        var dlg = new OpenFileDialog
        {
            Title = "Select Watched Log, JSON, or Text File",
            Filter = "Log, JSON & Text Files (*.log;*.txt;*.json;*.csv)|*.log;*.txt;*.json;*.csv|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            s.FilePath = dlg.FileName;
            SensorFilePathBox.Text = dlg.FileName;
            MarkDirty();
        }
    }

    private async void BtnTestSensorLive_Click(object sender, RoutedEventArgs e)
    {
        CommitSensorFieldsFromUi();
        if (SensorListCombo.SelectedItem is not SensorDefinition s) return;

        BtnTestSensorLive.IsEnabled = false;
        try
        {
            var testCtx = new SensorRuntimeContext();
            var sample = await _sensorEvaluator.EvaluateAsync(s, testCtx);

            SensorTestResultCard.Visibility = Visibility.Visible;
            if (!sample.Succeeded)
            {
                SensorTestHeadline.Text = $"ERROR • {sample.ElapsedMs:0.0} ms";
                SensorTestHeadline.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
                SensorTestValueText.Text = sample.DiagnosticError ?? "Evaluation failed.";
                SensorPreviewImgBorder.Visibility = Visibility.Collapsed;
                return;
            }

            SensorTestHeadline.Text = $"{(sample.IsMatch ? "MATCH (TRUE)" : "NO MATCH (FALSE)")} • {sample.ElapsedMs:0.1} ms";
            SensorTestHeadline.Foreground = new SolidColorBrush(sample.IsMatch
                ? Color.FromRgb(0x34, 0xD3, 0x99)
                : Color.FromRgb(0xFB, 0xBF, 0x24));

            SensorTestValueText.Text = string.IsNullOrWhiteSpace(sample.RawText)
                ? "(Empty output)"
                : $"Read: \"{sample.RawText}\"";

            if (sample.CapturedFrame is { Width: > 0, Height: > 0 } frame)
            {
                var bmp = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);
                bmp.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.BgraPixels, frame.Width * 4, 0);
                SensorPreviewImage.Source = bmp;
                SensorPreviewImgBorder.Visibility = Visibility.Visible;
            }
            else
            {
                SensorPreviewImgBorder.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            BtnTestSensorLive.IsEnabled = true;
        }
    }

    // =========================================================================
    // Macro Library Sidebar & Recent Files
    // =========================================================================

    private void LibrarySearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded)
        {
            RefreshLibrarySidebar();
        }
    }

    private void RefreshLibrarySidebar()
    {
        if (LibraryListPanel is null) return;

        _library.PruneMissingFiles();
        PersistLibraryToSettings();

        LibraryListPanel.Children.Clear();
        var entries = _library.QueryEntries(LibrarySearchBox?.Text);

        // Rebuild File -> Open Recent menu too
        MenuRecentFiles.Items.Clear();
        if (_library.RecentFiles.Count == 0)
        {
            MenuRecentFiles.Items.Add(new MenuItem { Header = "(No recent macros)", IsEnabled = false });
        }
        else
        {
            foreach (var recPath in _library.RecentFiles)
            {
                var mi = new MenuItem { Header = Path.GetFileName(recPath), ToolTip = recPath };
                mi.Click += (_, _) => LoadMacroFromPath(recPath);
                MenuRecentFiles.Items.Add(mi);
            }
        }

        if (entries.Count == 0)
        {
            LibraryListPanel.Children.Add(new TextBlock
            {
                Text = "No saved macros found.\nSave a macro (Ctrl+S) or add a watched folder above.",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 12, 4, 4)
            });
            return;
        }

        foreach (var entry in entries)
        {
            var isCurrent = !string.IsNullOrWhiteSpace(_currentFilePath) &&
                            string.Equals(Path.GetFullPath(_currentFilePath), entry.FilePath, StringComparison.OrdinalIgnoreCase);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var pinBtn = new Button
            {
                Style = (Style)FindResource("NleIconButtonStyle"),
                Padding = new Thickness(4, 3, 4, 3),
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = entry.IsPinned ? "Unpin favorite" : "Pin to top",
                Content = new System.Windows.Shapes.Path
                {
                    Data = (Geometry)FindResource("IconStar"),
                    Width = 11,
                    Height = 11,
                    Stretch = Stretch.Uniform,
                    Fill = entry.IsPinned ? new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24)) : Brushes.Transparent,
                    Stroke = entry.IsPinned
                        ? new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24))
                        : new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
                    StrokeThickness = 1.5
                }
            };
            pinBtn.Click += (_, e) =>
            {
                _library.TogglePin(entry.FilePath);
                PersistLibraryToSettings();
                RefreshLibrarySidebar();
                e.Handled = true;
            };

            var infoStack = new StackPanel();
            var topRow = new StackPanel { Orientation = Orientation.Horizontal };
            topRow.Children.Add(new TextBlock
            {
                Text = entry.DisplayName,
                FontSize = 12,
                FontWeight = isCurrent ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = isCurrent
                    ? new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8))
                    : (Brush)FindResource("TextPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 138
            });

            if (entry.IsBlueprintMode)
            {
                topRow.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x0C, 0x3B, 0x2D)),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 0.5, 4, 0.5),
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "BP",
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 9.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))
                    }
                });
            }

            infoStack.Children.Add(topRow);
            infoStack.Children.Add(new TextBlock
            {
                Text = $"{entry.EventCount} evt • {entry.DurationSeconds:0.1}s",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 10.5,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(0, 1.5, 0, 0)
            });

            Grid.SetColumn(pinBtn, 0);
            Grid.SetColumn(infoStack, 1);
            grid.Children.Add(pinBtn);
            grid.Children.Add(infoStack);

            var card = new Border
            {
                Background = isCurrent
                    ? new SolidColorBrush(Color.FromRgb(0x16, 0x28, 0x3D))
                    : new SolidColorBrush(Color.FromRgb(0x14, 0x1A, 0x25)),
                BorderBrush = isCurrent
                    ? new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7))
                    : (Brush)FindResource("BorderBrushSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 5),
                Cursor = Cursors.Hand,
                ToolTip = entry.FilePath,
                Child = grid
            };

            card.MouseLeftButtonUp += (_, _) => LoadMacroFromPath(entry.FilePath);
            LibraryListPanel.Children.Add(card);
        }
    }

    private void BtnAddLibraryFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Add Watched Macro Library Folder"
        };

        if (dlg.ShowDialog(this) == true)
        {
            if (_library.AddLibraryFolder(dlg.FolderName))
            {
                PersistLibraryToSettings();
                RefreshLibrarySidebar();
                SetStatus($"Added library folder: {dlg.FolderName}");
            }
        }
    }

    private void PersistLibraryToSettings()
    {
        _settings.RecentFiles = [.. _library.RecentFiles];
        _settings.PinnedFiles = [.. _library.PinnedFiles];
        _settings.LibraryFolders = [.. _library.LibraryFolders];
        _settings.Save();
    }

    // =========================================================================
    // Clipboard, Editing & File Operations
    // =========================================================================

    private void TimelineContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        CtxPasteItem.IsEnabled = _clipboard.Count > 0 && IsEditableState();
    }

    private void MenuCut_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;
        var selected = GetSelectedEngineIndices();
        if (selected.Count == 0) return;

        RecordUndoState("Cut Events");
        _clipboard = _timeline.CutByEngineIndices(selected, smartCut: _settings.SmartDelete || _settings.HideReleaseEvents);
        MarkDirty();
        RefreshTimelineView();
        SetStatus($"Cut {_clipboard.Count} event(s) to clipboard.");
    }

    private void MenuCopy_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedEngineIndices();
        if (selected.Count == 0) return;

        _clipboard = _timeline.CopyByEngineIndices(selected, includeHiddenPartners: _settings.HideReleaseEvents);
        SetStatus($"Copied {_clipboard.Count} event(s) to clipboard.");
    }

    private void MenuPaste_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || _clipboard.Count == 0) return;

        var selected = GetSelectedEngineIndices();
        var anchor = selected.Count > 0 ? selected[^1] : -1;
        if (anchor >= 0 && _settings.HideReleaseEvents)
        {
            var partner = _timeline.FindPartnerReleaseIndex(anchor);
            if (partner > anchor) anchor = partner;
        }

        RecordUndoState("Paste Events");
        var pastedIds = _timeline.PasteAfterOrAtEnd(anchor, _clipboard);
        MarkDirty();
        RefreshTimelineView(pastedIds);
        SetStatus($"Pasted {pastedIds.Count} event(s).");
    }

    private void MenuDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;
        var selected = GetSelectedEngineIndices();
        if (selected.Count == 0) return;

        RecordUndoState("Duplicate Events");
        var duplicatedIds = _timeline.DuplicateByEngineIndices(selected, includeHiddenPartners: _settings.HideReleaseEvents);
        MarkDirty();
        RefreshTimelineView(duplicatedIds);
        SetStatus($"Duplicated {duplicatedIds.Count} event(s).");
    }

    private void MenuDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;

        if (_workspaceMode == MacroWorkspaceMode.Blueprint)
        {
            BlueprintCanvas.DeleteSelectedNode();
            return;
        }

        var selected = GetSelectedEngineIndices();
        if (selected.Count == 0) return;

        RecordUndoState("Delete Events");
        var count = _timeline.DeleteByEngineIndices(selected, smartDelete: _settings.SmartDelete);
        MarkDirty();
        RefreshTimelineView();
        SetStatus($"Deleted {count} event(s).");
    }

    private void MenuInsertFlag_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;
        if (_workspaceMode != MacroWorkspaceMode.Timeline) SetWorkspaceMode(MacroWorkspaceMode.Timeline);

        RecordUndoState("Insert Section Flag");
        var insertAt = GetInsertionEngineIndex(insertAfterSelection: false);
        var flag = new FlagEvent("--- NEW SECTION ---");
        _timeline.InsertAt(insertAt, flag);
        MarkDirty();
        RefreshTimelineView([flag.Id]);

        BeginEditInsertedRow(flag.Id, columnIndex: 3);
        SetStatus("Inserted section flag.");
    }

    private void MenuInsertWait_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;
        if (_workspaceMode != MacroWorkspaceMode.Timeline) SetWorkspaceMode(MacroWorkspaceMode.Timeline);

        RecordUndoState("Insert Wait Event");
        var insertAt = GetInsertionEngineIndex(insertAfterSelection: true);
        var wait = new WaitEvent(1.0);
        _timeline.InsertAt(insertAt, wait);
        MarkDirty();
        RefreshTimelineView([wait.Id]);

        BeginEditInsertedRow(wait.Id, columnIndex: 6);
        SetStatus("Inserted 1.0s Wait event.");
    }

    private void MenuInsertCursorClick_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;
        if (_workspaceMode != MacroWorkspaceMode.Timeline) SetWorkspaceMode(MacroWorkspaceMode.Timeline);

        RecordUndoState("Insert Click at Cursor");
        var (cx, cy) = _inputSimulator.GetCursorPosition();
        var insertAt = GetInsertionEngineIndex(insertAfterSelection: true);
        var press = new MousePressEvent(cx, cy, "left", 0.10);
        var release = new MouseReleaseEvent(cx, cy, "left", 0.05);

        _timeline.InsertAt(insertAt, press);
        _timeline.InsertAt(insertAt + 1, release);
        MarkDirty();
        RefreshTimelineView([press.Id, release.Id]);
        SetStatus($"Inserted Left Click pair at ({cx}, {cy}).");
    }

    private void BeginEditInsertedRow(Guid eventId, int columnIndex)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            var rowVm = _rows.FirstOrDefault(r => r.EventId == eventId);
            if (rowVm is null || columnIndex >= TimelineGrid.Columns.Count)
            {
                return;
            }

            TimelineGrid.SelectedItem = rowVm;
            TimelineGrid.CurrentCell = new DataGridCellInfo(rowVm, TimelineGrid.Columns[columnIndex]);
            TimelineGrid.Focus();
            TimelineGrid.BeginEdit();
        });
    }

    private void MenuClear_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || _timeline.Count == 0) return;

        if (ConfirmDialog.Ask(
            this,
            "Clear Timeline",
            $"Remove all {_timeline.Count} event(s) from the current timeline? (You can still Undo with Ctrl+Z.)",
            confirmLabel: "Clear All",
            isDestructive: true))
        {
            RecordUndoState("Clear Timeline");
            _timeline.Clear();
            _startEngineIndex = 0;
            MarkDirty();
            RefreshTimelineView();
            SetStatus("Timeline cleared.");
        }
    }

    private void BtnSetStartRow_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedEngineIndices();
        if (selected.Count == 0)
        {
            SetStatus("Select a row first to set the playback start line.");
            return;
        }

        _startEngineIndex = selected[0];
        RefreshTimelineView();
        SetStatus($"Playback will begin at Line {_startEngineIndex + 1} on Loop 1.");
    }

    private void MenuResetStartRow_Click(object sender, RoutedEventArgs e) => ResetStartLine();

    private void StartLineText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => ResetStartLine();

    private void ResetStartLine()
    {
        _startEngineIndex = 0;
        RefreshTimelineView();
        SetStatus("Playback start line reset to Line 1.");
    }

    private MacroDocument BuildCurrentMacroDocument()
    {
        // Only treat graph as active/extended if user added nodes beyond the empty Start stub or switched to Blueprint mode
        var hasMeaningfulGraph = _blueprintGraph.Nodes.Count > 1 || _blueprintGraph.Edges.Count > 0;
        return new MacroDocument
        {
            Mode = _workspaceMode,
            Events = _timeline.Events.Select(e => e.Clone()).ToList(),
            Sensors = _sensors.Select(s => s.Clone()).ToList(),
            Graph = hasMeaningfulGraph || _workspaceMode == MacroWorkspaceMode.Blueprint
                ? _blueprintGraph.Clone()
                : new BlueprintGraph()
        };
    }

    private void MenuNew_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || !ConfirmDiscardUnsavedChanges()) return;

        _timeline.Clear();
        _sensors.Clear();
        _blueprintGraph = new BlueprintGraph();
        _blueprintGraph.EnsureStartNode();
        _undoRedo.Clear();
        _currentFilePath = null;
        _isDirty = false;
        _startEngineIndex = 0;

        SetWorkspaceMode(MacroWorkspaceMode.Timeline);
        RefreshSensorsUi();
        BindBlueprintCanvas();
        RefreshTimelineView();
        RefreshLibrarySidebar();
        SetStatus("Started new macro workspace.");
    }

    private void MenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || !ConfirmDiscardUnsavedChanges()) return;

        var dlg = new OpenFileDialog
        {
            Title = "Open Macro JSON",
            InitialDirectory = Directory.Exists(AppSettings.DefaultMacroLibraryFolder) ? AppSettings.DefaultMacroLibraryFolder : string.Empty,
            Filter = "Macro JSON Files (*.json)|*.json|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            LoadMacroFromPath(dlg.FileName, skipDiscardCheck: true);
        }
    }

    private void LoadMacroFromPath(string filePath, bool skipDiscardCheck = false)
    {
        if (!IsEditableState()) return;
        if (!skipDiscardCheck && !ConfirmDiscardUnsavedChanges()) return;

        try
        {
            var doc = MacroSerializer.LoadDocumentFromFile(filePath);
            _timeline.Load(doc.Events);
            _sensors.Clear();
            _sensors.AddRange(doc.Sensors);
            _blueprintGraph = doc.Graph;
            _blueprintGraph.EnsureStartNode();

            _undoRedo.Clear();
            _currentFilePath = filePath;
            _isDirty = false;
            _startEngineIndex = 0;

            _library.RecordRecentFile(filePath);
            PersistLibraryToSettings();

            RefreshSensorsUi();
            BindBlueprintCanvas();
            SetWorkspaceMode(doc.Mode);
            RefreshTimelineView();
            RefreshLibrarySidebar();
            SetStatus($"Loaded '{Path.GetFileName(filePath)}' ({doc.Events.Count} event(s), {doc.Sensors.Count} sensor(s)).");
        }
        catch (Exception ex)
        {
            ConfirmDialog.Alert(this, "Load Error", $"Failed to load macro file:\n{ex.Message}");
        }
    }

    private void MenuSave_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentFilePath))
        {
            MenuSaveAs_Click(sender, e);
            return;
        }

        SaveToPath(_currentFilePath);
    }

    private void MenuSaveAs_Click(object sender, RoutedEventArgs e)
    {
        var defaultDir = Directory.Exists(AppSettings.DefaultMacroLibraryFolder) ? AppSettings.DefaultMacroLibraryFolder : string.Empty;
        var dlg = new SaveFileDialog
        {
            Title = "Save Macro JSON",
            InitialDirectory = string.IsNullOrWhiteSpace(_currentFilePath) ? defaultDir : (Path.GetDirectoryName(_currentFilePath) ?? defaultDir),
            Filter = "Macro JSON Files (*.json)|*.json|All Files (*.*)|*.*",
            FileName = string.IsNullOrWhiteSpace(_currentFilePath) ? "macro.json" : Path.GetFileName(_currentFilePath)
        };

        if (dlg.ShowDialog(this) == true)
        {
            SaveToPath(dlg.FileName);
        }
    }

    private void SaveToPath(string path)
    {
        try
        {
            TimelineGrid.CommitEdit(DataGridEditingUnit.Row, true);
            CommitSensorFieldsFromUi();

            var doc = BuildCurrentMacroDocument();
            MacroSerializer.SaveDocumentToFile(path, doc);

            _currentFilePath = path;
            _isDirty = false;
            _library.RecordRecentFile(path);
            PersistLibraryToSettings();

            UpdateWindowAndFileIndicators();
            RefreshLibrarySidebar();
            SetStatus($"Saved macro to {path}.");
        }
        catch (Exception ex)
        {
            ConfirmDialog.Alert(this, "Save Error", $"Failed to save macro file:\n{ex.Message}");
        }
    }

    private bool ConfirmDiscardUnsavedChanges()
    {
        var hasContent = _timeline.Count > 0 || _sensors.Count > 0 || _blueprintGraph.Nodes.Count > 1;
        if (!_isDirty || !hasContent)
        {
            return true;
        }

        return ConfirmDialog.Ask(
            this,
            "Unsaved Changes",
            "You have unsaved changes in the current macro workspace. Continue without saving?",
            confirmLabel: "Discard Changes",
            isDestructive: true);
    }

    // =========================================================================
    // Settings, Hotkeys, Chrome Buttons & Keyboard Shortcuts
    // =========================================================================

    private void MenuHotkeys_Click(object sender, RoutedEventArgs e) => OpenHotkeyDialog();

    private void HotkeySummary_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => OpenHotkeyDialog();

    private void OpenHotkeyDialog()
    {
        if (_recorder.IsRecording || IsAnyPlayerRunning)
        {
            return;
        }

        _hookService.SuppressHotkeys = true;
        try
        {
            var dlg = new HotkeyDialog(_hookService.RecordHotkey, _hookService.PlayHotkey)
            {
                Owner = this
            };

            if (dlg.ShowDialog() == true)
            {
                _hookService.RecordHotkey = dlg.ResultRecordHotkey;
                _hookService.PlayHotkey = dlg.ResultPlayHotkey;
                _recorder.ActiveRecordHotkey = dlg.ResultRecordHotkey;

                _settings.RecordHotkey = dlg.ResultRecordHotkey.ToDisplayString();
                _settings.PlayHotkey = dlg.ResultPlayHotkey.ToDisplayString();
                _settings.Save();

                UpdateHotkeyDisplays();
                SetStatus($"Updated hotkeys — Record: {_settings.RecordHotkey}, Play: {_settings.PlayHotkey}.");
            }
        }
        finally
        {
            _hookService.SuppressHotkeys = false;
        }
    }

    private void UpdateHotkeyDisplays()
    {
        var rec = _hookService.RecordHotkey.ToDisplayString();
        var play = _hookService.PlayHotkey.ToDisplayString();
        HotkeySummaryText.Text = $"Rec: {rec}  •  Play: {play}";
        EmptyStateSubText.Text = $"Press Record ({rec}), pick a screen click, or switch to Blueprint mode for conditional sensor graphs.";
    }

    private void MenuOpacity_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new TransparencyDialog(_settings.WindowOpacityPercent, pct =>
        {
            _settings.WindowOpacityPercent = pct;
            ApplyWindowOpacity(pct);
        })
        {
            Owner = this
        };

        dlg.ShowDialog();
        _settings.Save();
    }

    private void ApplyWindowOpacity(int percent)
    {
        Opacity = Math.Clamp(percent, 20, 100) / 100.0;
    }

    private void MenuSettingsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiCallbacks) return;

        _settings.AlwaysOnTop = MenuAlwaysOnTop.IsChecked;
        _settings.AutoGhostDuringPlayback = MenuAutoGhost.IsChecked;
        _settings.SyncCoordinates = MenuSyncCoords.IsChecked;
        _settings.SmartDelete = MenuSmartDelete.IsChecked;
        _settings.IgnoreOwnWindowClicks = MenuIgnoreOwnClicks.IsChecked;
        _settings.EnableCornerFailSafe = MenuCornerFailSafe.IsChecked;

        BtnTogglePin.IsChecked = _settings.AlwaysOnTop;
        ChkGhostOnPlay.IsChecked = _settings.AutoGhostDuringPlayback;
        if (_miniHud is not null) _miniHud.AutoGhostDuringPlayback = _settings.AutoGhostDuringPlayback;

        Topmost = _settings.AlwaysOnTop;
        _recorder.IgnoreOwnWindowClicks = _settings.IgnoreOwnWindowClicks;
        _player.EnableCornerFailSafe = _settings.EnableCornerFailSafe;
        _blueprintPlayer.EnableCornerFailSafe = _settings.EnableCornerFailSafe;

        _settings.Save();
        SetStatus("Preferences updated.");
    }

    private void ChkGhostOnPlay_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoGhostDuringPlayback = ChkGhostOnPlay.IsChecked == true;
        MenuAutoGhost.IsChecked = _settings.AutoGhostDuringPlayback;
        if (_miniHud is not null) _miniHud.AutoGhostDuringPlayback = _settings.AutoGhostDuringPlayback;
        _settings.Save();
    }

    private void MenuHideReleases_Click(object sender, RoutedEventArgs e)
    {
        _settings.HideReleaseEvents = MenuHideReleases.IsChecked;
        _settings.Save();
        RefreshTimelineView();
        SetStatus(_settings.HideReleaseEvents ? "Release events hidden." : "Showing all Press and Release events.");
    }

    private void ChkCaptureKeys_Click(object sender, RoutedEventArgs e)
    {
        _settings.CaptureKeys = ChkCaptureKeys.IsChecked == true;
        _settings.Save();
    }

    private void BtnRecord_Click(object sender, RoutedEventArgs e) => ToggleRecording();

    private void BtnPlay_Click(object sender, RoutedEventArgs e) => TogglePlayback();

    private void BtnLoopsMinus_Click(object sender, RoutedEventArgs e)
    {
        var next = Math.Max(0, ParseLoopsCount() - 1);
        LoopsBox.Text = next.ToString(CultureInfo.InvariantCulture);
    }

    private void BtnLoopsPlus_Click(object sender, RoutedEventArgs e)
    {
        var next = Math.Min(999999, ParseLoopsCount() + 1);
        LoopsBox.Text = next.ToString(CultureInfo.InvariantCulture);
    }

    private void LoopsBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded)
        {
            UpdateEstimates();
        }
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMaximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        // Prevent WindowChrome maximized edges from overflowing monitor bounds
        WindowRootBorder.Padding = WindowState == WindowState.Maximized
            ? new Thickness(7)
            : new Thickness(0);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox)
        {
            return;
        }

        var mods = Keyboard.Modifiers;

        if (mods == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.Z:
                    PerformUndo();
                    e.Handled = true;
                    break;
                case Key.Y:
                    PerformRedo();
                    e.Handled = true;
                    break;
                case Key.N:
                    MenuNew_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.O:
                    MenuOpen_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.S:
                    MenuSave_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.X:
                    MenuCut_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.C:
                    MenuCopy_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.V:
                    MenuPaste_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.D:
                    MenuDuplicate_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.G:
                    MenuInsertFlag_Click(sender, e);
                    e.Handled = true;
                    break;
                case Key.W:
                    MenuInsertWait_Click(sender, e);
                    e.Handled = true;
                    break;
            }
        }
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (e.Key == Key.S)
            {
                MenuSaveAs_Click(sender, e);
                e.Handled = true;
            }
            else if (e.Key == Key.Z)
            {
                PerformRedo();
                e.Handled = true;
            }
        }
        else if (mods == ModifierKeys.None && e.Key == Key.Delete)
        {
            MenuDelete_Click(sender, e);
            e.Handled = true;
        }
    }

    private bool IsEditableState() => !IsAnyPlayerRunning && !_recorder.IsRecording;

    private void MarkDirty()
    {
        _isDirty = true;
        UpdateWindowAndFileIndicators();
    }

    private void UpdateWindowAndFileIndicators()
    {
        var fileName = string.IsNullOrWhiteSpace(_currentFilePath)
            ? "Untitled.json"
            : Path.GetFileName(_currentFilePath);

        var dirtyMark = _isDirty ? "*" : string.Empty;
        HeaderFileText.Text = fileName;
        DirtyIndicatorDot.Visibility = _isDirty ? Visibility.Visible : Visibility.Collapsed;
        FilePathText.Text = $"{fileName}{dirtyMark}";
        Title = $"Macrout 3.1 — {fileName}{dirtyMark}";
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!ConfirmDiscardUnsavedChanges())
        {
            e.Cancel = true;
            return;
        }

        _telemetryTimer.Stop();
        _player.Stop();
        _blueprintPlayer.Stop();
        if (_recorder.IsRecording)
        {
            _recorder.Stop();
        }
        _inputSimulator.ReleaseAllHeldInputs();
        _hookService.Dispose();

        _miniHud?.Close();
        _spatialOverlay?.Close();
        _settings.Save();
    }
}
