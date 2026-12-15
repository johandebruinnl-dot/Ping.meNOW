using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PingMeNow.Core;
using PingMeNow.Core.Alerts;
using PingMeNow.Core.Model;
using PingMeNow.Core.Storage;
using PingMeNow.Dialogs;
using PingMeNow.Theme;

namespace PingMeNow;

public partial class MainWindow : Window
{
    private static readonly int[] IntervalPresets = { 500, 1000, 2500, 5000, 10000, 30000, 60000, 300000 };

    private readonly ObservableCollection<SummaryRow> _rows = new();
    private readonly DispatcherTimer _timer;
    private Target? _traceTarget;
    private int _tick;
    private readonly Queue<(DateTime Time, long Sent)> _rateSamples = new();
    private double _packetRate;
    private bool _workspaceDirty;
    private bool _syncingCombos;
    private string _notice = "";
    private DateTime _noticeUntil;
    private bool _exiting;
    private TrayIcon? _tray;

    public MainWindow()
    {
        InitializeComponent();
        Title = AppInfo.ProductName + (Services.DemoMode ? "  –  demonstration data" : "");
        SourceInitialized += (_, _) => Palette.ApplyTitleBar(this);
        BrandName.Text = AppInfo.ProductName;
        BrandByline.Text = AppInfo.Byline;
        BrandMark.ToolTip = $"{AppInfo.ProductName}  ·  {AppInfo.Byline}  ·  {AppInfo.Website}";
        SummaryGrid.ItemsSource = _rows;
        InitFolders();

        FillCombos();
        TraceGrid.PinToggled += TogglePinnedHop;
        TraceGrid.AddTargetRequested += host =>
        {
            // a router from the hop table joins the folder of the device it was found on the way to
            var folder = _traceTarget is null ? null : Folders.FolderOf(_traceTarget);
            int n = AddTargets(new[] { new Core.Net.ParsedTarget(host, "") }, SelectedInterval, finalHopOnly: false, folder).Count;
            Notify(n > 0 ? $"Now monitoring {host}." : _refused.Count > 0 ? RefusedNote().Trim() : $"{host} is already being monitored.");
        };

        Services.Engine.TargetsChanged += () => Dispatcher.BeginInvoke(new Action(QueueSync));
        Services.View.Changed += OnViewChanged;
        Services.Alerts.Fired += OnAlertFired;
        Palette.Changed += () => { UpdateRows(); UpdateTraceHeader(); UpdateStatusBar(); };

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => OnTimer(), Dispatcher);
        RestorePlacement();
        SyncRows();
        OnViewChanged();
        UpdateStatusBar();

        Loaded += (_, _) =>
        {
            _tray = new TrayIcon(this);
            AddBox.Focus();
        };
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    // ------------------------------------------------------------------ setup

    private void FillCombos()
    {
        _syncingCombos = true;
        foreach (int ms in IntervalPresets) IntervalBox.Items.Add(new ComboBoxItem { Content = Fmt.Interval(ms), Tag = ms });
        SelectByTag(IntervalBox, Services.Settings.DefaultIntervalMs, fallbackIndex: 2);

        foreach (int s in ViewState.WindowPresets) WindowBox.Items.Add(new ComboBoxItem { Content = Fmt.Span(s), Tag = s });
        foreach (int s in ViewState.FocusPresets)
            FocusBox.Items.Add(new ComboBoxItem { Content = s == 0 ? "Same as the graph" : s < 0 ? "Everything recorded" : "Last " + Fmt.Span(s), Tag = s });
        _syncingCombos = false;

        IntervalBox.SelectionChanged += (_, _) =>
        {
            if (_syncingCombos || IntervalBox.SelectedItem is not ComboBoxItem item) return;
            Services.Settings.DefaultIntervalMs = (int)item.Tag;
            MarkDirty();
        };
        WindowBox.SelectionChanged += (_, _) =>
        {
            if (!_syncingCombos && WindowBox.SelectedItem is ComboBoxItem item) Services.View.WindowSeconds = (int)item.Tag;
        };
        FocusBox.SelectionChanged += (_, _) =>
        {
            if (!_syncingCombos && FocusBox.SelectedItem is ComboBoxItem item) Services.View.FocusSeconds = (int)item.Tag;
        };
    }

    private static void SelectByTag(ComboBox box, int value, int fallbackIndex = -1)
    {
        foreach (ComboBoxItem item in box.Items)
        {
            if ((int)item.Tag == value) { box.SelectedItem = item; return; }
        }
        box.SelectedIndex = fallbackIndex;
    }

    private int SelectedInterval => IntervalBox.SelectedItem is ComboBoxItem item ? (int)item.Tag : Services.Settings.DefaultIntervalMs;

    private void RestorePlacement()
    {
        var p = Services.Workspace.Window;
        if (p is null || p.Width < 400 || p.Height < 300) return;
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!screen.IntersectsWith(new Rect(p.Left + 40, p.Top + 10, Math.Max(1, p.Width - 80), 40))) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = p.Left; Top = p.Top; Width = p.Width; Height = p.Height;
        if (p.Maximized) WindowState = WindowState.Maximized;
    }

    private void SavePlacement()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (bounds.IsEmpty) return;
        Services.Workspace.Window = new WindowPlacement
        {
            Left = bounds.Left, Top = bounds.Top, Width = bounds.Width, Height = bounds.Height, Maximized = WindowState == WindowState.Maximized,
        };
    }

    internal void MarkDirty() => _workspaceDirty = true;

    internal void Notify(string message)
    {
        _notice = message;
        _noticeUntil = DateTime.UtcNow.AddSeconds(7);
        UpdateStatusBar();
    }

    // ------------------------------------------------------------------ periodic refresh

    private void OnTimer()
    {
        _tick++;
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            UpdateRows();
            Services.View.RaiseTick();
            UpdateTraceHeader();
            if (_tick % 2 == 0) UpdateStatusBar();
        }
        if (_tick % 120 == 0) Services.Engine.TrimHistory();
        if (_tick % 20 == 0) Services.Alerts.Prune(); // also drops alerts of a device whose name turned out to be on the never-ping list
        if (_tick % 600 == 0) Task.Run(Services.SaveHistory);
        if (_workspaceDirty && _tick % 4 == 0)
        {
            _workspaceDirty = false;
            SavePlacement();
            Task.Run(() => Services.SaveWorkspace());
        }
        // Changes that cannot be written to disk would be gone after a restart: say so, once per reason.
        if (Services.SaveError != _reportedSaveError)
        {
            _reportedSaveError = Services.SaveError;
            if (_reportedSaveError is not null)
                Notify($"Your changes are NOT being saved: {_reportedSaveError}  (settings file: {Workspace.DefaultPath})");
            UpdateStatusBar();
        }
    }

    private void UpdateRows()
    {
        var (from, to) = Services.View.FocusTicks(DateTime.UtcNow);
        var display = Services.Settings.Display;
        foreach (var row in _rows) row.Update(from, to, display, Services.Alerts.IsActive(row.Target.Id));
        foreach (var item in _folderItems) item.Update(Folders);
        UpdateStatusCounts();
        UpdateViewHeader();
    }

    private void UpdateLiveSorting()
    {
        if (CollectionViewSource.GetDefaultView(_rows) is not ListCollectionView view) return;
        view.LiveSortingProperties.Clear();
        foreach (var sort in view.SortDescriptions) view.LiveSortingProperties.Add(sort.PropertyName);
        view.IsLiveSorting = view.SortDescriptions.Count > 0;
    }

    private void OnViewChanged()
    {
        var view = Services.View;
        _syncingCombos = true;
        SelectByTag(WindowBox, view.WindowSeconds);
        SelectByTag(FocusBox, view.FocusSeconds);
        _syncingCombos = false;

        bool history = !view.IsLive || view.FocusPeriod is not null;
        HistoryBanner.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        if (history)
        {
            var parts = new List<string>();
            if (!view.IsLive) parts.Add($"Looking at history: the graphs end at {view.EndUtc!.Value.ToLocalTime():ddd d MMM HH:mm:ss}");
            if (view.FocusPeriod is { } p) parts.Add($"statistics cover {p.From.ToLocalTime():HH:mm:ss} – {p.To.ToLocalTime():HH:mm:ss}");
            string text = string.Join("  ·  ", parts);
            HistoryText.Text = char.ToUpper(text[0]) + text[1..] + ". Measuring continues in the background.";
        }
        MarkDirty();
        UpdateRows();
    }

    private void UpdateStatusBar()
    {
        var targets = Services.Engine.Targets;
        var now = DateTime.UtcNow;
        // packets per second, averaged over the last ten seconds so it does not flicker between bursts
        _rateSamples.Enqueue((now, Services.Engine.PacketsSent));
        while (_rateSamples.Count > 2 && (now - _rateSamples.Peek().Time).TotalSeconds > 10) _rateSamples.Dequeue();
        var oldest = _rateSamples.Peek();
        double elapsed = (now - oldest.Time).TotalSeconds;
        _packetRate = elapsed > 0.5 ? (Services.Engine.PacketsSent - oldest.Sent) / elapsed : 0;

        if (now < _noticeUntil)
        {
            StatusText.Text = _notice;
        }
        else
        {
            int excluded = targets.Count(t => t.Excluded);
            int paused = targets.Count(t => t.Paused && !t.Excluded);
            var parts = new List<string> { Devices(targets.Count) + (Folders.FolderCount > 1 ? $" in {Folders.FolderCount} folders" : "") };
            if (paused > 0) parts.Add($"{paused} paused");
            if (excluded > 0) parts.Add($"{excluded} excluded (never pinged)");
            if (targets.Count > paused + excluded) parts.Add($"{_packetRate:0.#} packets/s");
            if (_tick % 20 < 2 || _memoryText.Length == 0) _memoryText = "history in memory " + Fmt.Bytes(targets.Sum(t => t.ApproximateBytes()));
            if (targets.Count > 0) parts.Add(_memoryText);
            if (Services.DemoMode) parts.Insert(0, "Demonstration data, nothing is sent on the network");
            if (Services.SaveError is { } saveError) parts.Insert(0, "Changes are NOT being saved: " + saveError);
            StatusText.Text = string.Join("   ·   ", parts);
        }

        int active = Services.Alerts.ActiveCount;
        bool anyRule = Services.Workspace.Alerts.Any(r => r.Enabled);
        AlertDot.Fill = active > 0 ? Palette.BadBrush : anyRule ? Palette.GoodBrush : Palette.IdleBrush;
        AlertText.Text = active > 0 ? (active == 1 ? "1 active alert" : $"{active} active alerts") : anyRule ? "No active alerts" : "Alerts are off";

        bool anyRunning = targets.Any(t => t.IsActive);
        _pausedByPauseAll.RemoveAll(t => !t.Paused || !targets.Contains(t));
        bool canResume = !anyRunning && _pausedByPauseAll.Count > 0;
        PauseAllIcon.Text = canResume ? "\uE768" : "\uE769";
        PauseAllButton.IsEnabled = anyRunning || canResume;
        PauseAllButton.ToolTip = canResume ? $"Resume the {Devices(_pausedByPauseAll.Count)} that were being pinged"
            : anyRunning ? "Pause everything" : "Nothing is being pinged. Start a folder with its Start button.";
    }

    private string _memoryText = "";
    private string? _reportedSaveError;

    // ------------------------------------------------------------------ alerts

    private void OnAlertFired(AlertEvent ev, AlertRule rule)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (rule.PlaySound && !Services.Quiet)
            {
                try { (ev.Kind == AlertEventKind.Ended ? System.Media.SystemSounds.Asterisk : System.Media.SystemSounds.Exclamation).Play(); }
                catch (Exception) { }
            }
            if (rule.ShowNotification)
                _tray?.ShowNotification($"{ev.KindText}: {ev.TargetName}", $"{rule.Name} – {ev.Message}", warning: ev.Kind != AlertEventKind.Ended);
            Notify($"{ev.TimeUtc.ToLocalTime():HH:mm:ss}  {ev.KindText}: {ev.TargetName} – {ev.Message}");
            UpdateRows();
        }));
    }

    // ------------------------------------------------------------------ window lifetime

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && TracePage.Visibility == Visibility.Visible && !RoutePopup.IsOpen)
        {
            ShowSummary();
            e.Handled = true;
        }
        else if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control)
        {
            AddBox.Focus();
            AddBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && SummaryPage.Visibility == Visibility.Visible)
        {
            FilterBox.Focus();
            FilterBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && SummaryPage.Visibility == Visibility.Visible)
        {
            if (_view is not null) SaveFolder(_view);
            else Notify("Open a folder on the left to save it. To save all folders to one file, use Profiles.");
            e.Handled = true;
        }
        else if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Services.View.BackToLive();
            e.Handled = true;
        }
    }

    /// <summary>Really quit (used by the tray menu), even when "close to tray" is on.</summary>
    internal void ExitApplication()
    {
        _exiting = true;
        Close();
    }

    internal void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (Services.Settings.CloseToTray && !_exiting)
        {
            e.Cancel = true;
            Hide();
            _tray?.ShowNotification(AppInfo.ProductName + " keeps running", "Monitoring continues in the background. Right-click the tray icon to exit.", warning: false);
            return;
        }
        _timer.Stop();
        SavePlacement();
        if (!Services.SaveWorkspace() && !Services.Quiet)
            MessageDialog.Show(this, "Your changes could not be saved",
                $"The settings file could not be written:\n{Workspace.DefaultPath}\n\n{Services.SaveError}\n\n" +
                "Folders and devices you changed in this session will not be there next time. To keep a folder, save it to an XML file first (Cancel is not possible here: the app is closing).");
        Services.SaveHistory();
        _tray?.Dispose();
        Services.Alerts.Dispose();
        Services.Engine.Dispose();
        Application.Current.Shutdown();
    }

    internal static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null)
        {
            if (d is T match) return match;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }
}
