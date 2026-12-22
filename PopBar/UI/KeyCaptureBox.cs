using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PopBar.UI;

/// <summary>
/// Click, then press a key: records a single key ("ctrl", "F8", "CapsLock"), a chord ("Ctrl+Alt+O"),
/// or either (<see cref="CaptureMode.SingleOrChord"/>). Used by the settings window and exposed to plugins.
/// </summary>
public sealed class KeyCaptureBox : Button
{
    public enum CaptureMode { Single, Chord, SingleOrChord }

    public static readonly DependencyProperty GestureProperty = DependencyProperty.Register(nameof(Gesture), typeof(string), typeof(KeyCaptureBox),
        new PropertyMetadata("", (d, _) => ((KeyCaptureBox)d).Refresh()));
    public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(nameof(Mode), typeof(CaptureMode), typeof(KeyCaptureBox),
        new PropertyMetadata(CaptureMode.Single));

    /// <summary>Single: "ctrl" | "alt" | "shift" | "win" | WPF Key name. Chord: "Ctrl+Alt+O".</summary>
    public string Gesture { get => (string)GetValue(GestureProperty); set => SetValue(GestureProperty, value); }
    public CaptureMode Mode { get => (CaptureMode)GetValue(ModeProperty); set => SetValue(ModeProperty, value); }

    /// <summary>Raised after the user recorded a new gesture.</summary>
    public event Action<string>? GestureChanged;

    /// <summary>Single / SingleOrChord mode: which bare keys may be recorded without modifiers (null = any).</summary>
    public Func<Key, bool>? AcceptKey { get; set; }
    public string RejectHint { get; set; } = "这个键不能用，换一个";

    private bool _capturing;
    /// <summary>In SingleOrChord mode, a lone modifier pressed first: committed on release if no second key arrives.</summary>
    private Key _pendingModifier;
    private bool _pendingModifierDirty;

    public KeyCaptureBox()
    {
        // Implicit styles only match the exact type; opt into the app's Button look explicitly.
        SetResourceReference(StyleProperty, typeof(Button));
        MinWidth = 90;
        ToolTip = "点击后按下想用的键；Esc 取消，Backspace 清除";
        Click += (_, _) => Begin();
        LostKeyboardFocus += (_, _) => { if (_capturing) { Cancel(); } };
        Refresh();
    }

    private void Begin()
    {
        _capturing = true;
        _pendingModifier = Key.None;
        _pendingModifierDirty = false;
        Content = Mode == CaptureMode.SingleOrChord ? "按下单键或组合键…" : "按下按键…";
        Focus();
    }

    private void Cancel()
    {
        _capturing = false;
        _pendingModifier = Key.None;
        _pendingModifierDirty = false;
        Refresh();
    }

    private void Commit(string result)
    {
        _capturing = false;
        _pendingModifier = Key.None;
        _pendingModifierDirty = false;
        Gesture = result;
        Refresh();
        GestureChanged?.Invoke(result);
    }

    private void Refresh() => Content = _capturing
        ? (Mode == CaptureMode.SingleOrChord ? "按下单键或组合键…" : "按下按键…")
        : DisplayName(Gesture);

    public static string DisplayName(string? gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture)) return "未设置";
        return gesture.ToLowerInvariant() switch
        {
            "ctrl" => "Ctrl", "alt" => "Alt", "shift" => "Shift", "win" => "Win",
            _ => gesture,
        };
    }

    private static string? ModifierName(Key key) => key switch
    {
        Key.LeftCtrl or Key.RightCtrl => "ctrl",
        Key.LeftAlt or Key.RightAlt => "alt",
        Key.LeftShift or Key.RightShift => "shift",
        Key.LWin or Key.RWin => "win",
        _ => null,
    };

    private static Key ResolveKey(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey,
        Key.ImeProcessed => e.ImeProcessedKey, // Chinese IME swallows letter keys otherwise
        _ => e.Key,
    };

    private static string BuildChord(ModifierKeys mods, Key key)
    {
        var parts = new List<string>(5);
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(key));
        return string.Join("+", parts);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!_capturing) { base.OnPreviewKeyDown(e); return; }
        e.Handled = true;
        var key = ResolveKey(e);
        if (key == Key.Escape) { Cancel(); return; }
        if (key is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            Commit("");
            return;
        }

        string? modName = ModifierName(key);
        bool isModifier = modName != null;

        if (Mode == CaptureMode.Single)
        {
            if (AcceptKey != null && !AcceptKey(key)) { Content = RejectHint; return; }
            Commit(modName ?? key.ToString());
            return;
        }

        if (Mode == CaptureMode.Chord)
        {
            if (isModifier) return; // wait for the non-modifier key that completes the chord
            Commit(BuildChord(Keyboard.Modifiers, key));
            return;
        }

        // SingleOrChord: lone modifier commits on key-up; modifier + key commits immediately as a chord;
        // allowed bare non-modifier commits immediately as a single key.
        if (isModifier)
        {
            if (_pendingModifier == Key.None) _pendingModifier = key;
            else if (_pendingModifier != key) _pendingModifierDirty = true; // multiple modifiers held: wait for a key to finish a chord
            return;
        }

        var mods = Keyboard.Modifiers;
        if (mods != ModifierKeys.None)
        {
            Commit(BuildChord(mods, key));
            return;
        }

        if (AcceptKey != null && !AcceptKey(key)) { Content = RejectHint; return; }
        Commit(key.ToString());
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        if (!_capturing || Mode != CaptureMode.SingleOrChord) { base.OnPreviewKeyUp(e); return; }
        var key = ResolveKey(e);
        if (_pendingModifier == Key.None) return;
        e.Handled = true;
        if (!_pendingModifierDirty && key == _pendingModifier && ModifierName(key) is { } name)
        {
            if (AcceptKey != null && !AcceptKey(key)) { _pendingModifier = Key.None; Content = RejectHint; return; }
            Commit(name);
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.None)
        {
            _pendingModifier = Key.None;
            _pendingModifierDirty = false;
        }
    }

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.A and <= Key.Z => key.ToString(),
        _ => key.ToString(),
    };
}
