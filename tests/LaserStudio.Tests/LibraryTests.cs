using System.Text;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Library;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Settings;
using LaserStudio.Core.Vector;

namespace LaserStudio.Tests;

public sealed class LibraryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "LaserStudioTests", "lib-" + Guid.NewGuid().ToString("N"));
    private static readonly MachineConfig M = new();

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private const string Square = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10mm\" height=\"10mm\" viewBox=\"0 0 10 10\"><rect x=\"1\" y=\"1\" width=\"8\" height=\"8\"/></svg>";

    // ───────────── built-in graphics ─────────────

    [Fact]
    public void BuiltInGraphicsAreCompleteAndUnique()
    {
        var all = BuiltInGraphics.All;
        Assert.True(all.Count >= 16, $"only {all.Count} built-ins");
        Assert.Equal(all.Count, all.Select(g => g.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(all, g =>
        {
            Assert.False(string.IsNullOrWhiteSpace(g.Name));
            Assert.NotEmpty(g.Tags);
            Assert.StartsWith("<svg", g.Svg);
        });
        Assert.NotNull(BuiltInGraphics.Find("HEART"));
    }

    public static IEnumerable<object[]> BuiltInKeys() => BuiltInGraphics.All.Select(g => new object[] { g.Key });

    [Theory]
    [MemberData(nameof(BuiltInKeys))]
    public void BuiltInGraphicParsesWithSvgImporter(string key)
    {
        var g = BuiltInGraphics.Find(key)!;
        var r = SvgImporter.Parse(g.Svg);
        Assert.Empty(r.Warnings);
        Assert.NotEmpty(r.Polylines);
        Assert.True(r.WidthMm > 0 && r.HeightMm > 0);
        var b = GeometryOps.Bounds(r.Polylines);
        Assert.True(b.Width > r.WidthMm * 0.3, $"{key} too narrow");
        Assert.True(b.MinX >= -0.01 && b.MinY >= -0.01 && b.MaxX <= r.WidthMm + 0.01 && b.MaxY <= r.HeightMm + 0.01, $"{key} exceeds its canvas");
        Assert.All(r.Polylines.SelectMany(p => p.Points), p => Assert.True(double.IsFinite(p.X) && double.IsFinite(p.Y)));
    }

    // ───────────── asset library ─────────────

    [Fact]
    public void LibraryFolderIsCreatedLazily()
    {
        var lib = new AssetLibrary(_dir);
        var list = lib.List();
        Assert.False(Directory.Exists(_dir));
        Assert.Equal(BuiltInGraphics.All.Count, list.Count);
        Assert.All(list, e => { Assert.True(e.IsBuiltIn); Assert.True(e.IsReadOnly); Assert.Equal("Built-in", e.Category); });
        lib.Add(Encoding.UTF8.GetBytes(Square), "sq.svg");
        Assert.True(Directory.Exists(_dir));
    }

    [Fact]
    public void AddListSearchRenameRemove()
    {
        var lib = new AssetLibrary(_dir);
        var heart = lib.Add(Encoding.UTF8.GetBytes(Square), "x.svg", "My Square", "Frames", new[] { "box", "outline, simple" });
        Assert.Equal("My Square", heart.Name);
        Assert.Equal("Frames", heart.Category);
        Assert.Equal(new[] { "box", "outline", "simple" }, heart.Tags);
        Assert.Equal(AssetKind.Svg, heart.Kind);
        Assert.Equal("Frames/My Square.svg", heart.Id);
        Assert.True(File.Exists(Path.Combine(_dir, "Frames", "My Square.svg.json")));

        var png = lib.Add(GrayPng.Encode(new GrayImage(4, 4)), "logo.png", null, null, new[] { "brand" });
        Assert.Equal("logo", png.Name);
        Assert.Equal("", png.Category);
        Assert.Equal(AssetKind.Image, png.Kind);

        var proj = Path.Combine(_dir, "..", Guid.NewGuid().ToString("N") + ".lsproj");
        ProjectFile.Save(new ProjectDocument { Name = "Template" }, proj);
        var tpl = lib.Add(proj, "Coaster template", "Templates");
        Assert.Equal(AssetKind.ProjectTemplate, tpl.Kind);
        File.Delete(proj);

        var files = lib.List().Where(e => !e.IsBuiltIn).ToList();
        Assert.Equal(3, files.Count);
        Assert.Contains("Frames", lib.Categories());
        Assert.Equal("Built-in", lib.Categories()[0]);
        Assert.Single(lib.List("frames"));

        Assert.Contains(lib.Search("outline"), e => e.Id == heart.Id);
        Assert.Contains(lib.Search("SQUARE frames"), e => e.Id == heart.Id);
        Assert.DoesNotContain(lib.Search("square brand"), e => e.Id == heart.Id);
        Assert.Contains(lib.Search("heart"), e => e.Id == "builtin:heart");
        Assert.Equal(lib.List().Count, lib.Search("  ").Count);

        Assert.Equal(Square, lib.ReadSvgText(heart));
        Assert.Contains("<svg", lib.ReadSvgText(lib.Find("builtin:star-5")!));

        var renamed = lib.Rename(heart, "Square Frame");
        Assert.Equal("Square Frame", renamed.Name);
        Assert.Equal("Frames/Square Frame.svg", renamed.Id);
        Assert.Equal(new[] { "box", "outline", "simple" }, renamed.Tags);
        Assert.False(File.Exists(heart.FilePath));
        Assert.False(File.Exists(heart.FilePath + ".json"));

        var tagged = lib.SetTags(renamed, new[] { "new" });
        Assert.Equal(new[] { "new" }, tagged.Tags);

        Assert.True(lib.Remove(tagged));
        Assert.Null(lib.Find(tagged.Id));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, ".trash"), "*.svg"));
        Assert.DoesNotContain(lib.List(), e => e.FileName.Contains("Square"));
        Assert.True(lib.Remove(png.Id));
        Assert.False(lib.Remove("does/not/exist.svg"));
    }

    [Fact]
    public void DuplicateNamesGetUniqueFiles()
    {
        var lib = new AssetLibrary(_dir);
        var a = lib.Add(Encoding.UTF8.GetBytes(Square), "a.svg", "Same");
        var b = lib.Add(Encoding.UTF8.GetBytes(Square), "b.svg", "Same");
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal("Same", b.Name);
    }

    [Fact]
    public void BuiltInsAreReadOnly()
    {
        var lib = new AssetLibrary(_dir);
        var star = lib.Find("builtin:star-5")!;
        Assert.Throws<InvalidOperationException>(() => lib.Remove(star));
        Assert.Throws<InvalidOperationException>(() => lib.Rename(star, "x"));
        Assert.Throws<InvalidOperationException>(() => lib.SetTags(star, new[] { "x" }));
        Assert.Throws<ArgumentException>(() => lib.Add(Encoding.UTF8.GetBytes(Square), "x.svg", category: "Built-in"));
    }

    [Fact]
    public void InvalidFilesAreRejected()
    {
        var lib = new AssetLibrary(_dir);
        Assert.Throws<NotSupportedException>(() => lib.Add(new byte[] { 1 }, "virus.exe"));
        Assert.Throws<InvalidDataException>(() => lib.Add(Encoding.UTF8.GetBytes("<html>no</html"), "bad.svg"));
        Assert.Throws<InvalidDataException>(() => lib.Add(Encoding.UTF8.GetBytes("<html/>"), "bad.svg"));
        Assert.Throws<InvalidDataException>(() => lib.Add(new byte[] { 1, 2, 3, 4 }, "fake.png"));
        Assert.Throws<InvalidDataException>(() => lib.Add(new byte[] { 1, 2, 3, 4 }, "fake.lsproj"));
        Assert.Throws<InvalidDataException>(() => lib.Add(Array.Empty<byte>(), "empty.svg"));
        Assert.Throws<FileNotFoundException>(() => lib.Add(Path.Combine(_dir, "missing.svg")));
        Assert.DoesNotContain(lib.List(), e => !e.IsBuiltIn);
    }

    [Fact]
    public void HostileNamesStayInsideLibrary()
    {
        var lib = new AssetLibrary(_dir);
        var e = lib.Add(Encoding.UTF8.GetBytes(Square), "x.svg", "..\\..\\evil/name", "../../outside");
        Assert.StartsWith(Path.GetFullPath(_dir), e.FilePath);
        Assert.DoesNotContain("..", Path.GetRelativePath(_dir, e.FilePath!));
        var con = lib.Add(Encoding.UTF8.GetBytes(Square), "x.svg", "CON");
        Assert.StartsWith(Path.GetFullPath(_dir), con.FilePath);
    }

    [Fact]
    public void BrokenSidecarDoesNotHideGraphic()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Misc"));
        File.WriteAllText(Path.Combine(_dir, "Misc", "dot.svg"), Square);
        File.WriteAllText(Path.Combine(_dir, "Misc", "dot.svg.json"), "{ broken");
        File.WriteAllText(Path.Combine(_dir, "Misc", "notes.txt"), "ignored");
        var lib = new AssetLibrary(_dir, includeBuiltIns: false);
        var e = Assert.Single(lib.List());
        Assert.Equal("dot", e.Name);
        Assert.Equal("Misc", e.Category);
        Assert.Empty(e.Tags);
    }

    // ───────────── profiles ─────────────

    [Fact]
    public void ProfileLibraryRoundTripsSetupAndImageAdjust()
    {
        var path = Path.Combine(_dir, "profiles.json");
        var lib = ProfileLibrary.CreateDefault();
        var p = lib.Profiles[0].Clone();
        p.Id = "custom";
        p.BuiltIn = false;
        p.Setup = new MaterialSetup { Width = 25.5, Height = 12, ThicknessMm = 2, Ellipse = true, X = 3, Y = null };
        p.ImageAdjust = new ImageAdjustments { Brightness = 0.2, Contrast = 0.3, Gamma = 1.7, Invert = true, WhiteClip = 230, Threshold = 99 };
        lib.Profiles.Add(p);
        lib.Save(path);
        var back = ProfileLibrary.Load(path).Profiles.Single(x => x.Id == "custom");
        Assert.Equal((25.5, 12.0, 2.0, true, (double?)3, (double?)null), (back.Setup!.Width, back.Setup.Height, back.Setup.ThicknessMm, back.Setup.Ellipse, back.Setup.X, back.Setup.Y));
        Assert.Equal((0.2, 0.3, 1.7, true, 230, 99), (back.ImageAdjust!.Brightness, back.ImageAdjust.Contrast, back.ImageAdjust.Gamma, back.ImageAdjust.Invert, back.ImageAdjust.WhiteClip, back.ImageAdjust.Threshold));

        // Export/import keeps them too.
        var json = lib.ExportProfiles(new[] { p });
        var other = new ProfileLibrary();
        Assert.Equal(1, other.ImportProfiles(json));
        Assert.Equal(25.5, other.Profiles[0].Setup!.Width);
        Assert.Equal(1.7, other.Profiles[0].ImageAdjust!.Gamma);
    }

    [Fact]
    public void ProfileLibraryToleratesNullLists()
    {
        var path = Path.Combine(_dir, "profiles.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, "{\"Version\":1,\"Modules\":null,\"Profiles\":[null]}");
        var lib = ProfileLibrary.Load(path);
        Assert.Equal(2, lib.Modules.Count);
        Assert.NotEmpty(lib.Profiles);
        Assert.DoesNotContain(lib.Profiles, p => p is null);
    }

    [Fact]
    public void ProfileRulesValidateSetup()
    {
        var p = ProfileLibrary.CreateDefault().Profiles[0].Clone();
        p.Setup = new MaterialSetup { Width = 40, Height = 30, ThicknessMm = 3, X = 5, Y = 5 };
        Assert.Empty(ProfileRules.Validate(p, M, null));
        p.Setup.X = null; p.Setup.Y = null;
        Assert.Empty(ProfileRules.Validate(p, M, null));

        Assert.NotEmpty(ProfileRules.ValidateSetup(new MaterialSetup { Width = 0, Height = 10 }));
        Assert.NotEmpty(ProfileRules.ValidateSetup(new MaterialSetup { Width = 60, Height = 10 }));
        Assert.NotEmpty(ProfileRules.ValidateSetup(new MaterialSetup { Width = double.NaN, Height = 10 }));
        Assert.NotEmpty(ProfileRules.ValidateSetup(new MaterialSetup { Width = 10, Height = 10, ThicknessMm = 25 }));
        Assert.NotEmpty(ProfileRules.ValidateSetup(new MaterialSetup { Width = 10, Height = 10, ThicknessMm = -1 }));
        Assert.NotEmpty(ProfileRules.ValidateSetup(new MaterialSetup { Width = 10, Height = 10, X = 50 }));
        Assert.NotEmpty(ProfileRules.ValidateSetup(new MaterialSetup { Width = 10, Height = 10, Y = -1 }));
        Assert.NotEmpty(ProfileRules.ValidateSetup(new MaterialSetup { Width = 10, Height = 10, X = double.PositiveInfinity }));
        Assert.Empty(ProfileRules.ValidateSetup(new MaterialSetup { Width = 55, Height = 55, ThicknessMm = 20, X = 0, Y = 0 }));

        p.Setup = new MaterialSetup { Width = 10, Height = 10, ThicknessMm = 50 };
        Assert.Contains(ProfileRules.Validate(p, M, null), e => e.Contains("thickness"));
        Assert.Empty(ProfileRules.ValidateLaser(p, M, null));
    }

    [Fact]
    public void ProfileRulesRejectNonFiniteNumbers()
    {
        var p = ProfileLibrary.CreateDefault().Profiles[0].Clone();
        p.SpeedMmMin = double.NaN;
        Assert.NotEmpty(ProfileRules.Validate(p, M, null));
        p = ProfileLibrary.CreateDefault().Profiles[0].Clone();
        p.PowerMaxPercent = double.PositiveInfinity;
        Assert.NotEmpty(ProfileRules.Validate(p, M, null));
        p = ProfileLibrary.CreateDefault().Profiles[0].Clone();
        p.Operation = (Operation)42;
        Assert.NotEmpty(ProfileRules.Validate(p, M, null));
        p = ProfileLibrary.CreateDefault().Profiles[0].Clone();
        p.ImageAdjust = new ImageAdjustments { Gamma = 0 };
        Assert.NotEmpty(ProfileRules.Validate(p, M, null));
    }

    [Fact]
    public void SanitizeImageAdjustClamps()
    {
        var a = new ImageAdjustments { Brightness = 5, Contrast = double.NaN, Gamma = 0, WhiteClip = 999, Threshold = -4 };
        Assert.True(ProfileRules.SanitizeImageAdjust(a));
        Assert.Equal((1.0, 0.0, 0.2, 255, 0), (a.Brightness, a.Contrast, a.Gamma, a.WhiteClip, a.Threshold));
        Assert.Empty(ProfileRules.ValidateImageAdjust(a));
        Assert.False(ProfileRules.SanitizeImageAdjust(new ImageAdjustments()));
    }

    [Fact]
    public void BuiltInProfilesStillValidate()
    {
        var lib = ProfileLibrary.CreateDefault();
        foreach (var p in lib.Profiles)
            Assert.Empty(ProfileRules.Validate(p, M, lib.Module(p.ModuleId)));
    }

    [Fact]
    public void MaterialSetupConvertsToAndFromPiece()
    {
        var s = new MaterialSetup { Width = 20, Height = 10, ThicknessMm = 4, Ellipse = true };
        var piece = s.ToMaterialPiece("Slate / dark stone");
        Assert.Equal((17.5, 22.5, 20.0, 10.0, 4.0, MaterialShape.Ellipse), (piece.X, piece.Y, piece.Width, piece.Height, piece.ThicknessMm, piece.Shape));
        Assert.Equal("Slate / dark stone", piece.Kind);

        s.X = 50; s.Y = 2; // would hang off the bed → clamped
        piece = s.ToMaterialPiece();
        Assert.Equal((35.0, 2.0), (piece.X, piece.Y));

        var back = piece.ToMaterialSetup();
        Assert.Equal((20.0, 10.0, 4.0, true, (double?)35, (double?)2), (back.Width, back.Height, back.ThicknessMm, back.Ellipse, back.X, back.Y));
        Assert.Null(piece.ToMaterialSetup(includePosition: false).X);

        var profile = new MaterialProfile { Material = "Bamboo" };
        Assert.Null(profile.ToMaterialPiece());
        profile.CaptureSetup(piece);
        Assert.Equal("Bamboo", profile.ToMaterialPiece()!.Kind);
        Assert.Empty(ProfileRules.ValidateSetup(profile.Setup!));
    }

    // ───────────── user settings ─────────────

    [Fact]
    public void RecentProjectsAreCappedDedupedAndPruned()
    {
        Directory.CreateDirectory(_dir);
        var s = new UserSettings();
        var files = Enumerable.Range(0, 12).Select(i => Path.Combine(_dir, $"p{i}.lsproj")).ToList();
        foreach (var f in files) { File.WriteAllText(f, "x"); s.AddRecentProject(f); }
        Assert.Equal(UserSettings.MaxRecentProjects, s.RecentProjects.Count);
        Assert.Equal(files[11], s.RecentProjects[0]);
        Assert.Equal(_dir, s.LastProjectFolder);

        s.AddRecentProject(files[5].ToUpperInvariant());
        Assert.Equal(10, s.RecentProjects.Count);
        Assert.Single(s.RecentProjects, p => string.Equals(p, files[5], StringComparison.OrdinalIgnoreCase));
        Assert.Equal(files[5], s.RecentProjects[0], ignoreCase: true);

        Assert.True(s.RemoveRecentProject(files[11]));
        Assert.Equal(9, s.RecentProjects.Count);

        File.Delete(files[10]);
        s.LibraryFolder = Path.Combine(_dir, "mylib");
        var path = Path.Combine(_dir, "settings.json");
        s.Save(path);
        var back = UserSettings.Load(path);
        // Load does not check existence (removable drives / offline shares keep their entries; no blocking I/O at startup)…
        Assert.Equal(9, back.RecentProjects.Count);
        Assert.Contains(files[10], back.RecentProjects);
        // …an explicit prune still drops missing files.
        back.PruneRecentProjects();
        Assert.Equal(8, back.RecentProjects.Count);
        Assert.DoesNotContain(files[10], back.RecentProjects);
        Assert.Equal(s.LibraryFolder, back.LibraryFolder);
        Assert.Equal(s.LibraryFolder, back.ResolveLibraryFolder());
        Assert.Equal(_dir, back.LastProjectFolder, ignoreCase: true);
        Assert.Equal(AppPaths.LibraryDir, new UserSettings().ResolveLibraryFolder());
    }

    [Fact]
    public void OldSettingsFileWithoutNewFieldsLoads()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "old.json");
        File.WriteAllText(path, "{\"LastPort\":\"COM9\",\"RecentProjects\":null}");
        var s = UserSettings.Load(path);
        Assert.Equal("COM9", s.LastPort);
        Assert.NotNull(s.RecentProjects);
        Assert.Empty(s.RecentProjects);
        Assert.Null(s.LibraryFolder);
        Assert.True(s.DefaultDryRun);
    }
}
