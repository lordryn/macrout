using System.Windows;
using System.Windows.Interop;
using Macrout.Core.Interop;

namespace Macrout.App.Dialogs;

public partial class TransparencyDialog : Window
{
    private readonly Action<int> _onOpacityChanged;
    private readonly bool _initialized;

    public TransparencyDialog(int currentPercent, Action<int> onOpacityChanged)
    {
        _onOpacityChanged = onOpacityChanged;
        InitializeComponent();
        OpacitySlider.Value = Math.Clamp(currentPercent, 20, 100);
        OpacityLabel.Text = $"Window Opacity: {(int)OpacitySlider.Value}%";
        _initialized = true;

        SourceInitialized += (_, _) =>
        {
            Win32WindowInterop.ApplyDarkChromeAndRoundedCorners(new WindowInteropHelper(this).Handle);
        };
    }

    public int SelectedPercent => (int)Math.Round(OpacitySlider.Value);

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OpacityLabel is null)
        {
            return;
        }

        var pct = (int)Math.Round(e.NewValue);
        OpacityLabel.Text = $"Window Opacity: {pct}%";
        if (_initialized)
        {
            _onOpacityChanged(pct);
        }
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        OpacitySlider.Value = 100;
    }

    private void BtnDone_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }
}
