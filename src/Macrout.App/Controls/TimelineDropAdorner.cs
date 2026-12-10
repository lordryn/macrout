using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace Macrout.App.Controls;

/// <summary>
/// Renders a crisp glowing cyan insertion indicator line + diamond pip over the timeline DataGrid
/// during drag-and-drop row reordering, eliminating modal Insert Above/Below popup menus.
/// </summary>
public sealed class TimelineDropAdorner : Adorner
{
    private static readonly Pen GlowPen;
    private static readonly Pen CoreLinePen;
    private static readonly Brush DiamondBrush;

    private double _yOffset;
    private double _width;

    static TimelineDropAdorner()
    {
        var glowBrush = new SolidColorBrush(Color.FromArgb(90, 0x38, 0xBD, 0xF8));
        glowBrush.Freeze();
        GlowPen = new Pen(glowBrush, 6.0);
        GlowPen.Freeze();

        var coreBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        coreBrush.Freeze();
        CoreLinePen = new Pen(coreBrush, 2.0);
        CoreLinePen.Freeze();

        DiamondBrush = coreBrush;
    }

    public TimelineDropAdorner(UIElement adornedElement) : base(adornedElement)
    {
        IsHitTestVisible = false;
    }

    public void UpdatePosition(double yOffset, double width)
    {
        if (Math.Abs(_yOffset - yOffset) > 0.5 || Math.Abs(_width - width) > 0.5)
        {
            _yOffset = yOffset;
            _width = width;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (_width <= 4)
        {
            return;
        }

        var start = new Point(6, _yOffset);
        var end = new Point(Math.Max(10, _width - 8), _yOffset);

        drawingContext.DrawLine(GlowPen, start, end);
        drawingContext.DrawLine(CoreLinePen, start, end);

        var diamond = new StreamGeometry();
        using (var ctx = diamond.Open())
        {
            ctx.BeginFigure(new Point(2, _yOffset), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(7, _yOffset - 4.5), isStroked: false, isSmoothJoin: false);
            ctx.LineTo(new Point(12, _yOffset), isStroked: false, isSmoothJoin: false);
            ctx.LineTo(new Point(7, _yOffset + 4.5), isStroked: false, isSmoothJoin: false);
        }
        diamond.Freeze();

        drawingContext.DrawGeometry(DiamondBrush, null, diamond);
    }
}
