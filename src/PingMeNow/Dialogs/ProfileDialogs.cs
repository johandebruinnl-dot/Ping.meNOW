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
                ? "Writes the devices and their settings to an XML file you can give to a colleague. They open it with Profiles → Import a profile file."
                : "Saves the devices and their settings under a name. Saved profiles appear in the Profiles menu and load with one click.",
            TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextDimBrush, LineHeight = 19, Margin = new Thickness(0, 0, 0, 14),
        });

        panel.Children.Add(new TextBlock { Text = "Profile name", Margin = new Thickness(0, 0, 0, 5) });
        _name = new TextBox { Text = defaultName, MaxLength = 80 };
        panel.Children.Add(_name);

        panel.Children.Add(new TextBlock { Text = "Devices", Margin = new Thickness(0, 16, 0, 4) });
        _all = new RadioButton { GroupName = "scope", Content = totalTargets == 1 ? "The 1 target being monitored" : $"All {totalTargets} targets", IsChecked = true };
        _selected = new RadioButton
        {
            GroupName = "scope",
            Content = selectedTargets == 0 ? "Only the selected targets (select rows in the table first)"
                : selectedTargets == 1 ? "Only the selected target" : $"Only the {selectedTargets} selected targets",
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

/// <summary>Shows what a profile contains and asks how to apply it.</summary>
public sealed class LoadProfileWindow : DialogWindow
{
    private readonly RadioButton? _replace;
    private readonly CheckBox? _keep;

    /// <param name="currentTargets">How many targets are being monitored now.</param>
    /// <param name="alreadyMonitored">How many of the profile's devices are among them.</param>
    /// <param name="offerKeep">True for a file from elsewhere: offer to add it to the Profiles menu.</param>
    public LoadProfileWindow(Window? owner, Profile profile, int currentTargets, int alreadyMonitored, bool offerKeep)
        : base(owner, "Load profile")
    {
        int count = profile.Targets.Count;
        var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 18), Width = 440 };
        panel.Children.Add(new TextBlock { Text = profile.Name, FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });

        int tracing = profile.Targets.Count(t => !t.FinalHopOnly);
        var facts = new List<string> { count == 1 ? "1 device" : $"{count} devices" };
        facts.Add(tracing == 0 ? "ping only" : tracing == count ? "route traced" : $"{tracing} with route tracing");
        if (alreadyMonitored > 0) facts.Add($"{alreadyMonitored} already monitored");
        panel.Children.Add(new TextBlock { Text = string.Join("   ·   ", facts), Foreground = Palette.TextDimBrush, Margin = new Thickness(0, 4, 0, 0) });
        if (profile.Description.Length > 0)
            panel.Children.Add(new TextBlock { Text = profile.Description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });

        // a short preview so it is clear what is about to be monitored
        string preview = string.Join(", ", profile.Targets.Take(6).Select(t => string.IsNullOrWhiteSpace(t.Label) ? t.Host : t.Label)) + (count > 6 ? $" and {count - 6} more" : "");
        panel.Children.Add(new TextBlock { Text = preview, TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextDimBrush, FontSize = 12, Margin = new Thickness(0, 8, 0, 0) });

        if (profile.Skipped.Count > 0)
            panel.Children.Add(new TextBlock
            {
                Text = "Left out: " + string.Join("; ", profile.Skipped.Take(4)) + (profile.Skipped.Count > 4 ? $" and {profile.Skipped.Count - 4} more" : ""),
                TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextDimBrush, FontSize = 12, Margin = new Thickness(0, 8, 0, 0),
            });

        if (currentTargets > 0)
        {
            int dropped = currentTargets - alreadyMonitored;
            _replace = new RadioButton
            {
                GroupName = "how", IsChecked = true, Margin = new Thickness(0, 16, 0, 0),
                Content = "Switch to this profile",
            };
            panel.Children.Add(_replace);
            panel.Children.Add(new TextBlock
            {
                Text = dropped == 0
                    ? "The current targets are all part of it; their settings are updated."
                    : $"Stops monitoring the {dropped} current target{(dropped == 1 ? "" : "s")} that {(dropped == 1 ? "is" : "are")} not in it (their history is discarded).",
                TextWrapping = TextWrapping.Wrap, Foreground = Palette.TextDimBrush, FontSize = 12, Margin = new Thickness(24, 0, 0, 4),
            });
            panel.Children.Add(new RadioButton { GroupName = "how", Content = "Add its devices to what is being monitored now" });
        }

        if (offerKeep)
        {
            _keep = new CheckBox { Content = "Keep this profile in my Profiles menu", IsChecked = true, Margin = new Thickness(0, 14, 0, 0) };
            panel.Children.Add(_keep);
        }

        var ok = Primary("Load");
        ok.Click += (_, _) => DialogResult = true;
        panel.Children.Add(ButtonRow(Secondary("Cancel"), ok));
        Content = panel;
    }

    /// <summary>True to switch to the profile, false to add its devices to the current list.</summary>
    public bool Replace => _replace?.IsChecked != false;
    public bool Keep => _keep?.IsChecked == true;
}
