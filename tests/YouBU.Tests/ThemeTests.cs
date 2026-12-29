using System.Windows.Media;

namespace YouBU.Tests;

public sealed class ThemeTests
{
    [Theory]
    [InlineData("#FFB900")] // yellow, lost on a light page
    [InlineData("#FFFFFF")]
    [InlineData("#000000")]
    [InlineData("#0078D4")]
    public void Any_accent_stands_out_in_both_themes(string hex)
    {
        var accent = (Color)ColorConverter.ConvertFromString(hex);
        foreach (var page in new[] { Color.FromRgb(0xF5, 0xF7, 0xFA), Color.FromRgb(0x16, 0x18, 0x1D) })
            Assert.True(Theme.Contrast(Theme.Readable(accent, page), page) >= 3);
    }

    [Fact]
    public void A_readable_accent_is_not_changed()
    {
        var blue = Color.FromRgb(0, 0x78, 0xD4);
        Assert.Equal(blue, Theme.Readable(blue, Colors.White));
    }
}
