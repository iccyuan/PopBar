using System.Collections.Concurrent;
using System.Windows.Threading;
using PopBar.Actions;
using PopBar.Config;
using PopBar.Plugins;
using PopBar.Sdk;
using static PopBar.Native.NativeMethods;

namespace PopBar.Core;

/// <summary>Parsed <see cref="AppConfig.ShowKey"/>: either a lone tap key (e.g. "alt", "F8") or a chord (e.g. "Alt+Q", "Ctrl+Alt+P").</summary>
internal readonly record struct RevealBinding(uint Modifiers, int Vk, bool IsChord);

/// <summary>
/// Tracks mouse selections and reveals PopBar only when the user presses the configured <see cref="AppConfig.ShowKey"/>
/// (either a single key tapped within a few seconds of selecting, or a chord pressed anytime — including inside terminals
/// and after keyboard selections). Mouse selection itself never touches the clipboard or injects keys.
/// </summary>
internal sealed class SelectionEngine : IDisposable
{
    // Physical pixels. Kept forgiving for short words and high-DPI (150-200%) double/triple clicks.
    private const int DragThresholdPx = 6;
    private const int DoubleClickSlopPx = 8;

    private const uint ModAlt = 0x1, ModCtrl = 0x2, ModShift = 0x4, ModWin = 0x8;
    private const int SingleKeyWindowMs = 6000;
    private const int RecentMouseWindowMs = 6000;
    /// <summary>A single-key press held longer than this is not a tap.</summary>
    private const int TapMaxMs = 800;

    private readonly ConfigStore _store;
    private readonly IPopupPresenter _popup;
    private readonly Dispatcher _ui;
    private readonly PluginManager _plugins;
    private readonly IPanelRegistry _panels;
    private readonly ActionRunner _runner;
    private readonly InputHook _hook = new();
    private readonly TextCapture _capture = new();
    private readonly EditableProbe _editable = new();
    /// <summary>Capture jobs only: the UIA client lives on this STA thread. Actions do not run here.</summary>
    private readonly BlockingCollection<Action> _jobs = new();
    private readonly Thread _worker;

    // --- hook-thread state ---
    private int _downX, _downY;
    private long _downTicks;
    private uint _downClipSeq;
    private bool _downInPopup;
    private bool _multiDown;
    /// <summary>This press continues a click chain whose previous release already triggered a hold-key capture: keep the bar and update in place.</summary>
    private bool _chainDown;
    private bool _lastUpTriggered;
    private int _seq; // bumped on any event that invalidates an in-flight capture

    /// <summary>Recent mouse selection metadata (placement, single-key window, and terminal copy-on-select fallback).</summary>
    private sealed record RecentMouseSelection(IntPtr Window, int X, int Y, (int X, int Y)? Start, uint ClipSeqAtDown, long Ticks, bool Triggered);
    private RecentMouseSelection? _lastMouseSel;

    /// <summary>Single-key tap tracking (0 = no tap in progress).</summary>
    private long _tapDownTicks;
    /// <summary>
    /// Set when a mouse click or another key occurred while a single ShowKey was held down: suppresses key auto-repeat
    /// from re-arming <see cref="_tapDownTicks"/> and causing a second trigger when the key is finally released.
    /// </summary>
    private bool _revealHeldDirty;
    /// <summary>Non-modifier single key currently being swallowed until release.</summary>
    private bool _swallowingSingle;
    /// <summary>Chord non-modifier key currently being swallowed (suppresses repeats and matching KeyUp).</summary>
    private bool _swallowingChord;
    private int _swallowChordVk;

    // --- popup state (written on UI thread, read on hook thread) ---
    private volatile bool _popupVisible;
    private RECT _popupRect;

    public SelectionEngine(ConfigStore store, IPopupPresenter popup, Dispatcher ui, PluginManager plugins, IPanelRegistry panels)
    {
        _store = store;
        _popup = popup;
        _ui = ui;
        _plugins = plugins;
        _panels = panels;
        _runner = new ActionRunner(plugins);
        _hook.Mouse += OnMouse;
        _hook.KeyDown += OnKey;
        _hook.KeyUp += OnKeyUp;
        _hook.Swallow = SwallowKey;
        // Actions run off the capture thread (see ActionRunner), so the next selection is never queued behind one.
        _popup.ActionClicked += (a, sel) => _runner.Start(a, sel);
        _popup.Shown += r => { _popupRect = r; _popupVisible = true; };
        _popup.Hidden += () => _popupVisible = false;

        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "PopBar.Worker" };
        _worker.SetApartmentState(ApartmentState.STA); // UIA COM client lives here
    }

    public void Start()
    {
        _worker.Start();
        _hook.Start();
        Log.Info("engine started");
    }

    private void Enqueue(Action job) => _jobs.Add(job);

    private void WorkerLoop()
    {
        foreach (var job in _jobs.GetConsumingEnumerable())
        {
            try { job(); }
            catch (Exception ex) { Log.Error("worker job failed", ex); }
        }
    }

    // ------------------------------------------------------------------ binding / key helpers

    /// <summary>
    /// Parse <see cref="AppConfig.ShowKey"/>: either a single allowed key ("alt", "shift", "ctrl", "win", "F8",
    /// "CapsLock"...) or a modifier chord ("Alt+Q", "Ctrl+Alt+P", "Ctrl+Shift+Space"). Invalid values fall back to Alt.
    /// </summary>
    public static RevealBinding ParseRevealBinding(string? gesture)
    {
        var s = (gesture ?? "").Trim();
        if (s.Contains('+'))
        {
            if (HotkeyManager.TryParse(s, out uint mods, out uint vk) && mods != 0 && vk != 0)
                return new RevealBinding(mods, (int)vk, IsChord: true);
            return new RevealBinding(0, VK_MENU, IsChord: false);
        }
        return new RevealBinding(0, RevealKeyVk(s), IsChord: false);
    }

    /// <summary>Virtual key for a single-key reveal binding: "ctrl"/"alt"/"shift"/"win" or any allowed WPF Key name.</summary>
    public static int RevealKeyVk(string? key)
    {
        switch ((key ?? "alt").Trim().ToLowerInvariant())
        {
            case "ctrl": return VK_CONTROL;
            case "alt": return VK_MENU;
            case "shift": return VK_SHIFT;
            case "win": return VK_LWIN;
        }
        return Enum.TryParse<System.Windows.Input.Key>(key, true, out var k) && IsAllowedRevealKey(k)
            ? System.Windows.Input.KeyInterop.VirtualKeyFromKey(k)
            : VK_MENU;
    }

    /// <summary>
    /// Single keys that may reveal the bar without a modifier. Letters, digits, Space, Enter, arrows... would eat typing
    /// and are only permitted inside a modifier chord.
    /// </summary>
    public static bool IsAllowedRevealKey(System.Windows.Input.Key k) => k is
        System.Windows.Input.Key.LeftCtrl or System.Windows.Input.Key.RightCtrl or System.Windows.Input.Key.LeftAlt or System.Windows.Input.Key.RightAlt
        or System.Windows.Input.Key.LeftShift or System.Windows.Input.Key.RightShift or System.Windows.Input.Key.LWin or System.Windows.Input.Key.RWin
        or (>= System.Windows.Input.Key.F1 and <= System.Windows.Input.Key.F24)
        or System.Windows.Input.Key.CapsLock or System.Windows.Input.Key.Scroll or System.Windows.Input.Key.Pause or System.Windows.Input.Key.Insert or System.Windows.Input.Key.Apps;

    private static bool IsSingleRevealKey(uint vk, int configured) => configured switch
    {
        VK_CONTROL => vk is VK_CONTROL or VK_LCONTROL or VK_RCONTROL,
        VK_MENU => vk is VK_MENU or 0xA4 or 0xA5,   // L/R Alt
        VK_SHIFT => vk is VK_SHIFT or 0xA0 or 0xA1, // L/R Shift
        VK_LWIN => vk is VK_LWIN or VK_RWIN,
        _ => vk == (uint)configured,
    };

    private static bool IsModifier(uint vk) =>
        vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LWIN or VK_RWIN or (>= 0xA0 and <= 0xA5);

    /// <summary>Whether a single reveal key is a modifier (it may begin a chord, so it is never swallowed).</summary>
    private static bool IsModifierReveal(int reveal) => reveal is VK_CONTROL or VK_MENU or VK_SHIFT or VK_LWIN;

    private static uint CurrentModifiersMask()
    {
        uint m = 0;
        if (IsKeyDown(VK_MENU)) m |= ModAlt;
        if (IsKeyDown(VK_CONTROL) || IsKeyDown(VK_LCONTROL) || IsKeyDown(VK_RCONTROL)) m |= ModCtrl;
        if (IsKeyDown(VK_SHIFT)) m |= ModShift;
        if (IsKeyDown(VK_LWIN) || IsKeyDown(VK_RWIN)) m |= ModWin;
        return m;
    }

    /// <summary>
    /// A lone tap of a modifier has a meaning of its own (Alt opens the menu bar, Win the Start menu, Shift/Ctrl toggle
    /// a Chinese IME). Pressing a no-op key while it is down turns the release into a chord so none of them fire.
    /// Never injected into terminals: Windows Terminal and others clear the active text selection on any keypress (including 0xE8).
    /// </summary>
    private static void MaskModifierIfSafe(IntPtr fg)
    {
        if (fg != IntPtr.Zero && ClipboardCaptureStrategy.IsTerminalWindow(fg, GetWindowProcessName(fg))) return;
        Task.Run(InputSender.SendMaskKey);
    }

    private static bool IsSingleRevealHeld(int revealVk) => revealVk switch
    {
        VK_CONTROL => IsKeyDown(VK_CONTROL) || IsKeyDown(VK_LCONTROL) || IsKeyDown(VK_RCONTROL),
        VK_MENU => IsKeyDown(VK_MENU),
        VK_SHIFT => IsKeyDown(VK_SHIFT),
        VK_LWIN => IsKeyDown(VK_LWIN) || IsKeyDown(VK_RWIN),
        _ => IsKeyDown(revealVk),
    };

    private RecentMouseSelection? ActiveSingleKeySelection(AppConfig cfg, out IntPtr foreground)
    {
        foreground = IntPtr.Zero;
        if (!cfg.Enabled || _panels.SuppressCapture) return null;
        var recent = Volatile.Read(ref _lastMouseSel);
        if (recent == null || !recent.Triggered) return null;
        if (Environment.TickCount64 - recent.Ticks > SingleKeyWindowMs) return null;
        IntPtr fg = GetForegroundWindow();
        if (!IsEligibleSource(fg, cfg, out _)) return null;
        foreground = fg;
        return recent;
    }

    // ------------------------------------------------------------------ hook callbacks

    private void MarkRevealDirtyIfHeld(AppConfig cfg)
    {
        Volatile.Write(ref _tapDownTicks, 0);
        var binding = ParseRevealBinding(cfg.ShowKey);
        if (!binding.IsChord && IsSingleRevealHeld(binding.Vk)) _revealHeldDirty = true;
    }

    private void OnMouse(int msg, int x, int y)
    {
        long now = Environment.TickCount64;
        var cfg = _store.Current;
        if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
            MarkRevealDirtyIfHeld(cfg); // modifier + click is never a lone tap, and auto-repeat must not re-arm it

        switch (msg)
        {
            case WM_LBUTTONDOWN:
                if (_popupVisible && _popupRect.Contains(x, y)) { _downInPopup = true; return; }
                _downInPopup = false;
                _multiDown = now - _downTicks <= GetDoubleClickTime() && Dist(_downX, _downY, x, y) <= DoubleClickSlopPx;
                _chainDown = _multiDown && _lastUpTriggered;
                if (_popupVisible && !_chainDown) RequestHide();
                NotifyOutsideClick(x, y);
                _downX = x; _downY = y; _downTicks = now;
                _downClipSeq = GetClipboardSequenceNumber();
                Interlocked.Increment(ref _seq);
                break;

            case WM_RBUTTONDOWN:
            case WM_MBUTTONDOWN:
                if (_popupVisible && !_popupRect.Contains(x, y)) RequestHide();
                NotifyOutsideClick(x, y);
                _chainDown = false;
                _lastUpTriggered = false;
                Interlocked.Increment(ref _seq);
                break;

            case WM_LBUTTONUP:
            {
                if (_downInPopup) { _downInPopup = false; return; }
                bool recentDown = now - _downTicks < 10_000;
                bool drag = recentDown && Dist(_downX, _downY, x, y) >= DragThresholdPx;
                bool dbl = _multiDown && !drag;
                bool shift = !drag && IsKeyDown(VK_SHIFT);
                bool chain = _chainDown;
                _chainDown = false;
                _lastUpTriggered = false;
                if (!drag && !dbl && !shift)
                {
                    if (chain && _popupVisible) RequestHide();
                    return;
                }
                if (_panels.ContainsPoint(x, y)) return;

                bool triggered = (drag && cfg.TriggerOnDrag)
                    || (dbl && cfg.TriggerOnDoubleClick)
                    || (shift && cfg.TriggerOnShiftClick);
                (int X, int Y)? start = drag ? (_downX, _downY) : null;
                IntPtr fg = GetForegroundWindow();
                var sel = new RecentMouseSelection(fg, x, y, start, _downClipSeq, now, triggered);

                // Support holding a single modifier ShowKey (e.g. holding Ctrl/Alt while dragging/double-clicking).
                if (triggered && cfg.Enabled && !_panels.SuppressCapture)
                {
                    var binding = ParseRevealBinding(cfg.ShowKey);
                    if (!binding.IsChord && IsModifierReveal(binding.Vk) && IsSingleRevealHeld(binding.Vk))
                    {
                        uint otherMods = CurrentModifiersMask() & ~ModifierBitOf(binding.Vk);
                        if (otherMods == 0)
                        {
                            _revealHeldDirty = true; // releasing the held key must not trigger a second popup
                            _lastUpTriggered = true;
                            Volatile.Write(ref _lastMouseSel, sel with { Triggered = false });
                            MaskModifierIfSafe(fg);
                            TriggerCapture(IntPtr.Zero, releaseVk: 0, cfg, singleKeySelection: sel, waitBeforeCaptureMs: 50, update: chain);
                            break;
                        }
                    }
                }
                // Record metadata only — never touch UIA, clipboard or keys until the user presses ShowKey.
                Volatile.Write(ref _lastMouseSel, sel);
                if (chain && _popupVisible) RequestHide();
                break;
            }

            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
                if (_popupVisible) RequestHide();
                break;
        }
    }

    /// <summary>
    /// Hook filter:
    /// - Chord ShowKey (e.g. Alt+Q, Ctrl+Alt+P): swallowed only when enabled and foreground is an eligible app
    ///   (excluded apps / paused PopBar receive the key untouched).
    /// - Non-modifier single ShowKey (e.g. F8, CapsLock): swallowed only during the 4s window after a mouse selection.
    /// - Modifier single ShowKey (e.g. Alt): never swallowed (masked on press instead when a selection waits).
    /// </summary>
    private bool SwallowKey(uint vk, bool down)
    {
        if (!down)
        {
            if (_swallowingChord && vk == (uint)_swallowChordVk)
            {
                _swallowingChord = false;
                _swallowChordVk = 0;
                return true;
            }
            if (_swallowingSingle)
            {
                _swallowingSingle = false;
                return true;
            }
            return false;
        }

        var cfg = _store.Current;
        var binding = ParseRevealBinding(cfg.ShowKey);
        if (binding.IsChord)
        {
            if (vk != (uint)binding.Vk) return false;
            if (_swallowingChord && _swallowChordVk == binding.Vk) return true; // swallow auto-repeat without re-triggering
            if (!cfg.Enabled || _panels.SuppressCapture) return false;
            if (CurrentModifiersMask() != binding.Modifiers) return false;
            IntPtr source = GetForegroundWindow();
            if (!IsEligibleSource(source, cfg, out _)) return false;

            _swallowingChord = true;
            _swallowChordVk = binding.Vk;
            // Swallowing the key leaves Alt/Win looking like a lone tap on release; mask it outside terminals so menus stay shut.
            if ((binding.Modifiers & (ModAlt | ModWin)) != 0) MaskModifierIfSafe(source);
            TriggerCapture(source, binding.Vk, cfg, singleKeySelection: null);
            return true;
        }

        if (IsModifierReveal(binding.Vk) || !IsSingleRevealKey(vk, binding.Vk)) return false;
        // Never swallow a chord like Ctrl+Insert or Shift+F8 when the binding is a bare single key.
        if (CurrentModifiersMask() != 0) return false;
        if (Volatile.Read(ref _tapDownTicks) == 0)
            _swallowingSingle = ActiveSingleKeySelection(cfg, out _) != null;
        return _swallowingSingle;
    }

    private static uint ModifierBitOf(int revealVk) => revealVk switch
    {
        VK_MENU => ModAlt,
        VK_CONTROL => ModCtrl,
        VK_SHIFT => ModShift,
        VK_LWIN => ModWin,
        _ => 0,
    };

    private void OnKey(uint vk)
    {
        if (_swallowingChord && vk == (uint)_swallowChordVk) return;

        var cfg = _store.Current;
        var binding = ParseRevealBinding(cfg.ShowKey);
        if (!binding.IsChord && IsSingleRevealKey(vk, binding.Vk))
        {
            if (_revealHeldDirty) return; // auto-repeat after click/chord while held: never re-arm tap
            // Ignore when another modifier is already held (e.g. pressing Ctrl then Alt for Ctrl+Alt+A).
            uint otherMods = CurrentModifiersMask() & ~ModifierBitOf(binding.Vk);
            if (otherMods == 0)
            {
                // auto-repeat while held sends more key-downs: the tap is timed from the first
                if (Volatile.Read(ref _tapDownTicks) == 0)
                {
                    Volatile.Write(ref _tapDownTicks, Environment.TickCount64);
                    if (IsModifierReveal(binding.Vk) && ActiveSingleKeySelection(cfg, out var fg) != null)
                        MaskModifierIfSafe(fg);
                }
                return;
            }
        }

        MarkRevealDirtyIfHeld(cfg);
        if (IsModifier(vk)) return;
        if (_popupVisible) RequestHide();
        Interlocked.Increment(ref _seq);
    }

    /// <summary>Single-key reveal released after a clean tap: capture the selection and show the bar.</summary>
    private void OnKeyUp(uint vk)
    {
        var cfg = _store.Current;
        var binding = ParseRevealBinding(cfg.ShowKey);
        if (binding.IsChord || !IsSingleRevealKey(vk, binding.Vk)) return;
        bool wasDirty = _revealHeldDirty;
        _revealHeldDirty = false;
        long down = Interlocked.Exchange(ref _tapDownTicks, 0);
        if (wasDirty || down == 0 || Environment.TickCount64 - down > TapMaxMs) return;
        var recent = ActiveSingleKeySelection(cfg, out var fg);
        if (recent == null) return;
        // Consume the pending single-key trigger so another tap doesn't re-show & flicker the same selection.
        Volatile.Write(ref _lastMouseSel, recent with { Triggered = false });
        TriggerCapture(fg, releaseVk: 0, cfg, singleKeySelection: recent);
    }

    private static int Dist(int x1, int y1, int x2, int y2) => Math.Max(Math.Abs(x1 - x2), Math.Abs(y1 - y2));

    private void RequestHide()
    {
        _popupVisible = false;
        _ui.InvokeAsync(_popup.HideNow, DispatcherPriority.Send);
    }

    private void NotifyOutsideClick(int x, int y) => _ui.InvokeAsync(() => _panels.OnOutsideClick(x, y));

    // ------------------------------------------------------------------ worker

    private void TriggerCapture(IntPtr source, int releaseVk, AppConfig cfg, RecentMouseSelection? singleKeySelection, int waitBeforeCaptureMs = 0, bool update = false)
    {
        int seq = Interlocked.Increment(ref _seq);
        int x, y;
        if (singleKeySelection != null)
        {
            x = singleKeySelection.X;
            y = singleKeySelection.Y;
        }
        else
        {
            GetCursorPos(out var pt);
            x = pt.X;
            y = pt.Y;
        }
        Enqueue(() => RunCaptureJob(seq, source, x, y, releaseVk, cfg, singleKeySelection, waitBeforeCaptureMs, update));
    }

    private void RunCaptureJob(int seq, IntPtr source, int x, int y, int releaseVk, AppConfig cfg, RecentMouseSelection? singleKeySelection, int waitBeforeCaptureMs, bool update)
    {
        if (CaptureJob(seq, source, x, y, releaseVk, cfg, singleKeySelection, waitBeforeCaptureMs, update) || !update) return;
        // A chain click that collapsed the selection must not leave the bar up with stale text; wait out double-click time first.
        _ = Task.Run(async () =>
        {
            await Task.Delay((int)GetDoubleClickTime());
            if (seq == Volatile.Read(ref _seq) && _popupVisible) RequestHide();
        });
    }

    private bool CaptureJob(int seq, IntPtr source, int x, int y, int releaseVk, AppConfig cfg, RecentMouseSelection? singleKeySelection, int waitBeforeCaptureMs, bool update)
    {
        if (waitBeforeCaptureMs > 0) Thread.Sleep(waitBeforeCaptureMs);
        if (seq != Volatile.Read(ref _seq)) return false;

        IntPtr fg = GetForegroundWindow();
        if (source == IntPtr.Zero) source = fg;
        else if (fg != source) return false;
        if (!IsEligibleSource(source, cfg, out var proc)) return false;

        var recent = singleKeySelection ?? Volatile.Read(ref _lastMouseSel);
        bool recentMatch = recent != null && Environment.TickCount64 - recent.Ticks <= RecentMouseWindowMs;
        (int X, int Y)? start = singleKeySelection != null
            ? singleKeySelection.Start
            : (recentMatch && Dist(recent!.X, recent.Y, x, y) <= 120 ? recent.Start : null);

        // Terminals always get safe Ctrl+Insert (/ Ctrl+Shift+C) capture on explicit key trigger;
        // regular apps respect the user's clipboard fallback off setting.
        bool allowClipboard = !cfg.ClipboardFallbackOff || ClipboardCaptureStrategy.IsTerminalWindow(source, proc);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = _capture.CaptureDetailed(
            x, y, allowClipboard, cfg.NoClipboardApps, start,
            explicitHotkey: true, hotkeyReleaseVk: releaseVk,
            isCancelled: () => seq != Volatile.Read(ref _seq) || GetForegroundWindow() != source);
        if (seq != Volatile.Read(ref _seq) || GetForegroundWindow() != source) return false;

        var captured = result.Text;
        var method = result.Method;
        // Terminals with "copy on select" (PuTTY, Windows Terminal, VS Code) already placed the selection on the
        // clipboard on mouse-up and cleared it, so Ctrl+Insert / Ctrl+Shift+C won't bump the sequence number again.
        if (captured == null && result.IsTerminal && recentMatch && GetClipboardSequenceNumber() != recent!.ClipSeqAtDown)
        {
            var clipText = ClipboardBackup.GetText();
            if (!string.IsNullOrWhiteSpace(clipText))
            {
                captured = new CapturedText(clipText);
                method = CaptureMethod.Clipboard;
            }
        }
        if (captured == null)
        {
            Log.Info($"capture empty from {proc} (terminal={result.IsTerminal}, settled={result.Settled}, method={result.Method}) in {sw.ElapsedMilliseconds}ms");
            return false;
        }
        return PresentCaptured(seq, source, proc, x, y, start, captured, method, sw.ElapsedMilliseconds, cfg, result.IsTerminal, update);
    }

    private static bool IsEligibleSource(IntPtr source, AppConfig cfg, out string proc)
    {
        proc = "";
        if (source == IntPtr.Zero) return false;
        // Never treat our own windows (settings, panels, plugin overlays) as a selection source.
        GetWindowThreadProcessId(source, out uint srcPid);
        if (srcPid == (uint)Environment.ProcessId) return false;
        string procName = GetWindowProcessName(source);
        proc = procName;
        if (cfg.ExcludedApps.Count > 0
            && cfg.ExcludedApps.Any(p => string.Equals(p.Trim(), procName, StringComparison.OrdinalIgnoreCase)))
            return false;
        return true;
    }

    private bool PresentCaptured(int seq, IntPtr source, string proc, int x, int y, (int X, int Y)? start,
        CapturedText captured, CaptureMethod method, long elapsedMs, AppConfig cfg, bool isTerminal, bool update)
    {
        var text = captured.Text;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Length > cfg.MaxTextLength) return false;

        var sel = new Selection(text, source, x, y)
        {
            Bounds = captured.Bounds,
            StartX = start?.X,
            StartY = start?.Y,
            LineHeight = captured.Bounds == null ? CaretProbe.LineHeight(source) : null,
        };
        var actions = ResolveActions(sel, cfg, isTerminal);
        if (actions.Count == 0) return false;
        Log.Info($"captured {text.Length} chars via {method} from {proc} in {elapsedMs}ms"
            + (sel.Bounds is { } b ? $", text at {b.Left},{b.Top} {b.Width}x{b.Height}" : sel.LineHeight is { } lh ? $", line {lh}px" : ""));

        _ui.InvokeAsync(() =>
        {
            if (seq != Volatile.Read(ref _seq)) return;
            try { if (update) _popup.UpdateFor(sel, actions, cfg); else _popup.ShowFor(sel, actions, cfg); }
            catch (Exception ex) { Log.Error("popup show failed", ex); } // InvokeAsync would swallow it otherwise
        }, DispatcherPriority.Send);
        return true;
    }

    /// <summary>Config actions that apply to this selection (built-in matchers + plugin predicates).</summary>
    private List<ActionDefinition> ResolveActions(Selection sel, AppConfig cfg, bool isTerminal)
    {
        SelectionContext? ctx = null;
        bool? canPaste = null;
        var result = new List<ActionDefinition>();
        foreach (var a in cfg.Actions)
        {
            if (!a.Enabled) continue;
            // Paste only makes sense with text on the clipboard and an editable non-terminal field under the selection.
            if (a.Type == ActionTypes.Paste
                && (isTerminal || !(canPaste ??= IsClipboardFormatAvailable(CF_UNICODETEXT) && _editable.IsEditable(sel.SourceWindow))))
                continue;
            if (a.IsPlugin)
            {
                ctx ??= sel.ToContext();
                if (_plugins.IsApplicable(a, ctx, cfg)) result.Add(a);
            }
            else if (Matchers.Matches(a, sel.Text)) result.Add(a);
        }
        return result;
    }

    /// <summary>Show the bar for text that did not come from a mouse selection (e.g. OCR). Any thread.</summary>
    public void ShowExternal(SelectionContext ctx)
    {
        var cfg = _store.Current;
        var sel = Selection.FromContext(ctx);
        var actions = ResolveActions(sel, cfg, isTerminal: false);
        if (actions.Count == 0) return;
        Interlocked.Increment(ref _seq);
        _ui.InvokeAsync(() => _popup.ShowFor(sel, actions, cfg), DispatcherPriority.Send);
    }

    public void Dispose()
    {
        _hook.Dispose();
        _jobs.CompleteAdding();
    }
}
