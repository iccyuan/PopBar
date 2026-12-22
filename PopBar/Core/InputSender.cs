using System.Runtime.InteropServices;
using static PopBar.Native.NativeMethods;

namespace PopBar.Core;

/// <summary>Synthesizes Ctrl+C / Ctrl+Insert / Ctrl+Shift+C / Ctrl+V and implements the "borrow the clipboard" dance.</summary>
internal static class InputSender
{
    /// <summary>dwExtraInfo marker on every key we inject, so our own hooks can ignore them.</summary>
    public static readonly UIntPtr Tag = new(Sdk.HostInput.InjectedTag); // the convention plugins follow too

    private static INPUT Key(ushort vk, bool up, bool extended = false)
    {
        uint flags = (up ? KEYEVENTF_KEYUP : 0) | (extended ? KEYEVENTF_EXTENDEDKEY : 0);
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC),
                    dwFlags = flags,
                    dwExtraInfo = Tag,
                },
            },
        };
    }

    public static void SendCtrlCombo(ushort vk, bool extended = false) =>
        SendKeyChord(ctrl: true, shift: false, vk, extended);

    public static void SendKeyChord(bool ctrl, bool shift, ushort vk, bool extended = false)
    {
        var list = new List<INPUT>(6);
        if (ctrl) list.Add(Key(VK_CONTROL, false));
        if (shift) list.Add(Key(VK_SHIFT, false));
        list.Add(Key(vk, false, extended));
        list.Add(Key(vk, true, extended));
        if (shift) list.Add(Key(VK_SHIFT, true));
        if (ctrl) list.Add(Key(VK_CONTROL, true));
        var inputs = list.ToArray();
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    /// <summary>An unassigned virtual key: pressing it does nothing anywhere.</summary>
    private const ushort VK_MASK = 0xE8;

    /// <summary>
    /// Press and release <see cref="VK_MASK"/> while Alt / Win is held, so releasing it is no longer a lone tap: no menu
    /// bar activation, no Start menu (the technique AutoHotkey calls the menu mask key).
    /// </summary>
    public static void SendMaskKey()
    {
        var inputs = new[] { Key(VK_MASK, false), Key(VK_MASK, true) };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static bool IsCtrlDown() => IsKeyDown(VK_CONTROL) || IsKeyDown(VK_LCONTROL) || IsKeyDown(VK_RCONTROL);

    /// <summary>Wait for modifiers (and an optional hotkey trigger key) to be physically released before injecting chords.</summary>
    public static bool WaitModifiersReleased(int timeoutMs, bool includeCtrl = true, int extraVk = 0, Func<bool>? isCancelled = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (IsKeyDown(VK_SHIFT) || IsKeyDown(VK_MENU) || IsKeyDown(VK_LWIN) || IsKeyDown(VK_RWIN)
            || (includeCtrl && IsCtrlDown())
            || (extraVk != 0 && IsKeyDown(extraVk)))
        {
            if (isCancelled?.Invoke() == true || Environment.TickCount64 > deadline) return false;
            Thread.Sleep(10);
        }
        return isCancelled?.Invoke() != true;
    }

    /// <summary>
    /// Copy the current selection of the foreground app via Ctrl+C without disturbing the user's clipboard.
    /// Returns null when nothing was copied (sequence number unchanged), cancelled, foreground changed, or no text format was produced.
    /// </summary>
    public static string? CopySelection(
        int waitMs = 350,
        bool waitForCtrl = false,
        int extraReleaseVk = 0,
        IntPtr expectedForeground = default,
        Func<bool>? isCancelled = null)
    {
        // In automatic capture, if the user is already holding Ctrl (e.g. about to press Ctrl+C / Ctrl+Shift+C),
        // bail out immediately so injecting Ctrl-up never breaks their own shortcut.
        if (!waitForCtrl && IsCtrlDown()) return null;
        lock (ClipboardBackup.Gate)
        {
            // When triggered explicitly while the user is still holding Ctrl (e.g. hold-Ctrl selection), wait only for
            // Alt/Shift/Win/trigger key and reuse the held Ctrl instead of stalling 1200ms waiting for Ctrl release.
            if (!WaitModifiersReleased(waitForCtrl ? 1200 : 600, includeCtrl: !waitForCtrl, extraVk: extraReleaseVk, isCancelled: isCancelled))
                return null;
            return CopyWithChords([(true, false, VK_C, false, waitMs)], expectedForeground, isCancelled);
        }
    }

    /// <summary>
    /// Copy the current selection of a terminal without ever sending bare Ctrl+C (which would send SIGINT):
    /// classic CUA terminals (conhost, PuTTY, mintty, Xshell, MobaXterm...) only receive Ctrl+Insert because
    /// Ctrl+Shift+C maps to ASCII 0x03 (SIGINT) there; modern terminals and xterm.js also fall back to Ctrl+Shift+C.
    /// </summary>
    public static string? CopyTerminalSelection(
        bool allowCtrlShiftC,
        IntPtr expectedForeground = default,
        int extraReleaseVk = 0,
        Func<bool>? isCancelled = null)
    {
        lock (ClipboardBackup.Gate)
        {
            // Do not wait for Ctrl release: every terminal copy chord uses Ctrl, so if the user is holding Ctrl
            // (e.g. hold-Ctrl selection) we reuse it directly instead of timing out after 1200ms.
            if (!WaitModifiersReleased(1200, includeCtrl: false, extraVk: extraReleaseVk, isCancelled: isCancelled))
                return null;
            (bool Ctrl, bool Shift, ushort Vk, bool Extended, int WaitMs)[] chords = allowCtrlShiftC
                ? [(true, false, VK_INSERT, true, 180), (true, true, VK_C, false, 220)]
                : [(true, false, VK_INSERT, true, 220)];
            return CopyWithChords(chords, expectedForeground, isCancelled);
        }
    }

    private static string? CopyWithChords(
        (bool Ctrl, bool Shift, ushort Vk, bool Extended, int WaitMs)[] chords,
        IntPtr expectedForeground,
        Func<bool>? isCancelled)
    {
        bool Aborted() => isCancelled?.Invoke() == true
            || (expectedForeground != IntPtr.Zero && GetForegroundWindow() != expectedForeground);

        if (Aborted()) return null;
        // Never inject a copy chord unless the user's current clipboard was safely backed up first.
        var snap = ClipboardBackup.Snapshot();
        if (snap == null || Aborted()) return null;

        bool changed = false;
        uint copiedSeq = 0;
        foreach (var (ctrl, shift, vk, extended, waitMs) in chords)
        {
            if (Aborted()) return null;
            uint seq0 = GetClipboardSequenceNumber();
            // If Ctrl is already physically held, reuse it without injecting Ctrl-down / Ctrl-up (which would break
            // the user's held modifier state or require waiting for release).
            bool reuseHeldCtrl = ctrl && IsCtrlDown();
            SendKeyChord(ctrl && !reuseHeldCtrl, shift, vk, extended);

            var deadline = Environment.TickCount64 + waitMs;
            while (Environment.TickCount64 < deadline)
            {
                if (isCancelled?.Invoke() == true) break;
                Thread.Sleep(5);
                uint nowSeq = GetClipboardSequenceNumber();
                if (nowSeq != seq0) { changed = true; copiedSeq = nowSeq; break; }
            }
            if (changed || isCancelled?.Invoke() == true) break;
        }
        if (!changed) return null;

        // Some apps write the clipboard in two steps (EmptyClipboard then SetClipboardData); give them a moment.
        Thread.Sleep(20);
        copiedSeq = GetClipboardSequenceNumber();
        string? text = null;
        try
        {
            if (isCancelled?.Invoke() != true) text = ClipboardBackup.GetText();
        }
        finally
        {
            // Only restore if the user did not take over (manual copy / click) and nothing newer landed on the clipboard.
            if (isCancelled?.Invoke() != true && GetClipboardSequenceNumber() == copiedSeq)
                ClipboardBackup.Restore(snap);
        }
        return text;
    }

    /// <summary>How long a paste may take before the user's clipboard is put back regardless.</summary>
    private const int PasteReadTimeoutMs = 1500;

    /// <summary>Without delayed rendering we cannot tell when the paste happened; wait this long.</summary>
    private const int PasteFallbackMs = 300;

    private static void SendPasteKeyFor(IntPtr targetHwnd)
    {
        string proc = targetHwnd == IntPtr.Zero ? "" : GetWindowProcessName(targetHwnd);
        if (ClipboardCaptureStrategy.IsTerminalWindow(targetHwnd, proc))
            SendKeyChord(ctrl: false, shift: true, VK_INSERT, extended: true);
        else
            SendCtrlCombo(VK_V);
    }

    /// <summary>Replace the selection in the source window with <paramref name="text"/> (clipboard restored afterwards).</summary>
    public static void PasteText(string text, IntPtr sourceHwnd)
    {
        lock (ClipboardBackup.Gate)
        {
            var snap = ClipboardBackup.Snapshot();
            if (snap == null) return; // never clobber the user's clipboard when backup failed
            // Delayed rendering tells us when the target reads the text; plain SetText is the fallback.
            bool offered = ClipboardOffer.Offer(text, sourceHwnd, out var read);
            if (!offered && !ClipboardBackup.SetText(text)) return;
            ForceForeground(sourceHwnd);
            Thread.Sleep(40);
            WaitModifiersReleased(600);
            if (offered) ClipboardOffer.PasteSent();
            SendPasteKeyFor(sourceHwnd);
            if (!offered) Thread.Sleep(PasteFallbackMs);
            else if (read.Wait(PasteReadTimeoutMs)) Thread.Sleep(30); // let the reader finish and close the clipboard
            else Log.Warn($"paste: target did not read the clipboard within {PasteReadTimeoutMs} ms; restoring anyway");
            ClipboardOffer.Withdraw();
            read.Dispose();
            ClipboardBackup.Restore(snap);
        }
    }

    /// <summary>Plain paste with whatever is on the clipboard (Shift+Insert for terminals, Ctrl+V elsewhere).</summary>
    public static void SendPaste(IntPtr sourceHwnd)
    {
        ForceForeground(sourceHwnd);
        Thread.Sleep(40);
        WaitModifiersReleased(600);
        SendPasteKeyFor(sourceHwnd);
    }

    public static void CopyToClipboard(string text)
    {
        lock (ClipboardBackup.Gate) ClipboardBackup.SetText(text);
    }
}
