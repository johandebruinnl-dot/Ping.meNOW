using System.Diagnostics;
using System.Xml.Linq;
using PingMeNow.Core.Model;
using PingMeNow.Core.Storage;

namespace PingMeNow.Harness;

/// <summary>Folders: organising devices, remembering that between runs, exchanging it as XML, and what a paused folder costs.</summary>
internal static partial class SelfTests
{
    private static void FolderTests()
    {
        var set = new FolderSet();
        var switches = set.Create("Switches", startsPaused: true);
        var servers = set.Create("  Servers \n", startsPaused: false);
        var third = set.Create("switches", startsPaused: true);
        Check(servers.Name == "Servers" && third.Name == "switches (2)", "folder names are tidied and made unique");
        Check(set.Folders.Select(f => f.Name).SequenceEqual(new[] { "Switches", "Servers", "switches (2)" }), "folders keep the order they were made in");
        Check(!set.Rename(third, "SERVERS") && !set.Rename(third, "   ") && set.Rename(third, "Firewalls") && ReferenceEquals(set.FindByName("firewalls"), third),
            "renaming refuses an empty name or one that is taken");

        var t = Enumerable.Range(1, 6).Select(i => new Target($"10.0.0.{i}")).ToArray();
        foreach (var x in t) set.Add(switches, x);
        string Order(DeviceFolder f) => string.Join(",", set.TargetsOf(f).Select(x => x.Host.Split('.')[3]));
        Check(Order(switches) == "1,2,3,4,5,6", "devices are listed in the order they were added");

        Check(set.MoveBy(new[] { t[2] }, -1) && Order(switches) == "1,3,2,4,5,6", "move up: one place higher");
        Check(!set.MoveBy(new[] { t[0] }, -1) && Order(switches) == "1,3,2,4,5,6", "the top device cannot move up");
        Check(set.MoveBy(new[] { t[3], t[4] }, +1) && Order(switches) == "1,3,2,6,4,5", "move down: a selected block moves as a whole");
        Check(!set.MoveBy(new[] { t[3], t[4] }, +1), "a block at the bottom cannot move down");

        Check(set.Move(new[] { t[4], t[0] }, switches, 0) && Order(switches) == "1,5,3,2,6,4", "move to the top keeps the order the devices had");
        Check(set.Move(new[] { t[0] }, switches, 3) && Order(switches) == "5,3,1,2,6,4", "dropping a device before the fourth line puts it right there");
        Check(!set.Move(new[] { t[0] }, switches, 2) && !set.Move(new[] { t[0] }, switches, 3) && Order(switches) == "5,3,1,2,6,4", "dropping a device on its own place changes nothing");

        Check(set.Move(new[] { t[5], t[1] }, servers, int.MaxValue) && Order(servers) == "2,6" && Order(switches) == "5,3,1,4", "devices move to another folder, in the order they were listed");
        Check(ReferenceEquals(set.FolderOf(t[5]), servers) && set.AllTargets().Count == 6, "a device is in exactly one folder");
        set.Add(servers, t[1]);
        Check(Order(servers) == "6,2" && set.AllTargets().Count == 6, "adding a device that is already there does not duplicate it");

        // running and paused
        Check(set.IsPaused(third) && !set.IsPaused(set.Create("Empty and ready", startsPaused: false)), "an empty folder is paused or not as it was made");
        Check(!set.IsPaused(switches) && set.RunningCount(switches) == 4, "a folder with running devices is not paused, whatever it was made as");
        set.SetPaused(switches, true);
        Check(set.IsPaused(switches) && set.RunningCount(switches) == 0 && set.TargetsOf(switches).All(x => x.Paused) && set.TargetsOf(servers).All(x => !x.Paused),
            "pausing a folder pauses its devices and no others");
        t[4].Paused = false;
        Check(!set.IsPaused(switches) && set.RunningCount(switches) == 1, "one device resumed on its own: the folder counts as partly running");
        set.SetPaused(switches, false);
        Check(set.RunningCount(switches) == 4 && !switches.StartsPaused, "starting the folder starts every device in it");

        // clearing and deleting
        var cleared = set.Clear(switches);
        Check(cleared.Count == 4 && set.Count(switches) == 0 && set.Contains(switches), "clearing a folder hands back its devices and keeps the folder");
        var deleted = set.Delete(servers);
        Check(deleted.Count == 2 && !set.Contains(servers) && set.AllTargets().Count == 0, "deleting a folder hands back its devices and removes it");
        Check(set.MoveFolder(third, 0) && set.Folders[0] == third && !set.MoveFolder(third, -5), "folders can be reordered");
        set.DeleteAll();
        Check(set.FolderCount == 0, "all folders can be removed at once");
    }

    private static void FolderStorageTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pingmenow-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // ---- a settings file from version 1.2: no folders at all
            string v1 = Path.Combine(dir, "v1.json");
            string Device(string host, string label, bool paused) =>
                $"{{\"Id\":\"{Guid.NewGuid()}\",\"Host\":\"{host}\",\"Label\":\"{label}\",\"IntervalMs\":1000,\"FinalHopOnly\":true,\"Paused\":{(paused ? "true" : "false")},\"PinnedHops\":[],\"Comments\":[]}}";
            File.WriteAllText(v1, "{\"FormatVersion\":1,\"Targets\":[" + Device("10.0.0.1", "A", false) + "," + Device("10.0.0.2", "B", true) + "," + Device("10.0.0.3", "C", false) +
                                  "],\"Alerts\":[],\"ProfileName\":\"Core switches\"}");
            var old = Workspace.Load(v1);
            var oldTargets = old.Targets.Select(c => c.ToTarget()).ToList();
            var migrated = old.BuildFolders(oldTargets);
            Check(migrated.FolderCount == 1 && migrated.Folders[0].Name == "Core switches" && migrated.TargetsOf(migrated.Folders[0]).Select(x => x.Host).SequenceEqual(new[] { "10.0.0.1", "10.0.0.2", "10.0.0.3" }),
                "a 1.2 settings file opens as one folder, named after the profile it held, in the same order");
            Check(!oldTargets[0].Paused && oldTargets[1].Paused && !oldTargets[2].Paused && !migrated.Folders[0].StartsPaused, "what was running keeps running and what was paused stays paused");

            File.WriteAllText(v1, "{\"FormatVersion\":1,\"Targets\":[" + Device("10.0.0.1", "A", true) + "],\"Alerts\":[],\"ProfileName\":\"\"}");
            old = Workspace.Load(v1);
            migrated = old.BuildFolders(old.Targets.Select(c => c.ToTarget()).ToList());
            Check(migrated.Folders.Single().Name == FolderSet.DefaultName && migrated.Folders[0].StartsPaused, "without a profile name the folder is called Devices; all paused means the folder waits");

            // ---- folders round-trip through the settings file
            var set = new FolderSet();
            var switches = set.Create("Switches", startsPaused: true);
            var empty = set.Create("Spare", startsPaused: true);
            var servers = set.Create("Servers", startsPaused: false);
            var a = new Target("10.1.0.1") { Label = "sw-a", Paused = true };
            var b = new Target("10.1.0.2") { Label = "sw-b", Paused = true };
            var c = new Target("10.2.0.1") { Label = "srv", IntervalMs = 5000 };
            set.Add(switches, a);
            set.Add(switches, b);
            set.Add(servers, c);
            set.MoveBy(new[] { b }, -1);

            var ws = new Workspace { SelectedFolder = servers.Id };
            ws.Capture(set);
            string v2 = Path.Combine(dir, "v2.json");
            ws.Save(v2);
            var loaded = Workspace.Load(v2);
            var targets = loaded.Targets.Select(x => x.ToTarget()).ToList();
            var rebuilt = loaded.BuildFolders(targets);
            Check(rebuilt.Folders.Select(f => f.Name).SequenceEqual(new[] { "Switches", "Spare", "Servers" }) && rebuilt.Folders.Select(f => f.Id).SequenceEqual(new[] { switches.Id, empty.Id, servers.Id }),
                "folders come back in order, the empty one included");
            Check(rebuilt.TargetsOf(rebuilt.Folders[0]).Select(x => x.Label).SequenceEqual(new[] { "sw-b", "sw-a" }) && rebuilt.TargetsOf(rebuilt.Folders[2]).Single().Label == "srv",
                "each folder has its devices in the arranged order");
            Check(rebuilt.IsPaused(rebuilt.Folders[0]) && rebuilt.IsPaused(rebuilt.Folders[1]) && !rebuilt.IsPaused(rebuilt.Folders[2]) && loaded.SelectedFolder == servers.Id,
                "which folders were paused, and which one was open, is remembered");

            loaded.Targets[2].FolderId = Guid.NewGuid(); // a device pointing at a folder that no longer exists
            var healed = loaded.BuildFolders(loaded.Targets.Select(x => x.ToTarget()).ToList());
            Check(healed.AllTargets().Count == 3 && healed.FindByName(FolderSet.DefaultName) is { } fallback && healed.Count(fallback) == 1, "a device without a valid folder lands in Devices rather than getting lost");

            File.WriteAllText(v2, File.ReadAllText(v2).Replace("\"FormatVersion\": 2", "\"FormatVersion\": 9,\n  \"SomethingFromTheFuture\": { \"x\": 1 }"));
            Check(Workspace.Load(v2).Folders.Count == 3, "a file with fields this version does not know still loads");

            // ---- one folder as XML: the plain format every version reads
            var single = Profile.FromTargets("Switches", set.TargetsOf(switches), keepPaused: false);
            string singleXml = single.ToXml().ToString();
            Check(!singleXml.Contains("<Folder") && !singleXml.Contains("paused") && single.ToXml().Root!.Attribute("version")!.Value == "1",
                "an exported folder is a plain device list, without paused marks");
            var singleBack = Profile.FromXml(XDocument.Parse(singleXml), "fallback");
            Check(singleBack.Name == "Switches" && singleBack.FolderNames().Count == 0 && singleBack.Targets.Select(x => x.Label).SequenceEqual(new[] { "sw-b", "sw-a" }),
                "…and reads back as a profile named after the folder, in the arranged order");

            // ---- all folders as XML
            var everything = Profile.FromFolders("Site A", set);
            var doc = everything.ToXml();
            string path = Path.Combine(dir, "site-a.xml");
            everything.Save(path);
            var back = Profile.Load(path);
            Check(doc.Root!.Elements("Folder").Select(e => e.Attribute("name")!.Value).SequenceEqual(new[] { "Switches", "Spare", "Servers" }) && doc.Root.Attribute("version")!.Value == "2",
                "a profile of all folders wraps each folder's devices in a Folder element");
            Check(back.FolderNames().SequenceEqual(new[] { "Switches", "Spare", "Servers" }) &&
                  back.Targets.Select(x => x.FolderName + "/" + x.Label).SequenceEqual(new[] { "Switches/sw-b", "Switches/sw-a", "Servers/srv" }) &&
                  back.Targets[0].Paused && !back.Targets[2].Paused && back.Targets[2].IntervalMs == 5000,
                "folders, order, settings and paused state survive the file");
            Check(doc.Root.Descendants().Count(e => e.Name.LocalName == "Target") == 3, "versions before 1.3 look for Target elements at any depth, so they read the same file as one list");

            var selection = Profile.FromFolders("Some", set, new[] { c });
            Check(selection.FolderNames().SequenceEqual(new[] { "Servers" }) && selection.Targets.Single().Host == "10.2.0.1", "a profile of selected devices holds only their folders");

            var attribute = Profile.FromXml(XDocument.Parse("<DeviceProfile name=\"x\"><Target host=\"10.9.0.1\" folder=\" Edge \"/><Target host=\"10.9.0.2\"/></DeviceProfile>"), "f");
            Check(attribute.Targets[0].FolderName == "Edge" && attribute.Targets[1].FolderName == "" && attribute.FolderNames().SequenceEqual(new[] { "Edge" }),
                "a hand-written file may also name the folder on the device itself");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    private static async Task EngineFolderTests()
    {
        var (engine, net) = NewEngine();
        using var _ = engine;
        var set = new FolderSet();
        var folders = new List<DeviceFolder>();
        for (int f = 0; f < 5; f++)
        {
            var folder = set.Create($"Folder {f + 1}", startsPaused: true);
            folders.Add(folder);
            for (int i = 1; i <= 100; i++)
            {
                string host = $"10.{50 + f}.0.{i}";
                net.Define(host, routers: 1, baseLatencyMs: 2, jitterMs: 0).TimeScale = 0.2;
                var t = new Target(host) { IntervalMs = 1000, FinalHopOnly = true, Paused = set.IsPaused(folder) };
                set.Add(folder, t);
                engine.Add(t);
            }
        }
        long Cycles(DeviceFolder f) => set.TargetsOf(f).Sum(t => Locked(t, () => t.Times.End));

        await Task.Delay(1500); // let the 500 measuring loops start up; only the waiting is measured
        var process = Process.GetCurrentProcess();
        process.Refresh();
        var cpuBefore = process.TotalProcessorTime;
        await Task.Delay(3000);
        process.Refresh();
        double cpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
        Check(engine.PacketsSent == 0 && folders.All(f => Cycles(f) == 0), "500 devices in 5 folders that were never started: not one packet");
        Check(cpuMs < 150, $"…and waiting costs next to no processor time ({cpuMs:0} ms of CPU in 3 s)");

        var started = folders[1];
        set.SetPaused(started, false);
        Check(await WaitFor(() => set.TargetsOf(started).All(t => Locked(t, () => t.Times.End) >= 2), 8000), "starting one folder measures its 100 devices");
        Check(folders.Where(f => f != started).All(f => Cycles(f) == 0), "the other four folders still send nothing");
        long sent = engine.PacketsSent, cycles = Cycles(started);
        Check(sent > 0 && Math.Abs(sent - cycles) <= 100, $"packets went to that folder only ({sent} packets for {cycles} measurements)");

        var first = set.TargetsOf(started).Select(t => Locked(t, () => t.Times.Get(0))).ToList();
        double spreadMs = (first.Max() - first.Min()) / (double)TimeSpan.TicksPerMillisecond;
        Check(spreadMs > 250, $"the first packets after Start are spread out instead of fired in one burst (over {spreadMs:0} ms)");

        set.SetPaused(started, true);
        await Task.Delay(700);
        long frozen = Cycles(started);
        await Task.Delay(1500);
        Check(Cycles(started) == frozen, "pausing the folder stops it again");
    }
}
