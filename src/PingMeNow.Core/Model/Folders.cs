namespace PingMeNow.Core.Model;

/// <summary>A named group of devices that the user starts and pauses as one, for example "Switches".</summary>
public sealed class DeviceFolder
{
    internal DeviceFolder(Guid id, string name)
    {
        Id = id;
        Name = name;
    }

    public Guid Id { get; }
    public string Name { get; internal set; }
    /// <summary>
    /// What happens to a device that is added while the folder is empty: it waits (true) or is
    /// measured right away (false). Set by starting or pausing the folder.
    /// </summary>
    public bool StartsPaused { get; internal set; }
    /// <summary>
    /// The XML file this folder is saved in: the one it was imported from or last saved to. Empty for
    /// a folder that only lives in the app's own settings. "Save" writes the folder back to this file.
    /// </summary>
    public string File { get; internal set; } = "";
    /// <summary>What the folder looked like when it was last read from or written to its file (see <see cref="FolderSet.Signature"/>).</summary>
    public string SavedSignature { get; internal set; } = "";

    internal readonly List<Target> Items = new();

    public override string ToString() => Name;
}

/// <summary>
/// How the monitored devices are organised: an ordered list of folders, each with its devices in
/// the order the user gave them. Every device is in exactly one folder. Safe to use from any thread.
/// </summary>
public sealed class FolderSet
{
    public const string DefaultName = "Devices";
    public const int MaxNameLength = 60;

    private readonly object _gate = new();
    private readonly List<DeviceFolder> _folders = new();

    public IReadOnlyList<DeviceFolder> Folders
    {
        get { lock (_gate) return _folders.ToArray(); }
    }

    public int FolderCount
    {
        get { lock (_gate) return _folders.Count; }
    }

    /// <summary>The devices of one folder, in the user's order.</summary>
    public IReadOnlyList<Target> TargetsOf(DeviceFolder folder)
    {
        lock (_gate) return folder.Items.ToArray();
    }

    /// <summary>Every device, folder by folder.</summary>
    public IReadOnlyList<Target> AllTargets()
    {
        lock (_gate) return _folders.SelectMany(f => f.Items).ToArray();
    }

    public int Count(DeviceFolder folder)
    {
        lock (_gate) return folder.Items.Count;
    }

    public DeviceFolder? Find(Guid id)
    {
        lock (_gate) return _folders.FirstOrDefault(f => f.Id == id);
    }

    public DeviceFolder? FindByName(string name)
    {
        string wanted = CleanName(name);
        lock (_gate) return _folders.FirstOrDefault(f => string.Equals(f.Name, wanted, StringComparison.CurrentCultureIgnoreCase));
    }

    public DeviceFolder? FolderOf(Target target)
    {
        lock (_gate) return _folders.FirstOrDefault(f => f.Items.Contains(target));
    }

    public bool Contains(DeviceFolder folder)
    {
        lock (_gate) return _folders.Contains(folder);
    }

    // ------------------------------------------------------------------ folders

    /// <summary>A folder name as it is stored: trimmed, on one line, not overly long.</summary>
    public static string CleanName(string? name)
    {
        string cleaned = string.Join(" ", (name ?? "").Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        return cleaned.Length > MaxNameLength ? cleaned[..MaxNameLength].TrimEnd() : cleaned;
    }

    /// <summary>The wanted name, or "name (2)", "name (3)"… when another folder already has it.</summary>
    public string UniqueName(string wanted, DeviceFolder? except = null)
    {
        string name = CleanName(wanted);
        if (name.Length == 0) name = DefaultName;
        lock (_gate)
        {
            bool Taken(string n) => _folders.Any(f => f != except && string.Equals(f.Name, n, StringComparison.CurrentCultureIgnoreCase));
            if (!Taken(name)) return name;
            for (int i = 2; ; i++)
            {
                string candidate = $"{name} ({i})";
                if (!Taken(candidate)) return candidate;
            }
        }
    }

    /// <summary>Adds a folder at the end (or at <paramref name="index"/>). The name is made unique.</summary>
    public DeviceFolder Create(string name, bool startsPaused, Guid? id = null, int index = -1)
    {
        lock (_gate)
        {
            var folder = new DeviceFolder(id is { } g && g != Guid.Empty && _folders.All(f => f.Id != g) ? g : Guid.NewGuid(), UniqueName(name))
            {
                StartsPaused = startsPaused,
            };
            if (index < 0 || index > _folders.Count) _folders.Add(folder); else _folders.Insert(index, folder);
            return folder;
        }
    }

    /// <summary>Renames a folder. False when the name is empty or another folder has it.</summary>
    public bool Rename(DeviceFolder folder, string name)
    {
        string cleaned = CleanName(name);
        if (cleaned.Length == 0) return false;
        lock (_gate)
        {
            if (_folders.Any(f => f != folder && string.Equals(f.Name, cleaned, StringComparison.CurrentCultureIgnoreCase))) return false;
            folder.Name = cleaned;
            return true;
        }
    }

    /// <summary>Takes every device out of the folder and returns them (the caller stops measuring them).</summary>
    public IReadOnlyList<Target> Clear(DeviceFolder folder)
    {
        lock (_gate)
        {
            var items = folder.Items.ToArray();
            folder.Items.Clear();
            return items;
        }
    }

    /// <summary>Removes the folder and returns the devices that were in it.</summary>
    public IReadOnlyList<Target> Delete(DeviceFolder folder)
    {
        lock (_gate)
        {
            var items = folder.Items.ToArray();
            folder.Items.Clear();
            _folders.Remove(folder);
            return items;
        }
    }

    /// <summary>Removes every folder and returns all devices.</summary>
    public IReadOnlyList<Target> DeleteAll()
    {
        lock (_gate)
        {
            var items = _folders.SelectMany(f => f.Items).ToArray();
            foreach (var f in _folders) f.Items.Clear();
            _folders.Clear();
            return items;
        }
    }

    /// <summary>Moves a folder to a position in the folder list (clamped). False when nothing changed.</summary>
    public bool MoveFolder(DeviceFolder folder, int newIndex)
    {
        lock (_gate)
        {
            int old = _folders.IndexOf(folder);
            if (old < 0) return false;
            newIndex = Math.Clamp(newIndex, 0, _folders.Count - 1);
            if (newIndex == old) return false;
            _folders.RemoveAt(old);
            _folders.Insert(newIndex, folder);
            return true;
        }
    }

    // ------------------------------------------------------------------ devices

    /// <summary>Puts a device in a folder (at the end unless an index is given), taking it out of any other.</summary>
    public void Add(DeviceFolder folder, Target target, int index = -1)
    {
        lock (_gate)
        {
            foreach (var f in _folders) f.Items.Remove(target);
            if (index < 0 || index > folder.Items.Count) folder.Items.Add(target); else folder.Items.Insert(index, target);
        }
    }

    public bool Remove(Target target)
    {
        lock (_gate)
        {
            bool removed = false;
            foreach (var f in _folders) removed |= f.Items.Remove(target);
            return removed;
        }
    }

    /// <summary>
    /// Moves devices to a position in a folder, keeping the order they have among themselves.
    /// <paramref name="index"/> counts the folder's devices as they are now (the moved ones included);
    /// anything past the end means "at the end". Returns false when nothing changed.
    /// </summary>
    public bool Move(IEnumerable<Target> targets, DeviceFolder to, int index)
    {
        lock (_gate)
        {
            if (!_folders.Contains(to)) return false;
            var wanted = new HashSet<Target>(targets);
            // in the order they are listed now, folder by folder
            var moving = _folders.SelectMany(f => f.Items).Where(wanted.Contains).ToList();
            if (moving.Count == 0) return false;

            var before = to.Items.ToArray();
            if (index < 0 || index > before.Length) index = before.Length;
            int insertAt = index - before.Take(index).Count(wanted.Contains);

            foreach (var f in _folders) f.Items.RemoveAll(wanted.Contains);
            to.Items.InsertRange(insertAt, moving);
            return moving.Any(t => !before.Contains(t)) || !before.SequenceEqual(to.Items);
        }
    }

    /// <summary>
    /// Moves devices one place up (-1) or down (+1) within their own folder. A selected block moves
    /// as a whole and stops at the edge. Returns false when nothing could move.
    /// </summary>
    public bool MoveBy(IEnumerable<Target> targets, int direction)
    {
        if (direction == 0) return false;
        lock (_gate)
        {
            var wanted = new HashSet<Target>(targets);
            bool changed = false;
            foreach (var f in _folders)
            {
                var items = f.Items;
                if (direction < 0)
                {
                    for (int i = 1; i < items.Count; i++)
                        if (wanted.Contains(items[i]) && !wanted.Contains(items[i - 1])) { (items[i - 1], items[i]) = (items[i], items[i - 1]); changed = true; }
                }
                else
                {
                    for (int i = items.Count - 2; i >= 0; i--)
                        if (wanted.Contains(items[i]) && !wanted.Contains(items[i + 1])) { (items[i + 1], items[i]) = (items[i], items[i + 1]); changed = true; }
                }
            }
            return changed;
        }
    }

    // ------------------------------------------------------------------ the folder's file

    /// <summary>
    /// A fingerprint of everything a folder's file holds: its name and, in order, each device's
    /// address, name, interval and trace-or-ping choice. Two folders with the same fingerprint would
    /// be written as the same file, so comparing it with <see cref="DeviceFolder.SavedSignature"/>
    /// tells whether there are changes that are not in the file yet.
    /// </summary>
    public string Signature(DeviceFolder folder)
    {
        List<(string, string, int, bool)> devices;
        lock (_gate) devices = folder.Items.Select(t => (t.Host, t.Label, t.IntervalMs, t.FinalHopOnly)).ToList();
        return Signature(folder.Name, devices);
    }

    /// <summary>The same fingerprint for a list of devices that is not (or not yet) a folder, such as the content of a file.</summary>
    public static string Signature(string name, IEnumerable<(string Host, string Label, int IntervalMs, bool PingOnly)> devices)
    {
        var text = new System.Text.StringBuilder(CleanName(name)).Append('\n');
        foreach (var (host, label, interval, pingOnly) in devices)
            text.Append(host).Append('\t').Append((label ?? "").Trim()).Append('\t').Append(interval).Append('\t').Append(pingOnly ? 'p' : 't').Append('\n');
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Ties a folder to a file and notes that the two are the same right now. An empty path unties it.</summary>
    public void SetFile(DeviceFolder folder, string? path)
    {
        string signature = string.IsNullOrWhiteSpace(path) ? "" : Signature(folder);
        lock (_gate)
        {
            folder.File = string.IsNullOrWhiteSpace(path) ? "" : path;
            folder.SavedSignature = signature;
        }
    }

    /// <summary>Restores what was remembered about a folder's file (from the settings).</summary>
    public void RestoreFile(DeviceFolder folder, string? path, string? savedSignature)
    {
        lock (_gate)
        {
            folder.File = path ?? "";
            folder.SavedSignature = folder.File.Length == 0 ? "" : savedSignature ?? "";
        }
    }

    /// <summary>True when the folder has a file and differs from what that file was last known to hold.</summary>
    public bool HasUnsavedChanges(DeviceFolder folder)
    {
        string file, saved;
        lock (_gate) { file = folder.File; saved = folder.SavedSignature; }
        return file.Length > 0 && Signature(folder) != saved;
    }

    // ------------------------------------------------------------------ starting and pausing

    public int RunningCount(DeviceFolder folder)
    {
        lock (_gate) return folder.Items.Count(t => t.IsActive);
    }

    /// <summary>
    /// True when the folder is paused: every device that could be measured is paused. For a folder that
    /// is empty, or holds only devices on the never-ping list, it is what the folder was last set to.
    /// </summary>
    public bool IsPaused(DeviceFolder folder)
    {
        lock (_gate)
        {
            bool any = false;
            foreach (var t in folder.Items)
            {
                if (t.Excluded) continue;
                if (!t.Paused) return false;
                any = true;
            }
            return any || folder.StartsPaused;
        }
    }

    /// <summary>Only changes what newly added devices do; the devices already in the folder are left as they are.</summary>
    public void SetStartsPaused(DeviceFolder folder, bool paused)
    {
        lock (_gate) folder.StartsPaused = paused;
    }

    /// <summary>Starts or pauses every device in the folder; devices added later follow suit.</summary>
    public void SetPaused(DeviceFolder folder, bool paused)
    {
        lock (_gate)
        {
            folder.StartsPaused = paused;
            foreach (var t in folder.Items) t.Paused = paused;
        }
    }
}
