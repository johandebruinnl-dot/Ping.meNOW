using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;
using PingMeNow.Theme;

namespace PingMeNow.Controls;

/// <summary>
/// The route to one target: a row per hop with its statistics, and beside it a latency plot on a
/// shared millisecond scale (min-max bar, average dot, last sample ring).
/// </summary>
public sealed class TraceGridControl : FrameworkElement
{
    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target), typeof(Target), typeof(TraceGridControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public Target? Target { get => (Target?)GetValue(TargetProperty); set => SetValue(TargetProperty, value); }

    /// <summary>Raised when the user toggles a hop's timeline (hop number).</summary>
    public event Action<int>? PinToggled;
    /// <summary>Raised when the user asks to monitor a hop as a target of its own.</summary>
    public event Action<string>? AddTargetRequested;

    private const double HeaderHeight = 30, RowHeight = 28, FooterHeight = 28, PadX = 12;

    private sealed class Row
    {
        public int Ttl;                 // 0 = destination row without a known hop number
        public string HopText = "";
        public IPAddress? Address;
        public string AddressText = "";
        public string Name = "";
        public SeriesStats Stats;
        public bool IsDestination;
        public bool Pinned;
        public int OtherAddresses;
        public double CarriedLoss;      // the part of this hop's loss that later hops also show
        public List<IPAddress> Seen = new();
    }

    private sealed class Column
    {
        public string Title = "";
        public double X, Width;
        public int Align = 1; // -1 left, 1 right
        public string Key = "";
    }

    private List<Row> _rows = new();
    private List<Column> _columns = new();
    private Rect _plot;
    private double _scaleMax = 100;
    private int _hoverRow = -1;
    private int _lastRowCount = -1;
    private string _focusText = "";

    public TraceGridControl()
    {
        Loaded += (_, _) => { Services.View.Tick += OnTick; Services.View.Changed += OnTick; Palette.Changed += OnTick; DnsCache.Shared.NameResolved += OnNameResolved; };
        Unloaded += (_, _) => { Services.View.Tick -= OnTick; Services.View.Changed -= OnTick; Palette.Changed -= OnTick; DnsCache.Shared.NameResolved -= OnNameResolved; };
        ToolTipService.SetInitialShowDelay(this, 350);
        ToolTipService.SetShowDuration(this, 30000);
    }

    private void OnNameResolved() => Dispatcher.BeginInvoke(new Action(InvalidateVisual));

    private void OnTick()
    {
        // Row count changes the height, so re-measure when it does.
        int rows = CountRows();
        if (rows != _lastRowCount) InvalidateMeasure();
        InvalidateVisual();
    }

    private int CountRows()
    {
        var t = Target;
        if (t is null) return 0;
        lock (t.Sync) return t.VisibleHopCount + (t.DestinationHop == 0 ? 1 : 0);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _lastRowCount = CountRows();
        double w = double.IsInfinity(availableSize.Width) ? 900 : availableSize.Width;
        return new Size(w, HeaderHeight + Math.Max(1, _lastRowCount) * RowHeight + FooterHeight);
    }

    // ------------------------------------------------------------------ data

    private void BuildRows(Target t)
    {
        var rows = new List<Row>();
        var view = Services.View;
        bool reverseDns = Services.Settings.Engine.ReverseDns;
        var (fromTicks, toTicks) = view.FocusTicks(DateTime.UtcNow);

        lock (t.Sync)
        {
            var (from, to) = t.IndexRange(fromTicks, toTicks);
            int hops = t.VisibleHopCount;
            for (int i = 0; i < hops; i++)
            {
                var hop = t.Hops[i];
                bool isDestination = t.DestinationHop == hop.Ttl;
                // Show the router that was answering during the selected period, not just the latest one.
                var address = view.IsLive && view.FocusPeriod is null ? hop.Address : hop.AddressAt(Math.Max(from, to - 1)) ?? hop.Address;
                rows.Add(new Row
                {
                    Ttl = hop.Ttl,
                    HopText = hop.Ttl.ToString(),
                    Address = address,
                    AddressText = address?.ToString() ?? "–",
                    Stats = Stats.Compute(isDestination ? t.Final : hop.Samples, from, to),
                    IsDestination = isDestination,
                    Pinned = t.PinnedHops.Contains(hop.Ttl),
                    OtherAddresses = Math.Max(0, hop.SeenAddresses.Count - 1),
                    Seen = hop.SeenAddresses.ToList(),
                });
            }
            if (t.DestinationHop == 0)
            {
                rows.Add(new Row
                {
                    Ttl = 0,
                    HopText = "–",
                    Address = t.Address,
                    AddressText = t.Address?.ToString() ?? t.Host,
                    Stats = Stats.Compute(t.Final, from, to),
                    IsDestination = true,
                });
            }
            int count = (int)Math.Max(0, Math.Min(to, t.Times.End) - Math.Max(from, t.Times.First));
            _focusText = $"Statistics: {view.FocusDescription}  ·  {Fmt.Count(count)} samples  ·  every {Fmt.Interval(t.IntervalMs)}";
        }

        foreach (var row in rows)
        {
            if (row.Address is null) continue;
            if (row.IsDestination && !IPAddress.TryParse(t.Host, out _)) row.Name = t.Host;
            else row.Name = (reverseDns ? DnsCache.Shared.Lookup(row.Address) : DnsCache.Shared.Peek(row.Address)) ?? "";
        }

        // Loss that does not continue to later hops is the router rationing its own replies, not
        // traffic being dropped - work out how much of each hop's loss is "carried" downstream.
        double downstream = double.NaN;
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            var s = rows[i].Stats;
            double own = s.HasData ? s.LossPct : double.NaN;
            rows[i].CarriedLoss = double.IsNaN(own) ? 0 : double.IsNaN(downstream) ? own : Math.Min(own, downstream);
            if (!double.IsNaN(own)) downstream = double.IsNaN(downstream) ? own : Math.Min(downstream, own);
        }
        _rows = rows;
    }

    private void Layout(double width, double ppd)
    {
        double addressWidth = 96;
        foreach (var r in _rows)
            addressWidth = Math.Max(addressWidth, Draw.Measure(r.AddressText + (r.OtherAddresses > 0 ? "  +" + r.OtherAddresses : ""), 12.5, ppd));
        addressWidth = Math.Min(addressWidth + 10, 300);

        var cols = new List<Column>
        {
            new() { Key = "hop", Title = "Hop", Width = 52, Align = -1 },
            new() { Key = "addr", Title = "Address", Width = addressWidth, Align = -1 },
            new() { Key = "name", Title = "Name", Width = 0, Align = -1 },
            new() { Key = "sent", Title = "Sent", Width = 52 },
            new() { Key = "loss", Title = "Loss %", Width = 62 },
            new() { Key = "avg", Title = "Avg", Width = 52 },
            new() { Key = "min", Title = "Min", Width = 44 },
            new() { Key = "max", Title = "Max", Width = 48 },
            new() { Key = "last", Title = "Last", Width = 46 },
            new() { Key = "jitter", Title = "Jitter", Width = 52 },
        };
        double fixedWidth = cols.Sum(c => c.Width);
        double room = width - PadX * 2 - fixedWidth;
        // The plot gets the lion's share; the name column takes what is sensible.
        double nameWidth = Math.Clamp(room - 320, 0, 250);
        if (nameWidth < 70) nameWidth = 0;
        cols.First(c => c.Key == "name").Width = nameWidth;
        if (room - nameWidth < 160)
        {
            // very narrow window: drop the less essential columns
            foreach (string key in new[] { "min", "max", "jitter" })
                cols.RemoveAll(c => c.Key == key);
        }
        cols.RemoveAll(c => c.Key == "name" && c.Width == 0);

        double x = PadX;
        foreach (var c in cols) { c.X = x; x += c.Width; }
        _columns = cols;
        _plot = new Rect(x + 22, HeaderHeight, Math.Max(40, width - x - 22 - PadX - 8), _rows.Count * RowHeight);
    }

    // ------------------------------------------------------------------ rendering

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        var target = Target;
        if (target is null || w < 100) return;
        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var display = Services.Settings.Display;

        BuildRows(target);
        Layout(w, ppd);
        var plot = _plot;

        // scale: generous enough for the averages and last samples; extreme maxima are clipped
        double maxAvg = 0, maxLast = 0, maxMax = 0;
        foreach (var r in _rows)
        {
            if (r.Stats.Replies == 0) continue;
            maxAvg = Math.Max(maxAvg, r.Stats.Avg);
            maxMax = Math.Max(maxMax, r.Stats.Max);
            if (!double.IsNaN(r.Stats.Cur)) maxLast = Math.Max(maxLast, r.Stats.Cur);
        }
        _scaleMax = Draw.NiceCeiling(Math.Max(10, Math.Max(Math.Min(maxMax * 1.08, maxAvg * 2.5), maxLast * 1.12)));
        double X(double ms) => plot.Left + Math.Min(ms / _scaleMax, 1) * plot.Width;

        // header
        foreach (var c in _columns)
            Draw.Text(dc, c.Title, c.Align < 0 ? c.X : c.X + c.Width - 6, 8, Palette.TextDimBrush, 11.5, ppd, c.Align);
        dc.DrawLine(Palette.BorderPen, new Point(0, Draw.Snap(HeaderHeight - 1)), new Point(w, Draw.Snap(HeaderHeight - 1)));

        // plot background: threshold zones, grid and scale labels
        if (_rows.Count > 0)
        {
            if (display.WarnMs < _scaleMax)
            {
                double x0 = X(display.WarnMs), x1 = X(Math.Min(display.BadMs, _scaleMax));
                dc.DrawRectangle(Palette.WarnBandBrush, null, new Rect(x0, plot.Top, x1 - x0, plot.Height));
                dc.DrawLine(Palette.WarnLinePen, new Point(Draw.Snap(x0), plot.Top), new Point(Draw.Snap(x0), plot.Bottom));
            }
            if (display.BadMs < _scaleMax)
            {
                double x0 = X(display.BadMs);
                dc.DrawRectangle(Palette.BadBandBrush, null, new Rect(x0, plot.Top, plot.Right - x0, plot.Height));
                dc.DrawLine(Palette.BadLinePen, new Point(Draw.Snap(x0), plot.Top), new Point(Draw.Snap(x0), plot.Bottom));
            }
            double step = Draw.NiceStep(_scaleMax, plot.Width < 260 ? 2 : plot.Width < 520 ? 4 : 5);
            for (double v = 0; v <= _scaleMax + step * 0.01; v += step)
            {
                double x = Draw.Snap(X(v));
                dc.DrawLine(v == 0 ? Palette.AxisPen : Palette.GridPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
                bool last = v + step > _scaleMax + step * 0.01;
                Draw.Text(dc, v.ToString(step < 1 ? "0.0" : step % 1 != 0 ? "0.#" : "0") + (last ? " ms" : ""), x, 8, Palette.TextDimBrush, 11.5, ppd, align: last ? 1 : 0);
            }
        }

        // rows
        var avgPoints = new List<Point?>();
        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            double top = HeaderHeight + i * RowHeight;
            double mid = top + RowHeight / 2;
            double textY = top + 6;
            if (i == _hoverRow) dc.DrawRectangle(Palette.HoverBrush, null, new Rect(0, top, plot.Left - 14, RowHeight));
            if (i > 0) dc.DrawLine(Palette.BorderPen, new Point(0, Draw.Snap(top)), new Point(plot.Left - 14, Draw.Snap(top)));

            var s = r.Stats;
            bool silent = s.HasData && s.Replies == 0;
            var ink = silent && !r.IsDestination ? Palette.TextDimBrush : Palette.TextBrush;

            foreach (var c in _columns)
            {
                double right = c.X + c.Width - 6;
                switch (c.Key)
                {
                    case "hop":
                        DrawStatusDot(dc, new Point(c.X + 5, mid), r, display);
                        Draw.Text(dc, r.HopText, c.X + 16, textY, ink, 12.5, ppd, bold: r.IsDestination);
                        if (r.Pinned) DrawPinMark(dc, c.X + 38, mid);
                        break;
                    case "addr":
                    {
                        double used = Draw.Text(dc, r.AddressText, c.X, textY, ink, 12.5, ppd, bold: r.IsDestination, maxWidth: c.Width - 6);
                        if (r.OtherAddresses > 0)
                            Draw.Text(dc, "+" + r.OtherAddresses, c.X + used + 6, textY + 1, Palette.TextFaintBrush, 11, ppd);
                        break;
                    }
                    case "name":
                        Draw.Text(dc, r.Name, c.X, textY, Palette.TextDimBrush, 12.5, ppd, maxWidth: c.Width - 10);
                        break;
                    case "sent":
                        Draw.Text(dc, s.HasData ? Fmt.Count(s.Count) : "–", right, textY, Palette.TextDimBrush, 12.5, ppd, 1);
                        break;
                    case "loss":
                        DrawLossCell(dc, c, top, textY, r, ppd);
                        break;
                    case "avg":
                        Draw.Text(dc, Fmt.MsAvg(s.Avg), right, textY, ink, 12.5, ppd, 1, bold: r.IsDestination);
                        break;
                    case "min":
                        Draw.Text(dc, Fmt.Ms(s.Min), right, textY, Palette.TextDimBrush, 12.5, ppd, 1);
                        break;
                    case "max":
                        Draw.Text(dc, Fmt.Ms(s.Max), right, textY, Palette.TextDimBrush, 12.5, ppd, 1);
                        break;
                    case "last":
                        Draw.Text(dc, s.CurLost ? "lost" : Fmt.Ms(s.Cur), right, textY, s.CurLost ? Palette.TextDimBrush : ink, 12.5, ppd, 1);
                        break;
                    case "jitter":
                        Draw.Text(dc, double.IsNaN(s.Jitter) ? "–" : Fmt.MsAvg(s.Jitter), right, textY, Palette.TextDimBrush, 12.5, ppd, 1);
                        break;
                }
            }

            // plot marks for this hop
            if (s.Replies > 0)
            {
                double x0 = X(s.Min), x1 = X(s.Max);
                if (x1 - x0 < 4) { double c = (x0 + x1) / 2; x0 = c - 2; x1 = c + 2; }
                dc.DrawRoundedRectangle(Palette.RangeBarBrush, null, new Rect(x0, mid - 2, x1 - x0, 4), 2, 2);
                if (s.Max > _scaleMax) Draw.Text(dc, "›", plot.Right + 2, mid - 10, Palette.TextDimBrush, 13, ppd);
                avgPoints.Add(new Point(X(s.Avg), mid));
            }
            else
            {
                avgPoints.Add(null);
            }
        }

        // line joining the averages, then the dots on top of it
        if (avgPoints.Count > 0)
        {
            var path = new StreamGeometry();
            using (var g = path.Open())
            {
                bool open = false;
                foreach (var p in avgPoints)
                {
                    if (p is null) { open = false; continue; }
                    if (!open) { g.BeginFigure(p.Value, false, false); open = true; }
                    else g.LineTo(p.Value, true, true);
                }
            }
            path.Freeze();
            dc.DrawGeometry(null, Palette.SeriesFaintPen, path);

            for (int i = 0; i < _rows.Count; i++)
            {
                var s = _rows[i].Stats;
                if (avgPoints[i] is not { } p) continue;
                if (!double.IsNaN(s.Cur))
                    dc.DrawEllipse(null, Palette.LastSamplePen, new Point(X(s.Cur), p.Y), 5, 5);
                dc.DrawEllipse(Palette.SeriesBrush, Palette.SurfaceRingPen, p, 4.5, 4.5);
            }
        }

        // footer: what the numbers cover, and a key for the plot
        double fy = HeaderHeight + Math.Max(1, _rows.Count) * RowHeight;
        dc.DrawLine(Palette.BorderPen, new Point(0, Draw.Snap(fy)), new Point(w, Draw.Snap(fy)));
        Draw.Text(dc, _focusText, PadX, fy + 7, Palette.TextDimBrush, 11.5, ppd, maxWidth: Math.Max(100, w - 330));
        if (w > 620)
        {
            double kx = w - PadX - 8;
            kx -= Draw.Text(dc, "min – max", kx, fy + 7, Palette.TextDimBrush, 11.5, ppd, 1);
            dc.DrawRoundedRectangle(Palette.RangeBarBrush, null, new Rect(kx - 26, fy + 12.5, 20, 4), 2, 2);
            kx -= 42;
            kx -= Draw.Text(dc, "last", kx, fy + 7, Palette.TextDimBrush, 11.5, ppd, 1);
            dc.DrawEllipse(null, Palette.LastSamplePen, new Point(kx - 11, fy + 14.5), 4.5, 4.5);
            kx -= 32;
            kx -= Draw.Text(dc, "average", kx, fy + 7, Palette.TextDimBrush, 11.5, ppd, 1);
            dc.DrawEllipse(Palette.SeriesBrush, null, new Point(kx - 11, fy + 14.5), 4.5, 4.5);
        }

        if (_rows.Count == 0)
            Draw.Text(dc, "Tracing the route…", PadX, HeaderHeight + 6, Palette.TextDimBrush, 12.5, ppd);
    }

    private static void DrawStatusDot(DrawingContext dc, Point c, Row r, Core.Storage.DisplaySettings display)
    {
        var s = r.Stats;
        if (!s.HasData || (s.Replies == 0 && !r.IsDestination))
        {
            // nothing measured, or a router that never answers: hollow and neutral
            dc.DrawEllipse(null, new Pen(Palette.IdleBrush, 1.5), c, 3.5, 3.5);
            return;
        }
        Brush brush =
            s.Replies == 0 || r.CarriedLoss >= 10 ? Palette.BadBrush :
            r.CarriedLoss >= 2 ? Palette.SeriousBrush :
            s.Avg >= display.BadMs ? Palette.SeriousBrush :
            s.Avg >= display.WarnMs ? Palette.WarnBrush : Palette.GoodBrush;
        dc.DrawEllipse(brush, null, c, 4, 4);
    }

    private static void DrawPinMark(DrawingContext dc, double x, double mid)
    {
        // a tiny "graph" glyph: this hop has its own timeline below
        var pen = new Pen(Palette.SeriesBrush, 1.5) { LineJoin = PenLineJoin.Round };
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(x, mid + 3), false, false);
            ctx.LineTo(new Point(x + 3, mid - 1), true, true);
            ctx.LineTo(new Point(x + 6, mid + 1), true, true);
            ctx.LineTo(new Point(x + 9, mid - 4), true, true);
        }
        dc.DrawGeometry(null, pen, g);
    }

    private static void DrawLossCell(DrawingContext dc, Column c, double top, double textY, Row r, double ppd)
    {
        var s = r.Stats;
        if (!s.HasData)
        {
            Draw.Text(dc, "–", c.X + c.Width - 6, textY, Palette.TextDimBrush, 12.5, ppd, 1);
            return;
        }
        double barLeft = c.X + 6, barWidth = c.Width - 10;
        if (s.LossPct >= 1)
        {
            // Loss that later hops do not share is drawn muted; loss that carries through is red.
            double own = barWidth * Math.Min(1, s.LossPct / 100);
            double carried = barWidth * Math.Min(1, r.CarriedLoss / 100);
            var cell = new Rect(barLeft, top + 5, barWidth, RowHeight - 10);
            if (own > carried) dc.DrawRoundedRectangle(Palette.MutedLossBrush, null, new Rect(cell.Left, cell.Top, Math.Max(4, own), cell.Height), 2, 2);
            if (r.CarriedLoss >= 1) dc.DrawRoundedRectangle(Palette.BadSoftBrush, null, new Rect(cell.Left, cell.Top, Math.Max(4, carried), cell.Height), 2, 2);
        }
        bool localOnly = s.LossPct - r.CarriedLoss >= 2 && r.CarriedLoss < 1;
        Draw.Text(dc, Fmt.Pct(s.LossPct), c.X + c.Width - 6, textY, localOnly ? Palette.TextDimBrush : Palette.TextBrush, 12.5, ppd, 1,
            bold: r.CarriedLoss >= 2);
    }

    // ------------------------------------------------------------------ interaction

    private int RowAt(Point p)
    {
        if (p.Y < HeaderHeight) return -1;
        int i = (int)((p.Y - HeaderHeight) / RowHeight);
        return i >= 0 && i < _rows.Count ? i : -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        int row = RowAt(p);
        if (row != _hoverRow) { _hoverRow = row; InvalidateVisual(); }
        ToolTip = row < 0 ? HeaderTip(p) : RowTip(_rows[row], p);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverRow != -1) { _hoverRow = -1; InvalidateVisual(); }
        ToolTip = null;
    }

    private string? HeaderTip(Point p)
    {
        if (p.Y > HeaderHeight) return null;
        var c = _columns.FirstOrDefault(c => p.X >= c.X && p.X < c.X + c.Width);
        return c?.Key switch
        {
            "sent" => "Packets sent to this hop in the period the statistics cover.",
            "loss" => "Share of those packets that got no reply.",
            "avg" => "Average round-trip time in milliseconds (lost packets excluded).",
            "last" => "The most recent sample.",
            "jitter" => "How much consecutive samples differ, on average (ms). Low is steady.",
            _ => null,
        };
    }

    private string? RowTip(Row r, Point p)
    {
        var s = r.Stats;
        var column = _columns.FirstOrDefault(c => p.X >= c.X && p.X < c.X + c.Width);
        if (column?.Key == "loss" && s.HasData && s.LossPct - r.CarriedLoss >= 2)
        {
            return $"{Fmt.Pct(s.LossPct)}% of the probes to this router went unanswered, but only {Fmt.Pct(r.CarriedLoss)}% loss continues to the hops after it.\n\n" +
                   "Routers commonly limit how many of these replies they send. Loss that does not carry through to later hops does not affect traffic passing through.";
        }
        if (column?.Key == "addr" && r.Seen.Count > 1)
            return "Routers seen at this hop:\n" + string.Join("\n", r.Seen.Select(a => a.ToString()));
        if (column?.Key == "hop" && s.HasData && s.Replies == 0 && !r.IsDestination)
            return "This router does not answer trace probes. That is common and harmless as long as later hops respond.";
        if (p.X >= _plot.Left - 14 && s.Replies > 0)
            return $"Hop {r.HopText}   avg {Fmt.MsAvg(s.Avg)} ms   min {Fmt.Ms(s.Min)}   max {Fmt.Ms(s.Max)}   last {(s.CurLost ? "lost" : Fmt.Ms(s.Cur))}";
        if (r.Ttl > 0) return "Double-click to show or hide this hop's timeline.";
        return null;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount != 2) return;
        int row = RowAt(e.GetPosition(this));
        if (row >= 0 && _rows[row].Ttl > 0 && !_rows[row].IsDestination) PinToggled?.Invoke(_rows[row].Ttl);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        var target = Target;
        if (target is null) return;
        int index = RowAt(e.GetPosition(this));
        var menu = new ContextMenu();

        if (index >= 0)
        {
            var r = _rows[index];
            if (r.Ttl > 0 && !r.IsDestination)
            {
                var pin = new MenuItem { Header = r.Pinned ? "Hide this hop's timeline" : "Show this hop's timeline" };
                pin.Click += (_, _) => PinToggled?.Invoke(r.Ttl);
                menu.Items.Add(pin);
            }
            if (r.Address is not null)
            {
                var copyAddress = new MenuItem { Header = "Copy address" };
                copyAddress.Click += (_, _) => TrySetClipboard(r.AddressText);
                menu.Items.Add(copyAddress);
                if (r.Name.Length > 0)
                {
                    var copyName = new MenuItem { Header = "Copy name" };
                    copyName.Click += (_, _) => TrySetClipboard(r.Name);
                    menu.Items.Add(copyName);
                }
                if (!r.IsDestination)
                {
                    var add = new MenuItem { Header = "Monitor this hop as a target" };
                    add.Click += (_, _) => AddTargetRequested?.Invoke(r.AddressText);
                    menu.Items.Add(add);
                }
            }
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        }

        var copyTable = new MenuItem { Header = "Copy route as text" };
        copyTable.Click += (_, _) =>
        {
            var (from, to) = Services.View.FocusTicks(DateTime.UtcNow);
            TrySetClipboard(Core.Storage.Exporter.TraceReport(target, from, to));
        };
        menu.Items.Add(copyTable);
        var retrace = new MenuItem { Header = "Trace the route again now" };
        retrace.Click += (_, _) => Core.Engine.TraceEngine.RequestRetrace(target);
        menu.Items.Add(retrace);

        menu.PlacementTarget = this;
        menu.IsOpen = true;
        e.Handled = true;
    }

    internal static void TrySetClipboard(string text)
    {
        try { Clipboard.SetText(text); }
        catch (Exception) { /* clipboard busy */ }
    }
}
