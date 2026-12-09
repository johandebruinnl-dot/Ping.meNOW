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
/// Device profiles: named sets of targets that can be saved, loaded with one click, and exchanged
/// with colleagues as XML files.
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
                ToolTip = profile is null ? "This file could not be read as a profile." : "Load this profile",
            };
            if (profile is not null) item.Click += (_, _) => LoadProfile(profile, fromFile: false);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());

        var save = new MenuItem { Header = "Save the current targets as a profile…", IsEnabled = targets > 0 };
        save.Click += (_, _) => SaveProfile(export: false);
        menu.Items.Add(save);
        var import = new MenuItem { Header = "Import a profile file…" };
        import.Click += (_, _) => ImportProfile();
        menu.Items.Add(import);
        var export = new MenuItem { Header = "Export the current targets to a file…", IsEnabled = targets > 0 };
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
        var profile = Profile.FromTargets(dialog.ProfileName, dialog.SelectedOnly ? selected : all);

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

    private static string Devices(int n) => n == 1 ? "1 device" : $"{n} devices";

    // ------------------------------------------------------------------ loading and importing

    private void ImportProfile_Click(object sender, RoutedEventArgs e) => ImportProfile();

    private void ImportProfile()
    {
        var file = new OpenFileDialog { Filter = ProfileFilter, Title = "Import a profile" };
        if (file.ShowDialog(this) != true) return;
        Profile profile;
        try
        {
            profile = Profile.Load(file.FileName);
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "This file cannot be used as a profile", ex.Message);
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
        bool replace = true, keep = false;

        // Ask only when there is something to decide: devices would be dropped, the file comes from
        // elsewhere, or parts of it were left out. Otherwise loading is a single click.
        if (current - already > 0 || fromFile || profile.Skipped.Count > 0)
        {
            var dialog = new LoadProfileWindow(this, profile, current, already, offerKeep: fromFile);
            if (dialog.ShowDialog() != true) return;
            replace = dialog.Replace;
            keep = dialog.Keep;
        }

        if (keep)
        {
            try
            {
                // never overwrite one of the user's own profiles that happens to have the same name
                string name = profile.Name;
                for (int i = 2; ProfileStore.Exists(name) && i < 100; i++) name = $"{profile.Name} ({i})";
                profile.Name = name;
                ProfileStore.Save(profile);
            }
            catch (Exception ex)
            {
                MessageDialog.Show(this, "The profile was loaded but could not be added to the Profiles menu", ex.Message);
            }
        }
        ApplyProfile(profile, replace);
    }

    /// <summary>
    /// Starts monitoring a profile's devices. With <paramref name="replace"/>, targets that are not in the
    /// profile are removed; targets that are in it keep their history and take over the profile's settings.
    /// </summary>
    internal (int Added, int Removed, int Updated) ApplyProfile(Profile profile, bool replace)
    {
        var engine = Services.Engine;
        var wanted = new HashSet<string>(profile.Targets.Select(t => t.Host), StringComparer.OrdinalIgnoreCase);
        int added = 0, removed = 0, updated = 0;

        if (replace)
        {
            foreach (var t in engine.Targets)
            {
                if (wanted.Contains(t.Host)) continue;
                engine.Remove(t);
                removed++;
            }
        }
        foreach (var config in profile.Targets)
        {
            var existing = engine.Find(config.Host);
            if (existing is null)
            {
                engine.Add(new Target(config.Host) { Label = config.Label, IntervalMs = config.IntervalMs, FinalHopOnly = config.FinalHopOnly, Paused = config.Paused });
                added++;
            }
            else if (replace)
            {
                existing.Label = config.Label;
                existing.IntervalMs = config.IntervalMs;
                existing.Paused = config.Paused;
                TraceEngine.SetFinalHopOnly(existing, config.FinalHopOnly);
                updated++;
            }
        }

        if (replace) Services.Workspace.ProfileName = profile.Name;
        MarkDirty();
        UpdateRows();
        UpdateStatusBar();

        var parts = new List<string>();
        if (added > 0) parts.Add($"{Devices(added)} added");
        if (removed > 0) parts.Add($"{removed} removed");
        if (updated > 0) parts.Add($"{updated} kept");
        if (parts.Count == 0) parts.Add("everything in it was already being monitored");
        Notify($"Loaded the profile “{profile.Name}”: {string.Join(", ", parts)}.");
        return (added, removed, updated);
    }
}
