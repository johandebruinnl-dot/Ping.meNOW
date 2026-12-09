using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace PingMeNow.Controls;

/// <summary>Small helpers shared by the custom-drawn controls.</summary>
internal static class Draw
{
    private static readonly Typeface Regular = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface SemiBold = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public static FormattedText Format(string text, double size, Brush brush, double pixelsPerDip, bool bold = false, double maxWidth = 0)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, bold ? SemiBold : Regular, size, brush,
            null, TextFormattingMode.Display, pixelsPerDip);
        if (maxWidth > 0)
        {
            ft.MaxTextWidth = maxWidth;
            ft.MaxLineCount = 1;
            ft.Trimming = TextTrimming.CharacterEllipsis;
        }
        return ft;
    }

    /// <summary>Draws text; <paramref name="align"/> is -1 left, 0 centred, 1 right relative to x.</summary>
    public static double Text(DrawingContext dc, string text, double x, double y, Brush brush, double size, double pixelsPerDip,
        int align = -1, bool bold = false, double maxWidth = 0)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var ft = Format(text, size, brush, pixelsPerDip, bold, maxWidth);
        double w = ft.WidthIncludingTrailingWhitespace;
        double left = align < 0 ? x : align == 0 ? x - w / 2 : x - w;
        dc.DrawText(ft, new Point(Math.Round(left), Math.Round(y)));
        return w;
    }

    public static double Measure(string text, double size, double pixelsPerDip, bool bold = false) =>
        Format(text, size, Brushes.Black, pixelsPerDip, bold).WidthIncludingTrailingWhitespace;

    /// <summary>Smallest "round" number (1, 2, 2.5, 5 x 10^n) that is at least <paramref name="value"/>.</summary>
    public static double NiceCeiling(double value)
    {
        if (value <= 0 || double.IsNaN(value)) return 1;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        double n = value / magnitude;
        double nice = n <= 1 ? 1 : n <= 1.5 ? 1.5 : n <= 2 ? 2 : n <= 2.5 ? 2.5 : n <= 3 ? 3 : n <= 4 ? 4 : n <= 5 ? 5 : n <= 6 ? 6 : n <= 8 ? 8 : 10;
        return nice * magnitude;
    }

    /// <summary>A round step that divides <paramref name="max"/> into roughly <paramref name="count"/> parts.</summary>
    public static double NiceStep(double max, int count)
    {
        double raw = max / Math.Max(1, count);
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(raw, 1e-9))));
        double n = raw / magnitude;
        double nice = n <= 1 ? 1 : n <= 2 ? 2 : n <= 2.5 ? 2.5 : n <= 5 ? 5 : 10;
        return nice * magnitude;
    }

    private static readonly int[] TimeSteps =
    {
        1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 2 * 3600, 3 * 3600, 6 * 3600, 12 * 3600, 86400, 2 * 86400, 7 * 86400,
    };

    /// <summary>Picks a tick spacing (seconds) so labels sit at least <paramref name="minPixels"/> apart.</summary>
    public static int TimeStep(double secondsVisible, double pixels, double minPixels)
    {
        double secondsPerLabel = secondsVisible * minPixels / Math.Max(pixels, 1);
        foreach (int step in TimeSteps)
            if (step >= secondsPerLabel) return step;
        return TimeSteps[^1];
    }

    public static string TimeLabel(DateTime local, int stepSeconds, bool first)
    {
        if (stepSeconds >= 86400) return local.ToString("ddd d MMM");
        if (local.TimeOfDay.TotalSeconds < stepSeconds && !first) return local.ToString("ddd d MMM");
        return stepSeconds < 60 ? local.ToString("HH:mm:ss") : local.ToString("HH:mm");
    }

    /// <summary>Half-pixel alignment so 1px lines stay crisp.</summary>
    public static double Snap(double v) => Math.Round(v) + 0.5;
}
