using System.Windows;
using System.Windows.Controls;
using PingMeNow.Core.Storage;
using PingMeNow.Theme;

namespace PingMeNow.Dialogs;

/// <summary>Asks for a profile name and which targets go into it (used for both saving and exporting).</summary>
public sealed class SaveProfileWindow : DialogWindow
{
    private readonly TextBox _name;
    private readonly RadioButton _all, _selected;

    /// <param name="export">True when the profile goes to a file of the user's choosing rather than the Profiles menu.</param>
    public SaveProfileWindow(Window? owner, bool export, string defaultName, int totalTargets, int selectedTargets)
        : base(owner, export ? "Export profile" : "Save profile")
    {
        var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 18), Width = 420 };
        panel.Children.Add(new TextBlock
        {
            Text = export
                ? "Writes the folders, their devices and settings to an XML file you can give to a colleague. They open it with Import a folder."
                : "Saves the folders, their devices and settings under a name. Saved profiles appear in the Profiles menu.",
            TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextDimBrush, LineHeight = 19, Margin = new Thickness(0, 0, 0, 14),
        });

        panel.Children.Add(new TextBlock { Text = "Profile name", Margin = new Thickness(0, 0, 0, 5) });
        _name = new TextBox { Text = defaultName, MaxLength = 80 };
        panel.Children.Add(_name);

        panel.Children.Add(new TextBlock { Text = "Devices", Margin = new Thickness(0, 16, 0, 4) });
        _all = new RadioButton { GroupName = "scope", Content = totalTargets == 1 ? "The 1 device, with its folder" : $"All {totalTargets} devices, in their folders", IsChecked = true };
        _selected = new RadioButton
        {
            GroupName = "scope",
            Content = selectedTargets == 0 ? "Only the selected devices (select rows in the table first)"
                : selectedTargets == 1 ? "Only the selected device" : $"Only the {selectedTargets} selected devices",
            IsEnabled = selectedTargets > 0 && selectedTargets < totalTargets,
        };
        if (selectedTargets > 1 && selectedTargets < totalTargets) _selected.IsChecked = true; // a deliberate multi-selection is most likely what is meant
        panel.Children.Add(_all);
        panel.Children.Add(_selected);

        panel.Children.Add(new TextBlock
        {
            Text = "A profile holds each device's address, name, interval and whether its route is traced. Measurements are not included.",
            TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextDimBrush, FontSize = 12, Margin = new Thickness(0, 12, 0, 0),
        });

        var ok = Primary(export ? "Choose file…" : "Save");
        ok.Click += (_, _) =>
        {
            if (ProfileName.Length == 0) { _name.Focus(); return; }
            if (!export && ProfileStore.Exists(ProfileName) &&
                !MessageDialog.Confirm(this, "Replace profile", $"A profile named “{ProfileName}” already exists. Replace it?", "Replace")) return;
            DialogResult = true;
        };
        panel.Children.Add(ButtonRow(Secondary("Cancel"), ok));
        Content = panel;
        Loaded += (_, _) => { _name.Focus(); _name.SelectAll(); };
    }

    public string ProfileName => _name.Text.Trim();
    public bool SelectedOnly => _selected.IsChecked == true;
}

/// <summary>Shows what a profile contains and asks how to bring it in: as a folder, or instead of everything.</summary>
public sealed class LoadProfileWindow : DialogWindow
{
    private readonly RadioButton? _replace;
    private readonly CheckBox? _keep;
    private readonly bool _replaceByDefault;

    /// <param name="currentTargets">How many devices are being monitored now.</param>
    /// <param name="alreadyMonitored">How many of the profile's devices are among them.</param>
    /// <param name="offerKeep">True for a file from elsewhere: offer to add it to the Profiles menu.</param>
    /// <param name="offerReplace">False when there is nothing to replace, so there is nothing to choose.</param>
    /// <param name="replaceByDefault">What happens when no choice is offered.</param>
    public LoadProfileWindow(Window? owner, Profile profile, int currentTargets, int alreadyMonitored, bool offerKeep, bool offerReplace = true, bool replaceByDefault = false)
        : base(owner, "Import a folder")
    {
        _replaceByDefault = replaceByDefault;
        int count = profile.Targets.Count;
        var folders = profile.FolderNames();
        var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 18), Width = 460 };
        panel.Children.Add(new TextBlock { Text = profile.Name, FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });

        int tracing = profile.Targets.Count(t => !t.FinalHopOnly);
        var facts = new List<string> { count == 1 ? "1 device" : $"{count} devices" };
        if (folders.Count > 1) facts.Add($"{folders.Count} folders");
        facts.Add(tracing == 0 ? "ping only" : tracing == count ? "route traced" : $"{tracing} with route tracing");
        if (alreadyMonitored > 0) facts.Add($"{alreadyMonitored} already monitored");
        panel.Children.Add(new TextBlock { Text = string.Join("   ·   ", facts), Foreground = Palette.TextDimBrush, Margin = new Thickness(0, 4, 0, 0) });
        int neverPing = profile.Targets.Count(t => Services.Engine.Find(t.Host) is null && Core.Net.ExclusionList.Current.ContainsHost(t.Host));
        if (neverPing > 0)
            panel.Children.Add(new TextBlock
            {
                Text = $"{neverPing} of its devices {(neverPing == 1 ? "is" : "are")} on your never-ping list and will be left out.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
            });
        if (profile.Description.Length > 0)
            panel.Children.Add(new TextBlock { Text = profile.Description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });

        // a short preview so it is clear what is about to be added
        string preview = string.Join(", ", profile.Targets.Take(6).Select(t => string.IsNullOrWhiteSpace(t.Label) ? t.Host : t.Label)) + (count > 6 ? $" and {count - 6} more" : "");
        panel.Children.Add(new TextBlock { Text = preview, TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextDimBrush, FontSize = 12, Margin = new Thickness(0, 8, 0, 0) });

        if (profile.Skipped.Count > 0)
            panel.Children.Add(new TextBlock
            {
                Text = "Left out: " + string.Join("; ", profile.Skipped.Take(4)) + (profile.Skipped.Count > 4 ? $" and {profile.Skipped.Count - 4} more" : ""),
                TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextDimBrush, FontSize = 12, Margin = new Thickness(0, 8, 0, 0),
            });

        string single = Core.Model.FolderSet.CleanName(folders.Count == 1 ? folders[0] : profile.Name);
        // a name that is in use gets a number, so the import stays apart from the folder you have
        if (Services.Folders.FindByName(single) is { } taken && Services.Folders.Count(taken) > 0) single = Services.Folders.UniqueName(single);
        string asFolder = folders.Count > 1 ? $"its {folders.Count} folders" : $"the folder “{single}”";
        string waits = "Nothing is pinged until you press Start on " + (folders.Count > 1 ? "a folder." : "it.");
        string stay = alreadyMonitored == 0 ? "" : alreadyMonitored == 1 ? " One of its devices is already monitored and stays where it is." : $" {alreadyMonitored} of its devices are already monitored and stay where they are.";
        if (offerReplace)
        {
            panel.Children.Add(new RadioButton
            {
                GroupName = "how", IsChecked = !replaceByDefault, Margin = new Thickness(0, 16, 0, 0),
                Content = folders.Count > 1 ? "Add its folders to mine" : "Add it as a folder",
            });
            panel.Children.Add(new TextBlock
            {
                Text = $"Adds {asFolder} next to the ones you have. {waits}{stay}",
                TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextDimBrush, FontSize = 12, Margin = new Thickness(24, 0, 0, 6),
            });

            int dropped = currentTargets - alreadyMonitored;
            _replace = new RadioButton { GroupName = "how", IsChecked = replaceByDefault, Content = "Replace everything with it" };
            panel.Children.Add(_replace);
            panel.Children.Add(new TextBlock
            {
                Text = (dropped == 0
                           ? "Your folders are rebuilt the way this profile has them."
                           : $"Removes your other folders and the {dropped} device{(dropped == 1 ? "" : "s")} that {(dropped == 1 ? "is" : "are")} not in it; what was recorded for {(dropped == 1 ? "it" : "them")} is discarded.")
                       + " Its devices are pinged right away, except those saved as paused.",
                TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextDimBrush, FontSize = 12, Margin = new Thickness(24, 0, 0, 4),
            });
        }
        else if (!replaceByDefault)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"Adds {asFolder}. {waits}",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0), LineHeight = 19,
            });
        }

        if (offerKeep)
        {
            _keep = new CheckBox { Content = "Also keep this file in my Profiles menu", IsChecked = false, Margin = new Thickness(0, 14, 0, 0) };
            panel.Children.Add(_keep);
        }

        var ok = Primary(offerReplace ? "Import" : "Add folder");
        ok.Click += (_, _) => DialogResult = true;
        panel.Children.Add(ButtonRow(Secondary("Cancel"), ok));
        Content = panel;
    }

    /// <summary>True to make the folders exactly what the profile describes; false to add it as a folder.</summary>
    public bool Replace => _replace?.IsChecked ?? _replaceByDefault;
    public bool Keep => _keep?.IsChecked == true;
}
