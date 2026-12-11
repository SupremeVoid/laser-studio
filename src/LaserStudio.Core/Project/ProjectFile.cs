using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Settings;
using LaserStudio.Core.Vector;

namespace LaserStudio.Core.Project;

/// <summary>Job options stored in a project.</summary>
public sealed class ProjectJobOptions
{
    public bool ReturnToOrigin { get; set; } = true;
    /// <summary>Origin mode: absolute bed coordinates or the work origin (G54).</summary>
    public StartFrom OriginMode { get; set; } = StartFrom.Absolute;
    public ProjectJobOptions Clone() => (ProjectJobOptions)MemberwiseClone();
}

/// <summary>
/// Informational snapshot of convenience settings at save time. Safety-relevant settings (dry-run default, watchdog,
/// auto-connect, port, presence checks, streaming) are deliberately NOT stored and never restored from a file.
/// </summary>
public sealed class ProjectSettingsSnapshot
{
    public string? ActiveModuleId { get; set; }
    public StartFrom StartFrom { get; set; } = StartFrom.Absolute;
    public bool ReturnToOriginAfterJob { get; set; } = true;
    public double JogStepMm { get; set; } = 1;
    public bool ShowTravelMoves { get; set; } = true;

    public static ProjectSettingsSnapshot From(UserSettings s) => new()
    {
        ActiveModuleId = s.ActiveModuleId,
        StartFrom = s.StartFrom,
        ReturnToOriginAfterJob = s.ReturnToOriginAfterJob,
        JogStepMm = s.JogStepMm,
        ShowTravelMoves = s.ShowTravelMoves,
    };

    /// <summary>Applies only harmless view/convenience values (jog step, travel-move display). Never touches safety settings.</summary>
    public void ApplyConvenienceTo(UserSettings s)
    {
        if (double.IsFinite(JogStepMm) && JogStepMm >= 0.01 && JogStepMm <= 50) s.JogStepMm = JogStepMm;
        s.ShowTravelMoves = ShowTravelMoves;
    }
}

/// <summary>Everything a .lsproj file contains: material, placed items (with full profiles and sources) and job options.</summary>
public sealed class ProjectDocument
{
    public int SchemaVersion { get; set; } = ProjectFile.CurrentSchemaVersion;
    /// <summary>Version of the app that wrote the file (informational).</summary>
    public string AppVersion { get; set; } = ProjectFile.AppVersionString;
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime Modified { get; set; } = DateTime.Now;
    public string Name { get; set; } = "Untitled";
    public string Notes { get; set; } = "";
    /// <summary>Laser module the project was made for (the machine cannot detect it – ask the user to confirm on load).</summary>
    public string? ModuleId { get; set; }
    /// <summary>The placed workpiece, or null when none was placed.</summary>
    public MaterialPiece? Material { get; set; }
    public List<DesignItem> Items { get; set; } = new();
    public ProjectJobOptions Options { get; set; } = new();
    public ProjectSettingsSnapshot? Settings { get; set; }
    /// <summary>Problems found while loading (repaired values, skipped items, newer schema…). Empty after a clean load.</summary>
    public List<string> LoadWarnings { get; } = new();
    /// <summary>Full path of the file this document was loaded from / last saved to.</summary>
    public string? FilePath { get; set; }
}

/// <summary>A project file could not be read or written. The message is suitable for showing to the user.</summary>
public sealed class ProjectFileException : Exception
{
    public ProjectFileException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed class ProjectLoadOptions
{
    /// <summary>Decoder for embedded original images (JPG/BMP/…); null = <see cref="ProjectFile.DefaultImageDecoder"/>, then the built-in PNG decoder.</summary>
    public IImageDecoder? ImageDecoder { get; set; }
    /// <summary>Regenerates a parametric shape when a file stores only the ShapeSpec; null = <see cref="ProjectFile.DefaultShapeBuilder"/>.</summary>
    public Func<ShapeSpec, List<Polyline>>? ShapeBuilder { get; set; }
    public double BedWidthMm { get; set; } = 55;
    public double BedHeightMm { get; set; } = 55;
    public long MaxUncompressedBytes { get; set; } = ProjectFile.DefaultMaxUncompressedBytes;
    public int MaxEntries { get; set; } = ProjectFile.DefaultMaxEntries;
}

public sealed class ProjectSaveOptions
{
    /// <summary>Encoder for the working raster of image items; null = <see cref="ProjectFile.DefaultImageEncoder"/>, then the built-in PNG encoder.</summary>
    public IImageEncoder? ImageEncoder { get; set; }
}

/// <summary>
/// Reads and writes Laser Studio project files (.lsproj): a ZIP with <c>project.json</c> plus <c>assets/</c>.
/// <para>
/// Image items store the original file bytes (<c>assets/&lt;id&gt;.&lt;ext&gt;</c>, when known) AND the exact working raster
/// (<c>assets/&lt;id&gt;.raster.png</c>), so a project reproduces exactly what was previewed even if the original was
/// rotated/downscaled and without needing a WPF decoder. Vector items store their polylines plus the parametric
/// ShapeSpec, the original SVG (<c>assets/&lt;id&gt;.svg</c>) and/or the text parameters.
/// </para>
/// Loading is defensive: unsafe entry names (zip-slip), oversized/bomb archives and corrupt data are rejected with a
/// <see cref="ProjectFileException"/>; bad values inside items are repaired, reported in
/// <see cref="ProjectDocument.LoadWarnings"/>, and the affected items are disabled (excluded from jobs) until checked.
/// </summary>
public static class ProjectFile
{
    public const string Extension = ".lsproj";
    public const string FileFilter = "Laser Studio project (*.lsproj)|*.lsproj";
    public const int CurrentSchemaVersion = 1;
    public const long DefaultMaxUncompressedBytes = 200L * 1024 * 1024;
    public const int DefaultMaxEntries = 2000;
    private const long MaxJsonBytes = 64L * 1024 * 1024;
    private const long MaxSvgBytes = 32L * 1024 * 1024;
    private const int MaxTotalPoints = 5_000_000;
    /// <summary>Most items a project may contain (more are skipped with a warning).</summary>
    public const int MaxItems = 10_000;
    /// <summary>Decoded pixels allowed for the whole project (all image items together; shared assets count once).</summary>
    public const long MaxProjectPixels = 64L * 1024 * 1024;
    /// <summary>Largest working raster accepted per image (the app never makes rasters above 2200 px per side).</summary>
    public const long MaxRasterPixels = 2200L * 2200 * 4;
    /// <summary>Largest parametric shape width/height (mm) read from a file. The outline is fitted to the item box anyway.</summary>
    public const double MaxShapeSizeMm = 10_000;
    /// <summary>Value of the material "coordinates" field: the position is in machine (bed) coordinates.</summary>
    private const string MaterialMachineCoordinates = "machine";
    private const int MaxStringLength = 1_000_000;
    private const string ProjectEntry = "project.json";

    /// <summary>App-wide decoder for embedded images (the WPF app sets this at startup).</summary>
    public static IImageDecoder? DefaultImageDecoder { get; set; }
    /// <summary>App-wide PNG encoder (optional; the built-in <see cref="GrayPng"/> is used otherwise).</summary>
    public static IImageEncoder? DefaultImageEncoder { get; set; }
    /// <summary>App-wide shape generator used when a file stores only a ShapeSpec. Defaults to
    /// <see cref="ShapeFactory.Build(ShapeSpec)"/>; set to null to skip shape-only items instead.</summary>
    public static Func<ShapeSpec, List<Polyline>>? DefaultShapeBuilder { get; set; } = ShapeFactory.Build;

    public static string AppVersionString => typeof(ProjectFile).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static readonly JsonSerializerOptions WriteJson = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonSerializerOptions ReadJson = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    // ───────────────────────────── save ─────────────────────────────

    public static void Save(ProjectDocument doc, string path) => Save(doc, path, null);

    /// <summary>
    /// Writes the project atomically: a temp file in the same folder is written and verified, the previous file is kept
    /// as <c>&lt;path&gt;.bak</c>, then the temp file replaces the target.
    /// </summary>
    public static void Save(ProjectDocument doc, string path, ProjectSaveOptions? options)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A file path is required.", nameof(path));
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full) ?? throw new ArgumentException("Invalid path.", nameof(path));
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(full) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        var created = doc.Created;
        var modified = doc.Modified;
        try
        {
            doc.Modified = DateTime.Now;
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Save(doc, fs, options);
                fs.Flush(true);
            }
            // Never replace a good file with one we cannot read back.
            using (var check = File.OpenRead(tmp))
                Load(check, new ProjectLoadOptions { ImageDecoder = GrayPng.Instance, ShapeBuilder = _ => new List<Polyline>() });
            if (File.Exists(full)) File.Copy(full, full + ".bak", true);
            File.Move(tmp, full, true);
            doc.FilePath = full;
        }
        catch (Exception ex)
        {
            doc.Created = created;
            doc.Modified = modified;
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            if (ex is ProjectFileException) throw;
            throw new ProjectFileException($"Could not save the project to \"{full}\": {ex.Message}", ex);
        }
    }

    /// <summary>Writes the project ZIP to a stream (left open).</summary>
    public static void Save(ProjectDocument doc, Stream output, ProjectSaveOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(output);
        var encoder = options?.ImageEncoder ?? DefaultImageEncoder ?? GrayPng.Instance;
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var pj = new ProjectJson
        {
            SchemaVersion = CurrentSchemaVersion,
            AppVersion = AppVersionString,
            Created = doc.Created,
            Modified = doc.Modified,
            Name = doc.Name,
            Notes = doc.Notes,
            ModuleId = doc.ModuleId,
            Material = doc.Material is null ? null : MaterialJson.From(doc.Material),
            Options = doc.Options ?? new(),
            Settings = doc.Settings,
            Items = new(),
        };
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (var it in doc.Items ?? new())
        {
            if (it is null) continue;
            index++;
            string baseName = AssetBaseName(it.Id, index, usedNames);
            var j = new ItemJson
            {
                Id = it.Id, Name = it.Name, X = it.X, Y = it.Y, Width = it.Width, Height = it.Height, RotationDeg = it.RotationDeg,
                MirrorX = it.MirrorX, MirrorY = it.MirrorY, Locked = it.Locked, Enabled = it.Enabled, LockAspect = it.LockAspect,
                Profile = it.Profile,
            };
            switch (it)
            {
                case ImageItem img:
                    j.Type = "image";
                    j.Adjust = img.Adjust;
                    j.SourceFileName = img.SourceFileName;
                    j.PixelWidth = img.Source.Width;
                    j.PixelHeight = img.Source.Height;
                    if (img.SourceBytes is { Length: > 0 } src)
                    {
                        j.SourceAsset = $"assets/{baseName}.{ImageExtension(img.SourceFileName, src)}";
                        WriteEntry(zip, j.SourceAsset, src, CompressionLevel.Fastest);
                    }
                    j.RasterAsset = $"assets/{baseName}.raster.png";
                    WriteEntry(zip, j.RasterAsset, encoder.EncodePng(img.Source), CompressionLevel.NoCompression);
                    break;
                case VectorItem vec:
                    j.Type = "vector";
                    j.Shape = vec.Shape;
                    j.TextSpecJson = vec.TextSpecJson;
                    j.VectorSource = vec.Shape is not null ? "shape" : vec.TextSpecJson is not null ? "text" : vec.SourceSvg is not null ? "svg" : "paths";
                    if (vec.SourceSvg is not null)
                    {
                        j.SvgAsset = $"assets/{baseName}.svg";
                        WriteEntry(zip, j.SvgAsset, Encoding.UTF8.GetBytes(vec.SourceSvg), CompressionLevel.Optimal);
                    }
                    j.Paths = vec.Paths.Select(PolylineJson.From).ToList();
                    break;
                default:
                    continue;
            }
            pj.Items.Add(j);
        }
        WriteEntry(zip, ProjectEntry, JsonSerializer.SerializeToUtf8Bytes(pj, WriteJson), CompressionLevel.Optimal);
    }

    private static void WriteEntry(ZipArchive zip, string name, byte[] data, CompressionLevel level)
    {
        var e = zip.CreateEntry(name, level);
        e.LastWriteTime = DateTimeOffset.Now;
        using var s = e.Open();
        s.Write(data);
    }

    private static string AssetBaseName(string? id, int index, HashSet<string> used)
    {
        var sb = new StringBuilder();
        foreach (char c in id ?? "")
            if (sb.Length < 64 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) sb.Append(c);
        string b = sb.Length > 0 ? sb.ToString() : $"item{index}";
        string name = b;
        for (int n = 2; !used.Add(name); n++) name = $"{b}_{n}";
        return name;
    }

    private static readonly HashSet<string> KnownImageExt = new(StringComparer.OrdinalIgnoreCase) { "png", "jpg", "jpeg", "bmp", "gif", "tif", "tiff", "webp" };

    private static string ImageExtension(string? fileName, byte[] bytes)
    {
        var ext = Path.GetExtension(fileName ?? "").TrimStart('.').ToLowerInvariant();
        if (KnownImageExt.Contains(ext)) return ext;
        if (GrayPng.IsPng(bytes)) return "png";
        if (bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8) return "jpg";
        if (bytes.Length > 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M') return "bmp";
        if (bytes.Length > 3 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F') return "gif";
        return "bin";
    }

    // ───────────────────────────── load ─────────────────────────────

    public static ProjectDocument Load(string path) => Load(path, null);

    public static ProjectDocument Load(string path, ProjectLoadOptions? options)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ProjectFileException("No project file was given.");
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) { throw new ProjectFileException($"Invalid project path \"{path}\".", ex); }
        if (!File.Exists(full)) throw new ProjectFileException($"Project file not found: \"{full}\".");
        options ??= new ProjectLoadOptions();
        try
        {
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length > options.MaxUncompressedBytes) throw new ProjectFileException($"\"{Path.GetFileName(full)}\" is larger than the {options.MaxUncompressedBytes / (1024 * 1024)} MB project limit.");
            var doc = Load(fs, options);
            doc.FilePath = full;
            return doc;
        }
        catch (ProjectFileException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ProjectFileException($"Could not read \"{full}\": {ex.Message}", ex);
        }
    }

    /// <summary>Reads a project from a stream (left open). Throws <see cref="ProjectFileException"/> for unreadable/unsafe files.</summary>
    public static ProjectDocument Load(Stream input, ProjectLoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        options ??= new ProjectLoadOptions();
        try
        {
            return LoadCore(input, options);
        }
        catch (ProjectFileException) { throw; }
        catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException or NotSupportedException or ArgumentException or FormatException)
        {
            throw new ProjectFileException($"The project file is corrupt or not a Laser Studio project ({ex.Message}).", ex);
        }
    }

    private sealed class Budget
    {
        public long Remaining;
        /// <summary>Decoded pixels still allowed (decompression-bomb guard for the PNG data itself).</summary>
        public long PixelsRemaining = MaxProjectPixels;
        /// <summary>Assets read so far, by entry name: a second reference shares the bytes instead of reading them again.</summary>
        public readonly Dictionary<string, byte[]> Assets = new(StringComparer.Ordinal);
        /// <summary>Decoded images by asset name: items sharing an asset share one image (pixels are charged once).</summary>
        public readonly Dictionary<string, GrayImage?> Images = new(StringComparer.Ordinal);
        /// <summary>Parsed SVG outlines by asset name (parsed once per load).</summary>
        public readonly Dictionary<string, List<Polyline>?> Svgs = new(StringComparer.Ordinal);
        public Budget(long max) { Remaining = max; }
    }

    private static ProjectDocument LoadCore(Stream input, ProjectLoadOptions options)
    {
        ZipArchive zip;
        try { zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true); }
        catch (InvalidDataException ex) { throw new ProjectFileException("The file is not a valid Laser Studio project (not a ZIP archive or damaged).", ex); }
        using (zip)
        {
            if (zip.Entries.Count > options.MaxEntries)
                throw new ProjectFileException($"The project contains too many entries ({zip.Entries.Count} > {options.MaxEntries}).");
            long declared = 0;
            foreach (var e in zip.Entries)
            {
                if (!IsSafeEntryName(e.FullName))
                    throw new ProjectFileException($"The project contains an unsafe entry path (\"{Truncate(e.FullName, 80)}\") and was rejected.");
                declared += e.Length;
                if (declared > options.MaxUncompressedBytes)
                    throw new ProjectFileException($"The project unpacks to more than {options.MaxUncompressedBytes / (1024 * 1024)} MB and was rejected.");
            }
            var budget = new Budget(options.MaxUncompressedBytes);
            var pjEntry = zip.GetEntry(ProjectEntry) ?? throw new ProjectFileException("The file is not a Laser Studio project (project.json is missing).");
            var bytes = ReadBounded(pjEntry, budget, MaxJsonBytes);
            JsonDocument json;
            try
            {
                json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 64 });
            }
            catch (JsonException ex) { throw new ProjectFileException($"project.json is damaged: {ex.Message}", ex); }
            using (json)
            {
                if (json.RootElement.ValueKind != JsonValueKind.Object) throw new ProjectFileException("project.json is damaged (no project object).");
                return Build(json.RootElement, zip, budget, options);
            }
        }
    }

    private static ProjectDocument Build(JsonElement root, ZipArchive zip, Budget budget, ProjectLoadOptions options)
    {
        var doc = new ProjectDocument();
        var warn = doc.LoadWarnings;
        double bedW = double.IsFinite(options.BedWidthMm) && options.BedWidthMm > 0 ? options.BedWidthMm : 55;
        double bedH = double.IsFinite(options.BedHeightMm) && options.BedHeightMm > 0 ? options.BedHeightMm : 55;

        int schema = Get<int?>(root, "schemaVersion", warn) ?? 0;
        if (schema <= 0) { warn.Add("The project has no schema version; it was read as version 1."); schema = 1; }
        // A newer format may change what a field means (units, origin, rotation, power…): never burn it as read.
        bool newer = schema > CurrentSchemaVersion;
        if (newer) warn.Add($"Written by a newer Laser Studio (format {schema}) – unknown data was ignored and all objects were excluded from the job; check them before re-enabling.");
        doc.SchemaVersion = schema;
        doc.AppVersion = Truncate(Get<string>(root, "appVersion", warn) ?? "", 64);
        doc.Created = Get<DateTime?>(root, "created", warn) ?? DateTime.Now;
        doc.Modified = Get<DateTime?>(root, "modified", warn) ?? doc.Created;
        doc.Name = Truncate(Get<string>(root, "name", warn) ?? "Untitled", 200);
        doc.Notes = Truncate(Get<string>(root, "notes", warn) ?? "", 100_000);
        doc.ModuleId = Get<string>(root, "moduleId", warn) is string mid ? Truncate(mid, 100) : null;
        doc.Options = Get<ProjectJobOptions>(root, "options", warn) ?? new ProjectJobOptions();
        if (!Enum.IsDefined(doc.Options.OriginMode)) { warn.Add("Unknown origin mode – reset to absolute."); doc.Options.OriginMode = StartFrom.Absolute; }
        doc.Settings = Get<ProjectSettingsSnapshot>(root, "settings", warn);
        bool absolute = doc.Options.OriginMode == StartFrom.Absolute;

        if (Get<MaterialJson>(root, "material", warn) is MaterialJson mj) doc.Material = BuildMaterial(mj, bedW, bedH, absolute, warn);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        int totalPoints = 0;
        if (TryGetProperty(root, "items", out var items))
        {
            if (items.ValueKind != JsonValueKind.Array) warn.Add("The item list is damaged and was ignored.");
            else
            {
                int n = 0;
                foreach (var el in items.EnumerateArray())
                {
                    n++;
                    if (n > MaxItems)
                    {
                        warn.Add($"The project has more than {MaxItems:N0} objects – the rest were skipped.");
                        break;
                    }
                    ItemJson? ij;
                    try { ij = el.Deserialize<ItemJson>(ReadJson); }
                    catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
                    {
                        warn.Add($"Item #{n} is damaged and was skipped ({ex.Message}).");
                        continue;
                    }
                    if (ij is null) { warn.Add($"Item #{n} is empty and was skipped."); continue; }
                    try
                    {
                        var item = BuildItem(ij, n, zip, budget, options, bedW, bedH, absolute, warn, ref totalPoints);
                        if (item is null) continue;
                        if (newer) item.Enabled = false;
                        if (string.IsNullOrWhiteSpace(item.Id) || !ids.Add(item.Id))
                        {
                            item.Id = Guid.NewGuid().ToString("N");
                            ids.Add(item.Id);
                            warn.Add($"\"{item.Name}\": duplicate or missing id – a new one was assigned.");
                        }
                        doc.Items.Add(item);
                    }
                    catch (ProjectFileException) { throw; }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        warn.Add($"Item #{n} (\"{Truncate(ij.Name ?? "", 60)}\") could not be restored and was skipped ({ex.Message}).");
                    }
                }
            }
        }
        return doc;
    }

    private static MaterialPiece BuildMaterial(MaterialJson mj, double bedW, double bedH, bool absolute, List<string> warn)
    {
        // The material lies still on the bed, so its position is stored in machine (bed) coordinates. Files written
        // before this field existed stored work coordinates; with the absolute origin (no work offset) they are the
        // same, otherwise the old position may be off by the work offset at the time.
        if (!string.Equals(mj.Coordinates, MaterialMachineCoordinates, StringComparison.OrdinalIgnoreCase) && !absolute)
            warn.Add("Material: the position was saved relative to the work origin by an older version and is now read as a bed position. Check the material placement (Frame material).");
        var m = new MaterialPiece
        {
            Name = Truncate(mj.Name ?? "Material", 200),
            Kind = Truncate(mj.Kind ?? "", 200),
            Shape = mj.Shape,
            X = mj.X, Y = mj.Y, Width = mj.Width, Height = mj.Height,
            ThicknessMm = mj.ThicknessMm, EdgeMarginMm = mj.EdgeMarginMm, Locked = mj.Locked,
        };
        var defaults = new MaterialPiece();
        if (!Enum.IsDefined(m.Shape)) { m.Shape = MaterialShape.Rectangle; warn.Add("Material: unknown shape – reset to rectangle."); }
        if (!double.IsFinite(m.Width) || m.Width <= 0 || !double.IsFinite(m.Height) || m.Height <= 0)
        {
            warn.Add("Material: invalid size – reset to the default size. Check the material placement.");
            m.Width = defaults.Width; m.Height = defaults.Height;
        }
        if (m.Width > bedW || m.Height > bedH) warn.Add($"Material ({m.Width:0.##} × {m.Height:0.##} mm) is larger than the {bedW:0.##} × {bedH:0.##} mm bed.");
        if (!double.IsFinite(m.ThicknessMm) || m.ThicknessMm < 0 || m.ThicknessMm > ProfileRules.MaxThicknessMm)
        {
            warn.Add($"Material: thickness must be 0–{ProfileRules.MaxThicknessMm:0} mm – it was reset.");
            m.ThicknessMm = double.IsFinite(m.ThicknessMm) ? Math.Clamp(m.ThicknessMm, 0, ProfileRules.MaxThicknessMm) : defaults.ThicknessMm;
        }
        if (!double.IsFinite(m.EdgeMarginMm) || m.EdgeMarginMm < 0 || m.EdgeMarginMm > Math.Min(m.Width, m.Height) / 2)
        {
            warn.Add("Material: invalid edge margin – it was reset.");
            m.EdgeMarginMm = double.IsFinite(m.EdgeMarginMm) ? Math.Clamp(m.EdgeMarginMm, 0, Math.Min(m.Width, m.Height) / 2) : defaults.EdgeMarginMm;
        }
        if (!double.IsFinite(m.X) || !double.IsFinite(m.Y))
        {
            warn.Add("Material: invalid position – it was moved to the bed origin. Check the material placement.");
            if (!double.IsFinite(m.X)) m.X = 0;
            if (!double.IsFinite(m.Y)) m.Y = 0;
        }
        if (OutsideBed(new Rect(m.X, m.Y, m.X + m.Width, m.Y + m.Height), bedW, bedH, out bool fully))
        {
            if (fully)
            {
                m.X = Math.Clamp(m.X, 0, Math.Max(0, bedW - m.Width));
                m.Y = Math.Clamp(m.Y, 0, Math.Max(0, bedH - m.Height));
                warn.Add("Material was completely outside the bed and was moved onto it. Check the material placement.");
            }
            else warn.Add("Material extends beyond the bed. Check the material placement.");
        }
        return m;
    }

    private static DesignItem? BuildItem(ItemJson j, int n, ZipArchive zip, Budget budget, ProjectLoadOptions options,
        double bedW, double bedH, bool absolute, List<string> warn, ref int totalPoints)
    {
        string label = string.IsNullOrWhiteSpace(j.Name) ? $"Item #{n}" : $"\"{Truncate(j.Name, 60)}\"";
        var issues = new List<string>();   // repairs that disable the item
        var notes = new List<string>();    // informational
        DesignItem item;
        switch ((j.Type ?? "").Trim().ToLowerInvariant())
        {
            case "image":
                {
                    byte[]? original = null;
                    GrayImage? img = null;
                    if (j.SourceAsset is not null) original = ReadAsset(zip, j.SourceAsset, budget, options.MaxUncompressedBytes, label, warn);
                    bool overBudget = false;
                    if (j.RasterAsset is not null)
                        img = DecodeAsset(zip, j.RasterAsset, budget, options, label, warn, preferPng: true, ref overBudget);
                    if (img is null && original is not null && !overBudget)
                    {
                        img = DecodeAsset(zip, j.SourceAsset!, budget, options, label, warn, preferPng: false, ref overBudget);
                        if (img is not null && j.RasterAsset is not null) notes.Add("the working raster was unreadable – the image was rebuilt from the original file");
                    }
                    if (img is null)
                    {
                        warn.Add(overBudget
                            ? $"{label}: the project's images are larger than allowed ({MaxProjectPixels / (1024 * 1024)} megapixels in total, {MaxRasterPixels / 1_000_000.0:0.#} per image) – item skipped."
                            : $"{label}: the image could not be restored (missing or unreadable picture data) – item skipped.");
                        return null;
                    }
                    var adj = j.Adjust ?? new ImageAdjustments();
                    if (ProfileRules.SanitizeImageAdjust(adj)) notes.Add("image adjustments were out of range and were clamped");
                    item = new ImageItem
                    {
                        Source = img,
                        SourceBytes = original,
                        SourceFileName = j.SourceFileName is null ? null : Truncate(Path.GetFileName(j.SourceFileName), 260),
                        Adjust = adj,
                    };
                    break;
                }
            case "vector":
                {
                    List<Polyline>? paths = null;
                    string? svg = null;
                    if (j.SvgAsset is not null && ReadAsset(zip, j.SvgAsset, budget, MaxSvgBytes, label, warn) is byte[] svgBytes)
                        svg = Encoding.UTF8.GetString(svgBytes);
                    bool tooManyPoints = false;
                    // Outlines rebuilt from the SVG or the shape parameters count against the same point budget as
                    // stored polylines (a tiny file must not expand into hundreds of millions of points).
                    List<Polyline>? Charge(List<Polyline> rebuilt, ref int total)
                    {
                        long count = rebuilt.Sum(p => (long)p.Points.Count);
                        if (total + count > MaxTotalPoints) { tooManyPoints = true; return null; }
                        total += (int)count;
                        return rebuilt;
                    }
                    if (j.Paths is { Count: > 0 })
                    {
                        paths = new List<Polyline>();
                        bool dropped = false;
                        foreach (var pj in j.Paths)
                        {
                            var pl = pj?.ToPolyline(ref dropped);
                            if (pl is null || pl.Points.Count < 2) { dropped |= pj is not null; continue; }
                            if (totalPoints + pl.Points.Count > MaxTotalPoints) { issues.Add("too many vector points – the artwork was truncated"); break; }
                            totalPoints += pl.Points.Count;
                            paths.Add(pl);
                        }
                        if (dropped) issues.Add("some vector points were invalid and were removed");
                        if (paths.Count == 0) paths = null;
                    }
                    var shape = j.Shape is null ? null : SanitizeShape(j.Shape, notes);
                    if (paths is null && svg is not null && j.SvgAsset is not null)
                    {
                        if (!budget.Svgs.TryGetValue(j.SvgAsset, out var parsed))
                        {
                            try
                            {
                                var r = SvgImporter.Parse(svg);
                                parsed = r.Polylines.Count > 0 ? r.Polylines : null;
                            }
                            catch (Exception ex) when (ex is System.Xml.XmlException or FormatException)
                            {
                                notes.Add($"the embedded SVG is unreadable ({ex.Message})");
                                parsed = null;
                            }
                            budget.Svgs[j.SvgAsset] = parsed;
                        }
                        if (parsed is not null && Charge(parsed.Select(p => new Polyline(p.Points, p.Closed)).ToList(), ref totalPoints) is { } fromSvg)
                        {
                            paths = fromSvg;
                            notes.Add("the outline was rebuilt from the embedded SVG");
                        }
                    }
                    if (paths is null && !tooManyPoints && shape is not null && (options.ShapeBuilder ?? DefaultShapeBuilder) is { } build)
                    {
                        var built = build(shape);
                        if (built is { Count: > 0 } && Charge(built, ref totalPoints) is { } fromShape) { paths = fromShape; notes.Add("the outline was rebuilt from the shape parameters"); }
                    }
                    if (paths is null)
                    {
                        warn.Add(tooManyPoints
                            ? $"{label}: the project has too many vector points (more than {MaxTotalPoints:N0}) – item skipped."
                            : $"{label}: no usable vector data – item skipped.");
                        return null;
                    }
                    item = new VectorItem
                    {
                        Paths = paths,
                        Shape = shape,
                        SourceSvg = svg,
                        TextSpecJson = j.TextSpecJson is null ? null : Truncate(j.TextSpecJson, MaxStringLength),
                    };
                    break;
                }
            default:
                warn.Add($"{label}: unknown item type \"{Truncate(j.Type ?? "", 30)}\" – item skipped.");
                return null;
        }

        item.Id = string.IsNullOrWhiteSpace(j.Id) ? "" : Truncate(j.Id, 100);
        item.Name = Truncate(j.Name ?? "", 300);
        item.MirrorX = j.MirrorX;
        item.MirrorY = j.MirrorY;
        item.Locked = j.Locked;
        item.Enabled = j.Enabled;
        item.LockAspect = j.LockAspect;

        // Placement.
        double x = j.X, y = j.Y, w = j.Width, h = j.Height, rot = j.RotationDeg;
        if (!double.IsFinite(x) || !double.IsFinite(y)) { issues.Add("invalid position (reset to 0)"); if (!double.IsFinite(x)) x = 0; if (!double.IsFinite(y)) y = 0; }
        if (!double.IsFinite(w) || w <= 0 || !double.IsFinite(h) || h <= 0)
        {
            issues.Add("invalid size (reset)");
            w = Math.Min(20, bedW);
            h = item.NativeAspect is double a && double.IsFinite(a) && a > 0 ? w / a : w;
        }
        if (!double.IsFinite(rot)) { issues.Add("invalid rotation (reset to 0°)"); rot = 0; }
        else rot %= 360;
        item.X = x; item.Y = y; item.Width = w; item.Height = h; item.RotationDeg = rot;
        if (absolute && OutsideBed(RotatedBounds(item), bedW, bedH, out bool fully))
        {
            if (fully)
            {
                item.X = Math.Clamp(item.X, 0, Math.Max(0, bedW - item.Width));
                item.Y = Math.Clamp(item.Y, 0, Math.Max(0, bedH - item.Height));
                issues.Add("it was completely outside the bed and was moved onto it");
            }
            else notes.Add("it extends beyond the bed – the job checks will refuse it until it is moved");
        }

        // Profile: a full copy travels with every item.
        var p = j.Profile;
        if (p is null) { p = new MaterialProfile { Name = "Missing profile" }; issues.Add("its laser profile was missing"); }
        if (p.ImageAdjust is not null && ProfileRules.SanitizeImageAdjust(p.ImageAdjust)) notes.Add("profile image adjustments were clamped");
        if (p.Setup is not null && ProfileRules.ValidateSetup(p.Setup, bedW, bedH).Count > 0) notes.Add("the profile's material preset does not fit the bed");
        p.Name = Truncate(p.Name ?? "", 200);
        p.Material = Truncate(p.Material ?? "", 200);
        p.Notes = Truncate(p.Notes ?? "", 10_000);
        p.Surface ??= "";
        p.ModuleId ??= "";
        p.Id = string.IsNullOrWhiteSpace(p.Id) ? Guid.NewGuid().ToString("N") : Truncate(p.Id, 100);
        var errors = ProfileRules.ValidateLaser(p, new MachineConfig { TravelX = bedW, TravelY = bedH }, null);
        if (errors.Count > 0) issues.Add("its laser profile is invalid: " + string.Join(" ", errors.Take(3)));
        item.Profile = p;

        if (issues.Count > 0)
        {
            item.Enabled = false; // fail safe: never burn repaired data without the user looking at it
            warn.Add($"{label}: {string.Join("; ", issues)}. The item was excluded from the job – check it and re-enable it.");
        }
        if (notes.Count > 0) warn.Add($"{label}: {string.Join("; ", notes)}.");
        return item;
    }

    private static ShapeSpec SanitizeShape(ShapeSpec s, List<string> notes)
    {
        var d = new ShapeSpec();
        bool bad = false;
        double F(double v, double def) { if (double.IsFinite(v)) return v; bad = true; return def; }
        s.Width = F(s.Width, d.Width);
        s.Height = F(s.Height, d.Height);
        if (s.Width <= 0 || s.Width > MaxShapeSizeMm) { s.Width = s.Width <= 0 ? d.Width : MaxShapeSizeMm; bad = true; }
        if (s.Height <= 0 || s.Height > MaxShapeSizeMm) { s.Height = s.Height <= 0 ? d.Height : MaxShapeSizeMm; bad = true; }
        s.CornerRadius = F(s.CornerRadius, 0);
        s.StarInnerRatio = F(s.StarInnerRatio, d.StarInnerRatio);
        s.StartAngleDeg = F(s.StartAngleDeg, 0);
        s.SweepAngleDeg = F(s.SweepAngleDeg, d.SweepAngleDeg);
        s.LineAngleDeg = F(s.LineAngleDeg, 0);
        if (s.CornerRadii is not null && (s.CornerRadii.Length != 4 || s.CornerRadii.Any(r => !double.IsFinite(r)))) { s.CornerRadii = null; bad = true; }
        if (!Enum.IsDefined(s.Kind)) { s.Kind = ShapeKind.Rectangle; bad = true; }
        if (!Enum.IsDefined(s.Corners)) { s.Corners = CornerStyle.Sharp; bad = true; }
        if (s.Sides < 3 || s.Sides > 1000) { s.Sides = Math.Clamp(s.Sides, 3, 1000); bad = true; }
        if (bad) notes.Add("invalid shape parameters were reset");
        return s;
    }

    private static byte[]? ReadAsset(ZipArchive zip, string name, Budget budget, long maxBytes, string label, List<string> warn)
    {
        if (!IsSafeEntryName(name) || !name.StartsWith("assets/", StringComparison.Ordinal))
        {
            warn.Add($"{label}: unsafe asset reference \"{Truncate(name, 80)}\" was ignored.");
            return null;
        }
        if (budget.Assets.TryGetValue(name, out var cached)) return cached.LongLength <= maxBytes ? cached : null;
        var e = zip.GetEntry(name);
        if (e is null) { warn.Add($"{label}: asset \"{Truncate(name, 80)}\" is missing from the file."); return null; }
        var bytes = ReadBounded(e, budget, maxBytes);
        budget.Assets[name] = bytes;
        return bytes;
    }

    /// <summary>
    /// Decodes an image asset once per load (items sharing it share the image) within the per-image and whole-project
    /// pixel budgets. PNG headers are checked before anything is inflated. Null when unreadable or over budget
    /// (<paramref name="overBudget"/> = true).
    /// </summary>
    private static GrayImage? DecodeAsset(ZipArchive zip, string name, Budget budget, ProjectLoadOptions options, string label, List<string> warn,
        bool preferPng, ref bool overBudget)
    {
        // Shared assets are decoded once; a failed decode is remembered too, so it is not repeated per item.
        if (budget.Images.TryGetValue(name, out var shared)) return shared;
        if (ReadAsset(zip, name, budget, options.MaxUncompressedBytes, label, warn) is not byte[] data) return null;
        long allowed = Math.Min(budget.PixelsRemaining, MaxRasterPixels);
        if (GrayPng.TryReadSize(data, out int pw, out int ph) && (long)pw * ph > allowed) { overBudget = true; return null; }
        var decoder = options.ImageDecoder ?? DefaultImageDecoder;
        bool hasOther = decoder is not null && !ReferenceEquals(decoder, GrayPng.Instance);
        GrayImage? Png() => GrayPng.IsPng(data) ? TryDecode(() => GrayPng.Decode(data, Math.Max(1, allowed))) : null;
        GrayImage? Other() => hasOther ? TryDecode(() => decoder!.Decode(data)) : null;
        // Working rasters: the built-in decoder first (exact). Originals: the app decoder first (it scales like on import).
        var img = preferPng ? Png() ?? Other() : Other() ?? Png();
        if (img is not null && (long)img.Width * img.Height > allowed) { overBudget = true; img = null; }
        if (img is not null) budget.PixelsRemaining -= (long)img.Width * img.Height;
        budget.Images[name] = img;
        return img;
    }

    private static GrayImage? TryDecode(Func<GrayImage> decode)
    {
        try { return decode(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <summary>Reads an entry while enforcing both a per-entry and the total uncompressed budget (header sizes can lie).</summary>
    private static byte[] ReadBounded(ZipArchiveEntry e, Budget budget, long maxBytes)
    {
        long limit = Math.Min(maxBytes, budget.Remaining);
        if (e.Length > limit) throw new ProjectFileException($"Entry \"{Truncate(e.FullName, 80)}\" is too large and the project was rejected.");
        using var s = e.Open();
        using var ms = new MemoryStream((int)Math.Min(Math.Max(e.Length, 0), 1 << 20));
        var buf = new byte[81920];
        int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0)
        {
            if (ms.Length + n > limit) throw new ProjectFileException($"Entry \"{Truncate(e.FullName, 80)}\" unpacks to more data than allowed and the project was rejected.");
            ms.Write(buf, 0, n);
        }
        budget.Remaining -= ms.Length;
        return ms.ToArray();
    }

    /// <summary>True for relative, forward-slash entry names without "..", ".", drive letters, roots or control characters.</summary>
    public static bool IsSafeEntryName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 260) return false;
        if (name[0] == '/' || name.Contains('\\') || name.Contains(':')) return false;
        if (name.Any(c => char.IsControl(c))) return false;
        var parts = name.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            var seg = parts[i];
            if (seg.Length == 0 && i != parts.Length - 1) return false; // "a//b"
            if (seg is "." or "..") return false;
            if (seg.Trim().Length != seg.Length && seg.Length > 0) return false;
        }
        return true;
    }

    private static Rect RotatedBounds(DesignItem it)
    {
        if (Math.Abs(it.RotationDeg) < 1e-9) return it.Bounds;
        double cx = it.X + it.Width / 2, cy = it.Y + it.Height / 2;
        double a = it.RotationDeg * Math.PI / 180, c = Math.Abs(Math.Cos(a)), s = Math.Abs(Math.Sin(a));
        double hw = (it.Width * c + it.Height * s) / 2, hh = (it.Width * s + it.Height * c) / 2;
        return new Rect(cx - hw, cy - hh, cx + hw, cy + hh);
    }

    private static bool OutsideBed(Rect r, double bedW, double bedH, out bool fully)
    {
        const double eps = 1e-6;
        fully = r.MaxX <= 0 || r.MaxY <= 0 || r.MinX >= bedW || r.MinY >= bedH;
        return fully || r.MinX < -eps || r.MinY < -eps || r.MaxX > bedW + eps || r.MaxY > bedH + eps;
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        value = default;
        return false;
    }

    private static T? Get<T>(JsonElement obj, string name, List<string> warn)
    {
        if (!TryGetProperty(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return default;
        try { return v.Deserialize<T>(ReadJson); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            warn.Add($"Project field \"{name}\" is damaged and was ignored.");
            return default;
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    // ───────────────────────────── JSON DTOs ─────────────────────────────

    private sealed class ProjectJson
    {
        public int SchemaVersion { get; set; }
        public string? AppVersion { get; set; }
        public DateTime Created { get; set; }
        public DateTime Modified { get; set; }
        public string? Name { get; set; }
        public string? Notes { get; set; }
        public string? ModuleId { get; set; }
        public MaterialJson? Material { get; set; }
        public ProjectJobOptions? Options { get; set; }
        public ProjectSettingsSnapshot? Settings { get; set; }
        public List<ItemJson> Items { get; set; } = new();
    }

    private sealed class MaterialJson
    {
        public string? Name { get; set; }
        public string? Kind { get; set; }
        public MaterialShape Shape { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; } = 40;
        public double Height { get; set; } = 30;
        public double ThicknessMm { get; set; } = 3;
        public double EdgeMarginMm { get; set; } = 0.5;
        public bool Locked { get; set; }
        /// <summary>"machine" = X/Y are bed coordinates. Missing in files of 0.2.0, which stored work coordinates.</summary>
        public string? Coordinates { get; set; }

        public static MaterialJson From(MaterialPiece m) => new()
        {
            Name = m.Name, Kind = m.Kind, Shape = m.Shape, X = m.X, Y = m.Y, Width = m.Width, Height = m.Height,
            ThicknessMm = m.ThicknessMm, EdgeMarginMm = m.EdgeMarginMm, Locked = m.Locked, Coordinates = MaterialMachineCoordinates,
        };
    }

    private sealed class ItemJson
    {
        public string? Type { get; set; }
        public string? Id { get; set; }
        public string? Name { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; } = 20;
        public double Height { get; set; } = 20;
        public double RotationDeg { get; set; }
        public bool MirrorX { get; set; }
        public bool MirrorY { get; set; }
        public bool Locked { get; set; }
        public bool Enabled { get; set; } = true;
        public bool LockAspect { get; set; } = true;
        public MaterialProfile? Profile { get; set; }
        // Image
        public ImageAdjustments? Adjust { get; set; }
        public string? SourceFileName { get; set; }
        public string? SourceAsset { get; set; }
        public string? RasterAsset { get; set; }
        public int? PixelWidth { get; set; }
        public int? PixelHeight { get; set; }
        // Vector
        public string? VectorSource { get; set; }
        public ShapeSpec? Shape { get; set; }
        public string? SvgAsset { get; set; }
        public string? TextSpecJson { get; set; }
        public List<PolylineJson?>? Paths { get; set; }
    }

    private sealed class PolylineJson
    {
        public bool Closed { get; set; }
        /// <summary>Flat x0,y0,x1,y1… in mm (native artwork units).</summary>
        public double[]? Points { get; set; }

        public static PolylineJson? From(Polyline p)
        {
            var a = new double[p.Points.Count * 2];
            for (int i = 0; i < p.Points.Count; i++)
            {
                a[2 * i] = Math.Round(p.Points[i].X, 5);
                a[2 * i + 1] = Math.Round(p.Points[i].Y, 5);
            }
            return new PolylineJson { Closed = p.Closed, Points = a };
        }

        public Polyline? ToPolyline(ref bool dropped)
        {
            if (Points is null) return null;
            if (Points.Length % 2 != 0) dropped = true;
            var pl = new Polyline { Closed = Closed };
            for (int i = 0; i + 1 < Points.Length; i += 2)
            {
                double x = Points[i], y = Points[i + 1];
                if (!double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x) > 1e6 || Math.Abs(y) > 1e6) { dropped = true; continue; }
                pl.Points.Add(new Pt(x, y));
            }
            return pl;
        }
    }
}

/// <summary>Decodes image file bytes (PNG, JPG, BMP…) into a <see cref="GrayImage"/>. The WPF app supplies a full implementation.</summary>
public interface IImageDecoder
{
    /// <summary>Decodes the bytes; throws on unsupported or corrupt data.</summary>
    GrayImage Decode(byte[] data);
}

/// <summary>Encodes a <see cref="GrayImage"/> as PNG bytes (lossless).</summary>
public interface IImageEncoder
{
    byte[] EncodePng(GrayImage image);
}

/// <summary>
/// Minimal, dependency-free PNG codec so Core can embed and restore rasters without WPF.
/// Encodes 8-bit grayscale; decodes non-interlaced PNGs of every colour type (gray, RGB, palette, ±alpha, 1–16 bit),
/// compositing transparency onto white like <see cref="GrayImage.FromBgra32"/>.
/// </summary>
public sealed class GrayPng : IImageDecoder, IImageEncoder
{
    public static readonly GrayPng Instance = new();
    /// <summary>Pixel-count limit for decoding (decompression-bomb guard), ~64 megapixels.</summary>
    public const long DefaultMaxPixels = 64L * 1024 * 1024;

    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
    private static readonly uint[] CrcTable = BuildCrcTable();

    GrayImage IImageDecoder.Decode(byte[] data) => Decode(data);
    byte[] IImageEncoder.EncodePng(GrayImage image) => Encode(image);

    public static bool IsPng(ReadOnlySpan<byte> data) => data.Length >= 8 && data[..8].SequenceEqual(Signature);

    public static byte[] Encode(GrayImage img)
    {
        ArgumentNullException.ThrowIfNull(img);
        using var ms = new MemoryStream();
        ms.Write(Signature);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), img.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), img.Height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 0; // grayscale
        WriteChunk(ms, "IHDR", ihdr);
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
        {
            var row = new byte[img.Width + 1];
            row[0] = 1; // Sub filter
            for (int y = 0; y < img.Height; y++)
            {
                int o = y * img.Width;
                byte prev = 0;
                for (int x = 0; x < img.Width; x++)
                {
                    byte v = img.Pixels[o + x];
                    row[x + 1] = (byte)(v - prev);
                    prev = v;
                }
                z.Write(row);
            }
        }
        WriteChunk(ms, "IDAT", raw.ToArray());
        WriteChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    public static GrayImage Decode(byte[] data) => Decode(data, DefaultMaxPixels);

    /// <summary>Reads the pixel size from a PNG header without inflating anything. False when it is not a readable PNG header.</summary>
    public static bool TryReadSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (!IsPng(data) || data.Length < 8 + 8 + 13) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(data[8..]) != 13 || !data.Slice(12, 4).SequenceEqual("IHDR"u8)) return false;
        width = BinaryPrimitives.ReadInt32BigEndian(data[16..]);
        height = BinaryPrimitives.ReadInt32BigEndian(data[20..]);
        return width > 0 && height > 0;
    }

    public static GrayImage Decode(byte[] data, long maxPixels)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!IsPng(data)) throw new InvalidDataException("Not a PNG file.");
        int pos = 8;
        int w = 0, h = 0, depth = 0, colorType = -1;
        byte[]? palette = null, paletteAlpha = null;
        using var idat = new MemoryStream();
        bool sawEnd = false;
        while (pos + 12 <= data.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            if (len > int.MaxValue || pos + 12L + len > data.Length) throw new InvalidDataException("PNG chunk exceeds the file.");
            string type = System.Text.Encoding.ASCII.GetString(data, pos + 4, 4);
            var body = data.AsSpan(pos + 8, (int)len);
            uint crc = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 8 + (int)len));
            if (Crc(data.AsSpan(pos + 4, 4 + (int)len)) != crc) throw new InvalidDataException($"PNG chunk {type} has a bad checksum.");
            pos += 12 + (int)len;
            switch (type)
            {
                case "IHDR":
                    if (len != 13) throw new InvalidDataException("Bad PNG header.");
                    w = BinaryPrimitives.ReadInt32BigEndian(body);
                    h = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                    depth = body[8];
                    colorType = body[9];
                    if (body[10] != 0 || body[11] != 0) throw new InvalidDataException("Unsupported PNG compression/filter method.");
                    if (body[12] != 0) throw new NotSupportedException("Interlaced PNG is not supported by the built-in decoder.");
                    if (w <= 0 || h <= 0 || (long)w * h > maxPixels) throw new InvalidDataException($"PNG size {w}×{h} is outside the allowed range.");
                    break;
                case "PLTE":
                    palette = body.ToArray();
                    break;
                case "tRNS":
                    if (colorType == 3) paletteAlpha = body.ToArray();
                    break;
                case "IDAT":
                    if (idat.Length + len > data.Length) throw new InvalidDataException("PNG data overflow.");
                    idat.Write(body);
                    break;
                case "IEND":
                    sawEnd = true;
                    break;
            }
            if (sawEnd) break;
        }
        if (w == 0) throw new InvalidDataException("PNG header missing.");
        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new InvalidDataException("Unknown PNG colour type.") };
        bool depthOk = colorType switch
        {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            _ => depth is 8 or 16,
        };
        if (!depthOk) throw new InvalidDataException("Invalid PNG bit depth.");
        if (colorType == 3 && (palette is null || palette.Length % 3 != 0)) throw new InvalidDataException("PNG palette missing.");

        int bitsPerPixel = channels * depth;
        long rowBytesL = ((long)w * bitsPerPixel + 7) / 8;
        long totalL = (rowBytesL + 1) * h;
        // The inflated buffer is bounded by the pixel limit too (at most 8 bytes per pixel for RGBA16, plus filter bytes).
        if (totalL > 1L << 30 || totalL > maxPixels * 8 + h) throw new InvalidDataException("PNG too large.");
        int rowBytes = (int)rowBytesL;
        int bpp = Math.Max(1, bitsPerPixel / 8);
        var raw = new byte[totalL];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true))
        {
            int read = 0;
            while (read < raw.Length)
            {
                int n = z.Read(raw, read, raw.Length - read);
                if (n <= 0) throw new InvalidDataException("PNG image data is truncated.");
                read += n;
            }
        }

        var img = new GrayImage(w, h);
        var prior = new byte[rowBytes];
        var cur = new byte[rowBytes];
        int mask = (1 << Math.Min(depth, 8)) - 1;
        for (int y = 0; y < h; y++)
        {
            int off = y * (rowBytes + 1);
            byte filter = raw[off];
            Array.Copy(raw, off + 1, cur, 0, rowBytes);
            Unfilter(filter, cur, prior, bpp);
            for (int x = 0; x < w; x++)
            {
                double gray, alpha = 1;
                switch (colorType)
                {
                    case 0:
                        gray = depth < 8 ? Bits(cur, x, depth) * 255.0 / mask : Sample(cur, x, 0, 1, depth);
                        break;
                    case 3:
                        {
                            int idx = depth < 8 ? Bits(cur, x, depth) : cur[x];
                            if (idx * 3 + 2 >= palette!.Length) throw new InvalidDataException("PNG palette index out of range.");
                            gray = Luma(palette[idx * 3], palette[idx * 3 + 1], palette[idx * 3 + 2]);
                            if (paletteAlpha is not null && idx < paletteAlpha.Length) alpha = paletteAlpha[idx] / 255.0;
                            break;
                        }
                    case 2:
                        gray = Luma(Sample(cur, x, 0, 3, depth), Sample(cur, x, 1, 3, depth), Sample(cur, x, 2, 3, depth));
                        break;
                    case 4:
                        gray = Sample(cur, x, 0, 2, depth);
                        alpha = Sample(cur, x, 1, 2, depth) / 255.0;
                        break;
                    default:
                        gray = Luma(Sample(cur, x, 0, 4, depth), Sample(cur, x, 1, 4, depth), Sample(cur, x, 2, 4, depth));
                        alpha = Sample(cur, x, 3, 4, depth) / 255.0;
                        break;
                }
                double v = gray * alpha + 255 * (1 - alpha);
                img.Pixels[y * w + x] = (byte)Math.Clamp(Math.Round(v), 0, 255);
            }
            (prior, cur) = (cur, prior);
        }
        return img;
    }

    private static double Luma(double r, double g, double b) => 0.299 * r + 0.587 * g + 0.114 * b;

    /// <summary>8-bit sample value (16-bit samples use their high byte).</summary>
    private static double Sample(byte[] row, int x, int c, int channels, int depth)
        => depth == 16 ? row[(x * channels + c) * 2] : row[x * channels + c];

    private static int Bits(byte[] row, int x, int depth)
    {
        int bit = x * depth;
        int shift = 8 - depth - (bit & 7);
        return (row[bit >> 3] >> shift) & ((1 << depth) - 1);
    }

    private static void Unfilter(byte filter, byte[] cur, byte[] prior, int bpp)
    {
        switch (filter)
        {
            case 0: break;
            case 1: for (int i = bpp; i < cur.Length; i++) cur[i] += cur[i - bpp]; break;
            case 2: for (int i = 0; i < cur.Length; i++) cur[i] += prior[i]; break;
            case 3:
                for (int i = 0; i < cur.Length; i++)
                    cur[i] += (byte)(((i >= bpp ? cur[i - bpp] : 0) + prior[i]) >> 1);
                break;
            case 4:
                for (int i = 0; i < cur.Length; i++)
                {
                    int a = i >= bpp ? cur[i - bpp] : 0, b = prior[i], c = i >= bpp ? prior[i - bpp] : 0;
                    int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                    cur[i] += (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
                }
                break;
            default: throw new InvalidDataException("Unknown PNG row filter.");
        }
    }

    private static void WriteChunk(Stream s, string type, byte[] body)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, body.Length);
        s.Write(len);
        var tb = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(tb);
        s.Write(body);
        var crcInput = new byte[4 + body.Length];
        tb.CopyTo(crcInput, 0);
        body.CopyTo(crcInput, 4);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc(crcInput));
        s.Write(crc);
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFF;
    }

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
