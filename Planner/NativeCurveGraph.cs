using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VisualControlsBinder.Runtime;

namespace VisualControlsBinder.Planner;

internal sealed class NativeCurveGraph : FrameworkElement
{
    private const int MaximumPoints = 256;
    private const double PointGap = 0.002;
    private const double HitRadius = 10;
    private readonly List<RuntimeCurvePoint> points;
    private readonly Typeface labelFont = new("Segoe UI");
    private RuntimeAxisCurve settings;
    private RuntimeAxisTransfer shape = null!;
    private RuntimeAxisTransfer? calibrated;
    private double? liveInput;
    public bool Symmetric { get; private set; }
    private int selected = -1;
    private Point dragOrigin;
    private RuntimeCurvePoint[]? dragPoints;

    public NativeCurveGraph(RuntimeAxisCurve? curve = null)
    {
        settings = curve ?? new RuntimeAxisCurve();
        bool identity = settings.Kind == RuntimeCurveKind.Linear && settings.Points.Count == 0;
        points = identity ? [new(-1, -1), new(0, 0), new(1, 1)] : [.. settings.Points];
        Symmetric = settings.Symmetric != false && HasMirroredPoints() &&
            (CenterAnchor() >= 0 || points.Count + Stride <= MaximumPoints);
        if (Symmetric && CenterAnchor() < 0)
            EnsureCenterAnchor();
        Focusable = true;
        Cursor = Cursors.Cross;
        Height = 245;
        MinHeight = 155;
        MinWidth = 210;
        SnapsToDevicePixels = true;
        AutomationProperties.SetName(this, "Response curve graph");
        AutomationProperties.SetHelpText(this, "Click to add a point. Drag or use the arrow keys to move it. Control and an arrow select another point. Delete removes a selected interior point. Symmetric mode links opposite points and fixes the center.");

        var remove = new MenuItem { Header = "Remove point", ToolTip = "Remove the selected point. In Symmetric mode, its matching point is removed too." };
        remove.Click += (_, _) => RemovePoint();
        ContextMenu = new ContextMenu();
        ContextMenu.Items.Add(remove);
        ContextMenu.Opened += (_, _) => remove.IsEnabled = CanRemovePoint();
        RebuildTransfer();
    }

    public RuntimeAxisCurve Curve => settings with { Points = points.ToArray(), Symmetric = Symmetric };

    public void SetLiveInput(double? value)
    {
        if (liveInput == value)
            return;
        liveInput = value;
        InvalidateVisual();
    }

    public bool HasMirroredPoints()
    {
        if (points.Count < 2 || points.Count % 2 == 1 && points[points.Count / 2] != new RuntimeCurvePoint(0, 0))
            return false;
        for (int left = 0, right = points.Count - 1; left <= right; left++, right--)
            if (Math.Abs(points[left].X + points[right].X) > 1e-8 || Math.Abs(points[left].Y + points[right].Y) > 1e-8)
                return false;
        return true;
    }

    public event EventHandler? Changed;

    public void SetSymmetric(bool enabled, bool keepPositive)
    {
        if (enabled == Symmetric)
            return;
        if (enabled)
        {
            var original = points.ToArray();
            try
            {
                EnsureCenterAnchor();
                MirrorHalf(keepPositive);
            }
            catch (InvalidOperationException)
            {
                points.Clear();
                points.AddRange(original);
                throw;
            }
            Select(CenterAnchor());
        }
        Symmetric = enabled;
        Publish();
    }

    public void SetKind(RuntimeCurveKind kind)
    {
        if (settings.Kind == kind)
            return;
        var anchors = (IsBezier ? points.Where((_, index) => index % 3 == 0) : points).ToArray();
        if (kind == RuntimeCurveKind.CubicBezier && (anchors.Length - 1) * 3 + 1 > MaximumPoints)
            throw new InvalidOperationException("Remove some points before converting this curve to Bézier.");

        settings = settings with { Kind = kind };
        points.Clear();
        points.Add(anchors[0]);
        for (int i = 1; i < anchors.Length; i++)
        {
            if (IsBezier)
            {
                points.Add(Interpolate(anchors[i - 1], anchors[i], 1d / 3));
                points.Add(Interpolate(anchors[i - 1], anchors[i], 2d / 3));
            }
            points.Add(anchors[i]);
        }
        Select(-1);
        Publish();
    }

    public void SetCalibration(bool invert, double minimum, double lowerDeadzone, double upperDeadzone, double maximum)
    {
        var proposed = settings with
        {
            Invert = invert,
            Minimum = minimum,
            LowerDeadzone = lowerDeadzone,
            UpperDeadzone = upperDeadzone,
            Maximum = maximum
        };
        if (proposed == settings)
            return;
        var preview = new RuntimeAxisTransfer(proposed with { Points = Curve.Points });
        settings = proposed;
        calibrated = HasCalibration ? preview : null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        var frame = new Rect(RenderSize);
        var plot = Plot;
        if (plot.Width < 1 || plot.Height < 1)
            return;

        var accent = ResourceBrush("Accent", Brushes.Khaki);
        var background = ResourceBrush("CanvasBackground", Brushes.Black);
        var border = ResourceBrush("PanelBorder", Brushes.DimGray);
        var muted = ResourceBrush("TextSecondary", Brushes.LightGray);
        var focus = ResourceBrush("TextPrimary", Brushes.White);
        var preview = ResourceBrush("GremlinShiftAccent", Brushes.Aquamarine);
        context.DrawRoundedRectangle(background, new Pen(IsKeyboardFocused ? accent : border, 1),
            new Rect(0.5, 0.5, frame.Width - 1, frame.Height - 1), 5, 5);

        var gridPen = new Pen(border, 0.7);
        var zeroPen = new Pen(muted, 0.9);
        for (int tick = -2; tick <= 2; tick++)
        {
            double value = tick / 2d;
            var coordinate = ToScreen(new RuntimeCurvePoint(value, value));
            var pen = tick == 0 ? zeroPen : gridPen;
            context.DrawLine(pen, new Point(coordinate.X, plot.Top), new Point(coordinate.X, plot.Bottom));
            context.DrawLine(pen, new Point(plot.Left, coordinate.Y), new Point(plot.Right, coordinate.Y));
            if (tick % 2 == 0)
            {
                var label = Text(value.ToString("+0;-0;0", CultureInfo.InvariantCulture), muted);
                context.DrawText(label, new Point(coordinate.X - label.Width / 2, plot.Bottom + 4));
                context.DrawText(label, new Point(plot.Left - label.Width - 7, coordinate.Y - label.Height / 2));
            }
        }

        var inputLabel = Text("Input", muted);
        context.DrawText(inputLabel, new Point(plot.Left + (plot.Width - inputLabel.Width) / 2, plot.Bottom + 17));
        var outputLabel = Text("Output", muted);
        var rotatedCenter = new Point(11, plot.Top + plot.Height / 2);
        context.PushTransform(new RotateTransform(-90, rotatedCenter.X, rotatedCenter.Y));
        context.DrawText(outputLabel, new Point(rotatedCenter.X - outputLabel.Width / 2, rotatedCenter.Y - outputLabel.Height / 2));
        context.Pop();

        var shapePen = new Pen(accent, 2);
        if (calibrated is { } fullTransfer)
        {
            var previewPen = new Pen(preview, 1.4) { DashStyle = DashStyles.Dash };
            DrawTransfer(context, fullTransfer, previewPen, plot);
            var legend = Text("Calibrated output", preview);
            var legendPosition = new Point(plot.Right - legend.Width - 4, plot.Top + 3);
            context.DrawRectangle(background, null, new Rect(legendPosition, new Size(legend.Width, legend.Height)));
            context.DrawText(legend, legendPosition);
        }
        DrawTransfer(context, shape, shapePen, plot);

        if (IsBezier)
        {
            var handlePen = new Pen(muted, 1) { DashStyle = DashStyles.Dot };
            for (int i = 0; i + 3 < points.Count; i += 3)
            {
                context.DrawLine(handlePen, ToScreen(points[i]), ToScreen(points[i + 1]));
                context.DrawLine(handlePen, ToScreen(points[i + 2]), ToScreen(points[i + 3]));
            }
        }
        for (int i = 0; i < points.Count; i++)
            if (i != selected)
                DrawMarker(context, i, accent, background, muted);
        if (selected >= 0)
        {
            context.DrawEllipse(null, new Pen(focus, 1.4), ToScreen(points[selected]), 8, 8);
            DrawMarker(context, selected, accent, background, focus);
        }
        if (liveInput is { } live)
        {
            var marker = ToScreen(new RuntimeCurvePoint(live, (calibrated ?? shape).Apply(live)));
            var line = new Pen(preview, 1) { DashStyle = DashStyles.Dot };
            context.DrawLine(line, new Point(marker.X, plot.Bottom), marker);
            context.DrawLine(line, new Point(plot.Left, marker.Y), marker);
            context.DrawEllipse(preview, new Pen(background, 1.5), marker, 5, 5);
        }
    }

    private void DrawTransfer(DrawingContext context, RuntimeAxisTransfer transfer, Pen pen, Rect plot)
    {
        int steps = Math.Clamp((int)plot.Width, 64, 480);
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(ToScreen(new RuntimeCurvePoint(-1, transfer.Apply(-1))), false, false);
            for (int step = 1; step <= steps; step++)
            {
                double x = 2d * step / steps - 1;
                path.LineTo(ToScreen(new RuntimeCurvePoint(x, transfer.Apply(x))), true, false);
            }
        }
        geometry.Freeze();
        context.DrawGeometry(null, pen, geometry);
    }

    private void DrawMarker(DrawingContext context, int index, Brush accent, Brush background, Brush outline)
    {
        var center = ToScreen(points[index]);
        if (!IsBezier || index % 3 == 0)
        {
            context.DrawEllipse(accent, new Pen(background, 1), center, 4.7, 4.7);
            return;
        }

        var diamond = new StreamGeometry();
        using (var path = diamond.Open())
        {
            path.BeginFigure(new Point(center.X, center.Y - 4), true, true);
            path.LineTo(new Point(center.X + 4, center.Y), true, false);
            path.LineTo(new Point(center.X, center.Y + 4), true, false);
            path.LineTo(new Point(center.X - 4, center.Y), true, false);
        }
        diamond.Freeze();
        context.DrawGeometry(background, new Pen(outline, 1), diamond);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (dragPoints is not null)
            return;
        var position = e.GetPosition(this);
        var hit = HitTestPoint(position);
        if (hit < 0 && !Plot.Contains(position))
            return;
        Focus();
        if (hit >= 0)
            Select(hit);
        else
            AddPoint(FromScreen(position));

        if (selected >= 0 && CaptureMouse())
        {
            dragOrigin = position;
            dragPoints = points.ToArray();
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        if (dragPoints is { } original && e.LeftButton == MouseButtonState.Pressed)
        {
            var plot = Plot;
            if (plot.Width < 1 || plot.Height < 1)
                return;
            var start = original[selected];
            var delta = position - dragOrigin;
            MovePoint(start with { X = start.X + 2 * delta.X / plot.Width, Y = start.Y - 2 * delta.Y / plot.Height }, original);
            e.Handled = true;
        }
        else
            Cursor = HitTestPoint(position) >= 0 ? Cursors.SizeAll : Cursors.Cross;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (dragPoints is null)
            return;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        dragPoints = null;
        base.OnLostMouseCapture(e);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (dragPoints is not null)
        {
            e.Handled = true;
            return;
        }
        Focus();
        Select(HitTestPoint(e.GetPosition(this)));
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusedChanged(e);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (dragPoints is not null)
            return;
        switch (e.Key)
        {
            case Key.Delete:
            case Key.Back:
                RemovePoint();
                break;
            case Key.Home:
                Select(0);
                break;
            case Key.End:
                Select(points.Count - 1);
                break;
            case Key.Insert:
            case Key.Space:
                AddPointNearSelection();
                break;
            case Key.Left:
            case Key.Right:
            case Key.Up:
            case Key.Down:
                EditWithArrowKey(e.Key);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void EditWithArrowKey(Key key)
    {
        if (selected < 0)
        {
            Select(0);
            return;
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            Select(Math.Clamp(selected + (key is Key.Left or Key.Down ? -1 : 1), 0, points.Count - 1));
            return;
        }
        var current = points[selected];
        double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 0.1 : 0.02;
        MovePoint(key switch
        {
            Key.Left => current with { X = current.X - step },
            Key.Right => current with { X = current.X + step },
            Key.Up => current with { Y = current.Y + step },
            _ => current with { Y = current.Y - step }
        }, points);
    }

    private void AddPointNearSelection()
    {
        int stride = Stride;
        int left = Math.Clamp(Math.Max(0, selected) / stride * stride, 0, points.Count - 1 - stride);
        double center = (points[left].X + points[left + stride].X) / 2;
        AddPoint(new RuntimeCurvePoint(center, shape.Apply(center)));
    }

    private void AddPoint(RuntimeCurvePoint point)
    {
        int stride = Stride;
        int added = Symmetric ? 2 * stride : stride;
        if (points.Count + added > MaximumPoints || point.X <= points[0].X || point.X >= points[^1].X)
        {
            Select(-1);
            return;
        }

        if (Symmetric && point.X == 0)
        {
            Select(CenterAnchor());
            return;
        }
        int right = RightAnchor(point.X);
        int left = right - stride;
        double gap = Math.Min(PointGap, (points[right].X - points[left].X) / 3);
        point = point with { X = Math.Clamp(point.X, points[left].X + gap, points[right].X - gap) };
        if (point.X <= points[left].X || point.X >= points[right].X)
            return;
        InsertAnchor(right, point);
        if (Symmetric)
        {
            MirrorHalf(point.X > 0);
            right = RightAnchor(point.X);
        }
        Select(right);
        Publish();
    }

    private int RightAnchor(double x)
    {
        int right = Stride;
        while (points[right].X < x)
            right += Stride;
        return right;
    }

    private void InsertAnchor(int right, RuntimeCurvePoint point)
    {
        if (IsBezier)
            SplitBezierSegment(right - Stride, point);
        else
            points.Insert(right, point);
    }

    private int CenterAnchor()
    {
        for (int index = 0; index < points.Count; index += Stride)
            if (points[index].X == 0)
                return index;
        return -1;
    }

    private void EnsureCenterAnchor()
    {
        if (CenterAnchor() >= 0)
            return;
        var center = new RuntimeCurvePoint(0, 0);
        if (points[0].X < 0 && points[^1].X > 0)
        {
            InsertAnchor(RightAnchor(0), center);
            return;
        }

        bool prepend = points[0].X > 0;
        var endpoint = prepend ? points[0] : points[^1];
        var segment = prepend ? Connect(center, endpoint)[..^1] : Connect(endpoint, center)[1..];
        points.InsertRange(prepend ? 0 : points.Count, segment);
    }

    private RuntimeCurvePoint[] Connect(RuntimeCurvePoint left, RuntimeCurvePoint right) => IsBezier
        ? [left, Interpolate(left, right, 1d / 3), Interpolate(left, right, 2d / 3), right]
        : [left, right];

    private void MirrorHalf(bool keepPositive)
    {
        int center = CenterAnchor();
        var origin = new RuntimeCurvePoint(0, 0);
        var half = keepPositive ? points.Skip(center + 1).ToArray() : points.Take(center).ToArray();
        if (half.Length == 0)
        {
            double edge = keepPositive ? 1 : -1;
            var endpoint = new RuntimeCurvePoint(edge, shape.Apply(edge));
            half = keepPositive ? Connect(origin, endpoint)[1..] : Connect(endpoint, origin)[..^1];
        }
        if (half.Length * 2 + 1 > MaximumPoints)
            throw new InvalidOperationException("Remove some points before enabling symmetry.");
        var reflected = half.Reverse().Select(point => new RuntimeCurvePoint(-point.X, -point.Y)).ToArray();
        points.Clear();
        points.AddRange(keepPositive ? reflected : half);
        points.Add(origin);
        points.AddRange(keepPositive ? half : reflected);
    }

    private void SplitBezierSegment(int left, RuntimeCurvePoint point)
    {
        var start = points[left];
        var outgoing = points[left + 1];
        var incoming = points[left + 2];
        var end = points[left + 3];
        double low = 0;
        double high = 1;
        for (int iteration = 0; iteration < 48; iteration++)
        {
            double middle = (low + high) / 2;
            if (BezierX(start, outgoing, incoming, end, middle) < point.X)
                low = middle;
            else
                high = middle;
        }
        double ratio = (low + high) / 2;
        var a = Interpolate(start, outgoing, ratio);
        var b = Interpolate(outgoing, incoming, ratio);
        var c = Interpolate(incoming, end, ratio);
        var d = Interpolate(a, b, ratio);
        var e = Interpolate(b, c, ratio);
        double yShift = point.Y - Interpolate(d, e, ratio).Y;
        points[left + 1] = a with { X = Math.Min(a.X, point.X) };
        points[left + 2] = new(Math.Min(d.X, point.X), Limit(d.Y + yShift));
        points.InsertRange(left + 3,
            [point, new RuntimeCurvePoint(Math.Max(e.X, point.X), Limit(e.Y + yShift)), c with { X = Math.Max(c.X, point.X) }]);
    }

    private void MovePoint(RuntimeCurvePoint desired, IReadOnlyList<RuntimeCurvePoint> reference)
    {
        int center = Symmetric ? CenterAnchor() : -1;
        if (selected == center)
            return;
        var original = reference[selected];
        desired = desired with { Y = Limit(desired.Y) };
        bool endpoint = selected == 0 || selected == points.Count - 1;
        bool anchor = !IsBezier || selected % 3 == 0;
        if (endpoint)
            desired = desired with { X = original.X };
        else if (anchor)
        {
            int stride = IsBezier ? 3 : 1;
            double left = reference[selected - stride].X;
            double right = reference[selected + stride].X;
            double gap = Math.Min(PointGap, (right - left) / 3);
            double minimum = Math.Min(left + gap, original.X);
            double maximum = Math.Max(right - gap, original.X);
            if (IsBezier)
            {
                minimum = Math.Max(minimum, Math.Min(original.X, reference[selected - 2].X + (original.X - reference[selected - 1].X)));
                maximum = Math.Min(maximum, Math.Max(original.X, reference[selected + 2].X - (reference[selected + 1].X - original.X)));
            }
            double x = Math.Clamp(desired.X, minimum, maximum);
            desired = desired with { X = x > left && x < right ? x : original.X };
        }
        else
            desired = desired with { X = Math.Clamp(desired.X, reference[selected - 1].X, reference[selected + 1].X) };

        bool changed = points[selected] != desired;
        if (IsBezier && anchor)
        {
            if (selected > 0)
                changed |= MoveHandle(selected - 1, reference, original, desired);
            if (selected + 1 < points.Count)
                changed |= MoveHandle(selected + 1, reference, original, desired);
        }
        if (!changed)
            return;
        points[selected] = desired;
        if (Symmetric)
            MirrorHalf(selected > center);
        Publish();
    }

    private bool MoveHandle(int index, IReadOnlyList<RuntimeCurvePoint> reference, RuntimeCurvePoint anchor, RuntimeCurvePoint desired)
    {
        var original = reference[index];
        double x = original.X + (desired.X - anchor.X);
        x = index < selected ? Math.Clamp(x, reference[index - 1].X, desired.X)
            : Math.Clamp(x, desired.X, reference[index + 1].X);
        var updated = new RuntimeCurvePoint(x, Limit(original.Y + (desired.Y - anchor.Y)));
        if (points[index] == updated)
            return false;
        points[index] = updated;
        return true;
    }

    private bool CanRemovePoint() => selected > 0 && selected < points.Count - 1 && selected % Stride == 0 &&
        (!Symmetric || selected != CenterAnchor());

    private void RemovePoint()
    {
        if (!CanRemovePoint())
            return;
        int center = Symmetric ? CenterAnchor() : -1;
        bool positive = selected > center;
        if (IsBezier)
            points.RemoveRange(selected - 1, Stride);
        else
            points.RemoveAt(selected);
        if (Symmetric)
        {
            MirrorHalf(positive);
            Select(CenterAnchor());
        }
        else
            Select(selected - Stride);
        Publish();
    }

    private int HitTestPoint(Point pointer)
    {
        double best = HitRadius * HitRadius;
        int hit = -1;
        for (int i = 0; i < points.Count; i++)
        {
            var distance = pointer - ToScreen(points[i]);
            double squared = distance.LengthSquared;
            if (squared < best || (squared == best && i == selected))
            {
                best = squared;
                hit = i;
            }
        }
        return hit;
    }

    private void Select(int index)
    {
        if (selected == index)
            return;
        selected = index;
        InvalidateVisual();
    }

    private void Publish()
    {
        RebuildTransfer();
        InvalidateVisual();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildTransfer()
    {
        var curve = Curve;
        shape = new RuntimeAxisTransfer(curve with { Invert = false, Minimum = -1, LowerDeadzone = 0, UpperDeadzone = 0, Maximum = 1 });
        calibrated = HasCalibration ? new RuntimeAxisTransfer(curve) : null;
    }

    private FormattedText Text(string value, Brush brush) => new(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        labelFont, 10, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private Brush ResourceBrush(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private bool IsBezier => settings.Kind == RuntimeCurveKind.CubicBezier;
    private int Stride => IsBezier ? 3 : 1;
    private bool HasCalibration => settings.Invert || settings.Minimum != -1 || settings.LowerDeadzone != 0 ||
        settings.UpperDeadzone != 0 || settings.Maximum != 1;
    private Rect Plot => new(39, 13, Math.Max(0, ActualWidth - 55), Math.Max(0, ActualHeight - 48));

    private Point ToScreen(RuntimeCurvePoint point)
    {
        var plot = Plot;
        return new Point(plot.Left + (point.X + 1) * plot.Width / 2, plot.Top + (1 - point.Y) * plot.Height / 2);
    }

    private RuntimeCurvePoint FromScreen(Point pointer)
    {
        var plot = Plot;
        return new RuntimeCurvePoint(Limit(2 * (pointer.X - plot.Left) / plot.Width - 1),
            Limit(1 - 2 * (pointer.Y - plot.Top) / plot.Height));
    }

    private static RuntimeCurvePoint Interpolate(RuntimeCurvePoint start, RuntimeCurvePoint end, double ratio) =>
        new(start.X + (end.X - start.X) * ratio, start.Y + (end.Y - start.Y) * ratio);

    private static double BezierX(RuntimeCurvePoint p0, RuntimeCurvePoint p1, RuntimeCurvePoint p2, RuntimeCurvePoint p3, double t)
    {
        double s = 1 - t;
        return p0.X * s * s * s + 3 * p1.X * s * s * t + 3 * p2.X * s * t * t + p3.X * t * t * t;
    }

    private static double Limit(double value) => Math.Clamp(value, -1, 1);
}
