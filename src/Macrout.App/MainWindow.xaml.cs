using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Macrout.App.Dialogs;
using Macrout.App.Services;
using Macrout.App.ViewModels;
using Macrout.Core.Engine;
using Macrout.Core.Input;
using Macrout.Core.Interop;
using Macrout.Core.Models;
using Macrout.Core.Serialization;
using Macrout.Core.Timeline;
using Microsoft.Win32;

namespace Macrout.App;

public partial class MainWindow : Window
{
    private const string DragPayloadFormat = "Macrout.EventIndices";

    private readonly AppSettings _settings;
    private readonly MacroTimeline _timeline = new();
    private readonly Win32InputSimulator _inputSimulator = new();
    private readonly Win32GlobalHookService _hookService = new();
    private readonly MacroRecorder _recorder = new();
    private readonly MacroPlayer _player;
    private readonly ObservableCollection<EventRowViewModel> _rows = [];
    private readonly DispatcherTimer _telemetryTimer;

    private List<MacroEvent> _clipboard = [];
    private string? _currentFilePath;
    private bool _isDirty;
    private int _startEngineIndex;
    private int _lastHighlightedVisibleRow = -1;
    private bool _isEditingCell;
    private Point? _dragStartPoint;
    private double _savedExpandedHeight = 700;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        _player = new MacroPlayer(_inputSimulator);

        TimelineGrid.ItemsSource = _rows;

        ApplySettingsToUiAndServices();
        WireEngineEvents();

        _telemetryTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _telemetryTimer.Tick += TelemetryTimer_Tick;
        _telemetryTimer.Start();

        _hookService.Start();
        RefreshTimelineView();
    }

    private void ApplySettingsToUiAndServices()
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

        MenuAlwaysOnTop.IsChecked = _settings.AlwaysOnTop;
        Topmost = _settings.AlwaysOnTop;

        MenuSyncCoords.IsChecked = _settings.SyncCoordinates;
        MenuSmartDelete.IsChecked = _settings.SmartDelete;
        MenuHideReleases.IsChecked = _settings.HideReleaseEvents;
        MenuIgnoreOwnClicks.IsChecked = _settings.IgnoreOwnWindowClicks;
        MenuCornerFailSafe.IsChecked = _settings.EnableCornerFailSafe;
        ChkCaptureKeys.IsChecked = _settings.CaptureKeys;

        ApplyWindowOpacity(_settings.WindowOpacityPercent);
        UpdateHotkeyDisplays();
    }

    private void WireEngineEvents()
    {
        _hookService.MouseButtonActivity += _recorder.HandleMouseHook;
        _hookService.KeyActivity += _recorder.HandleKeyHook;

        _hookService.RecordHotkeyPressed += () =>
            Dispatcher.BeginInvoke(ToggleRecording);

        _hookService.PlayHotkeyPressed += () =>
            Dispatcher.BeginInvoke(TogglePlayback);

        _player.ProgressChanged += progress =>
            Dispatcher.BeginInvoke(() => OnPlaybackProgress(progress));

        _player.PlaybackFinished += result =>
            Dispatcher.BeginInvoke(() => OnPlaybackFinished(result));
    }

    private void TelemetryTimer_Tick(object? sender, EventArgs e)
    {
        var (cx, cy) = _inputSimulator.GetCursorPosition();
        CursorPosText.Text = $"({cx}, {cy})";

        if (_recorder.IsRecording)
        {
            CountdownText.Text = $"Captured {_recorder.BufferedCount} event(s)...";
        }
    }

    // =========================================================================
    // Recording & Playback
    // =========================================================================

    private void ToggleRecording()
    {
        if (_player.IsPlaying)
        {
            return;
        }

        if (!_recorder.IsRecording)
        {
            _recorder.IgnoreOwnWindowClicks = _settings.IgnoreOwnWindowClicks;
            _recorder.ActiveRecordHotkey = _hookService.RecordHotkey;
            _recorder.Start(captureKeys: ChkCaptureKeys.IsChecked == true);

            SetTransportUiState(isRecording: true, isPlaying: false);
            SetStatus($"Recording started ({_hookService.RecordHotkey} to stop)...");
        }
        else
        {
            var captured = _recorder.Stop();
            if (captured.Count > 0)
            {
                _timeline.AddRange(captured);
                MarkDirty();
            }

            SetTransportUiState(isRecording: false, isPlaying: false);
            CountdownText.Text = string.Empty;
            RefreshTimelineView();
            SetStatus($"Recorded {captured.Count} new event(s).");
        }
    }

    private void TogglePlayback()
    {
        if (_recorder.IsRecording)
        {
            return;
        }

        if (!_player.IsPlaying)
        {
            if (_timeline.Count == 0)
            {
                SetStatus("Timeline is empty — record or load events before playing.");
                return;
            }

            TimelineGrid.CommitEdit(DataGridEditingUnit.Row, true);

            var loops = ParseLoopsCount();
            _player.EnableCornerFailSafe = _settings.EnableCornerFailSafe;
            SetTransportUiState(isRecording: false, isPlaying: true);
            SetStatus($"Playing macro from Line {_startEngineIndex + 1}...");

            _ = _player.StartAsync(_timeline.Events, loops: loops, startFromIndex: _startEngineIndex);
        }
        else
        {
            _player.Stop();
            SetStatus("Stopping playback...");
        }
    }

    private void OnPlaybackProgress(PlaybackProgress progress)
    {
        if (!progress.IsPlaying)
        {
            ClearActiveExecutionHighlight();
            return;
        }

        var visibleRow = _timeline.ResolveVisibleRowForEngineIndex(
            progress.ActiveEventIndex,
            showReleases: !_settings.HideReleaseEvents);

        UpdateActiveExecutionHighlight(visibleRow);

        var loopLabel = progress.TargetLoops == 0
            ? $"Loop {progress.CurrentLoop} / ∞"
            : $"Loop {progress.CurrentLoop} / {progress.TargetLoops}";

        var remLabel = progress.EstimatedRemainingSeconds.HasValue
            ? $"  •  ~{progress.EstimatedRemainingSeconds.Value:0.0}s left"
            : $"  •  {progress.TotalElapsedSeconds:0.0}s elapsed";

        CountdownText.Text = loopLabel + remLabel;
    }

    private void OnPlaybackFinished(PlaybackFinishedResult result)
    {
        ClearActiveExecutionHighlight();
        SetTransportUiState(isRecording: false, isPlaying: false);
        CountdownText.Text = string.Empty;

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
    }

    private void SetTransportUiState(bool isRecording, bool isPlaying)
    {
        var isIdle = !isRecording && !isPlaying;

        BtnRecord.Content = isRecording ? "■ Stop Rec" : "● Record";
        BtnRecord.IsEnabled = !isPlaying;

        BtnPlay.Content = isPlaying ? "■ Stop" : "▶ Play";
        BtnPlay.IsEnabled = !isRecording;

        BtnSetStart.IsEnabled = isIdle;
        BtnAddFlag.IsEnabled = isIdle;
        BtnAddWait.IsEnabled = isIdle;
        BtnDelete.IsEnabled = isIdle;
        BtnClear.IsEnabled = isIdle;
        ChkCaptureKeys.IsEnabled = isIdle;
        LoopsBox.IsEnabled = isIdle;
        TimelineGrid.IsReadOnly = !isIdle;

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
            StateBadgeText.Text = "▶ PLAYING";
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
    // Timeline Rendering & Coordinate/Timing Sync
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

        for (var i = 0; i < visibleEntries.Count; i++)
        {
            var entry = visibleEntries[i];
            var vm = new EventRowViewModel(
                engineIndex: entry.EngineIndex,
                lineNumber: entry.LineNumber,
                model: entry.Event,
                onCoordinateEdited: HandleRowCoordinateEdited,
                onTimingEdited: UpdateEstimates)
            {
                IsStartRow = (_startEngineIndex > 0 && i == startVisibleEntry)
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

    // =========================================================================
    // Safe Drag & Drop Reordering
    // =========================================================================

    private void TimelineGrid_BeginningEdit(object? sender, DataGridBeginningEditEventArgs e)
    {
        if (_player.IsPlaying || _recorder.IsRecording)
        {
            e.Cancel = true;
            return;
        }

        if (e.Row.Item is not EventRowViewModel vm)
        {
            e.Cancel = true;
            return;
        }

        var header = e.Column.Header?.ToString() ?? string.Empty;
        var allowed = header switch
        {
            "BUTTON / KEY / SECTION LABEL" => vm.CanEditTarget,
            "X" or "Y" => vm.CanEditCoordinates,
            "DELAY (s)" or "TIME JITTER (s)" => vm.CanEditDelay,
            "POS JITTER (px)" => vm.CanEditVariance,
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
        }
    }

    private void TimelineGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isEditingCell || _player.IsPlaying || _recorder.IsRecording)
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
            _player.IsPlaying ||
            _recorder.IsRecording ||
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
        DragDrop.DoDragDrop(TimelineGrid, data, DragDropEffects.Move);
    }

    private void TimelineGrid_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DragPayloadFormat) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void TimelineGrid_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragPayloadFormat) ||
            e.Data.GetData(DragPayloadFormat) is not List<int> sourceEngineIndices ||
            sourceEngineIndices.Count == 0 ||
            _rows.Count == 0)
        {
            return;
        }

        e.Handled = true;

        var targetRow = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        var targetVm = targetRow?.Item as EventRowViewModel ?? _rows[^1];

        var dropMenu = new ContextMenu();
        var aboveItem = new MenuItem { Header = $"Insert Above Line {targetVm.LineNumber}" };
        var belowItem = new MenuItem { Header = $"Insert Below Line {targetVm.LineNumber}" };
        var cancelItem = new MenuItem { Header = "Cancel" };

        aboveItem.Click += (_, _) => ExecuteSafeRowMove(sourceEngineIndices, targetVm.EngineIndex, InsertPosition.Above);
        belowItem.Click += (_, _) => ExecuteSafeRowMove(sourceEngineIndices, targetVm.EngineIndex, InsertPosition.Below);

        dropMenu.Items.Add(aboveItem);
        dropMenu.Items.Add(belowItem);
        dropMenu.Items.Add(new Separator { Background = (Brush)FindResource("BorderBrushDark") });
        dropMenu.Items.Add(cancelItem);

        dropMenu.PlacementTarget = TimelineGrid;
        dropMenu.IsOpen = true;
    }

    private void ExecuteSafeRowMove(List<int> sourceEngineIndices, int targetEngineIndex, InsertPosition position)
    {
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
    // Clipboard, Editing & File Operations
    // =========================================================================

    private void TimelineContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        CtxPasteItem.IsEnabled = _clipboard.Count > 0 && !_player.IsPlaying && !_recorder.IsRecording;
    }

    private void MenuCut_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;
        var selected = GetSelectedEngineIndices();
        if (selected.Count == 0) return;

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

        var duplicatedIds = _timeline.DuplicateByEngineIndices(selected, includeHiddenPartners: _settings.HideReleaseEvents);
        MarkDirty();
        RefreshTimelineView(duplicatedIds);
        SetStatus($"Duplicated {duplicatedIds.Count} event(s).");
    }

    private void MenuDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;
        var selected = GetSelectedEngineIndices();
        if (selected.Count == 0) return;

        var count = _timeline.DeleteByEngineIndices(selected, smartDelete: _settings.SmartDelete);
        MarkDirty();
        RefreshTimelineView();
        SetStatus($"Deleted {count} event(s).");
    }

    private void MenuInsertFlag_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState()) return;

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

        var confirm = MessageBox.Show(
            this,
            $"Clear all {_timeline.Count} event(s) from the timeline?",
            "Clear Timeline",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
        {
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
        SetStatus($"Playback will begin at Line {_startEngineIndex + 1} on the first loop.");
    }

    private void MenuResetStartRow_Click(object sender, RoutedEventArgs e) => ResetStartLine();

    private void StartLineText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => ResetStartLine();

    private void ResetStartLine()
    {
        _startEngineIndex = 0;
        RefreshTimelineView();
        SetStatus("Playback start line reset to Line 1.");
    }

    // =========================================================================
    // File Load / Save
    // =========================================================================

    private void MenuNew_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || !ConfirmDiscardUnsavedChanges()) return;

        _timeline.Clear();
        _currentFilePath = null;
        _isDirty = false;
        _startEngineIndex = 0;
        RefreshTimelineView();
        SetStatus("Started new macro timeline.");
    }

    private void MenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (!IsEditableState() || !ConfirmDiscardUnsavedChanges()) return;

        var dlg = new OpenFileDialog
        {
            Title = "Open Macro JSON",
            Filter = "Macro JSON Files (*.json)|*.json|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                var loaded = MacroSerializer.LoadFromFile(dlg.FileName);
                _timeline.Load(loaded);
                _currentFilePath = dlg.FileName;
                _isDirty = false;
                _startEngineIndex = 0;
                RefreshTimelineView();
                SetStatus($"Loaded {loaded.Count} event(s) from {Path.GetFileName(dlg.FileName)}.");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to load macro file:\n{ex.Message}", "Load Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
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
        var dlg = new SaveFileDialog
        {
            Title = "Save Macro JSON",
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
            MacroSerializer.SaveToFile(path, _timeline.Events);
            _currentFilePath = path;
            _isDirty = false;
            UpdateWindowAndFileIndicators();
            SetStatus($"Saved {_timeline.Count} event(s) to {path}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to save macro file:\n{ex.Message}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private bool ConfirmDiscardUnsavedChanges()
    {
        if (!_isDirty || _timeline.Count == 0)
        {
            return true;
        }

        var res = MessageBox.Show(
            this,
            "You have unsaved changes on the current timeline. Continue without saving?",
            "Unsaved Changes",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        return res == MessageBoxResult.Yes;
    }

    // =========================================================================
    // Settings, Hotkeys & Keyboard Shortcuts
    // =========================================================================

    private void MenuHotkeys_Click(object sender, RoutedEventArgs e) => OpenHotkeyDialog();

    private void HotkeySummary_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => OpenHotkeyDialog();

    private void OpenHotkeyDialog()
    {
        if (_recorder.IsRecording || _player.IsPlaying)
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
        EmptyStateSubText.Text = $"Press Record ({rec}), load a .json macro, or right-click to insert Flags & Waits.";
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
        _settings.AlwaysOnTop = MenuAlwaysOnTop.IsChecked;
        _settings.SyncCoordinates = MenuSyncCoords.IsChecked;
        _settings.SmartDelete = MenuSmartDelete.IsChecked;
        _settings.IgnoreOwnWindowClicks = MenuIgnoreOwnClicks.IsChecked;
        _settings.EnableCornerFailSafe = MenuCornerFailSafe.IsChecked;

        Topmost = _settings.AlwaysOnTop;
        _recorder.IgnoreOwnWindowClicks = _settings.IgnoreOwnWindowClicks;
        _player.EnableCornerFailSafe = _settings.EnableCornerFailSafe;

        _settings.Save();
        SetStatus("Preferences updated.");
    }

    private void MenuHideReleases_Click(object sender, RoutedEventArgs e)
    {
        _settings.HideReleaseEvents = MenuHideReleases.IsChecked;
        _settings.Save();
        RefreshTimelineView();
        SetStatus(_settings.HideReleaseEvents ? "Release events hidden." : "Showing all Press and Release events.");
    }

    private void MenuCompactView_Click(object sender, RoutedEventArgs e)
    {
        if (MenuCompactView.IsChecked)
        {
            _savedExpandedHeight = Height;
            Height = 360;
            SetStatus("Compact Overlay Mode enabled.");
        }
        else
        {
            Height = Math.Max(520, _savedExpandedHeight);
            SetStatus("Full NLE View restored.");
        }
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

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Do not hijack keys while typing inside a TextBox (inline cell editing or Loops box)
        if (e.OriginalSource is TextBox)
        {
            return;
        }

        var mods = Keyboard.Modifiers;

        if (mods == ModifierKeys.Control)
        {
            switch (e.Key)
            {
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
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.S)
        {
            MenuSaveAs_Click(sender, e);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.None && e.Key == Key.Delete)
        {
            MenuDelete_Click(sender, e);
            e.Handled = true;
        }
    }

    private bool IsEditableState() => !_player.IsPlaying && !_recorder.IsRecording;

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
        FilePathText.Text = $"{fileName}{dirtyMark}";
        Title = $"Macrout 3.0 — {fileName}{dirtyMark}";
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
        if (_recorder.IsRecording)
        {
            _recorder.Stop();
        }
        _inputSimulator.ReleaseAllHeldInputs();
        _hookService.Dispose();
        _settings.Save();
    }
}
