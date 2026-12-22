using PopBar.Core;

namespace PopBar.Tests;

public class CaptureChainTests
{
    private sealed class Fake(CaptureMethod method, Func<CaptureAttempt> result) : ITextCaptureStrategy
    {
        public int Calls;
        public CaptureMethod Method => method;
        public bool CanRun(CaptureContext ctx) => true;
        public CaptureAttempt Capture(CaptureContext ctx) { Calls++; return result(); }
    }

    private static CapturedText? Run(out CaptureMethod method, params ITextCaptureStrategy[] chain) =>
        new TextCapture(chain).Capture(0, 0, allowClipboard: true, Array.Empty<string>(), out method);

    [Fact]
    public void Settled_no_selection_stops_before_the_clipboard()
    {
        var clipboard = new Fake(CaptureMethod.Clipboard, () => CaptureAttempt.From("copied", null, settled: false));
        var got = Run(out var method, new Fake(CaptureMethod.Native, () => CaptureAttempt.NoSelection), clipboard);
        Assert.Null(got);
        Assert.Equal(CaptureMethod.Native, method);
        Assert.Equal(0, clipboard.Calls);
    }

    [Fact]
    public void Unsupported_and_failing_strategies_fall_through()
    {
        var got = Run(out var method,
            new Fake(CaptureMethod.Native, () => CaptureAttempt.Unsupported),
            new Fake(CaptureMethod.Uia, () => throw new InvalidOperationException("broken provider")),
            new Fake(CaptureMethod.IAccessible2, () => CaptureAttempt.Got(new CapturedText("hello"))));
        Assert.Equal("hello", got?.Text);
        Assert.Equal(CaptureMethod.IAccessible2, method);
    }

    [Fact]
    public void Unsettled_empty_answer_moves_on()
    {
        var got = Run(out var method,
            new Fake(CaptureMethod.Uia, () => new CaptureAttempt(null, false)),
            new Fake(CaptureMethod.Clipboard, () => CaptureAttempt.From("copied", null, settled: false)));
        Assert.Equal("copied", got?.Text);
        Assert.Equal(CaptureMethod.Clipboard, method);
    }

    [Theory]
    [InlineData("a\rb", "a\r\nb")]
    [InlineData("a\r\nb\r", "a\r\nb\r\n")]
    [InlineData("plain", "plain")]
    public void RichEdit_paragraph_marks_become_crlf(string raw, string expected) =>
        Assert.Equal(expected, NativeControlCaptureStrategy.NormalizeBreaks(raw));

    [Theory]
    [InlineData("\uFFFC", "")]
    [InlineData(" \uFFFC \r\n", "  \r\n")]
    [InlineData("hello\uFFFCworld", "helloworld")]
    [InlineData("plain", "plain")]
    [InlineData(null, "")]
    public void Uia_clean_text_strips_embedded_object_placeholders(string? raw, string expected) =>
        Assert.Equal(expected, UiaCaptureStrategy.CleanText(raw));

    [Theory]
    [InlineData("Win32", true)]
    [InlineData("WPF", true)]
    [InlineData("XAML", true)]
    [InlineData("Chrome", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Chrome_is_not_trusted_to_settle_empty_uia_selections(string? frameworkId, bool expected) =>
        Assert.Equal(expected, UiaCaptureStrategy.IsTrustedFramework(frameworkId));

    [Fact]
    public void Capture_forwards_drag_start_point_to_strategies()
    {
        CaptureContext? seen = null;
        var strategy = new CaptureSpy(ctx => { seen = ctx; return CaptureAttempt.Got(new CapturedText("ok")); });
        var got = new TextCapture([strategy]).Capture(300, 200, allowClipboard: false, Array.Empty<string>(), out var method, start: (100, 120));
        Assert.Equal("ok", got?.Text);
        Assert.Equal(CaptureMethod.Uia, method);
        Assert.Equal((100, 120, 300, 200), (seen?.StartX, seen?.StartY, seen?.X, seen?.Y));
    }

    [Theory]
    [InlineData("WindowsTerminal.exe", true)]
    [InlineData("Tabby.exe", true)]
    [InlineData("Xshell.exe", true)]
    [InlineData("MobaXterm.exe", true)]
    [InlineData("WindTerm.exe", true)]
    [InlineData("FinalShell.exe", true)]
    [InlineData("ConEmu64.exe", true)]
    [InlineData("wezterm-gui.exe", true)]
    [InlineData("anyterminal-terminal.exe", true)]
    [InlineData("anyterminal.exe", true)]
    [InlineData("mstsc.exe", false)]   // remote desktop, not a local terminal
    [InlineData("Code.exe", false)]    // IDE host; terminal is detected per-focus via UIA
    [InlineData("notepad.exe", false)]
    public void Standalone_terminals_are_classified_separately_from_remote_and_regular_apps(string proc, bool expected) =>
        Assert.Equal(expected, ClipboardCaptureStrategy.IsTerminalWindow(IntPtr.Zero, proc));

    [Theory]
    [InlineData("conhost.exe", false, false)]
    [InlineData("cmd.exe", false, false)]
    [InlineData("powershell.exe", false, false)]
    [InlineData("bash.exe", false, false)]
    [InlineData("git-bash.exe", false, false)]
    [InlineData("WindowsTerminal.exe", false, false)]
    [InlineData("anyterminal-terminal.exe", false, false)]
    [InlineData("wezterm-gui.exe", false, false)]
    [InlineData("putty.exe", false, false)]
    [InlineData("mintty.exe", false, false)]
    [InlineData("Xshell.exe", false, false)]
    [InlineData("MobaXterm.exe", false, false)]
    [InlineData("alacritty.exe", false, true)]
    [InlineData("Tabby.exe", false, true)]
    [InlineData("Code.exe", true, true)]   // embedded xterm.js terminal
    [InlineData("notepad.exe", false, false)]
    public void Classic_terminals_never_use_ctrl_shift_c_while_modern_and_embedded_terminals_do(
        string proc, bool isEmbedded, bool expected) =>
        Assert.Equal(expected, ClipboardCaptureStrategy.SupportsCtrlShiftC(IntPtr.Zero, proc, isEmbedded));

    [Fact]
    public void Clipboard_strategy_blocks_automatic_capture_in_terminals_and_unknown_processes_but_allows_explicit_hotkey_in_terminals()
    {
        var strat = new ClipboardCaptureStrategy();
        var dummyHwnd = new IntPtr(1);

        // Standalone terminal: blocked automatically, allowed on explicit hotkey (safe Ctrl+Insert / Ctrl+Shift+C).
        var autoTerm = new CaptureContext(0, 0, dummyHwnd, "WindowsTerminal.exe", AllowClipboard: true, Array.Empty<string>());
        var hotkeyTerm = autoTerm with { ExplicitHotkey = true };
        Assert.False(strat.CanRun(autoTerm));
        Assert.True(strat.CanRun(hotkeyTerm));

        // Embedded IDE terminal: blocked automatically, allowed on explicit hotkey.
        var autoEmbedded = new CaptureContext(0, 0, dummyHwnd, "Code.exe", AllowClipboard: true, Array.Empty<string>()) { IsEmbeddedTerminal = true };
        var hotkeyEmbedded = autoEmbedded with { ExplicitHotkey = true };
        Assert.False(strat.CanRun(autoEmbedded));
        Assert.True(strat.CanRun(hotkeyEmbedded));

        // Remote desktop / user-excluded app: blocked in both automatic and explicit hotkey modes.
        var rdp = new CaptureContext(0, 0, dummyHwnd, "mstsc.exe", AllowClipboard: true, Array.Empty<string>()) { ExplicitHotkey = true };
        var userNoClip = new CaptureContext(0, 0, dummyHwnd, "custom.exe", AllowClipboard: true, ["custom.exe"]) { ExplicitHotkey = true };
        Assert.False(strat.CanRun(rdp));
        Assert.False(strat.CanRun(userNoClip));

        // Unreadable process name (e.g. elevated / protected window): conservatively blocked.
        var unknown = new CaptureContext(0, 0, dummyHwnd, "", AllowClipboard: true, Array.Empty<string>());
        Assert.False(strat.CanRun(unknown));

        // Regular app (e.g. VS Code code editor, not in terminal): allowed.
        var editor = new CaptureContext(0, 0, dummyHwnd, "Code.exe", AllowClipboard: true, Array.Empty<string>());
        Assert.True(strat.CanRun(editor));
    }

    [Theory]
    [InlineData("Code.exe", "xterm-helper-textarea", "", "Terminal 1, pwsh", 50004, true, true)]
    [InlineData("Cursor.exe", "xterm-screen", "", "", 50033, false, true)]
    [InlineData("Code.exe", "", "workbench.panel.terminal", "", 50033, false, true)]
    [InlineData("Code.exe", "", "", "终端 1，PowerShell", 50004, true, true)]
    [InlineData("idea64.exe", "", "TerminalToolWindow", "Terminal", 50033, false, true)]
    [InlineData("Code.exe", "inputarea monaco-mouse-cursor-text", "", "terminal.ts, editor", 50004, true, false)]
    [InlineData("msedge.exe", "xterm-helper-textarea", "", "Terminal input", 50004, true, true)]
    [InlineData("msedge.exe", "", "", "Terminal - Wikipedia", 50030, true, null)]
    public void Embedded_terminal_classifier_detects_ide_terminals_without_matching_code_editors(
        string proc, string cls, string autoId, string name, int controlType, bool isFocused, bool? expected) =>
        Assert.Equal(expected, ClipboardCaptureStrategy.ClassifyEmbeddedTerminalElement(proc, cls, autoId, name, controlType, isFocused));

    [Fact]
    public void Automatic_capture_stays_silent_when_uia_detects_an_embedded_terminal()
    {
        var clipboard = new Fake(CaptureMethod.Clipboard, () => CaptureAttempt.Got(new CapturedText("should not run")));
        var uia = new CaptureSpy(ctx => { ctx.IsEmbeddedTerminal = true; return CaptureAttempt.Got(new CapturedText("terminal text")); });

        var autoCtx = new CaptureContext(0, 0, new IntPtr(1), "Code.exe", AllowClipboard: true, Array.Empty<string>());
        var autoResult = new TextCapture([uia, clipboard]).CaptureWithContext(autoCtx);
        Assert.Null(autoResult.Text);
        Assert.True(autoResult.IsTerminal);
        Assert.Equal(0, clipboard.Calls);

        // On explicit hotkey, the embedded terminal capture proceeds normally.
        var hotkeyCtx = autoCtx with { ExplicitHotkey = true, IsEmbeddedTerminal = false };
        var hotkeyResult = new TextCapture([uia, clipboard]).CaptureWithContext(hotkeyCtx);
        Assert.Equal("terminal text", hotkeyResult.Text?.Text);
        Assert.True(hotkeyResult.IsTerminal);
    }

    [Fact]
    public void Settled_uia_no_selection_in_windows_terminal_does_not_inject_copy_keys()
    {
        var clipboard = new Fake(CaptureMethod.Clipboard, () => CaptureAttempt.Got(new CapturedText("should not run")));
        var uia = new CaptureSpy(_ => CaptureAttempt.NoSelection);

        var ctx = new CaptureContext(0, 0, new IntPtr(1), "WindowsTerminal.exe", AllowClipboard: true, Array.Empty<string>())
        {
            ExplicitHotkey = true,
        };
        var result = new TextCapture([uia, clipboard]).CaptureWithContext(ctx);
        Assert.Null(result.Text);
        Assert.True(result.Settled);
        Assert.True(result.IsTerminal);
        Assert.Equal(0, clipboard.Calls);
    }

    [Fact]
    public void Cancelled_capture_stops_before_running_later_strategies()
    {
        bool cancelled = false;
        var second = new Fake(CaptureMethod.Clipboard, () => CaptureAttempt.Got(new CapturedText("late")));
        var first = new CaptureSpy(_ => { cancelled = true; return CaptureAttempt.Unsupported; });

        var ctx = new CaptureContext(0, 0, new IntPtr(1), "app.exe", AllowClipboard: true, Array.Empty<string>())
        {
            IsCancelled = () => cancelled,
        };
        var result = new TextCapture([first, second]).CaptureWithContext(ctx);
        Assert.Null(result.Text);
        Assert.Equal(0, second.Calls);
    }

    private sealed class CaptureSpy(Func<CaptureContext, CaptureAttempt> run) : ITextCaptureStrategy
    {
        public CaptureMethod Method => CaptureMethod.Uia;
        public bool CanRun(CaptureContext ctx) => true;
        public CaptureAttempt Capture(CaptureContext ctx) => run(ctx);
    }
}
