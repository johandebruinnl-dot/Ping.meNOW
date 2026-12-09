using System.Windows;
using System.Windows.Controls;
using PingMeNow.Core.Storage;
using PingMeNow.Theme;

namespace PingMeNow.Dialogs;

/// <summary>Base for the small dialogs that are built in code.</summary>
public class DialogWindow : Window
{
    protected DialogWindow(Window? owner, string title)
    {
        Style = (Style)Application.Current.FindResource("AppWindow");
        Title = title;
        Owner = owner is { IsVisible: true } ? owner : null;
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        SourceInitialized += (_, _) => Palette.ApplyTitleBar(this);
    }

    protected static StackPanel ButtonRow(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        foreach (var b in buttons)
        {
            b.MinWidth = 86;
            b.Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(b);
        }
        return row;
    }

    protected static Button Primary(string text) => new() { Content = text, IsDefault = true, Style = (Style)Application.Current.FindResource("PrimaryButton") };

    protected static Button Secondary(string text, bool cancel = true) => new() { Content = text, IsCancel = cancel };
}

public sealed class MessageDialog : DialogWindow
{
    private MessageDialog(Window? owner, string title, string message, string okText, bool showCancel) : base(owner, title)
    {
        var ok = Primary(okText);
        ok.Click += (_, _) => DialogResult = true;
        var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 18), MinWidth = 320 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 440, LineHeight = 20 });
        panel.Children.Add(showCancel ? ButtonRow(Secondary("Cancel"), ok) : ButtonRow(ok));
        Content = panel;
    }

    public static void Show(Window? owner, string title, string message) => new MessageDialog(owner, title, message, "OK", false).ShowDialog();

    public static bool Confirm(Window? owner, string title, string message, string okText) =>
        new MessageDialog(owner, title, message, okText, true).ShowDialog() == true;
}

public sealed class TextPrompt : DialogWindow
{
    private readonly TextBox _box;

    private TextPrompt(Window? owner, string title, string label, string initial) : base(owner, title)
    {
        _box = new TextBox { Text = initial, Width = 400, Margin = new Thickness(0, 8, 0, 0) };
        var ok = Primary("OK");
        ok.Click += (_, _) => DialogResult = true;
        var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 18) };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 400 });
        panel.Children.Add(_box);
        panel.Children.Add(ButtonRow(Secondary("Cancel"), ok));
        Content = panel;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }

    /// <summary>Asks for one line of text; returns null when cancelled.</summary>
    public static string? Ask(Window? owner, string title, string label, string initial)
    {
        var dialog = new TextPrompt(owner, title, label, initial);
        return dialog.ShowDialog() == true ? dialog._box.Text : null;
    }
}

public enum ExportRange { Graph, Statistics, Everything }

/// <summary>Options for exporting raw samples.</summary>
public sealed class ExportWindow : DialogWindow
{
    private readonly RadioButton _rowPerSample, _rowPerHop, _graph, _statistics, _everything;
    private readonly CheckBox _times;

    public ExportWindow(Window? owner, int targetCount) : base(owner, "Export samples")
    {
        var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 18), MinWidth = 400 };
        panel.Children.Add(new TextBlock { Text = "Layout", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        _rowPerSample = new RadioButton { Content = "One row per sample, one column per hop (best for charts)", GroupName = "layout", IsChecked = true };
        _rowPerHop = new RadioButton { Content = "One row per hop, one column per sample", GroupName = "layout" };
        _times = new CheckBox { Content = "Include the time of each sample", IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(_rowPerSample);
        panel.Children.Add(_rowPerHop);
        panel.Children.Add(_times);

        panel.Children.Add(new TextBlock { Text = "Period", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 6) });
        _graph = new RadioButton { Content = $"What the graphs show now ({Fmt.Span(Services.View.WindowSeconds)})", GroupName = "range", IsChecked = true };
        _statistics = new RadioButton { Content = $"The statistics period ({Services.View.FocusDescription})", GroupName = "range" };
        _everything = new RadioButton { Content = "Everything recorded", GroupName = "range" };
        panel.Children.Add(_graph);
        panel.Children.Add(_statistics);
        panel.Children.Add(_everything);

        if (targetCount > 1)
            panel.Children.Add(new TextBlock
            {
                Text = $"One file is written for each of the {targetCount} targets.",
                Foreground = Palette.TextDimBrush, Margin = new Thickness(0, 14, 0, 0),
            });

        var ok = Primary("Export…");
        ok.Click += (_, _) => DialogResult = true;
        panel.Children.Add(ButtonRow(Secondary("Cancel"), ok));
        Content = panel;
    }

    public CsvLayout Layout => _rowPerHop.IsChecked == true ? CsvLayout.RowPerHop : CsvLayout.RowPerSample;
    public bool IncludeTimes => _times.IsChecked == true;
    public ExportRange Range => _statistics.IsChecked == true ? ExportRange.Statistics : _everything.IsChecked == true ? ExportRange.Everything : ExportRange.Graph;
}
