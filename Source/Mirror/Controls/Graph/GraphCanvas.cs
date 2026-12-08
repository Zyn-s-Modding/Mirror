using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

using Mirror.Models.Graphs;

namespace Mirror.Controls.Graph;

/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
/* Graph canvas                                                                                                                     */
/*                                                                                                                                  */
/* Draws a graph the way the editor lays it out (every node at the position it was saved at, wires bent the way the editor bends    */
/* them, comments behind) in Mirror's colours. Everything is drawn in graph space under one transform, so a node's position is the  */
/* number the editor saved and nothing is rounded on the way.                                                                       */
/*                                                                                                                                  */
/* Right or middle drag pans the way it does in the editor, and so does a left drag on empty space. The wheel zooms around the     */
/* pointer. Home fits the whole graph.                                                                                              */
/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
public sealed class GraphCanvas : Control
{
    public static readonly StyledProperty<GraphData?> GraphProperty =
        AvaloniaProperty.Register<GraphCanvas, GraphData?>(nameof(Graph));

    public GraphData? Graph
    {
        get => GetValue(GraphProperty);
        set => SetValue(GraphProperty, value);
    }

    public static readonly DirectProperty<GraphCanvas, double> ZoomProperty =
        AvaloniaProperty.RegisterDirect<GraphCanvas, double>(nameof(Zoom), canvas => canvas.zoom);

    public double Zoom => zoom;

    public static readonly DirectProperty<GraphCanvas, GraphNode?> SelectedNodeProperty =
        AvaloniaProperty.RegisterDirect<GraphCanvas, GraphNode?>(nameof(SelectedNode), canvas => canvas.selected, (canvas, value) => canvas.Select(value));

    public GraphNode? SelectedNode
    {
        get => selected;
        set => Select(value);
    }

    /* Reads the texture a preview shows. Asked once per texture, off the UI thread. */
    public Func<string, Bitmap?>? TextureLoader { get; set; }

    public event EventHandler<GraphNode>? NodeDoubleClicked;

    private const double MinZoom = 0.05;
    private const double MaxZoom = 3.0;

    private double zoom = 1.0;
    private Vector offset;
    private bool fitPending = true;

    private GraphNode? selected;
    private GraphNode? hovered;
    private GraphPin? hoveredPin;

    private Point? panFrom;
    private Vector panStartOffset;
    private bool panMoved;

    private DispatcherTimer? animation;
    private bool reportedFailure;

    private readonly Dictionary<GraphNode, NodeVisual> visuals = new();
    private readonly Dictionary<string, Bitmap?> textures = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> texturesLoading = new(StringComparer.OrdinalIgnoreCase);

    static GraphCanvas()
    {
        FocusableProperty.OverrideDefaultValue<GraphCanvas>(true);
        ClipToBoundsProperty.OverrideDefaultValue<GraphCanvas>(true);
        AffectsRender<GraphCanvas>(GraphProperty);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == GraphProperty)
        {
            visuals.Clear();
            selected = null;
            hovered = null;
            hoveredPin = null;
            animation?.Stop();
            fitPending = true;

            /* Already laid out, so no arrange is coming to fit it: the new graph is fitted once it renders */
            if (Bounds.Width > 1 && Bounds.Height > 1 && Graph is not null)
            {
                fitPending = false;
                Dispatcher.UIThread.Post(() => FitToView(false), DispatcherPriority.Render);
            }

            InvalidateVisual();
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);

        if (fitPending && finalSize.Width > 1 && finalSize.Height > 1 && Graph is not null)
        {
            fitPending = false;
            Dispatcher.UIThread.Post(() => FitToView(false), DispatcherPriority.Render);
        }

        return size;
    }

    /* View ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    private Point ToGraph(Point screen) => new((screen.X - offset.X) / zoom, (screen.Y - offset.Y) / zoom);

    private void SetView(double newZoom, Vector newOffset)
    {
        var old = zoom;

        zoom = Math.Clamp(newZoom, MinZoom, MaxZoom);
        offset = newOffset;

        if (Math.Abs(old - zoom) > 1e-9) RaisePropertyChanged(ZoomProperty, old, zoom);

        InvalidateVisual();
    }

    public void FitToView(bool animated = true)
    {
        if (Graph is not { } graph || Bounds.Width < 1 || Bounds.Height < 1) return;

        EnsureMeasured(graph);

        var area = GraphBounds(graph);
        if (area.Width <= 0 || area.Height <= 0) return;

        const double margin = 60;

        var fit = Math.Min((Bounds.Width - margin * 2) / area.Width, (Bounds.Height - margin * 2) / area.Height);
        var target = Math.Clamp(fit, MinZoom, 1.0);
        var center = area.Center;
        var targetOffset = new Vector(Bounds.Width / 2 - center.X * target, Bounds.Height / 2 - center.Y * target);

        if (animated) Animate(target, targetOffset);
        else SetView(target, targetOffset);
    }

    /* Brings a node to the middle of the view, at a size it can be read at, and selects it */
    public void FocusNode(GraphNode node, bool animated = true)
    {
        if (Graph is not { } graph) return;

        EnsureMeasured(graph);

        var target = Math.Max(zoom, 0.85);
        target = Math.Min(target, 1.25);

        var center = node.Bounds.Center;

        /* A little left of centre, so what it leads to shows to its right */
        var targetOffset = new Vector(Bounds.Width * 0.42 - center.X * target, Bounds.Height / 2 - center.Y * target);

        Select(node);

        if (animated) Animate(target, targetOffset);
        else SetView(target, targetOffset);
    }

    public void ZoomBy(double factor) => ZoomAt(new Point(Bounds.Width / 2, Bounds.Height / 2), zoom * factor);

    public void ResetZoom() => ZoomAt(new Point(Bounds.Width / 2, Bounds.Height / 2), 1.0);

    private void ZoomAt(Point screen, double target)
    {
        target = Math.Clamp(target, MinZoom, MaxZoom);

        var graphPoint = ToGraph(screen);

        SetView(target, new Vector(screen.X - graphPoint.X * target, screen.Y - graphPoint.Y * target));
    }

    private void Animate(double targetZoom, Vector targetOffset)
    {
        animation?.Stop();

        var startZoom = zoom;
        var startOffset = offset;
        var started = DateTime.UtcNow;
        const double duration = 320;

        /* Zoom moves in log space and the offset follows the point that ends in the middle, so the
         * view glides rather than swinging out and back */
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(1000.0 / 120), DispatcherPriority.Render, (_, _) => { });
        animation = timer;

        timer.Tick += (_, _) =>
        {
            var t = Math.Min((DateTime.UtcNow - started).TotalMilliseconds / duration, 1.0);
            var eased = 1 - Math.Pow(1 - t, 3);

            var currentZoom = Math.Exp(Math.Log(startZoom) + (Math.Log(targetZoom) - Math.Log(startZoom)) * eased);
            var currentOffset = startOffset + (targetOffset - startOffset) * eased;

            SetView(currentZoom, currentOffset);

            if (t >= 1.0) timer.Stop();
        };

        timer.Start();
    }

    private static Rect GraphBounds(GraphData graph)
    {
        Rect? area = null;

        foreach (var node in graph.Nodes) area = area?.Union(node.Bounds) ?? node.Bounds;
        foreach (var comment in graph.Comments) area = area?.Union(comment.Bounds) ?? comment.Bounds;

        return area ?? default;
    }

    private void Select(GraphNode? node)
    {
        if (ReferenceEquals(selected, node)) return;

        var old = selected;
        selected = node;

        RaisePropertyChanged(SelectedNodeProperty, old, node);
        InvalidateVisual();
    }

    /* Input ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        Focus();
        animation?.Stop();

        var point = e.GetCurrentPoint(this);
        var position = point.Position;

        if (point.Properties.IsLeftButtonPressed)
        {
            var node = HitNode(ToGraph(position));

            if (node is not null)
            {
                Select(node);

                if (e.ClickCount == 2) NodeDoubleClicked?.Invoke(this, node);

                e.Handled = true;
                return;
            }
        }

        panFrom = position;
        panStartOffset = offset;
        panMoved = false;

        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        var position = e.GetPosition(this);

        if (panFrom is { } from)
        {
            var delta = position - from;

            if (!panMoved && Math.Abs(delta.X) + Math.Abs(delta.Y) > 3) panMoved = true;

            if (panMoved)
            {
                Cursor = new Cursor(StandardCursorType.SizeAll);
                SetView(zoom, panStartOffset + delta);
            }

            return;
        }

        var graphPoint = ToGraph(position);
        var node = HitNode(graphPoint);
        var pin = node is null ? null : HitPin(node, graphPoint);

        if (!ReferenceEquals(node, hovered) || !ReferenceEquals(pin, hoveredPin))
        {
            hovered = node;
            hoveredPin = pin;

            ToolTip.SetTip(this, pin is not null ? PinTip(pin) : node is not null ? NodeTip(node) : null);
            ToolTip.SetIsOpen(this, false);

            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        if (panFrom is not null)
        {
            /* A click on empty space, rather than a drag, lets go of the selection */
            if (!panMoved && e.InitialPressMouseButton == MouseButton.Left) Select(null);

            panFrom = null;
            Cursor = Cursor.Default;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        if (hovered is null && hoveredPin is null) return;

        hovered = null;
        hoveredPin = null;
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        animation?.Stop();

        var position = e.GetPosition(this);

        /* A trackpad pans with two fingers and zooms with the modifier held, the way a mouse wheel zooms */
        var isTrackpadPan = Math.Abs(e.Delta.X) > 0.0001 && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0;

        if (isTrackpadPan)
        {
            SetView(zoom, offset + new Vector(e.Delta.X * 30, e.Delta.Y * 30));
        }
        else
        {
            ZoomAt(position, zoom * Math.Pow(1.12, e.Delta.Y));
        }

        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        switch (e.Key)
        {
            case Key.Home:
            case Key.F when selected is null:
                FitToView();
                e.Handled = true;
                break;

            case Key.F when selected is not null:
                FocusNode(selected);
                e.Handled = true;
                break;

            case Key.Escape:
                Select(null);
                e.Handled = true;
                break;

            case Key.OemPlus:
            case Key.Add:
                ZoomBy(1.25);
                e.Handled = true;
                break;

            case Key.OemMinus:
            case Key.Subtract:
                ZoomBy(0.8);
                e.Handled = true;
                break;
        }
    }

    private GraphNode? HitNode(Point graphPoint)
    {
        if (Graph is not { } graph) return null;

        /* Last drawn is on top */
        for (var at = graph.Nodes.Count - 1; at >= 0; at--)
        {
            var node = graph.Nodes[at];

            if (node.Bounds.Inflate(2).Contains(graphPoint)) return node;
        }

        return null;
    }

    private static GraphPin? HitPin(GraphNode node, Point graphPoint)
    {
        foreach (var pin in node.Pins)
        {
            if (pin.IsHidden) continue;
            if (pin.RowBounds.Contains(graphPoint)) return pin;
        }

        return null;
    }

    private static string PinTip(GraphPin pin)
    {
        var name = string.IsNullOrEmpty(pin.Name) ? (pin.IsOutput ? "Output" : "Input") : pin.Name;
        var lines = new List<string> { name };

        if (!string.IsNullOrEmpty(pin.TypeName) && pin.TypeName != pin.Name) lines.Add(pin.TypeName);
        if (pin.IsInactive) lines.Add("Not used by this material's setup");
        if (pin.Links.Count > 0) lines.Add(pin.Links.Count == 1 ? $"Connected to {Describe(pin.Links[0])}" : $"{pin.Links.Count} connections");

        return string.Join("\n", lines);

        static string Describe(GraphPin other) => string.IsNullOrEmpty(other.Name) ? other.Node.Title : $"{other.Node.Title} › {other.Name}";
    }

    private static string NodeTip(GraphNode node)
    {
        var lines = new List<string> { node.Title };
        lines.AddRange(node.Subtitles);

        if (!string.IsNullOrEmpty(node.Kind) && node.Kind != node.Title) lines.Add(node.Kind);
        if (!string.IsNullOrEmpty(node.Comment)) lines.Add($"“{node.Comment}”");

        lines.Add(node.ReferencedAsset is not null ? $"Double-click to open {node.ReferencedAsset[(node.ReferencedAsset.LastIndexOf('/') + 1)..]}" : "Double-click to see its json");

        return string.Join("\n", lines);
    }

    /* Measuring ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    private static readonly Typeface TitleFace = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Typeface BodyFace = new(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);
    private static readonly Typeface CompactFace = new(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
    private static readonly Typeface CommentFace = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private const double TitleSize = 13;
    private const double SubtitleSize = 11;
    private const double PinSize = 11.5;
    private const double RowHeight = 24;
    private const double TitlePadX = 12;
    private const double TitlePadY = 7;
    private const double BodyPadTop = 6;
    private const double BodyPadBottom = 8;
    private const double PinInset = 12;
    private const double PinRadius = 4.5;
    private const double LabelGap = 8;
    private const double ColumnGap = 26;
    private const double Corner = 8;
    private const double PreviewSize = 96;
    private const double MinNodeWidth = 80;

    private sealed class NodeVisual
    {
        public FormattedText? Title;
        public List<FormattedText> Subtitles { get; } = [];
        public Dictionary<GraphPin, FormattedText> Labels { get; } = new();
        public Dictionary<GraphPin, FormattedText> Values { get; } = new();
        public FormattedText? Comment;
        public FormattedText? Glyph;
        public double HeaderHeight;
        public Rect Preview;
    }

    private static FormattedText Text(string text, Typeface face, double size, IBrush brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, brush);

    private static readonly IBrush TitleBrush = new SolidColorBrush(Color.FromRgb(0xF4, 0xF4, 0xF6));
    private static readonly IBrush SubtitleBrush = new SolidColorBrush(Color.FromArgb(0xD8, 0xE4, 0xE5, 0xEA));
    private static readonly IBrush LabelBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xD5, 0xDA));
    private static readonly IBrush InactiveLabelBrush = new SolidColorBrush(Color.FromRgb(0x56, 0x57, 0x5D));
    private static readonly IBrush ValueBrush = new SolidColorBrush(Color.FromRgb(0xB8, 0xBB, 0xC2));
    private static readonly IBrush CompactBrush = new SolidColorBrush(Color.FromArgb(0x9A, 0xFF, 0xFF, 0xFF));
    private static readonly IBrush BubbleTextBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xEA));

    /* Works out every node's size and where its pins sit, then lays the graph out if it came
     * without positions */
    private void EnsureMeasured(GraphData graph)
    {
        foreach (var node in graph.Nodes)
        {
            if (!visuals.ContainsKey(node)) Measure(node);
        }

        foreach (var node in graph.Nodes)
        {
            if (!node.PlaceAfterInputs) continue;

            node.PlaceAfterInputs = false;
            PlaceAfterInputs(node);
        }

        if (graph.Layout != ELayoutFlow.None && !graph.IsLaidOut)
        {
            GraphLayout.Run(graph);
            graph.IsLaidOut = true;

            /* Positions moved, so the pins with them */
            foreach (var node in graph.Nodes) Measure(node);
        }
    }

    /* A node whose saved position was lost: left at the origin, the editor's default, when what feeds
     * it is laid out to the left of there, otherwise just to the right of what feeds it */
    private void PlaceAfterInputs(GraphNode node)
    {
        var sources = node.Inputs.SelectMany(pin => pin.Links).Select(pin => pin.Node).Distinct().ToList();
        if (sources.Count == 0) return;

        var right = sources.Max(source => source.Bounds.Right);
        if (right + 64 <= node.X) return;

        var centres = sources.Select(source => source.Bounds.Center.Y).OrderBy(y => y).ToList();
        var middle = centres[centres.Count / 2];

        node.X = Math.Round((right + 160) / 16) * 16;
        node.Y = Math.Round((middle - node.Bounds.Height / 3) / 16) * 16;

        Measure(node);
    }

    private void Measure(GraphNode node)
    {
        var visual = new NodeVisual();
        visuals[node] = visual;

        var inputs = node.Inputs.Where(pin => !pin.IsHidden).ToList();
        var outputs = node.Outputs.Where(pin => !pin.IsHidden).ToList();

        foreach (var pin in inputs.Concat(outputs))
        {
            if (!string.IsNullOrEmpty(pin.Name)) visual.Labels[pin] = Text(pin.Name, BodyFace, PinSize, pin.IsInactive ? InactiveLabelBrush : LabelBrush);
            if (!pin.IsOutput && !string.IsNullOrEmpty(pin.DefaultValue)) visual.Values[pin] = Text(pin.DefaultValue!, BodyFace, PinSize - 0.5, ValueBrush);
        }

        if (!string.IsNullOrEmpty(node.Comment) && node.ShowCommentBubble)
        {
            visual.Comment = Text(node.Comment!, BodyFace, 12, BubbleTextBrush);
            visual.Comment.MaxTextWidth = 360;
        }

        double InputWidth(GraphPin pin)
        {
            var width = PinInset + PinRadius + 4;
            if (visual.Labels.TryGetValue(pin, out var label)) width += LabelGap + label.Width;
            if (visual.Values.TryGetValue(pin, out var value) && !pin.IsConnected) width += 8 + value.Width + 12;

            return width;
        }

        double OutputWidth(GraphPin pin)
        {
            var width = PinInset + PinRadius + 4;
            if (visual.Labels.TryGetValue(pin, out var label)) width += LabelGap + label.Width;

            return width;
        }

        var maxIn = inputs.Count == 0 ? 0 : inputs.Max(InputWidth);
        var maxOut = outputs.Count == 0 ? 0 : outputs.Max(OutputWidth);
        var rows = Math.Max(inputs.Count, outputs.Count);

        double width, height;

        switch (node.Style)
        {
            case ENodeStyle.Knot:
            {
                width = 22;
                height = 16;

                var center = new Point(node.X + width / 2, node.Y + height / 2);
                foreach (var pin in node.Pins)
                {
                    pin.Anchor = center;
                    pin.RowBounds = new Rect(node.X, node.Y, width, height);
                }

                node.Bounds = new Rect(node.X, node.Y, width, height);
                node.IsMeasured = true;

                return;
            }

            case ENodeStyle.Compact:
            {
                visual.Title = Text(node.Title, CompactFace, 22, CompactBrush);

                width = Math.Max(Math.Max(MinNodeWidth, visual.Title.Width + 56), maxIn + maxOut + 24);
                height = Math.Max(rows * RowHeight + 14, 46);
                visual.HeaderHeight = 0;

                LayoutPins(node, inputs, outputs, width, (height - rows * RowHeight) / 2);
                break;
            }

            case ENodeStyle.Variable:
            case ENodeStyle.Pill:
            {
                visual.Title = Text(node.Title, TitleFace, TitleSize, TitleBrush);

                width = Math.Max(visual.Title.Width + (inputs.Count > 0 ? 34 : 18) + (outputs.Count > 0 ? 34 : 18), 64);
                height = Math.Max(rows * RowHeight, 30) + 4;
                visual.HeaderHeight = 0;

                if (node.Style == ENodeStyle.Variable)
                {
                    /* The name is the output's label, so it isn't written twice */
                    visual.Title = null;
                    width = Math.Max(maxIn + maxOut + 16, 72);
                    height = rows * RowHeight + 10;
                }

                LayoutPins(node, inputs, outputs, width, (height - rows * RowHeight) / 2);
                break;
            }

            default:
            {
                visual.Title = Text(node.Title, TitleFace, TitleSize, TitleBrush);
                if (node.Glyph is { } glyph) visual.Glyph = Text(glyph, TitleFace, TitleSize, TitleBrush);

                foreach (var subtitle in node.Subtitles) visual.Subtitles.Add(Text(subtitle, BodyFace, SubtitleSize, SubtitleBrush));

                var glyphWidth = visual.Glyph is null ? 0 : visual.Glyph.Width + 7;
                var titleWidth = glyphWidth + visual.Title.Width + TitlePadX * 2;
                var subtitleWidth = visual.Subtitles.Count == 0 ? 0 : visual.Subtitles.Max(text => text.Width) + glyphWidth + TitlePadX * 2;

                visual.HeaderHeight = TitlePadY * 2 + visual.Title.Height + visual.Subtitles.Sum(text => text.Height);

                width = Math.Max(MinNodeWidth, Math.Max(titleWidth, subtitleWidth));
                width = Math.Max(width, maxIn + maxOut + (maxIn > 0 && maxOut > 0 ? ColumnGap : 0));

                var hasPreview = node.PreviewKind != EPreviewKind.None;
                if (hasPreview) width = Math.Max(width, PreviewSize + 24);

                if (node.FixedWidth is { } fixedWidth) width = Math.Max(width, fixedWidth);

                var body = rows == 0 ? (hasPreview ? 4 : 2) : BodyPadTop + rows * RowHeight + BodyPadBottom;
                height = visual.HeaderHeight + body;

                LayoutPins(node, inputs, outputs, width, visual.HeaderHeight + BodyPadTop);

                if (hasPreview)
                {
                    visual.Preview = new Rect(node.X + (width - PreviewSize) / 2, node.Y + height + 2, PreviewSize, PreviewSize);
                    height += PreviewSize + 12;
                }

                break;
            }
        }

        node.Bounds = new Rect(node.X, node.Y, width, height);
        node.IsMeasured = true;
    }

    private static void LayoutPins(GraphNode node, List<GraphPin> inputs, List<GraphPin> outputs, double width, double top)
    {
        for (var at = 0; at < inputs.Count; at++)
        {
            var y = node.Y + top + at * RowHeight;
            inputs[at].Anchor = new Point(node.X + PinInset, y + RowHeight / 2);
            inputs[at].RowBounds = new Rect(node.X, y, width / 2, RowHeight);
        }

        for (var at = 0; at < outputs.Count; at++)
        {
            var y = node.Y + top + at * RowHeight;
            outputs[at].Anchor = new Point(node.X + width - PinInset, y + RowHeight / 2);
            outputs[at].RowBounds = new Rect(node.X + width / 2, y, width / 2, RowHeight);
        }

        foreach (var pin in node.Pins.Where(pin => pin.IsHidden))
        {
            pin.Anchor = pin.IsOutput ? new Point(node.X + width - PinInset, node.Y + top) : new Point(node.X + PinInset, node.Y + top);
        }
    }

    /* Drawing ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    /* Everything below is drawn without pushing clips or opacity. Under the view's transform either of
     * them leaves the drawing context with the wrong transform once popped, and everything drawn after
     * lands somewhere else or not at all, so shapes are built to the size they need instead. */

    private static readonly IBrush Background = new SolidColorBrush(Color.FromRgb(0x09, 0x09, 0x0B));
    private static readonly IPen MinorGrid = new Pen(new SolidColorBrush(Color.FromRgb(0x13, 0x13, 0x16)), 1);
    private static readonly IPen MajorGrid = new Pen(new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x22)), 1);
    private static readonly IPen OriginGrid = new Pen(new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x2D)), 1);

    private static readonly IBrush NodeBody = new SolidColorBrush(Color.FromArgb(0xF2, 0x15, 0x15, 0x18));
    private static readonly IBrush NodeHeaderPlain = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x27));
    private static readonly Color NodeBorderColor = Color.FromRgb(0x2B, 0x2B, 0x31);
    private static readonly Color SelectedColor = Color.FromRgb(0x1F, 0x66, 0xFF);
    private static readonly IBrush PinHole = new SolidColorBrush(Color.FromRgb(0x15, 0x15, 0x18));
    private static readonly IBrush PreviewBackground = new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x0E));
    private static readonly IBrush PreviewChecker = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x17));
    private static readonly IBrush BubbleBackground = new SolidColorBrush(Color.FromArgb(0xF0, 0x24, 0x24, 0x29));
    private static readonly IBrush ValueBackground = new SolidColorBrush(Color.FromRgb(0x0E, 0x0E, 0x10));

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(Background, bounds);

        DrawGrid(context, bounds);

        if (Graph is not { } graph) return;

        EnsureMeasured(graph);

        var view = new Rect(ToGraph(bounds.TopLeft), ToGraph(bounds.BottomRight));
        var detail = zoom >= 0.34;
        var someDetail = zoom >= 0.22;

        using (context.PushTransform(Matrix.CreateScale(zoom, zoom) * Matrix.CreateTranslation(offset.X, offset.Y)))
        {
            foreach (var comment in graph.Comments)
            {
                if (comment.Bounds.Intersects(view)) DrawComment(context, comment, true);
            }

            var focus = selected ?? hovered;

            foreach (var link in graph.Links)
            {
                DrawLink(context, link, view, focus);
            }

            foreach (var node in graph.Nodes)
            {
                if (!node.Bounds.Inflate(40).Intersects(view)) continue;

                /* A node that can't be drawn is left out rather than taking the rest of the graph with it */
                try
                {
                    DrawNode(context, node, detail, someDetail);
                }
                catch (Exception exception)
                {
                    if (reportedFailure) continue;

                    reportedFailure = true;
                    Serilog.Log.Warning(exception, "Graph canvas could not draw {Node}", node.Title);
                }
            }
        }
    }

    private void DrawGrid(DrawingContext context, Rect bounds)
    {
        /* The editor's grid is 16 units with every eighth line heavier. Lines closer than a few pixels apart are skipped. */
        var minor = 16 * zoom;
        var major = 128 * zoom;

        if (minor >= 7) DrawLines(context, bounds, minor, MinorGrid);
        if (major >= 7) DrawLines(context, bounds, major, MajorGrid);

        /* The origin */
        if (offset.X > 0 && offset.X < bounds.Width) context.DrawLine(OriginGrid, new Point(Math.Round(offset.X) + 0.5, 0), new Point(Math.Round(offset.X) + 0.5, bounds.Height));
        if (offset.Y > 0 && offset.Y < bounds.Height) context.DrawLine(OriginGrid, new Point(0, Math.Round(offset.Y) + 0.5), new Point(bounds.Width, Math.Round(offset.Y) + 0.5));
    }

    private void DrawLines(DrawingContext context, Rect bounds, double spacing, IPen pen)
    {
        var startX = offset.X % spacing;
        if (startX < 0) startX += spacing;

        for (var x = startX; x < bounds.Width; x += spacing)
        {
            var snapped = Math.Round(x) + 0.5;
            context.DrawLine(pen, new Point(snapped, 0), new Point(snapped, bounds.Height));
        }

        var startY = offset.Y % spacing;
        if (startY < 0) startY += spacing;

        for (var y = startY; y < bounds.Height; y += spacing)
        {
            var snapped = Math.Round(y) + 0.5;
            context.DrawLine(pen, new Point(0, snapped), new Point(bounds.Width, snapped));
        }
    }

    private void DrawComment(DrawingContext context, GraphComment comment, bool withText)
    {
        var color = comment.Color.WithAlpha(1);
        var rect = comment.Bounds;

        context.DrawRectangle(new SolidColorBrush(color, 0.075), new Pen(new SolidColorBrush(color, 0.38), 1.25 / Math.Min(zoom, 1)), rect, 6, 6);

        var fontSize = Math.Max(comment.FontSize, 10);
        var headerHeight = fontSize * 1.35 + 14;

        context.DrawGeometry(new SolidColorBrush(color, 0.26), null, RoundedTop(new Rect(rect.X, rect.Y, rect.Width, Math.Min(headerHeight, rect.Height)), 6));

        if (!withText || string.IsNullOrWhiteSpace(comment.Text)) return;

        /* Zoomed far out a comment's title grows to stay readable, as in the editor */
        var screenSize = fontSize * zoom;
        var scale = screenSize < 12 ? 12 / screenSize : 1;

        /* Never taller than the box it names */
        scale = Math.Min(scale, Math.Max(1, rect.Height * 0.25 / (fontSize * 1.35)));

        var text = Text(comment.Text, CommentFace, fontSize * scale, TitleBrush);
        text.MaxTextWidth = Math.Max(rect.Width - 20, 10);
        text.MaxLineCount = scale > 1 ? 2 : 3;
        text.Trimming = TextTrimming.CharacterEllipsis;

        context.DrawText(text, new Point(rect.X + 10, rect.Y + 7));
    }

    /* UGraphEditorSettings::ComputeSplineTangent, with the editor's own defaults */
    private static Vector SplineTangent(Point start, Point end)
    {
        var delta = end - start;
        var forward = delta.X >= 0;

        var tensionX = Math.Min(Math.Abs(delta.X), forward ? 1000 : 200);
        var tensionY = Math.Min(Math.Abs(delta.Y), forward ? 1000 : 200);

        return forward ? new Vector(tensionX * 1.0 + tensionY * 1.0, 0) : new Vector(tensionX * 3.0 + tensionY * 1.5, 0);
    }

    private void DrawLink(DrawingContext context, GraphLink link, Rect view, GraphNode? focus)
    {
        if (Graph?.StraightLinks == true)
        {
            DrawTransition(context, link, view, focus);
            return;
        }

        var start = link.From.Anchor;
        var end = link.To.Anchor;

        var tangent = SplineTangent(start, end);

        /* A hermite curve with the same tangent at both ends is this bezier */
        var control1 = start + tangent / 3;
        var control2 = end - tangent / 3;

        var area = new Rect(start, end).Normalize().Union(new Rect(control1, control2).Normalize());
        if (!area.Inflate(4).Intersects(view)) return;

        var isExec = link.From.Shape == EPinShape.Exec;
        var involved = focus is not null && (ReferenceEquals(link.From.Node, focus) || ReferenceEquals(link.To.Node, focus));
        var dimmed = focus is not null && !involved && ReferenceEquals(focus, selected);

        var color = link.From.Color;
        if (link.From.IsInactive || link.To.IsInactive) color = Color.FromRgb(0x50, 0x50, 0x55);

        var opacity = dimmed ? 0.35 : 0.92;
        var thickness = (isExec ? 2.5 : 1.6) * (involved ? 1.5 : 1.0);

        /* Never thinner than a pixel on screen */
        thickness = Math.Max(thickness, 1.0 / zoom);

        var geometry = new StreamGeometry();

        using (var stream = geometry.Open())
        {
            stream.BeginFigure(start, false);
            stream.CubicBezierTo(control1, control2, end);
            stream.EndFigure(false);
        }

        if (involved)
        {
            context.DrawGeometry(null, new Pen(new SolidColorBrush(color, 0.22), thickness * 3.2, lineCap: PenLineCap.Round), geometry);
        }

        context.DrawGeometry(null, new Pen(new SolidColorBrush(color, opacity), thickness, lineCap: PenLineCap.Round), geometry);
    }

    /* A state machine's transition: a straight arrow from one state's edge to the other's, moved to one
     * side when the two states have a transition each way, with the transition's icon halfway along */
    private void DrawTransition(DrawingContext context, GraphLink link, Rect view, GraphNode? focus)
    {
        var from = link.From.Node.Bounds;
        var to = link.To.Node.Bounds;

        if (!from.Union(to).Inflate(20).Intersects(view)) return;

        var direction = to.Center - from.Center;
        var length = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
        if (length < 1) return;

        var unit = direction / length;
        var side = new Vector(-unit.Y, unit.X);

        var returns = Graph!.Links.Any(other => ReferenceEquals(other.From.Node, link.To.Node) && ReferenceEquals(other.To.Node, link.From.Node));
        var shift = returns ? side * 7 : default;

        var start = EdgePoint(from, from.Center + shift, unit);
        var end = EdgePoint(to, to.Center + shift, -unit);

        var involved = focus is not null && (ReferenceEquals(link.From.Node, focus) || ReferenceEquals(link.To.Node, focus));
        var color = involved ? Color.FromRgb(0x5A, 0x9D, 0xFF) : Color.FromRgb(0xC8, 0xCC, 0xD2);
        var pen = new Pen(new SolidColorBrush(color), Math.Max(2.0, 1.0 / zoom), lineCap: PenLineCap.Round);

        context.DrawLine(pen, start, end);

        /* Arrowhead */
        var tip = end;
        var back = tip - unit * 11;
        var arrow = new StreamGeometry();
        using (var stream = arrow.Open())
        {
            stream.BeginFigure(tip, true);
            stream.LineTo(back + side * 5.5);
            stream.LineTo(back - side * 5.5);
            stream.EndFigure(true);
        }

        context.DrawGeometry(new SolidColorBrush(color), null, arrow);

        /* The transition rule's icon */
        var middle = start + (end - start) / 2;
        context.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x15, 0x15, 0x18)), new Pen(new SolidColorBrush(color), 1.5), middle, 6.5, 6.5);
        context.DrawLine(new Pen(new SolidColorBrush(color), 1.5), middle - unit * 3 - side * 2.5, middle + unit * 3);
        context.DrawLine(new Pen(new SolidColorBrush(color), 1.5), middle - unit * 3 + side * 2.5, middle + unit * 3);
    }

    /* Where a ray from inside a rectangle leaves it */
    private static Point EdgePoint(Rect rect, Point origin, Vector unit)
    {
        var tx = unit.X > 0 ? (rect.Right - origin.X) / unit.X : unit.X < 0 ? (rect.Left - origin.X) / unit.X : double.MaxValue;
        var ty = unit.Y > 0 ? (rect.Bottom - origin.Y) / unit.Y : unit.Y < 0 ? (rect.Top - origin.Y) / unit.Y : double.MaxValue;

        return origin + unit * Math.Max(0, Math.Min(tx, ty));
    }

    private void DrawNode(DrawingContext context, GraphNode node, bool detail, bool someDetail)
    {
        var visual = visuals[node];
        var rect = node.Bounds;
        var isSelected = ReferenceEquals(node, selected);
        var isHovered = ReferenceEquals(node, hovered);

        var border = new Pen(new SolidColorBrush(isSelected ? SelectedColor : isHovered ? Color.FromRgb(0x44, 0x44, 0x4C) : NodeBorderColor),
            isSelected ? 2.0 : 1.0);

        switch (node.Style)
        {
            case ENodeStyle.Knot:
            {
                var color = node.Inputs.FirstOrDefault()?.Links.FirstOrDefault()?.Color ?? node.Outputs.FirstOrDefault()?.Color ?? Colors.White;
                var center = rect.Center;

                context.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x15, 0x15, 0x18)), new Pen(new SolidColorBrush(isSelected ? SelectedColor : color, 0.9), isSelected ? 2 : 1.4), center, 7, 7);
                context.DrawEllipse(new SolidColorBrush(color), null, center, 3.2, 3.2);
                return;
            }

            case ENodeStyle.Compact:
            {
                context.DrawRectangle(NodeBody, border, rect, Corner * 1.6, Corner * 1.6);

                if (someDetail && visual.Title is { } title)
                {
                    context.DrawText(title, new Point(rect.X + (rect.Width - title.Width) / 2, rect.Y + (rect.Height - title.Height) / 2));
                }

                DrawPins(context, node, visual, detail);
                DrawBubble(context, node, visual, someDetail);
                return;
            }

            case ENodeStyle.Pill:
            {
                var tint = node.TitleColor ?? Color.FromRgb(0x5A, 0x5A, 0x62);
                context.DrawRectangle(NodeBody, border, rect, rect.Height / 2, rect.Height / 2);
                context.DrawRectangle(new SolidColorBrush(tint, 0.30), new Pen(new SolidColorBrush(tint, 0.85), 1.5), rect.Deflate(2), (rect.Height - 4) / 2, (rect.Height - 4) / 2);

                if (someDetail && visual.Title is { } title)
                {
                    context.DrawText(title, new Point(rect.X + (rect.Width - title.Width) / 2, rect.Y + (rect.Height - title.Height) / 2));
                }

                DrawPins(context, node, visual, false);
                DrawBubble(context, node, visual, someDetail);
                return;
            }

            case ENodeStyle.Variable:
            {
                var tint = node.Outputs.FirstOrDefault()?.Color ?? node.TitleColor ?? Colors.Gray;
                context.DrawRectangle(NodeBody, border, rect, Corner * 1.6, Corner * 1.6);

                var wash = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(tint.WithAlpha(0.05), 0), new GradientStop(tint.WithAlpha(0.28), 1) }
                };

                context.DrawRectangle(wash, border, rect, Corner * 1.6, Corner * 1.6);

                DrawPins(context, node, visual, someDetail);
                DrawBubble(context, node, visual, someDetail);
                return;
            }
        }

        /* Body, then the title bar washed in the editor's colour for the node */
        context.DrawRectangle(NodeBody, null, rect, Corner, Corner);

        var header = new Rect(rect.X, rect.Y, rect.Width, Math.Min(visual.HeaderHeight, rect.Height));
        var headerShape = RoundedTop(header, Corner);

        context.DrawGeometry(NodeHeaderPlain, null, headerShape);

        if (node.TitleColor is { } titleColor)
        {
            /* A light title colour washed as strongly as a dark one would bury the white title on it */
            var luminance = (0.2126 * titleColor.R + 0.7152 * titleColor.G + 0.0722 * titleColor.B) / 255.0;
            var strength = luminance > 0.55 ? 0.5 : 1.0;

            var wash = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(titleColor.WithAlpha(0.78 * strength), 0),
                    new GradientStop(titleColor.WithAlpha(0.34 * strength), 0.55),
                    new GradientStop(titleColor.WithAlpha(0.10 * strength), 1)
                }
            };

            context.DrawGeometry(wash, null, headerShape);
        }

        if (node.Inputs.Count + node.Outputs.Count > 0 || node.PreviewKind != EPreviewKind.None)
        {
            context.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0)), 1), header.BottomLeft, header.BottomRight);
        }

        context.DrawRectangle(null, border, rect, Corner, Corner);

        if (someDetail && visual.Title is { } nodeTitle)
        {
            var x = rect.X + TitlePadX;
            var y = rect.Y + TitlePadY;

            if (visual.Glyph is { } glyph)
            {
                context.DrawText(glyph, new Point(x, y));
                x += glyph.Width + 7;
            }

            context.DrawText(nodeTitle, new Point(x, y));

            y += nodeTitle.Height;

            if (detail)
            {
                foreach (var subtitle in visual.Subtitles)
                {
                    context.DrawText(subtitle, new Point(x, y));
                    y += subtitle.Height;
                }
            }
        }

        DrawPins(context, node, visual, detail);

        if (node.PreviewKind != EPreviewKind.None) DrawPreview(context, node, visual);

        DrawBubble(context, node, visual, someDetail);
    }

    private void DrawPins(DrawingContext context, GraphNode node, NodeVisual visual, bool labels)
    {
        foreach (var pin in node.Pins)
        {
            if (pin.IsHidden) continue;

            var isHot = ReferenceEquals(pin, hoveredPin);
            var color = pin.IsInactive ? Color.FromRgb(0x46, 0x46, 0x4C) : pin.Color;

            DrawPinShape(context, pin, color, isHot);

            if (!labels) continue;

            var x = pin.IsOutput ? pin.Anchor.X - PinRadius - LabelGap : pin.Anchor.X + PinRadius + LabelGap;

            if (visual.Labels.TryGetValue(pin, out var label))
            {
                var position = new Point(pin.IsOutput ? x - label.Width : x, pin.Anchor.Y - label.Height / 2);

                context.DrawText(label, position);

                x += label.Width + 8;
            }

            if (!pin.IsOutput && !pin.IsConnected && visual.Values.TryGetValue(pin, out var value))
            {
                var box = new Rect(x, pin.Anchor.Y - value.Height / 2 - 2.5, value.Width + 12, value.Height + 5);
                context.DrawRectangle(ValueBackground, new Pen(new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x33)), 1), box, 4, 4);
                context.DrawText(value, new Point(box.X + 6, box.Y + 2.5));
            }
        }
    }

    private void DrawPinShape(DrawingContext context, GraphPin pin, Color color, bool isHot)
    {
        var center = pin.Anchor;
        var brush = new SolidColorBrush(color);
        var pen = new Pen(brush, isHot ? 2.0 : 1.5);
        var filled = pin.IsConnected;

        switch (pin.Shape)
        {
            case EPinShape.Exec:
            {
                /* The editor's arrow: a pentagon pointing the way execution goes */
                var geometry = new StreamGeometry();
                using (var stream = geometry.Open())
                {
                    stream.BeginFigure(new Point(center.X - 5, center.Y - 6), true);
                    stream.LineTo(new Point(center.X + 1, center.Y - 6));
                    stream.LineTo(new Point(center.X + 6, center.Y));
                    stream.LineTo(new Point(center.X + 1, center.Y + 6));
                    stream.LineTo(new Point(center.X - 5, center.Y + 6));
                    stream.EndFigure(true);
                }

                context.DrawGeometry(filled ? brush : PinHole, new Pen(brush, 1.5, lineJoin: PenLineJoin.Round), geometry);
                break;
            }

            case EPinShape.Array:
            {
                const double cell = 2.6;
                for (var row = -1; row <= 1; row++)
                {
                    for (var column = -1; column <= 1; column++)
                    {
                        var square = new Rect(center.X + column * (cell + 0.9) - cell / 2, center.Y + row * (cell + 0.9) - cell / 2, cell, cell);
                        context.FillRectangle(row == 0 && column == 0 && !filled ? PinHole : brush, square);
                    }
                }

                break;
            }

            case EPinShape.Set:
            {
                var geometry = new StreamGeometry();
                using (var stream = geometry.Open())
                {
                    stream.BeginFigure(new Point(center.X, center.Y - 5.5), true);
                    stream.LineTo(new Point(center.X + 5.5, center.Y));
                    stream.LineTo(new Point(center.X, center.Y + 5.5));
                    stream.LineTo(new Point(center.X - 5.5, center.Y));
                    stream.EndFigure(true);
                }

                context.DrawGeometry(filled ? brush : PinHole, pen, geometry);
                break;
            }

            case EPinShape.Map:
                context.DrawEllipse(filled ? brush : PinHole, pen, center - new Vector(2.5, 0), 3.4, 3.4);
                context.DrawEllipse(filled ? brush : PinHole, pen, center + new Vector(2.5, 0), 3.4, 3.4);
                break;

            case EPinShape.Delegate:
                context.DrawRectangle(filled ? brush : PinHole, pen, new Rect(center.X - 4.5, center.Y - 4.5, 9, 9), 1.5, 1.5);
                break;

            default:
                context.DrawEllipse(filled ? brush : PinHole, pen, center, PinRadius, PinRadius);
                break;
        }
    }

    private void DrawPreview(DrawingContext context, GraphNode node, NodeVisual visual)
    {
        var area = visual.Preview;

        switch (node.PreviewKind)
        {
            case EPreviewKind.Color:
                context.DrawRectangle(new SolidColorBrush(node.PreviewColor), new Pen(new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x33)), 1), area, 5, 5);
                return;

            case EPreviewKind.Texture when node.PreviewTexture is { } texture:
                if (TextureFor(texture) is { } bitmap)
                {
                    DrawChecker(context, area);
                    context.DrawImage(bitmap, new Rect(bitmap.Size), area);

                    context.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x33)), 1), area, 5, 5);
                    return;
                }

                break;
        }

        DrawChecker(context, area);
        context.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(0x24, 0x24, 0x29)), 1), area, 5, 5);
    }

    private static void DrawChecker(DrawingContext context, Rect area)
    {
        context.DrawRectangle(PreviewBackground, null, area, 5, 5);

        const double cell = 12;

        for (var y = 0; y * cell < area.Height; y++)
        {
            for (var x = 0; x * cell < area.Width; x++)
            {
                if ((x + y) % 2 == 0) continue;

                var square = new Rect(area.X + x * cell, area.Y + y * cell, cell, cell).Intersect(area.Deflate(1));
                if (square.Width > 0 && square.Height > 0) context.FillRectangle(PreviewChecker, square);
            }
        }
    }

    private void DrawBubble(DrawingContext context, GraphNode node, NodeVisual visual, bool someDetail)
    {
        if (!someDetail || visual.Comment is not { } text) return;

        var box = new Rect(node.Bounds.X, node.Bounds.Y - text.Height - 18, text.Width + 18, text.Height + 10);

        context.DrawRectangle(BubbleBackground, new Pen(new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x42)), 1), box, 6, 6);
        context.DrawText(text, new Point(box.X + 9, box.Y + 5));
    }

    private Bitmap? TextureFor(string path)
    {
        if (textures.TryGetValue(path, out var bitmap)) return bitmap;
        if (TextureLoader is not { } loader || !texturesLoading.Add(path)) return null;

        System.Threading.Tasks.Task.Run(() =>
        {
            Bitmap? loaded = null;

            try
            {
                loaded = loader(path);
            }
            catch
            {
                /* A preview that can't be read stays a checkerboard */
            }

            Dispatcher.UIThread.Post(() =>
            {
                textures[path] = loaded;
                InvalidateVisual();
            });
        });

        return null;
    }

    /* A rectangle with only its top corners rounded, for a title bar sitting in a rounded node */
    private static StreamGeometry RoundedTop(Rect rect, double radius)
    {
        radius = Math.Min(radius, Math.Min(rect.Width / 2, rect.Height));

        var geometry = new StreamGeometry();

        using (var stream = geometry.Open())
        {
            stream.BeginFigure(new Point(rect.Left, rect.Bottom), true);
            stream.LineTo(new Point(rect.Left, rect.Top + radius));
            stream.ArcTo(new Point(rect.Left + radius, rect.Top), new Size(radius, radius), 0, false, SweepDirection.Clockwise);
            stream.LineTo(new Point(rect.Right - radius, rect.Top));
            stream.ArcTo(new Point(rect.Right, rect.Top + radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise);
            stream.LineTo(new Point(rect.Right, rect.Bottom));
            stream.EndFigure(true);
        }

        return geometry;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        animation?.Stop();
    }
}
