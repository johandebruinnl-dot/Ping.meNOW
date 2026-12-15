using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using PingMeNow.Core.Model;
using PingMeNow.Core.Net;

namespace PingMeNow.Core.Storage;

/// <summary>
/// A named list of devices with their monitoring settings, stored as a small XML file that can be
/// kept for quick loading or handed to a colleague. It holds configuration only, never measurements.
///
/// <code>
/// &lt;DeviceProfile version="1" name="Core switches" created="2026-12-09T20:15:00Z"&gt;
///   &lt;Target host="10.0.0.1" name="Core switch A" intervalSeconds="2.5" mode="ping" /&gt;
///   &lt;Target host="edge-fw.example.net" name="Edge firewall" intervalSeconds="1" mode="trace" /&gt;
/// &lt;/DeviceProfile&gt;
/// </code>
///
/// A profile of several folders wraps each folder's devices in <c>&lt;Folder name="Switches"&gt;</c>.
/// Versions before 1.3 read such a file as one flat list.
/// </summary>
public sealed class Profile
{
    public const string FileExtension = ".xml";
    /// <summary>
    /// Root element written to new files. Deliberately not the product name, so files people have
    /// exchanged keep working if the app is renamed. Any root ending in "Profile" is accepted on load
    /// (early 1.1 builds wrote a root named after the app's first name).
    /// </summary>
    public const string RootElement = "DeviceProfile";
    public const int MaxTargets = 5000;
    public const int MaxFolders = 200;
    private const long MaxFileBytes = 8 * 1024 * 1024;

    public string Name { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string Description { get; set; } = "";
    public List<TargetConfig> Targets { get; set; } = new();
    /// <summary>
    /// The folders the profile describes, in order, including empty ones. Empty for a plain list;
    /// each device names its folder in <see cref="TargetConfig.FolderName"/>.
    /// </summary>
    public List<string> Folders { get; set; } = new();
    /// <summary>The file this profile was read from; empty for one made in memory. Not written to the file.</summary>
    public string SourcePath { get; set; } = "";
    /// <summary>Entries of a loaded file that were left out, with the reason (shown to the user).</summary>
    public List<string> Skipped { get; } = new();

    /// <summary>A plain list of devices, for example one folder. Without <paramref name="keepPaused"/> nothing is marked as paused.</summary>
    public static Profile FromTargets(string name, IEnumerable<Target> targets, bool keepPaused = true)
    {
        var profile = new Profile { Name = name.Trim(), CreatedUtc = DateTime.UtcNow, Targets = targets.Select(TargetConfig.From).ToList() };
        if (!keepPaused) foreach (var t in profile.Targets) t.Paused = false;
        return profile;
    }

    /// <summary>
    /// The folders with their devices. With <paramref name="only"/>, just those devices and the
    /// folders they are in; otherwise everything, empty folders included.
    /// </summary>
    public static Profile FromFolders(string name, FolderSet set, IEnumerable<Target>? only = null)
    {
        var profile = new Profile { Name = name.Trim(), CreatedUtc = DateTime.UtcNow };
        var filter = only?.ToHashSet();
        foreach (var folder in set.Folders)
        {
            var items = set.TargetsOf(folder).Where(t => filter is null || filter.Contains(t)).ToList();
            if (filter is not null && items.Count == 0) continue;
            profile.Folders.Add(folder.Name);
            foreach (var t in items)
            {
                var config = TargetConfig.From(t);
                config.FolderName = folder.Name;
                profile.Targets.Add(config);
            }
        }
        return profile;
    }

    /// <summary>
    /// The fingerprint a folder has when it holds exactly this profile's devices under this name
    /// (see <see cref="FolderSet.Signature(DeviceFolder)"/>). Only meaningful for a profile of one folder.
    /// </summary>
    public string Signature(string? folderName = null) =>
        FolderSet.Signature(folderName ?? Name, Targets.Select(t => (t.Host, t.Label, t.IntervalMs, t.FinalHopOnly || Net.Endpoint.Parse(t.Host).IsPort)));

    /// <summary>The folder names in order: the declared ones first, then any that only devices mention.</summary>
    public List<string> FolderNames()
    {
        var names = new List<string>();
        foreach (string n in Folders.Concat(Targets.Select(t => t.FolderName)))
        {
            string cleaned = FolderSet.CleanName(n);
            if (cleaned.Length > 0 && !names.Contains(cleaned, StringComparer.CurrentCultureIgnoreCase)) names.Add(cleaned);
        }
        return names;
    }

    // ------------------------------------------------------------------ writing

    public XDocument ToXml()
    {
        var folders = FolderNames();
        var root = new XElement(RootElement,
            new XAttribute("version", folders.Count > 0 ? 2 : 1),
            new XAttribute("name", Name),
            new XAttribute("created", CreatedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));
        if (!string.IsNullOrWhiteSpace(Description)) root.Add(new XAttribute("description", Description));

        static XElement Element(TargetConfig t)
        {
            var e = new XElement("Target", new XAttribute("host", t.Host));
            if (!string.IsNullOrWhiteSpace(t.Label)) e.Add(new XAttribute("name", t.Label));
            e.Add(new XAttribute("intervalSeconds", (t.IntervalMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)));
            e.Add(new XAttribute("mode", t.FinalHopOnly ? "ping" : "trace"));
            if (t.Paused) e.Add(new XAttribute("paused", "true"));
            return e;
        }

        foreach (var t in Targets.Where(t => FolderSet.CleanName(t.FolderName).Length == 0)) root.Add(Element(t));
        foreach (string folder in folders)
        {
            var group = new XElement("Folder", new XAttribute("name", folder));
            foreach (var t in Targets.Where(t => string.Equals(FolderSet.CleanName(t.FolderName), folder, StringComparison.CurrentCultureIgnoreCase))) group.Add(Element(t));
            root.Add(group);
        }
        return new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XComment($" {AppInfo.ProductName} device profile. Import it as a folder, or edit it by hand: one Target per device; mode is \"trace\" (every hop) or \"ping\" (destination only). A Folder element groups the devices of one folder. "),
            root);
    }

    public void Save(string path)
    {
        string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        string tmp = path + ".tmp";
        using (var writer = XmlWriter.Create(tmp, new XmlWriterSettings { Indent = true, Encoding = new System.Text.UTF8Encoding(false) }))
            ToXml().Save(writer);
        File.Move(tmp, path, overwrite: true);
    }

    // ------------------------------------------------------------------ reading

    /// <summary>
    /// Reads a profile file. Files from elsewhere are treated as untrusted: no DTDs or external
    /// entities, a size limit, and every host is validated. Throws <see cref="InvalidDataException"/>
    /// with a message fit for the user when the file is not a usable profile.
    /// </summary>
    public static Profile Load(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The profile file does not exist.", path);
        if (info.Length > MaxFileBytes) throw new InvalidDataException("This file is too large to be a device profile.");

        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxFileBytes };
            using var stream = info.OpenRead();
            using var reader = XmlReader.Create(stream, settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException("This is not a valid XML file: " + ex.Message, ex);
        }
        var profile = FromXml(doc, Path.GetFileNameWithoutExtension(path));
        profile.SourcePath = Path.GetFullPath(path);
        return profile;
    }

    public static Profile FromXml(XDocument doc, string fallbackName)
    {
        var root = doc.Root;
        if (root is null || !root.Name.LocalName.EndsWith("Profile", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This XML file is not a device profile.");

        var profile = new Profile
        {
            Name = Attr(root, "name")?.Trim() is { Length: > 0 } n ? n : fallbackName,
            Description = Attr(root, "description")?.Trim() ?? "",
        };
        if (DateTime.TryParse(Attr(root, "created"), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created)) profile.CreatedUtc = created;

        // Folders are listed first so that empty ones, and their order, survive.
        foreach (var f in root.Descendants().Where(x => string.Equals(x.Name.LocalName, "Folder", StringComparison.OrdinalIgnoreCase)))
        {
            string folderName = FolderSet.CleanName(Attr(f, "name"));
            if (folderName.Length > 0 && profile.Folders.Count < MaxFolders && !profile.Folders.Contains(folderName, StringComparer.CurrentCultureIgnoreCase))
                profile.Folders.Add(folderName);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Accept targets directly under the root, in a <Folder>, or wrapped in a <Targets> element.
        foreach (var e in root.Descendants().Where(x => string.Equals(x.Name.LocalName, "Target", StringComparison.OrdinalIgnoreCase)))
        {
            string host = TargetParser.CleanHost(Attr(e, "host") ?? Attr(e, "address") ?? e.Value);
            if (host.Length == 0) continue;
            if (!TargetParser.IsValidHost(host)) { profile.Skipped.Add($"{Shorten(host)} (not a host name or address)"); continue; }
            if (!seen.Add(host)) { profile.Skipped.Add($"{host} (listed twice)"); continue; }
            if (profile.Targets.Count >= MaxTargets) { profile.Skipped.Add($"everything after the first {MaxTargets} devices"); break; }

            int intervalMs = 2500;
            if (double.TryParse(Attr(e, "intervalSeconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)) intervalMs = (int)Math.Round(seconds * 1000);
            else if (int.TryParse(Attr(e, "intervalMs"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms)) intervalMs = ms;

            // the folder a device is in: the Folder element around it, or a folder="…" attribute of its own
            var around = e.Ancestors().FirstOrDefault(a => string.Equals(a.Name.LocalName, "Folder", StringComparison.OrdinalIgnoreCase));
            string folder = FolderSet.CleanName(around is not null ? Attr(around, "name") : Attr(e, "folder"));
            if (folder.Length > 0 && !profile.Folders.Contains(folder, StringComparer.CurrentCultureIgnoreCase))
            {
                if (profile.Folders.Count < MaxFolders) profile.Folders.Add(folder); else folder = "";
            }

            string mode = (Attr(e, "mode") ?? "trace").Trim();
            profile.Targets.Add(new TargetConfig
            {
                Id = Guid.NewGuid(),
                FolderName = folder,
                Host = host,
                Label = (Attr(e, "name") ?? Attr(e, "label") ?? "").Trim(),
                IntervalMs = Math.Clamp(intervalMs, 100, 3_600_000),
                FinalHopOnly = mode.Equals("ping", StringComparison.OrdinalIgnoreCase) || mode.Equals("final", StringComparison.OrdinalIgnoreCase),
                Paused = string.Equals(Attr(e, "paused"), "true", StringComparison.OrdinalIgnoreCase),
            });
        }
        if (profile.Targets.Count == 0)
            throw new InvalidDataException(profile.Skipped.Count > 0
                ? "The profile contains no usable devices: " + string.Join("; ", profile.Skipped.Take(3))
                : "The profile contains no devices.");
        return profile;
    }

    private static string? Attr(XElement e, string name) =>
        e.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static string Shorten(string s) => s.Length > 40 ? s[..40] + "…" : s;
}

/// <summary>The user's saved profiles: one XML file each in a "Profiles" folder next to the settings.</summary>
public static class ProfileStore
{
    public static string Folder
    {
        get
        {
            string dir = Path.Combine(AppInfo.DataDirectory, "Profiles");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>A file name that is safe on disk for the given profile name.</summary>
    public static string FileNameFor(string name)
    {
        string cleaned = name.Trim();
        foreach (char c in Path.GetInvalidFileNameChars()) cleaned = cleaned.Replace(c, '_');
        cleaned = cleaned.Trim(' ', '.');
        if (cleaned.Length == 0) cleaned = "Profile";
        if (cleaned.Length > 80) cleaned = cleaned[..80].TrimEnd();
        return cleaned + Profile.FileExtension;
    }

    public static string PathFor(string name) => Path.Combine(Folder, FileNameFor(name));

    public static bool Exists(string name) => File.Exists(PathFor(name));

    /// <summary>Saved profiles, alphabetically. Unreadable files are listed with a null profile.</summary>
    public static List<(string Path, string Name, Profile? Profile)> List()
    {
        var result = new List<(string, string, Profile?)>();
        foreach (string path in Directory.EnumerateFiles(Folder, "*" + Profile.FileExtension).OrderBy(p => p, StringComparer.CurrentCultureIgnoreCase).Take(200))
        {
            try
            {
                var profile = Profile.Load(path);
                result.Add((path, profile.Name, profile));
            }
            catch (Exception)
            {
                result.Add((path, Path.GetFileNameWithoutExtension(path), null));
            }
        }
        return result;
    }

    /// <summary>Stores a profile under its name (replacing one with the same name) and returns the file path.</summary>
    public static string Save(Profile profile)
    {
        string path = PathFor(profile.Name);
        profile.Save(path);
        return path;
    }

    public static void Delete(string path)
    {
        // only ever delete files inside the profiles folder
        string full = Path.GetFullPath(path);
        if (full.StartsWith(Path.GetFullPath(Folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
            File.Delete(full);
    }
}
