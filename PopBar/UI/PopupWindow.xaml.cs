using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using PopBar.Actions;
using PopBar.Config;
using PopBar.Core;
using static PopBar.Native.NativeMethods;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace PopBar.UI;

/// <summary>
/// The floating bar. Never takes focus; hardware-accelerated (AllowsTransparency=False) with native Windows 11 DWM
/// rounded corners, borderless shadow, baked opaque frosted-glass backdrop, and hardware DirectWrite ClearType text.
/// </summary>
public partial class PopupWindow : Window, IPopupPresenter
{
    public event Action<ActionDefinition, Selection>? ActionClicked;
    internal event Action<RECT>? Shown;
    public event Action? Hidden;
    event Action<RECT>? IPopupPresenter.Shown { add => Shown += value; remove => Shown -= value; }

    private IntPtr _hwnd;
    /// <summary>Hidden tool-window owner so the bar &amp; drop-down stay out of Alt-Tab while keeping full DWM soft shadows.</summary>
    private Window? _ownerHost;
    /// <summary>Separate hardware-accelerated DWM window for folded group / "更多" drop-downs.</summary>
    private Window? _menuWindow;
    private IntPtr _menuHwnd;
    private Border? _menuBorder;
    private StackPanel? _menuItems;

    private Selection _selection = new("", IntPtr.Zero, 0, 0);
    private bool _visible;
    private string _theme = "";

    /// <summary>Resolves the fold group of an action (plugin-declared); null = never fold.</summary>
    internal Func<ActionDefinition, BarGroup?>? GroupOf { get; set; }

    // Layout of the current show, kept so the bar can re-size in place when a group expands / collapses.
    private IReadOnlyList<ActionDefinition> _actions = Array.Empty<ActionDefinition>();
    private bool _showLabels, _above;
    /// <summary>DIP between the bar and the selected text.</summary>
    private const double TextGap = 6;
    /// <summary>How far (DIP) the bar starts before the first selected character.</summary>
    private const double StartInset = 8;
    /// <summary>Half a text line (DIP), for estimating the text around the mouse when the app does not report it.</summary>
    private const double HalfLine = Selection.HalfLineDip;
    /// <summary>DIP below the mouse hotspot the cursor arrow covers.</summary>
    private const double CursorHeight = 28;
    /// <summary>DIP between the bar and its drop-down.</summary>
    private const double MenuGap = 6;

    private int _anchorX, _barBottom;
    private RECT _barRect;
    /// <summary>Where the bar's visible left edge goes (px): just before the selected text; null = centred on <see cref="_anchorX"/>.</summary>
    private int? _startX;
    private double _scale = 1;
    private RECT _work;
    /// <summary>The bar button whose drop-down is open, if any.</summary>
    private Button? _menuAnchor;
    /// <summary>Monotonic token so a stale render callback never repositions a newer show.</summary>
    private int _showSeq;

    public PopupWindow()
    {
        InitializeComponent();
        Sdk.HostChrome.SetIsChrome(this, true); // window pickers and screen captures skip the bar
        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) =>
        {
            try { _menuWindow?.Close(); } catch { }
            try { _ownerHost?.Close(); } catch { }
        };
        ThemeManager.Changed += _ => Dispatcher.InvokeAsync(() => ApplyTheme(ThemeManager.Setting, force: true));
    }

    private void EnsureOwner()
    {
        if (_ownerHost != null) return;
        _ownerHost = new Window
        {
            Width = 1, Height = 1, Left = -32000, Top = -32000,
            WindowStyle = WindowStyle.ToolWindow, ShowInTaskbar = false, ShowActivated = false, Opacity = 0,
        };
        _ownerHost.Show();
        _ownerHost.Hide();
        Owner = _ownerHost;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
        // WS_EX_NOACTIVATE + WS_EX_TOPMOST without WS_EX_TOOLWINDOW (hidden owner keeps it out of Alt-Tab with full DWM shadow).
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_NOACTIVATE | WS_EX_TOPMOST));
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        ApplyTheme(ThemeManager.Setting, force: true);
        Acrylic.ApplyBorderlessSurface(this, _theme == "dark");
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    /// <summary>Create the HWND and warm up the render pipeline so the first real show is instant.</summary>
    public void Preload()
    {
        EnsureOwner();
        Left = -20000; Top = -20000;
        Show();
        ApplyTheme(ThemeManager.Setting, force: true);
        ShowWindow(_hwnd, SW_HIDE);
    }

    // ------------------------------------------------------------------ show / hide

    public void ShowFor(Selection sel, IReadOnlyList<ActionDefinition> actions, AppConfig cfg)
    {
        EnsureOwner();
        _selection = sel;
        int x = sel.X, y = sel.Y;
        ApplyTheme(cfg.Theme);
        _actions = actions;
        _showLabels = cfg.ShowLabels;
        _maxItems = cfg.MaxBarItems;
        BuildButtons();

        var (work, dpi) = GetMonitorAt(x, y);
        double scale = dpi / 96.0;
        var size = MeasureBar();
        int w = (int)Math.Ceiling(size.Width * scale);
        int h = (int)Math.Ceiling(size.Height * scale);
        // The bar starts where the selected text does (a little before it), centred on the mouse when that is unknown.
        int half = sel.LineHeight is { } lineH ? (lineH + 1) / 2 : (int)Math.Round(HalfLine * scale);
        _startX = sel.TextStartX(half) is { } sx ? sx - (int)Math.Round(StartInset * scale) : null;
        _anchorX = x;
        int px = Math.Clamp(BarLeft(w), work.Left, Math.Max(work.Left, work.Right - w));
        var (above, barTop) = PlaceVertically(sel, h, work, scale);
        int py = Math.Clamp(barTop, work.Top, Math.Max(work.Top, work.Bottom - h));

        _barBottom = py + h; _above = above; _scale = scale; _work = work;

        // Capture screen underneath while hidden, bake the Acrylic stabilization + tint into an opaque bitmap so hardware ClearType is crisp.
        if (_hwnd != IntPtr.Zero && IsVisible) ShowWindow(_hwnd, SW_HIDE);
        ApplyBackdrop(px, py, w, h);

        if (!IsVisible) Show();
        SetWindowPos(_hwnd, HWND_TOPMOST, px, py, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        _visible = true;
        _barRect = new RECT { Left = px, Top = py, Right = px + w, Bottom = py + h };
        Shown?.Invoke(_barRect);

        // If the window hopped to a monitor with a different DPI, WPF re-lays out; re-apply the final rect once.
        int seq = ++_showSeq;
        Dispatcher.InvokeAsync(() =>
        {
            if (!_visible || seq != _showSeq) return;
            var s2 = MeasureBar();
            int w2 = (int)Math.Ceiling(s2.Width * scale);
            int h2 = (int)Math.Ceiling(s2.Height * scale);
            if (w2 != w || h2 != h)
            {
                int px2 = Math.Clamp(BarLeft(w2), work.Left, Math.Max(work.Left, work.Right - w2));
                int py2 = above ? _barBottom - h2 : py;
                SetWindowPos(_hwnd, HWND_TOPMOST, px2, py2, w2, h2, SWP_NOACTIVATE | SWP_SHOWWINDOW);
                _barRect = new RECT { Left = px2, Top = py2, Right = px2 + w2, Bottom = py2 + h2 };
                Shown?.Invoke(_barRect);
            }
        }, DispatcherPriority.Render);
    }

    /// <summary>Window left (px) for a bar <paramref name="w"/> px wide.</summary>
    private int BarLeft(int w) => _startX is { } sx ? sx : _anchorX - w / 2;

    /// <summary>
    /// The bar's visible top edge (px) for a bar <paramref name="barH"/> tall, and whether it sits above the text: above the
    /// selected text (and the mouse), else below it (and the cursor arrow), else - a selection filling the screen - next to
    /// the mouse. The text is the reported <see cref="Selection.Bounds"/>, or estimated from the lines the mouse touched.
    /// </summary>
    private static (bool Above, int BarTop) PlaceVertically(Selection sel, int barH, RECT work, double scale)
    {
        int Px(double dip) => (int)Math.Round(dip * scale);
        int half = sel.LineHeight is { } lh ? (lh + 1) / 2 : Px(HalfLine);
        int textTop = sel.Bounds?.Top ?? sel.Top - half;
        int textBottom = sel.Bounds?.Bottom ?? sel.Bottom + half;
        int gap = Px(TextGap), cursor = sel.Y + Px(CursorHeight);

        int aboveBottom = Math.Min(textTop, sel.Y) - gap;
        if (aboveBottom - barH >= work.Top) return (true, aboveBottom - barH);
        int belowTop = Math.Max(textBottom + gap, cursor);
        if (belowTop + barH <= work.Bottom) return (false, belowTop);
        // No room around the whole selection: keep the line under the mouse readable instead.
        int mouseAbove = sel.Y - half - gap;
        return mouseAbove - barH >= work.Top ? (true, mouseAbove - barH) : (false, cursor);
    }

    public void UpdateFor(Selection sel, IReadOnlyList<ActionDefinition> actions, AppConfig cfg)
    {
        if (!_visible) { ShowFor(sel, actions, cfg); return; }
        _selection = sel;
        // Same buttons (the usual case): nothing on screen changes, the actions just act on the new text.
        if (cfg.ShowLabels == _showLabels && cfg.MaxBarItems == _maxItems && actions.SequenceEqual(_actions)) return;
        _actions = actions;
        _showLabels = cfg.ShowLabels;
        _maxItems = cfg.MaxBarItems;
        BuildButtons();
        Relayout(fadeBar: true);
    }

    private Size MeasureBar()
    {
        Bar.InvalidateMeasure();
        Bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return Bar.DesiredSize;
    }

    public void HideNow()
    {
        if (!_visible) return;
        _visible = false;
        _showSeq++;
        CloseMenu();
        if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
        Hidden?.Invoke();
    }

    // ------------------------------------------------------------------ content

    private void ApplyTheme(string setting, bool force = false)
    {
        var theme = ThemeManager.Resolve(setting);
        if (theme == _theme && !force) return;
        _theme = theme;
        bool light = theme == "light";
        SetBrush("BarFgBrush", light ? "#0B0F17" : "#F9FAFB");
        SetBrush("BarIconBrush", light ? "#334155" : "#CBD5E1");
        SetBrush("BarHoverBrush", light ? "#18000000" : "#2EFFFFFF");
        SetBrush("BarPressedBrush", light ? "#26000000" : "#45FFFFFF");
        SetBrush("BarSepBrush", light ? "#24000000" : "#30FFFFFF");
        var solid = new SolidColorBrush(ThemeManager.BlurTint(!light, blurActive: false));
        solid.Freeze();
        DWriteText.SetSurfaceHint(Bar, solid.Color);
        Resources["MenuBrush"] = solid;
        Background = solid;
        if (_hwnd != IntPtr.Zero) Acrylic.ApplyBorderlessSurface(this, !light);
        if (_menuWindow != null)
        {
            _menuWindow.Background = solid;
            if (_menuBorder != null)
            {
                _menuBorder.Background = solid;
                DWriteText.SetSurfaceHint(_menuBorder, solid.Color);
            }
            if (_menuHwnd != IntPtr.Zero) Acrylic.ApplyBorderlessSurface(_menuWindow, !light);
        }
    }

    /// <summary>Opaque frosted-glass brush baked with Acrylic stabilization and BlurTint, or solid card when blur is off.</summary>
    private void ApplyBackdrop(int px, int py, int w, int h)
    {
        bool dark = _theme == "dark";
        Brush? brush = null;
        if (ThemeManager.BlurOpacity < 100)
            brush = FrostedGlass.Brush(px, py, w, h, dark: dark, bakeTint: ThemeManager.BlurTint(dark, blurActive: true));
        if (brush == null)
        {
            var solid = new SolidColorBrush(ThemeManager.BlurTint(dark, blurActive: false));
            solid.Freeze();
            brush = solid;
        }
        Resources["BarBrush"] = brush;
        Background = brush;
    }

    private void SetBrush(string key, string color)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        b.Freeze();
        Resources[key] = b;
    }

    /// <summary>One bar button or drop-down row: an action, or a folded group (<see cref="Members"/>) that opens a list of them.</summary>
    private sealed record Entry(string Icon, string Label, Action? Run, IReadOnlyList<ActionDefinition>? Members)
    {
        public bool More => Members != null;
    }

    private int _maxItems;

    /// <summary>
    /// The bar: every action, with each plugin group of two or more members folded into one button, and everything
    /// past <see cref="AppConfig.MaxBarItems"/> folded behind a "更多" button so the bar stays short. Folded buttons
    /// open a drop-down (<see cref="ToggleMenu"/>) instead of acting; the bar itself never changes shape.
    /// </summary>
    private void BuildButtons()
    {
        CloseMenu();
        Buttons.Children.Clear();
        var entries = TopLevelEntries();
        int limit = _maxItems;
        if (limit > 0 && entries.Count > limit)
        {
            var rest = entries.Skip(limit - 1).ToList();
            foreach (var e in entries.Take(limit - 1)) AddEntry(e);
            Button more = null!;
            more = AddButton("ellipsis", "更多", false, () => ToggleMenu(more, rest), more: true, compact: true);
        }
        else foreach (var e in entries) AddEntry(e);
    }

    private void AddEntry(Entry e)
    {
        if (e.Members is { } members)
        {
            Button btn = null!;
            btn = AddButton(e.Icon, e.Label, _showLabels, () => ToggleMenu(btn, MemberEntries(members)), more: true);
        }
        else AddButton(e.Icon, e.Label, _showLabels, e.Run!);
    }

    private List<Entry> MemberEntries(IReadOnlyList<ActionDefinition> list) =>
        list.Select(a => new Entry(a.Icon, a.Label, () => Run(a), null)).ToList();

    private List<Entry> TopLevelEntries()
    {
        var groupOf = new Dictionary<ActionDefinition, BarGroup>();
        var members = new Dictionary<string, List<ActionDefinition>>();
        foreach (var a in _actions)
        {
            if (GroupOf?.Invoke(a) is not { } g) continue;
            groupOf[a] = g;
            if (!members.TryGetValue(g.Key, out var list)) members[g.Key] = list = new();
            list.Add(a);
        }

        var entries = new List<Entry>();
        var placed = new HashSet<string>();
        foreach (var a in _actions)
        {
            if (groupOf.TryGetValue(a, out var g) && members[g.Key].Count > 1)
            {
                // The folded button sits where the group's first member would be.
                if (!placed.Add(g.Key)) continue;
                var list = members[g.Key];
                entries.Add(new Entry(g.Icon, g.Label, null, list));
            }
            else entries.Add(new Entry(a.Icon, a.Label, () => Run(a), null));
        }
        return entries;
    }

    // ------------------------------------------------------------------ drop-down (sibling DWM window)

    private void EnsureMenuWindow()
    {
        if (_menuWindow != null) return;
        EnsureOwner();
        _menuItems = new StackPanel();
        _menuBorder = new Border
        {
            Padding = new Thickness(6),
            MinWidth = 150,
            Background = (Brush)Resources["MenuBrush"],
            Child = _menuItems,
        };
        RenderOptions.SetClearTypeHint(_menuBorder, ClearTypeHint.Enabled);
        var w = new Window
        {
            Owner = _ownerHost,
            Title = "PopBar Menu",
            WindowStyle = WindowStyle.None,
            AllowsTransparency = false,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            Topmost = true,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            FontFamily = (FontFamily)FindResource("UiFont"),
            Background = (Brush)Resources["MenuBrush"],
            Content = _menuBorder,
        };
        WindowChrome.SetWindowChrome(w, new WindowChrome
        {
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(-1), CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false,
        });
        TextOptions.SetTextFormattingMode(w, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(w, TextRenderingMode.Auto);
        TextOptions.SetTextHintingMode(w, TextHintingMode.Fixed);
        Sdk.HostChrome.SetIsChrome(w, true);
        w.SourceInitialized += (_, _) =>
        {
            _menuHwnd = new WindowInteropHelper(w).Handle;
            var ex = GetWindowLongPtr(_menuHwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(_menuHwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_NOACTIVATE | WS_EX_TOPMOST));
            HwndSource.FromHwnd(_menuHwnd)?.AddHook(WndProc);
            Acrylic.ApplyBorderlessSurface(w, _theme == "dark");
        };
        _menuWindow = w;
    }

    /// <summary>Open the drop-down with these rows at <paramref name="anchor"/>, or close it when it is that button's already.</summary>
    private void ToggleMenu(Button anchor, IReadOnlyList<Entry> entries)
    {
        if (_menuAnchor == anchor) { CloseMenu(); return; }
        _menuAnchor = anchor;
        EnsureMenuWindow();
        FillMenu(entries);
        PositionMenu(anchor);
    }

    private void PositionMenu(Button anchor)
    {
        if (_menuWindow == null || _menuBorder == null) return;
        _menuBorder.InvalidateMeasure();
        _menuBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        int mw = (int)Math.Ceiling(_menuBorder.DesiredSize.Width * _scale);
        int mh = (int)Math.Ceiling(_menuBorder.DesiredSize.Height * _scale);
        int gap = (int)Math.Round(MenuGap * _scale);

        bool above = _barRect.Bottom + gap + mh > _work.Bottom && _barRect.Top - gap - mh >= _work.Top;
        int my = above ? _barRect.Top - gap - mh : _barRect.Bottom + gap;

        int anchorLeftPx = _barRect.Left + (int)Math.Round(anchor.TranslatePoint(new Point(0, 0), Bar).X * _scale);
        int mx = anchorLeftPx;
        if (mx + mw > _barRect.Right) mx = Math.Max(_barRect.Left, _barRect.Right - mw);
        mx = Math.Clamp(mx, _work.Left, Math.Max(_work.Left, _work.Right - mw));
        my = Math.Clamp(my, _work.Top, Math.Max(_work.Top, _work.Bottom - mh));

        if (!_menuWindow.IsVisible)
        {
            _menuWindow.Left = -20000;
            _menuWindow.Top = -20000;
            _menuWindow.Show();
        }
        SetWindowPos(_menuHwnd, HWND_TOPMOST, mx, my, mw, mh, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        var menuRect = new RECT { Left = mx, Top = my, Right = mx + mw, Bottom = my + mh };
        Shown?.Invoke(new RECT
        {
            Left = Math.Min(_barRect.Left, menuRect.Left),
            Top = Math.Min(_barRect.Top, menuRect.Top),
            Right = Math.Max(_barRect.Right, menuRect.Right),
            Bottom = Math.Max(_barRect.Bottom, menuRect.Bottom),
        });
    }

    private void CloseMenu()
    {
        bool wasOpen = _menuAnchor != null;
        _menuAnchor = null;
        if (_menuHwnd != IntPtr.Zero) ShowWindow(_menuHwnd, SW_HIDE);
        _menuItems?.Children.Clear();
        if (wasOpen && _visible) Shown?.Invoke(_barRect);
    }

    /// <summary>The drop-down's rows. A group row (inside "更多") swaps in its members behind a back row.</summary>
    private void FillMenu(IReadOnlyList<Entry> entries)
    {
        if (_menuItems == null) return;
        _menuItems.Children.Clear();
        foreach (var e in entries)
        {
            var entry = e;
            AddMenuItem(entry.Icon, entry.Label, entry.More, () =>
            {
                if (entry.Members is { } members)
                {
                    var page = new List<Entry> { new("chevron-left", "返回", () => { FillMenu(entries); if (_menuAnchor != null) PositionMenu(_menuAnchor); }, null) };
                    page.AddRange(MemberEntries(members));
                    FillMenu(page);
                    if (_menuAnchor != null) PositionMenu(_menuAnchor);
                }
                else entry.Run?.Invoke();
            });
        }
    }

    private void AddMenuItem(string iconName, string label, bool more, Action onClick)
    {
        if (_menuItems == null) return;
        var fg = (Brush)Resources["BarFgBrush"];
        var iconFg = (Brush)Resources["BarIconBrush"];
        var content = new DockPanel { LastChildFill = true };
        var icon = new IconImage { Icon = iconName, Size = 16, Brush = iconFg, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(icon, Dock.Left);
        content.Children.Add(icon);
        if (more)
        {
            var caret = new IconImage { Icon = "chevron-right", Size = 10, Brush = iconFg, Thickness = 2, Opacity = 0.65, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(caret, Dock.Right);
            content.Children.Add(caret);
        }
        content.Children.Add(new DWriteText
        {
            Text = label, Foreground = fg, FontSize = 14,
            FontFamily = (FontFamily)FindResource("UiFont"),
            Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
        });
        var btn = new Button { Style = (Style)Resources["MenuButton"], Content = content };
        btn.Click += (_, _) => onClick();
        _menuItems.Children.Add(btn);
    }

    /// <summary>Re-size the bar to its new buttons, staying anchored near the selection.</summary>
    private void Relayout(bool fadeBar = false)
    {
        if (!_visible) return;
        var size = MeasureBar();
        int w = (int)Math.Ceiling(size.Width * _scale);
        int h = (int)Math.Ceiling(size.Height * _scale);
        int px = Math.Clamp(BarLeft(w), _work.Left, Math.Max(_work.Left, _work.Right - w));
        int py = _above ? _barBottom - h : _barRect.Top;
        SetWindowPos(_hwnd, HWND_TOPMOST, px, py, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        _barRect = new RECT { Left = px, Top = py, Right = px + w, Bottom = py + h };
        Shown?.Invoke(_barRect);

        if (!fadeBar) return;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Buttons.BeginAnimation(OpacityProperty, fade);
    }

    private Button AddButton(string iconName, string label, bool showLabel, Action onClick, bool more = false, bool compact = false)
    {
        var fg = (Brush)Resources["BarFgBrush"];
        var iconFg = (Brush)Resources["BarIconBrush"];
        if (Buttons.Children.Count > 0)
        {
            // Hairline that fades out at both ends, so it reads as a soft gap rather than a drawn rule.
            var sep = ((SolidColorBrush)Resources["BarSepBrush"]).Color;
            var fade = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0, sep.R, sep.G, sep.B), 0), new(sep, 0.35), new(sep, 0.65), new(Color.FromArgb(0, sep.R, sep.G, sep.B), 1),
            }, new Point(0, 0), new Point(0, 1));
            fade.Freeze();
            Buttons.Children.Add(new Rectangle { Width = 1, Margin = new Thickness(4, 8, 4, 8), Fill = fade, SnapsToDevicePixels = true });
        }

        // 16 DIP = 24 px at 150 % DPI, i.e. the icon's native grid: pixel-crisp strokes.
        var icon = new IconImage { Icon = iconName, Size = 16, Brush = iconFg, VerticalAlignment = VerticalAlignment.Center };

        var content = new StackPanel { Orientation = Orientation.Horizontal, UseLayoutRounding = true, SnapsToDevicePixels = true };
        content.Children.Add(icon);
        if (showLabel && !string.IsNullOrWhiteSpace(label))
        {
            content.Children.Add(new DWriteText
            {
                Text = label, Foreground = fg, FontSize = 14,
                FontFamily = (FontFamily)FindResource("UiFont"),
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            });
        }
        if (more)
        {
            // Small caret: this button opens a list rather than acting.
            content.Children.Add(new IconImage
            {
                Icon = "chevron-down", Size = 10, Brush = iconFg, Thickness = 2, Opacity = 0.65,
                Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var btn = new Button
        {
            Style = (Style)Resources["BarButton"],
            Content = content,
            ToolTip = showLabel ? null : label,
        };
        if (compact) btn.Padding = new Thickness(7, 0, 7, 0);
        btn.Click += (_, _) => onClick();
        // The hover plate has its own edges; the hairlines touching it step aside while it shows.
        btn.MouseEnter += (_, _) => FadeNeighbourSeparators(btn, 0);
        btn.MouseLeave += (_, _) => FadeNeighbourSeparators(btn, 1);
        Buttons.Children.Add(btn);
        return btn;
    }

    private void FadeNeighbourSeparators(Button btn, double to)
    {
        int i = Buttons.Children.IndexOf(btn);
        foreach (int j in new[] { i - 1, i + 1 })
        {
            if (j < 0 || j >= Buttons.Children.Count || Buttons.Children[j] is not Rectangle r) continue;
            r.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(to == 0 ? 90 : 160)) { EasingFunction = new SineEase() });
        }
    }

    private void Run(ActionDefinition a)
    {
        var sel = _selection;
        HideNow();
        ActionClicked?.Invoke(a, sel);
    }
}
