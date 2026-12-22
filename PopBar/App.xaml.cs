using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Windows;
using Microsoft.Win32;
using PopBar.Actions;
using PopBar.Config;
using PopBar.Core;
using PopBar.Plugins;
using PopBar.Plugins.Builtin;
using PopBar.Sdk;
using PopBar.UI;
using WinForms = System.Windows.Forms;

namespace PopBar;

public partial class App : Application
{
    private const string MutexName = @"Local\PopBar.SingleInstance";
    /// <summary>Second instances pass their request here. Pipes are machine-wide, so the name carries the user and session.</summary>
    private static readonly string PipeName = $"PopBar.Command.{System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value}.{System.Diagnostics.Process.GetCurrentProcess().SessionId}";

    private Mutex? _mutex;
    private WinForms.NotifyIcon? _tray;
    /// <summary>Invisible, activatable window: a WPF ContextMenu opened from the tray only closes on outside clicks when our process is foreground.</summary>
    private Window? _trayAnchor;
    private readonly ConfigStore _store = new();
    private PopupWindow? _popup;
    private SelectionEngine? _engine;
    private SettingsWindow? _settings;
    private PluginManager? _plugins;
    private HotkeyManager? _hotkeys;
    private HttpClient? _http;
    private ProxyManager? _proxies;
    private LlmService? _llm;
    private SettingsHub? _settingsHub;
    private readonly PanelRegistry _panels = new();
    /// <summary>Plugin tray entries in registration order, keyed by their full id ("plugin:item").</summary>
    private readonly List<(string Id, TrayItem Item)> _pluginTrayItems = new();
    /// <summary>Delays a tray left click past the double-click window so a double click (settings) does not also fire the click action.</summary>
    private System.Windows.Threading.DispatcherTimer? _trayClickTimer;
    private System.Windows.Controls.ContextMenu? _trayMenu;
    private DateTime _trayMenuClosedAt;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Build-time helper: regenerate Assets/popbar.ico from the vector logo (tools/make-icon.ps1).
        int ei = Array.IndexOf(e.Args, "--export-icon");
        if (ei >= 0 && ei + 1 < e.Args.Length)
        {
            File.WriteAllBytes(e.Args[ei + 1], UI.LogoArt.BuildIco());
            Shutdown();
            return;
        }

        _mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another instance is running: hand it the request ("--run <trayItemId>", "--install <source>", else open settings), then leave.
            int ri = Array.IndexOf(e.Args, "--run");
            int ii = Array.IndexOf(e.Args, "--install");
            int di = Array.IndexOf(e.Args, "--dev-plugin");
            SendToRunningInstance(ii >= 0 && ii + 1 < e.Args.Length ? InstallCommand + e.Args[ii + 1]
                : di >= 0 && di + 1 < e.Args.Length ? DevCommand + Path.GetFullPath(e.Args[di + 1])
                : ri >= 0 && ri + 1 < e.Args.Length ? e.Args[ri + 1] : "");
            Shutdown();
            return;
        }
        // Listen right away: a request arriving during startup is queued on the dispatcher and runs once startup is done.
        ListenForCommands();

        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log.Error("unhandled", ex.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, ex) => { Log.Error("dispatcher", ex.Exception); ex.Handled = true; };
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Error("task", ex.Exception); ex.SetObserved(); };

        _store.Load();
        _store.Changed += OnConfigChanged;
        ApplyAutoStart(_store.Current.AutoStart);
        Core.JavaAccessBridgeSetup.Apply(_store.Current.JavaAccessBridge);
        ThemeManager.BlurOpacity = _store.Current.BlurOpacity;
        ThemeManager.Apply(_store.Current.Theme);
        UI.Frost.Install();

        _popup = new PopupWindow();
        _popup.GroupOf = a => _plugins?.GroupOf(a);
        _popup.Preload();

        // Plugin infrastructure.
        _proxies = new ProxyManager(_store);
        _http = _proxies.Main;
        _llm = new LlmService(_store, _proxies);
        _hotkeys = new HotkeyManager();
        var services = new HostServices
        {
            Store = _store,
            Dispatcher = Dispatcher,
            Llm = _llm,
            Proxies = _proxies,
            Hotkeys = _hotkeys,
            Panels = _panels,
            AddTrayItem = (id, item) => _pluginTrayItems.Add((id, item)),
            RemoveTrayItems = plugin => _pluginTrayItems.RemoveAll(i => i.Id.StartsWith(plugin + ":", StringComparison.OrdinalIgnoreCase)),
            ShowPopup = ctx => _engine?.ShowExternal(ctx),
            OpenSettings = pluginId => Dispatcher.InvokeAsync(() => ShowSettings(pluginId)),
            RunAction = (id, ctx) => _plugins!.ExecuteAsync(id, ctx),
            ResyncActions = id => _plugins?.Resync(id),
        };
        _plugins = new PluginManager(_store, id => new PluginHost(id, services));
        _plugins.ActionFailed += (action, ctx, ex) => Dispatcher.InvokeAsync(() => ShowActionError(action, ctx, ex));
        _settingsHub = services.SettingsHub;
        _plugins.Load(new IPopBarPlugin[] { new TranslatePlugin(), new AiPlugin(), new OcrPlugin(), new PopBar.Plugins.Builtin.Screenshot.ScreenshotPlugin(), new SendToPlugin(), new QrPlugin(), new CodecPlugin(), new NotesPlugin(), new ScreenTranslatePlugin() });

        _engine = new SelectionEngine(_store, _popup, Dispatcher, _plugins, _panels);
        _engine.Start();
        RegisterTriggerHotkey(_store.Current);

        CreateTray();

        Log.Info($"PopBar started, config in {ConfigStore.Dir}");
        int dev = Array.IndexOf(e.Args, "--dev-plugin");
        if (dev >= 0 && dev + 1 < e.Args.Length) LoadDevPlugin(e.Args[dev + 1]);
        int install = Array.IndexOf(e.Args, "--install");
        if (install >= 0 && install + 1 < e.Args.Length) InstallPlugin(e.Args[install + 1]);
        else if (_store.IsFirstRun || e.Args.Contains("--settings")) ShowSettings();
    }

    /// <summary>Prefix of a forwarded "--dev-plugin" request.</summary>
    private const string DevCommand = "--dev-plugin ";

    /// <summary><c>PopBar.exe --dev-plugin &lt;build folder&gt;</c>: load (or reload) a plugin under development, see <see cref="PluginManager.LoadDev"/>.</summary>
    private void LoadDevPlugin(string folder)
    {
        try
        {
            var loaded = _plugins!.LoadDev(folder);
            var failed = _plugins.LoadFailures.Where(f => f.Path.StartsWith(Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase)).ToList();
            _tray?.ShowBalloonTip(3000, "PopBar 开发插件",
                loaded.Count > 0 ? "已加载：" + string.Join("、", loaded.Select(l => l.Plugin.Name + (l.Error != null ? "（初始化失败：" + l.Error + "）" : "")))
                : failed.Count > 0 ? "没有加载：" + failed[0].Error
                : "目录里没有插件：" + folder, WinForms.ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            Log.Error("--dev-plugin " + folder, ex);
            _tray?.ShowBalloonTip(3000, "PopBar 开发插件", "加载失败：" + ex.Message, WinForms.ToolTipIcon.Error);
        }
    }

    /// <summary>A plugin action failed without saying so itself: a small panel at the selection with the reason.</summary>
    private void ShowActionError(PluginAction action, SelectionContext ctx, Exception ex)
    {
        try
        {
            var p = new PanelWindow(new PanelOptions { Title = action.Label, Icon = action.Icon, ShowTextArea = false, Width = 380 }, ThemeManager.Effective);
            _panels.Add(p);
            p.ShowAt(ctx.ScreenX, ctx.ScreenY, ctx.Area);
            p.SetError("执行失败：" + Errors.Describe(ex));
        }
        catch (Exception e) { Log.Error("action error panel", e); }
    }

    /// <summary>Prefix of a forwarded "--install" request; tray item ids ("plugin:item") never start with it.</summary>
    private const string InstallCommand = "--install ";

    /// <summary><c>PopBar.exe --install &lt;.zip / .dll / GitHub repository&gt;</c>: the plugins page installs it (after the usual confirmation).</summary>
    private void InstallPlugin(string source)
    {
        Log.Info("--install " + source);
        ShowSettings();
        _settings?.InstallPlugin(source);
    }

    // ------------------------------------------------------------------ tray

    private void CreateTray()
    {
        _tray = new WinForms.NotifyIcon
        {
            Text = "PopBar",
            Icon = LoadTrayIcon(),
            Visible = true,
        };
        _tray.MouseUp += (_, e) => { if (e.Button == WinForms.MouseButtons.Right) Dispatcher.InvokeAsync(ShowTrayMenu); };
        // MouseClick (unlike MouseUp) is suppressed for the second click of a double click.
        _tray.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) Dispatcher.InvokeAsync(OnTrayLeftClick); };
        _tray.DoubleClick += (_, _) => Dispatcher.InvokeAsync(() => { _trayClickTimer?.Stop(); ShowSettings(); });
    }

    /// <summary>
    /// Left click runs whatever the user picked (<see cref="AppConfig.TrayClick"/>). Opening settings happens at once since
    /// a double click lands on the same window anyway; any other action waits out the double-click time first.
    /// </summary>
    private void OnTrayLeftClick()
    {
        var cmd = _store.Current.TrayClick;
        if (string.IsNullOrWhiteSpace(cmd) || cmd == "settings") { ShowSettings(); return; }
        if (_trayClickTimer == null)
        {
            _trayClickTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(WinForms.SystemInformation.DoubleClickTime) };
            _trayClickTimer.Tick += (_, _) =>
            {
                _trayClickTimer.Stop();
                if (!RunTrayCommand(_store.Current.TrayClick)) ShowSettings();
            };
        }
        _trayClickTimer.Stop();
        _trayClickTimer.Start();
    }

    /// <summary>"settings", "menu" or a plugin tray item id. False when nothing matches (e.g. the plugin was disabled).</summary>
    private bool RunTrayCommand(string cmd)
    {
        if (cmd == "settings") { ShowSettings(); return true; }
        if (cmd == "menu") { ShowTrayMenu(); return true; }
        var item = _pluginTrayItems.FirstOrDefault(i => string.Equals(i.Id, cmd, StringComparison.OrdinalIgnoreCase));
        if (item.Item == null) { Log.Warn("tray command unknown: " + cmd); return false; }
        try { item.Item.Callback(); } catch (Exception ex) { Log.Error("tray command " + cmd, ex); }
        return true;
    }

    /// <summary>The tray menu is PopBar's own styled ContextMenu (icons, rounded, theme-aware), rebuilt on every open.</summary>
    private void ShowTrayMenu()
    {
        // Clicking the icon while the menu is open closes it (outside click, on the mouse-down) a moment before this runs:
        // that click meant "close", so do not reopen. Same when the menu is somehow still open: toggle it off.
        if (_trayMenu is { IsOpen: true }) { _trayMenu.IsOpen = false; return; }
        if ((DateTime.UtcNow - _trayMenuClosedAt).TotalMilliseconds < 400) return;
        _trayAnchor ??= new Window
        {
            Width = 1, Height = 1, Left = -10000, Top = -10000, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, AllowsTransparency = true, Background = System.Windows.Media.Brushes.Transparent, Opacity = 0,
        };
        var menu = BuildTrayMenu();
        UI.Frost.PrepareAtCursor(); // blur the monitor before the menu covers it
        _trayAnchor.Show();
        _trayAnchor.Activate();
        PlaceTrayMenu(menu, _trayAnchor);
        // IsOpen flips to false the instant the menu is dismissed; the Closed event only fires after the fade-out,
        // which is later than the tray's mouse-up, so the close time is taken from the property change.
        var isOpen = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(System.Windows.Controls.ContextMenu.IsOpenProperty, typeof(System.Windows.Controls.ContextMenu));
        EventHandler onIsOpen = (_, _) => { if (!menu.IsOpen) _trayMenuClosedAt = DateTime.UtcNow; };
        isOpen.AddValueChanged(menu, onIsOpen);
        menu.Closed += (_, _) => { isOpen.RemoveValueChanged(menu, onIsOpen); _trayAnchor.Hide(); if (ReferenceEquals(_trayMenu, menu)) _trayMenu = null; };
        _trayMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>
    /// Hang the menu off the taskbar next to the icon, like the shell's own menus, rather than off the cursor (which
    /// moved it with every click position). The invisible anchor window is laid over the icon and the menu opens on
    /// its far side from the taskbar; without an icon rect it falls back to the cursor.
    /// </summary>
    private void PlaceTrayMenu(System.Windows.Controls.ContextMenu menu, Window anchor)
    {
        if (_tray == null || Native.TrayIconLocator.GetRect(_tray) is not { } icon)
        {
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            return;
        }
        var hwnd = new System.Windows.Interop.WindowInteropHelper(anchor).Handle;
        Native.NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, icon.Left, icon.Top, icon.Width, icon.Height,
            Native.NativeMethods.SWP_NOZORDER | Native.NativeMethods.SWP_NOACTIVATE);
        var (work, _) = Native.NativeMethods.GetMonitorAt(icon.Left + icon.Width / 2, icon.Top + icon.Height / 2);
        menu.PlacementTarget = anchor;
        // The menu template keeps MenuShadowRoom around the card for its shadow: pull that back so the card itself
        // lines up with the icon's edge and sits MenuGap away from the taskbar.
        (menu.Placement, menu.HorizontalOffset, menu.VerticalOffset) =
            icon.Bottom <= work.Top ? (System.Windows.Controls.Primitives.PlacementMode.Bottom, -MenuShadowRoom, MenuGap - MenuShadowRoom) : // taskbar on top
            icon.Right <= work.Left ? (System.Windows.Controls.Primitives.PlacementMode.Right, MenuGap - MenuShadowRoom, -MenuShadowRoom) :
            icon.Left >= work.Right ? (System.Windows.Controls.Primitives.PlacementMode.Left, MenuShadowRoom - MenuGap, -MenuShadowRoom) :
            (System.Windows.Controls.Primitives.PlacementMode.Top, -MenuShadowRoom, MenuShadowRoom - MenuGap);                              // bottom, and auto-hide
    }

    /// <summary>Margin of the ContextMenu template's root grid (Themes/Modern.xaml), room for the shadow.</summary>
    private const double MenuShadowRoom = 10;
    private const double MenuGap = 4;

    /// <summary>
    /// The plugin entries the menu lists: the user's choice (<see cref="AppConfig.TrayMenuItems"/>) or the entries shown
    /// by default, only those that support the menu, capped.
    /// </summary>
    private List<TrayItem> TrayMenuEntries(AppConfig cfg)
    {
        var menuable = _pluginTrayItems.Where(i => i.Item.InMenu).ToList();
        var chosen = cfg.TrayMenuItems == null
            ? menuable.Where(i => i.Item.InMenuByDefault)
            : cfg.TrayMenuItems.Select(id => menuable.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase)))
                .Where(i => i.Item != null);
        return chosen.Take(AppConfig.MaxTrayMenuItems).Select(i => i.Item).ToList();
    }

    private System.Windows.Controls.ContextMenu BuildTrayMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu();
        var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");

        System.Windows.Controls.MenuItem Item(string label, string? icon, Action onClick, System.Windows.Media.Brush? brush = null)
        {
            var mi = new System.Windows.Controls.MenuItem { Header = label };
            if (icon != null) mi.Icon = new UI.IconImage { Icon = icon, Size = 16, Brush = brush ?? muted };
            mi.Click += (_, _) => { try { onClick(); } catch (Exception ex) { Log.Error("tray item", ex); } };
            return mi;
        }

        bool enabled = _store.Current.Enabled;
        menu.Items.Add(Item(enabled ? "已启用 · 点击暂停" : "已暂停 · 点击启用", enabled ? "toggle-right" : "toggle-left",
            () => _store.Update(c => c.Enabled = !c.Enabled), enabled ? accent : muted));

        var shown = TrayMenuEntries(_store.Current);
        if (shown.Count > 0)
        {
            menu.Items.Add(new System.Windows.Controls.Separator());
            foreach (var t in shown) menu.Items.Add(Item(t.Label, t.Icon ?? "circle", t.Callback));
        }
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(Item("设置…", "settings", () => ShowSettings()));
        menu.Items.Add(Item("退出", "power", ExitApp));
        return menu;
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            using var ms = new MemoryStream(UI.LogoArt.BuildIco());
            return new System.Drawing.Icon(ms, WinForms.SystemInformation.SmallIconSize);
        }
        catch (Exception ex) { Log.Warn("tray icon fallback: " + ex.Message); }
        return System.Drawing.SystemIcons.Application;
    }

    private const string TriggerHotkeyId = "popbar:trigger";

    private void RegisterTriggerHotkey(AppConfig cfg)
    {
        if (_hotkeys == null) return;
        _hotkeys.Unregister(TriggerHotkeyId);
        if (!string.IsNullOrWhiteSpace(cfg.TriggerHotkey)
            && !_hotkeys.Register(TriggerHotkeyId, cfg.TriggerHotkey, () => _engine?.TriggerByHotkey()))
            Log.Warn($"trigger hotkey '{cfg.TriggerHotkey}' unavailable");
    }

    private void OnConfigChanged(AppConfig cfg)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _settings?.RefreshFromStore();
            ApplyAutoStart(cfg.AutoStart);
            Core.JavaAccessBridgeSetup.Apply(cfg.JavaAccessBridge);
            ThemeManager.BlurOpacity = cfg.BlurOpacity;
            ThemeManager.Apply(cfg.Theme);
            _plugins?.ApplyEnabled(cfg);
            RegisterTriggerHotkey(cfg);
        });
    }

    public void ShowSettings(string? pluginId = null)
    {
        try { ShowSettingsCore(pluginId); }
        catch (Exception ex) { Log.Error("open settings failed", ex); }
    }

    private void ShowSettingsCore(string? pluginId)
    {
        if (_settings == null)
        {
            _settings = new SettingsWindow(_store, _plugins!, _llm!, _settingsHub!, () => _pluginTrayItems.ToList(), _http!);
            _settings.Closed += (_, _) =>
            {
                _settings = null;
                _plugins?.RefreshActions();
                _plugins?.SyncConfig();
            };
            _settings.Show();
        }
        else
        {
            if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
            _settings.Show();
        }
        if (pluginId != null) _settings.ShowPluginsPage(pluginId);
        _settings.Activate();
    }

    /// <summary>One line per connection: a tray-item id to run (PopBar.exe --run ocr:capture), "--install &lt;source&gt;", or empty to open settings.</summary>
    private void ListenForCommands()
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                string cmd;
                try
                {
                    using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                    server.WaitForConnection();
                    using var reader = new StreamReader(server);
                    cmd = (reader.ReadLine() ?? "").Trim();
                }
                catch (Exception ex) { Log.Error("command pipe", ex); Thread.Sleep(1000); continue; }
                Dispatcher.InvokeAsync(() =>
                {
                    if (cmd.Length == 0) { ShowSettings(); return; }
                    if (cmd.StartsWith(InstallCommand, StringComparison.Ordinal)) { InstallPlugin(cmd[InstallCommand.Length..].Trim()); return; }
                    if (cmd.StartsWith(DevCommand, StringComparison.Ordinal)) { LoadDevPlugin(cmd[DevCommand.Length..].Trim()); return; }
                    Log.Info("--run " + cmd);
                    RunTrayCommand(cmd);
                });
            }
        }) { IsBackground = true, Name = "PopBar.Commands" };
        t.Start();
    }

    private static void SendToRunningInstance(string cmd)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(5000); // the first instance may still be starting
            using var writer = new StreamWriter(client);
            writer.WriteLine(cmd);
        }
        catch (Exception ex) { Log.Warn("could not reach the running instance: " + ex.Message); }
    }

    // ------------------------------------------------------------------ autostart

    private static void ApplyAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            var exe = Environment.ProcessPath;
            if (enable && exe != null) key.SetValue("PopBar", $"\"{exe}\"");
            else if (!enable) key.DeleteValue("PopBar", throwOnMissingValue: false);
        }
        catch (Exception ex) { Log.Error("autostart", ex); }
    }

    // ------------------------------------------------------------------ shutdown

    private void ExitApp()
    {
        Log.Info("exiting");
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        _engine?.Dispose();
        _plugins?.Dispose();
        _hotkeys?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
