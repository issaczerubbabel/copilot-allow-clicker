using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CopilotAllowClicker;

/// <summary>System tray icon, menu, global pause hotkey and notifications.</summary>
public sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly Logger _log = new();
    private readonly Watcher _watcher;
    private readonly HotkeyWindow _hotkey;
    private readonly SynchronizationContext _ui;
    private readonly string _configPath;
    private volatile Config _config;
    private volatile bool _paused;

    private readonly ToolStripMenuItem _statusItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _pauseItem = new();
    private readonly ToolStripMenuItem _autoItem = new("Mode: auto-click (with delay)");
    private readonly ToolStripMenuItem _alertItem = new("Mode: alert only");

    public TrayApp(bool startPaused, bool alertOnly)
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
        _config = LoadConfig();
        if (alertOnly) _config.Mode = ClickMode.AlertOnly;
        _paused = startPaused;

        var menu = new ContextMenuStrip();
        _pauseItem.Click += (_, _) => TogglePause();
        _autoItem.Click += (_, _) => SetMode(ClickMode.AutoClick);
        _alertItem.Click += (_, _) => SetMode(ClickMode.AlertOnly);
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(_autoItem);
        menu.Items.Add(_alertItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Scan VS Code now (writes to log)", null, (_, _) => { _watcher!.RequestScan(); ShowTip("Scanning", "Results go to the log. Opening it in a few seconds."); OpenLogSoon(); });
        menu.Items.Add("Open log", null, (_, _) => Open(_log.Path));
        menu.Items.Add("Open config", null, (_, _) => Open(_configPath));
        menu.Items.Add("Reload config", null, (_, _) => { _config = LoadConfig(); RefreshMenu(); ShowTip("Config reloaded", $"Mode: {_config.Mode}"); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => TogglePause();

        _hotkey = new HotkeyWindow(TogglePause);
        if (!_hotkey.Register(_config.PauseHotkey))
            _log.Write($"Could not register the pause hotkey '{_config.PauseHotkey}'. Another app may be using it. Use the tray menu instead.");

        _watcher = new Watcher(() => _config, () => _paused, _log);
        _watcher.Alert += (title, body) => _ui.Post(_ => ShowTip(title, body), null);
        _watcher.Start();

        RefreshMenu();
        _log.Write($"Started. Mode={_config.Mode}, paused={_paused}, delay={_config.ClickDelaySeconds}s, labels=[{string.Join(", ", _config.ClickLabels)}]");
        ShowTip("Copilot Allow Clicker is running",
            _config.Mode == ClickMode.AutoClick
                ? $"Auto-clicks Copilot's \"Allow Once\" after {_config.ClickDelaySeconds}s. {_config.PauseHotkey} pauses."
                : "Alert only: it will tell you when Copilot is waiting.");
    }

    private Config LoadConfig()
    {
        try
        {
            if (!File.Exists(_configPath))
            {
                var example = Path.Combine(AppContext.BaseDirectory, "config.example.json");
                if (File.Exists(example)) File.Copy(example, _configPath);
                else File.WriteAllText(_configPath, new Config().ToJson());
            }
            return Config.Parse(File.ReadAllText(_configPath));
        }
        catch (Exception ex)
        {
            _log.Write("Config error, falling back to ALERT ONLY with defaults: " + ex.Message);
            ShowTip("Config error", "config.json could not be read, so the app is in alert-only mode. Check the log.");
            return new Config { Mode = ClickMode.AlertOnly };
        }
    }

    private void TogglePause()
    {
        _paused = !_paused;
        _log.Write(_paused ? "Paused (alerts only)." : "Resumed.");
        RefreshMenu();
        ShowTip(_paused ? "Paused" : "Resumed", _paused ? "No clicks until you resume. You'll still get alerts." : $"Mode: {_config.Mode}");
    }

    private void SetMode(ClickMode mode)
    {
        _config.Mode = mode;
        _log.Write("Mode set to " + mode + " (not saved to config.json).");
        RefreshMenu();
    }

    private void RefreshMenu()
    {
        var state = _paused ? "Paused" : _config.Mode == ClickMode.AutoClick ? "Auto-clicking" : "Alert only";
        _statusItem.Text = "Copilot Allow Clicker: " + state;
        _pauseItem.Text = (_paused ? "Resume" : "Pause") + $"  ({_config.PauseHotkey})";
        _autoItem.Checked = _config.Mode == ClickMode.AutoClick;
        _alertItem.Checked = _config.Mode == ClickMode.AlertOnly;
        if (_tray is not null) _tray.Text = Trim("Copilot Allow Clicker: " + state, 63);
    }

    private void ShowTip(string title, string body)
    {
        if (_tray is null) return;
        _tray.BalloonTipTitle = Trim(title, 63);
        _tray.BalloonTipText = Trim(string.IsNullOrWhiteSpace(body) ? " " : body, 255);
        _tray.ShowBalloonTip(5000);
    }

    private void OpenLogSoon()
    {
        var t = new System.Windows.Forms.Timer { Interval = 4000 };
        t.Tick += (_, _) => { t.Stop(); t.Dispose(); Open(_log.Path); };
        t.Start();
    }

    private static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    protected override void ExitThreadCore()
    {
        _log.Write("Exiting.");
        _watcher.Dispose();
        _hotkey.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        base.ExitThreadCore();
    }
}

/// <summary>Hidden window that receives WM_HOTKEY for the global pause hotkey.</summary>
internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int Id = 0xC0F1;
    private readonly Action _onHotkey;
    private bool _registered;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public HotkeyWindow(Action onHotkey)
    {
        _onHotkey = onHotkey;
        CreateHandle(new CreateParams());
    }

    public bool Register(string text)
    {
        if (!Rules.TryParseHotkey(text, out var mods, out var vk)) return false;
        const uint MOD_NOREPEAT = 0x4000;
        _registered = RegisterHotKey(Handle, Id, mods | MOD_NOREPEAT, vk);
        return _registered;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && (int)m.WParam == Id) _onHotkey();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_registered) UnregisterHotKey(Handle, Id);
        DestroyHandle();
    }
}
