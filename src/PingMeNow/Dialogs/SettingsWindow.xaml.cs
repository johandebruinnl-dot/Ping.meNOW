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

    private static int ParseInt(TextBox box, int fallback) => int.TryParse(box.Text.Trim(), out int v) ? v : fallback;

    private static double ParseDouble(TextBox box, double fallback) =>
        double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out double v) ||
        double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : fallback;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var s = Services.Settings;
        var engine = s.Engine;
        bool retrace = false;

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

        if (retrace)
            foreach (var target in Services.Engine.Targets) Core.Engine.TraceEngine.RequestRetrace(target);
        Services.Engine.TrimHistory();
        Services.SaveWorkspace();
        DialogResult = true;
    }

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(AppInfo.DataDirectory) { UseShellExecute = true }); }
        catch (Exception) { }
    }
}
