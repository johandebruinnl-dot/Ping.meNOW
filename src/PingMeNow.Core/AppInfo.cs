namespace PingMeNow.Core;

/// <summary>
/// Single place for the product identity. The display name is what people see; nothing that ends up
/// in a path, an environment variable or a system object name may be derived from it - those use
/// <see cref="CodeName"/>.
/// </summary>
public static class AppInfo
{
    /// <summary>The name as meNOW! writes it (shown in windows, reports and notifications).</summary>
    public const string ProductName = "Ping.meNOW!";
    /// <summary>The name without punctuation: program file, folders, environment variables, system objects.</summary>
    public const string CodeName = "PingMeNow";
    public const string Tagline = "Multi-target ping and route monitor";
    public const string Maker = "meNOW!";
    public const string Byline = "a meNOW! product";
    public const string Website = "ping.menow.page";

    /// <summary>Name of the per-user data folder under %AppData%.</summary>
    public const string DataFolderName = CodeName;
    /// <summary>Environment variable that points the app at another data folder (portable use, testing).</summary>
    public const string DataEnvironmentVariable = "PINGMENOW_DATA";
    /// <summary>Prefix of the variables an alert's command receives (PINGMENOW_TARGET, ...).</summary>
    public const string AlertVariablePrefix = "PINGMENOW_";

    /// <summary>
    /// Names from before the rebrand: versions 1.0 and 1.1 were called "HopScope". They are honoured so
    /// that existing settings, scripts and shortcuts keep working. This is the only place they appear.
    /// </summary>
    public static class Legacy
    {
        public const string DataFolderName = "HopScope";
        public const string DataEnvironmentVariable = "HOPSCOPE_DATA";
        public const string AlertVariablePrefix = "HOPSCOPE_";
    }

    public static string Version
    {
        get
        {
            var v = typeof(AppInfo).Assembly.GetName().Version;
            return v is null ? "1.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    private static bool _migrationChecked;

    /// <summary>
    /// A folder with this name next to the program makes the copy self-contained: its settings live
    /// there instead of in the user's profile. Used for a copy on a USB stick, and by builds from
    /// source (the build makes the folder), so that trying out a build never touches real settings.
    /// </summary>
    public const string PortableFolderName = "PingMeNow-data";

    /// <summary>The "PingMeNow-data" folder next to the program, when there is one.</summary>
    public static string? PortableDataDirectory(string programFolder)
    {
        try
        {
            string dir = Path.Combine(programFolder, PortableFolderName);
            return Directory.Exists(dir) ? Path.GetFullPath(dir) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Writable folder for the workspace, profiles, settings and logs: where the environment variable
    /// points, else a "PingMeNow-data" folder next to the program, else the user's own application-data folder.
    /// </summary>
    public static string DataDirectory
    {
        get
        {
            string? custom = Environment.GetEnvironmentVariable(DataEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(custom)) custom = Environment.GetEnvironmentVariable(Legacy.DataEnvironmentVariable);

            string dir;
            if (!string.IsNullOrWhiteSpace(custom))
            {
                dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(custom));
            }
            else if (PortableDataDirectory(AppContext.BaseDirectory) is { } portable)
            {
                dir = portable;
            }
            else
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                dir = Path.Combine(appData, DataFolderName);
                if (!_migrationChecked)
                {
                    _migrationChecked = true;
                    MigrateLegacyData(Path.Combine(appData, Legacy.DataFolderName), dir);
                }
            }
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>
    /// The first time the renamed app runs, copies the settings, profiles and history of the earlier
    /// "HopScope" versions into the new folder. The old folder is only read, never changed or removed.
    /// Does nothing when the new folder already exists. Returns true when a copy was made.
    /// </summary>
    public static bool MigrateLegacyData(string legacyFolder, string newFolder)
    {
        string staging = newFolder + ".migrating";
        try
        {
            if (Directory.Exists(newFolder) || !Directory.Exists(legacyFolder)) return false;

            // Copy into a staging folder and rename it at the end, so an interrupted copy is never
            // mistaken for a finished one.
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);
            foreach (string source in Directory.EnumerateFiles(legacyFolder, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(legacyFolder, source);
                if (relative.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || relative.Equals("handoff.txt", StringComparison.OrdinalIgnoreCase)) continue;
                string target = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, overwrite: true);
            }
            Directory.Move(staging, newFolder);
            return true;
        }
        catch (Exception)
        {
            // Starting with fresh settings is better than not starting; the old folder is still intact.
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (Exception) { }
            return false;
        }
    }
}
