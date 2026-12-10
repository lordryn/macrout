using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Macrout.Core.Interop;

namespace Macrout.App.Windows;

/// <summary>
/// Compact non-activating floating transport pill (WS_EX_NOACTIVATE) with automatic
/// click-through playback shielding (WS_EX_TRANSPARENT) so target applications never lose focus
/// or have clicks obstructed by the HUD.
/// </summary>
public partial class MiniHudWindow : Window
{
    private IntPtr _hwnd;
    private bool _isPlaying;
    private bool _autoGhostDuringPlayback = true;

    public MiniHudWindow()
    {
        InitializeComponent();
    }

    public event Action? RecordRequested;
    public event Action? PlayStopRequested;
    public event Action? ExpandRequested;
    public event Action<bool>? AutoGhostToggled;
    public event Action<double, double>? PositionChanged;

    public bool AutoGhostDuringPlayback
    {
        get => _autoGhostDuringPlayback;
        set
        {
            _autoGhostDuringPlayback = value;
            BtnHudGhost.IsChecked = value;
            ApplyEffectiveClickThrough();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var source = (HwndSource?)PresentationSource.FromVisual(this);
        if (source is not null)
        {
            _hwnd = source.Handle;
            Win32WindowInterop.ConfigureNoActivateOverlay(_hwnd, hideFromAltTab: true);
            source.AddHook(WndProc);
            ApplyEffectiveClickThrough();
        }
    }

    public void UpdateHudState(bool isRecording, bool isPlaying, string telemetrySummary, string stopHotkeyHint)
    {
        _isPlaying = isPlaying;

        BtnHudRecord.IsEnabled = !isPlaying;
        BtnHudPlay.IsEnabled = !isRecording;

        if (isRecording)
        {
            HudStateBadge.Background = new SolidColorBrush(Color.FromRgb(0x45, 0x12, 0x16));
            HudStateBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
            HudStateText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            HudStateText.Text = "● REC";
            HudRecordIcon.Data = (Geometry)FindResource("IconStop");
            HudPlayIcon.Data = (Geometry)FindResource("IconPlay");
        }
        else if (isPlaying)
        {
            HudStateBadge.Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x33, 0x4C));
            HudStateBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
            HudStateText.Foreground = new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC));
            HudStateText.Text = _autoGhostDuringPlayback ? "▶ GHOST" : "▶ PLAY";
            HudRecordIcon.Data = (Geometry)FindResource("IconRecord");
            HudPlayIcon.Data = (Geometry)FindResource("IconStop");
        }
        else
        {
            HudStateBadge.Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B));
            HudStateBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));
            HudStateText.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            HudStateText.Text = "READY";
            HudRecordIcon.Data = (Geometry)FindResource("IconRecord");
            HudPlayIcon.Data = (Geometry)FindResource("IconPlay");
        }

        HudTelemetryText.Text = isPlaying && _autoGhostDuringPlayback
            ? $"{telemetrySummary} [{stopHotkeyHint}]"
            : telemetrySummary;

        ApplyEffectiveClickThrough();
    }

    private void ApplyEffectiveClickThrough()
    {
        var clickThrough = _isPlaying && _autoGhostDuringPlayback;
        if (_hwnd != IntPtr.Zero)
        {
            Win32WindowInterop.SetClickThrough(_hwnd, clickThrough);
        }

        PillRoot.Opacity = clickThrough ? 0.68 : 1.0;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        return Win32WindowInterop.HandleNoActivateWndProc(msg, ref handled);
    }

    private void DragHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
                PositionChanged?.Invoke(Left, Top);
            }
            catch
            {
                // Ignore transient DragMove state exceptions
            }
        }
    }

    private void BtnHudRecord_Click(object sender, RoutedEventArgs e) => RecordRequested?.Invoke();

    private void BtnHudPlay_Click(object sender, RoutedEventArgs e) => PlayStopRequested?.Invoke();

    private void BtnHudGhost_Click(object sender, RoutedEventArgs e)
    {
        _autoGhostDuringPlayback = BtnHudGhost.IsChecked == true;
        AutoGhostToggled?.Invoke(_autoGhostDuringPlayback);
        ApplyEffectiveClickThrough();
    }

    private void BtnHudExpand_Click(object sender, RoutedEventArgs e) => ExpandRequested?.Invoke();
}
