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

    /// <summary>
    /// Adds the given hosts to a folder (the open one unless another is named), skipping any that are
    /// already monitored. In a folder that is paused they wait; otherwise measuring starts at once.
    /// Returns the devices that were added.
    /// </summary>
    internal List<Target> AddTargets(IEnumerable<ParsedTarget> items, int intervalMs, bool finalHopOnly, DeviceFolder? folder = null)
    {
        var added = new List<Target>();
        _refused.Clear();
        var neverPing = ExclusionList.Current;
        foreach (var item in items)
        {
            if (Services.Engine.Find(item.Host) is not null) continue;
            // Refused before the device exists: nothing is sent and its name is not looked up.
            if (neverPing.ContainsHost(item.Host)) { _refused.Add(item.Host); continue; }
            folder ??= AddFolder();
            // decided before the device exists, so a waiting folder never sends even one packet
            var target = new Target(item.Host) { Label = item.Label, IntervalMs = intervalMs, FinalHopOnly = finalHopOnly, Paused = Folders.IsPaused(folder) };
            Folders.Add(folder, target);
            Services.Engine.Add(target);
            added.Add(target);
        }
        if (added.Count > 0)
        {
            _lastFolder = folder;
            MarkDirty();
        }
        return added;
    }

    /// <summary>The hosts the last call to <see cref="AddTargets"/> left out because they are on the never-ping list.</summary>
    private readonly List<string> _refused = new();

    /// <summary>Tells the user when the hosts that were just asked for were refused.</summary>
    internal void ReportRefused()
    {
        if (_refused.Count > 0) Notify(RefusedNote().Trim());
    }

    /// <summary>What to tell the user about hosts that were just refused, or nothing.</summary>
    private string RefusedNote() => RefusedNote(_refused);

    internal static string RefusedNote(IReadOnlyList<string> refused) => refused.Count switch
    {
        0 => "",
        1 => $"  {refused[0]} is on the never-ping list (Settings) and was not added.",
        _ => $"  {refused.Count} are on the never-ping list (Settings) and were not added: {string.Join(", ", refused.Take(3))}{(refused.Count > 3 ? "…" : "")}.",
    };

    /// <summary>What to tell the user after adding to a folder that is not being pinged.</summary>
    private string WaitingNote(IReadOnlyList<Target> added)
    {
        if (added.Count == 0 || !added[0].Paused || Folders.FolderOf(added[0]) is not { } folder) return "";
        return $"  “{folder.Name}” is paused: press Start pinging when you are ready.";
    }

    /// <summary>
    /// Shows the devices that were just added and selects them. With <paramref name="focus"/> the table
    /// also gets the keyboard, so one press of Delete takes a wrong list out again (not wanted after the
    /// address box, where the next address is usually typed straight away).
    /// </summary>
    internal void RevealAdded(IReadOnlyList<Target> added, bool focus = false)
    {
        if (added.Count == 0) return;
        var folder = Folders.FolderOf(added[0]);
        if (_view is not null && !ReferenceEquals(_view, folder)) OpenView(folder); else SyncRows();
        var rows = _rows.Where(r => added.Contains(r.Target)).ToList();
        if (rows.Count == 0) return;
        SummaryGrid.SelectedItems.Clear();
        foreach (var row in rows) SummaryGrid.SelectedItems.Add(row);
        SummaryGrid.ScrollIntoView(rows[0]);
        if (focus)
        {
            SummaryGrid.CurrentCell = new DataGridCellInfo(rows[0], SummaryGrid.Columns[1]);
            SummaryGrid.Focus();
        }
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
        var list = AddTargets(parsed, SelectedInterval, finalHopOnly: bulk);
        int added = list.Count;
        AddBox.Clear();

        var notes = new List<string>();
        if (added > 0)
        {
            bool waiting = list[0].Paused;
            string where = Folders.FolderCount > 1 && Folders.FolderOf(list[0]) is { } f ? $" to “{f.Name}”" : "";
            notes.Add(added == 1 ? (waiting ? $"Added {list[0].Host}{where}." : $"Now monitoring {list[0].Host}.")
                : $"Added {added} devices{where}" + (bulk ? " as ping-only (right-click a device to trace its route)." : "."));
            if (waiting) notes.Add(WaitingNote(list).Trim());
        }
        int already = parsed.Count - added - _refused.Count;
        if (already > 0) notes.Add(already == 1 && added == 0 ? "That device is already being monitored." : $"{already} already monitored.");
        if (_refused.Count > 0) notes.Add(RefusedNote().Trim());
        if (rejected.Count > 0) notes.Add("Not understood: " + string.Join(", ", rejected.Take(4)) + (rejected.Count > 4 ? "…" : ""));
        RevealAdded(list);
        Notify(string.Join("  ", notes));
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
        RevealAdded(AddTargets(new[] { new ParsedTarget(gateway, "Default gateway") }, SelectedInterval, finalHopOnly: false));
        if (_refused.Count > 0) Notify(RefusedNote().Trim());
    }

    /// <summary>The folder the devices were added to, for the status line (only named when there are several).</summary>
    private string AddedWhere(IReadOnlyList<Target> added) =>
        added.Count > 0 && Folders.FolderOf(added[0]) is { } f ? $" to “{f.Name}”" : "";

    private void BulkAdd_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new BulkAddWindow(SelectedInterval, _view ?? _lastFolder) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var added = AddTargets(dialog.Result, dialog.IntervalMs, dialog.FinalHopOnly, dialog.Folder);
        RevealAdded(added, focus: true);
        Notify((added.Count == 0 ? (_refused.Count > 0 ? "Nothing was added." : "Everything in the list is already being monitored.")
            : $"Added {Devices(added.Count)}{AddedWhere(added)}. They are selected: press Delete to take them out again.{WaitingNote(added)}") + RefusedNote());
    }

    private void Discover_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new DiscoveryWindow(SelectedInterval, _view ?? _lastFolder) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var added = AddTargets(dialog.Result, dialog.IntervalMs, dialog.FinalHopOnly, dialog.Folder);
        RevealAdded(added, focus: true);
        Notify((added.Count == 0 ? (_refused.Count > 0 ? "Nothing was added." : "Those devices are already being monitored.")
            : $"Added {Devices(added.Count)}{AddedWhere(added)}. They are selected: press Delete to take them out again.{WaitingNote(added)}") + RefusedNote());
    }

    // ------------------------------------------------------------------ toolbar

    /// <summary>The devices that the toolbar's "pause everything" stopped, so one more click resumes exactly those.</summary>
    private readonly List<Target> _pausedByPauseAll = new();

    /// <summary>
    /// The toolbar button pauses everything. It never starts everything: with hundreds of devices in
    /// paused folders that would be the opposite of what folders are for. A second click resumes
    /// only what the first one paused.
    /// </summary>
    private void PauseAll_Click(object sender, RoutedEventArgs e)
    {
        if (Services.Engine.Targets.Any(t => t.IsActive)) { PauseEverything(); return; }
        var resume = _pausedByPauseAll.Where(t => t.Paused && Services.Engine.Targets.Contains(t)).ToList();
        _pausedByPauseAll.Clear();
        if (resume.Count == 0) { Notify("Nothing is being pinged. Start a folder with its Start button."); return; }
        foreach (var t in resume) t.Paused = false;
        MarkDirty();
        UpdateRows();
        UpdateTraceHeader();
        UpdateStatusBar();
        Notify($"Resumed the {Devices(resume.Count)} that were being pinged.");
    }

    private void PauseEverything()
    {
        var running = Services.Engine.Targets.Where(t => t.IsActive).ToList();
        if (running.Count == 0) return;
        _pausedByPauseAll.Clear();
        _pausedByPauseAll.AddRange(running);
        foreach (var t in running) t.Paused = true;
        MarkDirty();
        UpdateRows();
        UpdateTraceHeader();
        UpdateStatusBar();
        Notify($"Paused all {Devices(running.Count)}. Click the button again to resume them.");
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
        var dialog = new SettingsWindow { Owner = this };
        bool saved = dialog.ShowDialog() == true;
        MarkDirty();
        UpdateRows();
        UpdateTraceHeader();
        UpdateStatusBar();
        if (saved && dialog.NeverPingNotice is { } notice) Notify(notice);
    }

    private void BackToLive_Click(object sender, RoutedEventArgs e) => Services.View.BackToLive();

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var selected = CurrentTargets();
        var menu = new ContextMenu { PlacementTarget = ExportButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

        var summary = new MenuItem { Header = _view is null ? "Summary table as CSV…" : $"Summary of “{MenuText(_view.Name)}” as CSV…", IsEnabled = _rows.Count > 0 };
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
        var chosen = SummaryGrid.SelectedItems.OfType<SummaryRow>().ToHashSet();
        var selected = _rows.Where(chosen.Contains).Select(r => r.Target).ToList(); // in the order shown
        if (selected.Count == 0) return;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0)
        {
            // Alt+arrows arrange the selected devices within their folder
            switch (e.Key == Key.System ? e.SystemKey : e.Key)
            {
                case Key.Up: MoveDevices(selected, -1); e.Handled = true; break;
                case Key.Down: MoveDevices(selected, +1); e.Handled = true; break;
                case Key.Home: MoveDevicesToEdge(selected, top: true); e.Handled = true; break;
                case Key.End: MoveDevicesToEdge(selected, top: false); e.Handled = true; break;
            }
            return;
        }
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

        var chosen = SummaryGrid.SelectedItems.OfType<SummaryRow>().ToHashSet();
        var selected = _rows.Where(chosen.Contains).Select(r => r.Target).ToList(); // in the order shown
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

        int excluded = targets.Count(t => t.Excluded);
        if (excluded > 0)
        {
            string entry = ExclusionList.Current.Match(targets.First(t => t.Excluded).Host, AddressOf(targets.First(t => t.Excluded))) ?? "";
            items.Add(new MenuItem
            {
                Header = single ? $"Never pinged: on the never-ping list{(entry.Length > 0 ? $" ({MenuText(entry)})" : "")}"
                    : $"{excluded} of these are on the never-ping list and are never pinged",
                IsEnabled = false,
            });
        }

        bool allPaused = targets.All(t => t.Paused);
        var pause = new MenuItem { Header = allPaused ? "Resume" : "Pause", InputGestureText = "Space" };
        pause.Click += (_, _) => SetPaused(targets, !allPaused);
        items.Add(pause);

        if (targets.All(t => t.IsPortCheck))
        {
            items.Add(new MenuItem { Header = single ? $"Checks {(targets[0].Probe == ProbeKind.Udp ? "UDP" : "TCP")} port {targets[0].Port} (no route to trace)" : "Port checks (no route to trace)", IsEnabled = false });
        }
        else
        {
            var trace = new MenuItem { Header = "Trace the route (every hop)", IsChecked = targets.All(t => !t.FinalHopOnly) };
            trace.Click += (_, _) => SetFinalHopOnly(targets, false);
            var ping = new MenuItem { Header = "Ping only (destination)", IsChecked = targets.All(t => t.FinalHopOnly) };
            ping.Click += (_, _) => SetFinalHopOnly(targets, true);
            items.Add(trace);
            items.Add(ping);
        }
        var port = new MenuItem { Header = "Add a port check for this host…", IsEnabled = single, ToolTip = "Also check a TCP or UDP port on this host, as a line of its own next to this one" };
        port.Click += (_, _) => AskPortCheck(targets[0]);
        items.Add(port);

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

        if (includeOpen)
        {
            items.Add(new Separator());
            AddMoveItems(items, targets);
        }

        items.Add(new Separator());
        var export = new MenuItem { Header = "Export samples as CSV…" };
        export.Click += (_, _) => ExportSamples(targets);
        items.Add(export);
        var remove = new MenuItem { Header = single ? "Remove" : $"Remove {targets.Count} devices", InputGestureText = "Del" };
        remove.Click += (_, _) => RemoveTargets(targets);
        items.Add(remove);
    }

    /// <summary>Asks which port to check on a device's host and adds the check right below the device.</summary>
    private void AskPortCheck(Target device)
    {
        string? text = TextPrompt.Ask(this, "Add a port check",
            $"Which port on {device.HostName}? A number is a TCP port, for example 5080. For UDP write udp/5080. Several ports may be separated by spaces.", "");
        if (!string.IsNullOrWhiteSpace(text)) AddPortChecks(device, text);
    }

    /// <summary>
    /// Adds a check of one or more ports on a device's host. Each is a line of its own, in the same
    /// folder and right below the device, measured as often as the device.
    /// </summary>
    internal List<Target> AddPortChecks(Target device, string ports)
    {
        var items = new List<ParsedTarget>();
        var notUnderstood = new List<string>();
        string name = string.IsNullOrWhiteSpace(device.Label) || device.IsPortCheck ? "" : device.Label;
        foreach (string token in ports.Split(new[] { ' ', ',', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Endpoint.TryParsePort(token, out var kind, out int port)) { notUnderstood.Add(token); continue; }
            var endpoint = new Endpoint(device.HostName, kind, port);
            items.Add(new ParsedTarget(endpoint.ToString(), name.Length > 0 ? $"{name}  {endpoint.Describe()}" : ""));
        }

        var folder = Folders.FolderOf(device);
        var added = AddTargets(items, device.IntervalMs, finalHopOnly: true, folder);
        if (added.Count > 0 && folder is not null)
            Folders.Move(added, folder, Folders.TargetsOf(folder).ToList().IndexOf(device) + 1);
        RevealAdded(added);

        var notes = new List<string>();
        if (added.Count > 0) notes.Add($"Added {(added.Count == 1 ? $"a check of {added[0].Endpoint.Describe()}" : $"{added.Count} port checks")} on {device.HostName}.{WaitingNote(added)}");
        int existing = items.Count - added.Count - _refused.Count;
        if (existing > 0) notes.Add(existing == 1 ? "That port is already being checked." : $"{existing} of those ports are already being checked.");
        if (_refused.Count > 0) notes.Add(RefusedNote().Trim());
        if (notUnderstood.Count > 0) notes.Add("Not a port: " + string.Join(", ", notUnderstood.Take(4)) + ". Write a number from 1 to 65535, or udp/ and the number.");
        if (notes.Count > 0) Notify(string.Join("  ", notes));
        return added;
    }

    private static System.Net.IPAddress? AddressOf(Target t)
    {
        lock (t.Sync) return t.Address;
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
        string? name = TextPrompt.Ask(this, "Rename device", $"Display name for {t.Host} (leave empty to show the host):", t.Label);
        if (name is not null) RenameTo(t, name);
    }

    /// <summary>Gives a device another display name. It is kept in the app's settings at once; the folder's XML file gets it with Save.</summary>
    internal void RenameTo(Target t, string name)
    {
        t.Label = name.Trim();
        MarkDirty();
        RefreshFolders(); // the folder may now differ from its file
        UpdateRows();
        UpdateTraceHeader();
    }

    private void RemoveTargets(List<Target> targets)
    {
        if (targets.Count == 0) return;
        string what = targets.Count == 1 ? $"“{targets[0].DisplayName}”" : $"{targets.Count} devices";
        if (!MessageDialog.Confirm(this, "Remove " + (targets.Count == 1 ? "device" : "devices"),
                $"Stop monitoring {what}? The recorded history for {(targets.Count == 1 ? "it" : "them")} is discarded.", "Remove")) return;
        Discard(targets);
    }
}
