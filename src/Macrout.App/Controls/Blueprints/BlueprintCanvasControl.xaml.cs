using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Macrout.Core.Blueprints;
using Macrout.Core.Sensors;

namespace Macrout.App.Controls.Blueprints;

public partial class BlueprintCanvasControl : UserControl
{
    private const double NodeWidth = 240.0;

    private BlueprintGraph _graph = new();
    private IReadOnlyList<SensorDefinition> _sensors = [];
    private readonly Dictionary<(Guid NodeId, string PinId), FrameworkElement> _pinSockets = [];
    private readonly Dictionary<Guid, Border> _nodeBorders = [];
    private readonly Dictionary<Guid, Path> _edgePaths = [];
    private readonly Dictionary<Guid, (bool IsMatch, string Summary)> _liveNodeBadges = [];

    private Guid? _selectedNodeId;
    private Guid? _activeExecNodeId;
    private Guid? _activeExecEdgeId;

    private bool _isPanning;
    private Point _panStartScreen;
    private Point _panStartOffset;
    private Point _rightDownScreen;

    private BlueprintNode? _draggingNode;
    private Point _nodeDragStartWorld;
    private Point _nodeInitialPos;
    private bool _nodeDragRecordedUndo;

    private (Guid NodeId, BlueprintPin Pin, Point StartWorld)? _draggingWire;
    private Path? _previewWirePath;

    public BlueprintCanvasControl()
    {
        InitializeComponent();
    }

    public event Action<BlueprintNode?>? SelectedNodeChanged;
    public event Action<string>? BeforeGraphMutated;
    public event Action? GraphMutated;
    public event Action? BuildFromTimelineRequested;
    public event Action<Point>? PickNewOcrNodeRequested;
    public event Action<Point>? PickNewImageNodeRequested;

    public BlueprintNode? SelectedNode =>
        _selectedNodeId.HasValue ? _graph.Nodes.FirstOrDefault(n => n.Id == _selectedNodeId.Value) : null;

    public void BindGraph(BlueprintGraph graph, IReadOnlyList<SensorDefinition> sensors)
    {
        _graph = graph ?? new BlueprintGraph();
        _sensors = sensors ?? [];
        _graph.EnsureStartNode();

        if (_selectedNodeId.HasValue && _graph.Nodes.All(n => n.Id != _selectedNodeId.Value))
        {
            _selectedNodeId = null;
        }

        RebuildCanvas();
    }

    public void RefreshVisuals()
    {
        RebuildCanvas();
    }

    public void ClearLiveTelemetry()
    {
        _activeExecNodeId = null;
        _activeExecEdgeId = null;
        _liveNodeBadges.Clear();
        UpdateActiveHighlightsOnly();
    }

    public void UpdateLiveExecution(
        Guid? activeNodeId,
        Guid? activeEdgeId,
        Guid? evaluatedSensorNodeId = null,
        SensorSample? sample = null)
    {
        _activeExecNodeId = activeNodeId;
        _activeExecEdgeId = activeEdgeId;

        var badgeTarget = evaluatedSensorNodeId ?? activeNodeId;
        if (badgeTarget.HasValue && sample is not null)
        {
            var rawVal = string.IsNullOrWhiteSpace(sample.RawText) ? "empty" : Truncate(sample.RawText, 20);
            var latencySuffix = sample.ElapsedMs > 0.05 ? $" ({sample.ElapsedMs:0}ms)" : string.Empty;
            var tag = sample.Succeeded
                ? $"{(sample.IsMatch ? "TRUE" : "FALSE")} • \"{rawVal}\"{latencySuffix}"
                : $"ERR: {Truncate(sample.DiagnosticError ?? "failed", 22)}";
            _liveNodeBadges[badgeTarget.Value] = (sample.Succeeded && sample.IsMatch, tag);
            RebuildCanvas();
            return;
        }

        UpdateActiveHighlightsOnly();
    }

    public void SelectNode(Guid? nodeId)
    {
        _selectedNodeId = nodeId;
        UpdateActiveHighlightsOnly();
        SelectedNodeChanged?.Invoke(SelectedNode);
    }

    private void RebuildCanvas()
    {
        NodesLayer.Children.Clear();
        WiresLayer.Children.Clear();
        _pinSockets.Clear();
        _nodeBorders.Clear();
        _edgePaths.Clear();

        foreach (var node in _graph.Nodes)
        {
            var card = BuildNodeCard(node);
            Canvas.SetLeft(card, node.X);
            Canvas.SetTop(card, node.Y);
            NodesLayer.Children.Add(card);
            _nodeBorders[node.Id] = card;
        }

        NodesLayer.UpdateLayout();
        RedrawAllWires();
        UpdateActiveHighlightsOnly();
    }

    private Border BuildNodeCard(BlueprintNode node)
    {
        var (hdrStart, hdrEnd) = GetCategoryColors(node);

        var rootStack = new StackPanel();

        // 1. Header Bar
        var headerBorder = new Border
        {
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            Padding = new Thickness(10, 6, 10, 6),
            Cursor = Cursors.SizeAll,
            Background = new LinearGradientBrush(hdrStart, hdrEnd, new Point(0, 0), new Point(1, 0))
        };

        var titleText = new TextBlock
        {
            Text = ResolveDisplayHeader(node),
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        headerBorder.Child = titleText;

        headerBorder.MouseLeftButtonDown += (s, e) =>
        {
            Focus();
            SelectNode(node.Id);
            _draggingNode = node;
            _nodeDragStartWorld = ScreenToWorld(e.GetPosition(ViewportRoot));
            _nodeInitialPos = new Point(node.X, node.Y);
            _nodeDragRecordedUndo = false;
            headerBorder.CaptureMouse();
            e.Handled = true;
        };

        headerBorder.MouseMove += (s, e) =>
        {
            if (_draggingNode == node && headerBorder.IsMouseCaptured)
            {
                var curWorld = ScreenToWorld(e.GetPosition(ViewportRoot));
                var dx = curWorld.X - _nodeDragStartWorld.X;
                var dy = curWorld.Y - _nodeDragStartWorld.Y;
                if (!_nodeDragRecordedUndo && (Math.Abs(dx) > 2 || Math.Abs(dy) > 2))
                {
                    BeforeGraphMutated?.Invoke("Move Blueprint Node");
                    _nodeDragRecordedUndo = true;
                }

                node.X = Math.Round(_nodeInitialPos.X + dx, 0);
                node.Y = Math.Round(_nodeInitialPos.Y + dy, 0);
                if (_nodeBorders.TryGetValue(node.Id, out var bd))
                {
                    Canvas.SetLeft(bd, node.X);
                    Canvas.SetTop(bd, node.Y);
                }
                RedrawAllWires();
                e.Handled = true;
            }
        };

        headerBorder.MouseLeftButtonUp += (s, e) =>
        {
            if (_draggingNode == node)
            {
                headerBorder.ReleaseMouseCapture();
                var mutated = _nodeDragRecordedUndo;
                _draggingNode = null;
                if (mutated)
                {
                    GraphMutated?.Invoke();
                }
                e.Handled = true;
            }
        };

        rootStack.Children.Add(headerBorder);

        // 2. Subtitle / Relational Rule Bar
        var subtitle = DescribeNodeSummary(node);
        if (!string.IsNullOrEmpty(subtitle))
        {
            rootStack.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x10, 0x15, 0x1F)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x3A)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(10, 4, 10, 4),
                Child = new TextBlock
                {
                    Text = subtitle,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xA5, 0xB4, 0xFC)),
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            });
        }

        // 3. Live Evaluation Badge
        if (_liveNodeBadges.TryGetValue(node.Id, out var liveInfo))
        {
            var bg = liveInfo.IsMatch ? Color.FromRgb(0x06, 0x4E, 0x3B) : Color.FromRgb(0x45, 0x12, 0x16);
            var fg = liveInfo.IsMatch ? Color.FromRgb(0x6E, 0xE7, 0xB7) : Color.FromRgb(0xFC, 0xA5, 0xA5);
            rootStack.Children.Add(new Border
            {
                Background = new SolidColorBrush(bg),
                Padding = new Thickness(10, 3, 10, 3),
                Child = new TextBlock
                {
                    Text = liveInfo.Summary,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(fg),
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            });
        }

        // 4. Input & Output Pins Grid
        var pinsGrid = new Grid { Margin = new Thickness(8, 7, 8, 8) };
        pinsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pinsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var inStack = new StackPanel();
        var outStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right };

        foreach (var pin in node.GetPins())
        {
            var pinRow = BuildPinRow(node, pin);
            if (pin.Direction == BlueprintPinDirection.Input)
            {
                inStack.Children.Add(pinRow);
            }
            else
            {
                outStack.Children.Add(pinRow);
            }
        }

        Grid.SetColumn(inStack, 0);
        Grid.SetColumn(outStack, 1);
        pinsGrid.Children.Add(inStack);
        pinsGrid.Children.Add(outStack);
        rootStack.Children.Add(pinsGrid);

        var cardBorder = new Border
        {
            Width = NodeWidth,
            Background = new SolidColorBrush(Color.FromArgb(242, 0x15, 0x1B, 0x26)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2B, 0x38, 0x4E)),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(7),
            Child = rootStack
        };

        cardBorder.MouseLeftButtonDown += (_, e) =>
        {
            Focus();
            SelectNode(node.Id);
            e.Handled = true;
        };

        return cardBorder;
    }

    private FrameworkElement BuildPinRow(BlueprintNode node, BlueprintPin pin)
    {
        var isConnected = _graph.Edges.Any(e =>
            (e.SourceNodeId == node.Id && e.SourcePinId == pin.Id) ||
            (e.TargetNodeId == node.Id && e.TargetPinId == pin.Id));

        var pinColor = GetPinColor(pin.PinType);
        var pinBrush = new SolidColorBrush(pinColor);

        FrameworkElement socketVisual;
        if (pin.PinType == BlueprintPinType.Exec)
        {
            socketVisual = new Polygon
            {
                Points = [new Point(0, 0), new Point(7, 0), new Point(12, 5.5), new Point(7, 11), new Point(0, 11)],
                Stroke = Brushes.White,
                StrokeThickness = 1.4,
                Fill = isConnected ? Brushes.White : new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else if (pin.PinType == BlueprintPinType.Point)
        {
            // Gold Diamond Socket for (X, Y) Coordinate Pins
            socketVisual = new Polygon
            {
                Points = [new Point(6, 0), new Point(12, 6), new Point(6, 12), new Point(0, 6)],
                Stroke = pinBrush,
                StrokeThickness = 1.6,
                Fill = isConnected ? pinBrush : new SolidColorBrush(Color.FromArgb(40, pinColor.R, pinColor.G, pinColor.B)),
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else
        {
            socketVisual = new Ellipse
            {
                Width = 11,
                Height = 11,
                Stroke = pinBrush,
                StrokeThickness = 1.6,
                Fill = isConnected ? pinBrush : new SolidColorBrush(Color.FromArgb(35, pinColor.R, pinColor.G, pinColor.B)),
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        var displayPinLabel = ResolvePinDisplayLabel(node, pin);

        var hitBox = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(3),
            Cursor = Cursors.Hand,
            ToolTip = $"{displayPinLabel} ({pin.PinType}) — Drag to connect or quick-spawn • Alt+Click to disconnect",
            Child = socketVisual
        };

        _pinSockets[(node.Id, pin.Id)] = hitBox;

        hitBox.MouseLeftButtonDown += (_, e) =>
        {
            Focus();
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
            {
                BeforeGraphMutated?.Invoke("Disconnect Blueprint Pin");
                if (_graph.DisconnectPin(node.Id, pin.Id) > 0)
                {
                    RebuildCanvas();
                    GraphMutated?.Invoke();
                }
                e.Handled = true;
                return;
            }

            var startPt = GetPinCenterInWorld(node.Id, pin.Id);
            _draggingWire = (node.Id, pin, startPt);
            CreatePreviewWire(pinColor, startPt, startPt, pin.Direction == BlueprintPinDirection.Output);
            ViewportRoot.CaptureMouse();
            e.Handled = true;
        };

        var label = new TextBlock
        {
            Text = displayPinLabel,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 96,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = pin.Direction == BlueprintPinDirection.Input ? new Thickness(4, 0, 0, 0) : new Thickness(0, 0, 4, 0)
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2.5, 0, 2.5),
            HorizontalAlignment = pin.Direction == BlueprintPinDirection.Input ? HorizontalAlignment.Left : HorizontalAlignment.Right
        };

        if (pin.Direction == BlueprintPinDirection.Input)
        {
            row.Children.Add(hitBox);
            row.Children.Add(label);
        }
        else
        {
            row.Children.Add(label);
            row.Children.Add(hitBox);
        }

        return row;
    }

    private static string ResolvePinDisplayLabel(BlueprintNode node, BlueprintPin pin)
    {
        if (node.Kind == BlueprintNodeKind.SwitchText)
        {
            if (pin.Id == "case1_out" && !string.IsNullOrWhiteSpace(node.ExpectedValue))
            {
                return $"\"{Truncate(node.ExpectedValue, 12)}\"";
            }
            if (pin.Id == "case2_out" && !string.IsNullOrWhiteSpace(node.SecondaryValue))
            {
                return $"\"{Truncate(node.SecondaryValue, 12)}\"";
            }
        }
        return pin.Label;
    }

    private void RedrawAllWires()
    {
        WiresLayer.Children.Clear();
        _edgePaths.Clear();

        foreach (var edge in _graph.Edges)
        {
            var srcNode = _graph.Nodes.FirstOrDefault(n => n.Id == edge.SourceNodeId);
            var srcPin = srcNode?.GetPins().FirstOrDefault(p => p.Id == edge.SourcePinId);
            if (srcNode is null || srcPin is null)
            {
                continue;
            }

            var p1 = GetPinCenterInWorld(edge.SourceNodeId, edge.SourcePinId);
            var p2 = GetPinCenterInWorld(edge.TargetNodeId, edge.TargetPinId);
            var color = GetPinColor(srcPin.PinType);
            var isActive = _activeExecEdgeId == edge.Id;

            var wirePath = new Path
            {
                Data = BuildBezierGeometry(p1, p2),
                Stroke = new SolidColorBrush(isActive
                    ? Color.FromRgb(0x38, 0xBD, 0xF8)
                    : Color.FromArgb(220, color.R, color.G, color.B)),
                StrokeThickness = isActive ? 3.2 : (srcPin.PinType == BlueprintPinType.Exec ? 2.3 : 2.0),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };

            WiresLayer.Children.Add(wirePath);
            _edgePaths[edge.Id] = wirePath;
        }
    }

    private void UpdateActiveHighlightsOnly()
    {
        foreach (var (nodeId, bd) in _nodeBorders)
        {
            if (_activeExecNodeId == nodeId)
            {
                bd.BorderBrush = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
                bd.BorderThickness = new Thickness(2.4);
            }
            else if (_selectedNodeId == nodeId)
            {
                bd.BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
                bd.BorderThickness = new Thickness(2.0);
            }
            else
            {
                bd.BorderBrush = new SolidColorBrush(Color.FromRgb(0x2B, 0x38, 0x4E));
                bd.BorderThickness = new Thickness(1.5);
            }
        }

        foreach (var (edgeId, path) in _edgePaths)
        {
            if (_activeExecEdgeId == edgeId)
            {
                path.Stroke = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
                path.StrokeThickness = 3.2;
            }
            else
            {
                var edge = _graph.Edges.FirstOrDefault(e => e.Id == edgeId);
                var srcNode = edge is not null ? _graph.Nodes.FirstOrDefault(n => n.Id == edge.SourceNodeId) : null;
                var srcPin = (edge is not null && srcNode is not null) ? srcNode.GetPins().FirstOrDefault(p => p.Id == edge.SourcePinId) : null;
                var col = GetPinColor(srcPin?.PinType ?? BlueprintPinType.Exec);
                path.Stroke = new SolidColorBrush(Color.FromArgb(220, col.R, col.G, col.B));
                path.StrokeThickness = srcPin?.PinType == BlueprintPinType.Exec ? 2.3 : 2.0;
            }
        }
    }

    private Point GetPinCenterInWorld(Guid nodeId, string pinId)
    {
        if (_pinSockets.TryGetValue((nodeId, pinId), out var socket) &&
            _nodeBorders.TryGetValue(nodeId, out var card))
        {
            try
            {
                var centerLocal = new Point(socket.ActualWidth / 2.0, socket.ActualHeight / 2.0);
                var inCard = socket.TranslatePoint(centerLocal, card);
                return new Point(Canvas.GetLeft(card) + inCard.X, Canvas.GetTop(card) + inCard.Y);
            }
            catch
            {
            }
        }

        var fallbackNode = _graph.Nodes.FirstOrDefault(n => n.Id == nodeId);
        return fallbackNode is not null ? new Point(fallbackNode.X + NodeWidth / 2, fallbackNode.Y + 30) : new Point(0, 0);
    }

    private static PathGeometry BuildBezierGeometry(Point fromOutput, Point toInput)
    {
        var dx = Math.Abs(toInput.X - fromOutput.X);
        var tangent = Math.Clamp(dx * 0.52, 48.0, 180.0);

        var c1 = new Point(fromOutput.X + tangent, fromOutput.Y);
        var c2 = new Point(toInput.X - tangent, toInput.Y);

        var fig = new PathFigure { StartPoint = fromOutput, IsClosed = false, IsFilled = false };
        fig.Segments.Add(new BezierSegment(c1, c2, toInput, isStroked: true));
        return new PathGeometry([fig]);
    }

    private void CreatePreviewWire(Color color, Point startWorld, Point currentWorld, bool fromOutput)
    {
        DragWireLayer.Children.Clear();
        var pOut = fromOutput ? startWorld : currentWorld;
        var pIn = fromOutput ? currentWorld : startWorld;

        _previewWirePath = new Path
        {
            Data = BuildBezierGeometry(pOut, pIn),
            Stroke = new SolidColorBrush(color),
            StrokeThickness = 2.2,
            StrokeDashArray = [3, 2]
        };
        DragWireLayer.Children.Add(_previewWirePath);
    }

    // =========================================================================
    // Viewport Pan, Zoom, Context-Aware Wire Drop & Per-OCR Spawning
    // =========================================================================

    private void Viewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var mousePos = e.GetPosition(ViewportRoot);
        var oldZoom = ZoomTransform.ScaleX;
        var factor = e.Delta > 0 ? 1.12 : (1.0 / 1.12);
        var newZoom = Math.Clamp(oldZoom * factor, 0.38, 1.85);

        if (Math.Abs(newZoom - oldZoom) < 0.001)
        {
            return;
        }

        var worldBeforeX = (mousePos.X - PanTransform.X) / oldZoom;
        var worldBeforeY = (mousePos.Y - PanTransform.Y) / oldZoom;

        ZoomTransform.ScaleX = newZoom;
        ZoomTransform.ScaleY = newZoom;
        PanTransform.X = mousePos.X - worldBeforeX * newZoom;
        PanTransform.Y = mousePos.Y - worldBeforeY * newZoom;

        ZoomReadoutText.Text = $"{(int)Math.Round(newZoom * 100)}%";
        e.Handled = true;
    }

    private void Viewport_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();

        if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            _isPanning = true;
            _panStartScreen = e.GetPosition(ViewportRoot);
            _rightDownScreen = _panStartScreen;
            _panStartOffset = new Point(PanTransform.X, PanTransform.Y);
            ViewportRoot.CaptureMouse();
            e.Handled = true;
        }
        else if (e.ChangedButton == MouseButton.Left && e.OriginalSource == ViewportRoot)
        {
            SelectNode(null);
        }
    }

    private void Viewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingWire.HasValue && _previewWirePath is not null)
        {
            var curWorld = ScreenToWorld(e.GetPosition(ViewportRoot));
            var fromOut = _draggingWire.Value.Pin.Direction == BlueprintPinDirection.Output;
            var pOut = fromOut ? _draggingWire.Value.StartWorld : curWorld;
            var pIn = fromOut ? curWorld : _draggingWire.Value.StartWorld;
            _previewWirePath.Data = BuildBezierGeometry(pOut, pIn);
            e.Handled = true;
            return;
        }

        if (_isPanning && ViewportRoot.IsMouseCaptured)
        {
            var cur = e.GetPosition(ViewportRoot);
            PanTransform.X = _panStartOffset.X + (cur.X - _panStartScreen.X);
            PanTransform.Y = _panStartOffset.Y + (cur.Y - _panStartScreen.Y);
            e.Handled = true;
        }
    }

    private void Viewport_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingWire.HasValue && e.ChangedButton == MouseButton.Left)
        {
            var drag = _draggingWire.Value;
            _draggingWire = null;
            _previewWirePath = null;
            DragWireLayer.Children.Clear();
            ViewportRoot.ReleaseMouseCapture();

            var dropWorld = ScreenToWorld(e.GetPosition(ViewportRoot));
            var targetPinHit = HitTestPinAtWorldPoint(dropWorld, drag.NodeId, drag.Pin);

            if (targetPinHit.HasValue)
            {
                var (otherNodeId, otherPin) = targetPinHit.Value;
                BeforeGraphMutated?.Invoke("Connect Blueprint Wire");

                BlueprintEdge? created = drag.Pin.Direction == BlueprintPinDirection.Output
                    ? _graph.ConnectPins(drag.NodeId, drag.Pin.Id, otherNodeId, otherPin.Id)
                    : _graph.ConnectPins(otherNodeId, otherPin.Id, drag.NodeId, drag.Pin.Id);

                if (created is not null)
                {
                    RebuildCanvas();
                    GraphMutated?.Invoke();
                }
            }
            else
            {
                // Unreal Blueprint workflow: releasing ANY pin (Exec, String, Number, Bool) on empty canvas
                // opens a context-filtered quick-spawn menu and auto-wires the matching pin!
                OpenSpawnContextMenu(dropWorld, draggedContext: (drag.NodeId, drag.Pin));
            }

            e.Handled = true;
            return;
        }

        if (_isPanning && (e.ChangedButton is MouseButton.Middle or MouseButton.Right))
        {
            _isPanning = false;
            ViewportRoot.ReleaseMouseCapture();

            var upPos = e.GetPosition(ViewportRoot);
            if (e.ChangedButton == MouseButton.Right && (upPos - _rightDownScreen).Length < 5.0)
            {
                OpenSpawnContextMenu(ScreenToWorld(upPos), draggedContext: null);
            }

            e.Handled = true;
        }
    }

    private (Guid NodeId, BlueprintPin Pin)? HitTestPinAtWorldPoint(Point worldPt, Guid ignoreNodeId, BlueprintPin draggedPin)
    {
        double bestDist = 22.0;
        (Guid, BlueprintPin)? best = null;

        foreach (var node in _graph.Nodes)
        {
            if (node.Id == ignoreNodeId) continue;

            foreach (var pin in node.GetPins())
            {
                if (pin.Direction == draggedPin.Direction || pin.PinType != draggedPin.PinType)
                {
                    continue;
                }

                var center = GetPinCenterInWorld(node.Id, pin.Id);
                var dist = (center - worldPt).Length;
                if (dist <= bestDist)
                {
                    bestDist = dist;
                    best = (node.Id, pin);
                }
            }
        }

        return best;
    }

    private void OpenSpawnContextMenu(Point spawnWorldPos, (Guid NodeId, BlueprintPin Pin)? draggedContext)
    {
        var menu = new ContextMenu();

        void AddItem(string label, BlueprintNodeKind kind, Action<BlueprintNode>? configure = null)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => SpawnNode(kind, spawnWorldPos, draggedContext, configure);
            menu.Items.Add(item);
        }

        void AddSep() => menu.Items.Add(new Separator { Background = (Brush)FindResource("BorderBrushDark") });

        // Context-filtered Unreal Blueprint menu when dragging from a specific pin!
        if (draggedContext is { } ctx)
        {
            if (ctx.Pin.Direction == BlueprintPinDirection.Output)
            {
                switch (ctx.Pin.PinType)
                {
                    case BlueprintPinType.String:
                        AddItem("Locate • Find OCR Text & Coordinates", BlueprintNodeKind.FindOcrText,
                            n => n.ExpectedValue = "file");
                        AddItem("Condition • Text Condition (Contains / Equals / Regex)", BlueprintNodeKind.TextCondition,
                            n => n.ExpectedValue = "Confirm");
                        AddItem("Flow • Switch on Text (Multi-Case Branch)", BlueprintNodeKind.SwitchText,
                            n => { n.ExpectedValue = "Confirm"; n.SecondaryValue = "Error"; });
                        break;

                    case BlueprintPinType.Point:
                        AddItem("Action • Mouse Click (at Found Coordinates)", BlueprintNodeKind.ClickAction);
                        break;

                    case BlueprintPinType.Number:
                        AddItem("Condition • Number Compare (>, >=, <, <=, ==)", BlueprintNodeKind.NumberCompare,
                            n => { n.ConditionOperator = SensorComparisonOperator.NumberGreaterThan; n.ThresholdNumber = 0; });
                        break;

                    case BlueprintPinType.Bool:
                        AddItem("Flow • Branch (If / Else)", BlueprintNodeKind.Branch);
                        AddItem("Flow • Wait Until Condition", BlueprintNodeKind.WaitUntilSensor);
                        AddSep();
                        AddItem("Logic • Boolean AND", BlueprintNodeKind.LogicGate, n => n.GateMode = BlueprintLogicGateMode.And);
                        AddItem("Logic • Boolean OR", BlueprintNodeKind.LogicGate, n => n.GateMode = BlueprintLogicGateMode.Or);
                        AddItem("Logic • Boolean NOT", BlueprintNodeKind.LogicGate, n => n.GateMode = BlueprintLogicGateMode.Not);
                        break;

                    case BlueprintPinType.Exec:
                        AddItem("Action • Run Timeline Section", BlueprintNodeKind.RunSection);
                        AddItem("Action • Mouse Click", BlueprintNodeKind.ClickAction);
                        AddItem("Action • Key Tap", BlueprintNodeKind.KeyAction);
                        AddItem("Action • Delay / Wait", BlueprintNodeKind.WaitDelay);
                        AddSep();
                        AddItem("Flow • Branch (If / Else)", BlueprintNodeKind.Branch);
                        AddItem("Flow • Wait Until Condition", BlueprintNodeKind.WaitUntilSensor);
                        AddItem("Flow • Switch on Text", BlueprintNodeKind.SwitchText,
                            n => { n.ExpectedValue = "Confirm"; n.SecondaryValue = "Error"; });
                        AddItem("Flow • Loop N Times", BlueprintNodeKind.LoopCount);
                        AddItem("Flow • Stop Macro", BlueprintNodeKind.StopMacro);
                        break;
                }
            }
            else
            {
                // Dragged backwards from an INPUT pin (e.g. Condition ● or Text ●)!
                switch (ctx.Pin.PinType)
                {
                    case BlueprintPinType.Bool:
                        AddItem("Locate • Find OCR Text & Coordinates", BlueprintNodeKind.FindOcrText, n => n.ExpectedValue = "file");
                        AddItem("Condition • Text Condition", BlueprintNodeKind.TextCondition, n => n.ExpectedValue = "Confirm");
                        AddItem("Condition • Number Compare", BlueprintNodeKind.NumberCompare);
                        AddItem("Logic • Boolean AND", BlueprintNodeKind.LogicGate, n => n.GateMode = BlueprintLogicGateMode.And);
                        AddItem("Logic • Boolean OR", BlueprintNodeKind.LogicGate, n => n.GateMode = BlueprintLogicGateMode.Or);
                        AddItem("Logic • Boolean NOT", BlueprintNodeKind.LogicGate, n => n.GateMode = BlueprintLogicGateMode.Not);
                        if (_sensors.Count > 0)
                        {
                            AddSep();
                            foreach (var s in _sensors)
                            {
                                var captured = s;
                                AddItem($"Sensor • {captured.Kind}: {captured.Name}", BlueprintNodeKind.ReadSensor,
                                    n => { n.SensorId = captured.Id; n.Title = $"{captured.Kind}: {captured.Name}"; });
                            }
                        }
                        break;

                    case BlueprintPinType.String or BlueprintPinType.Number:
                        foreach (var s in _sensors)
                        {
                            var captured = s;
                            AddItem($"Sensor • {captured.Kind}: {captured.Name}", BlueprintNodeKind.ReadSensor,
                                n => { n.SensorId = captured.Id; n.Title = $"{captured.Kind}: {captured.Name}"; });
                        }
                        var pickOcrItem = new MenuItem { Header = "+ Pick New OCR Screen Region..." };
                        pickOcrItem.Click += (_, _) => PickNewOcrNodeRequested?.Invoke(spawnWorldPos);
                        menu.Items.Add(pickOcrItem);
                        break;

                    case BlueprintPinType.Point:
                        AddItem("Locate • Find OCR Text & Coordinates", BlueprintNodeKind.FindOcrText, n => n.ExpectedValue = "file");
                        foreach (var s in _sensors.Where(x => x.Kind is SensorKind.ImageTemplate or SensorKind.OcrRegion or SensorKind.PixelColor))
                        {
                            var captured = s;
                            AddItem($"Sensor • {captured.Kind}: {captured.Name}", BlueprintNodeKind.ReadSensor,
                                n => { n.SensorId = captured.Id; n.Title = $"{captured.Kind}: {captured.Name}"; });
                        }
                        var pickImgItem = new MenuItem { Header = "+ Pick New Image Template on Screen..." };
                        pickImgItem.Click += (_, _) => PickNewImageNodeRequested?.Invoke(spawnWorldPos);
                        menu.Items.Add(pickImgItem);
                        break;
                }
            }

            if (menu.Items.Count > 0)
            {
                menu.PlacementTarget = ViewportRoot;
                menu.IsOpen = true;
            }
            return;
        }

        // Full Right-Click / + Add Node Menu: Specific OCR / Image / Pixel / File Sensors right at top!
        var pickNewOcr = new MenuItem { Header = "Sensor • + Pick New OCR Region on Screen..." };
        pickNewOcr.Click += (_, _) => PickNewOcrNodeRequested?.Invoke(spawnWorldPos);
        menu.Items.Add(pickNewOcr);

        var pickNewImg = new MenuItem { Header = "Sensor • + Pick New Image Template on Screen..." };
        pickNewImg.Click += (_, _) => PickNewImageNodeRequested?.Invoke(spawnWorldPos);
        menu.Items.Add(pickNewImg);

        foreach (var s in _sensors)
        {
            var captured = s;
            AddItem($"Sensor • {captured.Kind}: {captured.Name}", BlueprintNodeKind.ReadSensor,
                n => { n.SensorId = captured.Id; n.Title = $"{captured.Kind}: {captured.Name}"; });
        }

        AddSep();
        AddItem("Locate • Find OCR Text & Coordinates", BlueprintNodeKind.FindOcrText,
            n => n.ExpectedValue = "file");
        AddItem("Condition • Text Condition (Contains / Equals / Regex)", BlueprintNodeKind.TextCondition,
            n => n.ExpectedValue = "Confirm");
        AddItem("Condition • Number Compare (>, >=, <, <=, ==)", BlueprintNodeKind.NumberCompare,
            n => n.ConditionOperator = SensorComparisonOperator.NumberGreaterThan);
        AddItem("Logic • Boolean AND", BlueprintNodeKind.LogicGate, n => n.GateMode = BlueprintLogicGateMode.And);
        AddItem("Logic • Boolean OR", BlueprintNodeKind.LogicGate, n => n.GateMode = BlueprintLogicGateMode.Or);
        AddItem("Logic • Boolean NOT", BlueprintNodeKind.LogicGate, n => n.GateMode = BlueprintLogicGateMode.Not);

        AddSep();
        AddItem("Flow • Branch (If / Else)", BlueprintNodeKind.Branch);
        AddItem("Flow • Wait Until Condition", BlueprintNodeKind.WaitUntilSensor);
        AddItem("Flow • Switch on Text", BlueprintNodeKind.SwitchText,
            n => { n.ExpectedValue = "Confirm"; n.SecondaryValue = "Error"; });
        AddItem("Flow • Loop N Times", BlueprintNodeKind.LoopCount);
        AddItem("Flow • Stop Macro", BlueprintNodeKind.StopMacro);

        AddSep();
        AddItem("Action • Run Timeline Section", BlueprintNodeKind.RunSection);
        AddItem("Action • Mouse Click", BlueprintNodeKind.ClickAction);
        AddItem("Action • Key Tap", BlueprintNodeKind.KeyAction);
        AddItem("Action • Delay / Wait", BlueprintNodeKind.WaitDelay);

        menu.PlacementTarget = ViewportRoot;
        menu.IsOpen = true;
    }

    public BlueprintNode SpawnNode(
        BlueprintNodeKind kind,
        Point? worldPos = null,
        (Guid NodeId, BlueprintPin Pin)? draggedContext = null,
        Action<BlueprintNode>? configure = null)
    {
        BeforeGraphMutated?.Invoke($"Add {BlueprintNode.GetDefaultTitle(kind)} Node");

        var pt = worldPos ?? ScreenToWorld(new Point(
            Math.Max(220, ViewportRoot.ActualWidth * 0.42),
            Math.Max(140, ViewportRoot.ActualHeight * 0.38)));

        // Offset backwards slightly if spawned by dragging an INPUT pin leftward
        if (draggedContext is { Pin.Direction: BlueprintPinDirection.Input })
        {
            pt = new Point(pt.X - NodeWidth, pt.Y - 12);
        }

        var node = new BlueprintNode
        {
            Kind = kind,
            Title = BlueprintNode.GetDefaultTitle(kind),
            X = Math.Round(pt.X, 0),
            Y = Math.Round(pt.Y, 0)
        };

        if (kind == BlueprintNodeKind.NumberCompare)
        {
            node.ConditionOperator = SensorComparisonOperator.NumberGreaterThan;
        }

        configure?.Invoke(node);
        _graph.Nodes.Add(node);

        // Auto-wire first compatible opposite-direction pin!
        if (draggedContext is { } ctx)
        {
            var desiredDir = ctx.Pin.Direction == BlueprintPinDirection.Output
                ? BlueprintPinDirection.Input
                : BlueprintPinDirection.Output;

            var compatiblePin = node.GetPins().FirstOrDefault(p => p.Direction == desiredDir && p.PinType == ctx.Pin.PinType);
            if (compatiblePin is not null)
            {
                if (ctx.Pin.Direction == BlueprintPinDirection.Output)
                {
                    _graph.ConnectPins(ctx.NodeId, ctx.Pin.Id, node.Id, compatiblePin.Id);
                }
                else
                {
                    _graph.ConnectPins(node.Id, compatiblePin.Id, ctx.NodeId, ctx.Pin.Id);
                }
            }
        }

        _selectedNodeId = node.Id;
        RebuildCanvas();
        SelectedNodeChanged?.Invoke(node);
        GraphMutated?.Invoke();
        return node;
    }

    public void DeleteSelectedNode()
    {
        if (!_selectedNodeId.HasValue)
        {
            return;
        }

        var target = _graph.Nodes.FirstOrDefault(n => n.Id == _selectedNodeId.Value);
        if (target is null || target.Kind == BlueprintNodeKind.Start)
        {
            return;
        }

        BeforeGraphMutated?.Invoke($"Delete {target.Title}");
        _graph.RemoveNode(target.Id);
        _selectedNodeId = null;
        RebuildCanvas();
        SelectedNodeChanged?.Invoke(null);
        GraphMutated?.Invoke();
    }

    private void Control_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && _selectedNodeId.HasValue)
        {
            DeleteSelectedNode();
            e.Handled = true;
        }
    }

    private void BtnAddNode_Click(object sender, RoutedEventArgs e)
    {
        var centerWorld = ScreenToWorld(new Point(
            Math.Max(260, ViewportRoot.ActualWidth * 0.45),
            Math.Max(160, ViewportRoot.ActualHeight * 0.42)));
        OpenSpawnContextMenu(centerWorld, draggedContext: null);
    }

    private void BtnPickNewOcrNode_Click(object sender, RoutedEventArgs e)
    {
        var centerWorld = ScreenToWorld(new Point(
            Math.Max(200, ViewportRoot.ActualWidth * 0.35),
            Math.Max(180, ViewportRoot.ActualHeight * 0.45)));
        PickNewOcrNodeRequested?.Invoke(centerWorld);
    }

    private void BtnPickNewImageNode_Click(object sender, RoutedEventArgs e)
    {
        var centerWorld = ScreenToWorld(new Point(
            Math.Max(200, ViewportRoot.ActualWidth * 0.35),
            Math.Max(180, ViewportRoot.ActualHeight * 0.45)));
        PickNewImageNodeRequested?.Invoke(centerWorld);
    }

    private void BtnBuildFromTimeline_Click(object sender, RoutedEventArgs e) =>
        BuildFromTimelineRequested?.Invoke();

    private void BtnResetView_Click(object sender, RoutedEventArgs e)
    {
        ZoomTransform.ScaleX = 1.0;
        ZoomTransform.ScaleY = 1.0;
        PanTransform.X = 0;
        PanTransform.Y = 0;
        ZoomReadoutText.Text = "100%";
    }

    public Point GetDefaultCenterWorldPoint() => ScreenToWorld(new Point(
        Math.Max(240, ViewportRoot.ActualWidth * 0.42),
        Math.Max(150, ViewportRoot.ActualHeight * 0.40)));

    private Point ScreenToWorld(Point viewportPt) => new(
        (viewportPt.X - PanTransform.X) / ZoomTransform.ScaleX,
        (viewportPt.Y - PanTransform.Y) / ZoomTransform.ScaleY);

    private string ResolveDisplayHeader(BlueprintNode node)
    {
        if (node.Kind == BlueprintNodeKind.ReadSensor && node.SensorId.HasValue)
        {
            var s = _sensors.FirstOrDefault(x => x.Id == node.SensorId.Value);
            if (s is not null)
            {
                var prefix = s.Kind switch
                {
                    SensorKind.OcrRegion => "OCR",
                    SensorKind.ImageTemplate => "IMAGE",
                    SensorKind.PixelColor => "PIXEL",
                    SensorKind.FileStream => "FILE",
                    _ => "SENSOR"
                };
                return $"{prefix}: {s.Name}";
            }
        }

        if (node.Kind == BlueprintNodeKind.LogicGate)
        {
            return $"Boolean {node.GateMode.ToString().ToUpperInvariant()}";
        }

        return string.IsNullOrWhiteSpace(node.Title) ? BlueprintNode.GetDefaultTitle(node.Kind) : node.Title;
    }

    private string DescribeNodeSummary(BlueprintNode node)
    {
        switch (node.Kind)
        {
            case BlueprintNodeKind.Start:
                return "Entry Point";

            case BlueprintNodeKind.RunSection:
                return $"Section: {node.SectionName}";

            case BlueprintNodeKind.ClickAction:
            {
                var hasTargetWire = _graph.Edges.Any(e => e.TargetNodeId == node.Id && e.TargetPinId == "target_in");
                var offsetStr = (node.OffsetX != 0 || node.OffsetY != 0) ? $" +({node.OffsetX},{node.OffsetY})" : string.Empty;
                return hasTargetWire
                    ? $"{node.MouseButton} @ Dynamic Target{offsetStr} (fallback {node.TargetX},{node.TargetY})"
                    : $"{node.MouseButton} @ ({node.TargetX}, {node.TargetY}) • {node.DurationSeconds.ToString("0.00", CultureInfo.InvariantCulture)}s";
            }

            case BlueprintNodeKind.FindOcrText:
            {
                var off = (node.OffsetX != 0 || node.OffsetY != 0) ? $" +({node.OffsetX},{node.OffsetY})" : string.Empty;
                return $"Find \"{node.ExpectedValue}\" ({FormatOperatorShort(node.ConditionOperator)}){off}";
            }

            case BlueprintNodeKind.KeyAction:
                return $"Key '{node.KeyCode}' • {node.DurationSeconds.ToString("0.00", CultureInfo.InvariantCulture)}s";

            case BlueprintNodeKind.WaitDelay:
                return $"Pause {node.DurationSeconds.ToString("0.00", CultureInfo.InvariantCulture)}s";

            case BlueprintNodeKind.ReadSensor:
            {
                var s = node.SensorId.HasValue ? _sensors.FirstOrDefault(x => x.Id == node.SensorId.Value) : null;
                if (s is null) return "(Select a Sensor in Inspector)";
                return s.Kind switch
                {
                    SensorKind.OcrRegion => $"ROI ({s.Region.X}, {s.Region.Y}) {s.Region.Width}×{s.Region.Height}px",
                    SensorKind.ImageTemplate => $"Template {s.TemplateWidth}×{s.TemplateHeight}px (≥{s.MatchConfidenceThreshold * 100:0}%)",
                    SensorKind.PixelColor => $"{s.TargetHexColor} (±{s.ColorTolerance}) @ ({s.Region.X}, {s.Region.Y})",
                    SensorKind.FileStream => $"{s.FileMode}: {System.IO.Path.GetFileName(s.FilePath)}",
                    _ => s.Name
                };
            }

            case BlueprintNodeKind.TextCondition:
                return $"{FormatOperatorShort(node.ConditionOperator)} \"{node.ExpectedValue}\"";

            case BlueprintNodeKind.NumberCompare:
                return $"Value {FormatOperatorShort(node.ConditionOperator)} {node.ThresholdNumber.ToString("0.##", CultureInfo.InvariantCulture)}";

            case BlueprintNodeKind.LogicGate:
                return node.GateMode switch
                {
                    BlueprintLogicGateMode.And => "A && B",
                    BlueprintLogicGateMode.Or => "A || B",
                    BlueprintLogicGateMode.Not => "!Input",
                    _ => string.Empty
                };

            case BlueprintNodeKind.Branch:
                return _graph.Edges.Any(e => e.TargetNodeId == node.Id && e.TargetPinId == "cond_in")
                    ? "Driven by Condition Wire"
                    : $"Unwired Fallback: {(node.DefaultCondition ? "True" : "False")}";

            case BlueprintNodeKind.WaitUntilSensor:
                return $"Poll {node.PollIntervalSeconds.ToString("0.00", CultureInfo.InvariantCulture)}s • Timeout {node.DurationSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s";

            case BlueprintNodeKind.SwitchText:
                return $"Match via {FormatOperatorShort(node.ConditionOperator)}";

            case BlueprintNodeKind.LoopCount:
                return $"Iterations: {node.LoopIterations}×";

            case BlueprintNodeKind.StopMacro:
                return "Terminate Run";

            default:
                return string.Empty;
        }
    }

    private static string FormatOperatorShort(SensorComparisonOperator op) => op switch
    {
        SensorComparisonOperator.Contains => "Contains",
        SensorComparisonOperator.NotContains => "!Contains",
        SensorComparisonOperator.Equals => "==",
        SensorComparisonOperator.StartsWith => "StartsWith",
        SensorComparisonOperator.MatchesRegex => "Regex",
        SensorComparisonOperator.NumberGreaterThan => ">",
        SensorComparisonOperator.NumberGreaterOrEqual => ">=",
        SensorComparisonOperator.NumberLessThan => "<",
        SensorComparisonOperator.NumberLessOrEqual => "<=",
        SensorComparisonOperator.NumberEquals => "==",
        _ => op.ToString()
    };

    private (Color Start, Color End) GetCategoryColors(BlueprintNode node)
    {
        return node.Kind switch
        {
            BlueprintNodeKind.Start or BlueprintNodeKind.StopMacro =>
                (Color.FromRgb(0x99, 0x1B, 0x1B), Color.FromRgb(0xDC, 0x26, 0x26)),
            BlueprintNodeKind.RunSection or BlueprintNodeKind.ClickAction =>
                (Color.FromRgb(0x03, 0x69, 0xA1), Color.FromRgb(0x02, 0x84, 0xC7)),
            BlueprintNodeKind.KeyAction =>
                (Color.FromRgb(0x5B, 0x21, 0xB6), Color.FromRgb(0x7C, 0x3A, 0xED)),
            BlueprintNodeKind.ReadSensor =>
                (Color.FromRgb(0x06, 0x5F, 0x46), Color.FromRgb(0x05, 0x96, 0x69)),
            BlueprintNodeKind.FindOcrText =>
                (Color.FromRgb(0x0F, 0x76, 0x6E), Color.FromRgb(0x0D, 0x94, 0x88)),
            BlueprintNodeKind.TextCondition or BlueprintNodeKind.NumberCompare or BlueprintNodeKind.LogicGate =>
                (Color.FromRgb(0x1E, 0x3A, 0x8A), Color.FromRgb(0x25, 0x63, 0xEB)),
            _ =>
                (Color.FromRgb(0x92, 0x40, 0x0E), Color.FromRgb(0xD9, 0x77, 0x06))
        };
    }

    private static Color GetPinColor(BlueprintPinType pinType) => pinType switch
    {
        BlueprintPinType.Exec => Color.FromRgb(0xF8, 0xFA, 0xFC),
        BlueprintPinType.Bool => Color.FromRgb(0x34, 0xD3, 0x99),
        BlueprintPinType.String => Color.FromRgb(0xC0, 0x84, 0xFC),
        BlueprintPinType.Number => Color.FromRgb(0x38, 0xBD, 0xF8),
        BlueprintPinType.Point => Color.FromRgb(0xFB, 0xBF, 0x24),
        _ => Colors.White
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
