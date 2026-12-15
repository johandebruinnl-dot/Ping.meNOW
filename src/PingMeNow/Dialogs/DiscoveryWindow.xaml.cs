using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PingMeNow.Core.Net;
using PingMeNow.Theme;

namespace PingMeNow.Dialogs;

public sealed class DiscoveredRow : INotifyPropertyChanged
{
    private string _name = "";

    public string Address { get; init; } = "";
    public uint SortKey { get; init; }
    private string _mac = "";
    public string Mac
    {
        get => _mac;
        set { _mac = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Mac))); }
    }
    public double Rtt { get; init; }
    public string RttText => Fmt.Ms(Rtt) + " ms";
    public string Note { get; init; } = "";
    public string Name
    {
        get => _name;
        set { _name = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class DiscoveryWindow : Window
{
    private static readonly int[] Intervals = { 1000, 2500, 5000, 10000, 30000, 60000, 300000 };

    private readonly ObservableCollection<DiscoveredRow> _rows = new();
    private CancellationTokenSource? _scan;

    public DiscoveryWindow(int defaultIntervalMs, Core.Model.DeviceFolder? folder = null)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Palette.ApplyTitleBar(this);
        FolderPicker.Fill(FolderBox, null, folder, this);
        ResultGrid.ItemsSource = _rows;

        foreach (int ms in Intervals) IntervalBox.Items.Add(new ComboBoxItem { Content = Fmt.Interval(ms), Tag = ms });
        IntervalBox.SelectedIndex = Math.Max(0, Array.IndexOf(Intervals, Intervals.Contains(defaultIntervalMs) ? defaultIntervalMs : 5000));
        TraceBox.IsChecked = !Services.Settings.BulkFinalHopOnly;

        var subnets = Services.DemoMode
            ? new List<(string Name, string Cidr)> { ("Demo network", "10.10.0.0/26") }
            : NetworkDiscovery.LocalSubnets();
        // The list offers this computer's own networks and what was scanned before; the box takes anything.
        foreach (var (name, cidr) in subnets) SubnetBox.Items.Add(new ComboBoxItem { Content = $"{cidr}  ({name})", Tag = cidr, ToolTip = "A network this computer is on" });
        foreach (string recent in Services.Settings.RecentScans.Where(r => subnets.All(s => s.Cidr != r)).Take(8))
            SubnetBox.Items.Add(new ComboBoxItem { Content = $"{(recent.Length > 24 ? recent[..23] + "…" : recent)}  (scanned before)", Tag = recent, ToolTip = recent });
        if (SubnetBox.Items.Count > 0)
        {
            SubnetBox.SelectedIndex = 0;
            RangeBox.Text = (string)((ComboBoxItem)SubnetBox.Items[0]).Tag;
        }
        else
        {
            SubnetBox.Visibility = Visibility.Collapsed;
        }
        SubnetBox.SelectionChanged += (_, _) =>
        {
            if (SubnetBox.SelectedItem is ComboBoxItem item) RangeBox.Text = (string)item.Tag;
        };
        RangeHint.Visibility = RangeBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Closed += (_, _) => _scan?.Cancel();
        Loaded += (_, _) => { RangeBox.Focus(); RangeBox.SelectAll(); }; // ready to type another subnet over it
    }

    public List<ParsedTarget> Result { get; private set; } = new();
    public int IntervalMs => IntervalBox.SelectedItem is ComboBoxItem item ? (int)item.Tag : 5000;
    public bool FinalHopOnly => TraceBox.IsChecked != true;
    /// <summary>The folder the devices go into (made on Add when it is a new one).</summary>
    public Core.Model.DeviceFolder? Folder { get; private set; }

    private void RangeBox_TextChanged(object sender, TextChangedEventArgs e) =>
        RangeHint.Visibility = RangeBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Remembers what was scanned, newest first, so another subnet does not have to be typed twice.</summary>
    private static void RememberScan(string text)
    {
        var recent = Services.Settings.RecentScans;
        recent.RemoveAll(r => string.Equals(r, text, StringComparison.OrdinalIgnoreCase));
        recent.Insert(0, text);
        if (recent.Count > 8) recent.RemoveRange(8, recent.Count - 8);
    }

    private void RangeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _scan is null) { StartScan(); e.Handled = true; }
    }

    private void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_scan is not null) { _scan.Cancel(); return; }
        StartScan();
    }

    /// <summary>Starts a scan programmatically (used by the automated screenshot run).</summary>
    internal void BeginScanForScreenshot() => StartScan();

    private async void StartScan()
    {
        if (!TargetParser.TryExpandRanges(RangeBox.Text, out var addresses, out var ranges, out string error))
        {
            ProgressText.Text = error;
            return;
        }
        RememberScan(string.Join(", ", ranges));

        _rows.Clear();
        _scan = new CancellationTokenSource();
        var token = _scan.Token;
        ScanButton.Content = "Stop";
        RangeBox.IsEnabled = false;
        int total = addresses.Count, found = 0, skipped = 0;
        ProgressText.Text = ranges.Count > 1 ? $"Scanning {total} addresses in {ranges.Count} subnets or ranges…" : $"Scanning {total} addresses…";

        try
        {
            skipped = await NetworkDiscovery.ScanAsync(addresses, Services.Prober, 1000,
                device => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (token.IsCancellationRequested) return;
                    found++;
                    var bytes = device.Address.GetAddressBytes();
                    var row = new DiscoveredRow
                    {
                        Address = device.Address.ToString(),
                        SortKey = (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]),
                        Rtt = device.RttMs,
                        Note = Services.Engine.Find(device.Address.ToString()) is not null ? "already monitored" : "",
                    };
                    // keep the list in address order while results trickle in
                    int at = 0;
                    while (at < _rows.Count && _rows[at].SortKey < row.SortKey) at++;
                    _rows.Insert(at, row);
                    AddAllButton.IsEnabled = true;
                    ResolveName(row, device.Address);
                })),
                done => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!token.IsCancellationRequested) ProgressText.Text = $"Scanning… {done} of {total} addresses checked, {found} device{(found == 1 ? "" : "s")} found";
                })),
                token);
        }
        catch (OperationCanceledException)
        {
        }

        // let the queued "found" callbacks land before reporting the total
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        bool cancelled = token.IsCancellationRequested;
        _scan = null;
        ScanButton.Content = "Scan";
        RangeBox.IsEnabled = true;
        ProgressText.Text = (cancelled ? "Stopped. " : "Done. ") + (found == 0 ? "No devices answered." : $"{found} device{(found == 1 ? "" : "s")} answered out of {total} addresses.") +
                            (skipped > 0 ? $"  {skipped} address{(skipped == 1 ? " is" : "es are")} on the never-ping list and {(skipped == 1 ? "was" : "were")} not touched." : "");
    }

    private void ResolveName(DiscoveredRow row, IPAddress address)
    {
        if (Services.DemoMode)
        {
            // made-up details for the demo network; nothing is looked up
            var b = address.GetAddressBytes();
            row.Mac = $"02:4D:4E:{b[1]:X2}:{b[2]:X2}:{b[3]:X2}";
            return;
        }
        _ = Task.Run(() =>
        {
            // only on the computer's own network: for a subnet behind a router there is no hardware
            // address to learn, and asking would only send pointless requests onto the local network
            if (!NetworkDiscovery.IsOnLocalSubnet(address)) return;
            string? mac = NetworkDiscovery.GetMac(address);
            if (mac is not null) _ = Dispatcher.BeginInvoke(new Action(() => row.Mac = mac));
        });
        _ = Task.Run(async () =>
        {
            try
            {
                if (ExclusionList.Current.Contains(address)) return; // a name lookup can make Windows ask the device itself
                var entry = await Dns.GetHostEntryAsync(address);
                if (!string.IsNullOrEmpty(entry.HostName) && !IPAddress.TryParse(entry.HostName, out _))
                    _ = Dispatcher.BeginInvoke(new Action(() => row.Name = entry.HostName));
            }
            catch (Exception)
            {
                // no reverse DNS entry
            }
        });
    }

    private void ResultGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int n = ResultGrid.SelectedItems.Count;
        AddSelectedButton.IsEnabled = n > 0;
        AddSelectedButton.Content = n > 1 ? $"Add {n} selected" : "Add selected";
    }

    private void AddSelected_Click(object sender, RoutedEventArgs e) => Finish(ResultGrid.SelectedItems.OfType<DiscoveredRow>());

    private void AddAll_Click(object sender, RoutedEventArgs e) => Finish(_rows);

    private void Finish(IEnumerable<DiscoveredRow> rows)
    {
        Result = rows.Select(r => new ParsedTarget(r.Address, r.Name)).ToList();
        if (Result.Count == 0) return;
        Services.Settings.BulkFinalHopOnly = FinalHopOnly;
        Folder = FolderPicker.Resolve(FolderBox);
        _scan?.Cancel();
        DialogResult = true;
    }
}
