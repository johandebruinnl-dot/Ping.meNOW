using System.Text;
using System.Windows;
using System.Windows.Controls;
using PingMeNow.Controls;
using PingMeNow.Core.Model;
using PingMeNow.Core.Storage;
using PingMeNow.Dialogs;
using PingMeNow.Theme;
using Microsoft.Win32;

namespace PingMeNow;

public partial class MainWindow
{
    // ------------------------------------------------------------------ navigation

    internal void ShowSummary()
    {
        _traceTarget = null;
        TraceGrid.Target = null;
        TimelineStack.Children.Clear();
        TracePage.Visibility = Visibility.Collapsed;
        SummaryPage.Visibility = Visibility.Visible;
        SummaryGrid.Focus();
    }

    internal void ShowTrace(Target target)
    {
        _traceTarget = target;
        TraceGrid.Target = target;
        RebuildTimelines();
        SummaryPage.Visibility = Visibility.Collapsed;
        TracePage.Visibility = Visibility.Visible;
        UpdateTraceHeader();
    }

    private void BackToSummary_Click(object sender, RoutedEventArgs e) => ShowSummary();

    /// <summary>The destination's timeline, then one for each hop the user pinned.</summary>
    private void RebuildTimelines()
    {
        TimelineStack.Children.Clear();
        var t = _traceTarget;
        if (t is null) return;

        TimelineStack.Children.Add(TimelineCard(new TimelineControl { Target = t, Hop = 0, Height = 210 }));
        List<int> pinned;
        lock (t.Sync) pinned = t.PinnedHops.ToList();
        foreach (int hop in pinned)
        {
            var timeline = new TimelineControl { Target = t, Hop = hop, Height = 160 };
            timeline.HideRequested += tl => TogglePinnedHop(tl.Hop);
            TimelineStack.Children.Add(TimelineCard(timeline));
        }

        TimelineStack.Children.Add(new TextBlock
        {
            Text = "Drag a graph to look back in time, scroll to zoom, double-click to get the statistics for that moment. " +
                   "Double-click a hop in the table to add its own timeline; right-click a graph to add a note.",
            Foreground = Palette.TextFaintBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 10, 4, 4),
            FontSize = 12,
        });
    }

    private static Border TimelineCard(TimelineControl timeline) => new()
    {
        Style = (Style)Application.Current.FindResource("Card"),
        Margin = new Thickness(0, 8, 0, 0),
        Padding = new Thickness(6, 6, 6, 4),
        Child = timeline,
    };

    private void TogglePinnedHop(int hop)
    {
        var t = _traceTarget;
        if (t is null || hop <= 0) return;
        lock (t.Sync)
        {
            if (!t.PinnedHops.Remove(hop)) t.PinnedHops.Add(hop);
        }
        RebuildTimelines();
        MarkDirty();
    }

    private void UpdateTraceHeader()
    {
        var t = _traceTarget;
        if (t is null || TracePage.Visibility != Visibility.Visible) return;

        var (from, to) = Services.View.FocusTicks(DateTime.UtcNow);
        TargetStatus status;
        string address;
        int hops, changes;
        lock (t.Sync)
        {
            var (i0, i1) = t.IndexRange(from, to);
            status = TargetStatus.Evaluate(t, Stats.Compute(t.Final, i0, i1), Services.Settings.Display);
            address = t.Address?.ToString() ?? "";
            hops = t.DestinationHop;
            changes = t.RouteChanges.Count;
        }

        TraceDot.Fill = status.Fill;
        TraceDot.Stroke = status.Stroke;
        TraceDot.StrokeThickness = 1.5;
        TraceTitle.Text = t.DisplayName;
        var parts = new List<string> { status.Text };
        if (address.Length > 0 && address != t.DisplayName) parts.Add(address);
        if (t.DisplayName != t.Host && t.Host != address) parts.Add(t.Host);
        parts.Add(t.IsPortCheck ? $"checks {(t.Probe == Core.Net.ProbeKind.Udp ? "UDP" : "TCP")} port {t.Port}" : t.FinalHopOnly ? "ping only" : hops > 0 ? $"{hops} hops" : "tracing");
        parts.Add("every " + Fmt.Interval(t.IntervalMs));
        TraceSubtitle.Text = string.Join("   ·   ", parts);

        TracePauseButton.Content = t.Paused ? "Resume" : "Pause";
        TraceModeButton.Content = t.FinalHopOnly ? "Trace the route" : "Ping only";
        TraceModeButton.Visibility = t.IsPortCheck ? Visibility.Collapsed : Visibility.Visible; // a port check has no route to trace
        RouteChangesButton.Content = changes == 0 ? "Route changes" : $"Route changes ({changes})";
        RouteChangesButton.IsEnabled = changes > 0;
    }

    // ------------------------------------------------------------------ trace page buttons

    private void TracePause_Click(object sender, RoutedEventArgs e)
    {
        if (_traceTarget is { } t) SetPaused(new List<Target> { t }, !t.Paused);
    }

    private void TraceMode_Click(object sender, RoutedEventArgs e)
    {
        if (_traceTarget is { } t) SetFinalHopOnly(new List<Target> { t }, !t.FinalHopOnly);
    }

    private void TraceEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_traceTarget is not { } t) return;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        BuildTargetMenu(menu.Items, new List<Target> { t }, includeOpen: false);
        menu.IsOpen = true;
    }

    private void TraceCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_traceTarget is not { } t) return;
        var (from, to) = Services.View.FocusTicks(DateTime.UtcNow);
        TraceGridControl.TrySetClipboard(Exporter.TraceReport(t, from, to));
        Notify("The route table was copied as text.");
    }

    private void TraceImage_Click(object sender, RoutedEventArgs e) => SaveViewImage();

    private void RouteChanges_Click(object sender, RoutedEventArgs e)
    {
        if (_traceTarget is not { } t) return;
        var sb = new StringBuilder();
        lock (t.Sync)
        {
            foreach (var c in t.RouteChanges.AsEnumerable().Reverse().Take(200))
                sb.AppendLine($"{c.TimeUtc.ToLocalTime():ddd HH:mm:ss}   hop {c.Hop,2}   {c.OldAddress}  →  {c.NewAddress}");
        }
        RouteText.Text = sb.Length == 0 ? "No route changes recorded." : sb.ToString().TrimEnd();
        RoutePopup.IsOpen = true;
    }
}
