using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PingMeNow.Theme;

/// <summary>
/// The colours of the current theme. XAML reads them as DynamicResource brushes (keys = property
/// names); the custom-drawn graphs read the frozen brushes and pens directly.
/// </summary>
public static class Palette
{
    public static bool IsDark { get; private set; } = true;
    public static event Action? Changed;

    // chrome
    public static Color Page, Surface, SurfaceAlt, Hover, Selected, Border, BorderStrong;
    public static Color Text, TextDim, TextFaint, Accent, AccentHover, OnAccent;
    // chart ink
    public static Color Grid, Axis, Series;
    // status (reserved meanings: never used for anything but state)
    public static Color Good, Warn, Serious, Bad;

    public static SolidColorBrush PageBrush = null!, SurfaceBrush = null!, SurfaceAltBrush = null!, HoverBrush = null!, SelectedBrush = null!;
    public static SolidColorBrush TextBrush = null!, TextDimBrush = null!, TextFaintBrush = null!, AccentBrush = null!;
    public static SolidColorBrush SeriesBrush = null!, SeriesWashBrush = null!, SeriesRangeBrush = null!, RangeBarBrush = null!;
    public static SolidColorBrush GoodBrush = null!, WarnBrush = null!, SeriousBrush = null!, BadBrush = null!, BadSoftBrush = null!, MutedLossBrush = null!;
    public static SolidColorBrush WarnBandBrush = null!, BadBandBrush = null!, FocusBrush = null!, IdleBrush = null!;
    public static Pen GridPen = null!, AxisPen = null!, SeriesPen = null!, SeriesThinPen = null!, SeriesFaintPen = null!;
    public static Pen WarnLinePen = null!, BadLinePen = null!, FocusPen = null!, CrosshairPen = null!, BorderPen = null!, SurfaceRingPen = null!, TextPen = null!, LastSamplePen = null!;

    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    private static Color A(Color c, double opacity) => Color.FromArgb((byte)Math.Round(255 * opacity), c.R, c.G, c.B);

    private static SolidColorBrush B(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen P(Color c, double thickness, bool round = false)
    {
        var p = new Pen(B(c), thickness);
        if (round) { p.LineJoin = PenLineJoin.Round; p.StartLineCap = PenLineCap.Round; p.EndLineCap = PenLineCap.Round; }
        p.Freeze();
        return p;
    }

    public static void Apply(string theme)
    {
        IsDark = !string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase);
        // The meNOW! family look (menow.page): deep navy surfaces, orange for the brand and for what you
        // can act on. Data keeps its own blue, and the status colours stay clear of the brand orange.
        if (IsDark)
        {
            Page = C("#111522"); Surface = C("#1A2030"); SurfaceAlt = C("#222A3D"); Hover = C("#283149"); Selected = C("#3A322F");
            Border = C("#2B3348"); BorderStrong = C("#3F4860");
            Text = C("#F4F6FC"); TextDim = C("#BEC7D7"); TextFaint = C("#7C879E");
            Accent = C("#F6942C"); AccentHover = C("#FFAE55"); OnAccent = C("#161C2B");
            Grid = C("#283047"); Axis = C("#3F4860"); Series = C("#4496F0");
            Good = C("#34C77B"); Warn = C("#F2C94C"); Serious = C("#FF7D6B"); Bad = C("#E5484D");
        }
        else
        {
            Page = C("#F7F8FB"); Surface = C("#FFFFFF"); SurfaceAlt = C("#F2F4F8"); Hover = C("#E9ECF3"); Selected = C("#FDEEDF");
            Border = C("#E3E7F0"); BorderStrong = C("#C9D0DE");
            Text = C("#172238"); TextDim = C("#526078"); TextFaint = C("#8A94A8");
            Accent = C("#E8730F"); AccentHover = C("#D2640A"); OnAccent = C("#FFFFFF");
            Grid = C("#E6EAF2"); Axis = C("#C9D0DE"); Series = C("#257DE0");
            Good = C("#1E9E5A"); Warn = C("#D9A400"); Serious = C("#E2573F"); Bad = C("#D13438");
        }

        PageBrush = B(Page); SurfaceBrush = B(Surface); SurfaceAltBrush = B(SurfaceAlt); HoverBrush = B(Hover); SelectedBrush = B(Selected);
        TextBrush = B(Text); TextDimBrush = B(TextDim); TextFaintBrush = B(TextFaint); AccentBrush = B(Accent);
        SeriesBrush = B(Series); SeriesWashBrush = B(A(Series, 0.10)); SeriesRangeBrush = B(A(Series, IsDark ? 0.26 : 0.22));
        RangeBarBrush = B(A(TextDim, IsDark ? 0.38 : 0.34));
        GoodBrush = B(Good); WarnBrush = B(Warn); SeriousBrush = B(Serious); BadBrush = B(Bad);
        BadSoftBrush = B(A(Bad, IsDark ? 0.30 : 0.20)); MutedLossBrush = B(A(TextDim, 0.22)); IdleBrush = B(TextFaint);
        WarnBandBrush = B(A(Warn, IsDark ? 0.07 : 0.10)); BadBandBrush = B(A(Bad, IsDark ? 0.09 : 0.08));
        FocusBrush = B(A(Series, 0.16));

        GridPen = P(Grid, 1); AxisPen = P(Axis, 1); BorderPen = P(Border, 1);
        SeriesPen = P(Series, 2, round: true); SeriesThinPen = P(Series, 1.5, round: true); SeriesFaintPen = P(A(Series, 0.5), 2, round: true);
        WarnLinePen = P(A(Warn, 0.55), 1); BadLinePen = P(A(Bad, 0.6), 1);
        FocusPen = P(A(Series, 0.85), 1); CrosshairPen = P(A(Text, 0.45), 1);
        SurfaceRingPen = P(Surface, 2); TextPen = P(Text, 1.5, round: true); LastSamplePen = P(A(Text, 0.85), 1.25);

        var res = Application.Current?.Resources;
        if (res is not null)
        {
            void Set(string key, Color c) => res[key] = B(c);
            Set("Page", Page); Set("Surface", Surface); Set("SurfaceAlt", SurfaceAlt); Set("Hover", Hover); Set("Selected", Selected);
            Set("Border", Border); Set("BorderStrong", BorderStrong);
            Set("Text", Text); Set("TextDim", TextDim); Set("TextFaint", TextFaint);
            Set("Accent", Accent); Set("AccentHover", AccentHover); Set("OnAccent", OnAccent);
            Set("Good", Good); Set("Warn", Warn); Set("Serious", Serious); Set("Bad", Bad);
            res["ShadowOpacity"] = IsDark ? 0.5 : 0.18;

            foreach (Window w in Application.Current!.Windows) ApplyTitleBar(w);
        }
        Changed?.Invoke();
    }

    /// <summary>Makes the window's native title bar match the theme (Windows 10 20H1 and later).</summary>
    public static void ApplyTitleBar(Window window)
    {
        try
        {
            nint hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == 0) return;
            int dark = IsDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        }
        catch (Exception)
        {
            // purely cosmetic
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
