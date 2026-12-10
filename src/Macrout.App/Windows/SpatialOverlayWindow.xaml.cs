using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Macrout.Core.Interop;
using Macrout.Core.Sensors;

namespace Macrout.App.Windows;

public readonly record struct SpatialReticlePoint(
    int EngineIndex,
    int LineNumber,
    int PhysicalX,
    int PhysicalY,
    int VariancePixels,
    bool IsSelected,
    bool IsActiveExecution,
    string Label);

public readonly record struct SpatialRegionBox(
    Guid SensorId,
    string Label,
    int PhysicalX,
    int PhysicalY,
    int PhysicalWidth,
    int PhysicalHeight,
    bool IsHighlighted);

/// <summary>
/// Full-virtual-desktop reticle and sensor ROI overlay.
/// Supports passive click-through preview mode (Locked) AND interactive on-screen drag/resize mode (Unlocked)
/// where empty transparent areas remain click-through while targets and ROI boxes can be dragged live.
/// </summary>
public partial class SpatialOverlayWindow : Window
{
    private IntPtr _hwnd;
    private bool _isUnlocked;
    private IReadOnlyList<SpatialReticlePoint> _lastReticles = [];
    private IReadOnlyList<SpatialRegionBox> _lastBoxes = [];

    public SpatialOverlayWindow()
    {
        InitializeComponent();
    }

    public event Action<int>? ReticleDragStarted;
    public event Action<int, int, int, bool>? ReticleMoved;
    public event Action<Guid>? SensorRegionDragStarted;
    public event Action<Guid, ScreenRect, bool>? SensorRegionChanged;
    public event Action? LockRequested;

    public bool IsUnlocked
    {
        get => _isUnlocked;
        set
        {
            if (_isUnlocked != value)
            {
                _isUnlocked = value;
                ApplyHitTestMode();
                RenderScene(_lastReticles, _lastBoxes);
            }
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
            ApplyHitTestMode();
            Win32WindowInterop.PositionAcrossVirtualScreen(_hwnd);
            source.AddHook(WndProc);
        }
    }

    private void ApplyHitTestMode()
    {
        IsHitTestVisible = _isUnlocked;
        OverlayCanvas.IsHitTestVisible = _isUnlocked;

        if (_hwnd != IntPtr.Zero)
        {
            Win32WindowInterop.SetClickThrough(_hwnd, enabled: !_isUnlocked);
        }
    }

    public void EnsureVirtualScreenCoverage()
    {
        if (_hwnd != IntPtr.Zero)
        {
            Win32WindowInterop.PositionAcrossVirtualScreen(_hwnd);
        }
    }

    public void RenderScene(
        IReadOnlyList<SpatialReticlePoint> reticles,
        IReadOnlyList<SpatialRegionBox>? sensorBoxes = null)
    {
        _lastReticles = reticles ?? [];
        _lastBoxes = sensorBoxes ?? [];

        OverlayCanvas.Children.Clear();
        if (!IsVisible || PresentationSource.FromVisual(this) is null)
        {
            return;
        }

        EnsureVirtualScreenCoverage();

        if (_isUnlocked)
        {
            DrawUnlockedBanner();
        }

        // 1. Sensor ROI boxes (draggable + corner-resizable when unlocked)
        foreach (var box in _lastBoxes)
        {
            DrawSensorBox(box);
        }

        if (_lastReticles.Count == 0)
        {
            return;
        }

        var dipPoints = new List<Point>(_lastReticles.Count);
        foreach (var r in _lastReticles)
        {
            dipPoints.Add(SafePointFromScreen(r.PhysicalX, r.PhysicalY));
        }

        // 2. Motion path lines between consecutive points
        var pathStroke = new SolidColorBrush(Color.FromArgb(120, 0x38, 0xBD, 0xF8));
        for (var i = 0; i < dipPoints.Count - 1; i++)
        {
            var p1 = dipPoints[i];
            var p2 = dipPoints[i + 1];
            if ((p2 - p1).Length < 4.0)
            {
                continue;
            }

            var line = new Line
            {
                X1 = p1.X,
                Y1 = p1.Y,
                X2 = p2.X,
                Y2 = p2.Y,
                Stroke = pathStroke,
                StrokeThickness = 1.4,
                StrokeDashArray = [4, 3],
                IsHitTestVisible = false
            };
            OverlayCanvas.Children.Add(line);
        }

        // 3. Jitter radius zones & numbered target reticles
        for (var i = 0; i < _lastReticles.Count; i++)
        {
            DrawReticle(_lastReticles[i], dipPoints[i]);
        }
    }

    private void DrawUnlockedBanner()
    {
        var primaryTopCenter = SafePointFromScreen((int)(SystemParameters.PrimaryScreenWidth / 2.0), 18);

        var lockBtn = new Button
        {
            Content = "Lock Overlays",
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(12, 0, 0, 0),
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Cursor = Cursors.Hand,
            Focusable = false,
            Background = new SolidColorBrush(Color.FromRgb(0x02, 0x84, 0xC7)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)),
            BorderThickness = new Thickness(1)
        };
        lockBtn.Click += (_, _) => LockRequested?.Invoke();

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new TextBlock
        {
            Text = "OVERLAY EDIT MODE • Drag click reticles or sensor boxes (drag corner grip to resize)",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24)),
            VerticalAlignment = VerticalAlignment.Center
        });
        row.Children.Add(lockBtn);

        var banner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(240, 0x0F, 0x17, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(14, 5, 10, 5),
            Child = row
        };

        banner.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(banner, Math.Max(12, primaryTopCenter.X - banner.DesiredSize.Width / 2.0));
        Canvas.SetTop(banner, Math.Max(8, primaryTopCenter.Y));
        OverlayCanvas.Children.Add(banner);
    }

    private void DrawSensorBox(SpatialRegionBox box)
    {
        var topLeft = SafePointFromScreen(box.PhysicalX, box.PhysicalY);
        var bottomRight = SafePointFromScreen(box.PhysicalX + Math.Max(1, box.PhysicalWidth), box.PhysicalY + Math.Max(1, box.PhysicalHeight));
        var w = Math.Max(12, bottomRight.X - topLeft.X);
        var h = Math.Max(12, bottomRight.Y - topLeft.Y);

        var strokeColor = _isUnlocked
            ? Color.FromRgb(0x34, 0xD3, 0x99)
            : (box.IsHighlighted ? Color.FromRgb(0x34, 0xD3, 0x99) : Color.FromArgb(190, 0x10, 0xB9, 0x81));

        // When locked (passive overlay), draw border 3px OUTSIDE the sensor ROI with transparent interior
        // so the overlay never tints or draws green dashes inside captured OCR / Image / Pixel frames!
        var outset = _isUnlocked ? 0.0 : 3.0;

        var rect = new Rectangle
        {
            Width = w + outset * 2,
            Height = h + outset * 2,
            Stroke = new SolidColorBrush(strokeColor),
            StrokeThickness = _isUnlocked || box.IsHighlighted ? 2.0 : 1.4,
            StrokeDashArray = _isUnlocked ? null : [4, 2],
            Fill = _isUnlocked
                ? new SolidColorBrush(Color.FromArgb(34, 0x10, 0xB9, 0x81))
                : null,
            Cursor = _isUnlocked ? Cursors.SizeAll : Cursors.Arrow,
            IsHitTestVisible = _isUnlocked
        };
        Canvas.SetLeft(rect, topLeft.X - outset);
        Canvas.SetTop(rect, topLeft.Y - outset);
        OverlayCanvas.Children.Add(rect);

        var (tagBorder, tagText) = CreateTagBadgeWithText(
            $"SENSOR: {box.Label} ({box.PhysicalWidth}×{box.PhysicalHeight})",
            Color.FromRgb(0x06, 0x4E, 0x3B),
            Color.FromRgb(0x6E, 0xE7, 0xB7));
        tagBorder.Cursor = _isUnlocked ? Cursors.SizeAll : Cursors.Arrow;
        tagBorder.IsHitTestVisible = _isUnlocked;

        Canvas.SetLeft(tagBorder, topLeft.X - outset);
        Canvas.SetTop(tagBorder, Math.Max(2, topLeft.Y - outset - 22));
        OverlayCanvas.Children.Add(tagBorder);

        if (!_isUnlocked)
        {
            return;
        }

        // Resize corner handle at bottom-right
        var resizeGrip = new Rectangle
        {
            Width = 12,
            Height = 12,
            Fill = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)),
            Stroke = new SolidColorBrush(Color.FromRgb(0x06, 0x4E, 0x3B)),
            StrokeThickness = 1.5,
            RadiusX = 2,
            RadiusY = 2,
            Cursor = Cursors.SizeNWSE,
            ToolTip = "Drag to resize sensor region"
        };
        Canvas.SetLeft(resizeGrip, topLeft.X + w - 6);
        Canvas.SetTop(resizeGrip, topLeft.Y + h - 6);
        OverlayCanvas.Children.Add(resizeGrip);

        // Move drag handlers (on box or header badge)
        Point? moveStartDip = null;
        double startLeft = 0, startTop = 0;
        bool undoRecorded = false;

        void BeginMove(UIElement capturer, MouseButtonEventArgs e)
        {
            moveStartDip = e.GetPosition(OverlayCanvas);
            startLeft = Canvas.GetLeft(rect);
            startTop = Canvas.GetTop(rect);
            undoRecorded = false;
            capturer.CaptureMouse();
            e.Handled = true;
        }

        void ContinueMove(UIElement capturer, MouseEventArgs e)
        {
            if (!moveStartDip.HasValue || !capturer.IsMouseCaptured) return;
            var cur = e.GetPosition(OverlayCanvas);
            var dx = cur.X - moveStartDip.Value.X;
            var dy = cur.Y - moveStartDip.Value.Y;

            if (!undoRecorded && (Math.Abs(dx) > 1 || Math.Abs(dy) > 1))
            {
                SensorRegionDragStarted?.Invoke(box.SensorId);
                undoRecorded = true;
            }

            var nl = startLeft + dx;
            var nt = startTop + dy;
            Canvas.SetLeft(rect, nl);
            Canvas.SetTop(rect, nt);
            Canvas.SetLeft(tagBorder, nl);
            Canvas.SetTop(tagBorder, Math.Max(2, nt - 21));
            Canvas.SetLeft(resizeGrip, nl + rect.Width - 6);
            Canvas.SetTop(resizeGrip, nt + rect.Height - 6);

            var physTL = SafePointToScreen(nl, nt);
            var physBR = SafePointToScreen(nl + rect.Width, nt + rect.Height);
            var pw = Math.Max(4, physBR.X - physTL.X);
            var ph = Math.Max(4, physBR.Y - physTL.Y);
            tagText.Text = $"SENSOR: {box.Label} ({physTL.X}, {physTL.Y} • {pw}×{ph})";
            SensorRegionChanged?.Invoke(box.SensorId, new ScreenRect(physTL.X, physTL.Y, pw, ph), false);
            e.Handled = true;
        }

        void EndMove(UIElement capturer, MouseButtonEventArgs e)
        {
            if (!moveStartDip.HasValue) return;
            moveStartDip = null;
            capturer.ReleaseMouseCapture();

            var nl = Canvas.GetLeft(rect);
            var nt = Canvas.GetTop(rect);
            var physTL = SafePointToScreen(nl, nt);
            var physBR = SafePointToScreen(nl + rect.Width, nt + rect.Height);
            var pw = Math.Max(4, physBR.X - physTL.X);
            var ph = Math.Max(4, physBR.Y - physTL.Y);
            SensorRegionChanged?.Invoke(box.SensorId, new ScreenRect(physTL.X, physTL.Y, pw, ph), true);
            e.Handled = true;
        }

        rect.MouseLeftButtonDown += (_, e) => BeginMove(rect, e);
        rect.MouseMove += (_, e) => ContinueMove(rect, e);
        rect.MouseLeftButtonUp += (_, e) => EndMove(rect, e);

        tagBorder.MouseLeftButtonDown += (_, e) => BeginMove(tagBorder, e);
        tagBorder.MouseMove += (_, e) => ContinueMove(tagBorder, e);
        tagBorder.MouseLeftButtonUp += (_, e) => EndMove(tagBorder, e);

        // Resize drag handlers
        Point? resizeStartDip = null;
        double initW = 0, initH = 0;
        bool resizeUndoRecorded = false;

        resizeGrip.MouseLeftButtonDown += (_, e) =>
        {
            resizeStartDip = e.GetPosition(OverlayCanvas);
            initW = rect.Width;
            initH = rect.Height;
            resizeUndoRecorded = false;
            resizeGrip.CaptureMouse();
            e.Handled = true;
        };

        resizeGrip.MouseMove += (_, e) =>
        {
            if (!resizeStartDip.HasValue || !resizeGrip.IsMouseCaptured) return;
            var cur = e.GetPosition(OverlayCanvas);
            var dw = cur.X - resizeStartDip.Value.X;
            var dh = cur.Y - resizeStartDip.Value.Y;

            if (!resizeUndoRecorded && (Math.Abs(dw) > 1 || Math.Abs(dh) > 1))
            {
                SensorRegionDragStarted?.Invoke(box.SensorId);
                resizeUndoRecorded = true;
            }

            var nw = Math.Max(12, initW + dw);
            var nh = Math.Max(12, initH + dh);
            rect.Width = nw;
            rect.Height = nh;

            var nl = Canvas.GetLeft(rect);
            var nt = Canvas.GetTop(rect);
            Canvas.SetLeft(resizeGrip, nl + nw - 6);
            Canvas.SetTop(resizeGrip, nt + nh - 6);

            var physTL = SafePointToScreen(nl, nt);
            var physBR = SafePointToScreen(nl + nw, nt + nh);
            var pw = Math.Max(4, physBR.X - physTL.X);
            var ph = Math.Max(4, physBR.Y - physTL.Y);
            tagText.Text = $"SENSOR: {box.Label} ({pw}×{ph})";
            SensorRegionChanged?.Invoke(box.SensorId, new ScreenRect(physTL.X, physTL.Y, pw, ph), false);
            e.Handled = true;
        };

        resizeGrip.MouseLeftButtonUp += (_, e) =>
        {
            if (!resizeStartDip.HasValue) return;
            resizeStartDip = null;
            resizeGrip.ReleaseMouseCapture();

            var nl = Canvas.GetLeft(rect);
            var nt = Canvas.GetTop(rect);
            var physTL = SafePointToScreen(nl, nt);
            var physBR = SafePointToScreen(nl + rect.Width, nt + rect.Height);
            var pw = Math.Max(4, physBR.X - physTL.X);
            var ph = Math.Max(4, physBR.Y - physTL.Y);
            SensorRegionChanged?.Invoke(box.SensorId, new ScreenRect(physTL.X, physTL.Y, pw, ph), true);
            e.Handled = true;
        };
    }

    private void DrawReticle(SpatialReticlePoint item, Point center)
    {
        Color mainColor;
        if (item.IsActiveExecution)
        {
            mainColor = Color.FromRgb(0x34, 0xD3, 0x99);
        }
        else if (item.IsSelected || _isUnlocked)
        {
            mainColor = Color.FromRgb(0xFB, 0xBF, 0x24);
        }
        else
        {
            mainColor = Color.FromRgb(0x38, 0xBD, 0xF8);
        }

        var brush = new SolidColorBrush(mainColor);

        if (item.VariancePixels > 0)
        {
            var jTopLeft = SafePointFromScreen(item.PhysicalX - item.VariancePixels, item.PhysicalY - item.VariancePixels);
            var jBottomRight = SafePointFromScreen(item.PhysicalX + item.VariancePixels, item.PhysicalY + item.VariancePixels);
            var jw = Math.Max(4, jBottomRight.X - jTopLeft.X);
            var jh = Math.Max(4, jBottomRight.Y - jTopLeft.Y);

            var jitterRect = new Rectangle
            {
                Width = jw,
                Height = jh,
                Stroke = new SolidColorBrush(Color.FromArgb(150, mainColor.R, mainColor.G, mainColor.B)),
                StrokeThickness = 1.0,
                StrokeDashArray = [2, 2],
                Fill = new SolidColorBrush(Color.FromArgb(24, mainColor.R, mainColor.G, mainColor.B)),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(jitterRect, jTopLeft.X);
            Canvas.SetTop(jitterRect, jTopLeft.Y);
            OverlayCanvas.Children.Add(jitterRect);
        }

        var ringRadius = _isUnlocked ? 13.0 : (item.IsActiveExecution ? 13.0 : (item.IsSelected ? 11.0 : 9.0));
        var ring = new Ellipse
        {
            Width = ringRadius * 2,
            Height = ringRadius * 2,
            Stroke = brush,
            StrokeThickness = _isUnlocked || item.IsActiveExecution || item.IsSelected ? 2.2 : 1.5,
            Fill = new SolidColorBrush(Color.FromArgb((byte)(_isUnlocked ? 85 : 32), mainColor.R, mainColor.G, mainColor.B)),
            Cursor = _isUnlocked ? Cursors.SizeAll : Cursors.Arrow,
            IsHitTestVisible = _isUnlocked,
            ToolTip = _isUnlocked ? $"Drag to move Line #{item.LineNumber} target" : null
        };
        Canvas.SetLeft(ring, center.X - ringRadius);
        Canvas.SetTop(ring, center.Y - ringRadius);
        OverlayCanvas.Children.Add(ring);

        var arm = ringRadius + 5;
        var l1 = new Line { X1 = center.X - arm, Y1 = center.Y, X2 = center.X - 3, Y2 = center.Y, Stroke = brush, StrokeThickness = 1.4, IsHitTestVisible = false };
        var l2 = new Line { X1 = center.X + 3, Y1 = center.Y, X2 = center.X + arm, Y2 = center.Y, Stroke = brush, StrokeThickness = 1.4, IsHitTestVisible = false };
        var l3 = new Line { X1 = center.X, Y1 = center.Y - arm, X2 = center.X, Y2 = center.Y - 3, Stroke = brush, StrokeThickness = 1.4, IsHitTestVisible = false };
        var l4 = new Line { X1 = center.X, Y1 = center.Y + 3, X2 = center.X, Y2 = center.Y + arm, Stroke = brush, StrokeThickness = 1.4, IsHitTestVisible = false };
        OverlayCanvas.Children.Add(l1);
        OverlayCanvas.Children.Add(l2);
        OverlayCanvas.Children.Add(l3);
        OverlayCanvas.Children.Add(l4);

        var labelBg = item.IsActiveExecution
            ? Color.FromRgb(0x06, 0x4E, 0x3B)
            : Color.FromRgb(0x0F, 0x17, 0x2A);

        var (badge, badgeText) = CreateTagBadgeWithText(
            $"#{item.LineNumber.ToString(CultureInfo.InvariantCulture)} {item.Label}",
            labelBg,
            mainColor);
        badge.Cursor = _isUnlocked ? Cursors.SizeAll : Cursors.Arrow;
        badge.IsHitTestVisible = _isUnlocked;

        Canvas.SetLeft(badge, center.X + ringRadius + 4);
        Canvas.SetTop(badge, center.Y - 10);
        OverlayCanvas.Children.Add(badge);

        if (!_isUnlocked)
        {
            return;
        }

        Point? dragStart = null;
        Point startCenter = center;
        bool undoRecorded = false;

        void BeginReticleDrag(UIElement capturer, MouseButtonEventArgs e)
        {
            dragStart = e.GetPosition(OverlayCanvas);
            startCenter = new Point(Canvas.GetLeft(ring) + ringRadius, Canvas.GetTop(ring) + ringRadius);
            undoRecorded = false;
            capturer.CaptureMouse();
            e.Handled = true;
        }

        void ContinueReticleDrag(UIElement capturer, MouseEventArgs e)
        {
            if (!dragStart.HasValue || !capturer.IsMouseCaptured) return;
            var cur = e.GetPosition(OverlayCanvas);
            var dx = cur.X - dragStart.Value.X;
            var dy = cur.Y - dragStart.Value.Y;

            if (!undoRecorded && (Math.Abs(dx) > 1 || Math.Abs(dy) > 1))
            {
                ReticleDragStarted?.Invoke(item.EngineIndex);
                undoRecorded = true;
            }

            var nc = new Point(startCenter.X + dx, startCenter.Y + dy);
            Canvas.SetLeft(ring, nc.X - ringRadius);
            Canvas.SetTop(ring, nc.Y - ringRadius);
            Canvas.SetLeft(badge, nc.X + ringRadius + 4);
            Canvas.SetTop(badge, nc.Y - 10);

            l1.X1 = nc.X - arm; l1.Y1 = nc.Y; l1.X2 = nc.X - 3; l1.Y2 = nc.Y;
            l2.X1 = nc.X + 3; l2.Y1 = nc.Y; l2.X2 = nc.X + arm; l2.Y2 = nc.Y;
            l3.X1 = nc.X; l3.Y1 = nc.Y - arm; l3.X2 = nc.X; l3.Y2 = nc.Y - 3;
            l4.X1 = nc.X; l4.Y1 = nc.Y + 3; l4.X2 = nc.X; l4.Y2 = nc.Y + arm;

            var phys = SafePointToScreen(nc.X, nc.Y);
            badgeText.Text = $"#{item.LineNumber} {item.Label} ({phys.X}, {phys.Y})";
            ReticleMoved?.Invoke(item.EngineIndex, phys.X, phys.Y, false);
            e.Handled = true;
        }

        void EndReticleDrag(UIElement capturer, MouseButtonEventArgs e)
        {
            if (!dragStart.HasValue) return;
            dragStart = null;
            capturer.ReleaseMouseCapture();

            var ncX = Canvas.GetLeft(ring) + ringRadius;
            var ncY = Canvas.GetTop(ring) + ringRadius;
            var phys = SafePointToScreen(ncX, ncY);
            ReticleMoved?.Invoke(item.EngineIndex, phys.X, phys.Y, true);
            e.Handled = true;
        }

        ring.MouseLeftButtonDown += (_, e) => BeginReticleDrag(ring, e);
        ring.MouseMove += (_, e) => ContinueReticleDrag(ring, e);
        ring.MouseLeftButtonUp += (_, e) => EndReticleDrag(ring, e);

        badge.MouseLeftButtonDown += (_, e) => BeginReticleDrag(badge, e);
        badge.MouseMove += (_, e) => ContinueReticleDrag(badge, e);
        badge.MouseLeftButtonUp += (_, e) => EndReticleDrag(badge, e);
    }

    private Point SafePointFromScreen(int physX, int physY)
    {
        try
        {
            return OverlayCanvas.PointFromScreen(new Point(physX, physY));
        }
        catch
        {
            return new Point(physX, physY);
        }
    }

    private (int X, int Y) SafePointToScreen(double dipX, double dipY)
    {
        try
        {
            var pt = OverlayCanvas.PointToScreen(new Point(dipX, dipY));
            return ((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
        }
        catch
        {
            return ((int)Math.Round(dipX), (int)Math.Round(dipY));
        }
    }

    private static (Border Badge, TextBlock Label) CreateTagBadgeWithText(string text, Color bg, Color fg)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(fg)
        };

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(232, bg.R, bg.G, bg.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(190, fg.R, fg.G, fg.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3.5),
            Padding = new Thickness(5, 1.5, 5, 1.5),
            Child = tb
        };

        return (border, tb);
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        Win32WindowInterop.HandleNoActivateWndProc(msg, ref handled);
}
