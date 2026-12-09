using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PingMeNow.Core.Alerts;
using PingMeNow.Theme;

namespace PingMeNow.Dialogs;

/// <summary>Rule editor plus the log of recent alert events.</summary>
public partial class AlertsWindow : Window
{
    private sealed class RuleItem : System.ComponentModel.INotifyPropertyChanged
    {
        public RuleItem(AlertRule rule) => Rule = rule;
        public AlertRule Rule { get; }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        /// <summary>Tells the list that the rule's name or description changed.</summary>
        public void Refresh() => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(string.Empty));
        public bool Enabled { get => Rule.Enabled; set => Rule.Enabled = value; }
        public string Name => string.IsNullOrWhiteSpace(Rule.Name) ? "(unnamed)" : Rule.Name;
        public string Summary => Capitalize(Rule.Describe()) + (Rule.TargetHosts.Count > 0 ? $"  ·  {Rule.TargetHosts.Count} target{(Rule.TargetHosts.Count == 1 ? "" : "s")}" : "");
        private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];
    }

    private sealed class TargetItem
    {
        public string Host { get; init; } = "";
        public string Name { get; init; } = "";
        public bool Selected { get; set; }
    }

    private sealed record EventItem(string Time, string Kind, string Rule, string Target, string Message);

    private static readonly (AlertCondition Condition, string Text)[] Conditions =
    {
        (AlertCondition.Down, "the target stops answering"),
        (AlertCondition.PacketLossOver, "packet loss is high"),
        (AlertCondition.LatencyOver, "latency is high"),
        (AlertCondition.JitterOver, "jitter is high"),
        (AlertCondition.MosBelow, "estimated voice quality (MOS) is low"),
        (AlertCondition.RouteChanged, "the route changes"),
    };

    private readonly List<AlertRule> _rules = Services.Workspace.Alerts;
    private bool _loading;

    public AlertsWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Palette.ApplyTitleBar(this);
        foreach (var (condition, text) in Conditions) ConditionBox.Items.Add(new ComboBoxItem { Content = text, Tag = condition });
        RefreshRules(select: _rules.FirstOrDefault());
        RefreshEvents();
        Closing += (_, _) => { SaveCurrent(); Services.SaveWorkspace(); };
    }

    private AlertRule? Current => (RuleList.SelectedItem as RuleItem)?.Rule;

    // ------------------------------------------------------------------ rule list

    private void RefreshRules(AlertRule? select)
    {
        _loading = true;
        RuleList.ItemsSource = _rules.Select(r => new RuleItem(r)).ToList();
        RuleList.SelectedItem = RuleList.Items.Cast<RuleItem>().FirstOrDefault(i => i.Rule == select);
        _loading = false;
        LoadCurrent();
    }

    private void RuleList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        // the rule that was selected before has already been saved field by field
        LoadCurrent();
    }

    private void RuleEnabled_Click(object sender, RoutedEventArgs e) => Services.Alerts.Prune();

    private void New_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrent();
        var rule = new AlertRule { Name = "New alert", Condition = AlertCondition.Down, Count = 5, Samples = 5 };
        _rules.Add(rule);
        RefreshRules(rule);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (Current is not { } rule) return;
        SaveCurrent();
        var copy = rule.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name = rule.Name + " (copy)";
        _rules.Add(copy);
        RefreshRules(copy);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Current is not { } rule) return;
        if (!MessageDialog.Confirm(this, "Delete alert", $"Delete the alert “{rule.Name}”?", "Delete")) return;
        int index = _rules.IndexOf(rule);
        _rules.Remove(rule);
        Services.Alerts.Prune();
        RefreshRules(_rules.Count == 0 ? null : _rules[Math.Min(index, _rules.Count - 1)]);
    }

    // ------------------------------------------------------------------ editor

    private void LoadCurrent()
    {
        var rule = Current;
        Editor.Visibility = rule is null ? Visibility.Collapsed : Visibility.Visible;
        NoRuleText.Visibility = rule is null ? Visibility.Visible : Visibility.Collapsed;
        DuplicateButton.IsEnabled = DeleteButton.IsEnabled = rule is not null;
        if (rule is null) return;

        _loading = true;
        NameBox.Text = rule.Name;
        ConditionBox.SelectedItem = ConditionBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (AlertCondition)i.Tag == rule.Condition);
        CountBox.Text = rule.Count.ToString();
        SamplesBox.Text = rule.Samples.ToString();
        ThresholdBox.Text = rule.Threshold.ToString("0.##", CultureInfo.CurrentCulture);
        AllTargetsRadio.IsChecked = rule.TargetHosts.Count == 0;
        SomeTargetsRadio.IsChecked = rule.TargetHosts.Count > 0;
        var monitored = Services.Engine.Targets;
        var items = monitored
            .Select(t => new TargetItem { Host = t.Host, Name = t.DisplayName, Selected = rule.AppliesTo(t.Host) && rule.TargetHosts.Count > 0 })
            .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        // Devices the rule names that are not being monitored right now (they belong to another profile,
        // say) stay listed and ticked, so editing the rule does not silently drop them.
        foreach (string host in rule.TargetHosts)
            if (!monitored.Any(t => string.Equals(t.Host, host, StringComparison.OrdinalIgnoreCase)))
                items.Add(new TargetItem { Host = host, Name = host + "   (not monitored at the moment)", Selected = true });
        TargetList.ItemsSource = items;
        TargetList.IsEnabled = rule.TargetHosts.Count > 0;
        OnStartBox.IsChecked = rule.NotifyOnStart;
        OnEndBox.IsChecked = rule.NotifyOnEnd;
        RepeatBox.Text = rule.RepeatMinutes.ToString();
        NotificationBox.IsChecked = rule.ShowNotification;
        SoundBox.IsChecked = rule.PlaySound;
        LogBox.IsChecked = rule.WriteLog;
        CommentBox.IsChecked = rule.AddComment;
        CommandBox.Text = rule.RunCommand;
        WebhookBox.Text = rule.WebhookUrl;
        _loading = false;
        ArrangeCondition(rule.Condition);
    }

    /// <summary>Shows only the numbers that make sense for the chosen condition, phrased as a sentence.</summary>
    private void ArrangeCondition(AlertCondition condition)
    {
        void Show(FrameworkElement e, bool visible) => e.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        bool count = condition is AlertCondition.Down or AlertCondition.LatencyOver;
        bool samples = condition is not (AlertCondition.Down or AlertCondition.RouteChanged);
        bool threshold = condition is not (AlertCondition.Down or AlertCondition.RouteChanged);

        Show(CountLead, count); Show(CountBox, count); Show(CountTail, count);
        Show(SamplesBox, samples); Show(SamplesTail, samples);
        Show(ThresholdBox, threshold); Show(ThresholdTail, threshold);
        bool stateful = condition != AlertCondition.RouteChanged;
        OnStartBox.Visibility = OnEndBox.Visibility = RepeatPanel.Visibility = stateful ? Visibility.Visible : Visibility.Collapsed;

        switch (condition)
        {
            case AlertCondition.Down:
                CountLead.Text = "after";
                CountTail.Text = "packets in a row get no reply";
                ConditionHelp.Text = "A handful of lost packets in a row means the device or the path to it is down. Higher numbers avoid false alarms from a single dropped packet.";
                break;
            case AlertCondition.LatencyOver:
                CountLead.Text = "at least";
                CountTail.Text = "of the last";
                SamplesTail.Text = "samples are slower than";
                ThresholdTail.Text = "ms";
                ConditionHelp.Text = "Lost packets count as slow. Counting samples instead of averaging means one extreme value cannot trigger the alert by itself.";
                break;
            case AlertCondition.PacketLossOver:
                SamplesTail.Text = "samples: the last this many have a loss of at least";
                ThresholdTail.Text = "%";
                ConditionHelp.Text = "Example: with 20 samples and 20%, the alert starts when 4 of the last 20 packets were lost.";
                break;
            case AlertCondition.JitterOver:
                SamplesTail.Text = "samples: over the last this many, jitter is above";
                ThresholdTail.Text = "ms";
                ConditionHelp.Text = "Jitter is the average difference between consecutive samples. Real-time audio and video start to suffer around 30 ms.";
                break;
            case AlertCondition.MosBelow:
                SamplesTail.Text = "samples: over the last this many, the estimated MOS is below";
                ThresholdTail.Text = "(1 = unusable, 4.4 = excellent)";
                ConditionHelp.Text = "MOS is an estimate of voice-call quality calculated from latency, jitter and loss. Below about 3.6 callers start to notice.";
                break;
            case AlertCondition.RouteChanged:
                ConditionHelp.Text = "Fires when a different router starts answering at any hop of a traced route. A target is reported at most once a minute, because load-balanced paths can flip constantly.";
                break;
        }
    }

    private void Condition_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || Current is not { } rule || ConditionBox.SelectedItem is not ComboBoxItem item) return;
        var condition = (AlertCondition)item.Tag;
        if (rule.Condition == condition) return;
        rule.Condition = condition;
        // sensible starting numbers for the newly chosen condition
        (rule.Threshold, rule.Samples, rule.Count) = condition switch
        {
            AlertCondition.Down => (0d, 5, 5),
            AlertCondition.PacketLossOver => (20d, 20, 1),
            AlertCondition.LatencyOver => (250d, 10, 8),
            AlertCondition.JitterOver => (30d, 20, 1),
            AlertCondition.MosBelow => (3.6, 20, 1),
            _ => (0d, 1, 1),
        };
        RefreshRules(rule);
    }

    private void Scope_Changed(object sender, RoutedEventArgs e)
    {
        TargetList.IsEnabled = SomeTargetsRadio.IsChecked == true;
        SaveCurrent();
    }

    private void TargetCheck_Click(object sender, RoutedEventArgs e) => SaveCurrent();

    private void Field_Changed(object sender, RoutedEventArgs e) => SaveCurrent();

    private void SaveCurrent()
    {
        if (_loading || Current is not { } rule) return;
        rule.Name = NameBox.Text.Trim();
        if (int.TryParse(CountBox.Text, out int count)) rule.Count = count;
        if (int.TryParse(SamplesBox.Text, out int samples)) rule.Samples = samples;
        if (double.TryParse(ThresholdBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double threshold) ||
            double.TryParse(ThresholdBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out threshold)) rule.Threshold = Math.Max(0, threshold);
        if (rule.Condition == AlertCondition.Down) rule.Samples = Math.Max(1, rule.Count);
        if (int.TryParse(RepeatBox.Text, out int repeat)) rule.RepeatMinutes = repeat;

        rule.TargetHosts = SomeTargetsRadio.IsChecked == true && TargetList.ItemsSource is IEnumerable<TargetItem> items
            ? items.Where(i => i.Selected).Select(i => i.Host).ToList()
            : new List<string>();
        rule.NotifyOnStart = OnStartBox.IsChecked == true;
        rule.NotifyOnEnd = OnEndBox.IsChecked == true;
        rule.ShowNotification = NotificationBox.IsChecked == true;
        rule.PlaySound = SoundBox.IsChecked == true;
        rule.WriteLog = LogBox.IsChecked == true;
        rule.AddComment = CommentBox.IsChecked == true;
        rule.RunCommand = CommandBox.Text.Trim();
        rule.WebhookUrl = WebhookBox.Text.Trim();
        rule.Normalize();

        // show the normalized numbers and the updated summary without losing the selection
        _loading = true;
        CountBox.Text = rule.Count.ToString();
        SamplesBox.Text = rule.Samples.ToString();
        RepeatBox.Text = rule.RepeatMinutes.ToString();
        _loading = false;
        (RuleList.SelectedItem as RuleItem)?.Refresh();
        Services.Alerts.Prune();
    }

    // ------------------------------------------------------------------ events

    private void RefreshEvents()
    {
        var events = Services.Alerts.Events.Reverse().Take(500)
            .Select(e => new EventItem(e.TimeUtc.ToLocalTime().ToString("ddd d MMM  HH:mm:ss"), e.KindText, e.RuleName, e.TargetName, e.Message)).ToList();
        EventGrid.ItemsSource = events;
        NoEventsText.Visibility = events.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearEvents_Click(object sender, RoutedEventArgs e)
    {
        Services.Alerts.ClearEvents();
        RefreshEvents();
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        string path = Services.Alerts.LogPath;
        try
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            else MessageDialog.Show(this, "Alert log", "Nothing has been logged yet. The log is created at:\n" + path);
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, "Could not open the log", ex.Message);
        }
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Close();
}
