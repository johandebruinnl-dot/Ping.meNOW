using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;
using PingMeNow.Core.Storage;
using PingMeNow.Dialogs;
using PingMeNow.Theme;

namespace PingMeNow;

/// <summary>One line of the folder list: a folder, or "All devices" (when <see cref="Folder"/> is null).</summary>
public sealed class FolderItem : INotifyPropertyChanged
{
    private const string PlayGlyph = "", PauseGlyph = "";

    public FolderItem(DeviceFolder? folder) => Folder = folder;

    public DeviceFolder? Folder { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    private string _name = "", _countText = "", _tip = "", _runGlyph = PlayGlyph, _runTip = "";
    private Brush _dotFill = Brushes.Transparent, _dotStroke = Brushes.Transparent, _dropBrush = Brushes.Transparent, _runBrush = Brushes.Transparent;
    private Visibility _runVisibility = Visibility.Hidden;
    private FontWeight _weight = FontWeights.Normal;

    public string Name { get => _name; private set => Set(ref _name, value); }
    public string CountText { get => _countText; private set => Set(ref _countText, value); }
    public string Tip { get => _tip; private set => Set(ref _tip, value); }
    public Brush DotFill { get => _dotFill; private set => Set(ref _dotFill, value); }
    public Brush DotStroke { get => _dotStroke; private set => Set(ref _dotStroke, value); }
    public Visibility DotVisibility => Folder is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AllVisibility => Folder is null ? Visibility.Visible : Visibility.Collapsed;
    public FontWeight Weight { get => _weight; private set => Set(ref _weight, value); }
    public string RunGlyph { get => _runGlyph; private set => Set(ref _runGlyph, value); }
    public string RunTip { get => _runTip; private set => Set(ref _runTip, value); }
    public Brush RunBrush { get => _runBrush; private set => Set(ref _runBrush, value); }
    public Visibility RunVisibility { get => _runVisibility; private set => Set(ref _runVisibility, value); }
    /// <summary>The outline shown while devices are dragged over this folder.</summary>
    public Brush DropBrush { get => _dropBrush; set => Set(ref _dropBrush, value); }

    public void Update(FolderSet set)
    {
        if (Folder is null)
        {
            var all = set.AllTargets();
            int on = all.Count(t => t.IsActive);
            Name = "All devices";
            CountText = Count(on, all.Count);
            Tip = all.Count == 0 ? "Every device, whatever folder it is in" : $"Every device in every folder: {all.Count} in total, {on} being pinged";
            return;
        }

        var items = set.TargetsOf(Folder);
        int running = 0;
        bool down = false;
        foreach (var t in items)
        {
            if (!t.IsActive) continue;
            running++;
            lock (t.Sync) down |= t.State == TargetState.ResolveFailed || (t.Times.End > 0 && Stats.TrailingLost(t.Final, 3) >= 3);
        }

        bool unsaved = set.HasUnsavedChanges(Folder);
        Name = unsaved ? Folder.Name + " *" : Folder.Name; // changes that are not in the folder's file yet
        CountText = Count(running, items.Count);
        Weight = running > 0 ? FontWeights.SemiBold : FontWeights.Normal;
        DotFill = running == 0 ? Brushes.Transparent : down ? Palette.BadBrush : Palette.GoodBrush;
        DotStroke = running == 0 ? Palette.IdleBrush : down ? Palette.BadBrush : Palette.GoodBrush;
        RunVisibility = items.Count > 0 ? Visibility.Visible : Visibility.Hidden;
        RunGlyph = running > 0 ? PauseGlyph : PlayGlyph;
        RunBrush = running > 0 ? Palette.TextDimBrush : Palette.AccentBrush;
        string devices = items.Count == 1 ? "1 device" : $"{items.Count} devices";
        RunTip = running > 0 ? $"Pause “{Folder.Name}”" : $"Start pinging the {devices} in “{Folder.Name}”";
        string state = items.Count == 0 ? $"{Folder.Name}: empty"
            : running == 0 ? $"{Folder.Name}: {devices}, paused. Right-click to start."
            : running == items.Count ? $"{Folder.Name}: {devices}, being pinged" + (down ? ", at least one is down" : "")
            : $"{Folder.Name}: {devices}, {running} being pinged" + (down ? ", at least one is down" : "");
        Tip = unsaved ? state + "  * It has changes that are not in its file yet: open it and press Save (Ctrl+S)." : state;
    }

    private static string Count(int running, int total) => running == 0 || running == total ? total.ToString() : $"{running}/{total}";

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>
/// Folders: the list on the left, which folder the table shows, starting and pausing a folder,
/// and arranging devices by dragging or with Move up / Move down.
/// </summary>
public partial class MainWindow
{
    private const string DragFormat = "PingMeNow.Devices";

    private readonly ObservableCollection<FolderItem> _folderItems = new();
    private readonly Dictionary<Target, SummaryRow> _rowCache = new();
    private DeviceFolder? _view;        // the folder the table shows; null = all devices
    private DeviceFolder? _lastFolder;  // where new devices go while "All devices" is shown
    private bool _syncQueued, _refreshingFolders;

    private static FolderSet Folders => Services.Folders;

    private static string Devices(int n) => n == 1 ? "1 device" : $"{n} devices";

    private void InitFolders()
    {
        FolderList.ItemsSource = _folderItems;
        _view = Folders.Find(Services.Workspace.SelectedFolder);
        _lastFolder = _view;
        SummaryGrid.Sorting += SummaryGrid_Sorting;
    }

    /// <summary>The folder new devices go into: the one that is open, else the one used last, else the first.</summary>
    internal DeviceFolder AddFolder()
    {
        if (_view is not null && Folders.Contains(_view)) return _view;
        if (_lastFolder is not null && Folders.Contains(_lastFolder)) return _lastFolder;
        var folders = Folders.Folders;
        if (folders.Count > 0) return folders[0];
        // The very first device: a folder that measures right away, so "type an address, press Enter" just works.
        return Folders.Create(FolderSet.DefaultName, startsPaused: false);
    }

    // ------------------------------------------------------------------ the folder list

    /// <summary>Brings the folder list in line with the folders, and keeps the open folder selected.</summary>
    private void RefreshFolders()
    {
        _refreshingFolders = true;
        try
        {
            var wanted = new List<DeviceFolder?> { null };
            wanted.AddRange(Folders.Folders);
            for (int i = _folderItems.Count - 1; i >= 0; i--)
                if (!wanted.Contains(_folderItems[i].Folder)) _folderItems.RemoveAt(i);
            for (int i = 0; i < wanted.Count; i++)
            {
                int at = -1;
                for (int j = 0; j < _folderItems.Count; j++)
                    if (ReferenceEquals(_folderItems[j].Folder, wanted[i])) { at = j; break; }
                if (at < 0) _folderItems.Insert(i, new FolderItem(wanted[i]));
                else if (at != i) _folderItems.Move(at, i);
            }

            if (_view is not null && !Folders.Contains(_view)) _view = null;
            if (_lastFolder is not null && !Folders.Contains(_lastFolder)) _lastFolder = null;
            foreach (var item in _folderItems) item.Update(Folders);
            var selected = _folderItems.First(f => ReferenceEquals(f.Folder, _view));
            if (!ReferenceEquals(FolderList.SelectedItem, selected)) FolderList.SelectedItem = selected;
        }
        finally
        {
            _refreshingFolders = false;
        }
        UpdateAddHint();
    }

    private void FolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingFolders) return;
        if (FolderList.SelectedItem is FolderItem item) OpenView(item.Folder);
        else RefreshFolders(); // the list must always have one line selected
    }

    /// <summary>Shows a folder (or all devices, with null) in the table.</summary>
    internal void OpenView(DeviceFolder? folder)
    {
        _view = folder;
        if (folder is not null) _lastFolder = folder;
        Services.Workspace.SelectedFolder = folder?.Id ?? Guid.Empty;
        MarkDirty();
        SyncRows();
    }

    private void UpdateAddHint()
    {
        var folders = Folders.Folders;
        // Only name the folder when there is a choice; a single folder needs no explanation.
        if (folders.Count <= 1 && _view is null) { AddHint.Text = "Host name or IP address"; return; }
        var destination = _view ?? (_lastFolder is not null && Folders.Contains(_lastFolder) ? _lastFolder : folders.FirstOrDefault());
        AddHint.Text = destination is null ? "Host name or IP address" : $"Add to {destination.Name}: host name or IP address";
    }

    // ------------------------------------------------------------------ the table follows the open folder

    /// <summary>Several changes in a row (a long list being added) lead to one refresh.</summary>
    private void QueueSync()
    {
        if (_syncQueued) return;
        _syncQueued = true;
        Dispatcher.BeginInvoke(new Action(() => { _syncQueued = false; SyncRows(); }), DispatcherPriority.Background);
    }

    /// <summary>Brings the folder list and the table in line with what is being monitored.</summary>
    private void SyncRows()
    {
        var monitored = Services.Engine.Targets;
        var alive = monitored.ToHashSet();

        // Every monitored device is in exactly one folder, and nothing else is in a folder.
        foreach (var t in Folders.AllTargets())
            if (!alive.Contains(t)) Folders.Remove(t);
        var filed = Folders.AllTargets().ToHashSet();
        foreach (var t in monitored)
            if (!filed.Contains(t)) Folders.Add(AddFolder(), t);

        RefreshFolders();

        foreach (var gone in _rowCache.Keys.Where(k => !alive.Contains(k)).ToList()) _rowCache.Remove(gone);
        var wanted = new List<SummaryRow>();
        foreach (var folder in _view is null ? Folders.Folders : new[] { _view })
        {
            foreach (var t in Folders.TargetsOf(folder))
            {
                if (!_rowCache.TryGetValue(t, out var row)) _rowCache[t] = row = new SummaryRow(t);
                row.FolderName = folder.Name;
                wanted.Add(row);
            }
        }
        Reconcile(_rows, wanted);

        UpdateFolderColumn();
        bool empty = _rows.Count == 0;
        bool nothingAtAll = alive.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        SummaryGrid.Visibility = empty ? Visibility.Hidden : Visibility.Visible;
        SummaryHeader.Visibility = empty && _view is null ? Visibility.Hidden : Visibility.Visible;
        if (empty)
        {
            bool firstRun = nothingAtAll && Folders.FolderCount == 0;
            BrandLockup.Visibility = _view is null && nothingAtAll ? Visibility.Visible : Visibility.Collapsed;
            EmptyTitle.Text = _view is null ? "Nothing is being monitored yet" : $"“{_view.Name}” is empty";
            EmptyText.Text = _view is not null
                ? "Type a host name or IP address in the box at the top left and press Enter, paste a list, or let the app discover devices. They are added to this folder" +
                  (Folders.IsPaused(_view) ? " and wait until you press Start pinging." : " and are pinged right away.")
                : firstRun
                    ? "Type a host name or IP address in the box at the top left and press Enter. Each device is pinged continuously, and the route to it is traced hop by hop so you can see where latency or packet loss begins.\n\nFolders keep groups apart, for example switches, servers and firewalls. Each folder is started and paused on its own."
                    : "Your folders are empty. Pick a folder on the left and add devices to it.";
            EmptyNewFolder.Visibility = EmptyImport.Visibility = _view is null ? Visibility.Visible : Visibility.Collapsed;
            EmptyGateway.Visibility = firstRun ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_traceTarget is not null && !alive.Contains(_traceTarget)) ShowSummary();
        Services.Alerts.Prune();
        UpdateRows();
        UpdateStatusBar();
    }

    /// <summary>
    /// "All devices" names each device's folder in a column of its own, when there is more than one
    /// folder and the table is wide enough for it. In a narrow window the column is left out; the
    /// devices are still listed folder by folder.
    /// </summary>
    private void UpdateFolderColumn()
    {
        const double roomNeeded = 1070;
        bool show = _view is null && Folders.FolderCount > 1 && (SummaryGrid.ActualWidth == 0 || SummaryGrid.ActualWidth >= roomNeeded);
        var wanted = show ? Visibility.Visible : Visibility.Collapsed;
        if (FolderColumn.Visibility != wanted) FolderColumn.Visibility = wanted;
    }

    private void SummaryGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) UpdateFolderColumn();
    }

    /// <summary>Makes a bound list equal to <paramref name="wanted"/> with as few changes as possible, so selection and scroll position stay.</summary>
    private static void Reconcile<T>(ObservableCollection<T> list, IReadOnlyList<T> wanted) where T : class
    {
        var keep = new HashSet<T>(wanted);
        if (list.Count > 0 && !list.Any(keep.Contains)) list.Clear(); // another folder altogether
        for (int i = list.Count - 1; i >= 0; i--)
            if (!keep.Contains(list[i])) list.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
        {
            if (i < list.Count && ReferenceEquals(list[i], wanted[i])) continue;
            int at = -1;
            for (int j = i + 1; j < list.Count; j++)
                if (ReferenceEquals(list[j], wanted[i])) { at = j; break; }
            if (at < 0) list.Insert(i, wanted[i]); else list.Move(at, i);
        }
    }

    /// <summary>The line above the table: which folder this is, how many devices, and its start/pause button.</summary>
    private void UpdateViewHeader()
    {
        int count = _rows.Count;
        int running = _rows.Count(r => r.Target.IsActive);
        ViewTitle.Text = _view?.Name ?? "All devices";

        string facts;
        if (_view is null)
        {
            int folders = Folders.FolderCount;
            facts = Devices(count) + (folders > 1 ? $" in {folders} folders" : "") + (count > 0 && running == 0 ? "  ·  all paused" : running < count ? $"  ·  {running} being pinged" : "");
        }
        else if (count == 0) facts = Folders.IsPaused(_view) ? "empty  ·  new devices wait for Start" : "empty  ·  new devices are pinged right away";
        else
        {
            int excluded = _rows.Count(r => r.Target.Excluded);
            facts = Devices(count) + (running == 0 ? (excluded == count ? "  ·  all on the never-ping list" : "  ·  paused") : running < count ? $"  ·  {running} being pinged" : "");
        }
        ViewFacts.Text = facts;

        ViewRunButton.Visibility = _view is null ? Visibility.Collapsed : Visibility.Visible;
        ViewSaveButton.Visibility = _view is null ? Visibility.Collapsed : Visibility.Visible;
        if (_view is not null)
        {
            // Save: to the folder's XML file. The app's own settings keep folders between sessions anyway;
            // the file is what is shared, loaded elsewhere, or loaded again with --profile.
            bool hasFile = _view.File.Length > 0;
            bool changed = hasFile && Folders.HasUnsavedChanges(_view);
            ViewSaveText.Text = !hasFile ? "Save…" : changed ? "Save changes" : "Saved";
            ViewSaveButton.IsEnabled = count > 0 && (!hasFile || changed);
            ViewSaveButton.ToolTip = !hasFile
                ? "Save this folder to an XML file (Ctrl+S). The app remembers your folders by itself; the file is for sharing them or loading them elsewhere."
                : changed ? $"This folder has changes that are not in its file yet. Save writes them to {_view.File} (Ctrl+S)."
                : $"Everything in this folder is saved in {_view.File}";
        }
        if (_view is not null)
        {
            bool paused = running == 0 && Folders.IsPaused(_view);
            var style = (Style)FindResource(paused ? "PrimaryButton" : typeof(Button));
            if (!ReferenceEquals(ViewRunButton.Style, style)) ViewRunButton.Style = style;
            ViewRunText.Text = paused ? "Start pinging" : "Pause";
            ViewRunIcon.Text = paused ? "" : "";
            ViewRunButton.ToolTip = paused
                ? (count == 0 ? "Devices added to this folder will be pinged right away" : $"Start pinging the {Devices(count)} in this folder")
                : (count == 0 ? "Devices added to this folder will wait until you start it" : "Stop pinging the devices in this folder. What was recorded stays.");
        }

        var sort = SummaryGrid.Items.SortDescriptions;
        SortChip.Visibility = sort.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (sort.Count > 0)
        {
            var column = SummaryGrid.Columns.FirstOrDefault(c => c.SortDirection is not null);
            SortChipText.Text = "Sorted by " + (column?.Header as string ?? "a column").ToLowerInvariant();
        }
    }

    // ------------------------------------------------------------------ sorting versus your own order

    private bool IsSorted => SummaryGrid.Items.SortDescriptions.Count > 0;

    /// <summary>Clicking a column sorts ascending, then descending, and the third click returns to the user's own order.</summary>
    private void SummaryGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        if (e.Column.SortDirection == ListSortDirection.Descending)
        {
            e.Handled = true;
            ClearSorting();
            return;
        }
        Dispatcher.BeginInvoke(new Action(() => { UpdateLiveSorting(); UpdateViewHeader(); }), DispatcherPriority.Background);
    }

    private void ClearSorting()
    {
        foreach (var column in SummaryGrid.Columns) column.SortDirection = null;
        SummaryGrid.Items.SortDescriptions.Clear();
        UpdateLiveSorting();
        UpdateViewHeader();
    }

    private void SortChip_Click(object sender, RoutedEventArgs e) => ClearSorting();

    // ------------------------------------------------------------------ starting and pausing a folder

    private void SetFolderPaused(DeviceFolder folder, bool paused)
    {
        int count = Folders.Count(folder);
        Folders.SetPaused(folder, paused);
        _pausedByPauseAll.Clear();
        MarkDirty();
        RefreshFolders();
        UpdateRows();
        UpdateTraceHeader();
        UpdateStatusBar();
        int blocked = Folders.TargetsOf(folder).Count(t => t.Excluded);
        Notify(count == 0
            ? (paused ? $"Devices added to “{folder.Name}” will wait until you start it." : $"Devices added to “{folder.Name}” will be pinged right away.")
            : paused ? $"Paused “{folder.Name}”. Nothing is sent to its {Devices(count)}; what was recorded stays."
                     : $"Started pinging the {Devices(count - blocked)} in “{folder.Name}”." +
                       (blocked > 0 ? $"  {blocked} on the never-ping list {(blocked == 1 ? "is" : "are")} left alone." : ""));
    }

    /// <summary>The small play/pause button on a folder's line.</summary>
    private void FolderRun_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FolderItem { Folder: { } folder }) return;
        SetFolderPaused(folder, Folders.RunningCount(folder) > 0);
        e.Handled = true;
    }

    /// <summary>The Start pinging / Pause button above the table.</summary>
    private void ViewRun_Click(object sender, RoutedEventArgs e)
    {
        if (_view is null) return;
        bool paused = Folders.RunningCount(_view) == 0 && Folders.IsPaused(_view);
        SetFolderPaused(_view, !paused);
    }

    // ------------------------------------------------------------------ making, renaming and removing folders

    private void NewFolder_Click(object sender, RoutedEventArgs e) => NewFolder();

    /// <summary>Asks for a name and makes the folder. Returns null when cancelled.</summary>
    private DeviceFolder? NewFolder(bool open = true)
    {
        string? name = TextPrompt.Ask(this, "New folder", "Name of the folder, for example Switches, Servers or Firewalls:", "");
        if (name is null) return null;
        name = FolderSet.CleanName(name);
        if (name.Length == 0) return null;
        if (Folders.FindByName(name) is { } existing)
        {
            Notify($"There already is a folder called “{existing.Name}”.");
            if (open) OpenView(existing);
            return existing;
        }
        var folder = Folders.Create(name, Services.Settings.NewFoldersStartPaused);
        MarkDirty();
        if (open) OpenView(folder); else RefreshFolders();
        Notify($"Made the folder “{folder.Name}”. Add devices with the box at the top left, Add list or Discover" +
               (folder.StartsPaused ? "; they wait until you press Start pinging." : "."));
        return folder;
    }

    private void RenameFolder(DeviceFolder folder)
    {
        string? name = TextPrompt.Ask(this, "Rename folder", "New name for the folder:", folder.Name);
        if (name is null) return;
        name = FolderSet.CleanName(name);
        if (name.Length == 0 || name == folder.Name) return;
        if (!Folders.Rename(folder, name))
        {
            MessageDialog.Show(this, "Rename folder", $"Another folder is already called “{name}”.");
            return;
        }
        MarkDirty();
        SyncRows();
    }

    private void MoveFolder(DeviceFolder folder, int direction)
    {
        int index = Folders.Folders.ToList().IndexOf(folder);
        if (index < 0 || !Folders.MoveFolder(folder, index + direction)) return;
        MarkDirty();
        SyncRows();
    }

    /// <summary>Stops monitoring devices: out of their folder and out of the engine.</summary>
    private void Discard(IEnumerable<Target> targets)
    {
        foreach (var t in targets)
        {
            Folders.Remove(t);
            Services.Engine.Remove(t);
        }
        MarkDirty();
        QueueSync();
    }

    /// <summary>"Clear": takes every device out of a folder after asking.</summary>
    private void ClearFolder(DeviceFolder folder)
    {
        int count = Folders.Count(folder);
        if (count == 0) { Notify($"“{folder.Name}” is already empty."); return; }
        if (!MessageDialog.Confirm(this, "Remove all devices",
                $"Remove all {Devices(count)} from “{folder.Name}”? They are no longer monitored and what was recorded for them is discarded. The folder itself stays.",
                count == 1 ? "Remove the device" : $"Remove {count} devices")) return;
        Discard(Folders.Clear(folder));
        Notify($"Removed {Devices(count)} from “{folder.Name}”.");
    }

    private void DeleteFolder(DeviceFolder folder)
    {
        int count = Folders.Count(folder);
        if (count > 0 && !MessageDialog.Confirm(this, "Delete folder",
                $"Delete the folder “{folder.Name}” and its {Devices(count)}? They are no longer monitored and what was recorded for them is discarded.",
                "Delete folder")) return;
        var targets = Folders.Delete(folder);
        Discard(targets);
        SyncRows();
        Notify(count == 0 ? $"Deleted the folder “{folder.Name}”." : $"Deleted the folder “{folder.Name}” with its {Devices(count)}.");
    }

    /// <summary>"Clear the list": every device in every folder. The folders stay unless asked otherwise.</summary>
    private void ClearEverything(bool foldersToo)
    {
        int count = Services.Engine.Targets.Count, folders = Folders.FolderCount;
        if (count == 0 && (!foldersToo || folders == 0)) { Notify("There is nothing to remove."); return; }
        string question = foldersToo
            ? $"Delete all {folders} folder{(folders == 1 ? "" : "s")} and the {Devices(count)} in them? Nothing is monitored afterwards, and what was recorded is discarded."
            : $"Remove all {Devices(count)} from every folder? Nothing is monitored afterwards, and what was recorded is discarded. The folders stay, empty.";
        if (!MessageDialog.Confirm(this, foldersToo ? "Delete all folders" : "Remove all devices", question, foldersToo ? "Delete everything" : $"Remove {Devices(count)}")) return;

        var targets = Services.Engine.Targets;
        if (foldersToo) Folders.DeleteAll();
        else foreach (var f in Folders.Folders) Folders.Clear(f);
        Discard(targets);
        SyncRows();
        Notify(foldersToo ? "Deleted all folders and devices." : $"Removed {Devices(count)}. The folders are empty now.");
    }

    /// <summary>
    /// "Save": writes a folder to its XML file, so that renames and other changes are in the file
    /// too. A folder that has no file yet (or with <paramref name="saveAs"/>) asks where first; that
    /// file is then the folder's file. Returns false when nothing was written.
    /// </summary>
    internal bool SaveFolder(DeviceFolder folder, bool saveAs = false, string? path = null)
    {
        var targets = Folders.TargetsOf(folder);
        if (targets.Count == 0) { Notify($"“{folder.Name}” is empty, so there is nothing to save."); return false; }
        if (path is null)
        {
            if (!saveAs && folder.File.Length > 0) path = folder.File;
            else
            {
                // offered in the app's own profiles folder first, so the file also shows up in the Profiles menu
                bool known = folder.File.Length > 0 && Directory.Exists(Path.GetDirectoryName(folder.File));
                var file = new SaveFileDialog
                {
                    Filter = ProfileFilter, DefaultExt = Profile.FileExtension, Title = $"Save the folder “{folder.Name}”",
                    FileName = known ? Path.GetFileName(folder.File) : ProfileStore.FileNameFor(folder.Name),
                    InitialDirectory = known ? Path.GetDirectoryName(folder.File) : ProfileStore.Folder,
                };
                if (file.ShowDialog(this) != true) return false;
                path = file.FileName;
            }
        }

        try
        {
            path = Path.GetFullPath(path);
            Profile.FromTargets(folder.Name, targets, keepPaused: false).Save(path);
            Folders.SetFile(folder, path);
            MarkDirty();
            RefreshFolders();
            UpdateViewHeader();
            Notify($"Saved “{folder.Name}” ({Devices(targets.Count)}) to {path}");
            return true;
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "Could not save the folder", $"{path}\n\n{ex.Message}");
            return false;
        }
    }

    private void ViewSave_Click(object sender, RoutedEventArgs e)
    {
        if (_view is not null) SaveFolder(_view);
    }

    // ------------------------------------------------------------------ menus

    private static MenuItem Item(string header, Action click, bool enabled = true, string? gesture = null)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        if (gesture is not null) item.InputGestureText = gesture;
        item.Click += (_, _) => click();
        return item;
    }

    private void BuildFolderMenu(ItemCollection items, DeviceFolder folder)
    {
        var targets = Folders.TargetsOf(folder).ToList();
        int excludedHere = targets.Count(t => t.Excluded);
        int count = targets.Count, running = targets.Count(t => t.IsActive);
        var all = Folders.Folders.ToList();
        int index = all.IndexOf(folder);

        int startable = targets.Count(t => t.Paused && !t.Excluded);
        var start = Item(count == 0 ? "Start pinging (devices added here start right away)" : running == 0 ? "Start pinging" : $"Start pinging the {startable} paused",
            () => SetFolderPaused(folder, false), enabled: count == 0 ? Folders.IsPaused(folder) : startable > 0);
        start.FontWeight = running == 0 ? FontWeights.SemiBold : FontWeights.Normal;
        items.Add(start);
        items.Add(Item(count == 0 ? "Pause (devices added here wait)" : "Pause", () => SetFolderPaused(folder, true), enabled: count == 0 ? !Folders.IsPaused(folder) : running > 0));
        if (excludedHere > 0)
            items.Add(new MenuItem { Header = $"{excludedHere} of them {(excludedHere == 1 ? "is" : "are")} on the never-ping list and {(excludedHere == 1 ? "is" : "are")} never pinged", IsEnabled = false });
        items.Add(new Separator());

        items.Add(Item("Add a list of devices…", () => { OpenView(folder); BulkAdd_Click(this, new RoutedEventArgs()); }));
        items.Add(Item("Discover devices…", () => { OpenView(folder); Discover_Click(this, new RoutedEventArgs()); }));
        items.Add(new Separator());

        if (count > 0)
        {
            var interval = new MenuItem { Header = "Measure every" };
            foreach (int ms in IntervalPresets)
            {
                int value = ms;
                var item = new MenuItem { Header = Fmt.Interval(value), IsChecked = targets.All(t => t.IntervalMs == value) };
                item.Click += (_, _) => { foreach (var t in targets) t.IntervalMs = value; MarkDirty(); UpdateRows(); };
                interval.Items.Add(item);
            }
            items.Add(interval);
            var trace = new MenuItem { Header = "Trace the route (every hop)", IsChecked = targets.All(t => !t.FinalHopOnly) };
            trace.Click += (_, _) => SetFinalHopOnly(targets, false);
            var ping = new MenuItem { Header = "Ping only (destination)", IsChecked = targets.All(t => t.FinalHopOnly) };
            ping.Click += (_, _) => SetFinalHopOnly(targets, true);
            items.Add(trace);
            items.Add(ping);
            items.Add(new Separator());
        }

        items.Add(Item("Rename…", () => RenameFolder(folder), gesture: "F2"));
        items.Add(Item("Move up", () => MoveFolder(folder, -1), enabled: index > 0, gesture: "Alt+Up"));
        items.Add(Item("Move down", () => MoveFolder(folder, +1), enabled: index >= 0 && index < all.Count - 1, gesture: "Alt+Down"));
        items.Add(new Separator());
        bool unsaved = Folders.HasUnsavedChanges(folder);
        var save = Item(folder.File.Length > 0 ? $"Save to {MenuText(Path.GetFileName(folder.File))}" : "Save this folder (XML)…", () => SaveFolder(folder), enabled: count > 0, gesture: "Ctrl+S");
        save.ToolTip = folder.File.Length > 0 ? $"Writes this folder, with your changes, to {folder.File}" : "Writes this folder to an XML file. From then on Save keeps that file up to date.";
        if (unsaved) save.FontWeight = FontWeights.SemiBold;
        items.Add(save);
        items.Add(Item("Save as (export XML)…", () => SaveFolder(folder, saveAs: true), enabled: count > 0));
        items.Add(new Separator());
        items.Add(Item(count == 0 ? "Remove all devices" : $"Remove all {Devices(count)}…", () => ClearFolder(folder), enabled: count > 0));
        items.Add(Item("Delete folder…", () => DeleteFolder(folder), gesture: "Del"));
    }

    private void BuildAllDevicesMenu(ItemCollection items)
    {
        int count = Services.Engine.Targets.Count, running = Services.Engine.Targets.Count(t => t.IsActive);
        items.Add(Item("New folder…", () => NewFolder()));
        items.Add(Item("Import a folder (XML)…", ImportProfile));
        items.Add(Item("Export all folders (XML)…", () => SaveProfile(export: true), enabled: count > 0));
        items.Add(new Separator());
        items.Add(Item("Pause everything", PauseEverything, enabled: running > 0));
        items.Add(new Separator());
        items.Add(Item(count == 0 ? "Remove all devices" : $"Remove all {Devices(count)}…", () => ClearEverything(foldersToo: false), enabled: count > 0));
        items.Add(Item("Delete all folders…", () => ClearEverything(foldersToo: true), enabled: Folders.FolderCount > 0));
    }

    private void FolderList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        FolderMenu.Items.Clear();
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as FolderItem;
        if (item is null) { BuildAllDevicesMenu(FolderMenu.Items); return; } // the empty part of the list
        if (item.Folder is null) BuildAllDevicesMenu(FolderMenu.Items);
        else BuildFolderMenu(FolderMenu.Items, item.Folder);
    }

    /// <summary>The "…" button above the table: the same menu as a right-click on the folder.</summary>
    private void ViewMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ViewMenuButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (_view is null) BuildAllDevicesMenu(menu.Items); else BuildFolderMenu(menu.Items, _view);
        menu.IsOpen = true;
    }

    private void FolderList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // a double-click on the name renames; the play/pause button handles its own clicks
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null) return;
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is FolderItem { Folder: { } folder }) RenameFolder(folder);
    }

    private void FolderList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (FolderList.SelectedItem is not FolderItem { Folder: { } folder }) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        switch (key)
        {
            case Key.F2: RenameFolder(folder); e.Handled = true; break;
            case Key.Delete: DeleteFolder(folder); e.Handled = true; break;
            case Key.Space: SetFolderPaused(folder, Folders.RunningCount(folder) > 0 || (Folders.Count(folder) == 0 && !Folders.IsPaused(folder))); e.Handled = true; break;
            case Key.Up when alt: MoveFolder(folder, -1); e.Handled = true; break;
            case Key.Down when alt: MoveFolder(folder, +1); e.Handled = true; break;
        }
    }

    // ------------------------------------------------------------------ arranging devices

    /// <summary>After devices were moved: show the new order and keep them selected.</summary>
    private void AfterArranging(IReadOnlyCollection<Target> moved)
    {
        MarkDirty();
        SyncRows();
        var rows = _rows.Where(r => moved.Contains(r.Target)).ToList();
        if (rows.Count == 0) return;
        SummaryGrid.SelectedItems.Clear();
        foreach (var row in rows) SummaryGrid.SelectedItems.Add(row);
        SummaryGrid.ScrollIntoView(rows[0]);
    }

    /// <summary>True when the order on screen is the user's own, so "up" and "down" mean something.</summary>
    private bool CanArrange()
    {
        if (!IsSorted) return true;
        Notify("The list is sorted by a column. Click “Sorted by…” above the table to return to your own order, then arrange the devices.");
        return false;
    }

    private void MoveDevices(List<Target> targets, int direction)
    {
        if (targets.Count == 0 || !CanArrange()) return;
        if (Folders.MoveBy(targets, direction)) AfterArranging(targets);
    }

    private void MoveDevicesToEdge(List<Target> targets, bool top)
    {
        if (targets.Count == 0 || !CanArrange()) return;
        bool changed = false;
        foreach (var group in targets.GroupBy(t => Folders.FolderOf(t)).Where(g => g.Key is not null))
            changed |= Folders.Move(group.ToList(), group.Key!, top ? 0 : int.MaxValue);
        if (changed) AfterArranging(targets);
    }

    /// <summary>Moves devices into another folder; they follow that folder's state (pinged or waiting).</summary>
    private void MoveDevicesToFolder(List<Target> targets, DeviceFolder folder, int index = int.MaxValue)
    {
        if (targets.Count == 0) return;
        var arriving = targets.Where(t => !ReferenceEquals(Folders.FolderOf(t), folder)).ToList();
        bool paused = Folders.IsPaused(folder);
        if (!Folders.Move(targets, folder, index)) return;
        foreach (var t in arriving) t.Paused = paused;
        AfterArranging(targets);
        if (arriving.Count > 0)
            Notify($"Moved {Devices(arriving.Count)} to “{folder.Name}”" + (paused ? ", which is paused: they wait until you start it." : "."));
    }

    private void AddMoveItems(ItemCollection items, List<Target> targets)
    {
        bool sorted = IsSorted;
        items.Add(Item("Move up", () => MoveDevices(targets, -1), enabled: !sorted, gesture: "Alt+Up"));
        items.Add(Item("Move down", () => MoveDevices(targets, +1), enabled: !sorted, gesture: "Alt+Down"));
        items.Add(Item("Move to the top", () => MoveDevicesToEdge(targets, top: true), enabled: !sorted, gesture: "Alt+Home"));
        items.Add(Item("Move to the bottom", () => MoveDevicesToEdge(targets, top: false), enabled: !sorted, gesture: "Alt+End"));

        var move = new MenuItem { Header = "Move to folder" };
        var current = targets.Select(t => Folders.FolderOf(t)).Distinct().ToList();
        foreach (var folder in Folders.Folders)
        {
            var destination = folder;
            var item = new MenuItem { Header = MenuText(folder.Name), IsChecked = current.Count == 1 && ReferenceEquals(current[0], folder) };
            item.IsEnabled = !item.IsChecked;
            item.Click += (_, _) => MoveDevicesToFolder(targets, destination);
            move.Items.Add(item);
        }
        move.Items.Add(new Separator());
        move.Items.Add(Item("New folder…", () => { if (NewFolder(open: false) is { } made) MoveDevicesToFolder(targets, made); }));
        items.Add(move);
    }

    // ------------------------------------------------------------------ dragging devices

    private Point _dragStart;
    private SummaryRow? _dragRow;
    private bool _dragArmed, _selectOnRelease;
    private List<Target>? _dragging;
    private FolderItem? _dropFolderItem;
    private bool _dragSortNoticeShown;

    private void SummaryGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragArmed = _selectOnRelease = false;
        _dragRow = null;
        if (e.ClickCount != 1) return;
        var source = e.OriginalSource as DependencyObject;
        if (FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(source) is not null) return;
        if (FindAncestor<DataGridRow>(source)?.Item is not SummaryRow row) return;

        _dragStart = e.GetPosition(SummaryGrid);
        _dragRow = row;
        _dragArmed = true;
        // Pressing on one of several selected rows must not collapse the selection, or the group
        // could never be dragged. If no drag follows, the click selects that row on release.
        if (Keyboard.Modifiers == ModifierKeys.None && SummaryGrid.SelectedItems.Count > 1 && SummaryGrid.SelectedItems.Contains(row))
        {
            _selectOnRelease = true;
            SummaryGrid.Focus();
            e.Handled = true;
        }
    }

    private void SummaryGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_selectOnRelease && _dragRow is not null) SummaryGrid.SelectedItem = _dragRow;
        _dragArmed = _selectOnRelease = false;
    }

    private void SummaryGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || _dragRow is null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { _dragArmed = false; return; }
        var pos = e.GetPosition(SummaryGrid);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance * 1.5 &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance * 1.5) return;

        _dragArmed = _selectOnRelease = false;
        if (!SummaryGrid.SelectedItems.Contains(_dragRow)) SummaryGrid.SelectedItem = _dragRow;
        // in the order they are shown, so a dragged group keeps its order
        var selected = SummaryGrid.SelectedItems.OfType<SummaryRow>().ToHashSet();
        _dragging = _rows.Where(selected.Contains).Select(r => r.Target).ToList();
        if (_dragging.Count == 0) { _dragging = null; return; }
        _dragSortNoticeShown = false;
        try
        {
            DragDrop.DoDragDrop(SummaryGrid, new DataObject(DragFormat, _dragging.Count), DragDropEffects.Move);
        }
        finally
        {
            _dragging = null;
            HideDropMarks();
        }
    }

    private void HideDropMarks()
    {
        DropLine.Visibility = Visibility.Collapsed;
        if (_dropFolderItem is not null) { _dropFolderItem.DropBrush = Brushes.Transparent; _dropFolderItem = null; }
    }

    /// <summary>Where a drop at this point would put the devices: the folder, the position in it, and where to draw the line.</summary>
    private (DeviceFolder? Folder, int Index, double LineY) DropPlace(Point pos)
    {
        var hit = SummaryGrid.InputHitTest(pos) as DependencyObject;
        var container = FindAncestor<DataGridRow>(hit);
        bool below = false;
        if (container?.Item is not SummaryRow)
        {
            // past the last row (or between rows): the nearest shown row decides
            container = null;
            double best = double.MaxValue;
            foreach (var item in SummaryGrid.Items)
            {
                if (SummaryGrid.ItemContainerGenerator.ContainerFromItem(item) is not DataGridRow candidate || !candidate.IsVisible) continue;
                double top = candidate.TranslatePoint(new Point(0, 0), SummaryGrid).Y;
                double distance = pos.Y < top ? top - pos.Y : pos.Y > top + candidate.ActualHeight ? pos.Y - top - candidate.ActualHeight : 0;
                if (distance < best) { best = distance; container = candidate; }
            }
            if (container is null) return (_view ?? AddFolder(), 0, 0);
        }

        var row = (SummaryRow)container.Item;
        double rowTop = container.TranslatePoint(new Point(0, 0), SummaryGrid).Y;
        below = pos.Y > rowTop + container.ActualHeight / 2;
        var folder = Folders.FolderOf(row.Target);
        if (folder is null) return (null, 0, 0);
        int index = Folders.TargetsOf(folder).ToList().IndexOf(row.Target) + (below ? 1 : 0);
        // the line is drawn in the overlay that covers the grid
        double y = rowTop + (below ? container.ActualHeight : 0) - 1;
        return (folder, index, Math.Max(0, y));
    }

    private void SummaryGrid_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (_dragging is null || !e.Data.GetDataPresent(DragFormat)) { HideDropMarks(); return; }
        var pos = e.GetPosition(SummaryGrid);
        AutoScroll(pos);

        if (IsSorted)
        {
            HideDropMarks();
            if (!_dragSortNoticeShown)
            {
                _dragSortNoticeShown = true;
                Notify("The list is sorted by a column, so there is no order to arrange. Click “Sorted by…” above the table first. Dropping on a folder still works.");
            }
            return;
        }

        var (folder, _, y) = DropPlace(pos);
        if (folder is null) { HideDropMarks(); return; }
        e.Effects = DragDropEffects.Move;
        DropLine.Margin = new Thickness(6, y, 6, 0);
        DropLine.Visibility = Visibility.Visible;
    }

    private void SummaryGrid_DragLeave(object sender, DragEventArgs e) => DropLine.Visibility = Visibility.Collapsed;

    private void SummaryGrid_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var moving = _dragging;
        HideDropMarks();
        if (moving is null || IsSorted) return;
        var (folder, index, _) = DropPlace(e.GetPosition(SummaryGrid));
        if (folder is null) return;
        MoveDevicesToFolder(moving, folder, index);
    }

    /// <summary>Scrolls the table while devices are dragged near its top or bottom edge.</summary>
    private void AutoScroll(Point pos)
    {
        var scroller = FindDescendant<ScrollViewer>(SummaryGrid);
        if (scroller is null) return;
        const double edge = 30;
        double header = SummaryGrid.ColumnHeaderHeight;
        if (pos.Y < header + edge) scroller.ScrollToVerticalOffset(scroller.VerticalOffset - 1);
        else if (pos.Y > SummaryGrid.ActualHeight - edge) scroller.ScrollToVerticalOffset(scroller.VerticalOffset + 1);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    private FolderItem? FolderItemAt(DragEventArgs e) =>
        FindAncestor<ListBoxItem>(FolderList.InputHitTest(e.GetPosition(FolderList)) as DependencyObject)?.DataContext as FolderItem;

    private void FolderList_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        DropLine.Visibility = Visibility.Collapsed;
        var item = _dragging is not null && e.Data.GetDataPresent(DragFormat) ? FolderItemAt(e) : null;
        if (item?.Folder is null) item = null; // "All devices" is not a place to put a device
        if (!ReferenceEquals(item, _dropFolderItem))
        {
            if (_dropFolderItem is not null) _dropFolderItem.DropBrush = Brushes.Transparent;
            _dropFolderItem = item;
            if (item is not null) item.DropBrush = Palette.AccentBrush;
        }
        if (item is not null) e.Effects = DragDropEffects.Move;
    }

    private void FolderList_DragLeave(object sender, DragEventArgs e)
    {
        if (_dropFolderItem is not null) { _dropFolderItem.DropBrush = Brushes.Transparent; _dropFolderItem = null; }
    }

    private void FolderList_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var moving = _dragging;
        var item = FolderItemAt(e);
        HideDropMarks();
        if (moving is null || item?.Folder is null) return;
        int outside = moving.Count(t => !ReferenceEquals(Folders.FolderOf(t), item.Folder));
        if (outside == 0) { Notify($"Those devices are already in “{item.Folder.Name}”."); return; }
        MoveDevicesToFolder(moving, item.Folder);
    }
}
