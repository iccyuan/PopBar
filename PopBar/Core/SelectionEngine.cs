using System.Collections.Concurrent;
using System.Windows.Threading;
using PopBar.Actions;
using PopBar.Config;
using PopBar.Plugins;
using PopBar.Sdk;
using static PopBar.Native.NativeMethods;

namespace PopBar.Core;

/// <summary>
/// Decides when a selection happened (drag / double click / shift click), captures the text on a worker
/// thread and asks the popup to show. Also hides the popup on outside clicks, wheel and key presses.
/// </summary>
internal sealed class SelectionEngine : IDisposable
{
    // Physical pixels. 5 was ~3 DIP at 150 %: a hand tremor during a double-click counted as a drag-select.
    private const int DragThresholdPx = 10;
    private const int DoubleClickSlopPx = 4;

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
    private bool _downIBeam;
    /// <summary>
    /// This press is part of a multi-click (double, triple...). Judged like Windows does for the apps themselves:
    /// press-to-press within the double-click time and slop. Judging on release-to-release drifted from the app's
    /// view for slow clicks, so we would hide a bar the app had just extended to a line.
    /// </summary>
    private bool _multiDown;
    /// <summary>This press continues a click chain whose previous release started a capture: keep the bar, update in place.</summary>
    private bool _chainDown;
    /// <summary>The last left-button release started a capture (its bar may still be on its way to the screen).</summary>
    private bool _lastUpTriggered;
    private int _seq;                 // bumped on any event that invalidates a pending capture

    /// <summary>Recent mouse selection metadata used by the global capture hotkey (placement + terminal copy-on-select fallback).</summary>
    private sealed record RecentMouseSelection(IntPtr Window, int X, int Y, (int X, int Y)? Start, uint ClipSeqAtDown, long Ticks);
    private RecentMouseSelection? _lastMouseSel;
    private const int RecentMouseWindowMs = 6000;

    /// <summary>Non-modifier VK of an in-flight global trigger hotkey; suppresses its auto-repeat from cancelling the capture.</summary>
    private int _hotkeyActiveVk;
    private long _hotkeyActiveTicks;
    private const int HotkeyRepeatGuardMs = 1500;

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

    // ------------------------------------------------------------------ hook callbacks

    private void OnMouse(int msg, int x, int y)
    {
        long now = Environment.TickCount64;
        if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
        {
            Volatile.Write(ref _tapDownTicks, 0); // Shift+click is not a tap
            // Selecting with the reveal modifier held: a click does not stop its release from counting as a lone tap
            // (menu bar, Start menu, IME switch), so mask it here too.
            var c = _store.Current;
            int reveal = RevealKeyVk(c.ShowKey);
            if (c.ShowMode == "key" && IsModifierReveal(reveal) && IsRevealHeld(reveal)) MaskModifier();
        }
        switch (msg)
        {
            case WM_LBUTTONDOWN:
                if (_popupVisible && _popupRect.Contains(x, y)) { _downInPopup = true; return; }
                _downInPopup = false;
                Volatile.Write(ref _pending, null);
                Volatile.Write(ref _pendingDeferred, null);
                _multiDown = now - _downTicks <= GetDoubleClickTime() && Dist(_downX, _downY, x, y) <= DoubleClickSlopPx;
                // Chain is judged by the release that triggered, not by visibility: a fast third click often lands
                // before the bar from the double click is on screen, and must still count as the same gesture.
                _chainDown = _multiDown && _lastUpTriggered;
                if (_popupVisible && !_chainDown) RequestHide();
                NotifyOutsideClick(x, y);
                _downX = x; _downY = y; _downTicks = now;
                _downClipSeq = GetClipboardSequenceNumber();
                _downIBeam = IsIBeamCursor();
                Interlocked.Increment(ref _seq);
                break;

            case WM_RBUTTONDOWN:
            case WM_MBUTTONDOWN:
                if (_popupVisible && !_popupRect.Contains(x, y)) RequestHide();
                NotifyOutsideClick(x, y);
                Volatile.Write(ref _pendingDeferred, null);
                Interlocked.Increment(ref _seq);
                break;

            case WM_LBUTTONUP:
            {
                if (_downInPopup) { _downInPopup = false; return; }
                var cfg = _store.Current;
                bool recentDown = now - _downTicks < 10_000;
                bool drag = recentDown && Dist(_downX, _downY, x, y) >= DragThresholdPx;
                bool dbl = _multiDown && !drag;
                bool shift = !drag && IsKeyDown(VK_SHIFT);
                bool chain = _chainDown;
                _chainDown = false;
                _lastUpTriggered = false;
                (int X, int Y)? start = drag ? (_downX, _downY) : null;
                if ((drag || dbl || shift) && !_panels.ContainsPoint(x, y))
                    Volatile.Write(ref _lastMouseSel, new RecentMouseSelection(GetForegroundWindow(), x, y, start, _downClipSeq, now));

                bool trigger = cfg.Enabled && !_panels.SuppressCapture
                    && ((drag && cfg.TriggerOnDrag) || (dbl && cfg.TriggerOnDoubleClick) || (shift && cfg.TriggerOnShiftClick))
                    && !_panels.ContainsPoint(x, y); // selecting inside one of our own panels
                if (!trigger)
                {
                    if (chain && _popupVisible) RequestHide(); // the kept bar has nothing to update to
                    return;
                }

                _lastUpTriggered = true;
                int seq = Volatile.Read(ref _seq);
                bool ibeam = _downIBeam || IsIBeamCursor();
                Enqueue(() => CaptureJob(seq, x, y, start, dbl, shift, ibeam, now, cfg, chain));
                break;
            }

            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
                if (_popupVisible) RequestHide();
                break;
        }
    }

    // --- "press a key to show" mode: the last captured selection waits here for the reveal key ---
    // Written by the capture thread, taken by the hook thread: one immutable record swapped atomically, so the hook can
    // never pair one selection's text with another's actions.
    private sealed record PendingShow(Selection Selection, List<ActionDefinition> Actions, long Ticks);
    /// <summary>
    /// When non-intrusive strategies could not read the selection in "key" mode, clipboard fallback is deferred until
    /// the user actually taps the reveal key - avoiding unsolicited Ctrl+C and clipboard churn during normal copies.
    /// </summary>
    private sealed record PendingDeferred(int Seq, IntPtr SourceWindow, int X, int Y, (int X, int Y)? Start, AppConfig Config, long Ticks);
    private PendingShow? _pending;
    private PendingDeferred? _pendingDeferred;
    private const int PendingWindowMs = 4000;

    /// <summary>Virtual key for a configured reveal key: "ctrl"/"alt"/"shift"/"win" or any WPF Key name (e.g. "F8", "CapsLock").</summary>
    public static int RevealKeyVk(string? key)
    {
        switch ((key ?? "alt").ToLowerInvariant())
        {
            case "ctrl": return VK_CONTROL;
            case "alt": return VK_MENU;
            case "shift": return VK_SHIFT;
            case "win": return VK_LWIN;
        }
        return Enum.TryParse<System.Windows.Input.Key>(key, true, out var k) && IsAllowedRevealKey(k) ? System.Windows.Input.KeyInterop.VirtualKeyFromKey(k) : VK_MENU;
    }

    /// <summary>
    /// Keys that may reveal the bar. It is tapped alone, so it must do nothing while typing: the modifiers, F-keys and
    /// the lock / toggle keys (whose own effect is held back while a bar waits, see <see cref="SwallowKey"/>). Letters,
    /// digits, Space, Enter, arrows... would eat input; anything else in a config falls back to Alt.
    /// </summary>
    public static bool IsAllowedRevealKey(System.Windows.Input.Key k) => k is
        System.Windows.Input.Key.LeftCtrl or System.Windows.Input.Key.RightCtrl or System.Windows.Input.Key.LeftAlt or System.Windows.Input.Key.RightAlt
        or System.Windows.Input.Key.LeftShift or System.Windows.Input.Key.RightShift or System.Windows.Input.Key.LWin or System.Windows.Input.Key.RWin
        or (>= System.Windows.Input.Key.F1 and <= System.Windows.Input.Key.F24)
        or System.Windows.Input.Key.CapsLock or System.Windows.Input.Key.Scroll or System.Windows.Input.Key.Pause or System.Windows.Input.Key.Insert or System.Windows.Input.Key.Apps;

    private static bool IsRevealKey(uint vk, int configured) => configured switch
    {
        VK_CONTROL => vk is VK_CONTROL or 0xA2 or 0xA3,   // L/R Ctrl
        VK_MENU => vk is VK_MENU or 0xA4 or 0xA5,         // L/R Alt
        VK_SHIFT => vk is VK_SHIFT or 0xA0 or 0xA1,       // L/R Shift
        VK_LWIN => vk is VK_LWIN or VK_RWIN,
        _ => vk == (uint)configured,
    };

    private static bool IsModifier(uint vk) =>
        vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LWIN or VK_RWIN or (>= 0xA0 and <= 0xA5);

    /// <summary>Whether a configured reveal key is one of the modifiers (it may begin a chord, so it is never swallowed).</summary>
    private static bool IsModifierReveal(int reveal) => reveal is VK_CONTROL or VK_MENU or VK_SHIFT or VK_LWIN;

    /// <summary>The reveal key is physically down (either Win key for "win").</summary>
    private static bool IsRevealHeld(int reveal) => IsKeyDown(reveal) || (reveal == VK_LWIN && IsKeyDown(VK_RWIN));

    private bool PendingAlive()
    {
        long now = Environment.TickCount64;
        return (Volatile.Read(ref _pending) is { } p && now - p.Ticks <= PendingWindowMs)
            || (Volatile.Read(ref _pendingDeferred) is { } d && now - d.Ticks <= PendingWindowMs);
    }

    /// <summary>
    /// When the reveal key went down for a tap that may reveal the pending bar; 0 = no tap in progress. Any other key
    /// or a mouse button in between cancels it, so a chord (Ctrl+C, Shift+A, Shift+→) never reveals.
    /// </summary>
    private long _tapDownTicks;
    /// <summary>A press held longer than this is not a tap.</summary>
    private const int TapMaxMs = 600;
    /// <summary>The non-modifier reveal key's current press is being kept from the app (so is its release).</summary>
    private bool _swallowing;

    /// <summary>
    /// A lone tap of a modifier has a meaning of its own: Alt opens the menu bar, Win the Start menu, Shift / Ctrl switch
    /// a Chinese IME between 中 / 英. A no-op key pressed while it is down makes the release a chord, which none of them
    /// act on. Sent off the hook callback, still long before a human releases the key.
    /// </summary>
    private static void MaskModifier() => Task.Run(InputSender.SendMaskKey);

    /// <summary>
    /// Hook filter: a non-modifier reveal key (F8, CapsLock, Insert...) pressed while a bar waits for it is kept from
    /// the app, so the tap only reveals - no Caps Lock toggle, no F-key command, no overwrite mode. Any other time it
    /// passes through. Modifiers always pass (they are masked instead, see <see cref="MaskModifier"/>).
    /// </summary>
    private bool SwallowKey(uint vk, bool down)
    {
        var cfg = _store.Current;
        int reveal = RevealKeyVk(cfg.ShowKey);
        if (cfg.ShowMode != "key" || IsModifierReveal(reveal) || !IsRevealKey(vk, reveal)) return false;
        if (down)
        {
            // auto-repeat: decided by the first key-down of the press
            if (Volatile.Read(ref _tapDownTicks) == 0) _swallowing = PendingAlive();
            return _swallowing;
        }
        bool swallowed = _swallowing;
        _swallowing = false;
        return swallowed;
    }

    private void OnKey(uint vk)
    {
        int activeHotkey = Volatile.Read(ref _hotkeyActiveVk);
        if (activeHotkey != 0 && vk == (uint)activeHotkey
            && Environment.TickCount64 - Volatile.Read(ref _hotkeyActiveTicks) <= HotkeyRepeatGuardMs)
            return; // auto-repeat of the trigger hotkey while the user is releasing it

        var cfg = _store.Current;
        int reveal = RevealKeyVk(cfg.ShowKey);
        if (cfg.ShowMode == "key" && IsRevealKey(vk, reveal))
        {
            // auto-repeat while held sends more key-downs: the tap is timed from the first
            if (Volatile.Read(ref _tapDownTicks) == 0)
            {
                Volatile.Write(ref _tapDownTicks, Environment.TickCount64);
                if (IsModifierReveal(reveal) && PendingAlive()) MaskModifier();
            }
            return; // the reveal key never dismisses the bar it may be about to reveal
        }
        Volatile.Write(ref _tapDownTicks, 0);
        // Bare modifiers never dismiss: holding Ctrl auto-repeats key-downs, which would hide the bar
        // right after a Ctrl+double-click shows it.
        if (IsModifier(vk)) return;
        Volatile.Write(ref _pending, null);
        Volatile.Write(ref _pendingDeferred, null);
        if (_popupVisible) RequestHide();
        Interlocked.Increment(ref _seq);
    }

    /// <summary>The reveal key released after a clean tap: show the bar waiting for it.</summary>
    private void OnKeyUp(uint vk)
    {
        int activeHotkey = Volatile.Read(ref _hotkeyActiveVk);
        if (activeHotkey != 0 && vk == (uint)activeHotkey)
        {
            Volatile.Write(ref _hotkeyActiveVk, 0);
            return;
        }
        var cfg = _store.Current;
        if (cfg.ShowMode != "key" || !IsRevealKey(vk, RevealKeyVk(cfg.ShowKey))) return;
        long down = Interlocked.Exchange(ref _tapDownTicks, 0);
        if (down == 0 || Environment.TickCount64 - down > TapMaxMs) return;
        long now = Environment.TickCount64;
        if (Interlocked.Exchange(ref _pending, null) is { } p && now - p.Ticks <= PendingWindowMs)
        {
            Volatile.Write(ref _pendingDeferred, null);
            _ui.InvokeAsync(() =>
            {
                try { _popup.ShowFor(p.Selection, p.Actions, cfg); }
                catch (Exception ex) { Log.Error("popup show failed", ex); }
            }, DispatcherPriority.Send);
            return;
        }
        if (Interlocked.Exchange(ref _pendingDeferred, null) is { } d && now - d.Ticks <= PendingWindowMs)
            Enqueue(() => DeferredClipboardCaptureJob(d));
    }

    private static int Dist(int x1, int y1, int x2, int y2) => Math.Max(Math.Abs(x1 - x2), Math.Abs(y1 - y2));

    private void RequestHide()
    {
        _popupVisible = false;
        _ui.InvokeAsync(_popup.HideNow, DispatcherPriority.Send);
    }

    private void NotifyOutsideClick(int x, int y) => _ui.InvokeAsync(() => _panels.OnOutsideClick(x, y));

    // ------------------------------------------------------------------ worker

    private void CaptureJob(int seq, int x, int y, (int X, int Y)? start, bool dbl, bool shift, bool ibeam, long upTicks, AppConfig cfg, bool update = false)
    {
        if (CaptureAndShow(seq, x, y, start, dbl, shift, ibeam, upTicks, cfg, update) || !update) return;
        // A chain click that selected nothing (many apps restart the count after a triple click, collapsing the
        // selection) must not leave the bar up with stale text. But hiding at once makes the bar flicker when the
        // next click of the chain selects again, so wait out the double-click window first; any further click
        // bumps _seq and either updates the bar or hides it itself.
        _ = Task.Run(async () =>
        {
            await Task.Delay((int)GetDoubleClickTime());
            if (seq == Volatile.Read(ref _seq) && _popupVisible) RequestHide();
        });
    }

    /// <summary>False when nothing was shown (no text, no actions, superseded...).</summary>
    private bool CaptureAndShow(int seq, int x, int y, (int X, int Y)? start, bool dbl, bool shift, bool ibeam, long upTicks, AppConfig cfg, bool update)
    {
        long wait = upTicks + cfg.ShowDelayMs - Environment.TickCount64;
        if (wait > 0) Thread.Sleep((int)wait);
        if (seq != Volatile.Read(ref _seq)) return false;

        IntPtr source = GetForegroundWindow();
        if (!IsEligibleSource(source, cfg, out var proc)) return false;

        // Stay completely out of the way during mouse selection in terminals (avoids breaking right-click copy,
        // Ctrl+Shift+C, copy-on-select and Alt shortcuts); the user invokes PopBar via the global trigger hotkey.
        if (ClipboardCaptureStrategy.IsTerminalWindow(source, proc)) return false;

        bool keyModeWaiting = cfg.ShowMode == "key" && !IsRevealHeld(RevealKeyVk(cfg.ShowKey));
        bool wantClipboard = !cfg.ClipboardFallbackOff && (cfg.ClipboardFallbackAlways || dbl || shift || ibeam || IsIBeamCursor());
        // In "key" mode, defer clipboard fallback until the user actually taps the reveal key.
        bool allowClipboardNow = wantClipboard && !keyModeWaiting;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = _capture.CaptureDetailed(
            x, y, allowClipboardNow, cfg.NoClipboardApps, start,
            isCancelled: () => seq != Volatile.Read(ref _seq));
        if (seq != Volatile.Read(ref _seq)) return false;
        if (result.IsTerminal) return false; // embedded IDE terminal: require explicit hotkey

        var captured = result.Text;
        if (captured == null || string.IsNullOrWhiteSpace(captured.Text))
        {
            if (keyModeWaiting && wantClipboard && !result.Settled
                && !ClipboardCaptureStrategy.IsTerminal(source, proc, cfg.NoClipboardApps))
            {
                Volatile.Write(ref _pendingDeferred, new PendingDeferred(seq, source, x, y, start, cfg, Environment.TickCount64));
                if (update && _popupVisible) RequestHide();
                return true;
            }
            return false;
        }

        return PresentCaptured(seq, source, proc, x, y, start, captured, result.Method, sw.ElapsedMilliseconds, cfg, keyModeWaiting, update);
    }

    /// <summary>Runs clipboard fallback for a "key" mode selection only after the user explicitly tapped the reveal key.</summary>
    private void DeferredClipboardCaptureJob(PendingDeferred d)
    {
        if (d.Seq != Volatile.Read(ref _seq)) return;
        IntPtr source = GetForegroundWindow();
        if (source != d.SourceWindow || !IsEligibleSource(source, d.Config, out var proc)) return;
        if (ClipboardCaptureStrategy.IsTerminal(source, proc, d.Config.NoClipboardApps)) return;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = _capture.CaptureDetailed(
            d.X, d.Y, allowClipboard: true, d.Config.NoClipboardApps, d.Start,
            isCancelled: () => d.Seq != Volatile.Read(ref _seq));
        if (d.Seq != Volatile.Read(ref _seq) || result.IsTerminal || result.Text == null) return;
        PresentCaptured(d.Seq, source, proc, d.X, d.Y, d.Start, result.Text, result.Method, sw.ElapsedMilliseconds, d.Config, keyModeWaiting: false, update: false);
    }

    /// <summary>
    /// Triggered by the global capture hotkey (e.g. Ctrl+Alt+P): captures the current selection in any app —
    /// including terminals, embedded IDE terminals (via safe Ctrl+Insert / Ctrl+Shift+C / copy-on-select fallback)
    /// and keyboard selections — and shows the bar immediately.
    /// </summary>
    public void TriggerByHotkey()
    {
        var cfg = _store.Current;
        if (!cfg.Enabled || _panels.SuppressCapture) return;
        int hotkeyVk = HotkeyManager.TryParse(cfg.TriggerHotkey, out _, out uint vk) ? (int)vk : 0;
        if (hotkeyVk != 0)
        {
            Volatile.Write(ref _hotkeyActiveTicks, Environment.TickCount64);
            Volatile.Write(ref _hotkeyActiveVk, hotkeyVk);
        }
        Volatile.Write(ref _pending, null);
        Volatile.Write(ref _pendingDeferred, null);
        int seq = Interlocked.Increment(ref _seq);
        IntPtr source = GetForegroundWindow();
        GetCursorPos(out var pt);
        Enqueue(() => HotkeyCaptureJob(seq, source, pt.X, pt.Y, hotkeyVk, cfg));
    }

    private void HotkeyCaptureJob(int seq, IntPtr source, int x, int y, int hotkeyVk, AppConfig cfg)
    {
        if (seq != Volatile.Read(ref _seq)) return;
        if (!IsEligibleSource(source, cfg, out var proc)) return;

        var recent = Volatile.Read(ref _lastMouseSel);
        bool recentMatch = recent != null && recent.Window == source
            && Environment.TickCount64 - recent.Ticks <= RecentMouseWindowMs;
        (int X, int Y)? start = recentMatch && Dist(recent!.X, recent.Y, x, y) <= 120 ? recent.Start : null;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = _capture.CaptureDetailed(
            x, y, allowClipboard: true, cfg.NoClipboardApps, start,
            explicitHotkey: true, hotkeyReleaseVk: hotkeyVk,
            isCancelled: () => seq != Volatile.Read(ref _seq));
        if (seq != Volatile.Read(ref _seq)) return;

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
        if (captured == null) return;
        PresentCaptured(seq, source, proc, x, y, start, captured, method, sw.ElapsedMilliseconds, cfg, keyModeWaiting: false, update: false);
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
        CapturedText captured, CaptureMethod method, long elapsedMs, AppConfig cfg, bool keyModeWaiting, bool update)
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
        var actions = ResolveActions(sel, cfg);
        if (actions.Count == 0) return false;
        Log.Info($"captured {text.Length} chars via {method} from {proc} in {elapsedMs}ms"
            + (sel.Bounds is { } b ? $", text at {b.Left},{b.Top} {b.Width}x{b.Height}" : sel.LineHeight is { } lh ? $", line {lh}px" : ""));

        if (keyModeWaiting)
        {
            // Wait for the reveal key (see OnKey) instead of popping up right away.
            Volatile.Write(ref _pending, new PendingShow(sel, actions, Environment.TickCount64));
            Volatile.Write(ref _pendingDeferred, null);
            if (update && _popupVisible) RequestHide(); // the revealed bar shows the old text; wait for the key again
            return true;
        }

        _ui.InvokeAsync(() =>
        {
            if (seq != Volatile.Read(ref _seq)) return;
            // A triple click right after a double click refreshes the visible bar instead of hiding and re-showing it.
            try { if (update) _popup.UpdateFor(sel, actions, cfg); else _popup.ShowFor(sel, actions, cfg); }
            catch (Exception ex) { Log.Error("popup show failed", ex); } // InvokeAsync would swallow it otherwise
        }, DispatcherPriority.Send);
        return true;
    }

    /// <summary>Config actions that apply to this selection (built-in matchers + plugin predicates).</summary>
    private List<ActionDefinition> ResolveActions(Selection sel, AppConfig cfg)
    {
        SelectionContext? ctx = null;
        bool? canPaste = null;
        var result = new List<ActionDefinition>();
        foreach (var a in cfg.Actions)
        {
            if (!a.Enabled) continue;
            // Paste only makes sense with text on the clipboard and an editable field under the selection.
            if (a.Type == ActionTypes.Paste
                && !(canPaste ??= IsClipboardFormatAvailable(CF_UNICODETEXT) && _editable.IsEditable(sel.SourceWindow)))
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
        var actions = ResolveActions(sel, cfg);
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
