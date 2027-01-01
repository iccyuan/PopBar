using System.Windows;
using System.Windows.Media;
using PopBar.UI;
using Xunit;

namespace PopBar.Tests;

public class DirectWriteTextEngineTests
{
    private static readonly FontFamily UiFont = new("Segoe UI Variable Text, Microsoft YaHei UI, Microsoft YaHei, Segoe UI");

    [Fact]
    public void EngineInitializesAndResolvesInstalledFamily()
    {
        Assert.True(DirectWriteTextEngine.IsAvailable);
        string resolved = DirectWriteTextEngine.ResolveFamily("NonExistentFont12345, Microsoft YaHei UI, Segoe UI");
        Assert.Equal("Microsoft YaHei UI", resolved);
    }

    [Fact]
    public void MeasureReturnsPositiveDimensionsAndWrapsToWidth()
    {
        var single = DirectWriteTextEngine.Measure(
            "复制 搜索 翻译 解释 启用 PopBar 开机自动启动", UiFont, 14, FontWeights.Normal, FontStyles.Normal,
            double.PositiveInfinity, double.PositiveInfinity, TextWrapping.NoWrap, TextTrimming.None, TextAlignment.Left, 1.5);

        Assert.True(single.Width > 100);
        Assert.InRange(single.Height, 12, 30);

        var wrapped = DirectWriteTextEngine.Measure(
            "这是一段较长的中文测试文本，用来验证 DirectWrite 自动换行功能是否按最大宽度正确折行。", UiFont, 14, FontWeights.Normal, FontStyles.Normal,
            120, double.PositiveInfinity, TextWrapping.Wrap, TextTrimming.None, TextAlignment.Left, 1.5);

        Assert.True(wrapped.Width <= 122);
        Assert.True(wrapped.Height > single.Height * 1.5);
    }

    [Theory]
    [InlineData(0x00, 0x00, 0x00, 0xF6, 0xF8, 0xFB, 400)] // light theme regular (4x4 Mitchell-Netravali)
    [InlineData(0x00, 0x00, 0x00, 0xF6, 0xF8, 0xFB, 700)] // light theme bold (4x4 exact box)
    [InlineData(0xFF, 0xFF, 0xFF, 0x1E, 0x23, 0x2D, 400)] // dark theme regular (4x4 Mitchell-Netravali)
    [InlineData(0xFF, 0xFF, 0xFF, 0x1E, 0x23, 0x2D, 700)] // dark theme bold (4x4 exact box)
    public void Render4xOutlineProducesValidZeroFringePremultipliedGlyphs(
        byte fgR, byte fgG, byte fgB, byte bgR, byte bgG, byte bgB, int weight)
    {
        var fg = Color.FromRgb(fgR, fgG, fgB);
        var bg = Color.FromRgb(bgR, bgG, bgB);
        var glyph = DirectWriteTextEngine.Render(
            "复制 翻译 PopBar", UiFont, 14, FontWeight.FromOpenTypeWeight(weight), FontStyles.Normal,
            double.PositiveInfinity, double.PositiveInfinity, TextWrapping.NoWrap, TextTrimming.None, TextAlignment.Left,
            1.5, fg, IntPtr.Zero, bg);

        Assert.NotNull(glyph);
        var bmp = glyph!.Value.Bitmap;
        Assert.True(bmp.IsFrozen);
        Assert.Equal(PixelFormats.Pbgra32, bmp.Format);
        Assert.True(bmp.PixelWidth > 40);
        Assert.True(bmp.PixelHeight > 14);

        int stride = bmp.PixelWidth * 4;
        var px = new byte[bmp.PixelHeight * stride];
        bmp.CopyPixels(px, stride, 0);

        int opaqueOrPartial = 0;
        int transparent = 0;
        for (int i = 0; i < px.Length; i += 4)
        {
            byte pb = px[i], pg = px[i + 1], pr = px[i + 2], pa = px[i + 3];
            Assert.True(pr <= pa && pg <= pa && pb <= pa);
            if (pa == 0)
            {
                transparent++;
            }
            else
            {
                opaqueOrPartial++;
                // Pure monochrome ink via 4x4 outline + Mitchell-Netravali must have zero RGB color fringes.
                Assert.Equal(pr, pg);
                Assert.Equal(pg, pb);
            }
        }

        Assert.True(opaqueOrPartial > 100);
        Assert.True(transparent > 100);
    }
}
