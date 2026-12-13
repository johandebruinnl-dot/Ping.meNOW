using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;
using PingMeNow.Core.Storage;

namespace PingMeNow;

public partial class MainWindow
{
    /// <summary>
    /// Part of the UI check run (--demo --screenshots): works with folders through the same code the
    /// buttons, menus and drag-and-drop use, and reports what happened, one line per expectation.
    /// </summary>
    internal async Task<List<string>> CheckFolders(string directory, Action<string> shot)
    {
        var log = new List<string>();
        void Expect(bool ok, string what) => log.Add((ok ? "ok    " : "FAIL  ") + what);
        static long Samples(Target t) { lock (t.Sync) return t.Times.End; }

        var engine = Services.Engine;
        int devicesBefore = engine.Targets.Count, foldersBefore = Folders.FolderCount;
        var neverStarted = Folders.FindByName("Access switches");

        // ---- a new folder waits
        var folder = Folders.Create("Check switches", startsPaused: true);
        OpenView(folder);
        Expect(ReferenceEquals(_view, folder) && _rows.Count == 0 && EmptyState.Visibility == Visibility.Visible && ViewRunText.Text == "Start pinging",
            "a new folder opens empty, with a Start pinging button");
        await Task.Delay(400);
        shot("folder-empty.png");

        var added = AddTargets(Enumerable.Range(1, 40).Select(i => new ParsedTarget($"10.99.0.{i}", $"Check {i:00}")), 1000, finalHopOnly: true);
        RevealAdded(added, focus: true);
        await Task.Delay(1800);
        Expect(added.Count == 40 && added.All(t => t.Paused) && added.All(t => Samples(t) == 0), "40 devices added to it are not pinged: no packet, no sample");
        Expect(_rows.Count == 40 && _rows.Select(r => r.Target).SequenceEqual(added), "the table shows them in the order they were added");
        var focused = System.Windows.Input.FocusManager.GetFocusedElement(this) as DependencyObject;
        Expect(SummaryGrid.SelectedItems.Count == 40 && (ReferenceEquals(focused, SummaryGrid) || FindAncestor<DataGrid>(focused) == SummaryGrid),
            "the devices that were just added are selected and the table has the keyboard, so Delete takes a wrong list out again");
        Expect(AddHint.Text.Contains("Check switches"), "the address box says which folder it adds to");

        // ---- starting and pausing the folder
        SetFolderPaused(folder, false);
        await Task.Delay(2600);
        Expect(added.All(t => !t.Paused && Samples(t) > 0), "Start pinging: every device in the folder is measured");
        Expect(neverStarted is null || Folders.TargetsOf(neverStarted).All(t => t.Paused && Samples(t) == 0), "…while the other paused folder still sends nothing");
        Expect(ViewRunText.Text == "Pause", "the button now offers Pause");
        shot("folder-started.png");

        SetFolderPaused(folder, true);
        await Task.Delay(1400);
        var frozen = added.Select(Samples).ToList();
        await Task.Delay(2400);
        Expect(added.All(t => t.Paused) && added.Select(Samples).SequenceEqual(frozen), "Pause: nothing more is sent to the folder");

        // ---- arranging
        var third = added[2];
        MoveDevices(new List<Target> { third }, -1);
        Expect(ReferenceEquals(Folders.TargetsOf(folder)[1], third) && ReferenceEquals(_rows[1].Target, third), "Move up puts a device one place higher, in the folder and on screen");
        MoveDevicesToEdge(new List<Target> { added[39], added[38] }, top: true);
        var order = Folders.TargetsOf(folder);
        Expect(ReferenceEquals(order[0], added[38]) && ReferenceEquals(order[1], added[39]) && ReferenceEquals(_rows[0].Target, added[38]), "Move to the top moves a group and keeps its order");

        // the drop handler: where a drop lands, and what it does
        SummaryGrid.UpdateLayout();
        if (SummaryGrid.ItemContainerGenerator.ContainerFromIndex(3) is DataGridRow fourth)
        {
            double top = fourth.TranslatePoint(new Point(0, 0), SummaryGrid).Y;
            var lower = DropPlace(new Point(220, top + fourth.ActualHeight * 0.75));
            var upper = DropPlace(new Point(220, top + fourth.ActualHeight * 0.25));
            Expect(ReferenceEquals(lower.Folder, folder) && lower.Index == 4 && upper.Index == 3, $"a drop on the lower half of the fourth row lands below it, on the upper half above it (got {upper.Index}, {lower.Index})");
            var dragged = _rows[10].Target;
            MoveDevicesToFolder(new List<Target> { dragged }, lower.Folder!, lower.Index);
            Expect(ReferenceEquals(Folders.TargetsOf(folder)[4], dragged) && ReferenceEquals(_rows[4].Target, dragged) &&
                   SummaryGrid.SelectedItems.Count == 1 && ReferenceEquals((SummaryGrid.SelectedItem as SummaryRow)?.Target, dragged),
                "dropping a device there moves it and keeps it selected");
        }
        else Expect(false, "the fourth row is on screen");

        // sorted by a column: there is no order to arrange
        SummaryGrid.Items.SortDescriptions.Add(new SortDescription(nameof(SummaryRow.Name), ListSortDirection.Descending));
        var arranged = Folders.TargetsOf(folder).ToList();
        MoveDevices(new List<Target> { arranged[5] }, -1);
        Expect(Folders.TargetsOf(folder).SequenceEqual(arranged), "while the table is sorted by a column, Move up changes nothing");
        ClearSorting();
        Expect(!IsSorted && _rows.Select(r => r.Target).SequenceEqual(arranged), "leaving the sort brings back the arranged order");

        // ---- moving between folders
        var running = Folders.Folders.FirstOrDefault(f => !ReferenceEquals(f, folder) && Folders.RunningCount(f) > 0);
        if (running is not null)
        {
            var mover = arranged[20];
            long before = Samples(mover);
            MoveDevicesToFolder(new List<Target> { mover }, running);
            await Task.Delay(2200);
            Expect(ReferenceEquals(Folders.FolderOf(mover), running) && !mover.Paused && Samples(mover) > before, "a device moved to a folder that is running gets pinged");
            MoveDevicesToFolder(new List<Target> { mover }, folder);
            Expect(ReferenceEquals(Folders.FolderOf(mover), folder) && mover.Paused, "moved back to the paused folder, it waits again");
        }

        // ---- export, clear, import
        var exported = Folders.TargetsOf(folder).Select(t => t.Host).ToList();
        string path = Path.Combine(directory, "check-folder.xml");
        Profile.FromTargets(folder.Name, Folders.TargetsOf(folder), keepPaused: false).Save(path);

        Discard(Folders.Clear(folder));
        await Task.Delay(400);
        Expect(Folders.Contains(folder) && Folders.Count(folder) == 0 && engine.Targets.Count == devicesBefore && _rows.Count == 0,
            "Remove all devices empties the folder and stops monitoring them; the folder stays");

        Discard(Folders.Delete(folder));
        SyncRows();
        var imported = ApplyProfile(Profile.Load(path), replace: false);
        var back = Folders.FindByName("Check switches");
        Expect(imported.Added == exported.Count && back is not null && ReferenceEquals(_view, back) && Folders.TargetsOf(back).All(t => t.Paused),
            $"importing the exported file brings the folder back, waiting to be started (added {imported.Added} of {exported.Count})");
        Expect(back is not null && Folders.TargetsOf(back).Select(t => t.Host).SequenceEqual(exported), "…with its devices in the order they were arranged");
        await Task.Delay(1600);
        Expect(back is not null && Folders.TargetsOf(back).All(t => Samples(t) == 0), "nothing is sent to an imported folder until it is started");
        var twice = ApplyProfile(Profile.Load(path), replace: false);
        Expect(twice == (0, 0, 0) && Folders.FolderCount == foldersBefore + 1, "importing it a second time adds nothing: its devices are already monitored");

        // ---- an import never lands in a folder that is in use
        var busy = Folders.Folders.FirstOrDefault(f => Folders.RunningCount(f) > 0);
        if (busy is not null)
        {
            int busyCount = Folders.Count(busy);
            var colleague = new Profile { Name = busy.Name };
            colleague.Targets.Add(new TargetConfig { Host = "10.98.0.1", Label = "From a colleague", IntervalMs = 1000, FinalHopOnly = true });
            colleague.Targets.Add(new TargetConfig { Host = Folders.TargetsOf(busy)[0].Host, IntervalMs = 1000 }); // one they both have
            var mixed = ApplyProfile(colleague, replace: false);
            var arrived = engine.Find("10.98.0.1");
            var landed = arrived is null ? null : Folders.FolderOf(arrived);
            await Task.Delay(1600);
            Expect(mixed.Added == 1 && arrived is { Paused: true } && Samples(arrived) == 0 && landed is not null && !ReferenceEquals(landed, busy) &&
                   landed.Name == busy.Name + " (2)" && Folders.Count(busy) == busyCount,
                $"importing a file named like a folder that is running makes “{busy.Name} (2)”, which waits; the running folder is left alone");
            if (landed is not null) Discard(Folders.Delete(landed));
            SyncRows();
            await Task.Delay(300);
        }

        // ---- the toolbar button pauses everything, and resumes only what it paused
        var wasRunning = engine.Targets.Where(t => !t.Paused).ToHashSet();
        PauseEverything();
        Expect(engine.Targets.All(t => t.Paused), "Pause everything pauses every device");
        PauseAll_Click(this, new RoutedEventArgs());
        Expect(engine.Targets.Where(t => !t.Paused).ToHashSet().SetEquals(wasRunning) && wasRunning.Count > 0, "…and the next click resumes only what was running, not the paused folders");

        // ---- deleting a folder
        if (back is not null) Discard(Folders.Delete(back));
        SyncRows();
        await Task.Delay(400);
        Expect(engine.Targets.Count == devicesBefore && Folders.FolderCount == foldersBefore && _view is null, "deleting the folder removes its devices and returns to All devices");
        return log;
    }

    /// <summary>
    /// Part of the UI check run: puts hosts on the never-ping list the way the Settings dialog does and
    /// checks what the rest of the app then does with them.
    /// </summary>
    internal async Task<List<string>> CheckNeverPing(Action<string> shot)
    {
        var log = new List<string>();
        void Expect(bool ok, string what) => log.Add((ok ? "ok    " : "FAIL  ") + what);
        static long Samples(Target t) { lock (t.Sync) return t.Times.End; }

        var engine = Services.Engine;
        var backup = engine.Targets.First(t => t.Label == "Backup site");   // down, with an active alert
        var access = Folders.FindByName("Access switches")!;                // twelve paused devices in 10.10.1.0/24
        OpenView(null);
        Expect(Services.Prober is GuardedProber, "every probe of the app goes through the guard");
        Expect(Services.Alerts.IsActive(backup.Id) && !backup.Excluded, "before: Backup site is being pinged and its down alert is active");

        // ---- the Settings dialog: a line that is not understood is refused, a good list is put in force
        var settings = new Dialogs.SettingsWindow { Owner = this };
        settings.Show();
        settings.NeverPingBox.Text = "192.0.2.80      Backup site: a decoy from now on\n10.10.1.300";
        bool refusedTypo = !settings.TrySave();
        Expect(refusedTypo && Services.Settings.NeverPing.Count == 0 && ExclusionList.Current.IsEmpty && !backup.Excluded && settings.NeverPingStatus.Text.Contains("Line 2"),
            "Save refuses a list with a line that is not understood, says which line, and changes nothing");
        settings.NeverPingBox.Text = "192.0.2.80      Backup site: a decoy from now on\n10.10.1.0/24\n*.honeynet.example\n";
        bool saved = settings.TrySave();
        string notice = settings.NeverPingNotice ?? "";
        settings.Close();
        var list = ExclusionList.Current;
        Expect(saved && Services.Settings.NeverPing.Count == 3 && Services.Settings.NeverPing[0].Contains("a decoy from now on") && notice.Contains("13 monitored devices"),
            $"Save with a good list keeps it as typed, puts it in force and says how many monitored devices it covers (“{notice}”)");
        UpdateRows();
        UpdateStatusBar();
        await Task.Delay(600);
        long frozen = Samples(backup);
        await Task.Delay(3300); // longer than its interval
        Expect(list.EntryCount == 3 && backup.Excluded && Samples(backup) == frozen, "a device put on the list is no longer measured: not one more sample");
        UpdateRows();
        Expect(_rows.First(r => ReferenceEquals(r.Target, backup)).StatusText == "Excluded", "it stays in its folder, marked Excluded");
        Expect(!Services.Alerts.IsActive(backup.Id) && Services.Alerts.ActiveCount == 0, "its down alert is dropped instead of staying active for ever");
        Expect(Folders.TargetsOf(access).All(t => t.Excluded && Samples(t) == 0), "a subnet on the list covers a whole folder, paused devices included");
        Expect(StatusText.Text.Contains("13 excluded") || _notice.Length > 0, "the status line counts the excluded devices");
        shot("never-ping-excluded.png");
        ShowTrace(backup);
        await Task.Delay(900);
        shot("never-ping-route-page.png");
        ShowSummary();

        SetFolderPaused(access, false); // Start pinging
        await Task.Delay(1600);
        Expect(Folders.TargetsOf(access).All(t => !t.IsActive && Samples(t) == 0) && Folders.RunningCount(access) == 0,
            "Start pinging on a folder of listed devices sends nothing, and the folder does not count as running");
        SetFolderPaused(access, true);

        // ---- adding and importing
        var added = AddTargets(new[]
        {
            new ParsedTarget("10.10.1.200", "in the listed subnet"), new ParsedTarget("decoy7.honeynet.example", ""), new ParsedTarget("10.99.7.1", "not listed"),
        }, 1000, finalHopOnly: true);
        Expect(added.Count == 1 && added[0].Host == "10.99.7.1" && _refused.Count == 2 && engine.Find("10.10.1.200") is null && engine.Find("decoy7.honeynet.example") is null,
            "adding hosts that are on the list is refused; the one that is not is added");
        Expect(RefusedNote().Contains("never-ping list") && RefusedNote().Contains("10.10.1.200"), "…and the status line says which were refused, and why");
        Discard(added);

        var profile = new Profile { Name = "Check import" };
        profile.Targets.Add(new TargetConfig { Host = "10.10.1.201", Label = "listed", IntervalMs = 1000, FinalHopOnly = true });
        profile.Targets.Add(new TargetConfig { Host = "10.99.7.2", Label = "not listed", IntervalMs = 1000, FinalHopOnly = true });
        var imported = ApplyProfile(profile, replace: false);
        Expect(imported.Added == 1 && engine.Find("10.10.1.201") is null && engine.Find("10.99.7.2") is not null, "an imported folder leaves the listed host out");
        if (Folders.FindByName("Check import") is { } made) Discard(Folders.Delete(made));
        SyncRows();
        await Task.Delay(300);

        // ---- taking the entries off again
        Services.Settings.NeverPing = new List<string>();
        Services.ApplyExclusions();
        await Task.Delay(4200);
        Expect(!backup.Excluded && Samples(backup) > frozen, "taking a device off the list resumes it");
        Expect(Folders.TargetsOf(access).All(t => !t.Excluded && t.Paused && Samples(t) == 0), "…and the paused folder is simply paused again");
        OpenView(null);
        return log;
    }

    /// <summary>Part of the UI check run: port checks, added the way the right-click menu adds them.</summary>
    internal async Task<List<string>> CheckPorts(Action<string> shot)
    {
        var log = new List<string>();
        void Expect(bool ok, string what) => log.Add((ok ? "ok    " : "FAIL  ") + what);
        static long Samples(Target t) { lock (t.Sync) return t.Times.End; }
        SummaryRow Row(Target t) => _rows.First(r => ReferenceEquals(r.Target, t));

        var engine = Services.Engine;
        int devicesBefore = engine.Targets.Count;
        var portal = engine.Find("172.16.50.10:443");
        var sip = engine.Find("udp://203.0.113.20:5080");
        var gateway = engine.Targets.First(t => t.Label == "VoIP gateway");   // the ping of the host the SIP check is on
        OpenView(null);
        await Task.Delay(700);
        UpdateRows();
        Expect(portal is { IsPortCheck: true, Probe: ProbeKind.Tcp } && sip is { Probe: ProbeKind.Udp } && !ReferenceEquals(sip, gateway) && gateway.HostName == sip!.HostName,
            "a port check is a device of its own, next to the ping of the same host");
        if (portal is null || sip is null) return log;
        long portalBefore = Samples(portal), sipBefore = Samples(sip);
        Expect(Row(portal).HopsText == "tcp" && Row(portal).Address == "172.16.50.10:443" && Row(sip).HopsText == "udp" && Row(sip).Address == "203.0.113.20:5080",
            $"the table shows tcp or udp where a ping shows its hops, and the port with the address ({Row(portal).Address}, {Row(sip).Address})");
        Expect(Row(portal).StatusText == "OK" && Row(portal).AvgText != "–" && Row(sip).StatusText is "OK" or "Fair", $"an open port has a status and a latency like a ping ({Row(portal).StatusText}, {Row(portal).AvgText} ms)");

        // ---- "Add a port check for this host…" on a device
        var core = engine.Targets.First(t => t.Label == "Core switch A");
        var folder = Folders.FolderOf(core)!;
        OpenView(folder);
        var added = AddPortChecks(core, "22 udp/514 8443/tcp bogus");
        foreach (var t in added) t.IntervalMs = 500;
        var order = Folders.TargetsOf(folder);
        int at = order.ToList().IndexOf(core);
        Expect(added.Count == 3 && added.Select(t => t.Host).SequenceEqual(new[] { "10.10.0.1:22", "udp://10.10.0.1:514", "10.10.0.1:8443" }) &&
               ReferenceEquals(order[at + 1], added[0]) && ReferenceEquals(order[at + 3], added[2]) && added.All(t => t.Label.StartsWith("Core switch A")),
            "Add a port check puts each port right below the device, named after it");
        Expect(_notice.Contains("Not a port: bogus"), "…and says which word was not a port");
        var again = AddPortChecks(core, "22");
        Expect(again.Count == 0 && _notice.Contains("already being checked"), "a port that is already checked is not added twice");

        await Task.Delay(5200);
        UpdateRows();
        Expect(Row(added[0]).StatusText == "OK" && Row(added[0]).HopsText == "tcp", "the open port (22) shows OK");
        Expect(Row(added[2]).StatusText == "Closed" && (Row(added[2]).StatusTip ?? "").Contains("nothing is listening"), $"the port nothing listens on (8443) shows Closed, not Down ({Row(added[2]).StatusText})");
        Expect(Row(added[1]).StatusText == "No reply" && Row(added[1]).LossText == "–" && (Row(added[1]).StatusTip ?? "").Contains("not counted as loss"),
            $"the UDP port that stays silent (514) shows No reply, and no loss is counted ({Row(added[1]).StatusText}, loss {Row(added[1]).LossText})");
        Expect(Samples(portal) > portalBefore && Samples(sip) > sipBefore, "the other port checks keep being measured");
        shot("ports-in-folder.png");
        ShowTrace(added[0]);
        await Task.Delay(900);
        Expect(TraceModeButton.Visibility != Visibility.Visible && TraceSubtitle.Text.Contains("TCP port 22"), "the page of a port check says which port, and offers no route tracing");
        shot("ports-page.png");
        ShowSummary();

        // ---- typed into the address box
        var typedBefore = engine.Targets.ToHashSet();
        AddBox.Text = "10.10.0.2:22  udp://10.10.0.2:514";
        AddFromBox();
        var typed = engine.Targets.Where(t => !typedBefore.Contains(t)).ToList();
        Expect(typed.Select(t => t.Host).OrderBy(h => h).SequenceEqual(new[] { "10.10.0.2:22", "udp://10.10.0.2:514" }) && typed.All(t => t.IsPortCheck) && AddBox.Text.Length == 0,
            "typing host:port and udp://host:port in the address box adds a TCP and a UDP port check");
        Discard(typed);

        // ---- a UDP service that answered and then goes quiet
        if ((Services.Prober as GuardedProber)?.Inner is SimulatedProber network)
        {
            var behaviour = network.DefinePort("10.10.0.2", 5060, udp: true, PortState.Open, latencyMs: 18, jitterMs: 2);
            var coreB = engine.Targets.First(t => t.Label == "Core switch B");
            var sipCheck = AddPortChecks(coreB, "udp/5060").Single();
            sipCheck.IntervalMs = 500;
            await Task.Delay(2600);
            UpdateRows();
            Expect(Row(sipCheck).StatusText == "OK" && sipCheck.HasAnswered, "a UDP service that answers shows OK");
            behaviour.State = PortState.NoAnswer;
            await Task.Delay(7500);
            UpdateRows();
            Expect(Row(sipCheck).StatusText == "Down" && Services.Alerts.IsActive(sipCheck.Id) && (Row(sipCheck).StatusTip ?? "").Contains("gone silent"),
                $"when it stops answering it shows Down and raises the alert, instead of staying green ({Row(sipCheck).StatusText}, loss {Row(sipCheck).LossText})");
            added.Add(sipCheck);
        }
        else Expect(false, "the simulated network is reachable for the check");

        // ---- the never-ping list covers ports
        Services.Settings.NeverPing = new List<string> { "10.10.0.1" };
        Services.ApplyExclusions();
        var refused = AddPortChecks(core, "9999");
        await Task.Delay(1300);
        UpdateRows();
        Expect(refused.Count == 0 && _refused.Count == 1 && engine.Find("10.10.0.1:9999") is null && added.Take(3).All(t => t.Excluded) && Row(added[0]).StatusText == "Excluded",
            "with the host on the never-ping list, a new port check is refused and the existing ones are Excluded");
        Services.Settings.NeverPing = new List<string>();
        Services.ApplyExclusions();

        Discard(added);
        SyncRows();
        await Task.Delay(400);
        OpenView(null);
        Expect(engine.Targets.Count == devicesBefore, "removing the port checks leaves the device itself");
        return log;
    }
}
