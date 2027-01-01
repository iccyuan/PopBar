using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace PopBar.UI;

/// <summary>
/// "Frosted glass" without the OS: snapshot the screen under a (not yet visible) window rect, Gaussian-blur it
/// and hand it back as a brush. Works on every Windows version and for never-activated windows, where the
/// DWM / accent-policy acrylic falls back to a flat colour.
/// </summary>
internal static class FrostedGlass
{
    /// <summary>
    /// Windows 11 Acrylic-style luminance stabilization: compresses deep blacks (in light mode) or bright glare (in dark mode)
    /// so complex underlying content never drops text contrast into muddy grey blotches, while boosting chroma 1.25x so frosted
    /// colour and light boundaries remain vivid. When <paramref name="bakeTint"/> is provided, the tint is composited directly
    /// into an opaque (Alpha=255) bitmap so hardware ClearType renders cleanly on top without any translucent intermediate layer.
    /// </summary>
    internal static BitmapSource StabilizeAcrylic(BitmapSource src, bool dark, Color? bakeTint = null)
    {
        int w = src.PixelWidth, h = src.PixelHeight;
        if (w <= 0 || h <= 0) return src;
        int stride = w * 4;
        var buf = new byte[h * stride];
        src.CopyPixels(buf, stride, 0);
        bool hasTint = bakeTint is { A: > 0 };
        int tr = bakeTint?.R ?? 0, tg = bakeTint?.G ?? 0, tb = bakeTint?.B ?? 0, ta = bakeTint?.A ?? 0, tinv = 255 - ta;
        for (int i = 0; i < buf.Length; i += 4)
        {
            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
            int lum = (29 * b + 150 * g + 77 * r + 128) >> 8;
            int target = dark
                ? ((lum * 105 + 127) >> 8)
                : (168 + ((lum * 87 + 127) >> 8));
            int nb = target + (((b - lum) * 5) >> 2);
            int ng = target + (((g - lum) * 5) >> 2);
            int nr = target + (((r - lum) * 5) >> 2);
            nb = nb < 0 ? 0 : nb > 255 ? 255 : nb;
            ng = ng < 0 ? 0 : ng > 255 ? 255 : ng;
            nr = nr < 0 ? 0 : nr > 255 ? 255 : nr;
            if (hasTint)
            {
                nb = (tb * ta + nb * tinv + 127) / 255;
                ng = (tg * ta + ng * tinv + 127) / 255;
                nr = (tr * ta + nr * tinv + 127) / 255;
            }
            buf[i]     = (byte)nb;
            buf[i + 1] = (byte)ng;
            buf[i + 2] = (byte)nr;
            buf[i + 3] = 255;
        }
        var res = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, buf, stride);
        res.Freeze();
        return res;
    }

    /// <summary>Blurred image of the physical screen rect (x, y, w, h). Null when capture is not possible.</summary>
    public static ImageSource? Capture(int x, int y, int w, int h, double radius = 36, bool? dark = null, Color? bakeTint = null) =>
        CaptureScaled(x, y, w, h, downscale: 0.5, radius: Math.Max(24, radius * 0.72), dark: dark, bakeTint: bakeTint);

    /// <summary>
    /// Blurred, down-scaled snapshot of a large screen rect (e.g. a whole monitor) so a movable window can slide a
    /// viewbox over it instead of re-capturing. Blurring at half resolution is 4x cheaper and looks identical.
    /// </summary>
    public static BitmapSource? CaptureScaled(int x, int y, int w, int h, double downscale = 0.5, double radius = 18, bool? dark = null, Color? bakeTint = null)
    {
        if (w <= 0 || h <= 0) return null;
        try
        {
            int pad = (int)Math.Ceiling(radius * 1.5 / downscale);
            int cx = x - pad, cy = y - pad, cw = w + 2 * pad, ch = h + 2 * pad;
            BitmapSource src;
            using (var bmp = new Drawing.Bitmap(cw, ch, Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                using (var g = Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(cx, cy, 0, 0, bmp.Size);
                var data = bmp.LockBits(new Drawing.Rectangle(0, 0, cw, ch), Drawing.Imaging.ImageLockMode.ReadOnly, Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try { src = BitmapSource.Create(cw, ch, 96, 96, PixelFormats.Pbgra32, null, data.Scan0, data.Stride * ch, data.Stride); }
                finally { bmp.UnlockBits(data); }
            }
            src.Freeze();

            int sw = (int)Math.Ceiling(cw * downscale), sh = (int)Math.Ceiling(ch * downscale);
            var image = new Image { Source = src, Stretch = Stretch.Fill, Width = sw, Height = sh, Effect = new BlurEffect { Radius = radius, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance } };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.Linear);
            image.Measure(new Size(sw, sh));
            image.Arrange(new Rect(0, 0, sw, sh));
            var rtb = new RenderTargetBitmap(sw, sh, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(image);
            int sp = (int)Math.Round(pad * downscale);
            var cropped = new CroppedBitmap(rtb, new Int32Rect(sp, sp, Math.Max(1, sw - 2 * sp), Math.Max(1, sh - 2 * sp)));
            return StabilizeAcrylic(cropped, dark ?? Core.ThemeManager.IsDark, bakeTint);
        }
        catch (Exception ex)
        {
            Log.Warn("frosted capture (scaled) failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Blurred, down-scaled copy of an image already in hand (e.g. a frozen screenshot an overlay is drawn over), same
    /// framing as the source. There is no screen beyond its edges to pad with, so the rim is filled with a mirror of the
    /// edge: the blur then does not fade to transparent at the borders.
    /// </summary>
    public static BitmapSource? Blur(BitmapSource source, double downscale = 0.5, double radius = 18)
    {
        try
        {
            int sw = Math.Max(1, (int)Math.Ceiling(source.PixelWidth * downscale)), sh = Math.Max(1, (int)Math.Ceiling(source.PixelHeight * downscale));
            int pad = (int)Math.Ceiling(radius * 1.5);
            var mirror = new ImageBrush(source)
            {
                TileMode = TileMode.FlipXY, Stretch = Stretch.Fill,
                ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(pad, pad, sw, sh),
            };
            var fill = new System.Windows.Shapes.Rectangle
            {
                Width = sw + 2 * pad, Height = sh + 2 * pad, Fill = mirror,
                Effect = new BlurEffect { Radius = radius, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance },
            };
            RenderOptions.SetBitmapScalingMode(fill, BitmapScalingMode.Linear);
            fill.Measure(new Size(fill.Width, fill.Height));
            fill.Arrange(new Rect(0, 0, fill.Width, fill.Height));
            var rtb = new RenderTargetBitmap(sw + 2 * pad, sh + 2 * pad, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(fill);
            var cropped = new CroppedBitmap(rtb, new Int32Rect(pad, pad, sw, sh));
            return StabilizeAcrylic(cropped, Core.ThemeManager.IsDark);
        }
        catch (Exception ex)
        {
            Log.Warn("frosted blur failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>Convenience: an ImageBrush ready for a Border background (null when capture failed).</summary>
    public static ImageBrush? Brush(int x, int y, int w, int h, double radius = 36, bool? dark = null, Color? bakeTint = null)
    {
        var img = Capture(x, y, w, h, radius, dark, bakeTint);
        if (img == null) return null;
        var b = new ImageBrush(img) { Stretch = Stretch.Fill };
        b.Freeze();
        return b;
    }
}
