using LaserStudio.Core.Gcode;
using LaserStudio.Core.Imaging;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;
using Xunit;

namespace LaserStudio.Tests;

public class DeepCloneTests
{
    [Fact]
    public void VectorCloneIsIndependentAndComplete()
    {
        var v = new VectorItem
        {
            Name = "T", Paths = new() { new Polyline(new[] { new Pt(0, 0), new Pt(1, 0), new Pt(1, 1) }, true) },
            Shape = new ShapeSpec { Kind = ShapeKind.Rectangle, Width = 5, Height = 3 },
            TextSpecJson = "{\"Text\":\"x\",\"Font\":\"Arial\"}", SourceSvg = "<svg/>",
            X = 1, Y = 2, Width = 5, Height = 3, RotationDeg = 30, LockAspect = false, MirrorX = true, Locked = true, Enabled = false,
        };
        v.Profile.SpeedMmMin = 321;
        var c = (VectorItem)v.DeepClone();
        Assert.Equal(v.Id, c.Id);
        Assert.Equal((v.X, v.Y, v.Width, v.Height, v.RotationDeg), (c.X, c.Y, c.Width, c.Height, c.RotationDeg));
        Assert.Equal((v.LockAspect, v.MirrorX, v.Locked, v.Enabled), (c.LockAspect, c.MirrorX, c.Locked, c.Enabled));
        Assert.Equal(v.TextSpecJson, c.TextSpecJson);
        Assert.Equal(v.SourceSvg, c.SourceSvg);
        Assert.Equal(321, c.Profile.SpeedMmMin);
        // Mutating the original must not touch the clone.
        v.Paths[0].Points[0] = new Pt(9, 9);
        v.Paths.Add(new Polyline());
        v.Shape.Width = 99;
        v.Profile.SpeedMmMin = 1;
        Assert.Equal(new Pt(0, 0), c.Paths[0].Points[0]);
        Assert.Single(c.Paths);
        Assert.Equal(5, c.Shape!.Width);
        Assert.Equal(321, c.Profile.SpeedMmMin);
    }

    [Fact]
    public void ImageCloneCopiesAdjustmentsAndSharesPixels()
    {
        var img = new ImageItem { Source = new GrayImage(2, 2, new byte[4]), SourceBytes = new byte[] { 1 }, SourceFileName = "a.png" };
        img.Adjust.Brightness = 0.5;
        var c = (ImageItem)img.DeepClone();
        Assert.Same(img.Source, c.Source);
        Assert.Equal("a.png", c.SourceFileName);
        img.Adjust.Brightness = -1;
        Assert.Equal(0.5, c.Adjust.Brightness);
    }
}
