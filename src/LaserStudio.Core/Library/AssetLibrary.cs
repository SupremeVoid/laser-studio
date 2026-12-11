using System.Text;
using System.Text.Json;
using LaserStudio.Core.Settings;
using LaserStudio.Core.Vector;

namespace LaserStudio.Core.Library;

public enum AssetKind { Svg, Image, ProjectTemplate }

/// <summary>One graphic (or project template) in the library.</summary>
public sealed class AssetEntry
{
    /// <summary>Stable id: the path relative to the library root ("Frames/heart.svg") or "builtin:&lt;key&gt;".</summary>
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>Subfolder name ("" = library root, <see cref="BuiltInGraphics.Category"/> for built-ins).</summary>
    public string Category { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public AssetKind Kind { get; init; }
    public string FileName { get; init; } = "";
    public long SizeBytes { get; init; }
    public DateTime Modified { get; init; }
    /// <summary>Full path on disk; null for built-ins.</summary>
    public string? FilePath { get; init; }
    public bool IsBuiltIn { get; init; }
    public bool IsReadOnly => IsBuiltIn;
    /// <summary>SVG text for built-ins (null for files – use <see cref="AssetLibrary.ReadBytes"/>).</summary>
    internal string? BuiltInSvg { get; init; }

    public override string ToString() => Name;
}

/// <summary>Sidecar metadata stored next to a library file as "&lt;file&gt;.json".</summary>
public sealed class AssetMetadata
{
    public string? Name { get; set; }
    public List<string> Tags { get; set; } = new();
    public string? Notes { get; set; }
    public DateTime Added { get; set; } = DateTime.Now;
}

/// <summary>
/// Graphics library on disk (default <c>AppPaths.DataRoot/library</c>, created lazily when the first file is added).
/// Categories are first-level subfolders; tags and display names live in sidecar JSON files. Includes the read-only
/// <see cref="BuiltInGraphics"/> starter set. Removed files are moved to a hidden ".trash" folder, not deleted.
/// </summary>
public sealed class AssetLibrary
{
    public const long MaxFileBytes = 50L * 1024 * 1024;
    public const long MaxTemplateBytes = 200L * 1024 * 1024;
    private const string TrashFolder = ".trash";

    private static readonly Dictionary<string, AssetKind> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".svg"] = AssetKind.Svg,
        [".png"] = AssetKind.Image,
        [".jpg"] = AssetKind.Image,
        [".jpeg"] = AssetKind.Image,
        [".bmp"] = AssetKind.Image,
        [".lsproj"] = AssetKind.ProjectTemplate,
    };

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, AllowTrailingCommas = true };

    public string Root { get; }
    public bool IncludeBuiltIns { get; }

    public AssetLibrary(string root, bool includeBuiltIns = true)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A library folder is required.", nameof(root));
        Root = Path.GetFullPath(root);
        IncludeBuiltIns = includeBuiltIns;
    }

    /// <summary>Library at the user's override folder, or <see cref="AppPaths.LibraryDir"/>.</summary>
    public static AssetLibrary CreateDefault(UserSettings? settings = null)
        => new(settings?.ResolveLibraryFolder() ?? AppPaths.LibraryDir);

    public static bool IsSupportedFile(string path) => Extensions.ContainsKey(Path.GetExtension(path ?? ""));

    public static IReadOnlyCollection<string> SupportedExtensions => Extensions.Keys;

    // ───────────── listing ─────────────

    /// <summary>All entries (built-ins first), optionally filtered by category (case-insensitive).</summary>
    public IReadOnlyList<AssetEntry> List(string? category = null)
    {
        var all = new List<AssetEntry>();
        if (IncludeBuiltIns) all.AddRange(BuiltInEntries());
        all.AddRange(FileEntries());
        if (category is not null) all = all.Where(e => string.Equals(e.Category, category, StringComparison.OrdinalIgnoreCase)).ToList();
        return all;
    }

    public IReadOnlyList<string> Categories()
        => List().Select(e => e.Category).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c == BuiltInGraphics.Category ? 0 : 1).ThenBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Case-insensitive search: every whitespace-separated term must appear in the name, file name, category or a tag.</summary>
    public IReadOnlyList<AssetEntry> Search(string? text)
    {
        var terms = (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) return List();
        return List().Where(e => terms.All(t =>
            e.Name.Contains(t, StringComparison.OrdinalIgnoreCase)
            || e.FileName.Contains(t, StringComparison.OrdinalIgnoreCase)
            || e.Category.Contains(t, StringComparison.OrdinalIgnoreCase)
            || e.Tags.Any(tag => tag.Contains(t, StringComparison.OrdinalIgnoreCase)))).ToList();
    }

    public AssetEntry? Find(string id) => List().FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<AssetEntry> BuiltInEntries() => BuiltInGraphics.All.Select(g => new AssetEntry
    {
        Id = "builtin:" + g.Key,
        Name = g.Name,
        Category = BuiltInGraphics.Category,
        Tags = g.Tags,
        Kind = AssetKind.Svg,
        FileName = g.Key + ".svg",
        SizeBytes = Encoding.UTF8.GetByteCount(g.Svg),
        Modified = new DateTime(2026, 12, 10),
        IsBuiltIn = true,
        BuiltInSvg = g.Svg,
    });

    private IEnumerable<AssetEntry> FileEntries()
    {
        if (!Directory.Exists(Root)) yield break;
        var dirs = new List<(string Dir, string Category)> { (Root, "") };
        IEnumerable<string> subdirs;
        try { subdirs = Directory.EnumerateDirectories(Root).ToList(); } catch (IOException) { subdirs = Array.Empty<string>(); } catch (UnauthorizedAccessException) { subdirs = Array.Empty<string>(); }
        foreach (var d in subdirs)
        {
            var name = Path.GetFileName(d);
            if (name.StartsWith('.')) continue;
            try { if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; } catch { continue; }
            dirs.Add((d, name));
        }
        foreach (var (dir, cat) in dirs.OrderBy(x => x.Category, StringComparer.OrdinalIgnoreCase))
        {
            List<string> files;
            try { files = Directory.EnumerateFiles(dir).Where(IsSupportedFile).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var f in files)
            {
                var e = TryEntry(f, cat);
                if (e is not null) yield return e;
            }
        }
    }

    private AssetEntry? TryEntry(string path, string category)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            var meta = ReadMeta(path);
            return new AssetEntry
            {
                Id = Path.GetRelativePath(Root, path).Replace('\\', '/'),
                Name = string.IsNullOrWhiteSpace(meta?.Name) ? Path.GetFileNameWithoutExtension(path) : meta!.Name!,
                Category = category,
                Tags = (meta?.Tags ?? new()).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList(),
                Kind = Extensions[fi.Extension],
                FileName = fi.Name,
                SizeBytes = fi.Length,
                Modified = fi.LastWriteTime,
                FilePath = fi.FullName,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static AssetMetadata? ReadMeta(string assetPath)
    {
        var side = assetPath + ".json";
        try
        {
            if (!File.Exists(side) || new FileInfo(side).Length > 1024 * 1024) return null;
            return JsonSerializer.Deserialize<AssetMetadata>(File.ReadAllText(side), Json);
        }
        catch { return null; } // a broken sidecar never hides the graphic
    }

    private static void WriteMeta(string assetPath, AssetMetadata meta)
    {
        var side = assetPath + ".json";
        var tmp = side + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(meta, Json));
        File.Move(tmp, side, true);
    }

    // ───────────── reading ─────────────

    public byte[] ReadBytes(AssetEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsBuiltIn) return Encoding.UTF8.GetBytes(entry.BuiltInSvg ?? "");
        var path = CheckInside(entry.FilePath);
        long max = entry.Kind == AssetKind.ProjectTemplate ? MaxTemplateBytes : MaxFileBytes;
        if (new FileInfo(path).Length > max) throw new InvalidDataException($"\"{entry.FileName}\" is too large.");
        return File.ReadAllBytes(path);
    }

    /// <summary>SVG text of an SVG entry.</summary>
    public string ReadSvgText(AssetEntry entry)
    {
        if (entry.Kind != AssetKind.Svg) throw new InvalidOperationException($"\"{entry.Name}\" is not an SVG graphic.");
        return entry.IsBuiltIn ? entry.BuiltInSvg ?? "" : Encoding.UTF8.GetString(ReadBytes(entry));
    }

    // ───────────── editing ─────────────

    /// <summary>Copies a file into the library (the source is left untouched).</summary>
    public AssetEntry Add(string sourceFile, string? name = null, string? category = null, IEnumerable<string>? tags = null)
    {
        if (string.IsNullOrWhiteSpace(sourceFile) || !File.Exists(sourceFile)) throw new FileNotFoundException("File not found.", sourceFile);
        if (!IsSupportedFile(sourceFile)) throw new NotSupportedException($"Unsupported file type \"{Path.GetExtension(sourceFile)}\".");
        var fi = new FileInfo(sourceFile);
        long max = Extensions[fi.Extension] == AssetKind.ProjectTemplate ? MaxTemplateBytes : MaxFileBytes;
        if (fi.Length > max) throw new InvalidDataException($"\"{fi.Name}\" is larger than {max / (1024 * 1024)} MB.");
        return Add(File.ReadAllBytes(sourceFile), fi.Name, name ?? Path.GetFileNameWithoutExtension(sourceFile), category, tags);
    }

    /// <summary>Stores bytes as a new library file. <paramref name="fileName"/> supplies the extension (svg/png/jpg/bmp/lsproj).</summary>
    public AssetEntry Add(byte[] bytes, string fileName, string? name = null, string? category = null, IEnumerable<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        if (!Extensions.TryGetValue(ext, out var kind)) throw new NotSupportedException($"Unsupported file type \"{ext}\".");
        long max = kind == AssetKind.ProjectTemplate ? MaxTemplateBytes : MaxFileBytes;
        if (bytes.Length == 0) throw new InvalidDataException("The file is empty.");
        if (bytes.Length > max) throw new InvalidDataException($"The file is larger than {max / (1024 * 1024)} MB.");
        ValidateContent(kind, ext, bytes);

        string display = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(fileName!) : name.Trim();
        string dir = CategoryDir(category);
        string stem = SafeFileStem(display);
        Directory.CreateDirectory(dir);
        string path = UniquePath(dir, stem, ext);
        File.WriteAllBytes(path, bytes);
        var meta = new AssetMetadata { Name = display, Tags = NormalizeTags(tags) };
        WriteMeta(path, meta);
        return TryEntry(path, RelativeCategory(dir)) ?? throw new IOException("The file could not be added to the library.");
    }

    /// <summary>Moves a library file (and its sidecar) to the hidden trash folder. Built-ins cannot be removed.</summary>
    public bool Remove(AssetEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsBuiltIn) throw new InvalidOperationException("Built-in graphics are read-only.");
        var path = CheckInside(entry.FilePath);
        if (!File.Exists(path)) return false;
        var trash = Directory.CreateDirectory(Path.Combine(Root, TrashFolder)).FullName;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var dest = Path.Combine(trash, $"{stamp}_{Path.GetFileName(path)}");
        File.Move(path, dest);
        var side = path + ".json";
        if (File.Exists(side)) { try { File.Move(side, dest + ".json", true); } catch (IOException) { } }
        return true;
    }

    public bool Remove(string id) => Find(id) is { } e && Remove(e);

    /// <summary>Changes the display name and renames the file to match (unique within its folder).</summary>
    public AssetEntry Rename(AssetEntry entry, string newName)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsBuiltIn) throw new InvalidOperationException("Built-in graphics are read-only.");
        if (string.IsNullOrWhiteSpace(newName)) throw new ArgumentException("A name is required.", nameof(newName));
        var path = CheckInside(entry.FilePath);
        if (!File.Exists(path)) throw new FileNotFoundException("The library file no longer exists.", path);
        var dir = Path.GetDirectoryName(path)!;
        var ext = Path.GetExtension(path);
        var meta = ReadMeta(path) ?? new AssetMetadata { Tags = entry.Tags.ToList() };
        meta.Name = newName.Trim();
        var stem = SafeFileStem(newName);
        string target = path;
        if (!string.Equals(Path.GetFileNameWithoutExtension(path), stem, StringComparison.Ordinal))
        {
            target = string.Equals(Path.GetFileNameWithoutExtension(path), stem, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(dir, stem + ext)
                : UniquePath(dir, stem, ext);
            File.Move(path, target);
            var side = path + ".json";
            if (File.Exists(side)) File.Delete(side);
        }
        WriteMeta(target, meta);
        return TryEntry(target, entry.Category) ?? throw new IOException("Rename failed.");
    }

    /// <summary>Replaces the tags of a library file.</summary>
    public AssetEntry SetTags(AssetEntry entry, IEnumerable<string> tags)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsBuiltIn) throw new InvalidOperationException("Built-in graphics are read-only.");
        var path = CheckInside(entry.FilePath);
        var meta = ReadMeta(path) ?? new AssetMetadata { Name = entry.Name };
        meta.Tags = NormalizeTags(tags);
        WriteMeta(path, meta);
        return TryEntry(path, entry.Category) ?? throw new IOException("Updating the tags failed.");
    }

    // ───────────── helpers ─────────────

    private static void ValidateContent(AssetKind kind, string ext, byte[] bytes)
    {
        switch (kind)
        {
            case AssetKind.Svg:
                try { SvgImporter.Parse(Encoding.UTF8.GetString(bytes)); }
                catch (Exception ex) when (ex is System.Xml.XmlException or FormatException)
                {
                    throw new InvalidDataException($"Not a readable SVG file: {ex.Message}", ex);
                }
                break;
            case AssetKind.ProjectTemplate:
                if (bytes.Length < 4 || bytes[0] != (byte)'P' || bytes[1] != (byte)'K') throw new InvalidDataException("Not a Laser Studio project file.");
                break;
            case AssetKind.Image:
                bool ok = ext switch
                {
                    ".png" => Project.GrayPng.IsPng(bytes),
                    ".jpg" or ".jpeg" => bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8,
                    ".bmp" => bytes.Length > 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M',
                    _ => false,
                };
                if (!ok) throw new InvalidDataException($"The file content does not match the \"{ext}\" type.");
                break;
        }
    }

    private string CategoryDir(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return Root;
        var c = category.Trim();
        if (string.Equals(c, BuiltInGraphics.Category, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"\"{BuiltInGraphics.Category}\" is reserved for the starter graphics.", nameof(category));
        var safe = SafeFileStem(c);
        if (safe.StartsWith('.')) safe = safe.TrimStart('.');
        if (safe.Length == 0) throw new ArgumentException("Invalid category name.", nameof(category));
        return Path.Combine(Root, safe);
    }

    private string RelativeCategory(string dir) => string.Equals(Path.GetFullPath(dir).TrimEnd('\\', '/'), Root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) ? "" : Path.GetFileName(dir);

    /// <summary>Guards against entries pointing outside the library root.</summary>
    private string CheckInside(string? path)
    {
        if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("The entry has no file.");
        var full = Path.GetFullPath(path);
        var root = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The file is not inside the library folder.");
        return full;
    }

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>File-system-safe name: invalid characters replaced, no leading/trailing dots or spaces, max 80 chars.</summary>
    public static string SafeFileStem(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }).ToHashSet();
        var sb = new StringBuilder();
        foreach (char c in name ?? "") sb.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);
        var s = sb.ToString();
        while (s.Contains("..")) s = s.Replace("..", "_");
        s = s.Trim().Trim('.').Trim();
        if (s.Length > 80) s = s[..80].TrimEnd('.', ' ');
        if (s.Length == 0 || s.All(c => c == '_')) s = "graphic";
        if (ReservedNames.Contains(s)) s = "_" + s;
        return s;
    }

    private static string UniquePath(string dir, string stem, string ext)
    {
        string p = Path.Combine(dir, stem + ext);
        for (int n = 2; File.Exists(p) || File.Exists(p + ".json"); n++) p = Path.Combine(dir, $"{stem} ({n}){ext}");
        return p;
    }

    private static List<string> NormalizeTags(IEnumerable<string>? tags)
        => (tags ?? Array.Empty<string>())
            .SelectMany(t => (t ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            .Select(t => t.Trim())
            .Where(t => t.Length > 0 && t.Length <= 50)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToList();
}
