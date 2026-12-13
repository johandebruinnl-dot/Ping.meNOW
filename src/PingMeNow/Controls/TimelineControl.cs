using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PingMeNow.Core.Model;
using PingMeNow.Theme;

namespace PingMeNow.Controls;

/// <summary>
/// Latency over time for one target (its destination, or one hop). Latency is a line with a soft
/// min-max band; packet loss has its own lane underneath, so the two never share an axis.
/// In compact mode it is a bare sparkline for table rows.
/// </summary>
public sealed class TimelineControl : FrameworkElement
{
    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target), typeof(Target), typeof(TimelineControl), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HopProperty = DependencyProperty.Register(
        nameof(Hop), typeof(int), typeof(TimelineControl), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CompactProperty = DependencyProperty.Register(
        nameof(Compact), typeof(bool), typeof(TimelineControl), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public Target? Target { get => (Target?)GetValue(TargetProperty); set => SetValue(TargetProperty, value); }
    /// <summary>Hop number to plot; 0 plots the destination.</summary>
    public int Hop { get => (int)GetValue(HopProperty); set => SetValue(HopProperty, value); }
    public bool Compact { get => (bool)GetValue(CompactProperty); set => SetValue(CompactProperty, value); }

    /// <summary>Raised when the user asks to remove this (hop) timeline.</summary>
    public event Action<TimelineControl>? HideRequested;

    private const double GutterLeft = 46, GutterRight = 12, CaptionHeight = 24, LaneHeight = 12, LaneGap = 5, AxisHeight = 20;

    private TimeBucket[] _buckets = new TimeBucket[256];
    private Point? _hover;
    private bool _dragging;
    private double _dragStartX;
    private long _dragStartEnd;
    private Rect _plot;
    private long _fromTicks, _toTicks;

    public TimelineControl()
    {
        Loaded += (_, _) => { Services.View.Tick += OnTick; Services.View.Changed += OnTick; Palette.Changed += OnTick; };
        Unloaded += (_, _) => { Services.View.Tick -= OnTick; Services.View.Changed -= OnTick; Palette.Changed -= OnTick; };
        ClipToBounds = true;
    }

    private void OnTick() => InvalidateVisual();

    private ChunkedBuffer<float>? SeriesOf(Target t)
    {
        if (Hop <= 0) return t.Final;
        return Hop <= t.Hops.Count ? t.Hops[Hop - 1].Samples : null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? 300 : availableSize.Width;
        double h = double.IsInfinity(availableSize.Height) ? (Compact ? 26 : 150) : availableSize.Height;
        return new Size(w, h);
    }

    // ------------------------------------------------------------------ rendering

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 8 || h < 8) return;
        // A transparent background makes the whole area hit-testable.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        var target = Target;
        if (target is null) return;
        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var view = Services.View;
        var now = DateTime.UtcNow;
        (_fromTicks, _toTicks) = view.VisibleTicks(now);

        if (Compact) RenderCompact(dc, target, w, h);
        else RenderFull(dc, target, w, h, ppd, now);
    }

    private int FillBuckets(Target target, double plotWidth, out float peak, out SeriesStats stats, out string caption)
    {
        int columns = (int)Math.Clamp(Math.Floor(plotWidth), 1, 4000);
        if (_buckets.Length < columns) _buckets = new TimeBucket[columns];
        peak = 0;
        stats = SeriesStats.Empty;
        lock (target.Sync)
        {
            var series = SeriesOf(target);
            if (series is not null)
            {
                peak = Timeline.FillBuckets(target, series, _fromTicks, _toTicks, _buckets, columns);
                var (from, to) = target.IndexRange(_fromTicks, _toTicks);
                stats = Stats.Compute(series, from, to);
            }
            else
            {
                Array.Clear(_buckets, 0, columns);
            }

            if (Hop <= 0)
            {
                string address = target.Address?.ToString() ?? "";
                caption = "Destination  ·  " + target.DisplayName + (address.Length == 0 || address == target.DisplayName ? "" : "  ·  " + address);
            }
            else
            {
                var address = Hop <= target.Hops.Count ? target.Hops[Hop - 1].Address : null;
                string name = address is null ? "" : Core.Net.DnsCache.Shared.Peek(address) ?? "";
                caption = $"Hop {Hop}" + (address is null ? "  ·  no reply" : "  ·  " + address) + (name.Length > 0 ? "  ·  " + name : "");
            }
        }
        return columns;
    }

    private void RenderCompact(DrawingContext dc, Target target, double w, double h)
    {
        const double lane = 4;
        var plot = new Rect(0, 2, w, Math.Max(4, h - lane - 5));
        int columns = FillBuckets(target, plot.Width, out float peak, out _, out _);
        double yMax = Math.Max(peak * 1.15, 10);
        DrawSeries(dc, plot, columns, yMax, thin: true);
        DrawLossLane(dc, new Rect(0, h - lane - 1, w, lane), columns, minHeight: lane);
    }

    private void RenderFull(DrawingContext dc, Target target, double w, double h, double ppd, DateTime now)
    {
        var view = Services.View;
        var display = Services.Settings.Display;
        _plot = new Rect(GutterLeft, CaptionHeight, Math.Max(10, w - GutterLeft - GutterRight),
            Math.Max(20, h - CaptionHeight - LaneGap - LaneHeight - AxisHeight));
        var plot = _plot;
        var lane = new Rect(plot.Left, plot.Bottom + LaneGap, plot.Width, LaneHeight);

        int columns = FillBuckets(target, plot.Width, out float peak, out var stats, out string caption);
        double yMax = Draw.NiceCeiling(Math.Max(peak * 1.12, 10));
        double Y(double ms) => plot.Bottom - Math.Min(ms / yMax, 1) * plot.Height;

        // caption: what this graph is, and its numbers for the visible period
        Draw.Text(dc, caption, plot.Left, 4, Palette.TextBrush, 12, ppd, bold: true, maxWidth: Math.Max(60, plot.Width - 250));
        if (stats.HasData)
        {
            string summary = (stats.Replies > 0 ? $"avg {Fmt.MsAvg(stats.Avg)} ms    max {Fmt.Ms(stats.Max)} ms    " : "") + $"loss {Fmt.Pct(stats.LossPct)}%";
            Draw.Text(dc, summary, plot.Right, 5, Palette.TextDimBrush, 11.5, ppd, align: 1);
        }

        // threshold zones: a faint wash plus a hairline, so "slow" is visible without shouting
        if (display.WarnMs < yMax)
        {
            double top = Y(Math.Min(display.BadMs, yMax)), bottom = Y(display.WarnMs);
            dc.DrawRectangle(Palette.WarnBandBrush, null, new Rect(plot.Left, top, plot.Width, bottom - top));
            dc.DrawLine(Palette.WarnLinePen, new Point(plot.Left, Draw.Snap(bottom)), new Point(plot.Right, Draw.Snap(bottom)));
        }
        if (display.BadMs < yMax)
        {
            double bottom = Y(display.BadMs);
            dc.DrawRectangle(Palette.BadBandBrush, null, new Rect(plot.Left, plot.Top, plot.Width, bottom - plot.Top));
            dc.DrawLine(Palette.BadLinePen, new Point(plot.Left, Draw.Snap(bottom)), new Point(plot.Right, Draw.Snap(bottom)));
        }

        // horizontal grid + y labels
        double step = Draw.NiceStep(yMax, plot.Height < 90 ? 2 : 4);
        for (double v = 0; v <= yMax + step * 0.01; v += step)
        {
            double y = Draw.Snap(Y(v));
            dc.DrawLine(v == 0 ? Palette.AxisPen : Palette.GridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            string label = v.ToString(step < 1 ? "0.0" : step % 1 != 0 ? "0.#" : "0") + (v + step > yMax + step * 0.01 ? " ms" : "");
            Draw.Text(dc, label, plot.Left - 6, y - 8, Palette.TextDimBrush, 11, ppd, align: 1);
        }

        // time axis
        double seconds = (_toTicks - _fromTicks) / (double)TimeSpan.TicksPerSecond;
        int tick = Draw.TimeStep(seconds, plot.Width, 84);
        long tickTicks = tick * TimeSpan.TicksPerSecond;
        var offset = TimeZoneInfo.Local.GetUtcOffset(now).Ticks;
        long first = ((_fromTicks + offset) / tickTicks + 1) * tickTicks - offset;
        bool firstLabel = true;
        for (long t = first; t <= _toTicks; t += tickTicks)
        {
            double x = Draw.Snap(plot.Left + (t - _fromTicks) / (double)(_toTicks - _fromTicks) * plot.Width);
            dc.DrawLine(Palette.GridPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
            dc.DrawLine(Palette.AxisPen, new Point(x, lane.Bottom), new Point(x, lane.Bottom + 3));
            if (x > plot.Left + 24 && x < plot.Right - 24)
                Draw.Text(dc, Draw.TimeLabel(new DateTime(t, DateTimeKind.Utc).ToLocalTime(), tick, firstLabel), x, lane.Bottom + 4, Palette.TextDimBrush, 11, ppd, align: 0);
            firstLabel = false;
        }

        // the period the statistics cover
        var (focusFrom, focusTo) = view.FocusTicks(now);
        bool explicitFocus = view.FocusPeriod is not null;
        if (explicitFocus || (view.FocusSeconds > 0 && view.FocusSeconds < view.WindowSeconds))
        {
            double x0 = Math.Clamp(TimeToX(focusFrom), plot.Left, plot.Right);
            double x1 = Math.Clamp(TimeToX(Math.Min(focusTo, _toTicks)), plot.Left, plot.Right);
            if (x1 - x0 >= 1)
            {
                if (explicitFocus)
                {
                    dc.DrawRectangle(Palette.FocusBrush, null, new Rect(x0, plot.Top, x1 - x0, lane.Bottom - plot.Top));
                    dc.DrawLine(Palette.FocusPen, new Point(Draw.Snap(x0), plot.Top), new Point(Draw.Snap(x0), lane.Bottom));
                    dc.DrawLine(Palette.FocusPen, new Point(Draw.Snap(x1), plot.Top), new Point(Draw.Snap(x1), lane.Bottom));
                }
                dc.DrawRectangle(Palette.SeriesBrush, null, new Rect(x0, plot.Top - 2, x1 - x0, 2));
            }
        }

        DrawSeries(dc, plot, columns, yMax, thin: false);

        // loss lane
        Draw.Text(dc, "loss", plot.Left - 6, lane.Top - 2, Palette.TextFaintBrush, 10.5, ppd, align: 1);
        dc.DrawLine(Palette.GridPen, new Point(lane.Left, Draw.Snap(lane.Bottom)), new Point(lane.Right, Draw.Snap(lane.Bottom)));
        DrawLossLane(dc, lane, columns, minHeight: 3);

        if (!stats.HasData)
        {
            string message;
            lock (target.Sync)
                message = target.State switch
                {
                    TargetState.Paused => "Paused",
                    TargetState.Excluded => "Excluded: this device is on the never-ping list (Settings), so nothing is sent to it",
                    TargetState.ResolveFailed => target.Error ?? "Name lookup failed",
                    TargetState.Resolving => "Looking up the address…",
                    _ => target.Times.End == 0 ? "Waiting for the first samples…" : "No samples in this period",
                };
            Draw.Text(dc, message, plot.Left + plot.Width / 2, plot.Top + plot.Height / 2 - 9, Palette.TextDimBrush, 12.5, ppd, align: 0);
        }

        // comments: a small flag on the baseline
        Comment? hoveredComment = null;
        List<Comment>? comments = null;
        lock (target.Sync)
        {
            if (target.Comments.Count > 0) comments = target.Comments.Where(c => c.TimeUtc.Ticks >= _fromTicks && c.TimeUtc.Ticks <= _toTicks).ToList();
        }
        if (comments is not null)
        {
            foreach (var c in comments)
            {
                double x = TimeToX(c.TimeUtc.Ticks);
                var flag = new StreamGeometry();
                using (var g = flag.Open())
                {
                    g.BeginFigure(new Point(x - 5, plot.Bottom), true, true);
                    g.LineTo(new Point(x + 5, plot.Bottom), true, false);
                    g.LineTo(new Point(x, plot.Bottom - 8), true, false);
                }
                flag.Freeze();
                dc.DrawGeometry(Palette.TextBrush, Palette.SurfaceRingPen, flag);
                if (_hover is { } hp && Math.Abs(hp.X - x) <= 6) hoveredComment = c;
            }
        }

        if (_hover is { } p && p.X >= plot.Left && p.X <= plot.Right && !_dragging)
            DrawHover(dc, plot, lane, columns, p, ppd, hoveredComment);
    }

    private double TimeToX(long ticks) => _plot.Left + (ticks - _fromTicks) / (double)(_toTicks - _fromTicks) * _plot.Width;

    private long XToTime(double x) => _fromTicks + (long)((x - _plot.Left) / _plot.Width * (_toTicks - _fromTicks));

    /// <summary>Draws the min-max band, the wash under the line and the average line, one run of data at a time.</summary>
    private void DrawSeries(DrawingContext dc, Rect plot, int columns, double yMax, bool thin)
    {
        double colW = plot.Width / columns;
        double Y(double ms) => plot.Bottom - Math.Min(ms / yMax, 1) * plot.Height;

        var band = new StreamGeometry();
        var wash = new StreamGeometry();
        var line = new StreamGeometry();
        var dots = new List<Point>();

        using (var gb = band.Open())
        using (var gw = wash.Open())
        using (var gl = line.Open())
        {
            int c = 0;
            while (c < columns)
            {
                if (_buckets[c].Replies == 0) { c++; continue; }
                int start = c;
                while (c < columns && _buckets[c].Replies > 0) c++;
                int end = c; // exclusive

                double x0 = plot.Left + start * colW, x1 = plot.Left + end * colW;
                if (end - start == 1 && colW < 3)
                {
                    dots.Add(new Point(x0 + colW / 2, Y(_buckets[start].Avg)));
                    continue;
                }

                // average line (stepped per column centre) and the wash beneath it
                gl.BeginFigure(new Point(x0, Y(_buckets[start].Avg)), false, false);
                gw.BeginFigure(new Point(x0, plot.Bottom), true, true);
                gw.LineTo(new Point(x0, Y(_buckets[start].Avg)), false, false);
                for (int i = start; i < end; i++)
                {
                    var pt = new Point(plot.Left + (i + 0.5) * colW, Y(_buckets[i].Avg));
                    gl.LineTo(pt, true, true);
                    gw.LineTo(pt, false, false);
                }
                gl.LineTo(new Point(x1, Y(_buckets[end - 1].Avg)), true, true);
                gw.LineTo(new Point(x1, Y(_buckets[end - 1].Avg)), false, false);
                gw.LineTo(new Point(x1, plot.Bottom), false, false);

                if (!thin)
                {
                    // min-max band: along the maxima, back along the minima
                    gb.BeginFigure(new Point(x0, Y(_buckets[start].Max)), true, true);
                    for (int i = start; i < end; i++) gb.LineTo(new Point(plot.Left + (i + 0.5) * colW, Y(_buckets[i].Max)), false, false);
                    gb.LineTo(new Point(x1, Y(_buckets[end - 1].Max)), false, false);
                    gb.LineTo(new Point(x1, Y(_buckets[end - 1].Min)), false, false);
                    for (int i = end - 1; i >= start; i--) gb.LineTo(new Point(plot.Left + (i + 0.5) * colW, Y(_buckets[i].Min)), false, false);
                    gb.LineTo(new Point(x0, Y(_buckets[start].Min)), false, false);
                }
            }
        }
        band.Freeze(); wash.Freeze(); line.Freeze();

        dc.PushClip(new RectangleGeometry(new Rect(plot.Left, plot.Top - 1, plot.Width, plot.Height + 2)));
        dc.DrawGeometry(Palette.SeriesWashBrush, null, wash);
        if (!thin) dc.DrawGeometry(Palette.SeriesRangeBrush, null, band);
        dc.DrawGeometry(null, thin ? Palette.SeriesThinPen : Palette.SeriesPen, line);
        foreach (var d in dots) dc.DrawEllipse(Palette.SeriesBrush, null, d, thin ? 1.2 : 1.6, thin ? 1.2 : 1.6);
        dc.Pop();
    }

    /// <summary>Packet loss per time slice: bar height = share of packets lost in that slice.</summary>
    private void DrawLossLane(DrawingContext dc, Rect lane, int columns, double minHeight)
    {
        double colW = lane.Width / columns;
        int c = 0;
        while (c < columns)
        {
            if (_buckets[c].Lost == 0) { c++; continue; }
            int start = c;
            double height = Math.Max(minHeight, Math.Round(lane.Height * _buckets[c].LossFraction));
            while (c < columns && _buckets[c].Lost > 0 && Math.Max(minHeight, Math.Round(lane.Height * _buckets[c].LossFraction)) == height) c++;
            double x0 = lane.Left + start * colW;
            double width = Math.Max(1.5, (c - start) * colW);
            dc.DrawRectangle(Palette.BadBrush, null, new Rect(x0, lane.Bottom - height, width, height));
        }
    }

    private void DrawHover(DrawingContext dc, Rect plot, Rect lane, int columns, Point p, double ppd, Comment? comment)
    {
        double x = Draw.Snap(p.X);
        dc.DrawLine(Palette.CrosshairPen, new Point(x, plot.Top), new Point(x, lane.Bottom));

        int col = (int)Math.Clamp((p.X - plot.Left) / plot.Width * columns, 0, columns - 1);
        var b = _buckets[col];
        var when = new DateTime(XToTime(p.X), DateTimeKind.Utc).ToLocalTime();
        var lines = new List<(string Text, bool Strong)>
        {
            (when.Date == DateTime.Today ? when.ToString("HH:mm:ss") : when.ToString("ddd d MMM  HH:mm:ss"), false),
        };
        if (!b.HasData) lines.Add(("no samples", false));
        else
        {
            if (b.Replies > 0)
            {
                lines.Add((b.Replies == 1 || b.Min == b.Max ? $"{Fmt.Ms(b.Avg)} ms" : $"avg {Fmt.MsAvg(b.Avg)} ms", true));
                if (b.Min != b.Max) lines.Add(($"min {Fmt.Ms(b.Min)}  ·  max {Fmt.Ms(b.Max)} ms", false));
            }
            if (b.Lost > 0)
                lines.Add((b.Replies == 0 && b.Lost == 1 ? "packet lost" : $"loss {Fmt.Pct(100.0 * b.LossFraction)}%  ({b.Lost} of {b.Lost + b.Replies})", b.Replies == 0));
        }
        if (comment is not null) lines.Add(("Note: " + comment.Text, false));

        var formatted = lines.Select(l => Draw.Format(l.Text, 12, l.Strong ? Palette.TextBrush : Palette.TextDimBrush, ppd, l.Strong, maxWidth: 320)).ToList();
        double boxW = formatted.Max(f => f.WidthIncludingTrailingWhitespace) + 18;
        double boxH = formatted.Sum(f => f.Height) + 12;
        double left = p.X + 12 + boxW > plot.Right ? p.X - 12 - boxW : p.X + 12;
        double top = Math.Clamp(p.Y - boxH / 2, plot.Top, Math.Max(plot.Top, lane.Bottom - boxH));
        var box = new Rect(Math.Round(left), Math.Round(top), Math.Round(boxW), Math.Round(boxH));
        dc.DrawRoundedRectangle(Palette.SurfaceAltBrush, Palette.AxisPen, box, 5, 5);
        double y = box.Top + 6;
        foreach (var f in formatted)
        {
            dc.DrawText(f, new Point(box.Left + 9, Math.Round(y)));
            y += f.Height;
        }

        if (b.Replies > 0)
        {
            double yMax = Draw.NiceCeiling(Math.Max(PeakOfBuckets(columns) * 1.12, 10));
            double cy = plot.Bottom - Math.Min(b.Avg / yMax, 1) * plot.Height;
            dc.DrawEllipse(Palette.SeriesBrush, Palette.SurfaceRingPen, new Point(p.X, cy), 4.5, 4.5);
        }
    }

    private float PeakOfBuckets(int columns)
    {
        float peak = 0;
        for (int i = 0; i < columns; i++)
            if (_buckets[i].Replies > 0 && _buckets[i].Max > peak) peak = _buckets[i].Max;
        return peak;
    }

    // ------------------------------------------------------------------ interaction

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Compact) return;
        var p = e.GetPosition(this);
        if (IsMouseCaptured)
        {
            double dx = p.X - _dragStartX;
            if (!_dragging && Math.Abs(dx) > 3) { _dragging = true; Cursor = Cursors.SizeWE; }
            if (_dragging)
            {
                var view = Services.View;
                long span = view.WindowSeconds * TimeSpan.TicksPerSecond;
                long newEnd = _dragStartEnd - (long)(dx / Math.Max(1, _plot.Width) * span);
                view.EndUtc = newEnd >= DateTime.UtcNow.Ticks ? null : new DateTime(newEnd, DateTimeKind.Utc);
            }
        }
        _hover = p;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Compact) return;
        var p = e.GetPosition(this);
        if (e.ClickCount == 2)
        {
            ToggleFocusAt(p.X);
            e.Handled = true;
            return;
        }
        _dragStartX = p.X;
        _dragStartEnd = Services.View.EndTicks(DateTime.UtcNow);
        _dragging = false;
        CaptureMouse();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture();
        _dragging = false;
        Cursor = null;
    }

    private void ToggleFocusAt(double x)
    {
        var view = Services.View;
        long t = XToTime(x);
        if (view.FocusPeriod is { } current && t >= current.From.Ticks && t <= current.To.Ticks)
        {
            view.FocusPeriod = null;
            return;
        }
        int seconds = view.FocusSeconds > 0 ? view.FocusSeconds : Math.Max(10, view.WindowSeconds / 6);
        long half = seconds * TimeSpan.TicksPerSecond / 2;
        view.FocusPeriod = (new DateTime(t - half, DateTimeKind.Utc), new DateTime(t + half, DateTimeKind.Utc));
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Compact || Keyboard.Modifiers != ModifierKeys.Control && !IsMouseOverPlot(e.GetPosition(this))) return;
        var view = Services.View;
        var presets = ViewState.WindowPresets;
        int index = Array.FindIndex(presets, s => s >= view.WindowSeconds);
        if (index < 0) index = presets.Length - 1;
        int next = Math.Clamp(index + (e.Delta > 0 ? -1 : 1), 0, presets.Length - 1);
        if (presets[next] == view.WindowSeconds) return;

        // keep the moment under the cursor where it is
        long now = DateTime.UtcNow.Ticks;
        long anchor = XToTime(e.GetPosition(this).X);
        long end = view.EndTicks(new DateTime(now, DateTimeKind.Utc));
        double ratio = (double)presets[next] / view.WindowSeconds;
        long newEnd = anchor + (long)((end - anchor) * ratio);
        view.WindowSeconds = presets[next];
        view.EndUtc = newEnd >= now ? null : new DateTime(newEnd, DateTimeKind.Utc);
        e.Handled = true;
    }

    private bool IsMouseOverPlot(Point p) => p.X >= _plot.Left && p.X <= _plot.Right && p.Y >= _plot.Top && p.Y <= _plot.Bottom + LaneGap + LaneHeight;

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (Compact || Target is not { } target) return;
        var p = e.GetPosition(this);
        long clicked = XToTime(Math.Clamp(p.X, _plot.Left, _plot.Right));
        var view = Services.View;
        var menu = new ContextMenu();

        var width = new MenuItem { Header = "Graph width" };
        foreach (int s in ViewState.WindowPresets)
        {
            int seconds = s;
            var item = new MenuItem { Header = Fmt.Span(seconds), IsChecked = view.WindowSeconds == seconds };
            item.Click += (_, _) => view.WindowSeconds = seconds;
            width.Items.Add(item);
        }
        menu.Items.Add(width);

        var live = new MenuItem { Header = "Back to live", IsEnabled = !view.IsLive || view.FocusPeriod is not null };
        live.Click += (_, _) => view.BackToLive();
        menu.Items.Add(live);

        var focus = new MenuItem { Header = "Statistics for the period around here" };
        focus.Click += (_, _) => { view.FocusPeriod = null; ToggleFocusAt(p.X); };
        menu.Items.Add(focus);
        if (view.FocusPeriod is not null)
        {
            var clear = new MenuItem { Header = "Clear the selected period" };
            clear.Click += (_, _) => view.FocusPeriod = null;
            menu.Items.Add(clear);
        }
        menu.Items.Add(new Separator());

        Comment? near;
        lock (target.Sync) near = target.Comments.FirstOrDefault(c => Math.Abs(TimeToX(c.TimeUtc.Ticks) - p.X) <= 6);
        if (near is not null)
        {
            var edit = new MenuItem { Header = "Edit note…" };
            edit.Click += (_, _) =>
            {
                string? text = Dialogs.TextPrompt.Ask(Window.GetWindow(this), "Edit note", "Note shown on the timeline:", near.Text);
                if (text is null) return;
                lock (target.Sync) { near.Text = text; }
                Services.SaveWorkspace();
            };
            var delete = new MenuItem { Header = "Delete note" };
            delete.Click += (_, _) => { lock (target.Sync) target.Comments.Remove(near); Services.SaveWorkspace(); InvalidateVisual(); };
            menu.Items.Add(edit);
            menu.Items.Add(delete);
        }
        else
        {
            var add = new MenuItem { Header = "Add note here…" };
            add.Click += (_, _) =>
            {
                string? text = Dialogs.TextPrompt.Ask(Window.GetWindow(this), "Add note", "Note shown on the timeline (for example what changed at this time):", "");
                if (string.IsNullOrWhiteSpace(text)) return;
                lock (target.Sync) target.Comments.Add(new Comment { TimeUtc = new DateTime(clicked, DateTimeKind.Utc), Text = text.Trim() });
                Services.SaveWorkspace();
                InvalidateVisual();
            };
            menu.Items.Add(add);
        }

        var copy = new MenuItem { Header = "Copy graph as image" };
        copy.Click += (_, _) => CopyImage();
        menu.Items.Add(copy);

        if (Hop > 0)
        {
            menu.Items.Add(new Separator());
            var hide = new MenuItem { Header = "Hide this hop's timeline" };
            hide.Click += (_, _) => HideRequested?.Invoke(this);
            menu.Items.Add(hide);
        }

        menu.PlacementTarget = this;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void CopyImage()
    {
        try
        {
            _hover = null;
            Clipboard.SetImage(Snapshot.Render(this, Palette.SurfaceBrush));
        }
        catch (Exception)
        {
            // the clipboard can be locked by another program; nothing to do
        }
    }
}

internal static class Snapshot
{
    /// <summary>Renders an element to a bitmap at 2x for a sharp image, on the given background.</summary>
    public static BitmapSource Render(FrameworkElement element, Brush background, double scale = 2)
    {
        double w = Math.Max(1, element.ActualWidth), h = Math.Max(1, element.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(background, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, w, h));
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(w * scale), (int)Math.Ceiling(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    public static void SavePng(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(path);
        encoder.Save(stream);
    }
}
