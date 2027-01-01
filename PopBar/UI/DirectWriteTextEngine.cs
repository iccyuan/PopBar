using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PopBar.UI;

/// <summary>
/// Native Windows DirectWrite + Direct2D text rasterizer modeled directly on anyTerminal's TerminalFontEngine:
/// extracts exact mathematical Bezier glyph outlines via IDWriteTextLayout + IDWriteFontFace::GetGlyphRunOutline
/// (eliminating Vista-era TrueType grid-fitting distortion and ClearType color fringes), rasterizes at 4x4
/// supersampling via Direct2D per-primitive AA, reconstructs to 1x physical pixels with a 16-tap separable
/// Mitchell-Netravali (B=1/3, C=1/3) cubic filter (or exact 4x4 box integral for bold >= 550), and maps coverage
/// through anyTerminal's monitor-calibrated analytical linear-light gamma &amp; enhanced-contrast transfer LUT.
/// </summary>
internal static unsafe class DirectWriteTextEngine
{
    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid IID_IDWriteFactory = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
    private static readonly Guid IID_IDWriteFactory1 = new("30572f99-dac6-41db-a16e-0486307e606a");
    private static readonly Guid IID_IDWriteRenderingParams1 = new("94413cf4-a6fc-4248-8b50-6674348fcad3");
    private static readonly Guid IID_IDWritePixelSnapping = new("eaf3a2da-ecf4-4d24-b644-b34f6842024b");
    private static readonly Guid IID_IDWriteTextRenderer = new("ef8a8135-5cc6-45fe-8825-c5a0724eb819");
    private static readonly Guid IID_ID2D1Factory = new("06152247-6f50-465a-9245-118bfd3b6007");
    private static readonly Guid CLSID_WICImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid IID_IWICImagingFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    private static readonly Guid GUID_WICPixelFormat32bppPBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc910");

    private const uint SPI_GETFONTSMOOTHINGCONTRAST = 0x200C;
    private const int Supersample = 4;

    [DllImport("dwrite.dll")]
    private static extern int DWriteCreateFactory(int factoryType, in Guid iid, out IntPtr factory);

    [DllImport("d2d1.dll")]
    private static extern int D2D1CreateFactory(int factoryType, in Guid riid, IntPtr pFactoryOptions, out IntPtr ppIFactory);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, in Guid riid, out IntPtr ppv);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out uint pvParam, uint fWinIni);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_PIXEL_FORMAT { public uint Format, AlphaMode; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_RENDER_TARGET_PROPERTIES { public uint Type; public D2D1_PIXEL_FORMAT PixelFormat; public float DpiX, DpiY; public uint Usage, MinLevel; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_COLOR_F { public float R, G, B, A; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_POINT_2F { public float X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_RECT_F { public float Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_MATRIX_3X2_F { public float M11, M12, M21, M22, Dx, Dy; }
    [StructLayout(LayoutKind.Sequential)] private struct DWRITE_TRIMMING { public uint Granularity, Delimiter, DelimiterCount; }
    [StructLayout(LayoutKind.Sequential)] private struct DWRITE_TEXT_METRICS { public float Left, Top, Width, WidthIncludingTrailingWhitespace, Height, LayoutWidth, LayoutHeight; public uint MaxBidiReorderingDepth, LineCount; }
    [StructLayout(LayoutKind.Sequential)] private struct DWRITE_OVERHANG_METRICS { public float Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct WICRect { public int X, Y, Width, Height; }
    [StructLayout(LayoutKind.Sequential)]
    private struct DWRITE_GLYPH_RUN
    {
        public IntPtr FontFace;
        public float FontEmSize;
        public uint GlyphCount;
        public ushort* GlyphIndices;
        public float* GlyphAdvances;
        public IntPtr GlyphOffsets;
        public int IsSideways;
        public uint BidiLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutlineDrawContext
    {
        public IntPtr D2d;
        public IntPtr Rt;
        public IntPtr Brush;
        public float PadL;
        public float PadT;
        public float Scale;
        public int DrawnRuns;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComRendererObject
    {
        public IntPtr* Vtbl;
    }

    private sealed class MonitorParams
    {
        public float Gamma = 2.2f;
        public float GdiGamma = 1.4f;
        public float CtContrast = 0.5f;
        public IntPtr GrayscaleParams;
    }

    internal readonly record struct GlyphBitmap(BitmapSource Bitmap, int PadLeftPx, int PadTopPx, int PixelWidth, int PixelHeight);

    private readonly record struct MeasureKey(
        string Text, string Family, int SizeKey, int Weight, int Style,
        int MaxWidthPx, int MaxHeightPx, byte Wrap, byte Trim, byte Align, int ScaleKey);

    private readonly record struct RenderKey(
        string Text, string Family, int SizeKey, int Weight, int Style,
        int MaxWidthPx, int MaxHeightPx, byte Wrap, byte Trim, byte Align,
        int ScaleKey, uint FgArgb, uint BgRgb, nint Monitor);

    private const int MaxMeasureCache = 1024;
    private const int MaxRenderCache = 512;
    private const int MaxSurfaceWidth = 4096;
    private const int MaxSurfaceHeight = 2048;

    private static readonly object _sync = new();
    private static readonly string _locale = CultureInfo.CurrentUICulture.Name is { Length: > 0 } loc ? loc : "zh-CN";
    private static readonly float[] _mitchell16 = BuildMitchellNetravali16();

    private static bool _initialized;
    private static bool _available;
    private static IntPtr _dw;
    private static IntPtr _dw1;
    private static IntPtr _sysFonts;
    private static IntPtr _d2d;
    private static IntPtr _wic;
    private static IntPtr* _rendererVtbl;
    private static ComRendererObject* _rendererObj;

    // Grow-on-demand scratch render target + pixel buffers (zero per-call large allocations).
    private static IntPtr _scratchBmp;
    private static IntPtr _scratchRt;
    private static IntPtr _scratchBrush;
    private static int _scratchW;
    private static int _scratchH;
    private static byte[] _ssScratch = Array.Empty<byte>();
    private static float[] _hPassScratch = Array.Empty<float>();

    private static readonly Dictionary<IntPtr, MonitorParams> _monitorParams = new();
    private static readonly ConcurrentDictionary<string, string> _familyCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<MeasureKey, Size> _measureCache = new();
    private static readonly ConcurrentDictionary<RenderKey, GlyphBitmap> _renderCache = new();

    private static float[] BuildMitchellNetravali16()
    {
        const double B = 1.0 / 3.0;
        const double C = 1.0 / 3.0;
        static double Eval(double x)
        {
            x = Math.Abs(x);
            if (x < 1.0)
                return ((12.0 - 9.0 * B - 6.0 * C) * x * x * x + (-18.0 + 12.0 * B + 6.0 * C) * x * x + (6.0 - 2.0 * B)) / 6.0;
            if (x < 2.0)
                return ((-B - 6.0 * C) * x * x * x + (6.0 * B + 30.0 * C) * x * x + (-12.0 * B - 48.0 * C) * x + (8.0 * B + 24.0 * C)) / 6.0;
            return 0.0;
        }

        var w = new float[16];
        double sum = 0.0;
        for (int i = 0; i < 16; i++)
        {
            double distPx = ((i - 6) - 1.5) / Supersample;
            double v = Eval(distPx);
            w[i] = (float)v;
            sum += v;
        }
        for (int i = 0; i < 16; i++) w[i] = (float)(w[i] / sum);
        return w;
    }

    private static void* Vtbl(IntPtr obj, int slot) => (*(void***)obj)[slot];

    private static void Release(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtbl(ptr, 2))(ptr);
            ptr = IntPtr.Zero;
        }
    }

    // ---- Native COM IDWriteTextRenderer implementation (zero GC/marshaling overhead) ----

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Renderer_QueryInterface(IntPtr self, Guid* riid, IntPtr* ppv)
    {
        if (riid != null && (*riid == IID_IUnknown || *riid == IID_IDWritePixelSnapping || *riid == IID_IDWriteTextRenderer))
        {
            *ppv = self;
            return 0;
        }
        if (ppv != null) *ppv = IntPtr.Zero;
        return unchecked((int)0x80004002); // E_NOINTERFACE (reject IDWriteTextRenderer1 so DirectWrite uses our 10-slot vtable)
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static uint Renderer_AddRef(IntPtr self) => 1;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static uint Renderer_Release(IntPtr self) => 1;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Renderer_IsPixelSnappingDisabled(IntPtr self, IntPtr ctx, int* isDisabled)
    {
        *isDisabled = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Renderer_GetCurrentTransform(IntPtr self, IntPtr ctx, D2D1_MATRIX_3X2_F* m)
    {
        m->M11 = 1f; m->M12 = 0f; m->M21 = 0f; m->M22 = 1f; m->Dx = 0f; m->Dy = 0f;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Renderer_GetPixelsPerDip(IntPtr self, IntPtr ctx, float* ppd)
    {
        *ppd = 1f;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Renderer_DrawGlyphRun(
        IntPtr self, IntPtr ctxPtr, float baselineOriginX, float baselineOriginY, int measuringMode,
        DWRITE_GLYPH_RUN* run, IntPtr glyphRunDescription, IntPtr clientDrawingEffect)
    {
        if (run == null || run->FontFace == IntPtr.Zero || run->GlyphCount == 0) return 0;
        var ctx = (OutlineDrawContext*)ctxPtr;

        IntPtr path = IntPtr.Zero, sink = IntPtr.Zero;
        // ID2D1Factory::CreatePathGeometry = slot 10, ID2D1PathGeometry::Open = slot 17.
        if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)Vtbl(ctx->D2d, 10))(ctx->D2d, out path) < 0 || path == IntPtr.Zero)
            return 0;
        if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)Vtbl(path, 17))(path, out sink) < 0 || sink == IntPtr.Zero)
        {
            Release(ref path);
            return 0;
        }

        // IDWriteFontFace::GetGlyphRunOutline = slot 14, ID2D1SimplifiedGeometrySink::Close = slot 9.
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, float, ushort*, float*, IntPtr, uint, int, int, IntPtr, int>)Vtbl(run->FontFace, 14))(
            run->FontFace, run->FontEmSize, run->GlyphIndices, run->GlyphAdvances, run->GlyphOffsets,
            run->GlyphCount, run->IsSideways, (run->BidiLevel & 1) != 0 ? 1 : 0, sink);
        _ = ((delegate* unmanaged[Stdcall]<IntPtr, int>)Vtbl(sink, 9))(sink);

        if (hr >= 0)
        {
            float s = ctx->Scale;
            var mat = new D2D1_MATRIX_3X2_F
            {
                M11 = s, M12 = 0f,
                M21 = 0f, M22 = s,
                Dx = (baselineOriginX + ctx->PadL) * s,
                Dy = (MathF.Round(baselineOriginY) + ctx->PadT) * s,
            };
            // ID2D1RenderTarget::SetTransform = slot 30, FillGeometry = slot 23.
            ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_MATRIX_3X2_F, void>)Vtbl(ctx->Rt, 30))(ctx->Rt, mat);
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, void>)Vtbl(ctx->Rt, 23))(ctx->Rt, path, ctx->Brush, IntPtr.Zero);
            ctx->DrawnRuns++;
        }

        Release(ref sink);
        Release(ref path);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Renderer_NoopLine(IntPtr self, IntPtr ctx, float x, float y, IntPtr obj, IntPtr eff) => 0;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Renderer_NoopInline(IntPtr self, IntPtr ctx, float x, float y, IntPtr obj, int s, int r, IntPtr eff) => 0;

    internal static bool IsAvailable
    {
        get
        {
            if (!_initialized) EnsureInitialized();
            return _available;
        }
    }

    internal static IntPtr MonitorForWindow(IntPtr hwnd) =>
        hwnd != IntPtr.Zero
            ? MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */)
            : MonitorFromPoint(new POINT(), 1 /* MONITOR_DEFAULTTOPRIMARY */);

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (_sync)
        {
            if (_initialized) return;
            try
            {
                _ = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
                if (DWriteCreateFactory(0 /* SHARED */, IID_IDWriteFactory, out _dw) < 0 || _dw == IntPtr.Zero)
                    return;

                _ = ((delegate* unmanaged[Stdcall]<IntPtr, in Guid, out IntPtr, int>)Vtbl(_dw, 0))(_dw, IID_IDWriteFactory1, out _dw1);
                _ = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int, int>)Vtbl(_dw, 3))(_dw, out _sysFonts, 0);

                if (D2D1CreateFactory(0 /* SINGLE_THREADED */, IID_ID2D1Factory, IntPtr.Zero, out _d2d) < 0 || _d2d == IntPtr.Zero)
                    return;

                if (CoCreateInstance(CLSID_WICImagingFactory, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, IID_IWICImagingFactory, out _wic) < 0 || _wic == IntPtr.Zero)
                    return;

                _rendererVtbl = (IntPtr*)NativeMemory.Alloc(10, (nuint)sizeof(IntPtr));
                _rendererVtbl[0] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&Renderer_QueryInterface;
                _rendererVtbl[1] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&Renderer_AddRef;
                _rendererVtbl[2] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&Renderer_Release;
                _rendererVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int*, int>)&Renderer_IsPixelSnappingDisabled;
                _rendererVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, D2D1_MATRIX_3X2_F*, int>)&Renderer_GetCurrentTransform;
                _rendererVtbl[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, float*, int>)&Renderer_GetPixelsPerDip;
                _rendererVtbl[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, float, float, int, DWRITE_GLYPH_RUN*, IntPtr, IntPtr, int>)&Renderer_DrawGlyphRun;
                _rendererVtbl[7] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, float, float, IntPtr, IntPtr, int>)&Renderer_NoopLine;
                _rendererVtbl[8] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, float, float, IntPtr, IntPtr, int>)&Renderer_NoopLine;
                _rendererVtbl[9] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, float, float, IntPtr, int, int, IntPtr, int>)&Renderer_NoopInline;

                _rendererObj = (ComRendererObject*)NativeMemory.Alloc((nuint)sizeof(ComRendererObject));
                _rendererObj->Vtbl = _rendererVtbl;

                _available = true;
            }
            catch
            {
                _available = false;
            }
            finally
            {
                _initialized = true;
            }
        }
    }

    internal static string ResolveFamily(string? familySource)
    {
        string key = string.IsNullOrWhiteSpace(familySource) ? "Segoe UI Variable Text" : familySource;
        if (_familyCache.TryGetValue(key, out var cached)) return cached;

        EnsureInitialized();
        string resolved = "Segoe UI";
        lock (_sync)
        {
            foreach (var raw in key.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string candidate = raw.Trim('"', '\'');
                int hash = candidate.IndexOf('#');
                if (hash >= 0 && hash + 1 < candidate.Length) candidate = candidate[(hash + 1)..];
                if (candidate.Length == 0 || candidate.Equals("sans-serif", StringComparison.OrdinalIgnoreCase)) continue;
                if (FamilyExists(candidate))
                {
                    resolved = candidate;
                    break;
                }
            }
        }
        _familyCache[key] = resolved;
        return resolved;
    }

    private static bool FamilyExists(string name)
    {
        if (_sysFonts == IntPtr.Zero) return true;
        fixed (char* pName = name)
        {
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, char*, out uint, out int, int>)Vtbl(_sysFonts, 5))(_sysFonts, pName, out _, out int exists);
            return hr >= 0 && exists != 0;
        }
    }

    private static MonitorParams GetMonitorParams(IntPtr hMonitor)
    {
        if (hMonitor == IntPtr.Zero)
            hMonitor = MonitorFromPoint(new POINT(), 1 /* MONITOR_DEFAULTTOPRIMARY */);

        if (_monitorParams.TryGetValue(hMonitor, out var cached)) return cached;

        float gamma = 2.2f;
        float gdiGamma = 1.4f;
        float ctContrast = 0.5f;
        float grayContrast = 1.0f;
        int pixelGeometry = 1;

        if (SystemParametersInfoW(SPI_GETFONTSMOOTHINGCONTRAST, 0, out uint gdiRaw, 0) && gdiRaw is >= 1000 and <= 2200)
            gdiGamma = gdiRaw * 0.001f;

        IntPtr mp = IntPtr.Zero;
        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)Vtbl(_dw, 11))(_dw, hMonitor, out mp) >= 0 && mp != IntPtr.Zero)
        {
            gamma = ((delegate* unmanaged[Stdcall]<IntPtr, float>)Vtbl(mp, 3))(mp);
            ctContrast = ((delegate* unmanaged[Stdcall]<IntPtr, float>)Vtbl(mp, 4))(mp);
            pixelGeometry = ((delegate* unmanaged[Stdcall]<IntPtr, int>)Vtbl(mp, 6))(mp);
            IntPtr mp1 = IntPtr.Zero;
            if (((delegate* unmanaged[Stdcall]<IntPtr, in Guid, out IntPtr, int>)Vtbl(mp, 0))(mp, IID_IDWriteRenderingParams1, out mp1) >= 0 && mp1 != IntPtr.Zero)
            {
                grayContrast = ((delegate* unmanaged[Stdcall]<IntPtr, float>)Vtbl(mp1, 8))(mp1);
                Release(ref mp1);
            }
            Release(ref mp);
        }

        if (gamma < 1.0f || gamma > 3.0f || float.IsNaN(gamma)) gamma = 2.2f;
        if (ctContrast < 0f || ctContrast > 4f || float.IsNaN(ctContrast)) ctContrast = 0.5f;
        if (grayContrast < 0.5f || grayContrast > 4f || float.IsNaN(grayContrast)) grayContrast = 1.0f;

        IntPtr grParams = IntPtr.Zero;
        const int DWRITE_RENDERING_MODE_CLEARTYPE_NATURAL_SYMMETRIC = 5;
        if (_dw1 != IntPtr.Zero)
        {
            _ = ((delegate* unmanaged[Stdcall]<IntPtr, float, float, float, float, int, int, out IntPtr, int>)Vtbl(_dw1, 25))(
                _dw1, Math.Min(gamma, 1.8f), ctContrast, grayContrast, 0f, pixelGeometry, DWRITE_RENDERING_MODE_CLEARTYPE_NATURAL_SYMMETRIC, out grParams);
        }

        if (_monitorParams.Count > 16)
        {
            foreach (var entry in _monitorParams.Values)
            {
                var p = entry.GrayscaleParams;
                Release(ref p);
            }
            _monitorParams.Clear();
        }

        var result = new MonitorParams
        {
            Gamma = gamma,
            GdiGamma = gdiGamma,
            CtContrast = ctContrast,
            GrayscaleParams = grParams,
        };
        _monitorParams[hMonitor] = result;
        return result;
    }

    private static bool EnsureScratchSurface(int minW, int minH)
    {
        if (_scratchRt != IntPtr.Zero && minW <= _scratchW && minH <= _scratchH) return true;

        int targetW = Math.Min(MaxSurfaceWidth, Math.Max(256, ((minW + 63) / 64) * 64));
        int targetH = Math.Min(MaxSurfaceHeight, Math.Max(256, ((minH + 63) / 64) * 64));
        if (_scratchRt != IntPtr.Zero && targetW <= _scratchW && targetH <= _scratchH) return true;

        Release(ref _scratchBrush);
        Release(ref _scratchRt);
        Release(ref _scratchBmp);
        _scratchW = _scratchH = 0;

        IntPtr wicBmp = IntPtr.Zero, rt = IntPtr.Zero, brush = IntPtr.Zero;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, in Guid, uint, out IntPtr, int>)Vtbl(_wic, 17))(
            _wic, (uint)targetW, (uint)targetH, GUID_WICPixelFormat32bppPBGRA, 2 /* WICBitmapCacheOnLoad */, out wicBmp);
        if (hr < 0 || wicBmp == IntPtr.Zero) return false;

        var props = new D2D1_RENDER_TARGET_PROPERTIES
        {
            Type = 1, // D2D1_RENDER_TARGET_TYPE_SOFTWARE
            PixelFormat = new D2D1_PIXEL_FORMAT { Format = 87 /* B8G8R8A8_UNORM */, AlphaMode = 1 /* PREMULTIPLIED */ },
            DpiX = 96f,
            DpiY = 96f,
        };
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, in D2D1_RENDER_TARGET_PROPERTIES, out IntPtr, int>)Vtbl(_d2d, 13))(
            _d2d, wicBmp, props, out rt);
        if (hr < 0 || rt == IntPtr.Zero)
        {
            Release(ref wicBmp);
            return false;
        }

        // D2D1_ANTIALIAS_MODE_PER_PRIMITIVE = 0
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, void>)Vtbl(rt, 32))(rt, 0u);

        var white = new D2D1_COLOR_F { R = 1, G = 1, B = 1, A = 1 };
        hr = ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_COLOR_F, IntPtr, out IntPtr, int>)Vtbl(rt, 8))(rt, white, IntPtr.Zero, out brush);
        if (hr < 0 || brush == IntPtr.Zero)
        {
            Release(ref rt);
            Release(ref wicBmp);
            return false;
        }

        _scratchBmp = wicBmp;
        _scratchRt = rt;
        _scratchBrush = brush;
        _scratchW = targetW;
        _scratchH = targetH;
        return true;
    }

    private static int MapWeight(FontWeight weight) => Math.Clamp(weight.ToOpenTypeWeight(), 100, 950);

    private static int MapStyle(FontStyle style) =>
        style == FontStyles.Italic ? 2 : style == FontStyles.Oblique ? 1 : 0;

    private static int MapWordWrap(TextWrapping wrap) => wrap switch
    {
        TextWrapping.NoWrap => 1,
        TextWrapping.WrapWithOverflow => 2,
        _ => 0,
    };

    private static int MapTextAlign(TextAlignment align) => align switch
    {
        TextAlignment.Right => 1,
        TextAlignment.Center => 2,
        TextAlignment.Justify => 3,
        _ => 0,
    };

    private static IntPtr CreateLayout(
        string text, string family, float emPhys, int weight, int style,
        float layoutW, float layoutH, TextWrapping wrapping, TextTrimming trimming, TextAlignment alignment)
    {
        IntPtr fmt = IntPtr.Zero, layout = IntPtr.Zero, sign = IntPtr.Zero;
        fixed (char* pFam = family)
        fixed (char* pLoc = _locale)
        {
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr, int, int, int, float, char*, out IntPtr, int>)Vtbl(_dw, 15))(
                _dw, pFam, IntPtr.Zero, weight, style, 5 /* NORMAL stretch */, emPhys, pLoc, out fmt);
            if (hr < 0 || fmt == IntPtr.Zero) return IntPtr.Zero;
        }

        _ = ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Vtbl(fmt, 3))(fmt, MapTextAlign(alignment));
        _ = ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Vtbl(fmt, 5))(fmt, MapWordWrap(wrapping));

        if (trimming != TextTrimming.None)
        {
            _ = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)Vtbl(_dw, 20))(_dw, fmt, out sign);
            var trimOpt = new DWRITE_TRIMMING
            {
                Granularity = trimming == TextTrimming.WordEllipsis ? 2u : 1u,
                Delimiter = 0,
                DelimiterCount = 0,
            };
            _ = ((delegate* unmanaged[Stdcall]<IntPtr, in DWRITE_TRIMMING, IntPtr, int>)Vtbl(fmt, 9))(fmt, trimOpt, sign);
        }

        fixed (char* pTxt = text)
        {
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, char*, uint, IntPtr, float, float, out IntPtr, int>)Vtbl(_dw, 18))(
                _dw, pTxt, (uint)text.Length, fmt, layoutW, layoutH, out layout);
            if (hr < 0) Release(ref layout);
        }

        Release(ref sign);
        Release(ref fmt);
        return layout;
    }

    internal static Size Measure(
        string? text, FontFamily? fontFamily, double fontSizeDip, FontWeight fontWeight, FontStyle fontStyle,
        double maxWidthDip, double maxHeightDip, TextWrapping wrapping, TextTrimming trimming,
        TextAlignment alignment, double dpiScale)
    {
        if (string.IsNullOrEmpty(text)) return Size.Empty;
        if (!IsAvailable) return Size.Empty;

        double scale = dpiScale > 0 ? dpiScale : 1.0;
        string family = ResolveFamily(fontFamily?.Source);
        int weight = MapWeight(fontWeight);
        int style = MapStyle(fontStyle);
        bool constrainW = double.IsFinite(maxWidthDip) && maxWidthDip > 0 && (wrapping != TextWrapping.NoWrap || trimming != TextTrimming.None);
        bool constrainH = double.IsFinite(maxHeightDip) && maxHeightDip > 0 && trimming != TextTrimming.None;
        int maxWPx = constrainW ? Math.Clamp((int)Math.Ceiling(maxWidthDip * scale), 1, 16384) : 16384;
        int maxHPx = constrainH ? Math.Clamp((int)Math.Ceiling(maxHeightDip * scale), 1, 8192) : 8192;

        var key = new MeasureKey(
            text, family, (int)Math.Round(fontSizeDip * 100), weight, style,
            maxWPx, maxHPx, (byte)wrapping, (byte)trimming, (byte)alignment, (int)Math.Round(scale * 1000));

        if (_measureCache.TryGetValue(key, out var hit)) return hit;

        Size result;
        lock (_sync)
        {
            float emPhys = (float)Math.Max(1.0, fontSizeDip * scale);
            IntPtr layout = CreateLayout(text, family, emPhys, weight, style, maxWPx, maxHPx, wrapping, trimming, alignment);
            if (layout == IntPtr.Zero) return Size.Empty;

            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, out DWRITE_TEXT_METRICS, int>)Vtbl(layout, 60))(layout, out var m);
            Release(ref layout);
            if (hr < 0) return Size.Empty;

            double wPx = Math.Ceiling(m.WidthIncludingTrailingWhitespace);
            if (constrainW && wPx > maxWPx) wPx = maxWPx;
            double hPx = Math.Ceiling(m.Height);
            if (constrainH && hPx > maxHPx) hPx = maxHPx;
            result = new Size(Math.Max(1.0, wPx) / scale, Math.Max(1.0, hPx) / scale);
        }

        if (_measureCache.Count >= MaxMeasureCache) _measureCache.Clear();
        _measureCache[key] = result;
        return result;
    }

    internal static GlyphBitmap? Render(
        string? text, FontFamily? fontFamily, double fontSizeDip, FontWeight fontWeight, FontStyle fontStyle,
        double renderWidthDip, double renderHeightDip, TextWrapping wrapping, TextTrimming trimming,
        TextAlignment alignment, double dpiScale, Color foreground, IntPtr hMonitor,
        Color? referenceBackground = null)
    {
        if (string.IsNullOrEmpty(text) || foreground.A == 0) return null;
        if (!IsAvailable) return null;

        double scale = dpiScale > 0 ? dpiScale : 1.0;
        string family = ResolveFamily(fontFamily?.Source);
        int weight = MapWeight(fontWeight);
        int style = MapStyle(fontStyle);

        bool hasFiniteW = double.IsFinite(renderWidthDip) && renderWidthDip > 0;
        bool hasFiniteH = double.IsFinite(renderHeightDip) && renderHeightDip > 0;
        bool useWidthConstraint = hasFiniteW && (wrapping != TextWrapping.NoWrap || trimming != TextTrimming.None || alignment != TextAlignment.Left);
        bool useHeightConstraint = hasFiniteH && trimming != TextTrimming.None;

        int maxWPx = useWidthConstraint ? Math.Clamp((int)Math.Ceiling(renderWidthDip * scale), 1, MaxSurfaceWidth - 32) : 16384;
        int maxHPx = useHeightConstraint ? Math.Clamp((int)Math.Ceiling(renderHeightDip * scale), 1, MaxSurfaceHeight - 16) : 8192;

        Color refBg;
        if (referenceBackground is { } explicitBg)
        {
            refBg = Color.FromRgb(explicitBg.R, explicitBg.G, explicitBg.B);
        }
        else
        {
            int luma = (foreground.R * 299 + foreground.G * 587 + foreground.B * 114) / 1000;
            refBg = luma < 140 ? Color.FromRgb(0xF6, 0xF8, 0xFB) : Color.FromRgb(0x1E, 0x23, 0x2D);
        }

        uint fgArgb = ((uint)foreground.A << 24) | ((uint)foreground.R << 16) | ((uint)foreground.G << 8) | foreground.B;
        uint bgRgb = ((uint)refBg.R << 16) | ((uint)refBg.G << 8) | refBg.B;

        var key = new RenderKey(
            text, family, (int)Math.Round(fontSizeDip * 100), weight, style,
            maxWPx, maxHPx, (byte)wrapping, (byte)trimming, (byte)alignment,
            (int)Math.Round(scale * 1000), fgArgb, bgRgb, hMonitor);

        if (_renderCache.TryGetValue(key, out var hit)) return hit;

        GlyphBitmap? rendered;
        lock (_sync)
        {
            rendered = RenderCore(text, family, fontSizeDip, weight, style, maxWPx, maxHPx, useWidthConstraint,
                wrapping, trimming, alignment, scale, foreground, refBg, hMonitor);
        }

        if (rendered is { } valid)
        {
            if (_renderCache.Count >= MaxRenderCache) _renderCache.Clear();
            _renderCache[key] = valid;
        }
        return rendered;
    }

    private static GlyphBitmap? RenderCore(
        string text, string family, double fontSizeDip, int weight, int style,
        int maxWPx, int maxHPx, bool useWidthConstraint, TextWrapping wrapping, TextTrimming trimming,
        TextAlignment alignment, double scale, Color fg, Color refBg, IntPtr hMonitor)
    {
        float emPhys = (float)Math.Max(1.0, fontSizeDip * scale);
        IntPtr layout = CreateLayout(text, family, emPhys, weight, style, maxWPx, maxHPx, wrapping, trimming, alignment);
        if (layout == IntPtr.Zero) return null;

        try
        {
            if (((delegate* unmanaged[Stdcall]<IntPtr, out DWRITE_TEXT_METRICS, int>)Vtbl(layout, 60))(layout, out var m) < 0)
                return null;
            _ = ((delegate* unmanaged[Stdcall]<IntPtr, out DWRITE_OVERHANG_METRICS, int>)Vtbl(layout, 61))(layout, out var ov);

            int padL = Math.Clamp((int)Math.Ceiling(Math.Max(0f, ov.Left)) + 2, 2, 16);
            int padT = Math.Clamp((int)Math.Ceiling(Math.Max(0f, ov.Top)) + 1, 1, 16);
            const int padR = 2;
            const int padB = 2;

            float rightInk = Math.Max(m.Left + m.WidthIncludingTrailingWhitespace, maxWPx + ov.Right);
            float bottomInk = Math.Max(m.Height, maxHPx + ov.Bottom);

            int contentW = alignment != TextAlignment.Left && useWidthConstraint
                ? maxWPx
                : Math.Max(1, (int)Math.Ceiling(useWidthConstraint ? Math.Min(maxWPx + 2, rightInk) : rightInk));
            int contentH = Math.Max(1, (int)Math.Ceiling(trimming != TextTrimming.None ? Math.Min(maxHPx + 2, bottomInk) : bottomInk));

            int pw = Math.Clamp(padL + contentW + padR, 1, MaxSurfaceWidth);
            int ph = Math.Clamp(padT + contentH + padB, 1, MaxSurfaceHeight);

            bool colorFont = ContainsPotentialColorEmoji(text);
            var mon = GetMonitorParams(hMonitor);

            // Primary path (anyTerminal TerminalFontEngine): 4x4 supersampled vector outline + Mitchell-Netravali
            // reconstruction + analytical linear-light gamma/contrast LUT.
            if (!colorFont && pw * Supersample <= MaxSurfaceWidth && ph * Supersample <= MaxSurfaceHeight)
            {
                var smooth = Render4xOutline(layout, pw, ph, padL, padT, weight, scale, fg, refBg, mon);
                if (smooth is not null) return smooth;
            }

            // Fallback path for color emoji or oversized paragraphs (> 1024x512 px).
            return RenderDirect2DFallback(layout, pw, ph, padL, padT, scale, fg, refBg, colorFont, mon);
        }
        finally
        {
            Release(ref layout);
        }
    }

    private static GlyphBitmap? Render4xOutline(
        IntPtr layout, int pw, int ph, int padL, int padT, int weight, double scale,
        Color fg, Color refBg, MonitorParams mon)
    {
        int rw = pw * Supersample;
        int rh = ph * Supersample;
        if (!EnsureScratchSurface(rw, rh)) return null;

        var identity = new D2D1_MATRIX_3X2_F { M11 = 1f, M22 = 1f };
        var clipRect = new D2D1_RECT_F { Left = 0f, Top = 0f, Right = rw, Bottom = rh };
        var clearCol = new D2D1_COLOR_F { R = 0f, G = 0f, B = 0f, A = 0f };
        var whiteCol = new D2D1_COLOR_F { R = 1f, G = 1f, B = 1f, A = 1f };

        ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_COLOR_F, void>)Vtbl(_scratchBrush, 8))(_scratchBrush, whiteCol);
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)Vtbl(_scratchRt, 48))(_scratchRt);
        ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_MATRIX_3X2_F, void>)Vtbl(_scratchRt, 30))(_scratchRt, identity);
        // Clip to the active rw x rh region so Clear & FillGeometry never touch the rest of the scratch buffer.
        ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_RECT_F, uint, void>)Vtbl(_scratchRt, 45))(_scratchRt, clipRect, 1u /* ALIASED */);
        ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_COLOR_F, void>)Vtbl(_scratchRt, 47))(_scratchRt, clearCol);

        var ctx = new OutlineDrawContext
        {
            D2d = _d2d,
            Rt = _scratchRt,
            Brush = _scratchBrush,
            PadL = padL,
            PadT = padT,
            Scale = Supersample,
            DrawnRuns = 0,
        };
        int drawHr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, float, float, int>)Vtbl(layout, 58))(
            layout, (IntPtr)(&ctx), (IntPtr)_rendererObj, 0f, 0f);

        ((delegate* unmanaged[Stdcall]<IntPtr, void>)Vtbl(_scratchRt, 46))(_scratchRt); // PopAxisAlignedClip
        ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_MATRIX_3X2_F, void>)Vtbl(_scratchRt, 30))(_scratchRt, identity);
        int endHr = ((delegate* unmanaged[Stdcall]<IntPtr, out ulong, out ulong, int>)Vtbl(_scratchRt, 49))(_scratchRt, out _, out _);
        if (drawHr < 0 || endHr < 0) return null;

        int ssStride = rw * 4;
        int ssBytes = rh * ssStride;
        if (_ssScratch.Length < ssBytes) _ssScratch = new byte[ssBytes];

        var wr = new WICRect { X = 0, Y = 0, Width = rw, Height = rh };
        fixed (byte* pSs = _ssScratch)
        {
            if (((delegate* unmanaged[Stdcall]<IntPtr, in WICRect, uint, uint, byte*, int>)Vtbl(_scratchBmp, 7))(
                _scratchBmp, wr, (uint)ssStride, (uint)ssBytes, pSs) < 0)
                return null;
        }

        // Build anyTerminal's analytical linear-light gamma & contrast transfer LUT.
        Span<byte> lut = stackalloc byte[256];
        BuildAnalyticalAlphaLut(fg, refBg, weight, mon, lut);

        var outPx = new byte[pw * ph * 4];
        bool useExactBox = weight >= 550;

        fixed (byte* pSs = _ssScratch)
        fixed (byte* pOut = outPx)
        {
            if (useExactBox)
            {
                // Bold (>=550): exact 4x4 box integral prevents outer halos on heavy strokes.
                for (int y = 0; y < ph; y++)
                {
                    byte* r0 = pSs + (y * 4 + 0) * ssStride;
                    byte* r1 = pSs + (y * 4 + 1) * ssStride;
                    byte* r2 = pSs + (y * 4 + 2) * ssStride;
                    byte* r3 = pSs + (y * 4 + 3) * ssStride;
                    byte* dst = pOut + y * pw * 4;
                    for (int x = 0; x < pw; x++)
                    {
                        int sx = x * 16;
                        int sum =
                            r0[sx + 3] + r0[sx + 7] + r0[sx + 11] + r0[sx + 15] +
                            r1[sx + 3] + r1[sx + 7] + r1[sx + 11] + r1[sx + 15] +
                            r2[sx + 3] + r2[sx + 7] + r2[sx + 11] + r2[sx + 15] +
                            r3[sx + 3] + r3[sx + 7] + r3[sx + 11] + r3[sx + 15];
                        byte ba = lut[(sum + 8) >> 4];
                        if (ba != 0)
                        {
                            int o = x * 4;
                            dst[o]     = (byte)((fg.B * ba + 127) / 255);
                            dst[o + 1] = (byte)((fg.G * ba + 127) / 255);
                            dst[o + 2] = (byte)((fg.R * ba + 127) / 255);
                            dst[o + 3] = ba;
                        }
                    }
                }
            }
            else
            {
                // Regular (<550): 16-tap separable Mitchell-Netravali (B=1/3, C=1/3) cubic reconstruction.
                int hPassLen = rh * pw;
                if (_hPassScratch.Length < hPassLen) _hPassScratch = new float[hPassLen];

                fixed (float* pH = _hPassScratch)
                fixed (float* pW = _mitchell16)
                {
                    for (int y = 0; y < rh; y++)
                    {
                        byte* srcRow = pSs + y * ssStride;
                        float* hRow = pH + y * pw;
                        for (int x = 0; x < pw; x++)
                        {
                            int baseX = x * Supersample - 6;
                            float acc = 0f;
                            for (int k = 0; k < 16; k++)
                            {
                                int sx = baseX + k;
                                if ((uint)sx < (uint)rw)
                                    acc += srcRow[sx * 4 + 3] * pW[k];
                            }
                            hRow[x] = acc < 0f ? 0f : (acc > 255f ? 255f : acc);
                        }
                    }

                    for (int y = 0; y < ph; y++)
                    {
                        int baseY = y * Supersample - 6;
                        byte* dst = pOut + y * pw * 4;
                        for (int x = 0; x < pw; x++)
                        {
                            float acc = 0f;
                            for (int k = 0; k < 16; k++)
                            {
                                int sy = baseY + k;
                                if ((uint)sy < (uint)rh)
                                    acc += pH[sy * pw + x] * pW[k];
                            }
                            int cov = (int)MathF.Round(acc);
                            if (cov <= 0) continue;
                            byte ba = lut[cov >= 255 ? 255 : cov];
                            if (ba != 0)
                            {
                                int o = x * 4;
                                dst[o]     = (byte)((fg.B * ba + 127) / 255);
                                dst[o + 1] = (byte)((fg.G * ba + 127) / 255);
                                dst[o + 2] = (byte)((fg.R * ba + 127) / 255);
                                dst[o + 3] = ba;
                            }
                        }
                    }
                }
            }
        }

        double dpi = 96.0 * scale;
        var bmp = BitmapSource.Create(pw, ph, dpi, dpi, PixelFormats.Pbgra32, null, outPx, pw * 4);
        bmp.Freeze();
        return new GlyphBitmap(bmp, padL, padT, pw, ph);
    }

    private static void BuildAnalyticalAlphaLut(Color fg, Color bg, int weight, MonitorParams mon, Span<byte> lut)
    {
        // Exact anyTerminal TerminalFontEngine curve (TerminalFontEngine.cpp L1358-1385 + DirectWriteCommon.cpp L600-655).
        float safeMonGamma = Math.Clamp(mon.Gamma > 0.1f ? mon.Gamma : 2.2f, 1.0f, 2.6f);
        float baseGamma = Math.Clamp(0.5f * (safeMonGamma + mon.GdiGamma), 1.65f, 2.0f);
        int bgLumQuick = (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000;
        int fgLumQuick = (fg.R * 299 + fg.G * 587 + fg.B * 114) / 1000;
        bool isDarkOnLight = bgLumQuick > fgLumQuick + 32;

        float regGamma = isDarkOnLight ? Math.Clamp(baseGamma - 0.15f, 1.50f, 1.85f) : baseGamma;
        float regContrast = Math.Clamp(mon.CtContrast > 0.01f ? mon.CtContrast : 0.50f, 0.35f, 0.60f);

        float boldT = weight >= 550 ? Math.Clamp((weight - 400f) / 300f, 0f, 1f) : 0f;
        float boldTargetGamma = isDarkOnLight
            ? Math.Clamp(regGamma + 0.25f, 1.72f, 1.95f)
            : Math.Clamp(regGamma + 0.12f, 1.80f, 2.02f);

        double effGamma = regGamma + (boldTargetGamma - regGamma) * boldT;
        double invGamma = 1.0 / effGamma;
        double smoothContrast = regContrast * (1.0 - 0.50 * boldT);

        double ToLin(byte v) => Math.Pow(v / 255.0, effGamma);
        double FromLin(double l) => Math.Pow(Math.Clamp(l, 0.0, 1.0), invGamma);

        double lumFg = 0.2126 * ToLin(fg.R) + 0.7152 * ToLin(fg.G) + 0.0722 * ToLin(fg.B);
        double lumBg = 0.2126 * ToLin(bg.R) + 0.7152 * ToLin(bg.G) + 0.0722 * ToLin(bg.B);
        double dolFactor = lumBg > lumFg ? Math.Clamp((lumBg - lumFg) / Math.Max(0.25, lumBg), 0.0, 1.0) : 0.0;
        double k = Math.Clamp(smoothContrast * dolFactor, 0.0, 2.0);

        double encFg = FromLin(lumFg);
        double encBg = FromLin(lumBg);
        double dLum = encFg - encBg;
        double fgAlphaScale = fg.A / 255.0;

        lut[0] = 0;
        for (int i = 1; i < 256; i++)
        {
            double a = i / 255.0;
            double aGr = k > 0.0 ? (a * (k + 1.0) / (a * k + 1.0)) : a;
            double outLum = FromLin(lumFg * aGr + lumBg * (1.0 - aGr));
            double eff = Math.Abs(dLum) >= 1.0 / 255.0 ? Math.Clamp((outLum - encBg) / dLum, 0.0, 1.0) : aGr;
            lut[i] = (byte)Math.Clamp((int)Math.Round(eff * fgAlphaScale * 255.0), 0, 255);
        }
    }

    private static GlyphBitmap? RenderDirect2DFallback(
        IntPtr layout, int pw, int ph, int padL, int padT, double scale,
        Color fg, Color refBg, bool colorFont, MonitorParams mon)
    {
        if (!EnsureScratchSurface(pw, ph)) return null;

        var identity = new D2D1_MATRIX_3X2_F { M11 = 1f, M22 = 1f };
        var clipRect = new D2D1_RECT_F { Left = 0f, Top = 0f, Right = pw, Bottom = ph };

        ((delegate* unmanaged[Stdcall]<IntPtr, uint, void>)Vtbl(_scratchRt, 34))(_scratchRt, 2u /* GRAYSCALE */);
        if (mon.GrayscaleParams != IntPtr.Zero)
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)Vtbl(_scratchRt, 36))(_scratchRt, mon.GrayscaleParams);

        var fgCol = new D2D1_COLOR_F { R = fg.R / 255f, G = fg.G / 255f, B = fg.B / 255f, A = colorFont ? fg.A / 255f : 1f };
        ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_COLOR_F, void>)Vtbl(_scratchBrush, 8))(_scratchBrush, fgCol);

        var clearCol = colorFont
            ? new D2D1_COLOR_F { R = 0, G = 0, B = 0, A = 0 }
            : new D2D1_COLOR_F { R = refBg.R / 255f, G = refBg.G / 255f, B = refBg.B / 255f, A = 1f };

        ((delegate* unmanaged[Stdcall]<IntPtr, void>)Vtbl(_scratchRt, 48))(_scratchRt);
        ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_MATRIX_3X2_F, void>)Vtbl(_scratchRt, 30))(_scratchRt, identity);
        ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_RECT_F, uint, void>)Vtbl(_scratchRt, 45))(_scratchRt, clipRect, 1u);
        ((delegate* unmanaged[Stdcall]<IntPtr, in D2D1_COLOR_F, void>)Vtbl(_scratchRt, 47))(_scratchRt, clearCol);
        ((delegate* unmanaged[Stdcall]<IntPtr, D2D1_POINT_2F, IntPtr, IntPtr, uint, void>)Vtbl(_scratchRt, 28))(
            _scratchRt, new D2D1_POINT_2F { X = padL, Y = padT }, layout, _scratchBrush, colorFont ? 4u : 0u);
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)Vtbl(_scratchRt, 46))(_scratchRt);
        if (((delegate* unmanaged[Stdcall]<IntPtr, out ulong, out ulong, int>)Vtbl(_scratchRt, 49))(_scratchRt, out _, out _) < 0)
            return null;

        int stride = pw * 4;
        var pixels = new byte[ph * stride];
        var rect = new WICRect { X = 0, Y = 0, Width = pw, Height = ph };
        fixed (byte* pBuf = pixels)
        {
            if (((delegate* unmanaged[Stdcall]<IntPtr, in WICRect, uint, uint, byte*, int>)Vtbl(_scratchBmp, 7))(
                _scratchBmp, rect, (uint)stride, (uint)pixels.Length, pBuf) < 0)
                return null;
        }

        if (!colorFont)
        {
            int dR = fg.R - refBg.R, dG = fg.G - refBg.G, dB = fg.B - refBg.B;
            int absR = Math.Abs(dR), absG = Math.Abs(dG), absB = Math.Abs(dB);
            int fgA = fg.A;
            fixed (byte* p = pixels)
            {
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    byte b = p[i], g = p[i + 1], r = p[i + 2];
                    if (r == refBg.R && g == refBg.G && b == refBg.B) { p[i] = p[i + 1] = p[i + 2] = p[i + 3] = 0; continue; }
                    double a = absG >= absR && absG >= absB && absG > 0 ? (double)(g - refBg.G) / dG
                        : absR >= absB && absR > 0 ? (double)(r - refBg.R) / dR
                        : absB > 0 ? (double)(b - refBg.B) / dB : 0.0;
                    int ba = Math.Clamp((int)Math.Round(a * 255.0), 0, 255);
                    if (fgA < 255) ba = (ba * fgA + 127) / 255;
                    p[i] = (byte)((fg.B * ba + 127) / 255);
                    p[i + 1] = (byte)((fg.G * ba + 127) / 255);
                    p[i + 2] = (byte)((fg.R * ba + 127) / 255);
                    p[i + 3] = (byte)ba;
                }
            }
        }

        double dpi = 96.0 * scale;
        var bmp = BitmapSource.Create(pw, ph, dpi, dpi, PixelFormats.Pbgra32, null, pixels, stride);
        bmp.Freeze();
        return new GlyphBitmap(bmp, padL, padT, pw, ph);
    }

    private static bool ContainsPotentialColorEmoji(string text)
    {
        foreach (char c in text)
        {
            if (char.IsHighSurrogate(c) || c == '\uFE0F') return true;
        }
        return false;
    }

    internal static void ClearCaches()
    {
        _measureCache.Clear();
        _renderCache.Clear();
    }
}
