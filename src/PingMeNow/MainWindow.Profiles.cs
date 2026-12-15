using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;
using PingMeNow.Core.Storage;
using PingMeNow.Dialogs;
using Microsoft.Win32;

namespace PingMeNow;

/// <summary>
/// Device profiles: XML files that hold one folder or the whole set of folders. They are how a
/// folder is exported, imported and handed to a colleague, and saved ones load from the Profiles menu.
/// </summary>
public partial class MainWindow
{
    private const string ProfileFilter = "Device profile (*.xml)|*.xml|All files (*.*)|*.*";

    /// <summary>Menu headers treat "_" as a keyboard-shortcut marker; names must show it literally.</summary>
    private static string MenuText(string text) => text.Replace("_", "__");

    private void Profiles_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ProfilesButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var saved = ProfileStore.List();
        int targets = Services.Engine.Targets.Count;

        if (saved.Count == 0)
            menu.Items.Add(new MenuItem { Header = "No saved profiles yet", IsEnabled = false });
        foreach (var (path, name, profile) in saved)
        {
            var item = new MenuItem
            {
                Header = MenuText(name),
                InputGestureText = profile is null ? "unreadable" : profile.Targets.Count == 1 ? "1 device" : $"{profile.Targets.Count} devices",
                IsEnabled = profile is not null,
                ToolTip = profile is null ? "This file could not be read as a profile." : "Add this profile as a folder, or replace everything with it",
            };
            if (profile is not null) item.Click += (_, _) => LoadProfile(profile, fromFile: false);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());

        var save = new MenuItem { Header = "Save all folders as a profile…", IsEnabled = targets > 0 };
        save.Click += (_, _) => SaveProfile(export: false);
        menu.Items.Add(save);
        var import = new MenuItem { Header = "Import a folder or profile (XML)…" };
        import.Click += (_, _) => ImportProfile();
        menu.Items.Add(import);
        var export = new MenuItem { Header = "Export all folders to a file…", IsEnabled = targets > 0 };
        export.Click += (_, _) => SaveProfile(export: true);
        menu.Items.Add(export);

        if (saved.Count > 0)
        {
            menu.Items.Add(new Separator());
            var delete = new MenuItem { Header = "Delete a saved profile" };
            foreach (var (path, name, _) in saved)
            {
                var item = new MenuItem { Header = MenuText(name) };
                item.Click += (_, _) =>
                {
                    if (!MessageDialog.Confirm(this, "Delete profile", $"Delete the saved profile “{name}”? The targets being monitored are not affected.", "Delete")) return;
                    try { ProfileStore.Delete(path); Notify($"Deleted the profile “{name}”."); }
                    catch (Exception ex) { MessageDialog.Show(this, "Could not delete the profile", ex.Message); }
                };
                delete.Items.Add(item);
            }
            menu.Items.Add(delete);
        }
        var folder = new MenuItem { Header = "Open the profiles folder" };
        folder.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(ProfileStore.Folder) { UseShellExecute = true }); }
            catch (Exception) { }
        };
        menu.Items.Add(folder);
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------------ saving and exporting

    private void SaveProfile(bool export)
    {
        var all = Services.Engine.Targets;
        if (all.Count == 0) return;
        var selected = SummaryPage.Visibility == Visibility.Visible
            ? SummaryGrid.SelectedItems.OfType<SummaryRow>().Select(r => r.Target).ToList()
            : new List<Target>();

        var dialog = new SaveProfileWindow(this, export, Services.Workspace.ProfileName, all.Count, selected.Count);
        if (dialog.ShowDialog() != true) return;
        var profile = Profile.FromFolders(dialog.ProfileName, Folders, dialog.SelectedOnly ? selected : null);

        try
        {
            if (export)
            {
                var file = new SaveFileDialog { Filter = ProfileFilter, FileName = ProfileStore.FileNameFor(profile.Name), DefaultExt = Profile.FileExtension };
                if (file.ShowDialog(this) != true) return;
                profile.Save(file.FileName);
                Notify($"Exported {Devices(profile.Targets.Count)} to {file.FileName}");
            }
            else
            {
                ProfileStore.Save(profile);
                Notify($"Saved the profile “{profile.Name}” with {Devices(profile.Targets.Count)}. Load it any time from the Profiles menu.");
            }
            if (!dialog.SelectedOnly)
            {
                Services.Workspace.ProfileName = profile.Name;
                MarkDirty();
            }
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "Could not save the profile", ex.Message);
        }
    }

    // ------------------------------------------------------------------ loading and importing

    private void ImportProfile_Click(object sender, RoutedEventArgs e) => ImportProfile();

    private void ImportProfile()
    {
        var file = new OpenFileDialog { Filter = ProfileFilter, Title = "Import a folder" };
        if (file.ShowDialog(this) != true) return;
        Profile profile;
        try
        {
            profile = Profile.Load(file.FileName);
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "This file cannot be imported", ex.Message);
            return;
        }
        // A file that already lives in the profiles folder does not need to be "kept" again.
        bool inStore = string.Equals(Path.GetDirectoryName(Path.GetFullPath(file.FileName)), Path.GetFullPath(ProfileStore.Folder), StringComparison.OrdinalIgnoreCase);
        LoadProfile(profile, fromFile: !inStore);
    }

    /// <summary>Loads a profile named on the command line: a file, or the name of a saved profile.</summary>
    internal void LoadProfileArgument(string argument)
    {
        try
        {
            string path = File.Exists(argument) ? argument : ProfileStore.PathFor(argument);
            if (!File.Exists(path)) throw new FileNotFoundException($"There is no profile file or saved profile called “{argument}”.");
            var profile = Profile.Load(path);
            // Already in the folders (the usual case for a shortcut that starts the app with a profile):
            // open it and leave it alone, so that names changed in the app are not replaced by the file's.
            if (ShowIfAlreadyLoaded(profile)) return;
            if (Services.Quiet) ApplyProfile(profile, replace: true);
            else LoadProfile(profile, fromFile: false);
        }
        catch (Exception ex)
        {
            if (Services.Quiet) File.AppendAllText(Path.Combine(Core.AppInfo.DataDirectory, "error.log"), "profile argument: " + ex.Message + "\n");
            else MessageDialog.Show(this, "The profile could not be loaded", ex.Message);
        }
    }

    /// <summary>Asks how to apply a profile (when there is something to ask) and applies it.</summary>
    private void LoadProfile(Profile profile, bool fromFile)
    {
        int current = Services.Engine.Targets.Count;
        int already = profile.Targets.Count(t => Services.Engine.Find(t.Host) is not null);
        // With nothing being monitored, one of the user's own saved profiles simply comes back as it
        // was saved. Anything else arrives as a folder that waits, unless the user chooses to replace.
        bool nothingYet = current == 0 && Folders.FolderCount == 0;
        bool replace = nothingYet && !fromFile, keep = false;

        // One of the user's own profiles whose devices are all in the folders already (a click in the
        // Profiles menu, or a start with --profile): there is nothing to add, and overwriting the folder
        // with the file would undo renames made since. So the folder is simply opened.
        if (!fromFile && ShowIfAlreadyLoaded(profile)) return;

        if (!nothingYet || fromFile || profile.Skipped.Count > 0)
        {
            var dialog = new LoadProfileWindow(this, profile, current, already, offerKeep: fromFile, offerReplace: !nothingYet, replaceByDefault: replace);
            if (dialog.ShowDialog() != true) return;
            replace = dialog.Replace;
            keep = dialog.Keep;
        }

        if (keep)
        {
            try
            {
                // never overwrite one of the user's own profiles that happens to have the same name
                string original = profile.Name, name = original;
                for (int i = 2; ProfileStore.Exists(name) && i < 100; i++) name = $"{original} ({i})";
                profile.Name = name;
                ProfileStore.Save(profile);
                profile.Name = original;
            }
            catch (Exception ex)
            {
                MessageDialog.Show(this, "The profile was loaded but could not be added to the Profiles menu", ex.Message);
            }
        }
        ApplyProfile(profile, replace);
    }

    /// <summary>
    /// When every device of a profile is already monitored, opens the folder they are in and leaves
    /// everything as it is: names and settings changed in the app are kept, not replaced by the file's.
    /// The folder is tied to the file if it has none, so Save can write the changes back. Returns false
    /// when the profile holds something that is not monitored yet.
    /// </summary>
    internal bool ShowIfAlreadyLoaded(Profile profile)
    {
        if (profile.Targets.Count == 0 || profile.Skipped.Count > 0) return false;
        var present = profile.Targets.Select(t => Services.Engine.Find(t.Host)).ToList();
        if (present.Any(t => t is null)) return false;

        var folder = Folders.FolderOf(present[0]!);
        if (folder is null) return false;
        bool oneFolder = present.All(t => ReferenceEquals(Folders.FolderOf(t!), folder));
        // The folder takes the file as its own only when both hold the same devices; names, order and
        // settings may differ (those are the changes Save is for). A folder with other devices as well
        // is not tied: saving it would put those into this profile too.
        bool sameDevices = oneFolder && profile.FolderNames().Count == 0 &&
                           Folders.TargetsOf(folder).Select(t => t.Host).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(profile.Targets.Select(t => t.Host));
        if (sameDevices && folder.File.Length == 0 && profile.SourcePath.Length > 0)
        {
            // remembered as "what the file holds", so differences made in the app show as unsaved changes
            Folders.RestoreFile(folder, profile.SourcePath, profile.Signature());
            MarkDirty();
        }
        OpenView(oneFolder ? folder : null);
        bool changed = sameDevices && Folders.HasUnsavedChanges(folder);
        Notify($"“{profile.Name}” is already in your folders{(oneFolder ? $": opened “{folder.Name}”" : "")}. Nothing was changed; your own names and settings are kept." +
               (changed ? "  Press Save to write them to the file." : ""));
        return true;
    }

    /// <summary>
    /// Brings a profile's devices in.
    /// <para>Without <paramref name="replace"/> they arrive as new folders: the folders named in the file, or one
    /// folder named after the profile. An imported folder always waits until it is started, and it never
    /// mixes with a folder you already use: if the name is taken it becomes "name (2)". Devices that are
    /// already monitored stay where they are.</para>
    /// <para>With <paramref name="replace"/> the folders become exactly what the profile describes, running or
    /// paused as it was saved. Devices that are not in it are removed; devices that are in it keep their
    /// history and take over the profile's settings.</para>
    /// </summary>
    internal (int Added, int Removed, int Updated) ApplyProfile(Profile profile, bool replace)
    {
        var engine = Services.Engine;
        var wanted = new HashSet<string>(profile.Targets.Select(t => t.Host), StringComparer.OrdinalIgnoreCase);
        int added = 0, removed = 0, updated = 0, elsewhere = 0;
        var neverPing = Core.Net.ExclusionList.Current;
        var refused = new List<string>(); // on the never-ping list: not added, whatever the file says
        string fallback = FolderSet.CleanName(profile.Name) is { Length: > 0 } n ? n : FolderSet.DefaultName;
        string FolderNameOf(TargetConfig c) => FolderSet.CleanName(c.FolderName) is { Length: > 0 } f ? f : fallback;

        var used = new List<DeviceFolder>();                    // the profile's folders, in its order
        var waits = new Dictionary<DeviceFolder, bool>();       // whether devices joining a folder wait
        DeviceFolder FolderFor(string name, bool startsPaused)
        {
            var folder = Folders.FindByName(name);
            if (folder is null)
            {
                folder = Folders.Create(name, startsPaused);
                waits[folder] = startsPaused;
            }
            else if (!waits.ContainsKey(folder)) waits[folder] = Folders.IsPaused(folder);
            if (!used.Contains(folder)) used.Add(folder);
            return folder;
        }

        if (replace)
        {
            foreach (var t in engine.Targets)
            {
                if (wanted.Contains(t.Host)) continue;
                Folders.Remove(t);
                engine.Remove(t);
                removed++;
            }
            // the folders the profile declares come first, so empty ones and their order are restored
            foreach (string name in profile.FolderNames())
            {
                var members = profile.Targets.Where(t => string.Equals(FolderNameOf(t), name, StringComparison.CurrentCultureIgnoreCase)).ToList();
                var folder = FolderFor(name, startsPaused: members.Count > 0 && members.All(t => t.Paused));
                Folders.SetStartsPaused(folder, members.Count > 0 && members.All(t => t.Paused));
            }
            foreach (var config in profile.Targets)
            {
                var existing = engine.Find(config.Host);
                if (existing is null && neverPing.ContainsHost(config.Host)) { refused.Add(config.Host); continue; }
                var folder = FolderFor(FolderNameOf(config), config.Paused);
                if (existing is null)
                {
                    var target = new Target(config.Host) { Label = config.Label, IntervalMs = config.IntervalMs, FinalHopOnly = config.FinalHopOnly, Paused = config.Paused };
                    Folders.Add(folder, target);
                    engine.Add(target);
                    added++;
                }
                else
                {
                    existing.Label = config.Label;
                    existing.IntervalMs = config.IntervalMs;
                    existing.Paused = config.Paused;
                    TraceEngine.SetFinalHopOnly(existing, config.FinalHopOnly);
                    Folders.Add(folder, existing); // to the end: the profile's order
                    updated++;
                }
            }
            foreach (var folder in Folders.Folders)
                if (!used.Contains(folder)) Folders.Delete(folder); // empty by now
            for (int i = 0; i < used.Count; i++) Folders.MoveFolder(used[i], i);
            Services.Workspace.ProfileName = profile.Name;
        }
        else
        {
            // Each folder of the file becomes a folder of its own, made when its first new device
            // arrives. Only an empty folder of the same name is reused; one that holds devices is left
            // alone, so an import can never start pinging by landing in a folder that is running.
            var arriving = new Dictionary<string, DeviceFolder>(StringComparer.CurrentCultureIgnoreCase);
            foreach (var config in profile.Targets)
            {
                if (engine.Find(config.Host) is not null) { elsewhere++; continue; }
                if (neverPing.ContainsHost(config.Host)) { refused.Add(config.Host); continue; }
                string name = FolderNameOf(config);
                if (!arriving.TryGetValue(name, out var folder))
                {
                    folder = Folders.FindByName(name) is { } same && Folders.Count(same) == 0 ? same : Folders.Create(name, startsPaused: true);
                    Folders.SetStartsPaused(folder, true);
                    arriving[name] = folder;
                    used.Add(folder);
                }
                var target = new Target(config.Host) { Label = config.Label, IntervalMs = config.IntervalMs, FinalHopOnly = config.FinalHopOnly, Paused = true };
                Folders.Add(folder, target);
                engine.Add(target);
                added++;
            }
        }

        // A file that holds one folder becomes that folder's file, so that Save writes later changes back
        // to it. Only when the folder is exactly what the file holds: if something was left out (a host
        // that is monitored elsewhere or on the never-ping list) or the folder got another name, a Save
        // would rewrite the file without what is missing. Such a folder has no file; its first Save asks.
        if (profile.SourcePath.Length > 0 && used.Count == 1 && profile.FolderNames().Count == 0 &&
            Folders.Signature(used[0]) == profile.Signature())
            Folders.SetFile(used[0], profile.SourcePath);

        _pausedByPauseAll.Clear();
        MarkDirty();
        // show what arrived: the profile's first folder, or everything when it replaced several
        if (used.Count > 0 && (!replace || used.Count == 1)) OpenView(used[0]);
        else if (replace) OpenView(null);
        else SyncRows();
        UpdateStatusBar();

        string what = used.Count == 1 ? $"the folder “{used[0].Name}”" : used.Count == 0 ? "a folder" : $"{used.Count} folders";
        var parts = new List<string>();
        if (added > 0) parts.Add($"{Devices(added)} added");
        if (removed > 0) parts.Add($"{removed} removed");
        if (updated > 0) parts.Add($"{updated} kept");
        if (elsewhere > 0) parts.Add($"{elsewhere} already monitored and left where {(elsewhere == 1 ? "it is" : "they are")}");
        if (refused.Count > 0) parts.Add($"{refused.Count} left out because {(refused.Count == 1 ? "it is" : "they are")} on the never-ping list");
        if (parts.Count == 0) parts.Add("nothing changed");
        bool waiting = !replace && added > 0 && used.Any(f => Folders.IsPaused(f));
        Notify($"Loaded “{profile.Name}” as {what}: {string.Join(", ", parts)}." + (waiting ? "  Press Start pinging when you are ready." : ""));
        return (added, removed, updated);
    }
}
