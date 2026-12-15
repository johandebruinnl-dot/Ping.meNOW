using System.Text.Json;
using System.Text.Json.Serialization;
using PingMeNow.Core.Alerts;
using PingMeNow.Core.Engine;
using PingMeNow.Core.Model;

namespace PingMeNow.Core.Storage;

public sealed class DisplaySettings
{
    /// <summary>Latency at or above this is drawn as "warning".</summary>
    public double WarnMs { get; set; } = 100;
    /// <summary>Latency at or above this is drawn as "bad".</summary>
    public double BadMs { get; set; } = 250;
    /// <summary>"Dark" or "Light".</summary>
    public string Theme { get; set; } = "Dark";
    /// <summary>Width of the timeline graphs, in seconds.</summary>
    public int TimelineSeconds { get; set; } = 600;
    /// <summary>Statistics window: 0 = same as the timeline, -1 = everything, otherwise seconds.</summary>
    public int FocusSeconds { get; set; }
}

public sealed class AppSettings
{
    public EngineSettings Engine { get; set; } = new();
    public DisplaySettings Display { get; set; } = new();
    public int DefaultIntervalMs { get; set; } = 2500;
    /// <summary>Targets added in bulk (lists, discovery) start as plain pings without route tracing.</summary>
    public bool BulkFinalHopOnly { get; set; } = true;
    public bool CloseToTray { get; set; }
    /// <summary>
    /// The never-ping list, line by line as the user wrote it (see <see cref="Net.ExclusionList"/>):
    /// hosts that are not contacted at all, in any folder, list or scan.
    /// </summary>
    public List<string> NeverPing { get; set; } = new();
    /// <summary>Subnets and ranges that were scanned with Discover, newest first, offered again in its list.</summary>
    public List<string> RecentScans { get; set; } = new();
    /// <summary>A folder the user creates by hand waits until it is started, so nothing is pinged by surprise.</summary>
    public bool NewFoldersStartPaused { get; set; } = true;
    public bool KeepHistoryBetweenRuns { get; set; } = true;
}

/// <summary>A folder as it is remembered between runs. Its devices refer to it by id.</summary>
public sealed class FolderConfig
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Devices added to the folder wait until it is started.</summary>
    public bool Paused { get; set; }
    /// <summary>The XML file the folder is saved in ("Save" writes to it); empty when there is none.</summary>
    public string File { get; set; } = "";
    /// <summary>Fingerprint of the folder as that file holds it, to tell whether there are unsaved changes.</summary>
    public string SavedSignature { get; set; } = "";
}

public sealed class TargetConfig
{
    public Guid Id { get; set; }
    /// <summary>The folder the device is in. Empty in files written before folders existed.</summary>
    public Guid FolderId { get; set; }
    /// <summary>Only used by device profiles (XML): the name of the folder the device belongs to.</summary>
    [JsonIgnore]
    public string FolderName { get; set; } = "";
    public string Host { get; set; } = "";
    public string Label { get; set; } = "";
    public int IntervalMs { get; set; } = 2500;
    public bool FinalHopOnly { get; set; }
    public bool Paused { get; set; }
    /// <summary>Port checks: the port has answered at some time, so silence from it now counts as a failure.</summary>
    public bool Answered { get; set; }
    public List<int> PinnedHops { get; set; } = new();
    public List<Comment> Comments { get; set; } = new();

    public static TargetConfig From(Target t)
    {
        lock (t.Sync)
        {
            return new TargetConfig
            {
                Id = t.Id, Host = t.Host, Label = t.Label, IntervalMs = t.IntervalMs, FinalHopOnly = t.FinalHopOnly,
                Paused = t.Paused, Answered = t.HasAnswered, PinnedHops = t.PinnedHops.ToList(),
                Comments = t.Comments.Select(c => new Comment { TimeUtc = c.TimeUtc, Text = c.Text }).ToList(),
            };
        }
    }

    public Target ToTarget()
    {
        var t = new Target(Host, Id == Guid.Empty ? null : Id)
        {
            Label = Label ?? "",
            IntervalMs = Math.Clamp(IntervalMs, 100, 3_600_000),
            FinalHopOnly = FinalHopOnly,
            Paused = Paused,
            HasAnswered = Answered,
        };
        foreach (int hop in PinnedHops) t.PinnedHops.Add(hop);
        t.Comments.AddRange(Comments);
        return t;
    }
}

public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
}

/// <summary>Everything that is remembered between runs (except the measurements themselves).</summary>
public sealed class Workspace
{
    public int FormatVersion { get; set; } = 2;
    public AppSettings Settings { get; set; } = new();
    /// <summary>The folders, in the user's order.</summary>
    public List<FolderConfig> Folders { get; set; } = new();
    /// <summary>The devices, folder by folder, each folder's in the user's order.</summary>
    public List<TargetConfig> Targets { get; set; } = new();
    /// <summary>The folder that was open when the app was closed (empty = all devices).</summary>
    public Guid SelectedFolder { get; set; }
    public List<AlertRule> Alerts { get; set; } = new();
    public WindowPlacement? Window { get; set; }
    /// <summary>Name of the device profile that was last loaded or saved (offered again when saving).</summary>
    public string ProfileName { get; set; } = "";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string DefaultPath => Path.Combine(AppInfo.DataDirectory, "workspace.json");

    public static Workspace Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var ws = JsonSerializer.Deserialize<Workspace>(File.ReadAllText(path), Json);
                if (ws is not null)
                {
                    ws.Settings ??= new AppSettings();
                    ws.Settings.Engine ??= new EngineSettings();
                    ws.Settings.Display ??= new DisplaySettings();
                    ws.Settings.NeverPing ??= new();
                    ws.Settings.RecentScans ??= new();
                    ws.Targets ??= new();
                    ws.Folders ??= new();
                    ws.Alerts ??= new();
                    ws.ProfileName ??= "";
                    MigrateAlertScopes(ws);
                    ws.Settings.Engine.Normalize();
                    return ws;
                }
            }
        }
        catch (Exception)
        {
            // A damaged file must not stop the app from starting; keep it for inspection.
            try { File.Copy(path, path + ".damaged", overwrite: true); } catch { }
        }
        return new Workspace { Alerts = AlertRule.Defaults() };
    }

    /// <summary>Converts rule scopes written by version 1.0 (target ids) to hosts.</summary>
    private static void MigrateAlertScopes(Workspace ws)
    {
        foreach (var rule in ws.Alerts)
        {
            rule.TargetHosts ??= new();
            if (rule.TargetIds is { Count: > 0 } ids && rule.TargetHosts.Count == 0)
            {
                rule.TargetHosts = ws.Targets.Where(t => ids.Contains(t.Id)).Select(t => t.Host).ToList();
                // None of its devices exist any more: it matched nothing before, so do not let it
                // suddenly apply to everything.
                if (rule.TargetHosts.Count == 0) rule.Enabled = false;
            }
            rule.TargetIds = null;
        }
    }

    /// <summary>
    /// Arranges the devices (made from <see cref="Targets"/>) in their folders. A file from before
    /// folders existed gets one folder holding everything, named after the profile that was loaded.
    /// </summary>
    public FolderSet BuildFolders(IEnumerable<Target> targets)
    {
        var set = new FolderSet();
        var files = new List<(DeviceFolder Folder, FolderConfig Config)>();
        foreach (var f in Folders.Where(f => f is not null))
            files.Add((set.Create(f.Name, f.Paused, f.Id), f));

        var folderOf = new Dictionary<Guid, Guid>();
        foreach (var c in Targets) folderOf[c.Id] = c.FolderId;

        DeviceFolder? fallback = null;
        foreach (var t in targets)
        {
            var folder = folderOf.TryGetValue(t.Id, out var id) && id != Guid.Empty ? set.Find(id) : null;
            if (folder is null)
            {
                string name = Folders.Count == 0 && !string.IsNullOrWhiteSpace(ProfileName) ? ProfileName : FolderSet.DefaultName;
                folder = fallback ??= set.FindByName(name) ?? set.Create(name, startsPaused: false);
            }
            set.Add(folder, t);
        }
        // the folder made for an older file follows its devices: nothing running means it waits
        if (fallback is not null && Folders.Count == 0) set.SetStartsPaused(fallback, set.IsPaused(fallback) && set.Count(fallback) > 0);
        foreach (var (folder, config) in files) set.RestoreFile(folder, config.File, config.SavedSignature);
        return set;
    }

    /// <summary>Takes over the folders and devices as they are now, ready to be saved.</summary>
    public void Capture(FolderSet set)
    {
        var folders = new List<FolderConfig>();
        var targets = new List<TargetConfig>();
        foreach (var f in set.Folders)
        {
            folders.Add(new FolderConfig { Id = f.Id, Name = f.Name, Paused = f.StartsPaused, File = f.File, SavedSignature = f.SavedSignature });
            foreach (var t in set.TargetsOf(f))
            {
                var config = TargetConfig.From(t);
                config.FolderId = f.Id;
                targets.Add(config);
            }
        }
        Folders = folders;
        Targets = targets;
        FormatVersion = 2;
    }

    public void Save(string path)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
