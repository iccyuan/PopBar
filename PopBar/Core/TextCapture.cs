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
    /// <summary>True when triggered explicitly by the global capture hotkey (allows safe terminal copy chords).</summary>
    public bool ExplicitHotkey { get; init; }
    /// <summary>Non-modifier VK of the trigger hotkey to wait for release before injecting copy chords.</summary>
    public int HotkeyReleaseVk { get; init; }
    /// <summary>Returns true once the capture is superseded (e.g. user clicked or typed).</summary>
    public Func<bool>? IsCancelled { get; init; }
    /// <summary>Set by UIA probing when focus is inside an embedded terminal (e.g. VS Code / Cursor xterm.js).</summary>
    public bool IsEmbeddedTerminal { get; set; }
    /// <summary>Set when the focused control is a password field (never fall through to clipboard).</summary>
    public bool IsPassword { get; set; }
}

/// <summary>A read selection; <paramref name="Bounds"/> is the selected text's on-screen rectangle (physical pixels) when known.</summary>
internal sealed record CapturedText(string Text, RECT? Bounds = null);

/// <summary>Full outcome of running the capture chain, including whether an empty result settled or targeted a terminal.</summary>
internal readonly record struct CaptureResult(CapturedText? Text, CaptureMethod Method, bool Settled, bool IsTerminal);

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
        var r = CaptureDetailed(x, y, allowClipboard, noClipboardApps, start);
        method = r.Method;
        return r.Text;
    }

    public CaptureResult CaptureDetailed(
        int x, int y,
        bool allowClipboard,
        IReadOnlyCollection<string> noClipboardApps,
        (int X, int Y)? start = null,
        bool explicitHotkey = false,
        int hotkeyReleaseVk = 0,
        Func<bool>? isCancelled = null)
    {
        IntPtr fg = GetForegroundWindow();
        string proc = fg == IntPtr.Zero ? "" : GetWindowProcessName(fg);
        var ctx = new CaptureContext(x, y, fg, proc, allowClipboard, noClipboardApps)
        {
            FocusWindow = GetFocusedControl(fg),
            StartX = start?.X,
            StartY = start?.Y,
            ExplicitHotkey = explicitHotkey,
            HotkeyReleaseVk = hotkeyReleaseVk,
            IsCancelled = isCancelled,
        };
        return CaptureWithContext(ctx);
    }

    internal CaptureResult CaptureWithContext(CaptureContext ctx)
    {
        bool isTerminal = ClipboardCaptureStrategy.IsTerminalWindow(ctx.ForegroundWindow, ctx.ForegroundProcess);
        foreach (var s in _strategies)
        {
            if (ctx.IsCancelled?.Invoke() == true) return new(null, CaptureMethod.None, false, isTerminal || ctx.IsEmbeddedTerminal);
            if (!s.CanRun(ctx)) continue;
            CaptureAttempt got = default;
            try { got = s.Capture(ctx); }
            catch (Exception ex) { Log.Warn($"{s.Method} capture failed: {ex.Message}"); }

            if (ctx.IsEmbeddedTerminal) isTerminal = true;
            // On automatic mouse selection inside an embedded terminal (e.g. VS Code xterm.js), stay completely silent
            // so we never interfere with terminal copy shortcuts, copy-on-select or right-click copy.
            if (ctx.IsEmbeddedTerminal && !ctx.ExplicitHotkey)
                return new(null, CaptureMethod.None, Settled: true, IsTerminal: true);

            if (!string.IsNullOrWhiteSpace(got.Text?.Text))
                return new(got.Text, s.Method, Settled: true, IsTerminal: isTerminal);
            if (got.Settled || ctx.IsPassword)
                return new(null, s.Method, Settled: true, IsTerminal: isTerminal);
        }
        return new(null, CaptureMethod.None, Settled: false, IsTerminal: isTerminal);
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

        CapturedText? Probe(Func<IUIAutomationElement?> get, bool inspectEmbeddedTerminal)
        {
            try
            {
                return SelectionOf(get(), ctx, state, inspectEmbeddedTerminal);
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
        var probes = new List<(Func<IUIAutomationElement?> Get, bool CheckTerminal)>(4)
        {
            (() => Uia.GetFocusedElement(), true),
            (() => Uia.ElementFromPoint(new tagPOINT { x = ctx.X, y = ctx.Y }), false),
        };
        if (ctx.StartX is { } sx && ctx.StartY is { } sy)
        {
            probes.Add((() => Uia.ElementFromPoint(new tagPOINT { x = sx, y = sy }), false));
            int mx = sx + (ctx.X - sx) / 2, my = sy + (ctx.Y - sy) / 2;
            if ((mx != sx || my != sy) && (mx != ctx.X || my != ctx.Y))
                probes.Add((() => Uia.ElementFromPoint(new tagPOINT { x = mx, y = my }), false));
        }

        foreach (var (get, checkTerminal) in probes)
        {
            totalProbes++;
            if (Probe(get, checkTerminal) is { } got) return CaptureAttempt.Got(got);
            if (state.Password) { ctx.IsPassword = true; return CaptureAttempt.NoSelection; }
            if (ctx.IsEmbeddedTerminal && !ctx.ExplicitHotkey) return CaptureAttempt.NoSelection;
        }

        if (state.ChromeDocs.Count > 0 && !ctx.IsEmbeddedTerminal)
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

        // Embedded terminals (e.g. xterm.js canvas inside VS Code) cannot be trusted to report empty via UIA,
        // whereas standalone XAML terminals (Windows Terminal) expose faithful UIA selections so empty settles and sends no keys.
        if (ctx.ExplicitHotkey && ctx.IsEmbeddedTerminal)
            return CaptureAttempt.Unsupported;

        return state.Settled ? CaptureAttempt.NoSelection : CaptureAttempt.Unsupported;
    }

    private CapturedText? SelectionOf(IUIAutomationElement? cur, CaptureContext ctx, ProbeState state, bool inspectEmbeddedTerminal)
    {
        if (cur == null) return null;
        var walker = Uia.ControlViewWalker;
        bool checkTerminal = inspectEmbeddedTerminal
            && !ctx.IsEmbeddedTerminal
            && ClipboardCaptureStrategy.MayHostEmbeddedTerminal(ctx.ForegroundWindow, ctx.ForegroundProcess);
        for (int i = 0; cur != null && i <= MaxAncestors; i++)
        {
            if (cur.CurrentIsPassword != 0) { state.Password = true; return null; }
            int ct = cur.CurrentControlType;
            if (checkTerminal && i <= 16)
            {
                var verdict = CheckEmbeddedTerminal(cur, ctx.ForegroundProcess, ct, isFocused: i == 0);
                if (verdict == true) { ctx.IsEmbeddedTerminal = true; checkTerminal = false; }
                else if (verdict == false) checkTerminal = false; // explicitly a code editor (e.g. Monaco), stop checking
            }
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

    private static bool? CheckEmbeddedTerminal(IUIAutomationElement el, string proc, int controlType, bool isFocused)
    {
        string? cls = null, autoId = null, name = null;
        try { cls = el.CurrentClassName; } catch { }
        try { autoId = el.CurrentAutomationId; } catch { }
        try { name = el.CurrentName; } catch { }
        return ClipboardCaptureStrategy.ClassifyEmbeddedTerminalElement(proc, cls, autoId, name, controlType, isFocused);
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

/// <summary>
/// Clipboard fallback with full backup/restore. Automatic capture never sends Ctrl+C to terminals, embedded IDE
/// terminals, remote desktops or VMs; explicit hotkey capture uses safe terminal chords (Ctrl+Insert / Ctrl+Shift+C)
/// so it works inside terminals without ever sending SIGINT.
/// </summary>
internal sealed class ClipboardCaptureStrategy : ITextCaptureStrategy
{
    private static readonly HashSet<string> TerminalClasses = new(StringComparer.Ordinal)
    {
        "ConsoleWindowClass",            // conhost
        "CASCADIA_HOSTING_WINDOW_CLASS", // Windows Terminal
        "mintty",
        "PuTTY",
        "VirtualConsoleClass",           // ConEmu / Cmder
        "TMobaXtermForm",
        "XshellMainFrame",
        "VanDyke_SecureCRT",
    };

    /// <summary>
    /// Terminals that natively support Ctrl+Insert (and/or UIA) and where Ctrl+Shift+C can fall through to ConPTY /
    /// shell as ASCII 0x03 (SIGINT) when no selection is active (e.g. Git Bash inside Windows Terminal, conhost, PuTTY).
    /// Only Ctrl+Insert is ever sent to these — never Ctrl+Shift+C or bare Ctrl+C.
    /// </summary>
    private static readonly HashSet<string> CtrlInsertOnlyClasses = new(StringComparer.Ordinal)
    {
        "ConsoleWindowClass",            // conhost
        "CASCADIA_HOSTING_WINDOW_CLASS", // Windows Terminal (supports UIA + Ctrl+Insert; Ctrl+Shift+C can pass ^C to Git Bash)
        "mintty",
        "PuTTY",
        "VirtualConsoleClass",           // ConEmu / Cmder
        "TMobaXtermForm",
        "XshellMainFrame",
        "VanDyke_SecureCRT",
    };

    private static readonly HashSet<string> CtrlInsertOnlyApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal.exe", "conhost.exe", "OpenConsole.exe", "cmd.exe", "powershell.exe", "pwsh.exe",
        "bash.exe", "git-bash.exe", "sh.exe", "wsl.exe",
        "mintty.exe", "putty.exe", "puttyng.exe", "superputty.exe", "ttermpro.exe",
        "Xshell.exe", "XshellCore.exe", "SecureCRT.exe", "MobaXterm.exe", "MobaXterm_Personal.exe",
        "FinalShell.exe", "ConEmu.exe", "ConEmu64.exe", "ConEmuC.exe", "ConEmuC64.exe", "Cmder.exe",
        "wezterm-gui.exe", "anyterminal.exe", "anyterminal-terminal.exe",
    };

    /// <summary>Terminals that rely on Ctrl+Shift+C as their primary copy shortcut and swallow it safely.</summary>
    private static readonly HashSet<string> CtrlShiftCTerminalApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "alacritty.exe", "kitty.exe", "ghostty.exe", "rio.exe", "warp.exe",
        "Tabby.exe", "Hyper.exe", "Termius.exe", "Terminus.exe", "Electerm.exe", "WindTerm.exe",
        "FluentTerminal.App.exe",
    };

    /// <summary>Standalone terminal emulators and SSH clients (never receive automatic Ctrl+C; key mode uses safe chords).</summary>
    public static readonly HashSet<string> BuiltinTerminalApps = new(
        CtrlInsertOnlyApps.Concat(CtrlShiftCTerminalApps), StringComparer.OrdinalIgnoreCase);

    /// <summary>Remote desktops and VMs where synthesized copy chords are forwarded to another machine.</summary>
    public static readonly HashSet<string> BuiltinRemoteApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "mstsc.exe", "msrdc.exe", "vmware-vmx.exe", "VirtualBoxVM.exe", "vncviewer.exe",
    };

    /// <summary>Processes where automatic Ctrl+C is always skipped (the settings list adds to these).</summary>
    public static readonly HashSet<string> BuiltinNoClipboardApps = new(
        BuiltinTerminalApps.Concat(BuiltinRemoteApps), StringComparer.OrdinalIgnoreCase);

    /// <summary>IDEs and editors that commonly embed a terminal pane alongside normal code editors.</summary>
    private static readonly HashSet<string> IdeHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "Code.exe", "Code - Insiders.exe", "VSCodium.exe", "Cursor.exe", "Windsurf.exe", "Trae.exe", "Antigravity.exe",
        "devenv.exe", "idea64.exe", "pycharm64.exe", "webstorm64.exe", "rider64.exe", "goland64.exe",
        "clion64.exe", "phpstorm64.exe", "datagrip64.exe", "rubymine64.exe", "studio64.exe", "fleet.exe", "zed.exe",
    };

    public CaptureMethod Method => CaptureMethod.Clipboard;

    public bool CanRun(CaptureContext ctx)
    {
        if (!ctx.AllowClipboard) return false;
        bool isTerminal = ctx.IsEmbeddedTerminal || IsTerminalWindow(ctx.ForegroundWindow, ctx.ForegroundProcess);
        if (ctx.ExplicitHotkey)
        {
            if (isTerminal) return true; // safe terminal copy chords (Ctrl+Insert / Ctrl+Shift+C)
            return !IsNoClipboardTarget(ctx.ForegroundWindow, ctx.ForegroundProcess, ctx.NoClipboardApps);
        }
        return !isTerminal && !IsNoClipboardTarget(ctx.ForegroundWindow, ctx.ForegroundProcess, ctx.NoClipboardApps);
    }

    public CaptureAttempt Capture(CaptureContext ctx)
    {
        bool isTerminal = ctx.IsEmbeddedTerminal || IsTerminalWindow(ctx.ForegroundWindow, ctx.ForegroundProcess);
        string? text = isTerminal
            ? InputSender.CopyTerminalSelection(
                SupportsCtrlShiftC(ctx.ForegroundWindow, ctx.ForegroundProcess, ctx.IsEmbeddedTerminal),
                ctx.ForegroundWindow, ctx.HotkeyReleaseVk, ctx.IsCancelled)
            : InputSender.CopySelection(
                waitForCtrl: ctx.ExplicitHotkey, extraReleaseVk: ctx.HotkeyReleaseVk,
                expectedForeground: ctx.ForegroundWindow, isCancelled: ctx.IsCancelled);
        return CaptureAttempt.From(text, null, settled: false);
    }

    /// <summary>
    /// True only when the terminal relies on Ctrl+Shift+C for copy and safely swallows it (e.g. IDE / Web xterm.js,
    /// Alacritty, Kitty, Tabby). False for Windows Terminal, conhost, Git Bash, PuTTY, AnyTerminal etc., which natively
    /// support UIA / Ctrl+Insert and where Ctrl+Shift+C can leak through as SIGINT (^C) when no selection is active.
    /// </summary>
    public static bool SupportsCtrlShiftC(IntPtr hwnd, string proc, bool isEmbeddedTerminal)
    {
        if (isEmbeddedTerminal) return true;
        if (hwnd != IntPtr.Zero && CtrlInsertOnlyClasses.Contains(GetWindowClass(hwnd))) return false;
        if (proc.Length > 0 && CtrlInsertOnlyApps.Contains(proc)) return false;
        return proc.Length > 0 && CtrlShiftCTerminalApps.Contains(proc);
    }

    /// <summary>True for standalone terminal / SSH windows (by class or process name).</summary>
    public static bool IsTerminalWindow(IntPtr hwnd, string proc)
    {
        if (hwnd != IntPtr.Zero && TerminalClasses.Contains(GetWindowClass(hwnd))) return true;
        if (proc.Length == 0) return false;
        return BuiltinTerminalApps.Contains(proc)
            || proc.Contains("terminal", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when automatic Ctrl+C must be skipped (terminals, remote desktops, VMs, user list, or unreadable process).</summary>
    public static bool IsTerminal(IntPtr hwnd, string proc, IReadOnlyCollection<string> noClipboardApps)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (IsTerminalWindow(hwnd, proc)) return true;
        return IsNoClipboardTarget(hwnd, proc, noClipboardApps);
    }

    private static bool IsNoClipboardTarget(IntPtr hwnd, string proc, IReadOnlyCollection<string> noClipboardApps)
    {
        if (hwnd == IntPtr.Zero) return false;
        // Conservative fallback: when the process name cannot be read (e.g. elevated / protected window), do not inject Ctrl+C.
        if (proc.Length == 0) return true;
        return BuiltinRemoteApps.Contains(proc) || noClipboardApps.Any(p => string.Equals(p, proc, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True for Chromium / Electron or IDE windows that can host an embedded terminal pane.</summary>
    public static bool MayHostEmbeddedTerminal(IntPtr hwnd, string proc)
    {
        if (proc.Length > 0 && IdeHosts.Contains(proc)) return true;
        return hwnd != IntPtr.Zero && GetWindowClass(hwnd).StartsWith("Chrome_", StringComparison.Ordinal);
    }

    /// <summary>
    /// Inspects one UIA element on the focused ancestor chain:
    /// returns <c>true</c> for an embedded terminal, <c>false</c> for an explicit code editor (stop checking),
    /// or <c>null</c> to keep walking ancestors.
    /// </summary>
    internal static bool? ClassifyEmbeddedTerminalElement(
        string? proc, string? className, string? automationId, string? name, int controlType, bool isFocused)
    {
        string cls = className ?? "", id = automationId ?? "", n = name ?? "";

        // Explicit code editors (Monaco in VS Code / Cursor / web IDEs): never treat as terminal even if a file is named terminal.ts.
        if (isFocused && (cls.Contains("monaco", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("inputarea", StringComparison.OrdinalIgnoreCase)))
            return false;

        // Strong signals across any xterm.js or IDE terminal container.
        if (cls.Contains("xterm", StringComparison.OrdinalIgnoreCase)
            || id.Contains("workbench.panel.terminal", StringComparison.OrdinalIgnoreCase)
            || id.Contains("terminal-instance", StringComparison.OrdinalIgnoreCase)
            || id.Contains("terminal.integrated", StringComparison.OrdinalIgnoreCase)
            || id.Contains("terminalview", StringComparison.OrdinalIgnoreCase))
            return true;

        bool isIde = !string.IsNullOrEmpty(proc) && IdeHosts.Contains(proc);
        bool looksLikeEditor = n.Contains("editor", StringComparison.OrdinalIgnoreCase) || n.Contains("编辑器", StringComparison.Ordinal);

        if (isFocused && controlType == UIA_ControlTypeIds.UIA_EditControlTypeId && !looksLikeEditor
            && (n.Equals("Terminal input", StringComparison.OrdinalIgnoreCase)
                || n.Equals("终端输入", StringComparison.Ordinal)
                || (isIde && (n.StartsWith("Terminal", StringComparison.OrdinalIgnoreCase) || n.StartsWith("终端", StringComparison.Ordinal)))))
            return true;

        // Inside known IDE hosts, a terminal pane / group / custom host container on the focused chain confirms embedded terminal.
        if (isIde && !looksLikeEditor)
        {
            if (id.Contains("terminal", StringComparison.OrdinalIgnoreCase)) return true;
            bool isContainer = controlType is UIA_ControlTypeIds.UIA_PaneControlTypeId
                or UIA_ControlTypeIds.UIA_GroupControlTypeId
                or UIA_ControlTypeIds.UIA_CustomControlTypeId;
            if (isContainer && (n.Equals("Terminal", StringComparison.OrdinalIgnoreCase)
                || n.Equals("终端", StringComparison.Ordinal)
                || n.StartsWith("Terminal ", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("终端 ", StringComparison.Ordinal)
                || n.Contains("Terminal (", StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return null;
    }
}
