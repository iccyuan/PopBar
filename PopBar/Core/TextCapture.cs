using System.Text;
using Interop.UIAutomationClient;
using static PopBar.Native.NativeMethods;

namespace PopBar.Core;

internal enum CaptureMethod { None, Native, Uia, JavaAccessBridge, IAccessible2, Clipboard }

/// <summary>Everything a capture strategy may need to decide and act.</summary>
internal sealed record CaptureContext(int X, int Y, IntPtr ForegroundWindow, string ForegroundProcess, bool AllowClipboard, IReadOnlyCollection<string> NoClipboardApps)
{
    /// <summary>The control with keyboard focus inside the foreground window (the window itself when unknown).</summary>
    public IntPtr FocusWindow { get; init; } = ForegroundWindow;
    /// <summary>Where a drag selection started (mouse-down), when known; null for double / shift clicks.</summary>
    public int? StartX { get; init; }
    public int? StartY { get; init; }
}

/// <summary>A read selection; <paramref name="Bounds"/> is the selected text's on-screen rectangle (physical pixels) when known.</summary>
internal sealed record CapturedText(string Text, RECT? Bounds = null);

/// <summary>
/// What a strategy found. <see cref="Settled"/>: it can read the focused control and its answer is final, so an empty
/// one means "nothing selected" and the chain stops there instead of falling through to Ctrl+C.
/// </summary>
internal readonly record struct CaptureAttempt(CapturedText? Text, bool Settled)
{
    /// <summary>This strategy cannot read the control; try the next one.</summary>
    public static CaptureAttempt Unsupported => default;
    /// <summary>The control was read and has no selection (or must not be read, e.g. a password box).</summary>
    public static CaptureAttempt NoSelection => new(null, true);
    public static CaptureAttempt Got(CapturedText text) => new(text, true);
    /// <summary>Text when there is some; otherwise settled or not as given.</summary>
    public static CaptureAttempt From(string? text, RECT? bounds, bool settled) =>
        string.IsNullOrEmpty(text) ? new(null, settled) : Got(new CapturedText(text, bounds));
}

/// <summary>One way of reading the current selection. Strategies run in order until one returns text or settles.</summary>
internal interface ITextCaptureStrategy
{
    CaptureMethod Method { get; }
    /// <summary>Cheap pre-check (e.g. clipboard fallback is disabled for terminals).</summary>
    bool CanRun(CaptureContext ctx);
    CaptureAttempt Capture(CaptureContext ctx);
}

/// <summary>
/// Reads the selection of the foreground app by running the strategy chain: the control's own messages (Scintilla,
/// Edit, RichEdit), UI Automation, Java Access Bridge, IAccessible2, and only when none of them can read the control,
/// Ctrl+C through the clipboard.
/// </summary>
internal sealed class TextCapture
{
    private readonly List<ITextCaptureStrategy> _strategies;

    public TextCapture() : this(new ITextCaptureStrategy[]
    {
        new NativeControlCaptureStrategy(), new UiaCaptureStrategy(), new JabCaptureStrategy(), new Ia2CaptureStrategy(), new ClipboardCaptureStrategy(),
    }) { }
    public TextCapture(IEnumerable<ITextCaptureStrategy> strategies) => _strategies = strategies.ToList();

    public CapturedText? Capture(int x, int y, bool allowClipboard, IReadOnlyCollection<string> noClipboardApps, out CaptureMethod method, (int X, int Y)? start = null)
    {
        method = CaptureMethod.None;
        IntPtr fg = GetForegroundWindow();
        var ctx = new CaptureContext(x, y, fg, fg == IntPtr.Zero ? "" : GetWindowProcessName(fg), allowClipboard, noClipboardApps)
        {
            FocusWindow = GetFocusedControl(fg),
            StartX = start?.X,
            StartY = start?.Y,
        };
        foreach (var s in _strategies)
        {
            if (!s.CanRun(ctx)) continue;
            CaptureAttempt got = default;
            try { got = s.Capture(ctx); }
            catch (Exception ex) { Log.Warn($"{s.Method} capture failed: {ex.Message}"); }
            if (!string.IsNullOrWhiteSpace(got.Text?.Text)) { method = s.Method; return got.Text; }
            if (got.Settled) { method = s.Method; return null; }
        }
        return null;
    }
}

/// <summary>Rectangle helpers shared by the strategies that know where the selected text is.</summary>
internal static class TextBounds
{
    /// <summary>
    /// How far (px) the mouse-up point may be above or below the reported text: a drag may end past the last line, but a
    /// provider reporting client instead of screen coordinates lands far off and is ignored.
    /// </summary>
    private const int MaxMouseDistance = 240;

    public static RECT? Union(RECT? a, RECT? b) => a is not { } x ? b : b is not { } y ? x : new RECT
    {
        Left = Math.Min(x.Left, y.Left), Top = Math.Min(x.Top, y.Top),
        Right = Math.Max(x.Right, y.Right), Bottom = Math.Max(x.Bottom, y.Bottom),
    };

    /// <summary>The bounds clipped to the source window, or null when they cannot be where the user just selected.</summary>
    public static RECT? Plausible(RECT? bounds, CaptureContext ctx)
    {
        if (bounds is not { } b) return null;
        if (ctx.ForegroundWindow != IntPtr.Zero && GetWindowRect(ctx.ForegroundWindow, out var w))
            b = new RECT { Left = Math.Max(b.Left, w.Left), Top = Math.Max(b.Top, w.Top), Right = Math.Min(b.Right, w.Right), Bottom = Math.Min(b.Bottom, w.Bottom) };
        if (b.Width <= 0 || b.Height <= 0) return null;
        if (ctx.Y < b.Top - MaxMouseDistance || ctx.Y > b.Bottom + MaxMouseDistance) return null;
        return b;
    }
}

/// <summary>
/// UI Automation TextPattern.GetSelection() - no side effects, works in Edge/Chrome/Word/Notepad/Terminal. The ranges'
/// bounding rectangles also say exactly where the selected text is, so the bar can sit clear of it.
/// </summary>
internal sealed class UiaCaptureStrategy : ITextCaptureStrategy
{
    /// <summary>
    /// UIA frameworks whose TextPattern reports the selection faithfully, so "no selection" there is final. Chromium
    /// ("Chrome") is intentionally excluded: web pages can host PDF viewers, canvas editors (Feishu / Google Docs /
    /// Figma), Shadow DOM, Monaco / CodeMirror or out-of-process iframes whose selection is invisible to UIA.
    /// </summary>
    private static readonly HashSet<string> TrustedFrameworks = new(StringComparer.OrdinalIgnoreCase) { "Win32", "WPF", "WinForm", "XAML", "DirectUI" };
    /// <summary>How many parents to climb looking for a TextPattern (modern web DOMs routinely nest 15-40 levels deep).</summary>
    private const int MaxAncestors = 64;
    /// <summary>
    /// Chromium answers the first query after it switches its accessibility on with text but no geometry yet; one retry
    /// after this many ms gets the rectangles.
    /// </summary>
    private const int GeometryRetryMs = 60;
    /// <summary>
    /// On a freshly opened Chromium tab whose accessibility tree is still cold, the first GetSelection() wakes the
    /// renderer up and returns empty; one short retry catches the newly synced selection without touching the clipboard.
    /// </summary>
    private const int LazyAccessibilityRetryMs = 50;
    /// <summary>Embedded-object placeholder (U+FFFC) that Chromium emits for iframes, inputs, images and inline widgets.</summary>
    private const char ObjectReplacement = '\uFFFC';

    private IUIAutomation? _uia;

    public CaptureMethod Method => CaptureMethod.Uia;
    public bool CanRun(CaptureContext ctx) => true;

    private IUIAutomation Uia
    {
        get
        {
            if (_uia == null)
            {
                _uia = new CUIAutomation8();
                try
                {
                    if (_uia is IUIAutomation2 u2)
                    {
                        u2.ConnectionTimeout = 600;   // ms; do not hang on frozen apps
                        u2.TransactionTimeout = 1500;
                    }
                }
                catch { /* older OS */ }
            }
            return _uia;
        }
    }

    private sealed class ProbeState
    {
        public List<IUIAutomationElement> Checked { get; } = new();
        public List<IUIAutomationTextPattern> ChromeDocs { get; } = new();
        public bool Settled { get; set; }
        public bool Password { get; set; }
    }

    public CaptureAttempt Capture(CaptureContext ctx)
    {
        var state = new ProbeState();
        int failures = 0;
        Exception? lastError = null;

        CapturedText? Probe(Func<IUIAutomationElement?> get)
        {
            try
            {
                return SelectionOf(get(), ctx, state);
            }
            catch (Exception ex)
            {
                failures++;
                lastError = ex;
                return null;
            }
        }

        // Guard each probe individually: Chromium frequently throws transient COM errors (e.g. 0x80040201) on
        // GetFocusedElement during DOM / popup transitions while ElementFromPoint still succeeds.
        int totalProbes = 0;
        var probes = new List<Func<IUIAutomationElement?>>(4)
        {
            () => Uia.GetFocusedElement(),
            () => Uia.ElementFromPoint(new tagPOINT { x = ctx.X, y = ctx.Y }),
        };
        if (ctx.StartX is { } sx && ctx.StartY is { } sy)
        {
            probes.Add(() => Uia.ElementFromPoint(new tagPOINT { x = sx, y = sy }));
            int mx = sx + (ctx.X - sx) / 2, my = sy + (ctx.Y - sy) / 2;
            if ((mx != sx || my != sy) && (mx != ctx.X || my != ctx.Y))
                probes.Add(() => Uia.ElementFromPoint(new tagPOINT { x = mx, y = my }));
        }

        foreach (var p in probes)
        {
            totalProbes++;
            if (Probe(p) is { } got) return CaptureAttempt.Got(got);
            if (state.Password) return CaptureAttempt.NoSelection;
        }

        if (state.ChromeDocs.Count > 0)
        {
            Thread.Sleep(LazyAccessibilityRetryMs);
            foreach (var pat in state.ChromeDocs)
            {
                try
                {
                    if (ReadSelection(pat, ctx) is { } got) return CaptureAttempt.Got(got);
                }
                catch { /* document navigated away or stale proxy */ }
            }
        }

        if (failures == totalProbes && lastError != null)
        {
            _uia = null; // recreate a broken COM proxy next time
            throw lastError;
        }

        return state.Settled ? CaptureAttempt.NoSelection : CaptureAttempt.Unsupported;
    }

    private CapturedText? SelectionOf(IUIAutomationElement? cur, CaptureContext ctx, ProbeState state)
    {
        if (cur == null) return null;
        var walker = Uia.ControlViewWalker;
        for (int i = 0; cur != null && i <= MaxAncestors; i++)
        {
            if (cur.CurrentIsPassword != 0) { state.Password = true; return null; }
            int ct = cur.CurrentControlType;
            bool ownContainer = ct is UIA_ControlTypeIds.UIA_DocumentControlTypeId or UIA_ControlTypeIds.UIA_EditControlTypeId;

            if (ownContainer)
            {
                bool seen = AlreadyChecked(cur, state);
                if (!seen && TryContainer(cur, ctx, state) is { } ownGot) return ownGot;
                if (state.Password) return null;
                if (seen) break; // this container and its ancestors were already checked by an earlier probe
            }

            // Text nodes in Chromium / Edge expose BOTH TextPattern (often empty or clipped to one run) AND
            // TextChildPattern whose TextContainer jumps straight to the enclosing Document / Edit regardless of depth.
            IUIAutomationElement? jumped = null;
            bool jumpedSeen = false;
            if (cur.GetCurrentPattern(UIA_PatternIds.UIA_TextChildPatternId) is IUIAutomationTextChildPattern tcp)
            {
                try { jumped = tcp.TextContainer; }
                catch { jumped = null; }
                if (jumped != null)
                {
                    jumpedSeen = AlreadyChecked(jumped, state);
                    if (!jumpedSeen && TryContainer(jumped, ctx, state) is { } got) return got;
                    if (state.Password) return null;
                }
            }

            if (!ownContainer && !AlreadyChecked(cur, state) && TryContainer(cur, ctx, state) is { } fallbackGot) return fallbackGot;
            if (state.Password) return null;

            if (jumpedSeen || ct == UIA_ControlTypeIds.UIA_WindowControlTypeId) break;
            var nextFrom = jumped != null && !SameElement(jumped, cur) ? jumped : cur;
            if (nextFrom.CurrentControlType == UIA_ControlTypeIds.UIA_WindowControlTypeId) break;
            cur = walker.GetParentElement(nextFrom);
        }
        return null;
    }

    private CapturedText? TryContainer(IUIAutomationElement el, CaptureContext ctx, ProbeState state)
    {
        if (el.CurrentIsPassword != 0) { state.Password = true; return null; }
        if (el.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) is not IUIAutomationTextPattern pat) return null;
        state.Checked.Add(el);
        if (IsTrustedFramework(el.CurrentFrameworkId)) state.Settled = true;
        if (IsChromeDocument(el)) state.ChromeDocs.Add(pat);
        return ReadSelection(pat, ctx);
    }

    private static CapturedText? ReadSelection(IUIAutomationTextPattern pat, CaptureContext ctx)
    {
        var ranges = pat.GetSelection();
        if (ranges == null) return null;
        int n = ranges.Length;
        if (n == 0) return null;
        var sb = new StringBuilder();
        var list = new List<(IUIAutomationTextRange Range, string Text)>(n);
        for (int i = 0; i < n; i++)
        {
            var range = ranges.GetElement(i);
            if (range == null) continue;
            var s = range.GetText(-1) ?? "";
            list.Add((range, s));
            sb.Append(s);
        }
        var text = CleanText(sb.ToString());
        if (string.IsNullOrWhiteSpace(text)) return null;
        var bounds = BoundsOf(list);
        if (bounds == null) { Thread.Sleep(GeometryRetryMs); bounds = BoundsOf(list); }
        return new CapturedText(text, TextBounds.Plausible(bounds, ctx));
    }

    private bool AlreadyChecked(IUIAutomationElement el, ProbeState state)
    {
        foreach (var prev in state.Checked)
            if (SameElement(prev, el)) return true;
        return false;
    }

    private bool SameElement(IUIAutomationElement a, IUIAutomationElement b)
    {
        try { return Uia.CompareElements(a, b) != 0; }
        catch { return false; }
    }

    /// <summary>Strip UIA embedded-object placeholders (U+FFFC) so placeholder-only ranges never pass as selected text.</summary>
    internal static string CleanText(string? s) =>
        string.IsNullOrEmpty(s) ? "" : s.IndexOf(ObjectReplacement) < 0 ? s : s.Replace(ObjectReplacement.ToString(), "");

    internal static bool IsTrustedFramework(string? frameworkId) =>
        !string.IsNullOrEmpty(frameworkId) && TrustedFrameworks.Contains(frameworkId);

    private static bool IsChromeDocument(IUIAutomationElement el) =>
        string.Equals(el.CurrentFrameworkId, "Chrome", StringComparison.OrdinalIgnoreCase)
        && el.CurrentControlType == UIA_ControlTypeIds.UIA_DocumentControlTypeId;

    private static RECT? BoundsOf(List<(IUIAutomationTextRange Range, string Text)> ranges)
    {
        RECT? u = null;
        foreach (var (r, text) in ranges) u = TextBounds.Union(u, BoundsOf(Trimmed(r, text)) ?? BoundsOf(r));
        return u;
    }

    /// <summary>
    /// The range without its trailing line break / spaces. A triple click in a browser selects a paragraph up to the
    /// start of the next block, whose rectangle (often its whole box) would otherwise count as selected text.
    /// </summary>
    private static IUIAutomationTextRange Trimmed(IUIAutomationTextRange range, string text)
    {
        int trail = text.Length - text.TrimEnd().Length;
        if (trail == 0 || trail == text.Length) return range;
        try
        {
            var t = range.Clone();
            t.MoveEndpointByUnit(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, TextUnit.TextUnit_Character, -trail);
            return t;
        }
        catch { return range; }
    }

    /// <summary>The union of a range's line rectangles (left, top, width, height, ...); only the visible lines are reported.</summary>
    private static RECT? BoundsOf(IUIAutomationTextRange range)
    {
        double[]? r;
        try { r = range.GetBoundingRectangles() as double[]; }
        catch { return null; } // a provider without geometry: placement falls back to the mouse
        if (r == null) return null;
        RECT? u = null;
        for (int i = 0; i + 3 < r.Length; i += 4)
        {
            if (r[i + 2] <= 0 || r[i + 3] <= 0) continue;
            u = TextBounds.Union(u, new RECT
            {
                Left = (int)Math.Floor(r[i]), Top = (int)Math.Floor(r[i + 1]),
                Right = (int)Math.Ceiling(r[i] + r[i + 2]), Bottom = (int)Math.Ceiling(r[i + 1] + r[i + 3]),
            });
        }
        return u;
    }
}

/// <summary>The system caret of the foreground thread: where the selection ended and, by its height, how tall a line is.</summary>
internal static class CaretProbe
{
    /// <summary>Caret heights outside this range (px) are not a text line (hidden or placeholder carets).</summary>
    private const int MinLineHeight = 6, MaxLineHeight = 400;

    /// <summary>The caret height in pixels, or null when the window shows no system caret (many modern apps).</summary>
    public static int? LineHeight(IntPtr window)
    {
        if (window == IntPtr.Zero) return null;
        var info = new GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(GetWindowThreadProcessId(window, out _), ref info) || info.hwndCaret == IntPtr.Zero) return null;
        // Map both corners: the caret is in the caret window's client coordinates, which DPI virtualisation may scale.
        var a = new POINT { X = info.rcCaret.Left, Y = info.rcCaret.Top };
        var b = new POINT { X = info.rcCaret.Left, Y = info.rcCaret.Bottom };
        if (!ClientToScreen(info.hwndCaret, ref a) || !ClientToScreen(info.hwndCaret, ref b)) return null;
        int h = b.Y - a.Y;
        return h is >= MinLineHeight and <= MaxLineHeight ? h : null;
    }
}

/// <summary>Ctrl+C with full clipboard backup/restore. Never used for terminals (Ctrl+C would interrupt).</summary>
internal sealed class ClipboardCaptureStrategy : ITextCaptureStrategy
{
    private static readonly HashSet<string> TerminalClasses = new(StringComparer.Ordinal)
    {
        "ConsoleWindowClass",            // conhost
        "CASCADIA_HOSTING_WINDOW_CLASS", // Windows Terminal
        "mintty",
        "PuTTY",
    };

    /// <summary>Processes where Ctrl+C interrupts or is sent on to another machine, always skipped (the settings list adds to these).</summary>
    public static readonly HashSet<string> BuiltinNoClipboardApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal.exe", "conhost.exe", "OpenConsole.exe", "mintty.exe", "putty.exe",
        "mstsc.exe", "vmware-vmx.exe", "VirtualBoxVM.exe", "alacritty.exe", "wezterm-gui.exe",
    };

    public CaptureMethod Method => CaptureMethod.Clipboard;

    public bool CanRun(CaptureContext ctx) => ctx.AllowClipboard && !IsTerminal(ctx.ForegroundWindow, ctx.ForegroundProcess, ctx.NoClipboardApps);

    public CaptureAttempt Capture(CaptureContext ctx) => CaptureAttempt.From(InputSender.CopySelection(), null, settled: false);

    public static bool IsTerminal(IntPtr hwnd, string proc, IReadOnlyCollection<string> noClipboardApps)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (TerminalClasses.Contains(GetWindowClass(hwnd))) return true;
        if (proc.Length == 0) return false;
        return BuiltinNoClipboardApps.Contains(proc) || noClipboardApps.Any(p => string.Equals(p, proc, StringComparison.OrdinalIgnoreCase));
    }
}
