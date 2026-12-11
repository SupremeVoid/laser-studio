using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;

namespace LaserStudio.Tests;

/// <summary>Regression tests for the review findings on the 0.2 features (material frame, first burn, ellipse margin, project limits…).</summary>
public sealed class ReviewFix02Tests : IDisposable
{
    private static readonly MachineConfig M = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "LaserStudioTests", "rf02-" + Guid.NewGuid().ToString("N"));

    public ReviewFix02Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static string Messages(ValidationReport r) => string.Join(" | ", r.Issues.Select(i => $"{i.Severity}: {i.Message}"));

    private static List<string> SquareJob(double x, double y, double size)
    {
        var item = new VectorItem
        {
            Name = "sq", Paths = new() { new Polyline(new[] { new Pt(0, 0), new Pt(1, 0), new Pt(1, 1), new Pt(0, 1) }, true) },
            X = x, Y = y, Width = size, Height = size,
            Profile = new MaterialProfile { Name = "l", Operation = Operation.Line, SpeedMmMin = 600, PowerMaxPercent = 40 },
        };
        return JobBuilder.Generate(new DesignItem[] { item }, M, "sq", false, new Pt(0, 0));
    }

    // ───────────── material is in MACHINE coordinates ─────────────

    [Fact]
    public void MaterialCheckFollowsThePhysicalPieceWhenTheWorkOffsetChanges()
    {
        // The piece lies at machine 10..40. The user sets the work origin at its corner (WCO = 10,10) and places the
        // design at work 5..25 = machine 15..35: inside.
        var piece = new MaterialPiece { X = 10, Y = 10, Width = 30, Height = 30, EdgeMarginMm = 0.5 };
        var lines = SquareJob(5, 5, 20);
        var withOrigin = JobBuilder.Build(lines, M, new Pt(10, 10), 1000, true, false, piece);
        Assert.False(withOrigin.MaterialReport!.HasOutside, Messages(withOrigin.Report));
        // The report is in machine coordinates: no outside segments, burns checked at 15..35.

        // Same piece, same design, but WCO = 0: the design burns at machine 5..25 – off the lower-left of the piece.
        var noOrigin = JobBuilder.Build(lines, M, new Pt(0, 0), 1000, true, false, piece);
        Assert.True(noOrigin.MaterialReport!.LeavesMaterial);
        // Outside segments are reported in machine coordinates (the lower-left corner of the square at machine 5,5).
        Assert.Contains(noOrigin.MaterialReport.OutsideSegments, s => Math.Abs(s.From.X - 5) < 1e-6 && Math.Abs(s.From.Y - 5) < 1e-6);

        // The reviewer's scenario: piece captured at machine 10..40, then 'Set origin here' at machine (10,10) and the
        // design centred on the piece. With work coordinates the material would have shifted to machine 20..50 and a
        // design at machine 20..50 would have passed; in machine coordinates the same design is caught.
        var shifted = JobBuilder.Build(SquareJob(10, 10, 30), M, new Pt(10, 10), 1000, true, false, piece);
        Assert.True(shifted.MaterialReport!.LeavesMaterial);
        Assert.Equal(Math.Sqrt(200), shifted.MaterialReport.MaxBeyondEdgeMm, 3); // corner (50,50) vs piece corner (40,40)
    }

    // ───────────── first burn from an unknown head position ─────────────

    private static ValidationReport Validate(params string[] program)
    {
        var lines = JobValidator.WithSafePreamble(JobValidator.Clean(program));
        var a = TimeEstimator.Analyze(lines, M);
        return JobValidator.Validate(lines, a, M, new Pt(0, 0), 1000, true);
    }

    [Fact]
    public void BurnBeforeAnyAbsolutePositionIsRefused()
    {
        var r = Validate("M4 S500", "G1 X15 Y15 F600", "M5 S0");
        Assert.Contains(r.Issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("before the program has moved to an absolute X/Y position"));

        // Only X known, then a burn in Y: the X start is known but Y is not.
        var half = Validate("G0 X5", "M4 S500", "G1 Y15 F600", "M5 S0");
        Assert.Contains(half.Issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("absolute X/Y position"));

        // A rapid to the start first: fine.
        var ok = Validate("G0 X12 Y12", "M4 S500", "G1 X15 Y15 F600", "M5 S0");
        Assert.False(ok.HasErrors, Messages(ok));
    }

    [Fact]
    public void BurnFromUnknownStartIsRefusedWhateverTheBuildTimeHeadPosition()
    {
        // The reviewer's scratch case: material 10..20, build-time head at (12,12) made the first burn look inside.
        var piece = new MaterialPiece { X = 10, Y = 10, Width = 10, Height = 10, EdgeMarginMm = 0 };
        var lines = new List<string> { "M4 S500", "G1 X15 Y15 F600", "M5 S0" };
        var job = JobBuilder.Build(lines, M, new Pt(0, 0), 1000, true, false, piece, new Pt(12, 12));
        Assert.True(job.Report.HasErrors, Messages(job.Report));
    }

    [Fact]
    public void GeneratedJobsAlwaysMoveBeforeTheyBurn()
    {
        var job = JobBuilder.Build(SquareJob(5, 5, 10), M, new Pt(0, 0), 1000, true, false, null);
        Assert.False(job.Report.HasErrors, Messages(job.Report));
        var img = new ImageItem
        {
            Name = "img", Source = new GrayImage(8, 8), X = 5, Y = 5, Width = 8, Height = 8,
            Profile = new MaterialProfile { Name = "i", Operation = Operation.Image, SpeedMmMin = 600, PowerMaxPercent = 40, LineIntervalMm = 0.2 },
        };
        var lines = JobBuilder.Generate(new DesignItem[] { img }, M, "img", false, new Pt(0, 0));
        var ij = JobBuilder.Build(lines, M, new Pt(0, 0), 1000, true, false, null);
        Assert.DoesNotContain(ij.Report.Issues, i => i.Message.Contains("absolute X/Y position"));
    }

    // ───────────── ellipse edge margin ─────────────

    private static List<string> Burns(params (double X0, double Y0, double X1, double Y1)[] lines)
    {
        var o = new List<string> { "M4 S500" };
        foreach (var (x0, y0, x1, y1) in lines)
        {
            o.Add(FormattableString.Invariant($"G0 X{x0} Y{y0}"));
            o.Add(FormattableString.Invariant($"G1 X{x1} Y{y1} F600"));
        }
        o.Add("M5 S0");
        return o;
    }

    private static double BruteDistanceToEllipseEdge(double cx, double cy, double a, double b, Pt p, int n = 20000)
    {
        double best = double.MaxValue;
        for (int i = 0; i < n; i++)
        {
            double t = 2 * Math.PI * i / n;
            double dx = cx + a * Math.Cos(t) - p.X, dy = cy + b * Math.Sin(t) - p.Y;
            best = Math.Min(best, dx * dx + dy * dy);
        }
        return Math.Sqrt(best);
    }

    [Fact]
    public void ElongatedEllipseMarginIsTheTrueInnerOffset()
    {
        var mat = new MaterialPiece { X = 0, Y = 0, Width = 50, Height = 10, EdgeMarginMm = 2, Shape = MaterialShape.Ellipse };
        // The reviewer's point: inside the "shrunk ellipse" (23 × 3) but only ~1.5 mm from the real edge.
        Assert.True(BruteDistanceToEllipseEdge(25, 5, 25, 5, new Pt(46, 6.2)) < 2);
        var near = MaterialCheck.Analyze(TimeEstimator.Analyze(Burns((46, 6.2, 46.05, 6.2)), M), mat);
        Assert.True(near.HasOutside);
        Assert.False(near.LeavesMaterial);

        // Well inside: no warning.
        var centre = MaterialCheck.Analyze(TimeEstimator.Analyze(Burns((15, 5, 35, 5)), M), mat);
        Assert.False(centre.HasOutside);

        // A diagonal burn across the piece: the outside length matches a brute-force reference.
        var a = new Pt(3, 3);
        var b = new Pt(47, 7.5);
        var cross = MaterialCheck.Analyze(TimeEstimator.Analyze(Burns((a.X, a.Y, b.X, b.Y)), M), mat);
        double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        int samples = 2000;
        double outside = 0;
        for (int i = 0; i < samples; i++)
        {
            double t = (i + 0.5) / samples;
            var p = new Pt(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
            bool inEllipse = Math.Pow((p.X - 25) / 25, 2) + Math.Pow((p.Y - 5) / 5, 2) <= 1;
            if (!inEllipse || BruteDistanceToEllipseEdge(25, 5, 25, 5, p, 4000) < 2) outside += len / samples;
        }
        Assert.Equal(outside, cross.OutsideBurnLengthMm, 1);
    }

    [Fact]
    public void UsableOutlineKeepsTheMarginEverywhere()
    {
        var mat = new MaterialPiece { X = 2, Y = 3, Width = 50, Height = 10, EdgeMarginMm = 2, Shape = MaterialShape.Ellipse };
        var outline = MaterialCheck.UsableOutline(mat);
        Assert.True(outline.Count > 20);
        foreach (var p in outline.Where((_, i) => i % 7 == 0))
            Assert.True(BruteDistanceToEllipseEdge(27, 8, 25, 5, p) >= 2 - 1e-3, $"{p} too close to the edge");
        // Circle and rectangle: the simple shrink is exact.
        var rect = MaterialCheck.UsableOutline(new MaterialPiece { X = 0, Y = 0, Width = 20, Height = 10, EdgeMarginMm = 1 });
        Assert.Equal(new[] { new Pt(1, 1), new Pt(19, 1), new Pt(19, 9), new Pt(1, 9) }, rect);
        Assert.Empty(MaterialCheck.UsableOutline(new MaterialPiece { Width = 3, Height = 3, EdgeMarginMm = 2 }));
    }

    // ───────────── rounded / chamfered polygons & stars ─────────────

    [Theory]
    [InlineData(ShapeKind.Star, 30, 30, CornerStyle.Round, 2)]
    [InlineData(ShapeKind.Polygon, 30, 20, CornerStyle.Round, 5)]
    [InlineData(ShapeKind.Polygon, 30, 20, CornerStyle.Chamfer, 3)]
    public void ParametricShapesAreNotStretchedToTheirOutlineBounds(ShapeKind kind, double w, double h, CornerStyle corners, double r)
    {
        var spec = new ShapeSpec { Kind = kind, Width = w, Height = h, Corners = corners, CornerRadius = r, Sides = kind == ShapeKind.Star ? 5 : 6 };
        var raw = ShapeFactory.Build(spec);
        var item = new VectorItem { Paths = raw, Shape = spec, X = 7, Y = 4, Width = w, Height = h };
        var placed = item.Placed();
        // 1:1 – the placed outline is the raw outline moved to the item's corner (what the shape dialog previews).
        for (int i = 0; i < raw.Count; i++)
            for (int k = 0; k < raw[i].Points.Count; k++)
            {
                Assert.Equal(raw[i].Points[k].X + 7, placed[i].Points[k].X, 9);
                Assert.Equal(raw[i].Points[k].Y + 4, placed[i].Points[k].Y, 9);
            }
        Assert.Equal(w / h, item.NativeAspect, 9);
        // Resizing the box still scales the shape with it.
        item.Width = 2 * w;
        Assert.Equal(GeometryOps.Bounds(raw).Width * 2, GeometryOps.Bounds(item.Placed()).Width, 6);
    }

    // ───────────── generator limits (defence in depth) ─────────────

    [Fact]
    public void GeneratorsClampPassesAndLineInterval()
    {
        var sq = new Polyline(new[] { new Pt(0, 0), new Pt(10, 0), new Pt(10, 10), new Pt(0, 10) }, true);
        var w = new GcodeWriter();
        VectorGenerator.GenerateLines(w, new[] { sq }, new VectorOptions { Passes = 100_000_000, SpeedMmMin = 600, PowerPercent = 10 }, M);
        Assert.Equal(GeometryOps.MaxPasses, w.Lines.Count(l => l.Contains("Line pass")));
        var segs = GeometryOps.Hatch(new[] { sq }, 1e-9, 0);
        Assert.InRange(segs.Count, 1, (int)(10 / GeometryOps.MinLineIntervalMm) + 2);
    }

    // ───────────── project files ─────────────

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

    private const string ProfileJson = """{"name":"p","moduleId":"t1-500mw","operation":"Line","speedMmMin":500,"powerMaxPercent":50}""";

    [Fact]
    public void HugeShapesCountAgainstThePointLimit()
    {
        // Each item expands to the clamped ellipse's outline; enough of them to exceed the point limit.
        int perItem = ShapeFactory.Build(new ShapeSpec { Kind = ShapeKind.Ellipse, Width = ProjectFile.MaxShapeSizeMm, Height = ProjectFile.MaxShapeSizeMm }).Sum(p => p.Points.Count);
        int count = 5_000_000 / perItem + 20;
        var items = string.Join(",", Enumerable.Range(0, count).Select(i =>
            $$$"""{"type":"vector","name":"e{{{i}}}","x":1,"y":1,"width":10,"height":10,"profile":{{{ProfileJson}}},"shape":{"kind":"Ellipse","width":100000,"height":100000}}"""));
        var path = WriteZip(("project.json", Json($$"""{"schemaVersion":1,"items":[{{items}}]}""")));
        var doc = ProjectFile.Load(path, new ProjectLoadOptions { ImageDecoder = GrayPng.Instance });
        long points = doc.Items.OfType<VectorItem>().Sum(v => v.Paths.Sum(p => (long)p.Points.Count));
        Assert.InRange(points, 1, 5_000_000);
        Assert.Equal(5_000_000 / perItem, doc.Items.Count);
        Assert.Contains(doc.LoadWarnings, w => w.Contains("too many vector points"));
        Assert.All(doc.Items.OfType<VectorItem>(), v => Assert.True(v.Shape!.Width <= ProjectFile.MaxShapeSizeMm));
    }

    [Fact]
    public void ItemCountIsLimited()
    {
        var items = string.Join(",", Enumerable.Range(0, ProjectFile.MaxItems + 5).Select(i =>
            $$"""{"type":"vector","name":"l","x":1,"y":1,"width":1,"height":1,"profile":{{ProfileJson}},"paths":[{"closed":false,"points":[0,0,1,1]}]}"""));
        var path = WriteZip(("project.json", Json($$"""{"schemaVersion":1,"items":[{{items}}]}""")));
        var doc = ProjectFile.Load(path, new ProjectLoadOptions { ImageDecoder = GrayPng.Instance });
        Assert.Equal(ProjectFile.MaxItems, doc.Items.Count);
        Assert.Contains(doc.LoadWarnings, w => w.Contains("objects"));
    }

    [Fact]
    public void SharedRasterAssetIsDecodedOnceAndShared()
    {
        var png = GrayPng.Encode(new GrayImage(64, 64));
        var items = string.Join(",", Enumerable.Range(0, 50).Select(i =>
            $$"""{"type":"image","name":"i{{i}}","x":1,"y":1,"width":10,"height":10,"profile":{{ProfileJson}},"rasterAsset":"assets/a.raster.png"}"""));
        var path = WriteZip(("project.json", Json($$"""{"schemaVersion":1,"items":[{{items}}]}""")), ("assets/a.raster.png", png));
        var doc = ProjectFile.Load(path, new ProjectLoadOptions { ImageDecoder = GrayPng.Instance });
        var imgs = doc.Items.OfType<ImageItem>().ToList();
        Assert.Equal(50, imgs.Count);
        Assert.All(imgs, i => Assert.Same(imgs[0].Source, i.Source));
    }

    /// <summary>A PNG that only declares its size (valid header, tiny data): a decompression bomb candidate.</summary>
    private static byte[] DeclaredPng(int w, int h, byte depth = 16, byte colorType = 6)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        void Chunk(string type, byte[] body)
        {
            var len = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(len, body.Length);
            ms.Write(len);
            var tb = Encoding.ASCII.GetBytes(type);
            ms.Write(tb);
            ms.Write(body);
            var crc = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(tb.Concat(body).ToArray()));
            ms.Write(crc);
        }
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = depth; ihdr[9] = colorType;
        Chunk("IHDR", ihdr);
        using (var z = new MemoryStream())
        {
            using (var zs = new ZLibStream(z, CompressionLevel.Optimal, leaveOpen: true)) zs.Write(new byte[1024]);
            Chunk("IDAT", z.ToArray());
        }
        Chunk("IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static uint Crc32(byte[] data)
    {
        uint c = 0xFFFFFFFF;
        foreach (var b in data)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFF;
    }

    [Fact]
    public void OversizedRasterIsRejectedBeforeItIsInflated()
    {
        var bomb = DeclaredPng(8192, 8192);
        var items = string.Join(",", Enumerable.Range(0, 6).Select(i =>
            $$"""{"type":"image","name":"b{{i}}","x":1,"y":1,"width":10,"height":10,"profile":{{ProfileJson}},"rasterAsset":"assets/b.raster.png"}"""));
        var path = WriteZip(("project.json", Json($$"""{"schemaVersion":1,"items":[{{items}}]}""")), ("assets/b.raster.png", bomb));
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var doc = ProjectFile.Load(path, new ProjectLoadOptions { ImageDecoder = GrayPng.Instance });
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.Empty(doc.Items);
        Assert.Contains(doc.LoadWarnings, w => w.Contains("larger than allowed"));
        Assert.True(allocated < 100L * 1024 * 1024, $"allocated {allocated / (1024 * 1024)} MB");
        // The decoder itself bounds the inflated buffer by the pixel limit.
        Assert.Throws<InvalidDataException>(() => GrayPng.Decode(bomb, maxPixels: 1000));
        Assert.True(GrayPng.TryReadSize(bomb, out int w, out int h) && w == 8192 && h == 8192);
    }

    [Fact]
    public void NewerFormatLoadsWithAllItemsExcluded()
    {
        var path = WriteZip(("project.json", Json($$"""
            {"schemaVersion":99,"items":[{"type":"vector","name":"l","x":1,"y":1,"width":10,"height":1,"enabled":true,"profile":{{ProfileJson}},
              "paths":[{"closed":false,"points":[0,0,10,1]}]}]}
            """)));
        var doc = ProjectFile.Load(path, new ProjectLoadOptions { ImageDecoder = GrayPng.Instance });
        var v = Assert.Single(doc.Items);
        Assert.False(v.Enabled);
        Assert.Single(doc.LoadWarnings, w => w.Contains("newer Laser Studio") && w.Contains("excluded"));
    }

    [Fact]
    public void MaterialIsSavedInMachineCoordinates()
    {
        var doc = new ProjectDocument { Material = new MaterialPiece { X = 10, Y = 12, Width = 20, Height = 15 } };
        var path = Path.Combine(_dir, "m.lsproj");
        ProjectFile.Save(doc, path);
        using (var zip = ZipFile.OpenRead(path))
        using (var r = new StreamReader(zip.GetEntry("project.json")!.Open()))
            Assert.Contains("\"coordinates\": \"machine\"", r.ReadToEnd(), StringComparison.OrdinalIgnoreCase);
        var back = ProjectFile.Load(path, new ProjectLoadOptions { ImageDecoder = GrayPng.Instance });
        Assert.Equal((10.0, 12.0), (back.Material!.X, back.Material.Y));
        Assert.DoesNotContain(back.LoadWarnings, w => w.Contains("older version"));

        // A 0.2.0 file (no "coordinates") made with a work origin: the position may be off – say so.
        var old = WriteZip(("project.json", Json("""
            {"schemaVersion":1,"options":{"originMode":"CurrentPosition"},"material":{"width":20,"height":10,"x":3,"y":4}}
            """)));
        var od = ProjectFile.Load(old, new ProjectLoadOptions { ImageDecoder = GrayPng.Instance });
        Assert.Contains(od.LoadWarnings, w => w.Contains("older version"));
    }
}
