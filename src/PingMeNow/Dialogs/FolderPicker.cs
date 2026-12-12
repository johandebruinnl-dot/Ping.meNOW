using System.Windows;
using System.Windows.Controls;
using PingMeNow.Core.Model;

namespace PingMeNow.Dialogs;

/// <summary>
/// The "Add to folder" choice in the dialogs that add devices: the existing folders, or a new one
/// (which is only made once devices are really added).
/// </summary>
public static class FolderPicker
{
    private static readonly object NewFolder = new();

    public static void Fill(ComboBox box, TextBlock? note, DeviceFolder? preferred, Window owner)
    {
        var set = Services.Folders;
        foreach (var folder in set.Folders) box.Items.Add(new ComboBoxItem { Content = folder.Name, Tag = folder });
        // nothing yet: the first folder is made along with the first devices
        if (box.Items.Count == 0) box.Items.Add(new ComboBoxItem { Content = FolderSet.DefaultName, Tag = FolderSet.DefaultName });
        box.Items.Add(new ComboBoxItem { Content = "New folder…", Tag = NewFolder });

        object? previous = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, preferred) && preferred is not null) ?? box.Items[0];
        box.SelectedItem = previous;
        UpdateNote(box, note);

        bool asking = false;
        box.SelectionChanged += (_, _) =>
        {
            if (asking || box.SelectedItem is not ComboBoxItem item) return;
            if (!ReferenceEquals(item.Tag, NewFolder))
            {
                previous = item;
                UpdateNote(box, note);
                return;
            }
            asking = true;
            try
            {
                string name = FolderSet.CleanName(TextPrompt.Ask(owner, "New folder", "Name of the folder, for example Switches, Servers or Firewalls:", ""));
                ComboBoxItem? chosen = null;
                if (name.Length > 0)
                {
                    // an existing folder of that name, or a new line for the folder that is about to be made
                    chosen = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i =>
                        string.Equals(i.Tag is DeviceFolder f ? f.Name : i.Tag as string, name, StringComparison.CurrentCultureIgnoreCase));
                    if (chosen is null)
                    {
                        chosen = new ComboBoxItem { Content = name + "  (new)", Tag = name };
                        box.Items.Insert(box.Items.Count - 1, chosen);
                    }
                }
                box.SelectedItem = chosen ?? previous;
                previous = box.SelectedItem;
            }
            finally
            {
                asking = false;
            }
            UpdateNote(box, note);
        };
    }

    private static void UpdateNote(ComboBox box, TextBlock? note)
    {
        if (note is null) return;
        var tag = (box.SelectedItem as ComboBoxItem)?.Tag;
        bool waits = tag switch
        {
            DeviceFolder folder => Services.Folders.IsPaused(folder),
            string name => WaitsWhenNew(name),
            _ => false,
        };
        note.Text = waits
            ? "This folder is paused: the devices are added, and pinged once you press Start pinging."
            : "The devices are pinged as soon as they are added.";
    }

    /// <summary>A folder the user names waits for Start (unless switched off in Settings); the very first one does not.</summary>
    private static bool WaitsWhenNew(string name) =>
        Services.Settings.NewFoldersStartPaused && !(Services.Folders.FolderCount == 0 && name == FolderSet.DefaultName);

    /// <summary>The chosen folder, made now if it is a new one.</summary>
    public static DeviceFolder Resolve(ComboBox box)
    {
        var set = Services.Folders;
        switch ((box.SelectedItem as ComboBoxItem)?.Tag)
        {
            case DeviceFolder folder when set.Contains(folder):
                return folder;
            case string name:
                return set.FindByName(name) ?? set.Create(name, WaitsWhenNew(name));
            default:
                return set.Folders.FirstOrDefault() ?? set.Create(FolderSet.DefaultName, startsPaused: false);
        }
    }
}
