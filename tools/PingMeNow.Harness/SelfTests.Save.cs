using System.Net;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;
using PingMeNow.Core.Storage;

namespace PingMeNow.Harness;

/// <summary>A folder and its XML file: knowing when they differ; and scanning several subnets with Discover.</summary>
internal static partial class SelfTests
{
    private static void FolderFileTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pingmenow-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var set = new FolderSet();
            var folder = set.Create("Switches", startsPaused: true);
            var a = new Target("10.1.0.1") { Label = "sw-a" };
            var b = new Target("10.1.0.2") { Label = "sw-b", IntervalMs = 5000 };
            var c = new Target("10.1.0.3:22") { Label = "sw-c ssh" };
            foreach (var t in new[] { a, b, c }) set.Add(folder, t);

            Check(folder.File.Length == 0 && !set.HasUnsavedChanges(folder), "a folder without a file has nothing to be out of step with");

            string path = Path.Combine(dir, "Switches.xml");
            Profile.FromTargets(folder.Name, set.TargetsOf(folder), keepPaused: false).Save(path);
            set.SetFile(folder, path);
            Check(folder.File == path && !set.HasUnsavedChanges(folder), "right after saving, folder and file are the same");

            a.Label = "core switch A";
            Check(set.HasUnsavedChanges(folder), "renaming a device is a change that is not in the file");
            a.Label = "sw-a";
            Check(!set.HasUnsavedChanges(folder), "…and naming it back is no change after all");
            set.MoveBy(new[] { c }, -1);
            Check(set.HasUnsavedChanges(folder), "so is rearranging");
            set.MoveBy(new[] { c }, +1);
            b.IntervalMs = 1000;
            Check(set.HasUnsavedChanges(folder), "so is another interval");
            b.IntervalMs = 5000;
            a.FinalHopOnly = true;
            Check(set.HasUnsavedChanges(folder), "so is switching between trace and ping-only");
            a.FinalHopOnly = false;
            a.Paused = true;
            Check(!set.HasUnsavedChanges(folder), "pausing is not: the file does not hold it");
            a.Paused = false;
            set.Rename(folder, "Core switches");
            Check(set.HasUnsavedChanges(folder), "renaming the folder is a change");
            set.Rename(folder, "Switches");
            var d = new Target("10.1.0.4");
            set.Add(folder, d);
            Check(set.HasUnsavedChanges(folder), "adding a device is a change");
            set.Remove(d);
            Check(!set.HasUnsavedChanges(folder), "the file is read from disk only when asked: the comparison is with what was saved");

            // what a file holds has the same fingerprint as the folder made from it
            var loaded = Profile.Load(path);
            Check(loaded.SourcePath == Path.GetFullPath(path) && loaded.Signature() == set.Signature(folder), "a file knows where it was read from, and matches the folder it was written from");
            a.Label = "renamed since";
            set.RestoreFile(folder, path, loaded.Signature());
            Check(set.HasUnsavedChanges(folder), "a folder that is tied to a file it differs from shows unsaved changes");

            // remembered in the settings
            var ws = new Workspace();
            ws.Capture(set);
            string settings = Path.Combine(dir, "workspace.json");
            ws.Save(settings);
            var again = Workspace.Load(settings);
            var rebuilt = again.BuildFolders(again.Targets.Select(t => t.ToTarget()).ToList());
            var same = rebuilt.Folders.Single();
            Check(same.File == path && rebuilt.HasUnsavedChanges(same), "the folder's file, and that it has unsaved changes, survive a restart");
            rebuilt.TargetsOf(same)[0].Label = "sw-a";
            Check(!rebuilt.HasUnsavedChanges(same), "…and so does the knowledge of what the file holds");
            rebuilt.SetFile(same, "");
            Check(same.File.Length == 0 && !rebuilt.HasUnsavedChanges(same), "a folder can be untied from its file");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    private static void ScanRangeTests()
    {
        Check(TargetParser.TryExpandRanges("192.168.1.0/24", out var one, out var r1, out _) && one.Count == 254 && r1.Count == 1, "one subnet, as before");
        Check(TargetParser.TryExpandRanges("192.168.1.0/24, 10.20.30.0/24", out var two, out var r2, out _) && two.Count == 508 && r2.SequenceEqual(new[] { "192.168.1.0/24", "10.20.30.0/24" }) &&
              two[0].ToString() == "192.168.1.1" && two[254].ToString() == "10.20.30.1",
            "two subnets in one scan, one of them not the computer's own (508 addresses)");
        Check(TargetParser.TryExpandRanges("10.0.5.10-80; 172.16.8.0/28\n10.0.5.70-90", out var mixed, out var r3, out _) && mixed.Count == 71 + 14 + 10 && r3.Count == 3,
            $"ranges and subnets mixed, separated by semicolons or line breaks; addresses named twice are scanned once ({mixed.Count})");
        Check(!TargetParser.TryExpandRanges("192.168.1.0/24, 10.20.30.0/33", out _, out _, out string e1) && e1.Contains("10.20.30.0/33"), "a part that is not a subnet is named in the message");
        Check(!TargetParser.TryExpandRanges("", out _, out _, out string e2) && e2.Length > 0 && !TargetParser.TryExpandRanges(" , ", out _, out _, out _), "nothing typed gives a hint, not a scan");
        Check(!TargetParser.TryExpandRanges("10.0.0.0/20, 10.1.0.0/20, 10.2.0.0/20", out _, out _, out string e3) && e3.Contains("8192"), "more than 8192 addresses in one scan is refused");
        Check(TargetParser.TryExpandRanges("10.0.0.0/20, 10.1.0.0/20", out var big, out _, out _) && big.Count == 8188, "two /20 subnets fit");

        // hardware addresses are only asked for on the computer's own network
        var own = NetworkDiscovery.LocalAddresses().Select(a => a.Address).FirstOrDefault(a => !a.ToString().StartsWith("169.254."));
        Check(!NetworkDiscovery.IsOnLocalSubnet(IPAddress.Parse("203.0.113.9")) && !NetworkDiscovery.IsOnLocalSubnet(IPAddress.Loopback) && (own is null || NetworkDiscovery.IsOnLocalSubnet(own)),
            "an address on the computer's own network is told apart from one behind a router");

        var ws = new Workspace();
        ws.Settings.RecentScans.Add("10.20.30.0/24");
        string dir = Path.Combine(Path.GetTempPath(), "pingmenow-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            ws.Save(Path.Combine(dir, "w.json"));
            Check(Workspace.Load(Path.Combine(dir, "w.json")).Settings.RecentScans.SequenceEqual(new[] { "10.20.30.0/24" }), "subnets that were scanned are remembered with the settings");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }
}
