using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using VHelper.Hardware;
using VHelper.Services;
using VHelper.UI;
using WinForms = System.Windows.Forms;

namespace VHelper;

public partial class App : System.Windows.Application
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private Mutex? _singleInstanceMutex;
    private WinForms.NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private OsdWindow? _osdWindow;
    private HudOverlayWindow? _hudWindow;

    private ConfigService _configService = null!;
    private LocalizationService _localizationService = null!;
    private StartupService _startupService = null!;

    private HpWmiClient _wmiClient = null!;
    private WatchdogManager _watchdogManager = null!;
    private SensorService _sensorService = null!;
    private FanFailsafeGuard _fanGuard = null!;
    private PowerService _powerService = null!;
    private BatteryLimitService _batteryService = null!;
    private HpServiceManager _hpServiceManager = null!;
    private DisplayRefreshService _displayService = null!;

    private int? _lastTrayTempRounded;
    private bool _lastTrayWasTempMode;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Headless external watchdog mode: monitors parent PID and restores BIOS Auto fans if killed
        if (e.Args.Length >= 4 && string.Equals(e.Args[0], "--watchdog", StringComparison.OrdinalIgnoreCase))
        {
            int code = WatchdogManager.RunWatchdogMain(e.Args);
            Environment.Exit(code);
            return;
        }

        // Headless automated self-test mode (non-destructive)
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
        {
            int code = SelfTestRunner.Run();
            Environment.Exit(code);
            return;
        }

        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "VHelper_SingleInstance_Mutex_8BD4", out bool isNewInstance);
        if (!isNewInstance)
        {
            Shutdown();
            return;
        }

        bool startMinimizedArg = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        _configService = new ConfigService();
        _localizationService = new LocalizationService(this);
        _localizationService.ApplyLanguage(_configService.Current.Language);
        _startupService = new StartupService();

        _wmiClient = new HpWmiClient();
        _watchdogManager = new WatchdogManager();
        _sensorService = new SensorService(_wmiClient);
        _fanGuard = new FanFailsafeGuard(_wmiClient, _watchdogManager);
        _powerService = new PowerService();
        _batteryService = new BatteryLimitService(_wmiClient);
        _hpServiceManager = new HpServiceManager();
        _displayService = new DisplayRefreshService();

        _osdWindow = new OsdWindow();
        _hudWindow = new HudOverlayWindow();

        // Global managed crash handlers -> immediately restore BIOS Auto fans
        AppDomain.CurrentDomain.UnhandledException += (_, _) => SafeEmergencyAutoRestore();
        DispatcherUnhandledException += (_, args) =>
        {
            SafeEmergencyAutoRestore();
            args.Handled = false;
        };
        TaskScheduler.UnobservedTaskException += (_, _) => SafeEmergencyAutoRestore();

        _mainWindow = new MainWindow(
            _configService,
            _localizationService,
            _startupService,
            _wmiClient,
            _sensorService,
            _fanGuard,
            _powerService,
            _batteryService,
            _hpServiceManager,
            _displayService,
            _osdWindow,
            _hudWindow,
            UpdateTrayTelemetry);

        SetupTrayIcon();
        _localizationService.LanguageChanged += (_, _) => RebuildTrayMenu();

        if (!startMinimizedArg && !_configService.Current.StartMinimized)
        {
            _mainWindow.ShowNearTray();
        }
    }

    private void SafeEmergencyAutoRestore()
    {
        try { _fanGuard?.SwitchToAuto(); } catch { }
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = CreateVictusTrayIcon(),
            Text = "V-Helper (HP Victus)",
            Visible = true
        };

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == WinForms.MouseButtons.Left)
            {
                ToggleMainWindow();
            }
        };

        RebuildTrayMenu();
    }

    private void RebuildTrayMenu()
    {
        if (_trayIcon == null) return;

        var menu = new WinForms.ContextMenuStrip();
        var showText = _localizationService.GetString("Tray_ShowHide", "Show / Hide V-Helper");
        var autoFanText = _localizationService.GetString("Tray_AutoFan", "Fans: Auto (BIOS)");
        var langText = _localizationService.GetString("Tray_SwitchLanguage", "Switch Language (TR/EN)");
        var exitText = _localizationService.GetString("Tray_Exit", "Exit");

        menu.Items.Add(showText, null, (_, _) => ToggleMainWindow());
        menu.Items.Add(autoFanText, null, (_, _) => _fanGuard.SwitchToAuto());
        menu.Items.Add(langText, null, (_, _) =>
        {
            var nextLang = _configService.Current.Language == "tr" ? "en" : "tr";
            _configService.Current.Language = nextLang;
            _configService.Save();
            _localizationService.ApplyLanguage(nextLang);
        });
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitText, null, (_, _) => ExitApplication());

        _trayIcon.ContextMenuStrip = menu;
    }

    public void ToggleMainWindow()
    {
        if (_mainWindow == null) return;

        if (_mainWindow.IsVisible)
            _mainWindow.Hide();
        else
            _mainWindow.ShowNearTray();
    }

    public void ExitApplication()
    {
        try { _fanGuard?.Dispose(); } catch { }
        try { _watchdogManager?.Dispose(); } catch { }
        try { _sensorService?.Dispose(); } catch { }
        try { _wmiClient?.Dispose(); } catch { }

        try { _hudWindow?.Close(); } catch { }
        try { _osdWindow?.Close(); } catch { }

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _mainWindow?.AllowRealClose();
        _mainWindow?.Close();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }

    public void UpdateTrayTelemetry(double? cpuTempC, double? gpuTempC, int? maxFanRpm, bool showTempIcon)
    {
        if (_trayIcon == null) return;

        // NotifyIcon.Text limit on Windows is strictly 63 characters
        string cpuStr = cpuTempC.HasValue ? $"{cpuTempC.Value:0}°C" : "--";
        string gpuStr = gpuTempC.HasValue ? $"{gpuTempC.Value:0}°C" : "--";
        string fanStr = maxFanRpm.HasValue ? $"{maxFanRpm.Value}" : "--";
        string tooltip = $"V-Helper | CPU {cpuStr} | GPU {gpuStr} | {fanStr} RPM";
        if (tooltip.Length > 63) tooltip = tooltip[..63];
        _trayIcon.Text = tooltip;

        if (showTempIcon && cpuTempC.HasValue)
        {
            int rounded = Math.Clamp((int)Math.Round(cpuTempC.Value), 0, 99);
            if (!_lastTrayWasTempMode || _lastTrayTempRounded != rounded)
            {
                var oldIcon = _trayIcon.Icon;
                _trayIcon.Icon = CreateTempTrayIcon(rounded);
                oldIcon?.Dispose();
                _lastTrayTempRounded = rounded;
                _lastTrayWasTempMode = true;
            }
        }
        else if (_lastTrayWasTempMode)
        {
            var oldIcon = _trayIcon.Icon;
            _trayIcon.Icon = CreateVictusTrayIcon();
            oldIcon?.Dispose();
            _lastTrayTempRounded = null;
            _lastTrayWasTempMode = false;
        }
    }

    private static Icon CreateTempTrayIcon(int tempC)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        Color accent = tempC >= 80
            ? Color.FromArgb(255, 248, 113, 113)  // Red >= 80°C
            : tempC >= 65
                ? Color.FromArgb(255, 251, 191, 36) // Amber 65-79°C
                : Color.FromArgb(255, 56, 189, 248); // Cyan < 65°C

        using var bgBrush = new SolidBrush(Color.FromArgb(255, 17, 20, 27));
        using var borderPen = new Pen(accent, 2f);
        g.FillRectangle(bgBrush, 1, 1, 30, 30);
        g.DrawRectangle(borderPen, 1, 1, 29, 29);

        string text = tempC.ToString();
        using var font = new Font("Segoe UI", 13.5f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(accent);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };
        g.DrawString(text, font, textBrush, new RectangleF(0, 1, 32, 31), sf);

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static Icon CreateVictusTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(255, 22, 27, 36));
        using var borderPen = new Pen(Color.FromArgb(255, 56, 189, 248), 2f);
        g.FillEllipse(bgBrush, 2, 2, 28, 28);
        g.DrawEllipse(borderPen, 2, 2, 28, 28);

        using var vPen = new Pen(Color.FromArgb(255, 56, 189, 248), 3f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        g.DrawLines(vPen, new[]
        {
            new PointF(9, 10),
            new PointF(16, 23),
            new PointF(23, 10)
        });

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }
}
