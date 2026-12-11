using LaserStudio.Core.Vector;
using Xunit;

namespace LaserStudio.Tests;

public class TextSpecTests
{
    [Fact]
    public void RoundTripsAllProperties()
    {
        var s = new TextSpec
        {
            Text = "Line 1\nLine 2", Font = "Arial", CapHeightMm = 6.5, Bold = true, Italic = true, Filled = false,
            Align = TextAlign.Center, LetterSpacingMm = 0.8, LineSpacing = 1.4,
        };
        var r = TextSpec.FromJson(s.ToJson());
        Assert.NotNull(r);
        Assert.Equal(s.Text, r!.Text);
        Assert.Equal("Arial", r.Font);
        Assert.Equal(6.5, r.CapHeightMm);
        Assert.True(r.Bold && r.Italic && !r.Filled);
        Assert.Equal(TextAlign.Center, r.Align);
        Assert.Equal(0.8, r.LetterSpacingMm);
        Assert.Equal(1.4, r.LineSpacing);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"Text\":\"\",\"Font\":\"Arial\"}")]
    [InlineData("{\"Text\":\"x\",\"Font\":\"\"}")]
    public void RejectsMissingOrInvalid(string? json) => Assert.Null(TextSpec.FromJson(json));

    [Fact]
    public void RepairsNonsenseNumbers()
    {
        var r = TextSpec.FromJson("{\"Text\":\"x\",\"Font\":\"Arial\",\"CapHeightMm\":-3,\"LineSpacing\":0}");
        Assert.NotNull(r);
        Assert.Equal(8, r!.CapHeightMm);
        Assert.Equal(1, r.LineSpacing);
    }

    [Fact]
    public void DisplayNameIsShortAndSingleLine()
    {
        var s = new TextSpec { Text = "abc\ndefghijklmnopqrstuvwxyz" };
        Assert.Equal("Text \"abc defghijklmnopqrs…\"", s.DisplayName);
    }
}
