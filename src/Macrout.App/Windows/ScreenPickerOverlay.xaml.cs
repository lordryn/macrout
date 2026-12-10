using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Macrout.Core.Interop;

namespace Macrout.App.Windows;

public enum ScreenPickerMode
{
    PointAndColor,
    RegionBox
}

public sealed record ScreenPickResult(
    int X,
    int Y,
    int Width,
    int Height,
    string SampledHexColor);

/// <summary>
/// Full-virtual-desktop interactive picker for capturing either a single (X, Y) coordinate + RGB color
/// or a rectangular ROI bounding box for OCR / Pixel sensors.
/// </summary>
public partial class ScreenPickerOverlay : Window
{
    private readonly ScreenPickerMode _mode;
    private Point? _dragStartDip;
    private (int X, int Y)? _dragStartPhys;
    private string _currentHex = "#000000";

    public ScreenPickerOverlay(ScreenPickerMode mode, string? customPrompt = null)
    {
        _mode = mode;
        InitializeComponent();

        PromptLabel.Text = customPrompt ?? (mode == ScreenPickerMode.RegionBox
            ? "Drag box over target region (Esc / Right-Click to cancel)"
            : "Click target coordinate & pixel color (Esc / Right-Click to cancel)");
    }

    public ScreenPickResult? Result { get; private set; }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32WindowInterop.PositionAcrossVirtualScreen(hwnd);
        Activate();
        Focus();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
    }

    private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        var dipPos = e.GetPosition(PickerCanvas);
        var phys = GetPhysicalPoint(dipPos);

        if (_mode == ScreenPickerMode.RegionBox && _dragStartDip.HasValue && _dragStartPhys.HasValue)
        {
            var left = Math.Min(_dragStartDip.Value.X, dipPos.X);
            var top = Math.Min(_dragStartDip.Value.Y, dipPos.Y);
            var w = Math.Max(1, Math.Abs(dipPos.X - _dragStartDip.Value.X));
            var h = Math.Max(1, Math.Abs(dipPos.Y - _dragStartDip.Value.Y));

            Canvas.SetLeft(SelectionRect, left);
            Canvas.SetTop(SelectionRect, top);
            SelectionRect.Width = w;
            SelectionRect.Height = h;
            SelectionRect.Visibility = Visibility.Visible;

            var pxLeft = Math.Min(_dragStartPhys.Value.X, phys.X);
            var pxTop = Math.Min(_dragStartPhys.Value.Y, phys.Y);
            var pxW = Math.Max(1, Math.Abs(phys.X - _dragStartPhys.Value.X));
            var pxH = Math.Max(1, Math.Abs(phys.Y - _dragStartPhys.Value.Y));
            ReadoutLabel.Text = $"({pxLeft}, {pxTop})  {pxW} × {pxH} px";
        }
        else
        {
            var (r, g, b) = Win32WindowInterop.SampleScreenPixelRgb(phys.X, phys.Y);
            _currentHex = $"#{r:X2}{g:X2}{b:X2}";
            ColorSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
            ReadoutLabel.Text = $"({phys.X}, {phys.Y}) • {_currentHex}";
        }

        var tipX = dipPos.X + 18;
        var tipY = dipPos.Y + 18;
        if (tipX + 270 > PickerCanvas.ActualWidth) tipX = Math.Max(6, dipPos.X - 275);
        if (tipY + 70 > PickerCanvas.ActualHeight) tipY = Math.Max(6, dipPos.Y - 75);
        Canvas.SetLeft(HudTooltip, tipX);
        Canvas.SetTop(HudTooltip, tipY);
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dipPos = e.GetPosition(PickerCanvas);
        var phys = GetPhysicalPoint(dipPos);

        if (_mode == ScreenPickerMode.PointAndColor)
        {
            var (r, g, b) = Win32WindowInterop.SampleScreenPixelRgb(phys.X, phys.Y);
            _currentHex = $"#{r:X2}{g:X2}{b:X2}";
            Result = new ScreenPickResult(phys.X, phys.Y, 1, 1, _currentHex);
            DialogResult = true;
            Close();
            return;
        }

        _dragStartDip = dipPos;
        _dragStartPhys = phys;
        CaptureMouse();
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_mode != ScreenPickerMode.RegionBox || !_dragStartPhys.HasValue)
        {
            return;
        }

        ReleaseMouseCapture();
        var dipPos = e.GetPosition(PickerCanvas);
        var phys = GetPhysicalPoint(dipPos);

        var left = Math.Min(_dragStartPhys.Value.X, phys.X);
        var top = Math.Min(_dragStartPhys.Value.Y, phys.Y);
        var width = Math.Max(4, Math.Abs(phys.X - _dragStartPhys.Value.X));
        var height = Math.Max(4, Math.Abs(phys.Y - _dragStartPhys.Value.Y));

        Result = new ScreenPickResult(left, top, width, height, _currentHex);
        DialogResult = true;
        Close();
    }

    private (int X, int Y) GetPhysicalPoint(Point dipPos)
    {
        try
        {
            var screenPt = PickerCanvas.PointToScreen(dipPos);
            return ((int)Math.Round(screenPt.X), (int)Math.Round(screenPt.Y));
        }
        catch
        {
            return ((int)Math.Round(dipPos.X), (int)Math.Round(dipPos.Y));
        }
    }
}
