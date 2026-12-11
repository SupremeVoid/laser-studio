using LaserStudio.Core.Imaging;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Profiles;
using Xunit;

namespace LaserStudio.Tests;

/// <summary>Photos on coated metal: grayscale warning, invert hint, dithered metal profiles.</summary>
public class ImageMaterialAdviceTests
{
    private static MaterialProfile Profile(string material, string name, ImageMode mode, Operation op = Operation.Image) =>
        new() { Id = "t", ModuleId = "t1pro-1600mw", Material = material, Name = name, Operation = op, ImageMode = mode, SpeedMmMin = 300, PowerMaxPercent = 100 };

    [Fact]
    public void Grayscale_on_anodized_profile_warns_and_hints_invert()
    {
        var a = ImageMaterialAdvice.Check(Profile("Anodized aluminium", "x", ImageMode.Grayscale), inverted: false, materialKind: null);
        Assert.Contains(a, x => x.IsWarning && x.Text == ImageMaterialAdvice.GrayscaleOnMetal);
        Assert.Contains(a, x => !x.IsWarning && x.Text == ImageMaterialAdvice.InvertOnMetal);
    }

    [Fact]
    public void Placed_metal_material_counts_even_with_a_wood_profile()
    {
        // The reported case: a wood grayscale profile used on the metal card from the package.
        var p = Profile("Wood (plywood, basswood)", "Wood – photo (grayscale)", ImageMode.Grayscale);
        Assert.Empty(ImageMaterialAdvice.Check(p, false, "Wood (plywood, basswood)"));
        Assert.Contains(ImageMaterialAdvice.Check(p, false, "Painted / powder-coated metal"), x => x.IsWarning);
    }

    [Fact]
    public void Dithered_and_inverted_on_metal_needs_no_advice()
    {
        var p = Profile("Anodized aluminium", "Anodized alu – photo (dithered)", ImageMode.JarvisJudiceNinke);
        Assert.Empty(ImageMaterialAdvice.Check(p, inverted: true, materialKind: null));
        Assert.Single(ImageMaterialAdvice.Check(p, inverted: false, materialKind: null)); // only the invert hint
    }

    [Fact]
    public void Non_image_operations_and_wood_get_no_advice()
    {
        Assert.Empty(ImageMaterialAdvice.Check(Profile("Anodized aluminium", "fill", ImageMode.Grayscale, Operation.Fill), false, null));
        Assert.Empty(ImageMaterialAdvice.Check(Profile("Wood", "photo", ImageMode.Grayscale), false, "Bamboo"));
        Assert.False(ImageMaterialAdvice.IsCoatedMetal(null));
        Assert.True(ImageMaterialAdvice.IsCoatedMetal("Stainless STEEL card"));
    }

    [Theory]
    [InlineData("bi-s-anod-photo")]
    [InlineData("bi-s-paint-photo")]
    public void Metal_photo_profiles_are_dithered_valid_and_untested(string id)
    {
        var p = DefaultProfiles.All().Single(x => x.Id == id);
        Assert.Equal(Operation.Image, p.Operation);
        Assert.NotEqual(ImageMode.Grayscale, p.ImageMode);
        Assert.Equal(300, p.SpeedMmMin);
        Assert.Equal(100, p.PowerMaxPercent);
        Assert.False(p.Tested);
        Assert.Empty(ProfileRules.ValidateLaser(p, new MachineConfig(), LaserModule.Strong()));
        Assert.DoesNotContain(ImageMaterialAdvice.Check(p, true, null), x => x.IsWarning);
    }

    [Fact]
    public void Existing_profile_files_get_the_new_metal_profiles()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ls-profiles-{Guid.NewGuid():N}.json");
        try
        {
            var old = ProfileLibrary.Load(path);
            old.Profiles.RemoveAll(p => p.Id is "bi-s-anod-photo" or "bi-s-paint-photo");
            old.Save(path);
            var lib = ProfileLibrary.Load(path);
            Assert.Contains(lib.Profiles, p => p.Id == "bi-s-anod-photo");
            Assert.Contains(lib.Profiles, p => p.Id == "bi-s-paint-photo");
        }
        finally { File.Delete(path); }
    }
}
