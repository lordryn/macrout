using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Macrout.Core.Input;
using Macrout.Core.Interop;

namespace Macrout.App.Dialogs;

public partial class HotkeyDialog : Window
{
    private enum CaptureTarget
    {
        None,
        Record,
        Play
    }

    private CaptureTarget _captureTarget = CaptureTarget.None;

    public HotkeyDialog(HotkeyBinding recordHotkey, HotkeyBinding playHotkey)
    {
        InitializeComponent();
        ResultRecordHotkey = recordHotkey;
        ResultPlayHotkey = playHotkey;
        RecordHotkeyBox.Text = recordHotkey.ToDisplayString();
        PlayHotkeyBox.Text = playHotkey.ToDisplayString();

        SourceInitialized += (_, _) =>
        {
            Win32WindowInterop.ApplyDarkChromeAndRoundedCorners(new WindowInteropHelper(this).Handle);
        };
    }

    public HotkeyBinding ResultRecordHotkey { get; private set; }

    public HotkeyBinding ResultPlayHotkey { get; private set; }

    private void BtnCaptureRecord_Click(object sender, RoutedEventArgs e)
    {
        _captureTarget = CaptureTarget.Record;
        BtnCaptureRecord.Content = "Press key...";
        BtnCapturePlay.Content = "Capture...";
        ValidationLabel.Text = "Listening for Recording shortcut (press Esc to cancel capture)...";
    }

    private void BtnCapturePlay_Click(object sender, RoutedEventArgs e)
    {
        _captureTarget = CaptureTarget.Play;
        BtnCapturePlay.Content = "Press key...";
        BtnCaptureRecord.Content = "Capture...";
        ValidationLabel.Text = "Listening for Playback shortcut (press Esc to cancel capture)...";
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_captureTarget == CaptureTarget.None)
        {
            return;
        }

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            EndCapture();
            ValidationLabel.Text = string.Empty;
            return;
        }

        // Ignore standalone modifier presses while waiting for the main trigger key
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        var vk = (ushort)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0)
        {
            return;
        }

        var mods = Keyboard.Modifiers;
        var binding = new HotkeyBinding(
            ctrl: mods.HasFlag(ModifierKeys.Control),
            alt: mods.HasFlag(ModifierKeys.Alt),
            shift: mods.HasFlag(ModifierKeys.Shift),
            win: mods.HasFlag(ModifierKeys.Windows),
            virtualKey: vk);

        if (_captureTarget == CaptureTarget.Record)
        {
            RecordHotkeyBox.Text = binding.ToDisplayString();
        }
        else if (_captureTarget == CaptureTarget.Play)
        {
            PlayHotkeyBox.Text = binding.ToDisplayString();
        }

        EndCapture();
        ValidationLabel.Text = string.Empty;
    }

    private void EndCapture()
    {
        _captureTarget = CaptureTarget.None;
        BtnCaptureRecord.Content = "Capture...";
        BtnCapturePlay.Content = "Capture...";
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        EndCapture();
        RecordHotkeyBox.Text = HotkeyBinding.DefaultRecord.ToDisplayString();
        PlayHotkeyBox.Text = HotkeyBinding.DefaultPlay.ToDisplayString();
        ValidationLabel.Text = string.Empty;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (!HotkeyBinding.TryParse(RecordHotkeyBox.Text, out var rec) || rec is null)
        {
            ValidationLabel.Text = "Invalid Recording hotkey. Example: Ctrl+Alt+R or F7.";
            return;
        }

        if (!HotkeyBinding.TryParse(PlayHotkeyBox.Text, out var play) || play is null)
        {
            ValidationLabel.Text = "Invalid Playback hotkey. Example: Ctrl+Alt+P or F8.";
            return;
        }

        if (rec.Equals(play))
        {
            ValidationLabel.Text = "Recording and Playback hotkeys must be different.";
            return;
        }

        ResultRecordHotkey = rec;
        ResultPlayHotkey = play;
        DialogResult = true;
    }
}
