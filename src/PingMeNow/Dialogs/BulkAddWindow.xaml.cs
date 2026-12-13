using System.IO;
using System.Windows;
using System.Windows.Controls;
using PingMeNow.Core.Net;
using PingMeNow.Theme;
using Microsoft.Win32;

namespace PingMeNow.Dialogs;

public partial class BulkAddWindow : Window
{
    private static readonly int[] Intervals = { 1000, 2500, 5000, 10000, 30000, 60000, 300000 };

    public BulkAddWindow(int defaultIntervalMs, Core.Model.DeviceFolder? folder = null)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Palette.ApplyTitleBar(this);
        FolderPicker.Fill(FolderBox, FolderNote, folder, this);
        foreach (int ms in Intervals) IntervalBox.Items.Add(new ComboBoxItem { Content = Fmt.Interval(ms), Tag = ms });
        IntervalBox.SelectedIndex = Math.Max(0, Array.IndexOf(Intervals, Intervals.Contains(defaultIntervalMs) ? defaultIntervalMs : 5000));
        TraceBox.IsChecked = !Services.Settings.BulkFinalHopOnly;
        Loaded += (_, _) => HostList.Focus();
        UpdatePreview();
    }

    public List<ParsedTarget> Result { get; private set; } = new();
    public int IntervalMs => IntervalBox.SelectedItem is ComboBoxItem item ? (int)item.Tag : 5000;
    public bool FinalHopOnly => TraceBox.IsChecked != true;
    /// <summary>The folder the devices go into (made on Add when it is a new one).</summary>
    public Core.Model.DeviceFolder? Folder { get; private set; }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        HostList.Clear();
        HostList.Focus();
    }

    private void HostList_TextChanged(object sender, TextChangedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        Example.Visibility = HostList.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = HostList.Text.Length > 0;
        var rejected = new List<string>();
        var parsed = TargetParser.ParseLines(HostList.Text, rejected);
        int existing = parsed.Count(p => Services.Engine.Find(p.Host) is not null);
        var neverPing = ExclusionList.Current;
        int refused = parsed.Count(p => Services.Engine.Find(p.Host) is null && neverPing.ContainsHost(p.Host));
        Result = parsed;

        var parts = new List<string>();
        if (parsed.Count > 0) parts.Add(parsed.Count == 1 ? "1 device" : $"{parsed.Count} devices");
        if (existing > 0) parts.Add($"{existing} already monitored");
        if (refused > 0) parts.Add($"{refused} on the never-ping list (will not be added)");
        if (rejected.Count > 0) parts.Add("not understood: " + string.Join(", ", rejected.Take(3)) + (rejected.Count > 3 ? $" and {rejected.Count - 3} more" : ""));
        Preview.Text = string.Join("   ·   ", parts);

        int fresh = parsed.Count - existing - refused;
        AddButton.IsEnabled = fresh > 0;
        AddButton.Content = fresh > 1 ? $"Add {fresh} devices" : "Add device";
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Text and CSV files (*.txt;*.csv)|*.txt;*.csv|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var info = new FileInfo(dialog.FileName);
            if (info.Length > 2_000_000) { MessageDialog.Show(this, "File too large", "Choose a text file with one device per line."); return; }
            string text = File.ReadAllText(dialog.FileName);
            HostList.Text = HostList.Text.Length == 0 ? text : HostList.Text.TrimEnd() + Environment.NewLine + text;
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "Could not read the file", ex.Message);
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        Services.Settings.BulkFinalHopOnly = FinalHopOnly;
        Folder = FolderPicker.Resolve(FolderBox);
        DialogResult = true;
    }
}
