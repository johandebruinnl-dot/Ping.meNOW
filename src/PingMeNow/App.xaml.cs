using System.IO;
using System.Windows;
using System.Windows.Threading;
using PingMeNow.Controls;
using PingMeNow.Core;
using PingMeNow.Core.Alerts;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;
using PingMeNow.Core.Storage;
using PingMeNow.Dialogs;
using PingMeNow.Theme;

namespace PingMeNow;

/// <summary>
/// Start-up. Command line:
///   PingMeNow.exe [host ...]            start and also monitor the given hosts (host:port checks a TCP port, udp://host:port a UDP port)
///   PingMeNow.exe --profile &lt;file or saved profile name&gt;   bring in that device profile (as a folder, or instead of everything; asks which when there is a choice)
///   PingMeNow.exe --demo                run on a simulated network with ready-made history (nothing is sent or saved)
///   PingMeNow.exe --demo --screenshots &lt;folder&gt;   render every screen to PNG files and exit (used to check the UI)
/// </summary>
public partial class App : Application
{
    private static double _shotScale = 1;
    private static bool _persistCheck;
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        var args = e.Args.ToList();
        bool demo = args.Remove("--demo");
        _persistCheck = args.Remove("--persist-check"); // with --screenshots, on real settings in a scratch folder: do changes survive a restart?
        string? screenshots = null;
        int shotIndex = args.IndexOf("--screenshots");
        if (shotIndex >= 0)
        {
            screenshots = shotIndex + 1 < args.Count ? args[shotIndex + 1] : ".";
            args.RemoveRange(shotIndex, Math.Min(2, args.Count - shotIndex));
        }
        int scaleIndex = args.IndexOf("--scale"); // screenshot resolution multiplier for the check run
        if (scaleIndex >= 0)
        {
            if (scaleIndex + 1 < args.Count && double.TryParse(args[scaleIndex + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sc)) _shotScale = Math.Clamp(sc, 1, 3);
            args.RemoveRange(scaleIndex, Math.Min(2, args.Count - scaleIndex));
        }
        string? profileArgument = null;
        int profileIndex = args.IndexOf("--profile");
        if (profileIndex >= 0)
        {
            profileArgument = profileIndex + 1 < args.Count ? args[profileIndex + 1] : "";
            args.RemoveRange(profileIndex, Math.Min(2, args.Count - profileIndex));
        }
        var hosts = args.Where(a => !a.StartsWith("--")).ToList();

        Services.Quiet = screenshots is not null;
        if (!demo && screenshots is null && !AcquireSingleInstance(profileArgument, hosts))
        {
            Shutdown();
            return;
        }

        var targets = new List<Target>();
        if (demo)
        {
            Services.DemoMode = true;
            Services.Persist = false;
            Services.Workspace = new Workspace { Alerts = AlertRule.Defaults() };
            Services.Settings.Engine.ReverseDns = false; // demo mode stays off the network entirely
            var net = new SimulatedProber(seed: 20261209);
            Services.Prober = new GuardedProber(net);
            targets = DemoData.Create(net, DateTime.UtcNow, TimeSpan.FromMinutes(45));
            if (args.Remove("--empty")) targets.Clear();
            var demoFolders = new FolderSet();
            foreach (var t in targets)
            {
                string name = DemoData.FolderFor(t);
                demoFolders.Add(demoFolders.FindByName(name) ?? demoFolders.Create(name, startsPaused: t.Paused), t);
            }
            Services.Folders = demoFolders;
        }
        else
        {
            Services.Workspace = Workspace.Load(Workspace.DefaultPath);
            Services.Prober = new GuardedProber(IcmpProber.Shared);
            ExclusionList.Current = ExclusionList.Parse(Services.Settings.NeverPing); // before any device is created
            targets = Services.Workspace.Targets.Where(c => TargetParser.IsValidHost(c.Host)).Select(c => c.ToTarget()).ToList();
            if (Services.Settings.KeepHistoryBetweenRuns)
            {
                long notBefore = DateTime.UtcNow.Ticks - Services.Settings.Engine.HistoryHours * TimeSpan.TicksPerHour;
                HistoryStore.Load(HistoryStore.DefaultPath, targets, notBefore);
            }
            Services.Folders = Services.Workspace.BuildFolders(targets);
        }

        Palette.Apply(Services.Settings.Display.Theme);
        Services.View.WindowSeconds = Services.Settings.Display.TimelineSeconds;
        Services.View.FocusSeconds = Services.Settings.Display.FocusSeconds;
        if (demo) Services.View.WindowSeconds = 1800;

        Services.Engine = new TraceEngine(Services.Prober, Services.Settings.Engine);
        Services.Alerts = new AlertManager(Services.Engine, CurrentRules) { LogEnabled = Services.Persist };
        foreach (var t in targets)
        {
            TraceEngine.UpdateExcluded(t); // known before the first screen is drawn
            Services.Engine.Add(t);
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        ApplyArguments(window, profileArgument, hosts);

        if (screenshots is not null) _ = RunScreenshots(window, screenshots);
    }

    /// <summary>The alert rules as they are right now; called from measurement threads while the UI may be editing them.</summary>
    private static IReadOnlyList<AlertRule> CurrentRules()
    {
        try { return Services.Workspace.Alerts.ToArray(); }
        catch (Exception) { return Array.Empty<AlertRule>(); }
    }

    // ------------------------------------------------------------------ single instance

    private static string HandoffPath => Path.Combine(AppInfo.DataDirectory, "handoff.txt");

    /// <summary>Applies what was asked for on the command line: a profile and/or extra hosts.</summary>
    private static void ApplyArguments(MainWindow window, string? profileArgument, List<string> hosts)
    {
        if (profileArgument is not null) window.LoadProfileArgument(profileArgument);
        if (hosts.Count == 0) return;
        var parsed = TargetParser.ParseList(string.Join(" ", hosts), new List<string>());
        var added = window.AddTargets(parsed, Services.Settings.DefaultIntervalMs, finalHopOnly: parsed.Count > 8 && Services.Settings.BulkFinalHopOnly);
        // Hosts named on the command line are meant to be measured now, even when their folder is paused.
        foreach (var t in added) t.Paused = false;
        window.ReportRefused(); // except those on the never-ping list, which are refused like anywhere else
    }

    /// <summary>
    /// One copy of the app per data folder. A second start brings the running copy to the front and
    /// hands it its command line (so "PingMeNow --profile X" also works while the app is open).
    /// </summary>
    private bool AcquireSingleInstance(string? profileArgument, List<string> hosts)
    {
        // Named per user and per data folder, so a portable copy with its own PINGMENOW_DATA is separate.
        string folder = AppInfo.DataDirectory.TrimEnd('\\').ToUpperInvariant();
        string id = "PingMeNow-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Environment.UserName + "|" + folder)))[..24];
        _instanceMutex = new Mutex(true, id + "-instance", out bool first);
        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, id + "-activate");
        if (!first)
        {
            try
            {
                var lines = new List<string>();
                // resolve a relative file path here: the running copy has a different working directory
                if (profileArgument is not null) lines.Add("profile\t" + (File.Exists(profileArgument) ? Path.GetFullPath(profileArgument) : profileArgument));
                lines.AddRange(hosts.Select(h => "host\t" + h));
                if (lines.Count > 0) File.WriteAllLines(HandoffPath, lines);
            }
            catch (Exception)
            {
                // the running copy is still brought to the front
            }
            _activateSignal.Set();
            return false;
        }
        try { File.Delete(HandoffPath); } catch (Exception) { } // a leftover from a copy that never picked it up

        var signal = _activateSignal;
        var thread = new Thread(() =>
        {
            while (signal.WaitOne())
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (MainWindow is not MainWindow window) return;
                    window.RestoreFromTray();
                    ReceiveHandoff(window);
                }));
        })
        { IsBackground = true, Name = "activation listener" };
        thread.Start();
        return true;
    }

    private static void ReceiveHandoff(MainWindow window)
    {
        string[] lines;
        try
        {
            if (!File.Exists(HandoffPath)) return;
            lines = File.ReadAllLines(HandoffPath);
            File.Delete(HandoffPath);
        }
        catch (Exception)
        {
            return;
        }
        string? profile = null;
        var hosts = new List<string>();
        foreach (string line in lines)
        {
            int tab = line.IndexOf('\t');
            if (tab < 0) continue;
            if (line[..tab] == "profile") profile = line[(tab + 1)..];
            else if (line[..tab] == "host") hosts.Add(line[(tab + 1)..]);
        }
        ApplyArguments(window, profile, hosts);
    }

    /// <summary>
    /// Part of the UI check run: saves the running targets as a profile, switches to a smaller profile and
    /// back again through the same code the menu uses, and writes what happened to profile-check.txt.
    /// </summary>
    private static async Task CheckProfiles(MainWindow window, string folder)
    {
        var log = new List<string>();
        void Expect(bool ok, string what) => log.Add((ok ? "ok    " : "FAIL  ") + what);

        var engine = Services.Engine;
        var before = engine.Targets;
        var lyon = before.First(t => t.Label.Contains("Lyon"));
        long lyonSamples;
        lock (lyon.Sync) lyonSamples = lyon.Times.End;

        var foldersBefore = Services.Folders.Folders.Select(f => (f.Name, Services.Folders.TargetsOf(f).Select(t => t.Host).ToList())).ToList();
        var pausedBefore = before.Where(t => t.Paused).Select(t => t.Host).ToHashSet();
        string allPath = ProfileStore.Save(Profile.FromFolders("Check: everything", Services.Folders));
        string smallPath = Path.Combine(folder, "check-small.xml");
        var small = Profile.FromTargets("Check: two devices", new[] { lyon });
        small.Targets[0].IntervalMs = 1000;
        small.Targets[0].FinalHopOnly = true;
        small.Targets[0].Label = "Lyon (renamed by profile)";
        small.Targets.Add(new TargetConfig { Host = "10.77.0.1", Label = "New from profile", IntervalMs = 5000, FinalHopOnly = true });
        small.Save(smallPath);
        Expect(ProfileStore.List().Any(p => p.Name == "Check: everything" && p.Profile?.Targets.Count == before.Count), $"saved profile is listed with {before.Count} devices");

        var r1 = window.ApplyProfile(Profile.Load(smallPath), replace: true);
        await Task.Delay(1500);
        Expect(r1 == (1, before.Count - 1, 1), $"switching to the 2-device profile: 1 added, {before.Count - 1} removed, 1 kept (got {r1})");
        Expect(engine.Targets.Count == 2 && ReferenceEquals(engine.Find(lyon.Host), lyon), "the kept target is the same object, so its history stays");
        Expect(Services.Folders.FolderCount == 1 && Services.Folders.Folders[0].Name == "Check: two devices" && Services.Folders.Count(Services.Folders.Folders[0]) == 2,
            "replacing everything leaves one folder, named after the profile");
        bool settings;
        long kept;
        lock (lyon.Sync) { kept = lyon.Times.End; settings = lyon.FinalHopOnly && lyon.IntervalMs == 1000 && lyon.Label == "Lyon (renamed by profile)" && lyon.VisibleHopCount == 0; }
        Expect(kept >= lyonSamples && settings, "the kept target took over the profile's name, interval and ping-only mode");
        var fresh = engine.Find("10.77.0.1");
        Expect(fresh is { Label: "New from profile", IntervalMs: 5000, FinalHopOnly: true }, "the new device was added with the profile's settings");

        var r2 = window.ApplyProfile(Profile.Load(smallPath), replace: false);
        Expect(r2 == (0, 0, 0), "adding a profile whose devices are all monitored changes nothing");

        var r3 = window.ApplyProfile(Profile.Load(allPath), replace: true);
        await Task.Delay(1500);
        Expect(r3 == (before.Count - 1, 1, 1) && engine.Targets.Count == before.Count, $"loading the full profile again restores all {before.Count} devices (got {r3})");
        Expect(!lyon.FinalHopOnly && lyon.IntervalMs == 2500 && lyon.Label == "Branch office Lyon", "the original settings are back");
        Expect(Services.Workspace.ProfileName == "Check: everything", "the workspace remembers which profile is loaded");
        var foldersAfter = Services.Folders.Folders.Select(f => (f.Name, Services.Folders.TargetsOf(f).Select(t => t.Host).ToList())).ToList();
        Expect(foldersAfter.Count == foldersBefore.Count && foldersAfter.Zip(foldersBefore).All(p => p.First.Name == p.Second.Name && p.First.Item2.SequenceEqual(p.Second.Item2)),
            $"the folders are back as they were: the same {foldersBefore.Count} folders, each with its devices in the same order");
        Expect(engine.Targets.Where(t => t.Paused).Select(t => t.Host).ToHashSet().SetEquals(pausedBefore), "the folder that was paused is still paused");

        ProfileStore.Delete(allPath);
        Expect(!File.Exists(allPath), "the saved profile can be deleted");
        File.WriteAllLines(Path.Combine(folder, "profile-check.txt"), log);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppInfo.DataDirectory, "error.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {e.Exception}\n\n");
        }
        catch (Exception)
        {
        }
        if (Services.Quiet)
        {
            Console.Error.WriteLine(e.Exception);
            Environment.Exit(2);
        }
        e.Handled = true;
        try
        {
            MessageDialog.Show(MainWindow is { IsVisible: true } ? MainWindow : null, AppInfo.ProductName,
                "Something went wrong:\n" + e.Exception.Message + "\n\nMonitoring continues. Details were written to error.log in the data folder.");
        }
        catch (Exception)
        {
        }
    }

    // ------------------------------------------------------------------ UI check run

    private static async Task RunScreenshots(MainWindow window, string folder)
    {
        Directory.CreateDirectory(folder);
        void Shot(Window w, string name) =>
            Snapshot.SavePng(Snapshot.Render((FrameworkElement)System.Windows.Media.VisualTreeHelper.GetChild(w, 0), Palette.PageBrush, scale: _shotScale), Path.Combine(folder, name));

        async Task Dialog(Window dialog, string name, Action? prepare = null, int waitMs = 700)
        {
            dialog.Owner = window;
            dialog.Show();
            prepare?.Invoke();
            await Task.Delay(waitMs);
            Shot(dialog, name);
            dialog.Close();
        }

        try
        {
            if (Services.Engine.Targets.Count == 0)
            {
                await Task.Delay(1200);
                Shot(window, "empty-state.png");
                window.ExitApplication();
                return;
            }
            if (!Services.DemoMode && _persistCheck)
            {
                // Run it twice on the same settings folder: the first run changes things and closes the
                // app the normal way, the second reads back what the app remembered.
                await Task.Delay(1500);
                File.WriteAllLines(Path.Combine(folder, "persist-check.txt"), await window.CheckPersistence());
                Shot(window, "persist.png");
                window.ExitApplication();
                return;
            }
            if (!Services.DemoMode)
            {
                // real network: give the traces time to settle, then capture the two main screens
                await Task.Delay(25000);
                Shot(window, "live-summary.png");
                var traced = Services.Engine.Targets.FirstOrDefault(t => !t.FinalHopOnly) ?? Services.Engine.Targets[0];
                window.ShowTrace(traced);
                await Task.Delay(2500);
                Shot(window, "live-trace.png");
                window.ExitApplication();
                return;
            }
            await Task.Delay(9000); // let live samples arrive and the "target down" alert fire
            Shot(window, "summary-dark.png");

            var lyon = Services.Engine.Targets.First(t => t.Label.Contains("Lyon"));
            window.ShowTrace(lyon);
            await Task.Delay(1500);
            Shot(window, "trace-dark.png");

            Services.View.FocusPeriod = (DateTime.UtcNow.AddMinutes(-14.5), DateTime.UtcNow.AddMinutes(-11));
            await Task.Delay(1200);
            Shot(window, "trace-focus-dark.png");
            Services.View.BackToLive();

            window.ShowTrace(Services.Engine.Targets.First(t => t.Label.Contains("Rotterdam")));
            await Task.Delay(1200);
            Shot(window, "trace-rotterdam-dark.png");

            await Dialog(new SaveProfileWindow(window, false, "Core network", Services.Engine.Targets.Count, 3), "profile-save.png");
            var sample = Profile.FromTargets("Branch offices", Services.Engine.Targets.Where(t => t.Label.Contains("Branch") || t.Label.Contains("Guest")));
            await Dialog(new LoadProfileWindow(window, sample, Services.Engine.Targets.Count, sample.Targets.Count, offerKeep: true), "profile-load.png");

            await Dialog(new AlertsWindow(), "alerts.png");
            await Dialog(new SettingsWindow(), "settings.png");
            var neverPing = new SettingsWindow();
            await Dialog(neverPing, "settings-never-ping.png", () =>
            {
                neverPing.NeverPingBox.Text = "10.10.0.66        honeypot in the DMZ\n10.10.9.0/24      decoy network\n192.0.2.80        Backup site\n*.honeynet.example";
                neverPing.UpdateLayout();
                neverPing.NeverPingStatus.BringIntoView();
            });
            var neverPingTypo = new SettingsWindow();
            await Dialog(neverPingTypo, "settings-never-ping-problem.png", () =>
            {
                neverPingTypo.NeverPingBox.Text = "10.10.0.66        honeypot in the DMZ\n10.10.9.300       decoy network";
                neverPingTypo.UpdateLayout();
                neverPingTypo.NeverPingStatus.BringIntoView();
            });
            var bulk = new BulkAddWindow(2500);
            await Dialog(bulk, "bulk-add.png", () => bulk.HostList.Text = "# core\n10.0.0.1      Core switch A\n10.0.0.2      Core switch B\nedge-fw.example.net, Edge firewall\n\n# access switches, floor 1 to 3\n10.0.10.11-13\n\n# branch routers\n192.168.10.0/29");
            var discovery = new DiscoveryWindow(2500);
            await Dialog(discovery, "discovery.png", () => { discovery.RangeBox.Text = "10.10.0.0/26"; discovery.BeginScanForScreenshot(); }, 2600);
            Palette.Apply("Light");
            window.ShowSummary();
            await Task.Delay(1200);
            Shot(window, "summary-light.png");
            window.ShowTrace(lyon);
            await Task.Delay(1200);
            Shot(window, "trace-light.png");
            Palette.Apply("Dark");
            window.ShowSummary();
            double normalWidth = window.Width;
            window.Width = window.MinWidth;
            await Task.Delay(900);
            Shot(window, "summary-min-width.png");
            window.ShowTrace(lyon);
            await Task.Delay(900);
            Shot(window, "trace-min-width.png");
            window.ShowSummary();
            window.Width = normalWidth;

            // one folder at a time: a running one and one that has not been started
            window.OpenView(Services.Folders.FindByName("Branch offices"));
            await Task.Delay(900);
            Shot(window, "folder-dark.png");
            window.OpenView(Services.Folders.FindByName("Access switches"));
            await Task.Delay(900);
            Shot(window, "folder-paused-dark.png");
            window.Width = window.MinWidth;
            await Task.Delay(900);
            Shot(window, "folder-min-width.png");
            window.Width = normalWidth;
            window.OpenView(null);

            File.WriteAllLines(Path.Combine(folder, "folder-check.txt"), await window.CheckFolders(folder, name => Shot(window, name)));
            File.WriteAllLines(Path.Combine(folder, "never-ping-check.txt"), await window.CheckNeverPing(name => Shot(window, name)));
            File.WriteAllLines(Path.Combine(folder, "ports-check.txt"), await window.CheckPorts(name => Shot(window, name)));
            File.WriteAllLines(Path.Combine(folder, "save-check.txt"), await window.CheckSave(folder, name => Shot(window, name)));

            // Discover with another subnet than the computer's own, and two at once
            var other = new DiscoveryWindow(2500);
            var discoverLog = new List<string>();
            await Dialog(other, "discovery-other-subnets.png", () => { other.RangeBox.Text = "10.20.30.0/27, 172.16.8.10-40"; other.BeginScanForScreenshot(); }, 3200);
            discoverLog.Add((Services.Settings.RecentScans.FirstOrDefault() == "10.20.30.0/27, 172.16.8.10-40" ? "ok    " : "FAIL  ") + "a scan of two other subnets is remembered for next time (" + string.Join(" | ", Services.Settings.RecentScans) + ")");
            var again = new DiscoveryWindow(2500);
            discoverLog.Add((again.SubnetBox.Items.OfType<System.Windows.Controls.ComboBoxItem>().Any(i => (string)i.Tag == "10.20.30.0/27, 172.16.8.10-40") ? "ok    " : "FAIL  ") + "…and offered in the list of the Discover dialog");
            again.Close();
            File.WriteAllLines(Path.Combine(folder, "discover-check.txt"), discoverLog);
            await CheckProfiles(window, folder); // last: it replaces the targets, which would empty the graphs above
            Console.WriteLine("screenshots written to " + Path.GetFullPath(folder));
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(folder, "screenshot-error.txt"), ex.ToString());
        }
        window.ExitApplication();
    }
}
