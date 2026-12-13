using PingMeNow.Core;
using PingMeNow.Core.Alerts;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;
using PingMeNow.Core.Storage;

namespace PingMeNow.Harness;

internal static partial class SelfTests
{
    static partial void RunExtraSections()
    {
        Section("target parser", ParserTests);
        Section("alert conditions", AlertConditionTests);
        Section("export", ExportTests);
        Section("workspace and history files", StorageTests);
        Section("device profiles (XML)", ProfileTests);
        Section("alert rules limited to certain devices", AlertScopeTests);
        Section("settings from the earlier name", LegacyDataTests);
    }

    private static void ParserTests()
    {
        var rejected = new List<string>();
        var list = TargetParser.ParseList("1.1.1.1, google.com;core-sw1  https://example.org/path?x=1 [2606:4700:4700::1111]:443 host.local:8080 bad_host! 1.1.1.1", rejected);
        Check(list.Select(x => x.Host).SequenceEqual(new[] { "1.1.1.1", "google.com", "core-sw1", "example.org", "[2606:4700:4700::1111]:443", "host.local:8080" }),
            "quick-add list: separators, URLs, IPv6 brackets, duplicates; a port that is given is kept, as a check of that port (" + string.Join(" ", list.Select(x => x.Host)) + ")");
        Check(rejected.SequenceEqual(new[] { "bad_host!" }), "invalid entries are reported, not added");

        rejected.Clear();
        var lines = TargetParser.ParseLines("# core\n10.0.0.1, Core switch A\n10.0.0.2\tCore switch B\nedge-fw Edge firewall\n\n192.168.5.8/30\n10.9.9.250-252", rejected);
        Check(lines.Count == 3 + 2 + 3 && rejected.Count == 0, $"bulk lines with labels, a CIDR block and a range ({lines.Count} targets)");
        Check(lines[0] == new ParsedTarget("10.0.0.1", "Core switch A") && lines[1].Label == "Core switch B" && lines[2] == new ParsedTarget("edge-fw", "Edge firewall"), "labels are split from hosts");
        Check(lines[3].Host == "192.168.5.9" && lines[4].Host == "192.168.5.10" && lines[7].Host == "10.9.9.252", "CIDR skips network and broadcast; short range form works");

        Check(TargetParser.TryExpandRange("192.168.1.0/24", out var a24, out _) && a24.Count == 254 && a24[0].ToString() == "192.168.1.1", "/24 expands to 254 hosts");
        Check(TargetParser.TryExpandRange("10.0.0.5/32", out var a32, out _) && a32.Count == 1, "/32 is a single host");
        Check(!TargetParser.TryExpandRange("10.0.0.0/8", out _, out string err) && err.Length > 0, "oversized ranges are refused with a message");
        Check(!TargetParser.TryExpandRange("10.0.0.9-10.0.0.1", out _, out _), "reversed ranges are refused");
    }

    private static Target TargetWithFinal(params float[] values)
    {
        var t = new Target("10.0.0.1");
        long t0 = DateTime.UtcNow.Ticks - values.Length * TimeSpan.TicksPerSecond;
        for (int i = 0; i < values.Length; i++) { t.Times.Append(t0 + i * TimeSpan.TicksPerSecond); t.Final.Append(values[i]); }
        return t;
    }

    private static void AlertConditionTests()
    {
        float L = float.NaN;
        var down = new AlertRule { Condition = AlertCondition.Down, Count = 3 };
        Check(AlertManager.Evaluate(down, TargetWithFinal(5, L, L, L), out _) == true, "down: three losses in a row");
        Check(AlertManager.Evaluate(down, TargetWithFinal(L, L, 5, L), out _) == false, "down: a reply in between resets it");
        Check(AlertManager.Evaluate(down, TargetWithFinal(L, L), out _) is null, "down: too few samples gives no verdict");
        Check(AlertManager.Evaluate(down, TargetWithFinal(5, L, L, L, Sample.Pending), out _) == true, "unfinished samples are skipped");

        var latency = new AlertRule { Condition = AlertCondition.LatencyOver, Threshold = 100, Samples = 5, Count = 3 };
        Check(AlertManager.Evaluate(latency, TargetWithFinal(10, 150, 20, 200, 300), out string d) == true && d.Contains("3 of the last 5"), "latency: 3 of 5 over the threshold");
        Check(AlertManager.Evaluate(latency, TargetWithFinal(10, 150, 20, 30, 300), out _) == false, "latency: 2 of 5 is not enough");
        Check(AlertManager.Evaluate(latency, TargetWithFinal(10, L, 20, L, 300), out _) == true, "latency: lost packets count as slow");

        var loss = new AlertRule { Condition = AlertCondition.PacketLossOver, Threshold = 40, Samples = 5 };
        Check(AlertManager.Evaluate(loss, TargetWithFinal(1, L, 1, L, 1), out _) == true, "loss: 40% meets a 40% threshold");
        Check(AlertManager.Evaluate(loss, TargetWithFinal(1, 1, 1, L, 1), out _) == false, "loss: 20% does not");

        var jitter = new AlertRule { Condition = AlertCondition.JitterOver, Threshold = 20, Samples = 4 };
        Check(AlertManager.Evaluate(jitter, TargetWithFinal(10, 60, 10, 60), out _) == true, "jitter: 50 ms swings");
        Check(AlertManager.Evaluate(jitter, TargetWithFinal(10, 12, 11, 12), out _) == false, "jitter: steady link");

        var mos = new AlertRule { Condition = AlertCondition.MosBelow, Threshold = 3.5, Samples = 4 };
        Check(AlertManager.Evaluate(mos, TargetWithFinal(20, 21, 20, 22), out _) == false, "MOS: clean link stays above 3.5");
        Check(AlertManager.Evaluate(mos, TargetWithFinal(400, L, 450, L), out _) == true, "MOS: slow lossy link falls below 3.5");
    }

    private static void ExportTests()
    {
        var t = new Target("10.0.0.9") { Label = "Core, \"A\"" };
        long t0 = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc).Ticks;
        lock (t.Sync)
        {
            t.Hops.Add(new HopData(1, 0));
            t.Hops.Add(new HopData(2, 0));
            for (int i = 0; i < 3; i++)
            {
                t.Times.Append(t0 + i * TimeSpan.TicksPerSecond);
                t.Hops[0].Samples.Append(1 + i);
                t.Hops[1].Samples.Append(i == 1 ? Sample.Lost : 10 + i);
                t.Final.Append(i == 1 ? Sample.Lost : 10 + i);
            }
        }
        typeof(Target).GetProperty(nameof(Target.DestinationHop))!.SetValue(t, 2);

        var w = new StringWriter();
        Exporter.WriteSamplesCsv(w, t, 0, long.MaxValue, CsvLayout.RowPerSample, includeTimes: true);
        var rows = w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(r => r.TrimEnd('\r')).ToArray();
        Check(rows.Length == 4 && rows[0].StartsWith("Time,Hop 1,Hop 2,"), "row-per-sample CSV: header plus one row per sample");
        Check(rows[2].EndsWith(",2,lost,lost") && rows[3].EndsWith(",3,12,12"), "values and lost packets are written (" + rows[2] + ")");

        w = new StringWriter();
        Exporter.WriteSamplesCsv(w, t, 0, long.MaxValue, CsvLayout.RowPerHop, includeTimes: false);
        rows = w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(r => r.TrimEnd('\r')).ToArray();
        Check(rows.Length == 3 && rows[0] == "Hop 1,1,2,3" && rows[1] == "Hop 2,10,lost,12", "row-per-hop CSV");

        w = new StringWriter();
        Exporter.WriteSummaryCsv(w, new[] { t }, 0, long.MaxValue);
        rows = w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(r => r.TrimEnd('\r')).ToArray();
        Check(rows.Length == 2 && rows[1].StartsWith("\"Core, \"\"A\"\"\",10.0.0.9,,2,3,1,33.3,10,11,12,12,"), "summary CSV quotes names and reports statistics (" + rows[1] + ")");

        string report = Exporter.TraceReport(t, 0, long.MaxValue);
        Check(report.Contains("trace to Core") && report.Contains("33.3% loss") && report.Split('\n').Length > 6, "text report is produced");
    }

    private static void LegacyDataTests()
    {
        string program = Path.Combine(Path.GetTempPath(), "pingmenow-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(program);
        try
        {
            Directory.CreateDirectory(Path.Combine(program, "data")); // an unrelated folder with a common name is not picked up
            Check(AppInfo.PortableDataDirectory(program) is null, "a program folder without a PingMeNow-data folder uses the user's profile as before");
            Directory.CreateDirectory(Path.Combine(program, AppInfo.PortableFolderName));
            Check(string.Equals(AppInfo.PortableDataDirectory(program), Path.Combine(program, "PingMeNow-data"), StringComparison.OrdinalIgnoreCase),
                "a PingMeNow-data folder next to the program keeps the settings there (portable copy, build from source)");
        }
        finally
        {
            try { Directory.Delete(program, true); } catch (Exception) { }
        }

        string root = Path.Combine(Path.GetTempPath(), "pingmenow-legacy-" + Guid.NewGuid().ToString("N"));
        string old = Path.Combine(root, AppInfo.Legacy.DataFolderName), fresh = Path.Combine(root, AppInfo.DataFolderName);
        string? savedNew = Environment.GetEnvironmentVariable(AppInfo.DataEnvironmentVariable), savedOld = Environment.GetEnvironmentVariable(AppInfo.Legacy.DataEnvironmentVariable);
        try
        {
            Directory.CreateDirectory(Path.Combine(old, "Profiles"));
            File.WriteAllText(Path.Combine(old, "workspace.json"), "{ \"FormatVersion\": 1 }");
            File.WriteAllBytes(Path.Combine(old, "history.bin"), new byte[] { 1, 2, 3, 4 });
            File.WriteAllText(Path.Combine(old, "alerts.csv"), "Time,Event");
            File.WriteAllText(Path.Combine(old, "Profiles", "Core switches.xml"), "<DeviceProfile/>");
            File.WriteAllText(Path.Combine(old, "workspace.json.tmp"), "half-written");

            Check(AppInfo.MigrateLegacyData(old, fresh), "settings of the earlier name are copied on first use");
            Check(File.ReadAllText(Path.Combine(fresh, "workspace.json")).Contains("FormatVersion") && File.ReadAllBytes(Path.Combine(fresh, "history.bin")).Length == 4
                  && File.Exists(Path.Combine(fresh, "alerts.csv")) && File.Exists(Path.Combine(fresh, "Profiles", "Core switches.xml")), "workspace, history, alert log and saved profiles all arrive");
            Check(!File.Exists(Path.Combine(fresh, "workspace.json.tmp")) && !Directory.Exists(fresh + ".migrating"), "temporary files are left behind and no staging folder remains");
            Check(Directory.GetFiles(old, "*", SearchOption.AllDirectories).Length == 5, "the old folder is untouched");

            File.WriteAllText(Path.Combine(fresh, "workspace.json"), "newer");
            Check(!AppInfo.MigrateLegacyData(old, fresh) && File.ReadAllText(Path.Combine(fresh, "workspace.json")) == "newer", "it happens once: existing new settings are never overwritten");
            Check(!AppInfo.MigrateLegacyData(Path.Combine(root, "missing"), Path.Combine(root, "other")) && !Directory.Exists(Path.Combine(root, "other")), "nothing happens when there are no old settings");

            // which folder the app uses
            string a = Path.Combine(root, "by-new-variable"), b = Path.Combine(root, "by-old-variable");
            Environment.SetEnvironmentVariable(AppInfo.DataEnvironmentVariable, null);
            Environment.SetEnvironmentVariable(AppInfo.Legacy.DataEnvironmentVariable, b);
            Check(AppInfo.DataDirectory == b, "the earlier environment variable still chooses the data folder");
            Environment.SetEnvironmentVariable(AppInfo.DataEnvironmentVariable, a);
            Check(AppInfo.DataDirectory == a, "the new environment variable wins when both are set");
            Check(!AppInfo.ProductName.Contains(AppInfo.Legacy.DataFolderName) && AppInfo.DataFolderName.All(char.IsLetterOrDigit), "folder names never come from the display name");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppInfo.DataEnvironmentVariable, savedNew);
            Environment.SetEnvironmentVariable(AppInfo.Legacy.DataEnvironmentVariable, savedOld);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void AlertScopeTests()
    {
        var rule = new AlertRule { Condition = AlertCondition.Down, Count = 3, TargetHosts = { "10.0.0.1", "Edge-FW.example.net" } };
        var first = new Target("10.0.0.1");
        var again = new Target("10.0.0.1"); // the same device after a profile switch: a new object with a new id
        Check(first.Id != again.Id && rule.AppliesTo(first.Host) && rule.AppliesTo(again.Host), "a rule still covers a device that was removed and added again");
        Check(rule.AppliesTo("edge-fw.example.net") && !rule.AppliesTo("10.0.0.2"), "host names match without regard to case; other devices are not covered");
        Check(new AlertRule().AppliesTo("anything"), "a rule without a list covers every device");
        Check(rule.Clone().TargetHosts.SequenceEqual(rule.TargetHosts) && !ReferenceEquals(rule.Clone().TargetHosts, rule.TargetHosts), "duplicating a rule copies its device list");

        // a workspace written by version 1.0, where the scope was a list of internal ids
        string dir = Path.Combine(Path.GetTempPath(), "pingmenow-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            string json = $$"""
                {
                  "FormatVersion": 1,
                  "Targets": [
                    { "Id": "{{a}}", "Host": "10.0.0.1", "Label": "Core A", "IntervalMs": 2500 },
                    { "Id": "{{b}}", "Host": "10.0.0.2", "Label": "Core B", "IntervalMs": 2500 }
                  ],
                  "Alerts": [
                    { "Name": "Only B", "Enabled": true, "Condition": "Down", "Count": 5, "Samples": 5, "TargetIds": ["{{b}}"] },
                    { "Name": "Everything", "Enabled": true, "Condition": "Down", "Count": 5, "Samples": 5, "TargetIds": [] },
                    { "Name": "Gone", "Enabled": true, "Condition": "Down", "Count": 5, "Samples": 5, "TargetIds": ["{{Guid.NewGuid()}}"] }
                  ]
                }
                """;
            string path = Path.Combine(dir, "workspace.json");
            File.WriteAllText(path, json);
            var ws = Workspace.Load(path);
            Check(ws.Targets.Count == 2 && ws.Alerts.Count == 3 && ws.ProfileName == "", "a version 1.0 workspace loads");
            Check(ws.Alerts[0].TargetHosts.SequenceEqual(new[] { "10.0.0.2" }) && ws.Alerts[0].Enabled, "its device-specific rule now names the device by host");
            Check(ws.Alerts[1].TargetHosts.Count == 0 && ws.Alerts[1].Enabled, "a rule for every device stays that way");
            Check(ws.Alerts[2].TargetHosts.Count == 0 && !ws.Alerts[2].Enabled, "a rule whose devices no longer exist is switched off rather than widened to everything");
            ws.Save(path);
            string saved = File.ReadAllText(path);
            Check(!saved.Contains("TargetIds") && saved.Contains("TargetHosts"), "saving writes the new form only");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void ProfileTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pingmenow-profiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string? previousData = Environment.GetEnvironmentVariable("PINGMENOW_DATA");
        try
        {
            // ---- round trip
            var a = new Target("10.0.0.1") { Label = "Core switch \"A\" & <uplink>", IntervalMs = 2500, FinalHopOnly = true };
            var b = new Target("edge-fw.example.net") { Label = "", IntervalMs = 500 };
            var c = new Target("2606:4700:4700::1111") { Label = "Résolveur DNS", IntervalMs = 60000, Paused = true };
            var profile = Profile.FromTargets("  Core switches  ", new[] { a, b, c });
            string path = Path.Combine(dir, "core.xml");
            profile.Save(path);
            string xml = File.ReadAllText(path);
            Check(xml.StartsWith("<?xml") && xml.Contains("<DeviceProfile") && !xml.Contains("<PingMeNow") && xml.Contains("host=\"10.0.0.1\"") && xml.Contains("mode=\"ping\""), "the file is plain, readable XML whose format does not depend on the product name");

            var loaded = Profile.Load(path);
            Check(loaded.Name == "Core switches" && loaded.Targets.Count == 3 && loaded.Skipped.Count == 0, "name and all three devices come back");
            Check(loaded.Targets[0] is { Host: "10.0.0.1", Label: "Core switch \"A\" & <uplink>", IntervalMs: 2500, FinalHopOnly: true, Paused: false }, "label with special characters, interval and ping-only mode survive");
            Check(loaded.Targets[1] is { Host: "edge-fw.example.net", Label: "", IntervalMs: 500, FinalHopOnly: false }, "trace mode and a sub-second interval survive");
            Check(loaded.Targets[2] is { Host: "2606:4700:4700::1111", Label: "Résolveur DNS", IntervalMs: 60000, Paused: true }, "IPv6 address, accented name and paused state survive");
            Check(loaded.Targets.Select(t => t.Id).Distinct().Count() == 3 && loaded.Targets.All(t => t.Id != a.Id), "loaded devices get fresh identities (no clash on the receiving PC)");

            // ---- a file written by hand
            string handPath = Path.Combine(dir, "hand.xml");
            File.WriteAllText(handPath, """
                <oldnameprofile Name="Branch offices">
                  <Targets>
                    <Target host="10.20.0.1" name="Rotterdam" />
                    <target Host="https://10.30.0.1:8443/login" intervalMs="1000" mode="PING" />
                    <Target host="10.20.0.1" name="duplicate" />
                    <Target host="not a host!" />
                    <Target host="" />
                    <Target intervalSeconds="0.001" host="10.40.0.5" mode="nonsense" />
                  </Targets>
                </oldnameprofile>
                """);
            var hand = Profile.Load(handPath);
            Check(hand.Name == "Branch offices" && hand.Targets.Count == 3, "hand-written file: wrapper element and attribute case do not matter");
            Check(hand.Targets[0] is { Host: "10.20.0.1", Label: "Rotterdam", IntervalMs: 2500, FinalHopOnly: false }, "missing settings fall back to defaults (2.5 s, trace)");
            Check(hand.Targets[1] is { Host: "10.30.0.1:8443", IntervalMs: 1000, FinalHopOnly: true }, "a pasted URL is reduced to host and port (a port means: check that port); intervalMs and mode=PING are understood");
            Check(hand.Targets[2] is { Host: "10.40.0.5", IntervalMs: 100, FinalHopOnly: false }, "an absurd interval is clamped; an unknown mode means trace");
            Check(hand.Skipped.Count == 2 && hand.Skipped.Any(x => x.Contains("twice")) && hand.Skipped.Any(x => x.Contains("not a host")), "duplicates and invalid hosts are left out and reported");

            // ---- files that must be refused
            static string Refusal(string file) { try { Profile.Load(file); return ""; } catch (InvalidDataException ex) { return ex.Message; } }
            string other = Path.Combine(dir, "other.xml");
            File.WriteAllText(other, "<Settings><Target host=\"10.0.0.1\"/></Settings>");
            Check(Refusal(other).Contains("not a device profile"), "another kind of XML file is refused with a clear message");
            File.WriteAllText(other, "<AcmePingProfile name=\"renamed product\"><Target host=\"10.0.0.1\"/></AcmePingProfile>");
            Check(Profile.Load(other).Targets.Count == 1, "a file written under another product name still loads");
            File.WriteAllText(other, "this is not xml at all");
            Check(Refusal(other).Contains("not a valid XML file"), "a non-XML file is refused with a clear message");
            File.WriteAllText(other, "<DeviceProfile name=\"x\"><Target host=\"!!\"/></DeviceProfile>");
            Check(Refusal(other).Contains("no usable devices"), "a profile without usable devices is refused");
            string secret = Path.Combine(dir, "secret.txt");
            File.WriteAllText(secret, "10.66.66.66");
            File.WriteAllText(other, $"<?xml version=\"1.0\"?><!DOCTYPE p [<!ENTITY x SYSTEM \"file:///{secret.Replace('\\', '/')}\">]><DeviceProfile name=\"x\"><Target host=\"&x;\"/></DeviceProfile>");
            Check(Refusal(other).Contains("not a valid XML file"), "a file that tries to pull in other files (DTD / external entity) is refused");

            // ---- the saved-profiles folder
            Environment.SetEnvironmentVariable("PINGMENOW_DATA", dir);
            Check(ProfileStore.List().Count == 0, "the profiles folder starts empty");
            string stored = ProfileStore.Save(Profile.FromTargets("Site A: core/edge?", new[] { a, b }));
            Check(Path.GetFileName(stored) == "Site A_ core_edge_.xml" && File.Exists(stored), "a name with characters Windows forbids still gets a valid file name");
            ProfileStore.Save(Profile.FromTargets("Access points", new[] { c }));
            File.WriteAllText(Path.Combine(ProfileStore.Folder, "broken.xml"), "<oops");
            var list = ProfileStore.List();
            Check(list.Count == 3 && list.Count(x => x.Profile is null) == 1, "saved profiles are listed; a damaged file is listed as unreadable instead of breaking the menu");
            Check(list.First(x => x.Profile?.Targets.Count == 2).Name == "Site A: core/edge?", "the menu shows the profile's own name, not the file name");
            ProfileStore.Delete(stored);
            ProfileStore.Delete(secret); // outside the profiles folder: must be ignored
            Check(!File.Exists(stored) && File.Exists(secret), "deleting removes only files inside the profiles folder");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PINGMENOW_DATA", previousData);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void StorageTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pingmenow-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ws = new Workspace();
            ws.Settings.Display.WarnMs = 80;
            ws.Settings.Engine.TimeoutMs = 1234;
            ws.Alerts.Add(new AlertRule { Name = "x", Condition = AlertCondition.MosBelow, Threshold = 3.6 });
            var original = new Target("example.net") { Label = "Example", IntervalMs = 1000, FinalHopOnly = true };
            original.PinnedHops.Add(3);
            original.Comments.Add(new Comment { TimeUtc = DateTime.UtcNow, Text = "note" });
            ws.Targets.Add(TargetConfig.From(original));
            string wsPath = Path.Combine(dir, "workspace.json");
            ws.Save(wsPath);
            var loaded = Workspace.Load(wsPath);
            var restored = loaded.Targets[0].ToTarget();
            Check(loaded.Settings.Display.WarnMs == 80 && loaded.Settings.Engine.TimeoutMs == 1234 && loaded.Alerts.Single().Condition == AlertCondition.MosBelow, "workspace settings and alerts round-trip");
            Check(restored.Id == original.Id && restored.Label == "Example" && restored.IntervalMs == 1000 && restored.FinalHopOnly && restored.PinnedHops.Contains(3) && restored.Comments.Single().Text == "note", "target configuration round-trips");

            File.WriteAllText(wsPath, "{ not json");
            Check(Workspace.Load(wsPath).Alerts.Count > 0 && File.Exists(wsPath + ".damaged"), "a damaged workspace file falls back to defaults and is kept aside");

            // history
            var t = new Target("10.0.0.9");
            long t0 = DateTime.UtcNow.Ticks - 100 * TimeSpan.TicksPerSecond;
            lock (t.Sync)
            {
                for (int h = 1; h <= 3; h++) t.Hops.Add(new HopData(h, 0));
                for (int i = 0; i < 50; i++)
                {
                    t.Times.Append(t0 + i * TimeSpan.TicksPerSecond);
                    t.Final.Append(i % 10 == 0 ? Sample.Lost : 20 + i % 5);
                    t.Hops[0].Samples.Append(1);
                    t.Hops[1].Samples.Append(i < 49 ? 5 : Sample.Pending);
                    t.Hops[2].Samples.Append(20 + i % 5);
                }
                t.RouteChanges.Add(new RouteChange(new DateTime(t0 + 5 * TimeSpan.TicksPerSecond, DateTimeKind.Utc), 2, System.Net.IPAddress.Parse("10.1.1.1"), System.Net.IPAddress.Parse("10.1.1.2")));
            }
            string historyPath = Path.Combine(dir, "history.bin");
            HistoryStore.Save(historyPath, new[] { t });

            var fresh = new Target("10.0.0.9", t.Id);
            int n = HistoryStore.Load(historyPath, new[] { fresh }, notBeforeTicks: 0);
            lock (fresh.Sync)
            {
                Check(n == 1 && fresh.Times.End == 50 && fresh.Hops.Count == 3, "history restores every sample and hop");
                var a = Stats.Compute(t.Final, 0, 50);
                var b = Stats.Compute(fresh.Final, 0, 50);
                Check(a == b && fresh.Times.Get(49) == t.Times.Get(49), "restored statistics are identical");
                Check(fresh.Hops[1].Samples.Get(49) == Sample.None, "a probe that was in flight when saving is not restored as pending");
                Check(fresh.RouteChanges.Count == 1 && fresh.RouteChanges[0].Hop == 2, "route changes are restored");
            }
            var cut = new Target("10.0.0.9", t.Id);
            HistoryStore.Load(historyPath, new[] { cut }, notBeforeTicks: t0 + 40 * TimeSpan.TicksPerSecond);
            Check(Locked(cut, () => cut.Times.End) == 10, "samples older than the history limit are not restored");
            var other = new Target("10.0.0.10", t.Id);
            Check(HistoryStore.Load(historyPath, new[] { other }, 0) == 0, "history is not attached to a different host");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static async partial Task RunExtraSectionsAsync()
    {
        await SectionAsync("engine: shared hops", EngineSharedHops);
        await SectionAsync("engine: first trace is not a burst", EngineSweepStopsEarly);
        await SectionAsync("engine: many targets", EngineManyTargets);
        await SectionAsync("engine: switching between trace and ping-only", EngineModeSwitch);
        await SectionAsync("alerts: a removed target stays quiet", AlertsAfterRemoval);
    }

    private static async Task AlertsAfterRemoval()
    {
        // A device that is down has probes in flight for a whole timeout. Removing it (for example by
        // switching profile) must end its alert for good, not let those late probes raise it again.
        var net = new SimulatedProber();
        var settings = new EngineSettings { TimeoutMs = 500, SendDelayMs = 0, MaxHops = 8, ReverseDns = false };
        using var engine = new TraceEngine(net, settings);
        var rules = new List<AlertRule> { new() { Name = "Down", Condition = AlertCondition.Down, Count = 3, Samples = 3, WriteLog = false } };
        using var alerts = new AlertManager(engine, () => rules) { LogEnabled = false };
        var route = net.Define("10.5.5.5", routers: 2, baseLatencyMs: 5, jitterMs: 0);
        route.DestinationUp = false;
        var t = new Target("10.5.5.5") { IntervalMs = 100, FinalHopOnly = true };
        engine.Add(t);
        Check(await WaitFor(() => alerts.IsActive(t.Id), 8000), "the alert starts for a device that does not answer");
        int eventsBefore = alerts.Events.Count;

        engine.Remove(t);
        alerts.Prune();
        Check(alerts.ActiveCount == 0, "removing the device clears its alert");
        await Task.Delay(1500); // well past the timeout of every probe that was in flight
        Check(alerts.ActiveCount == 0 && alerts.Events.Count == eventsBefore, $"late probes of the removed device raise nothing ({alerts.Events.Count - eventsBefore} new events)");
    }

    private static async Task EngineModeSwitch()
    {
        // A silent router plus a timeout longer than the interval means a traced cycle is always still
        // in flight - exactly the situation in which a late cycle could undo the switch to ping-only.
        var net = new SimulatedProber();
        var settings = new EngineSettings { TimeoutMs = 400, SendDelayMs = 0, MaxHops = 12, ReverseDns = false };
        using var engine = new TraceEngine(net, settings);
        var route = net.Define("10.9.9.9", routers: 4, baseLatencyMs: 10, jitterMs: 0);
        route.TimeScale = 1;
        route.Routers[1] = null;
        var t = new Target("10.9.9.9") { IntervalMs = 100 };
        engine.Add(t);
        Check(await WaitFor(() => Locked(t, () => t.DestinationHop == 5 && t.Times.End > 8)), "route traced (destination at hop 5, hop 2 silent)");

        TraceEngine.SetFinalHopOnly(t, true);
        Check(Locked(t, () => t.VisibleHopCount == 0 && t.DestinationHop == 0), "switching to ping-only hides the hop rows at once");
        await Task.Delay(1200); // several timeouts' worth of late traced cycles finishing
        Check(Locked(t, () => t.VisibleHopCount == 0 && t.DestinationHop == 0 && t.LastRespondingHop == 0), "cycles that were still in flight do not bring the route back");
        long sent = engine.PacketsSent, cycles = Locked(t, () => t.Times.End);
        await Task.Delay(600);
        long perCycle = (engine.PacketsSent - sent) / Math.Max(1, Locked(t, () => t.Times.End) - cycles);
        Check(perCycle == 1, $"ping-only sends one packet per cycle ({perCycle})");
        Check(Locked(t, () => Stats.Compute(t.Final, t.Times.End - 6, t.Times.End - 1) is { Count: >= 3, LossPct: 0 }), "the destination keeps being measured");
        string report = PingMeNow.Core.Storage.Exporter.TraceReport(t, 0, long.MaxValue);
        Check(report.Contains("route not traced") && !report.Contains("192.168.1.1"), "the text report shows only the destination");

        TraceEngine.SetFinalHopOnly(t, false);
        Check(await WaitFor(() => Locked(t, () => t.DestinationHop == 5 && t.VisibleHopCount == 5)), "switching back traces the route again");
    }

    private static async Task EngineManyTargets()
    {
        // 300 devices, each traced through 4 routers, sampled every 200 ms: the scheduler must keep up.
        var net = new SimulatedProber();
        var settings = new EngineSettings { TimeoutMs = 150, SendDelayMs = 0, MaxHops = 12, ReverseDns = false };
        using var engine = new TraceEngine(net, settings);
        var targets = new List<Target>();
        for (int i = 0; i < 300; i++)
        {
            string ip = $"10.{50 + i / 250}.{i % 250}.9";
            net.Define(ip, routers: 4, baseLatencyMs: 20, jitterMs: 1).TimeScale = 0.1;
            var t = new Target(ip) { IntervalMs = 200 };
            targets.Add(t);
            engine.Add(t);
        }
        var cpu = System.Diagnostics.Process.GetCurrentProcess();
        var cpuBefore = cpu.TotalProcessorTime;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Task.Delay(3000);
        cpu.Refresh();
        double cpuShare = (cpu.TotalProcessorTime - cpuBefore).TotalMilliseconds / clock.ElapsedMilliseconds / Environment.ProcessorCount * 100;
        long cycles = targets.Sum(t => Locked(t, () => t.Times.End));
        int traced = targets.Count(t => Locked(t, () => t.DestinationHop == 5));
        int healthy = targets.Count(t => Locked(t, () => Stats.Compute(t.Final, 0, t.Times.End - 2) is { Count: >= 8, LossPct: < 5 }));
        Check(traced == 300, $"all 300 routes traced ({traced})");
        Check(cycles >= 300 * 12, $"every target keeps its 200 ms rhythm ({cycles} cycles in 3 s, about {cycles / 300.0 / 3:0.0} per target per second)");
        Check(healthy >= 295, $"samples are recorded without spurious loss ({healthy} of 300 clean)");
        Check(cpuShare < 50, $"processor use stays moderate ({cpuShare:0.0}% of all cores, {engine.PacketsSent / 3} packets per second)");
    }

    private static async Task EngineSweepStopsEarly()
    {
        var net = new SimulatedProber();
        var settings = new EngineSettings { TimeoutMs = 300, SendDelayMs = 20, MaxHops = 30, ReverseDns = false };
        using var engine = new TraceEngine(net, settings);
        net.Define("10.8.8.8", routers: 3, baseLatencyMs: 8, jitterMs: 0);
        var t = new Target("10.8.8.8") { IntervalMs = 5000 };
        engine.Add(t);
        Check(await WaitFor(() => Locked(t, () => t.DestinationHop == 4 && Sample.IsReply(t.Final.Get(0)))), "destination found at hop 4 on the first pass");
        await Task.Delay(400);
        Check(engine.PacketsSent <= 8, $"probing stops once the destination has answered ({engine.PacketsSent} packets sent, not one for each of the 30 possible hops)");
        Check(Locked(t, () => t.Hops.Skip(4).All(h => !Stats.Compute(h.Samples, 0, long.MaxValue).HasData)), "hops beyond the destination hold no samples");
    }

    private static async Task EngineSharedHops()
    {
        // Ten targets behind the same three routers. Without sharing each cycle costs 10 x 4 packets.
        var (engine, net) = NewEngine();
        using var _ = engine;
        var targets = new List<Target>();
        for (int i = 0; i < 10; i++)
        {
            string ip = "10.7.7." + (100 + i);
            var route = net.Define(ip, routers: 0, baseLatencyMs: 16, jitterMs: 0);
            foreach (var r in new[] { "192.168.1.1", "10.0.0.2", "10.0.0.3" }) route.Routers.Add(System.Net.IPAddress.Parse(r));
            route.TimeScale = 0.2;
            var t = new Target(ip) { IntervalMs = 100 };
            targets.Add(t);
            engine.Add(t);
        }
        Check(await WaitFor(() => targets.All(t => Locked(t, () => t.DestinationHop == 4 && t.Times.End > 8))), "all ten routes learned");

        long sent = engine.PacketsSent, saved = engine.PacketsSaved;
        long cycles = targets.Sum(t => Locked(t, () => t.Times.End));
        await Task.Delay(1500);
        sent = engine.PacketsSent - sent;
        saved = engine.PacketsSaved - saved;
        cycles = targets.Sum(t => Locked(t, () => t.Times.End)) - cycles;
        double perCycle = (double)sent / cycles;
        Check(perCycle < 2.6, $"shared routers are probed once, not once per target ({perCycle:0.00} packets per cycle instead of 4, {saved} probes saved)");

        bool allMeasured = targets.All(t => Locked(t, () =>
        {
            var s = Stats.Compute(t.Hops[1].Samples, t.Times.End - 12, t.Times.End - 3);
            return s.Count >= 6 && s.LossPct < 30 && s.Avg > 0;
        }));
        Check(allMeasured, "every target still gets a sample for the shared hops each cycle");
        Check(targets.All(t => Locked(t, () => Stats.Compute(t.Final, t.Times.End - 12, t.Times.End - 3).LossPct == 0)), "destinations are always probed directly");

        engine.Settings.ShareCommonHops = false;
        await Task.Delay(300);
        sent = engine.PacketsSent;
        cycles = targets.Sum(t => Locked(t, () => t.Times.End));
        await Task.Delay(800);
        perCycle = (double)(engine.PacketsSent - sent) / (targets.Sum(t => Locked(t, () => t.Times.End)) - cycles);
        Check(perCycle > 3.8, $"with sharing turned off every hop is probed by every target ({perCycle:0.00} per cycle)");
    }
}
