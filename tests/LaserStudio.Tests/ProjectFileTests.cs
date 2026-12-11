using System.IO.Compression;
using System.Text;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Library;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Settings;
using LaserStudio.Core.Vector;

namespace LaserStudio.Tests;

public sealed class ProjectFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "LaserStudioTests", "proj-" + Guid.NewGuid().ToString("N"));

    public ProjectFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static readonly ProjectLoadOptions Opts = new() { ImageDecoder = GrayPng.Instance };

    private static GrayImage Gradient(int w, int h)
    {
        var g = new GrayImage(w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                g[x, y] = (byte)((x * 255 / Math.Max(1, w - 1) + y * 7) % 256);
        return g;
    }

    private static MaterialProfile Profile(string name, Operation op) => new()
    {
        Id = "p-" + name, Name = name, Material = "Wood (plywood, basswood)", ModuleId = "t1pro-1600mw", Operation = op,
        SpeedMmMin = 600, PowerMaxPercent = 55, PowerMinPercent = 5, Passes = 2, LineIntervalMm = 0.08, ImageMode = ImageMode.Grayscale,
        Bidirectional = false, OverscanMm = 2, ScanOffsetMm = 0.05, HatchAngleDeg = 45, CrossHatch = true, Tested = true, Notes = "n",
        Setup = new MaterialSetup { Width = 30, Height = 20, ThicknessMm = 4, Ellipse = true, X = 5, Y = 6 },
        ImageAdjust = new ImageAdjustments { Brightness = 0.1, Contrast = -0.2, Gamma = 1.4, Invert = true, WhiteClip = 240, Threshold = 100 },
    };

    private static ProjectDocument FullProject()
    {
        var gray = Gradient(37, 23);
        var heart = BuiltInGraphics.Find("heart")!.Svg;
        var doc = new ProjectDocument
        {
            Name = "Coaster", Notes = "Notes with ümlauts\nand lines", ModuleId = "t1pro-1600mw",
            Material = new MaterialPiece { Name = "Coaster blank", Kind = "Wood (plywood, basswood)", Shape = MaterialShape.Ellipse, X = 4, Y = 5, Width = 45, Height = 44, ThicknessMm = 3.5, EdgeMarginMm = 1, Locked = true },
            Options = new ProjectJobOptions { ReturnToOrigin = false, OriginMode = StartFrom.Absolute },
            Settings = new ProjectSettingsSnapshot { ActiveModuleId = "t1pro-1600mw", JogStepMm = 0.5, ShowTravelMoves = false },
        };
        doc.Items.Add(new ImageItem
        {
            Id = "img1", Name = "Photo", Source = gray, SourceBytes = GrayPng.Encode(gray), SourceFileName = "photo.png",
            X = 10, Y = 11, Width = 20, Height = 12.43, RotationDeg = 33.5, MirrorX = true, Locked = true, LockAspect = false,
            Profile = Profile("img", Operation.Image), Adjust = new ImageAdjustments { Gamma = 2, Brightness = -0.3, Threshold = 90 },
        });
        doc.Items.Add(new ImageItem { Id = "img2", Name = "Raster only", Source = Gradient(5, 9), X = 1, Y = 1, Width = 5, Height = 9, Profile = Profile("img2", Operation.Image), Enabled = false });
        var shapePaths = new List<Polyline> { new(new[] { new Pt(0, 0), new Pt(30, 0), new Pt(30, 20), new Pt(0, 20) }, true) };
        doc.Items.Add(new VectorItem
        {
            Id = "shape1", Name = "Rounded rect", Paths = shapePaths, X = 12, Y = 13, Width = 30, Height = 20, RotationDeg = -120, MirrorY = true,
            Profile = Profile("line", Operation.Line),
            Shape = new ShapeSpec { Kind = ShapeKind.Rectangle, Width = 30, Height = 20, Corners = CornerStyle.Round, CornerRadius = 3, CornerRadii = new[] { 1.0, 2, 3, 4 } },
        });
        var svgRes = SvgImporter.Parse(heart);
        doc.Items.Add(new VectorItem { Id = "svg1", Name = "Heart", Paths = svgRes.Polylines, SourceSvg = heart, X = 20, Y = 20, Width = 15, Height = 15, Profile = Profile("fill", Operation.Fill) });
        doc.Items.Add(new VectorItem
        {
            Id = "text1", Name = "Text", Paths = new List<Polyline> { new(new[] { new Pt(0, 0), new Pt(1.23456, 2.5) }, false) },
            TextSpecJson = "{\"text\":\"Hallo\",\"font\":\"Arial\",\"size\":5}", X = 2, Y = 40, Width = 10, Height = 5, Profile = Profile("text", Operation.Fill),
        });
        return doc;
    }

    [Fact]
    public void FullProjectRoundTrips()
    {
        var doc = FullProject();
        var path = Path.Combine(_dir, "full.lsproj");
        ProjectFile.Save(doc, path);
        var back = ProjectFile.Load(path, Opts);

        Assert.Empty(back.LoadWarnings);
        Assert.Equal(path, back.FilePath);
        Assert.Equal(ProjectFile.CurrentSchemaVersion, back.SchemaVersion);
        Assert.Equal("Coaster", back.Name);
        Assert.Equal(doc.Notes, back.Notes);
        Assert.Equal("t1pro-1600mw", back.ModuleId);
        Assert.False(back.Options.ReturnToOrigin);
        Assert.Equal(0.5, back.Settings!.JogStepMm);
        Assert.False(back.Settings.ShowTravelMoves);

        var m = back.Material!;
        Assert.Equal(("Coaster blank", "Wood (plywood, basswood)", MaterialShape.Ellipse), (m.Name, m.Kind, m.Shape));
        Assert.Equal((4.0, 5.0, 45.0, 44.0, 3.5, 1.0, true), (m.X, m.Y, m.Width, m.Height, m.ThicknessMm, m.EdgeMarginMm, m.Locked));

        Assert.Equal(new[] { "img1", "img2", "shape1", "svg1", "text1" }, back.Items.Select(i => i.Id));
        for (int i = 0; i < doc.Items.Count; i++)
        {
            var a = doc.Items[i];
            var b = back.Items[i];
            Assert.Equal(a.GetType(), b.GetType());
            Assert.Equal((a.Name, a.X, a.Y, a.Width, a.Height, a.RotationDeg), (b.Name, b.X, b.Y, b.Width, b.Height, b.RotationDeg));
            Assert.Equal((a.MirrorX, a.MirrorY, a.Locked, a.Enabled, a.LockAspect), (b.MirrorX, b.MirrorY, b.Locked, b.Enabled, b.LockAspect));
            var pa = a.Profile;
            var pb = b.Profile;
            Assert.Equal((pa.Id, pa.Name, pa.Material, pa.ModuleId, pa.Operation, pa.SpeedMmMin, pa.PowerMaxPercent, pa.PowerMinPercent),
                         (pb.Id, pb.Name, pb.Material, pb.ModuleId, pb.Operation, pb.SpeedMmMin, pb.PowerMaxPercent, pb.PowerMinPercent));
            Assert.Equal((pa.Passes, pa.LineIntervalMm, pa.ImageMode, pa.Bidirectional, pa.OverscanMm, pa.ScanOffsetMm, pa.HatchAngleDeg, pa.CrossHatch, pa.Tested),
                         (pb.Passes, pb.LineIntervalMm, pb.ImageMode, pb.Bidirectional, pb.OverscanMm, pb.ScanOffsetMm, pb.HatchAngleDeg, pb.CrossHatch, pb.Tested));
            Assert.Equal((pa.Setup!.Width, pa.Setup.Height, pa.Setup.ThicknessMm, pa.Setup.Ellipse, pa.Setup.X, pa.Setup.Y),
                         (pb.Setup!.Width, pb.Setup.Height, pb.Setup.ThicknessMm, pb.Setup.Ellipse, pb.Setup.X, pb.Setup.Y));
            Assert.Equal((pa.ImageAdjust!.Brightness, pa.ImageAdjust.Contrast, pa.ImageAdjust.Gamma, pa.ImageAdjust.Invert, pa.ImageAdjust.WhiteClip, pa.ImageAdjust.Threshold),
                         (pb.ImageAdjust!.Brightness, pb.ImageAdjust.Contrast, pb.ImageAdjust.Gamma, pb.ImageAdjust.Invert, pb.ImageAdjust.WhiteClip, pb.ImageAdjust.Threshold));
        }

        var img = (ImageItem)back.Items[0];
        var srcImg = (ImageItem)doc.Items[0];
        Assert.Equal(srcImg.Source.Pixels, img.Source.Pixels);
        Assert.Equal(srcImg.SourceBytes, img.SourceBytes);
        Assert.Equal("photo.png", img.SourceFileName);
        Assert.Equal((2.0, -0.3, 90), (img.Adjust.Gamma, img.Adjust.Brightness, img.Adjust.Threshold));
        var img2 = (ImageItem)back.Items[1];
        Assert.Null(img2.SourceBytes);
        Assert.Equal(((ImageItem)doc.Items[1]).Source.Pixels, img2.Source.Pixels);

        var shape = (VectorItem)back.Items[2];
        Assert.NotNull(shape.Shape);
        Assert.Equal(CornerStyle.Round, shape.Shape!.Corners);
        Assert.Equal(new[] { 1.0, 2, 3, 4 }, shape.Shape.CornerRadii);
        Assert.Equal(4, shape.Paths[0].Points.Count);
        Assert.True(shape.Paths[0].Closed);

        var svg = (VectorItem)back.Items[3];
        Assert.Equal(((VectorItem)doc.Items[3]).SourceSvg, svg.SourceSvg);
        Assert.Equal(((VectorItem)doc.Items[3]).Paths.Sum(p => p.Points.Count), svg.Paths.Sum(p => p.Points.Count));

        var text = (VectorItem)back.Items[4];
        Assert.Equal(((VectorItem)doc.Items[4]).TextSpecJson, text.TextSpecJson);
        Assert.Equal(1.23456, text.Paths[0].Points[1].X, 5);
    }

    [Fact]
    public void ArchiveLayoutUsesAssetsFolder()
    {
        var path = Path.Combine(_dir, "layout.lsproj");
        ProjectFile.Save(FullProject(), path);
        using var zip = ZipFile.OpenRead(path);
        var names = zip.Entries.Select(e => e.FullName).ToHashSet();
        Assert.Contains("project.json", names);
        Assert.Contains("assets/img1.png", names);
        Assert.Contains("assets/img1.raster.png", names);
        Assert.Contains("assets/img2.raster.png", names);
        Assert.DoesNotContain(names, n => n.StartsWith("assets/img2.") && !n.EndsWith(".raster.png"));
        Assert.Contains("assets/svg1.svg", names);
        Assert.All(names, n => Assert.True(ProjectFile.IsSafeEntryName(n)));
    }

    [Fact]
    public void SaveIsAtomicAndKeepsOneBackup()
    {
        var path = Path.Combine(_dir, "sub", "a.lsproj");
        var doc = FullProject();
        ProjectFile.Save(doc, path);
        Assert.False(File.Exists(path + ".bak"));
        doc.Name = "Second";
        ProjectFile.Save(doc, path);
        doc.Name = "Third";
        ProjectFile.Save(doc, path);
        Assert.Equal("Third", ProjectFile.Load(path, Opts).Name);
        Assert.Equal("Second", ProjectFile.Load(path + ".bak", Opts).Name);
        Assert.Equal(new[] { "a.lsproj", "a.lsproj.bak" }, Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName).OrderBy(n => n));
    }

    [Fact]
    public void ImageWithoutRasterIsDecodedFromOriginalWithAppDecoder()
    {
        var gray = Gradient(8, 6);
        var path = WriteZip(("project.json", Json("""
            {"schemaVersion":1,"name":"x","items":[{"type":"image","id":"a","name":"pic","x":1,"y":1,"width":8,"height":6,
             "profile":{"name":"p","moduleId":"t1-500mw","speedMmMin":500,"powerMaxPercent":50},"sourceAsset":"assets/a.jpg","sourceFileName":"pic.jpg"}]}
            """)), ("assets/a.jpg", new byte[] { 0xFF, 0xD8, 1, 2, 3 }));
        var decoder = new StubDecoder(gray);
        var doc = ProjectFile.Load(path, new ProjectLoadOptions { ImageDecoder = decoder });
        var img = Assert.IsType<ImageItem>(Assert.Single(doc.Items));
        Assert.Equal(gray.Pixels, img.Source.Pixels);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 1, 2, 3 }, img.SourceBytes);
        Assert.True(decoder.Called);
        Assert.True(img.Enabled);
    }

    private sealed class StubDecoder(GrayImage img) : IImageDecoder
    {
        public bool Called;
        public GrayImage Decode(byte[] data) { Called = true; return img.Clone(); }
    }

    [Fact]
    public void ShapeOnlyItemUsesShapeBuilder()
    {
        var path = WriteZip(("project.json", Json("""
            {"schemaVersion":1,"items":[{"type":"vector","name":"s","x":1,"y":1,"width":10,"height":10,
              "profile":{"name":"p","moduleId":"t1-500mw","operation":"Line","speedMmMin":500,"powerMaxPercent":50},
              "shape":{"kind":"Star","width":10,"height":10,"sides":5}}]}
            """)));
        var doc = ProjectFile.Load(path, new ProjectLoadOptions
        {
            ShapeBuilder = s => new List<Polyline> { new(new[] { new Pt(0, 0), new Pt(s.Width, s.Height) }, false) },
        });
        var v = Assert.IsType<VectorItem>(Assert.Single(doc.Items));
        Assert.Equal(ShapeKind.Star, v.Shape!.Kind);
        Assert.Equal(10, v.Paths[0].Points[1].X);
        // Without a builder the item cannot be rebuilt and is skipped with a warning, not a crash.
        var doc2 = ProjectFile.Load(path, new ProjectLoadOptions { ShapeBuilder = null });
        if (ProjectFile.DefaultShapeBuilder is null)
        {
            Assert.Empty(doc2.Items);
            Assert.Contains(doc2.LoadWarnings, w => w.Contains("no usable vector data"));
        }
    }

    [Fact]
    public void ShapeOnlyItemUsesShapeFactoryByDefault()
    {
        Assert.NotNull(ProjectFile.DefaultShapeBuilder);
        var path = WriteZip(("project.json", Json("""
            {"schemaVersion":1,"items":[{"type":"vector","name":"s","x":1,"y":1,"width":20,"height":10,
              "profile":{"name":"p","moduleId":"t1-500mw","operation":"Line","speedMmMin":500,"powerMaxPercent":50},
              "shape":{"kind":"Rectangle","width":20,"height":10,"corners":"Round","cornerRadius":3}}]}
            """)));
        var doc = ProjectFile.Load(path, new ProjectLoadOptions { ImageDecoder = GrayPng.Instance });
        var v = Assert.IsType<VectorItem>(Assert.Single(doc.Items));
        var poly = Assert.Single(v.Paths);
        Assert.True(poly.Closed);
        Assert.True(poly.Points.Count > 8); // rounded corners, not a plain 4-point box
        Assert.Equal(0, poly.Points.Min(q => q.X), 6);
        Assert.Equal(20, poly.Points.Max(q => q.X), 6);
        Assert.Equal(10, poly.Points.Max(q => q.Y), 6);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("assets/../../evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/evil.dll")]
    [InlineData("assets\\..\\evil.txt")]
    [InlineData("assets//x.png")]
    public void ZipSlipEntriesAreRejected(string evil)
    {
        var path = WriteZip(("project.json", Json("""{"schemaVersion":1,"items":[]}""")), (evil, new byte[] { 1, 2, 3 }));
        var ex = Assert.Throws<ProjectFileException>(() => ProjectFile.Load(path, Opts));
        Assert.Contains("unsafe", ex.Message);
        Assert.False(ProjectFile.IsSafeEntryName(evil));
    }

    [Fact]
    public void UnsafeAssetReferenceInJsonIsIgnored()
    {
        var path = WriteZip(("project.json", Json("""
            {"schemaVersion":1,"items":[{"type":"image","name":"pic","rasterAsset":"../outside.png","width":5,"height":5,
              "profile":{"name":"p","moduleId":"t1-500mw","speedMmMin":500,"powerMaxPercent":50}}]}
            """)));
        var doc = ProjectFile.Load(path, Opts);
        Assert.Empty(doc.Items);
        Assert.Contains(doc.LoadWarnings, w => w.Contains("unsafe asset reference"));
    }

    [Fact]
    public void OversizedArchivesAreRejected()
    {
        var path = WriteZip(("project.json", Json("""{"schemaVersion":1}""")), ("assets/big.bin", new byte[2_000_000]));
        var ex = Assert.Throws<ProjectFileException>(() => ProjectFile.Load(path, new ProjectLoadOptions { MaxUncompressedBytes = 1_000_000 }));
        Assert.Contains("MB", ex.Message);
        // Within the default limit the same file loads.
        Assert.NotNull(ProjectFile.Load(path, Opts));
    }

    [Fact]
    public void TooManyEntriesAreRejected()
    {
        var entries = Enumerable.Range(0, 20).Select(i => ($"assets/f{i}.bin", new byte[] { 1 })).Prepend(("project.json", Json("{}"))).ToArray();
        var path = WriteZip(entries);
        Assert.Throws<ProjectFileException>(() => ProjectFile.Load(path, new ProjectLoadOptions { MaxEntries = 10 }));
    }

    [Fact]
    public void GarbageAndCorruptFilesFailWithClearMessage()
    {
        var garbage = Path.Combine(_dir, "garbage.lsproj");
        var rnd = new Random(42);
        var bytes = new byte[5000];
        rnd.NextBytes(bytes);
        File.WriteAllBytes(garbage, bytes);
        Assert.Contains("not a valid", Assert.Throws<ProjectFileException>(() => ProjectFile.Load(garbage, Opts)).Message);

        var empty = Path.Combine(_dir, "empty.lsproj");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        Assert.Throws<ProjectFileException>(() => ProjectFile.Load(empty, Opts));

        Assert.Contains("missing", Assert.Throws<ProjectFileException>(() => ProjectFile.Load(WriteZip(("other.txt", new byte[] { 1 })), Opts)).Message);
        Assert.Contains("damaged", Assert.Throws<ProjectFileException>(() => ProjectFile.Load(WriteZip(("project.json", Json("{ not json"))), Opts)).Message);
        Assert.Throws<ProjectFileException>(() => ProjectFile.Load(WriteZip(("project.json", Json("[1,2,3]"))), Opts));
        Assert.Contains("not found", Assert.Throws<ProjectFileException>(() => ProjectFile.Load(Path.Combine(_dir, "nope.lsproj"))).Message);

        // A truncated copy of a valid project must also fail cleanly (or load with warnings), never crash.
        var ok = Path.Combine(_dir, "ok.lsproj");
        ProjectFile.Save(FullProject(), ok);
        var all = File.ReadAllBytes(ok);
        var cut = Path.Combine(_dir, "cut.lsproj");
        File.WriteAllBytes(cut, all[..(all.Length / 2)]);
        Assert.Throws<ProjectFileException>(() => ProjectFile.Load(cut, Opts));
    }

    [Fact]
    public void UnknownFieldsAndNewerSchemaAreTolerated()
    {
        var path = WriteZip(("project.json", Json("""
            {
              "schemaVersion": 99, "futureThing": {"a": [1,2,3]}, "Name": "Future", // comment
              "options": {"returnToOrigin": true, "originMode": "CurrentPosition", "laserTurbo": true},
              "material": {"width": 20, "height": 10, "x": 3, "y": 4, "colour": "red"},
              "items": [
                {"type":"vector","id":"v","name":"line","x":1,"y":2,"width":10,"height":1,"hologram":42,
                 "profile":{"name":"p","moduleId":"t1-500mw","operation":"Line","speedMmMin":500,"powerMaxPercent":50,"newKnob":1},
                 "paths":[{"closed":false,"points":[0,0,10,1],"bezier":true}]},
                {"type":"teleporter","name":"?"}
              ],
            }
            """)));
        var doc = ProjectFile.Load(path, Opts);
        Assert.Equal("Future", doc.Name);
        Assert.Equal(StartFrom.CurrentPosition, doc.Options.OriginMode);
        Assert.Equal((20.0, 10.0, 3.0, 4.0), (doc.Material!.Width, doc.Material.Height, doc.Material.X, doc.Material.Y));
        var v = Assert.IsType<VectorItem>(Assert.Single(doc.Items));
        // Loaded, but excluded from the job: a newer format may give a field another meaning.
        Assert.False(v.Enabled);
        Assert.Contains(doc.LoadWarnings, w => w.Contains("newer"));
        Assert.Contains(doc.LoadWarnings, w => w.Contains("unknown item type"));
    }

    [Fact]
    public void InvalidNumbersAreRepairedAndItemsDisabled()
    {
        var path = WriteZip(("project.json", Json("""
            {"schemaVersion":1,
             "material": {"width": -5, "height": "NaN", "x": "Infinity", "y": 2, "thicknessMm": 80},
             "items":[
              {"type":"vector","id":"a","name":"nan","x":"NaN","y":1,"width":-3,"height":0,"rotationDeg":"Infinity",
               "profile":{"name":"p","moduleId":"t1-500mw","operation":"Line","speedMmMin":500,"powerMaxPercent":50},
               "paths":[{"closed":false,"points":[0,0,"NaN",5,10,10]}]},
              {"type":"vector","id":"b","name":"far away","x":500,"y":-300,"width":10,"height":10,
               "profile":{"name":"p","moduleId":"t1-500mw","operation":"Line","speedMmMin":500,"powerMaxPercent":50},
               "paths":[{"closed":false,"points":[0,0,10,10]}]},
              {"type":"vector","id":"c","name":"edge","x":50,"y":10,"width":10,"height":10,
               "profile":{"name":"p","moduleId":"t1-500mw","operation":"Line","speedMmMin":500,"powerMaxPercent":50},
               "paths":[{"closed":false,"points":[0,0,10,10]}]},
              {"type":"vector","id":"d","name":"bad profile","x":1,"y":1,"width":10,"height":10,
               "profile":{"name":"p","moduleId":"t1-500mw","operation":"Line","speedMmMin":"NaN","powerMaxPercent":50},
               "paths":[{"closed":false,"points":[0,0,10,10]}]},
              {"type":"vector","id":"e","name":"no profile","x":1,"y":1,"width":10,"height":10,
               "paths":[{"closed":false,"points":[0,0,10,10]}]},
              {"type":"vector","id":"f","name":"broken","width":"wide"}
             ]}
            """)));
        var doc = ProjectFile.Load(path, Opts);

        var m = doc.Material!;
        Assert.True(m.Width > 0 && m.Height > 0 && double.IsFinite(m.X));
        Assert.InRange(m.ThicknessMm, 0, 20);

        var byId = doc.Items.ToDictionary(i => i.Id);
        Assert.Equal(5, byId.Count); // "f" skipped
        var a = byId["a"];
        Assert.False(a.Enabled);
        Assert.True(double.IsFinite(a.X) && a.Width > 0 && a.Height > 0 && a.RotationDeg == 0);
        Assert.Equal(2, ((VectorItem)a).Paths[0].Points.Count);

        var b = byId["b"];
        Assert.False(b.Enabled);
        Assert.InRange(b.X, 0, 45);
        Assert.InRange(b.Y, 0, 45);

        var c = byId["c"];
        Assert.True(c.Enabled); // partially outside: flagged, the job checks refuse it
        Assert.Contains(doc.LoadWarnings, w => w.Contains("edge") && w.Contains("beyond the bed"));

        Assert.False(byId["d"].Enabled);
        Assert.False(byId["e"].Enabled);
        Assert.Contains(doc.LoadWarnings, w => w.Contains("broken") || w.Contains("Item #6"));
    }

    [Fact]
    public void BlockedMaterialProfileDisablesItem()
    {
        var path = WriteZip(("project.json", Json("""
            {"schemaVersion":1,"items":[{"type":"vector","id":"a","name":"x","x":1,"y":1,"width":10,"height":10,
              "profile":{"name":"PVC sign","material":"PVC","moduleId":"t1-500mw","operation":"Line","speedMmMin":500,"powerMaxPercent":50},
              "paths":[{"closed":false,"points":[0,0,10,10]}]}]}
            """)));
        var doc = ProjectFile.Load(path, Opts);
        Assert.False(Assert.Single(doc.Items).Enabled);
        Assert.Contains(doc.LoadWarnings, w => w.Contains("PVC", StringComparison.OrdinalIgnoreCase) || w.Contains("pvc"));
    }

    [Fact]
    public void DuplicateIdsAreReassigned()
    {
        var doc = FullProject();
        doc.Items[1].Id = doc.Items[0].Id;
        var path = Path.Combine(_dir, "dup.lsproj");
        ProjectFile.Save(doc, path);
        var back = ProjectFile.Load(path, Opts);
        Assert.Equal(back.Items.Count, back.Items.Select(i => i.Id).Distinct().Count());
        Assert.Contains(back.LoadWarnings, w => w.Contains("duplicate"));
        // Both images still got their own raster.
        Assert.Equal(((ImageItem)doc.Items[1]).Source.Pixels, ((ImageItem)back.Items[1]).Source.Pixels);
    }

    [Fact]
    public void NaNValuesSurviveSaveAndAreRepairedOnLoad()
    {
        var doc = new ProjectDocument();
        doc.Items.Add(new VectorItem
        {
            Name = "nan", X = double.NaN, Y = 1, Width = 5, Height = 5, Profile = Profile("x", Operation.Line),
            Paths = new List<Polyline> { new(new[] { new Pt(0, 0), new Pt(1, 1) }, false) },
        });
        var path = Path.Combine(_dir, "nan.lsproj");
        ProjectFile.Save(doc, path);
        var back = ProjectFile.Load(path, Opts);
        Assert.False(back.Items[0].Enabled);
        Assert.Equal(0, back.Items[0].X);
    }

    [Fact]
    public void FailedSaveKeepsExistingFile()
    {
        var path = Path.Combine(_dir, "keep.lsproj");
        ProjectFile.Save(FullProject(), path);
        var before = File.ReadAllBytes(path);
        var bad = FullProject();
        Assert.Throws<ProjectFileException>(() => ProjectFile.Save(bad, path, new ProjectSaveOptions { ImageEncoder = new ThrowingEncoder() }));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(new[] { "keep.lsproj" }, Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    private sealed class ThrowingEncoder : IImageEncoder
    {
        public byte[] EncodePng(GrayImage image) => throw new InvalidOperationException("boom");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(7, 3)]
    [InlineData(300, 2)]
    public void GrayPngRoundTrips(int w, int h)
    {
        var g = Gradient(w, h);
        var png = GrayPng.Encode(g);
        Assert.True(GrayPng.IsPng(png));
        Assert.Equal(g.Pixels, GrayPng.Decode(png).Pixels);
    }

    [Fact]
    public void GrayPngRejectsCorruptAndHugeData()
    {
        var png = GrayPng.Encode(Gradient(10, 10));
        var bad = (byte[])png.Clone();
        bad[40] ^= 0xFF; // inside IDAT → checksum mismatch
        Assert.ThrowsAny<Exception>(() => GrayPng.Decode(bad));
        Assert.Throws<InvalidDataException>(() => GrayPng.Decode(png, maxPixels: 50));
        Assert.Throws<InvalidDataException>(() => GrayPng.Decode(new byte[] { 1, 2, 3 }));
    }

    [Fact]
    public void SettingsSnapshotNeverRestoresSafetySettings()
    {
        var s = new UserSettings { DefaultDryRun = true, WatchdogSeconds = 3, AutoConnect = false, JogStepMm = 1 };
        var snap = new ProjectSettingsSnapshot { JogStepMm = 0.1, ShowTravelMoves = false };
        snap.ApplyConvenienceTo(s);
        Assert.Equal(0.1, s.JogStepMm);
        Assert.True(s.DefaultDryRun);
        Assert.False(s.AutoConnect);
        Assert.Equal(3, s.WatchdogSeconds);
        new ProjectSettingsSnapshot { JogStepMm = double.NaN }.ApplyConvenienceTo(s);
        Assert.Equal(0.1, s.JogStepMm);
    }

    // ───────────── helpers ─────────────

    private static byte[] Json(string s) => Encoding.UTF8.GetBytes(s);

    private string WriteZip(params (string Name, byte[] Data)[] entries)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".lsproj");
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var (name, data) in entries)
            {
                var e = zip.CreateEntry(name);
                using var s = e.Open();
                s.Write(data);
            }
        }
        return path;
    }
}
