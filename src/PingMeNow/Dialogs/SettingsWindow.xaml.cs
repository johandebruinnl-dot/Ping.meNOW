using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using PingMeNow.Core;
using PingMeNow.Core.Net;
using PingMeNow.Theme;

namespace PingMeNow.Dialogs;

public partial class SettingsWindow : Window
{
    private static readonly int[] HistoryChoices = { 1, 6, 12, 24, 48, 24 * 7, 24 * 30 };

    public SettingsWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Palette.ApplyTitleBar(this);
        var s = Services.Settings;
        var e = s.Engine;

        TimeoutBox.Text = e.TimeoutMs.ToString();
        PacketSizeBox.Text = e.PacketSize.ToString();
        MaxHopsBox.Text = e.MaxHops.ToString();
        SendDelayBox.Text = e.SendDelayMs.ToString();
        ShareBox.IsChecked = e.ShareCommonHops;
        DnsBox.IsChecked = e.ReverseDns;
        Ipv6Box.IsChecked = e.PreferIPv6;
        DfBox.IsChecked = e.DontFragment;
        BulkBox.IsChecked = s.BulkFinalHopOnly;
        FolderWaitBox.IsChecked = s.NewFoldersStartPaused;
        NeverPingBox.Text = string.Join(Environment.NewLine, s.NeverPing);
        UpdateNeverPing();

        SourceBox.Items.Add(new ComboBoxItem { Content = "Automatic (let Windows choose)", Tag = "" });
        var localAddresses = Services.DemoMode
            ? new List<(string Name, System.Net.IPAddress Address)> { ("Demo network", System.Net.IPAddress.Parse("10.10.0.20")) }
            : NetworkDiscovery.LocalAddresses();
        foreach (var (name, address) in localAddresses)
            SourceBox.Items.Add(new ComboBoxItem { Content = $"{address}  ({name})", Tag = address.ToString() });
        SourceBox.SelectedItem = SourceBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == e.SourceAddress.Trim()) ?? SourceBox.Items[0];

        ThemeBox.SelectedIndex = string.Equals(s.Display.Theme, "Light", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        WarnBox.Text = s.Display.WarnMs.ToString("0.##", CultureInfo.CurrentCulture);
        BadBox.Text = s.Display.BadMs.ToString("0.##", CultureInfo.CurrentCulture);

        foreach (int hours in HistoryChoices)
            HistoryBox.Items.Add(new ComboBoxItem { Content = hours < 48 ? $"{hours} hour{(hours == 1 ? "" : "s")}" : $"{hours / 24} days", Tag = hours });
        HistoryBox.SelectedItem = HistoryBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag >= e.HistoryHours) ?? HistoryBox.Items[3];
        long bytes = Services.Engine.Targets.Sum(t => t.ApproximateBytes());
        MemoryText.Text = $"in memory now: {Fmt.Bytes(bytes)}";
        KeepBox.IsChecked = s.KeepHistoryBetweenRuns;
        TrayBox.IsChecked = s.CloseToTray;

        AboutText.Text = $"{AppInfo.ProductName} {AppInfo.Version}  –  {AppInfo.Tagline}.\n" +
                         $"{char.ToUpper(AppInfo.Byline[0])}{AppInfo.Byline[1..]}  ·  {AppInfo.Website}\n\n" +
                         "Latency is measured with ICMP echo through the Windows ICMP service, so no administrator rights are needed; it reports whole milliseconds. " +
                         "MOS figures are estimates from latency, jitter and loss.";
    }

    /// <summary>What to tell the user after saving, when the never-ping list changed; otherwise null.</summary>
    public string? NeverPingNotice { get; private set; }

    /// <summary>The never-ping list as it stands in the box, without the empty lines at the end.</summary>
    private List<string> NeverPingLines()
    {
        var lines = NeverPingBox.Text.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    /// <summary>How many of the monitored devices a list covers.</summary>
    private static int Covered(ExclusionList list) =>
        list.IsEmpty ? 0 : Services.Engine.Targets.Count(t => { System.Net.IPAddress? a; lock (t.Sync) a = t.Address; return list.Match(t.Host, a) is not null; });

    private void NeverPingBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateNeverPing();

    /// <summary>Says, while typing, what the list covers and which line cannot be used.</summary>
    private void UpdateNeverPing()
    {
        NeverPingExample.Visibility = NeverPingBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var list = ExclusionList.Parse(NeverPingLines());
        if (list.Problems.Count > 0)
        {
            var first = list.Problems[0];
            NeverPingStatus.Foreground = Palette.SeriousBrush;
            NeverPingStatus.Text = $"Line {first.Line} is not understood: “{first.Text}” ({first.Reason})." +
                                   (list.Problems.Count > 1 ? $" {list.Problems.Count - 1} more line{(list.Problems.Count == 2 ? "" : "s")} too." : "") +
                                   " Correct or remove it: the settings cannot be saved while a line would be ignored.";
            return;
        }
        NeverPingStatus.Foreground = Palette.TextDimBrush;
        if (list.IsEmpty) { NeverPingStatus.Text = "The list is empty: nothing is excluded."; return; }
        int covered = Covered(list);
        NeverPingStatus.Text = $"Never contacted: {list.Describe()}." +
                               (covered == 0 ? "" : covered == 1 ? " One device you monitor is on it: it stays in its folder, marked Excluded, and is not pinged."
                                   : $" {covered} devices you monitor are on it: they stay in their folders, marked Excluded, and are not pinged.");
    }

    private static int ParseInt(TextBox box, int fallback) => int.TryParse(box.Text.Trim(), out int v) ? v : fallback;

    private static double ParseDouble(TextBox box, double fallback) =>
        double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out double v) ||
        double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : fallback;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (TrySave()) DialogResult = true;
    }

    /// <summary>What the Save button does. False when the settings were refused (and nothing was saved).</summary>
    internal bool TrySave()
    {
        var s = Services.Settings;
        var engine = s.Engine;
        bool retrace = false;

        // A line that is not understood would exclude nothing, and a host the user meant to protect
        // would be pinged. So nothing is saved until every line is usable.
        var neverPingLines = NeverPingLines();
        var neverPing = ExclusionList.Parse(neverPingLines);
        if (neverPing.Problems.Count > 0)
        {
            var first = neverPing.Problems[0];
            NeverPingStatus.BringIntoView();
            NeverPingBox.Focus();
            if (!Services.Quiet)
                MessageDialog.Show(this, "Never-ping list",
                    $"Line {first.Line} of the never-ping list is not understood: “{first.Text}” ({first.Reason}).\n\n" +
                    "Correct or remove it first. Nothing has been saved, so a host you meant to exclude is not left unprotected without you knowing.");
            return false;
        }
        bool neverPingChanged = !neverPingLines.SequenceEqual(s.NeverPing);

        int maxHops = ParseInt(MaxHopsBox, engine.MaxHops);
        bool ipv6 = Ipv6Box.IsChecked == true;
        retrace |= maxHops != engine.MaxHops || ipv6 != engine.PreferIPv6;

        engine.TimeoutMs = ParseInt(TimeoutBox, engine.TimeoutMs);
        engine.PacketSize = ParseInt(PacketSizeBox, engine.PacketSize);
        engine.MaxHops = maxHops;
        engine.SendDelayMs = ParseInt(SendDelayBox, engine.SendDelayMs);
        engine.ShareCommonHops = ShareBox.IsChecked == true;
        engine.ReverseDns = DnsBox.IsChecked == true;
        engine.PreferIPv6 = ipv6;
        engine.DontFragment = DfBox.IsChecked == true;
        engine.SourceAddress = SourceBox.SelectedItem is ComboBoxItem source ? (string)source.Tag : "";
        if (HistoryBox.SelectedItem is ComboBoxItem history) engine.HistoryHours = (int)history.Tag;
        engine.Normalize();

        s.BulkFinalHopOnly = BulkBox.IsChecked == true;
        s.NewFoldersStartPaused = FolderWaitBox.IsChecked == true;
        s.KeepHistoryBetweenRuns = KeepBox.IsChecked == true;
        s.CloseToTray = TrayBox.IsChecked == true;

        double warn = Math.Max(1, ParseDouble(WarnBox, s.Display.WarnMs));
        double bad = Math.Max(warn + 1, ParseDouble(BadBox, s.Display.BadMs));
        s.Display.WarnMs = warn;
        s.Display.BadMs = bad;

        string theme = ThemeBox.SelectedItem is ComboBoxItem t ? (string)t.Tag : "Dark";
        if (!string.Equals(theme, s.Display.Theme, StringComparison.OrdinalIgnoreCase))
        {
            s.Display.Theme = theme;
            Palette.Apply(theme);
        }

        if (neverPingChanged)
        {
            s.NeverPing = neverPingLines;
            Services.ApplyExclusions(); // in force before this dialog closes
            int covered = Services.Engine.Targets.Count(t => t.Excluded);
            NeverPingNotice = neverPing.IsEmpty
                ? "The never-ping list is empty now: nothing is excluded."
                : $"Never-ping list saved: {neverPing.Describe()}." +
                  (covered == 0 ? "" : covered == 1 ? " One monitored device is on it and is no longer pinged." : $" {covered} monitored devices are on it and are no longer pinged.");
        }

        if (retrace)
            foreach (var target in Services.Engine.Targets) Core.Engine.TraceEngine.RequestRetrace(target);
        Services.Engine.TrimHistory();
        Services.SaveWorkspace();
        return true;
    }

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(AppInfo.DataDirectory) { UseShellExecute = true }); }
        catch (Exception) { }
    }
}
