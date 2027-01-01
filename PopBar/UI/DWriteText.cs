using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;

namespace PopBar.UI;

/// <summary>
/// Drop-in text display element backed by native DirectWrite + Direct2D (<see cref="DirectWriteTextEngine"/>).
/// Inherits <see cref="TextElement"/> typography and foreground properties just like <see cref="TextBlock"/>,
/// follows live animated theme brushes, detects the underlying surface color for exact ClearType subpixel
/// blending, and draws 1:1 on the physical pixel grid with NearestNeighbor sampling (zero bilinear blur).
/// </summary>
public sealed class DWriteText : FrameworkElement
{
    /// <summary>Optional inherited surface color hint for frosted-glass / ImageBrush containers where no SolidColorBrush ancestor exists.</summary>
    public static readonly DependencyProperty SurfaceHintProperty = DependencyProperty.RegisterAttached(
        "SurfaceHint", typeof(Color?), typeof(DWriteText),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public static Color? GetSurfaceHint(DependencyObject element) => (Color?)element.GetValue(SurfaceHintProperty);
    public static void SetSurfaceHint(DependencyObject element, Color? value) => element.SetValue(SurfaceHintProperty, value);

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(DWriteText),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontFamilyProperty = TextElement.FontFamilyProperty.AddOwner(
        typeof(DWriteText),
        new FrameworkPropertyMetadata(SystemFonts.MessageFontFamily,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty FontSizeProperty = TextElement.FontSizeProperty.AddOwner(
        typeof(DWriteText),
        new FrameworkPropertyMetadata(14.0,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty FontWeightProperty = TextElement.FontWeightProperty.AddOwner(
        typeof(DWriteText),
        new FrameworkPropertyMetadata(FontWeights.Normal,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty FontStyleProperty = TextElement.FontStyleProperty.AddOwner(
        typeof(DWriteText),
        new FrameworkPropertyMetadata(FontStyles.Normal,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(DWriteText),
        new FrameworkPropertyMetadata(Brushes.Black,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits,
            (d, e) => ((DWriteText)d).Rehook(e.OldValue as Brush, e.NewValue as Brush)));

    public static readonly DependencyProperty TextWrappingProperty = DependencyProperty.Register(
        nameof(TextWrapping), typeof(TextWrapping), typeof(DWriteText),
        new FrameworkPropertyMetadata(TextWrapping.NoWrap, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextTrimmingProperty = DependencyProperty.Register(
        nameof(TextTrimming), typeof(TextTrimming), typeof(DWriteText),
        new FrameworkPropertyMetadata(TextTrimming.None, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextAlignmentProperty = DependencyProperty.Register(
        nameof(TextAlignment), typeof(TextAlignment), typeof(DWriteText),
        new FrameworkPropertyMetadata(TextAlignment.Left, FrameworkPropertyMetadataOptions.AffectsRender));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public FontFamily FontFamily { get => (FontFamily)GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    public double FontSize { get => (double)GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public FontWeight FontWeight { get => (FontWeight)GetValue(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
    public FontStyle FontStyle { get => (FontStyle)GetValue(FontStyleProperty); set => SetValue(FontStyleProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public TextWrapping TextWrapping { get => (TextWrapping)GetValue(TextWrappingProperty); set => SetValue(TextWrappingProperty, value); }
    public TextTrimming TextTrimming { get => (TextTrimming)GetValue(TextTrimmingProperty); set => SetValue(TextTrimmingProperty, value); }
    public TextAlignment TextAlignment { get => (TextAlignment)GetValue(TextAlignmentProperty); set => SetValue(TextAlignmentProperty, value); }

    private readonly EventHandler _brushChanged;
    private Brush? _hooked;

    public DWriteText()
    {
        _brushChanged = (_, _) => InvalidateVisual();
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        // Disable WPF bilinear resampling so 1:1 physical-pixel ClearType glyphs never smear across adjacent pixels.
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        Loaded += (_, _) => Rehook(null, Foreground);
        Unloaded += (_, _) => Rehook(Foreground, null);
    }

    private void Rehook(Brush? old, Brush? now)
    {
        if (ReferenceEquals(_hooked, old) && old is { IsFrozen: false })
        {
            old.Changed -= _brushChanged;
            _hooked = null;
        }
        if (now is { IsFrozen: false } && IsLoaded && !ReferenceEquals(_hooked, now))
        {
            now.Changed += _brushChanged;
            _hooked = now;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        string text = Text;
        if (string.IsNullOrEmpty(text)) return Size.Empty;

        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (scale <= 0) scale = 1.0;

        if (DirectWriteTextEngine.IsAvailable)
        {
            var measured = DirectWriteTextEngine.Measure(
                text, FontFamily, FontSize, FontWeight, FontStyle,
                availableSize.Width, availableSize.Height,
                TextWrapping, TextTrimming, TextAlignment, scale);
            if (measured.Width > 0 && measured.Height > 0)
                return new Size(
                    double.IsFinite(availableSize.Width) ? Math.Min(measured.Width, availableSize.Width) : measured.Width,
                    double.IsFinite(availableSize.Height) ? Math.Min(measured.Height, availableSize.Height) : measured.Height);
        }

        var ft = CreateFallbackFormattedText(text, availableSize.Width, scale);
        return new Size(Math.Ceiling(ft.WidthIncludingTrailingWhitespace), Math.Ceiling(ft.Height));
    }

    protected override void OnRender(DrawingContext dc)
    {
        string text = Text;
        if (string.IsNullOrEmpty(text)) return;

        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (scale <= 0) scale = 1.0;

        var fg = ResolveColor(Foreground);
        if (fg.A == 0) return;

        if (DirectWriteTextEngine.IsAvailable)
        {
            var source = PresentationSource.FromVisual(this);
            IntPtr hwnd = source is HwndSource hs ? hs.Handle : IntPtr.Zero;
            IntPtr hMon = DirectWriteTextEngine.MonitorForWindow(hwnd);
            Color refBg = ResolveReferenceBackground(fg);

            var glyph = DirectWriteTextEngine.Render(
                text, FontFamily, FontSize, FontWeight, FontStyle,
                RenderSize.Width, RenderSize.Height,
                TextWrapping, TextTrimming, TextAlignment, scale, fg, hMon, refBg);

            if (glyph is { } g)
            {
                // Snap drawing origin to the exact integer physical pixel grid (matches anyTerminal AppFontEngine).
                double snapDx = 0, snapDy = 0;
                if (source?.RootVisual is Visual root)
                {
                    try
                    {
                        var origin = TransformToAncestor(root).Transform(new Point(0, 0));
                        snapDx = (Math.Round(origin.X * scale) - origin.X * scale) / scale;
                        snapDy = (Math.Round(origin.Y * scale) - origin.Y * scale) / scale;
                    }
                    catch { }
                }

                double x = snapDx - g.PadLeftPx / scale;
                double y = snapDy - g.PadTopPx / scale;
                double w = g.PixelWidth / scale;
                double h = g.PixelHeight / scale;
                dc.DrawImage(g.Bitmap, new Rect(x, y, w, h));
                return;
            }
        }

        dc.DrawText(CreateFallbackFormattedText(text, RenderSize.Width, scale), new Point(0, 0));
    }

    /// <summary>
    /// Walks up the visual tree to composite the effective surface color under this label so Direct2D ClearType
    /// subpixels blend against the real surface (card, accent button, active nav pill, or frosted-glass hint).
    /// </summary>
    private Color ResolveReferenceBackground(Color fg)
    {
        int luma = (fg.R * 299 + fg.G * 587 + fg.B * 114) / 1000;
        Color baseBg = GetSurfaceHint(this) is { } hint
            ? Color.FromRgb(hint.R, hint.G, hint.B)
            : (luma < 140 ? Color.FromRgb(0xF6, 0xF8, 0xFB) : Color.FromRgb(0x1E, 0x23, 0x2D));

        // Collect up to 6 translucent/opaque SolidColorBrush layers (packed ARGB uint) from child to nearest opaque ancestor.
        Span<uint> layers = stackalloc uint[6];
        int count = 0;
        DependencyObject? cur = VisualTreeHelper.GetParent(this);
        while (cur != null && count < layers.Length)
        {
            Brush? bg = cur switch
            {
                Border b => b.Background,
                Panel p => p.Background,
                Control c => c.Background,
                _ => null,
            };
            if (bg is SolidColorBrush scb)
            {
                var c = scb.Color;
                double op = Math.Clamp(scb.Opacity, 0, 1);
                if (cur is UIElement uie) op *= Math.Clamp(uie.Opacity, 0, 1);
                byte a = (byte)Math.Round(c.A * op);
                if (a > 0)
                {
                    if (a >= 250)
                    {
                        baseBg = Color.FromRgb(c.R, c.G, c.B);
                        break;
                    }
                    layers[count++] = ((uint)a << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
                }
            }
            cur = VisualTreeHelper.GetParent(cur);
        }

        // Composite translucent overlays bottom-up onto baseBg.
        int r = baseBg.R, g = baseBg.G, bCh = baseBg.B;
        for (int i = count - 1; i >= 0; i--)
        {
            uint ov = layers[i];
            int a = (int)(ov >> 24), inv = 255 - a;
            int ovR = (int)((ov >> 16) & 0xFF), ovG = (int)((ov >> 8) & 0xFF), ovB = (int)(ov & 0xFF);
            r = (ovR * a + r * inv + 127) / 255;
            g = (ovG * a + g * inv + 127) / 255;
            bCh = (ovB * a + bCh * inv + 127) / 255;
        }
        return Color.FromRgb((byte)r, (byte)g, (byte)bCh);
    }

    private static Color ResolveColor(Brush? brush)
    {
        if (brush is SolidColorBrush scb)
        {
            var c = scb.Color;
            double op = Math.Clamp(scb.Opacity, 0, 1);
            if (op < 1.0) c = Color.FromArgb((byte)Math.Round(c.A * op), c.R, c.G, c.B);
            return c;
        }
        return Colors.Black;
    }

    private FormattedText CreateFallbackFormattedText(string text, double maxWidth, double scale)
    {
        var ft = new FormattedText(
            text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily, FontStyle, FontWeight, FontStretches.Normal),
            FontSize, Foreground ?? Brushes.Black, scale)
        {
            TextAlignment = TextAlignment,
            Trimming = TextTrimming,
        };
        if (double.IsFinite(maxWidth) && maxWidth > 0 && (TextWrapping != TextWrapping.NoWrap || TextTrimming != TextTrimming.None))
            ft.MaxTextWidth = maxWidth;
        return ft;
    }
}
