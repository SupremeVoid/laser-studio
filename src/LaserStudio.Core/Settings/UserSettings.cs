using System.Text.Json;
using System.Text.Json.Serialization;

namespace LaserStudio.Core.Settings;

public enum StartFrom { Absolute, CurrentPosition }

public sealed class UserSettings
{
    public string? LastPort { get; set; }
    public bool AutoConnect { get; set; }
    public string ActiveModuleId { get; set; } = "t1pro-1600mw";
    public int StreamWindowBytes { get; set; } = 127;
    public double WatchdogSeconds { get; set; } = 3;
    public double JogStepMm { get; set; } = 1;
    public double JogFeed { get; set; } = 1000;
    public double FrameFeed { get; set; } = 1000;
    public StartFrom StartFrom { get; set; } = StartFrom.Absolute;
    public bool ReturnToOriginAfterJob { get; set; } = true;
    public double SimulatorTimeScale { get; set; } = 1;
    /// <summary>Minutes between "are you still there?" prompts during jobs (0 = off).</summary>
    public int PresenceCheckMinutes { get; set; } = 10;
    public DateTime? SafetyAcknowledged { get; set; }
    public bool ShowTravelMoves { get; set; } = true;
    /// <summary>Default: every job is a dry run (laser off) until the user unticks it in the start dialog.</summary>
    public bool DefaultDryRun { get; set; } = true;
    public string Theme { get; set; } = "Dark";

    /// <summary>Most recently used project files (full paths), most recent first, at most <see cref="MaxRecentProjects"/>.</summary>
    public List<string> RecentProjects { get; set; } = new();
    /// <summary>Folder of the last opened/saved project (for file dialogs).</summary>
    public string? LastProjectFolder { get; set; }
    /// <summary>Optional override for the graphics library folder; null = <see cref="AppPaths.LibraryDir"/>.</summary>
    public string? LibraryFolder { get; set; }

    public const int MaxRecentProjects = 10;

    /// <summary>Moves (or inserts) a project to the top of the recent list and remembers its folder.</summary>
    public void AddRecentProject(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string full;
        try { full = Path.GetFullPath(path); } catch { return; }
        RecentProjects ??= new();
        RecentProjects.RemoveAll(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
        RecentProjects.Insert(0, full);
        if (RecentProjects.Count > MaxRecentProjects) RecentProjects.RemoveRange(MaxRecentProjects, RecentProjects.Count - MaxRecentProjects);
        try { LastProjectFolder = Path.GetDirectoryName(full); } catch { }
    }

    public bool RemoveRecentProject(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || RecentProjects is null) return false;
        string full;
        try { full = Path.GetFullPath(path); } catch { full = path; }
        return RecentProjects.RemoveAll(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    /// <summary>Removes blank, duplicate and (optionally) missing entries and enforces the size cap. Called by <see cref="Load"/>.</summary>
    public void PruneRecentProjects(bool dropMissing = true)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var p in RecentProjects ?? new())
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            string full;
            try { full = Path.GetFullPath(p); } catch { continue; }
            if (!seen.Add(full)) continue;
            if (dropMissing && !File.Exists(full)) continue;
            list.Add(full);
            if (list.Count == MaxRecentProjects) break;
        }
        RecentProjects = list;
    }

    /// <summary>The graphics library folder: <see cref="LibraryFolder"/> if set, else <see cref="AppPaths.LibraryDir"/>. Not created.</summary>
    public string ResolveLibraryFolder() => string.IsNullOrWhiteSpace(LibraryFolder) ? AppPaths.LibraryDir : LibraryFolder!;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static UserSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(path), Json) ?? new();
                // No existence check at startup: entries on a removable drive or an offline share must survive (they
                // are shown disabled in the menu and removed only when opening them fails), and File.Exists on an
                // unreachable network path can block for a long time.
                s.PruneRecentProjects(dropMissing: false);
                return s;
            }
        }
        catch { }
        return new UserSettings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, true);
    }
}

/// <summary>Portable data location: ./data next to the executable when writable, else %APPDATA%\LaserStudio.</summary>
public static class AppPaths
{
    private static string? _root;

    public static string DataRoot
    {
        get
        {
            if (_root is not null) return _root;
            var local = Path.Combine(AppContext.BaseDirectory, "data");
            try
            {
                Directory.CreateDirectory(local);
                var probe = Path.Combine(local, ".write-test");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                _root = local;
            }
            catch
            {
                _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LaserStudio");
                Directory.CreateDirectory(_root);
            }
            return _root;
        }
    }

    public static string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public static string ProfilesFile => Path.Combine(DataRoot, "profiles.json");
    public static string LogDir => Directory.CreateDirectory(Path.Combine(DataRoot, "logs")).FullName;
    public static string BackupDir => Directory.CreateDirectory(Path.Combine(DataRoot, "backups")).FullName;
    /// <summary>Default graphics library folder (created lazily by the library when something is added).</summary>
    public static string LibraryDir => Path.Combine(DataRoot, "library");
    /// <summary>Suggested default folder for project files (not created here).</summary>
    public static string ProjectsDir => Path.Combine(DataRoot, "projects");
}
