using PingMeNow.Core.Alerts;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Storage;

namespace PingMeNow;

/// <summary>The handful of long-lived objects the windows share.</summary>
public static class Services
{
    public static Workspace Workspace { get; set; } = new();
    public static AppSettings Settings => Workspace.Settings;
    public static TraceEngine Engine { get; set; } = null!;
    /// <summary>How the devices are organised: the folders and the order within each.</summary>
    public static Core.Model.FolderSet Folders { get; set; } = new();
    public static AlertManager Alerts { get; set; } = null!;
    public static ViewState View { get; } = new();

    /// <summary>False in demo mode, so a demonstration never overwrites the real workspace.</summary>
    public static bool Persist { get; set; } = true;
    public static bool DemoMode { get; set; }
    /// <summary>True during the automated screenshot run: no pop-ups, no sounds.</summary>
    public static bool Quiet { get; set; }
    /// <summary>What sends the probes: the Windows ICMP service, or the simulated network in demo mode.</summary>
    public static Core.Net.IProber Prober { get; set; } = Core.Net.IcmpProber.Shared;

    private static readonly object SaveGate = new();

    public static void SaveWorkspace()
    {
        if (!Persist) return;
        try
        {
            lock (SaveGate)
            {
                Workspace.Capture(Folders);
                Settings.Display.TimelineSeconds = View.WindowSeconds;
                Settings.Display.FocusSeconds = View.FocusSeconds;
                Workspace.Save(Workspace.DefaultPath);
            }
        }
        catch (Exception)
        {
            // saving is retried on the next change and again on exit
        }
    }

    public static void SaveHistory()
    {
        if (!Persist || !Settings.KeepHistoryBetweenRuns) return;
        try
        {
            lock (SaveGate) HistoryStore.Save(HistoryStore.DefaultPath, Engine.Targets);
        }
        catch (Exception)
        {
        }
    }
}
