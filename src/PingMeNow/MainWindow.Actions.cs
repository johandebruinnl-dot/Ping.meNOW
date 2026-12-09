using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PingMeNow.Controls;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;
using PingMeNow.Core.Storage;
using PingMeNow.Dialogs;
using PingMeNow.Theme;
using Microsoft.Win32;

namespace PingMeNow;

public partial class MainWindow
{
    // ------------------------------------------------------------------ adding targets

    /// <summary>Starts monitoring the given hosts, skipping any that are already monitored. Returns how many were added.</summary>
    internal int AddTargets(IEnumerable<ParsedTarget> items, int intervalMs, bool finalHopOnly)
    {
        int added = 0;
        foreach (var item in items)
        {
            if (Services.Engine.Find(item.Host) is not null) continue;
            Services.Engine.Add(new Target(item.Host) { Label = item.Label, IntervalMs = intervalMs, FinalHopOnly = finalHopOnly });
            added++;
        }
        if (added > 0) MarkDirty();
        return added;
    }

    private void AddBox_TextChanged(object sender, TextChangedEventArgs e) =>
        AddHint.Visibility = AddBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void AddBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        AddFromBox();
        e.Handled = true;
    }

    private void Add_Click(object sender, RoutedEventArgs e) => AddFromBox();

    private void AddFromBox()
    {
        string text = AddBox.Text.Trim();
        if (text.Length == 0) { AddBox.Focus(); return; }
        var rejected = new List<string>();
        var parsed = TargetParser.ParseList(text, rejected);
        if (parsed.Count == 0)
        {
            Notify($"“{text}” is not a host name or IP address.");
            return;
        }

        // A long list (for example an expanded range) starts as plain pings; a few hosts get a full trace.
        bool bulk = parsed.Count > 8 && Services.Settings.BulkFinalHopOnly;
        int added = AddTargets(parsed, SelectedInterval, finalHopOnly: bulk);
        AddBox.Clear();

        var notes = new List<string>();
        if (added > 0) notes.Add(added == 1 ? $"Now monitoring {parsed.First(p => Services.Engine.Find(p.Host) is not null).Host}." : $"Added {added} targets" + (bulk ? " as ping-only (right-click a target to trace its route)." : "."));
        if (parsed.Count - added > 0) notes.Add(parsed.Count - added == 1 && added == 0 ? "That target is already being monitored." : $"{parsed.Count - added} already monitored.");
        if (rejected.Count > 0) notes.Add("Not understood: " + string.Join(", ", rejected.Take(4)) + (rejected.Count > 4 ? "…" : ""));
        Notify(string.Join("  ", notes));

        if (added == 1 && parsed.Count == 1 && Services.Engine.Find(parsed[0].Host) is { } single) SelectRow(single);
    }

    // ------------------------------------------------------------------ filter and status counts

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        FilterHint.Visibility = FilterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        string text = FilterBox.Text.Trim();
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_rows);
        view.Filter = text.Length == 0
            ? null
            : item => item is SummaryRow row &&
                      (row.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                       row.Address.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                       row.Target.Host.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                       row.StatusText.Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>"7 OK  2 Fair  1 Down" above the table: the state of the whole list at a glance.</summary>
    private void UpdateStatusCounts()
    {
        var groups = _rows.GroupBy(r => (r.StatusRank, r.StatusText)).OrderBy(g => g.Key.StatusRank).ToList();
        string signature = string.Join("|", groups.Select(g => $"{g.Key.StatusText}:{g.Count()}")) + (Palette.IsDark ? "d" : "l");
        if (signature == _statusSignature) return;
        _statusSignature = signature;

        StatusCounts.Children.Clear();
        foreach (var g in groups)
        {
            var first = g.First();
            StatusCounts.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 9, Height = 9, Fill = first.StatusBrush, Stroke = first.StatusStroke, StrokeThickness = 1.5,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0),
            });
            StatusCounts.Children.Add(new TextBlock
            {
                Text = $"{g.Count()} {g.Key.StatusText}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0),
            });
        }
    }

    private string _statusSignature = "";

    private void SelectRow(Target t)
    {
        var row = _rows.FirstOrDefault(r => r.Target == t);
        if (row is null) return;
        SummaryGrid.SelectedItem = row;
        SummaryGrid.ScrollIntoView(row);
    }

    private void AddGateway_Click(object sender, RoutedEventArgs e)
    {
        string? gateway = null;
        try
        {
            gateway = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().GatewayAddresses)
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(System.Net.IPAddress.Any))?.ToString();
        }
        catch (NetworkInformationException) { }
        if (gateway is null) { Notify("No default gateway was found on this computer."); return; }
        AddTargets(new[] { new ParsedTarget(gateway, "Default gateway") }, SelectedInterval, finalHopOnly: false);
    }

    private void BulkAdd_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new BulkAddWindow(SelectedInterval) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        int added = AddTargets(dialog.Result, dialog.IntervalMs, dialog.FinalHopOnly);
        Notify(added == 0 ? "Everything in the list is already being monitored." : $"Added {added} target{(added == 1 ? "" : "s")}.");
    }

    private void Discover_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new DiscoveryWindow(SelectedInterval) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        int added = AddTargets(dialog.Result, dialog.IntervalMs, dialog.FinalHopOnly);
        Notify(added == 0 ? "Those devices are already being monitored." : $"Added {added} device{(added == 1 ? "" : "s")}.");
    }

    // ------------------------------------------------------------------ toolbar

    private void PauseAll_Click(object sender, RoutedEventArgs e)
    {
        var targets = Services.Engine.Targets;
        bool pause = targets.Any(t => !t.Paused);
        foreach (var t in targets) t.Paused = pause;
        MarkDirty();
        UpdateRows();
        UpdateStatusBar();
    }

    private void Alerts_Click(object sender, RoutedEventArgs e)
    {
        new AlertsWindow { Owner = this }.ShowDialog();
        Services.Alerts.Prune();
        MarkDirty();
        UpdateStatusBar();
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        new SettingsWindow { Owner = this }.ShowDialog();
        MarkDirty();
        UpdateRows();
    }

    private void BackToLive_Click(object sender, RoutedEventArgs e) => Services.View.BackToLive();

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var selected = CurrentTargets();
        var menu = new ContextMenu { PlacementTarget = ExportButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

        var summary = new MenuItem { Header = "Summary table as CSV…", IsEnabled = _rows.Count > 0 };
        summary.Click += (_, _) => ExportSummary();
        menu.Items.Add(summary);

        string which = selected.Count == 1 ? $"Samples of {MenuText(selected[0].DisplayName)} as CSV…" : selected.Count > 1 ? $"Samples of {selected.Count} selected targets as CSV…" : "Samples as CSV…";
        var samples = new MenuItem { Header = which, IsEnabled = selected.Count > 0 };
        samples.Click += (_, _) => ExportSamples(selected);
        menu.Items.Add(samples);

        menu.Items.Add(new Separator());
        var image = new MenuItem { Header = "Save this view as an image…" };
        image.Click += (_, _) => SaveViewImage();
        menu.Items.Add(image);
        var copy = new MenuItem { Header = "Copy this view as an image" };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetImage(Snapshot.Render(CurrentView, Palette.PageBrush)); Notify("Image copied to the clipboard."); }
            catch (Exception) { Notify("The clipboard is in use by another program."); }
        };
        menu.Items.Add(copy);
        menu.IsOpen = true;
    }

    private FrameworkElement CurrentView => TracePage.Visibility == Visibility.Visible ? TraceBody : SummaryPage;

    /// <summary>The targets an action applies to: the open trace, or the rows selected in the summary.</summary>
    private List<Target> CurrentTargets()
    {
        if (TracePage.Visibility == Visibility.Visible && _traceTarget is not null) return new List<Target> { _traceTarget };
        return SummaryGrid.SelectedItems.OfType<SummaryRow>().Select(r => r.Target).ToList();
    }

    private static string SafeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Length == 0 ? "target" : name;
    }

    private void ExportSummary()
    {
        var dialog = new SaveFileDialog { Filter = "CSV file (*.csv)|*.csv", FileName = $"{Core.AppInfo.ProductName} summary {DateTime.Now:yyyy-MM-dd HHmm}.csv" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var (from, to) = Services.View.FocusTicks(DateTime.UtcNow);
            using var w = new StreamWriter(dialog.FileName, false, new System.Text.UTF8Encoding(true));
            Exporter.WriteSummaryCsv(w, _rows.Select(r => r.Target), from, to);
            Notify("Saved " + dialog.FileName);
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "Could not save the file", ex.Message);
        }
    }

    private void ExportSamples(List<Target> targets)
    {
        if (targets.Count == 0) return;
        var options = new ExportWindow(this, targets.Count);
        if (options.ShowDialog() != true) return;

        var now = DateTime.UtcNow;
        var (from, to) = options.Range switch
        {
            ExportRange.Graph => Services.View.VisibleTicks(now),
            ExportRange.Statistics => Services.View.FocusTicks(now),
            _ => (0L, long.MaxValue),
        };

        try
        {
            if (targets.Count == 1)
            {
                var dialog = new SaveFileDialog { Filter = "CSV file (*.csv)|*.csv", FileName = $"{SafeFileName(targets[0].DisplayName)} {DateTime.Now:yyyy-MM-dd HHmm}.csv" };
                if (dialog.ShowDialog(this) != true) return;
                using var w = new StreamWriter(dialog.FileName, false, new System.Text.UTF8Encoding(true));
                Exporter.WriteSamplesCsv(w, targets[0], from, to, options.Layout, options.IncludeTimes);
                Notify("Saved " + dialog.FileName);
            }
            else
            {
                var dialog = new OpenFolderDialog { Title = "Choose a folder for the CSV files (one per target)" };
                if (dialog.ShowDialog(this) != true) return;
                foreach (var t in targets)
                {
                    string path = Path.Combine(dialog.FolderName, $"{SafeFileName(t.DisplayName)} {DateTime.Now:yyyy-MM-dd HHmm}.csv");
                    using var w = new StreamWriter(path, false, new System.Text.UTF8Encoding(true));
                    Exporter.WriteSamplesCsv(w, t, from, to, options.Layout, options.IncludeTimes);
                }
                Notify($"Saved {targets.Count} files to {dialog.FolderName}");
            }
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "Could not save the file", ex.Message);
        }
    }

    private void SaveViewImage()
    {
        string name = TracePage.Visibility == Visibility.Visible && _traceTarget is not null ? SafeFileName(_traceTarget.DisplayName) : Core.AppInfo.ProductName + " summary";
        var dialog = new SaveFileDialog { Filter = "PNG image (*.png)|*.png", FileName = $"{name} {DateTime.Now:yyyy-MM-dd HHmm}.png" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            Snapshot.SavePng(Snapshot.Render(CurrentView, Palette.PageBrush), dialog.FileName);
            Notify("Saved " + dialog.FileName);
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "Could not save the image", ex.Message);
        }
    }

    // ------------------------------------------------------------------ summary table

    private void SummaryGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject)?.Item is SummaryRow row) ShowTrace(row.Target);
    }

    private void SummaryGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var selected = SummaryGrid.SelectedItems.OfType<SummaryRow>().Select(r => r.Target).ToList();
        if (selected.Count == 0) return;
        switch (e.Key)
        {
            case Key.Enter:
                ShowTrace(selected[0]);
                e.Handled = true;
                break;
            case Key.Delete:
                RemoveTargets(selected);
                e.Handled = true;
                break;
            case Key.Space:
                SetPaused(selected, !selected.All(t => t.Paused));
                e.Handled = true;
                break;
        }
    }

    private void SummaryGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Right-clicking a row that is not part of the selection selects it first.
        if (FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject)?.Item is SummaryRow clicked && !SummaryGrid.SelectedItems.Contains(clicked))
            SummaryGrid.SelectedItem = clicked;

        var selected = SummaryGrid.SelectedItems.OfType<SummaryRow>().Select(r => r.Target).ToList();
        SummaryMenu.Items.Clear();
        if (selected.Count == 0) { e.Handled = true; return; }
        BuildTargetMenu(SummaryMenu.Items, selected, includeOpen: true);
    }

    private void BuildTargetMenu(ItemCollection items, List<Target> targets, bool includeOpen)
    {
        bool single = targets.Count == 1;
        if (includeOpen)
        {
            var open = new MenuItem { Header = "Open route and timeline", InputGestureText = "Enter", IsEnabled = single, FontWeight = FontWeights.SemiBold };
            open.Click += (_, _) => ShowTrace(targets[0]);
            items.Add(open);
        }

        bool allPaused = targets.All(t => t.Paused);
        var pause = new MenuItem { Header = allPaused ? "Resume" : "Pause", InputGestureText = "Space" };
        pause.Click += (_, _) => SetPaused(targets, !allPaused);
        items.Add(pause);

        var trace = new MenuItem { Header = "Trace the route (every hop)", IsChecked = targets.All(t => !t.FinalHopOnly) };
        trace.Click += (_, _) => SetFinalHopOnly(targets, false);
        var ping = new MenuItem { Header = "Ping only (destination)", IsChecked = targets.All(t => t.FinalHopOnly) };
        ping.Click += (_, _) => SetFinalHopOnly(targets, true);
        items.Add(trace);
        items.Add(ping);

        var interval = new MenuItem { Header = "Measure every" };
        foreach (int ms in IntervalPresets)
        {
            int value = ms;
            var item = new MenuItem { Header = Fmt.Interval(value), IsChecked = targets.All(t => t.IntervalMs == value) };
            item.Click += (_, _) => { foreach (var t in targets) t.IntervalMs = value; MarkDirty(); UpdateRows(); };
            interval.Items.Add(item);
        }
        items.Add(interval);

        var edit = new MenuItem { Header = "Rename…", IsEnabled = single };
        edit.Click += (_, _) => RenameTarget(targets[0]);
        items.Add(edit);

        var copy = new MenuItem { Header = single ? "Copy address" : "Copy addresses" };
        copy.Click += (_, _) => TraceGridControl.TrySetClipboard(string.Join(Environment.NewLine, targets.Select(t => { lock (t.Sync) return t.Address?.ToString() ?? t.Host; })));
        items.Add(copy);

        items.Add(new Separator());
        var export = new MenuItem { Header = "Export samples as CSV…" };
        export.Click += (_, _) => ExportSamples(targets);
        items.Add(export);
        var remove = new MenuItem { Header = single ? "Remove" : $"Remove {targets.Count} targets", InputGestureText = "Del" };
        remove.Click += (_, _) => RemoveTargets(targets);
        items.Add(remove);
    }

    private void SetPaused(List<Target> targets, bool paused)
    {
        foreach (var t in targets) t.Paused = paused;
        MarkDirty();
        UpdateRows();
        UpdateTraceHeader();
        UpdateStatusBar();
    }

    private void SetFinalHopOnly(List<Target> targets, bool finalHopOnly)
    {
        foreach (var t in targets) TraceEngine.SetFinalHopOnly(t, finalHopOnly);
        MarkDirty();
        UpdateRows();
        UpdateTraceHeader();
    }

    private void RenameTarget(Target t)
    {
        string? name = TextPrompt.Ask(this, "Rename target", $"Display name for {t.Host} (leave empty to show the host):", t.Label);
        if (name is null) return;
        t.Label = name.Trim();
        MarkDirty();
        UpdateRows();
        UpdateTraceHeader();
    }

    private void RemoveTargets(List<Target> targets)
    {
        if (targets.Count == 0) return;
        string what = targets.Count == 1 ? $"“{targets[0].DisplayName}”" : $"{targets.Count} targets";
        if (!MessageDialog.Confirm(this, "Remove " + (targets.Count == 1 ? "target" : "targets"),
                $"Stop monitoring {what}? The recorded history for {(targets.Count == 1 ? "it" : "them")} is discarded.", "Remove")) return;
        foreach (var t in targets) Services.Engine.Remove(t);
        MarkDirty();
    }
}
