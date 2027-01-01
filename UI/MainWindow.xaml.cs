using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using VHelper.Hardware;
using VHelper.Services;
using WinForms = System.Windows.Forms;

namespace VHelper.UI;

public partial class MainWindow : Window
{
    private static readonly string[] HudCorners = ["TopRight", "TopLeft", "BottomLeft", "BottomRight"];

    private readonly ConfigService _configService;
    private readonly LocalizationService _localizationService;
    private readonly StartupService _startupService;
    private readonly HpWmiClient _wmiClient;
    private readonly SensorService _sensorService;
    private readonly FanFailsafeGuard _fanGuard;
    private readonly PowerService _powerService;
    private readonly BatteryLimitService _batteryService;
    private readonly HpServiceManager _hpServiceManager;
    private readonly DisplayRefreshService _displayService;
    private readonly OsdWindow _osdWindow;
    private readonly HudOverlayWindow _hudWindow;
    private readonly Action<double?, double?, int?, bool> _updateTrayTelemetry;
    private readonly WmiProbeService _probeService = new();
    private readonly DispatcherTimer _telemetryTimer;

    private LiveTelemetrySnapshot? _latestSnapshot;
    private GpuModeResult _gpuModeState = new(false, GpuSwitchMode.Unknown, 4, 0);
    private DisplayRefreshInfo _displayInfo = new(60, 60, 144, [60, 144]);
    private bool? _lastAcOnline;
    private bool _allowRealClose;
    private bool _isInitializing = true;
    private bool _isSampling;
    private bool _isCalibrating;
    private bool _showingCurvePanel;

    private int[] _curveTemps = [.. FanCurveEvaluator.DefaultTemps];
    private int[] _curveLevels = [.. FanCurveEvaluator.DefaultLevels];
    private int _draggingNodeIndex = -1;
    private int _hoveredNodeIndex = -1;

    private const double CurvePlotLeft = 38.0;
    private const double CurvePlotRight = 334.0;
    private const double CurvePlotTop = 10.0;
    private const double CurvePlotBottom = 156.0;
    private const double CurveMinTemp = 30.0;
    private const double CurveMaxTemp = 90.0;
    private const double CurveMinLevel = 18.0;
    private const double CurveMaxLevel = 54.0;

    public MainWindow(
        ConfigService configService,
        LocalizationService localizationService,
        StartupService startupService,
        HpWmiClient wmiClient,
        SensorService sensorService,
        FanFailsafeGuard fanGuard,
        PowerService powerService,
        BatteryLimitService batteryService,
        HpServiceManager hpServiceManager,
        DisplayRefreshService displayService,
        OsdWindow osdWindow,
        HudOverlayWindow hudWindow,
        Action<double?, double?, int?, bool> updateTrayTelemetry)
    {
        _configService = configService;
        _localizationService = localizationService;
        _startupService = startupService;
        _wmiClient = wmiClient;
        _sensorService = sensorService;
        _fanGuard = fanGuard;
        _powerService = powerService;
        _batteryService = batteryService;
        _hpServiceManager = hpServiceManager;
        _displayService = displayService;
        _osdWindow = osdWindow;
        _hudWindow = hudWindow;
        _updateTrayTelemetry = updateTrayTelemetry;

        InitializeComponent();

        ChkOsd.IsChecked = _configService.Current.OsdEnabled;
        ChkHud.IsChecked = _configService.Current.HudOverlayEnabled;
        ChkBatteryLimit.IsChecked = _configService.Current.BatteryLimitEnabled;
        ChkAutoAcDc.IsChecked = _configService.Current.AutoAcDcEnabled;
        ChkTrayTempIcon.IsChecked = _configService.Current.TrayTempIconEnabled;
        ChkCurveSnap.IsChecked = _configService.Current.CurveSnapToGrid;
        ChkStartWithWindows.IsChecked = _startupService.IsEnabled();

        _lastAcOnline = WinForms.SystemInformation.PowerStatus.PowerLineStatus == WinForms.PowerLineStatus.Online;
        SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;

        _fanGuard.ZeroRpmStateChanged += (_, active) => _ = Dispatcher.BeginInvoke(() =>
            ShowOsd(_localizationService.GetString(active ? "Osd_ZeroRpmOn" : "Osd_ZeroRpmWake",
                active ? "0 RPM (<50°C)" : "Fans Resumed"), icon: active ? "🔇" : "❄"));

        _batteryService.Configure(_configService.Current.BatteryLimitEnabled, _configService.Current.BatteryChargeLimit);
        _batteryService.BatteryNotification += (_, resKey) => _ = Dispatcher.BeginInvoke(() =>
            ShowOsd(_localizationService.GetString(resKey, "Battery 80%"), icon: "⚡"));

        LoadCurveSlidersFromConfig();
        UpdateSliderLabel();
        UpdateHudCornerButton();
        UpdateModeAndFanButtons();
        UpdateBatteryBadge();
        RedrawCurveGraph();
        _isInitializing = false;

        _fanGuard.StateChanged += (_, _) => _ = Dispatcher.BeginInvoke(UpdateModeAndFanButtons);
        _fanGuard.FailsafeTriggered += (_, args) => _ = Dispatcher.BeginInvoke(() =>
        {
            ShowFailsafeBanner(args);
            string msg = _localizationService.GetString(args.ReasonKey, args.Details);
            ShowOsd(msg, args.Details, "⚠");
        });

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _telemetryTimer.Tick += async (_, _) => await RefreshTelemetryTickAsync();

        Loaded += async (_, _) =>
        {
            PositionNearTray();
            await LoadInitialHardwareStateAsync();
            await RefreshTelemetryTickAsync();
            EnsureBackgroundTimerState();

            if (_configService.Current.HudOverlayEnabled)
            {
                _hudWindow.ShowOverlay(_configService.Current.HudCorner);
            }
        };

        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible)
            {
                _displayInfo = await Task.Run(() => _displayService.GetInfo());
                UpdateDisplayRefreshUi();
                await RefreshTelemetryTickAsync();
            }
            EnsureBackgroundTimerState();
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Hide();
        };

        _localizationService.LanguageChanged += (_, _) =>
        {
            UpdateSliderLabel();
            UpdateHudCornerButton();
            UpdateModeAndFanButtons();
            UpdateGpuMuxUi();
            UpdateBatteryBadge();
            RefreshHpServiceCountsUi();
            if (_latestSnapshot != null)
                ApplySnapshotToUi(_latestSnapshot);
        };
    }

    private bool NeedsFastPolling() =>
        IsVisible ||
        _fanGuard.CurrentMode is FanControlMode.SafeManual or FanControlMode.CustomCurve ||
        (_fanGuard.QuietZeroRpmEnabled && _fanGuard.ActiveProfile == ThermalProfile.Quiet) ||
        _fanGuard.IsZeroRpmActive ||
        _configService.Current.HudOverlayEnabled;

    private bool NeedsBackgroundPolling() =>
        NeedsFastPolling() ||
        _configService.Current.TrayTempIconEnabled ||
        _configService.Current.BatteryLimitEnabled;

    private void EnsureBackgroundTimerState()
    {
        if (NeedsBackgroundPolling())
        {
            var desiredInterval = NeedsFastPolling() ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(4);
            if (_telemetryTimer.Interval != desiredInterval)
                _telemetryTimer.Interval = desiredInterval;
            if (!_telemetryTimer.IsEnabled)
                _telemetryTimer.Start();
        }
        else
        {
            _telemetryTimer.Stop();
        }
    }

    public void ShowNearTray()
    {
        Show();
        Activate();
        _ = Dispatcher.BeginInvoke(PositionNearTray, DispatcherPriority.Loaded);
    }

    public void AllowRealClose() => _allowRealClose = true;

    private void PositionNearTray()
    {
        var workArea = SystemParameters.WorkArea;
        Left = Math.Max(workArea.Left + 8, workArea.Right - ActualWidth - 8);
        Top = Math.Max(workArea.Top + 8, workArea.Bottom - ActualHeight - 8);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _telemetryTimer.Stop();
        SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        base.OnClosing(e);
    }

    private void ShowOsd(string title, string? subtitle = null, string icon = "V")
    {
        if (!_configService.Current.OsdEnabled) return;
        _osdWindow.ShowMessage(title, subtitle, icon);
    }

    private async Task LoadInitialHardwareStateAsync()
    {
        var (quick, boostEnabled, gpuMode, displayInfo) = await Task.Run(() =>
        {
            var q = _probeService.ReadQuickTelemetry();
            var b = _powerService.IsCpuBoostEnabled();
            var g = _wmiClient.GetGpuMode();
            var d = _displayService.GetInfo();
            return (q, b, g, d);
        });

        TxtBoardBadge.Text = $"{quick.BoardId} • {quick.BiosVersion}";
        TxtModelSubtitle.Text = quick.ModelName;
        UpdateServicesLabel(quick.RunningHpServices, quick.TotalHpServices);

        if (boostEnabled.HasValue)
        {
            _isInitializing = true;
            ChkCpuBoost.IsChecked = boostEnabled.Value;
            _isInitializing = false;
        }

        _gpuModeState = gpuMode;
        UpdateGpuMuxUi();

        _displayInfo = displayInfo;
        UpdateDisplayRefreshUi();
    }

    private async Task RefreshTelemetryTickAsync()
    {
        if (_isSampling) return;
        _isSampling = true;

        try
        {
            var snap = await Task.Run(() => _sensorService.Sample());
            _latestSnapshot = snap;

            _fanGuard.EvaluateTelemetry(snap);
            _batteryService.Evaluate(snap.BatteryPercent, snap.IsPluggedIn);

            int? maxFan = snap.CpuFanRpm.HasValue ? Math.Max(snap.CpuFanRpm.Value, snap.GpuFanRpm ?? 0) : null;
            _updateTrayTelemetry(snap.CpuTempC, snap.GpuTempC, maxFan, _configService.Current.TrayTempIconEnabled);

            if (IsVisible)
            {
                ApplySnapshotToUi(snap);
                UpdateBatteryBadge();
                if (_showingCurvePanel)
                    RedrawCurveGraph();
            }

            if (_hudWindow.IsVisible)
            {
                _hudWindow.UpdateValues(snap, GetProfileDisplayName(_fanGuard.ActiveProfile), _fanGuard.CurrentMode != FanControlMode.Auto);
            }

            EnsureBackgroundTimerState();
        }
        finally
        {
            _isSampling = false;
        }
    }

    private void ApplySnapshotToUi(LiveTelemetrySnapshot snap)
    {
        TxtCpuStat.Text = snap.CpuTempC.HasValue
            ? (snap.CpuPowerW.HasValue
                ? $"{snap.CpuTempC.Value:0}°C • {snap.CpuPowerW.Value:0}W"
                : (snap.CpuLoadPct.HasValue ? $"{snap.CpuTempC.Value:0}°C • {snap.CpuLoadPct.Value:0}%" : $"{snap.CpuTempC.Value:0}°C"))
            : "-- °C";

        TxtGpuStat.Text = snap.GpuTempC.HasValue
            ? (snap.GpuPowerW.HasValue ? $"{snap.GpuTempC.Value:0}°C • {snap.GpuPowerW.Value:0}W" : $"{snap.GpuTempC.Value:0}°C")
            : "-- °C";

        TxtFanStat.Text = snap.CpuFanRpm.HasValue
            ? $"{snap.CpuFanRpm.Value} / {snap.GpuFanRpm ?? 0} RPM"
            : "-- / -- RPM";

        string acLabel = snap.IsPluggedIn
            ? _localizationService.GetString("Telemetry_Ac", "AC")
            : _localizationService.GetString("Telemetry_OnBattery", "Bat");

        TxtBatteryStat.Text = snap.BatteryPercent.HasValue
            ? $"{snap.BatteryPercent.Value}% ({acLabel})"
            : "--%";
    }

    private string GetProfileDisplayName(ThermalProfile p)
    {
        if (_fanGuard.QuietZeroRpmEnabled)
            return _localizationService.GetString("Mode_ZeroRpm", "0 RPM");

        return p switch
        {
            ThermalProfile.Quiet => _localizationService.GetString("Mode_Quiet", "Quiet"),
            ThermalProfile.Performance => _localizationService.GetString("Mode_Performance", "Performance"),
            _ => _localizationService.GetString("Mode_Balanced", "Balanced")
        };
    }

    private void UpdateServicesLabel(int running, int total)
    {
        string prefix = _localizationService.GetString("Services_StatusPrefix", "Running HP services:");
        TxtServicesDetail.Text = $"{prefix} {running} / {total}";
    }

    private void RefreshHpServiceCountsUi()
    {
        var (r, t) = _hpServiceManager.GetCounts();
        UpdateServicesLabel(r, t);
    }

    private void UpdateModeAndFanButtons()
    {
        var modernStyle = (Style)FindResource("ModernButton");
        var accentStyle = (Style)FindResource("AccentButton");

        var profile = _fanGuard.ActiveProfile;
        bool isZeroRpmMode = _fanGuard.QuietZeroRpmEnabled;

        BtnModeZeroRpm.Style = isZeroRpmMode ? accentStyle : modernStyle;
        BtnModeQuiet.Style = (!isZeroRpmMode && profile == ThermalProfile.Quiet) ? accentStyle : modernStyle;
        BtnModeBalanced.Style = (!isZeroRpmMode && profile == ThermalProfile.Balanced) ? accentStyle : modernStyle;
        BtnModePerformance.Style = (!isZeroRpmMode && profile == ThermalProfile.Performance) ? accentStyle : modernStyle;

        var fanMode = _fanGuard.CurrentMode;
        bool verified = _configService.Current.DualFanCalibrationVerified;

        BtnFanAuto.Style = fanMode == FanControlMode.Auto ? accentStyle : modernStyle;
        BtnFanManual.Style = fanMode == FanControlMode.SafeManual ? accentStyle : modernStyle;
        BtnFanCurve.Style = fanMode == FanControlMode.CustomCurve ? accentStyle : modernStyle;

        BtnFanManual.IsEnabled = verified && !_isCalibrating;
        BtnFanCurve.IsEnabled = verified && !_isCalibrating;
        BtnApplyManualFan.IsEnabled = verified && !_isCalibrating;
        BtnApplyCurve.IsEnabled = verified && !_isCalibrating;
        SliderFanLevel.IsEnabled = verified && !_isCalibrating;
        PanelVerifyGate.Visibility = verified ? Visibility.Collapsed : Visibility.Visible;

        PanelFixedManual.Visibility = _showingCurvePanel ? Visibility.Collapsed : Visibility.Visible;
        PanelCustomCurve.Visibility = _showingCurvePanel ? Visibility.Visible : Visibility.Collapsed;

        TxtFanBadge.Text = _fanGuard.IsZeroRpmActive
            ? _localizationService.GetString("Fan_ZeroRpmActive", "Library (<50°C 0 RPM) • Watchdog Active")
            : isZeroRpmMode
                ? _localizationService.GetString("Fan_ZeroRpmWaiting", "Library Standby (≥50°C → Auto)")
                : fanMode == FanControlMode.CustomCurve
                    ? _localizationService.GetString("Fan_CurveActive", "Custom Curve • Watchdog Active")
                    : _fanGuard.IsWatchdogActive
                        ? _localizationService.GetString("Fan_WatchdogOn", "Watchdog Active")
                        : _localizationService.GetString("Fan_SafetyBadge", "8BD4 Protected • No Max Fan");
    }

    private void UpdateGpuMuxUi()
    {
        var modernStyle = (Style)FindResource("ModernButton");
        var accentStyle = (Style)FindResource("AccentButton");

        if (!_gpuModeState.Supported)
        {
            BtnGpuHybrid.IsEnabled = false;
            BtnGpuDiscrete.IsEnabled = false;
            BtnGpuHybrid.Style = modernStyle;
            BtnGpuDiscrete.Style = modernStyle;
            TxtMuxStatus.Text = _localizationService.GetString("Gpu_MuxUnsupported", "MUX WMI not exposed");
            return;
        }

        BtnGpuHybrid.IsEnabled = true;
        BtnGpuDiscrete.IsEnabled = true;
        TxtMuxStatus.Text = _gpuModeState.Mode == GpuSwitchMode.Discrete
            ? _localizationService.GetString("Gpu_Discrete", "Discrete")
            : _localizationService.GetString("Gpu_Hybrid", "Hybrid");

        BtnGpuHybrid.Style = _gpuModeState.Mode != GpuSwitchMode.Discrete ? accentStyle : modernStyle;
        BtnGpuDiscrete.Style = _gpuModeState.Mode == GpuSwitchMode.Discrete ? accentStyle : modernStyle;
    }

    private void UpdateBatteryBadge()
    {
        string key = !_batteryService.IsEnabled
            ? "Battery_StatusOff"
            : _batteryService.CurrentState switch
            {
                BatteryChargeState.InhibitedAtLimit => "Battery_StatusPaused",
                BatteryChargeState.AlertFallbackOnly => "Battery_StatusAlert",
                _ => "Battery_StatusArmed"
            };

        string label = _localizationService.GetString(key, "Normal");
        if (_batteryService.IsEnabled &&
            _batteryService.CurrentState == BatteryChargeState.InhibitedAtLimit &&
            _batteryService.LastReportedGbccByte.HasValue)
        {
            label = $"{label} • {BatteryLimitService.DescribeGbcc(_batteryService.LastReportedGbccByte.Value)}";
        }
        TxtBatteryLimitBadge.Text = label;
    }

    private void UpdateHudCornerButton()
    {
        string key = _configService.Current.HudCorner switch
        {
            "TopLeft" => "Overlay_CornerTopLeft",
            "BottomLeft" => "Overlay_CornerBottomLeft",
            "BottomRight" => "Overlay_CornerBottomRight",
            _ => "Overlay_CornerTopRight"
        };
        BtnHudCorner.Content = _localizationService.GetString(key, "Top Right");
    }

    private void UpdateSliderLabel()
    {
        if (SliderFanLevel == null || TxtSliderTarget == null) return;
        int cpuLvl = (int)Math.Round(SliderFanLevel.Value);
        int gpuLvl = HpWmiClient.ComputeGpuLevel(cpuLvl);
        string fmt = _localizationService.GetString("Fan_LevelFormat", "Target: {0} (CPU ~{1} / GPU ~{2} RPM)");
        TxtSliderTarget.Text = string.Format(fmt, cpuLvl, cpuLvl * 100, gpuLvl * 100);
    }

    private void ShowFailsafeBanner(FailsafeEventArgs args)
    {
        string msg = string.IsNullOrEmpty(args.ReasonKey)
            ? args.Details
            : _localizationService.GetString(args.ReasonKey, args.Details);

        TxtFailsafeMessage.Text = string.IsNullOrEmpty(args.ReasonKey) || string.IsNullOrWhiteSpace(args.Details)
            ? msg
            : $"{msg} ({args.Details})";
        FailsafeBanner.Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(PositionNearTray, DispatcherPriority.Loaded);
    }

    private void BtnDismissFailsafe_Click(object sender, RoutedEventArgs e)
    {
        FailsafeBanner.Visibility = Visibility.Collapsed;
        _ = Dispatcher.BeginInvoke(PositionNearTray, DispatcherPriority.Loaded);
    }

    // === PERFORMANCE MODES ===
    private async void BtnModeZeroRpm_Click(object sender, RoutedEventArgs e)
    {
        await Task.Run(() => _fanGuard.EnableZeroRpmMode());
        _configService.Current.QuietZeroRpmEnabled = true;
        _configService.Current.SelectedProfile = "ZeroRpm";
        _configService.Save();

        if (_latestSnapshot == null)
        {
            _latestSnapshot = await Task.Run(() => _sensorService.Sample());
            ApplySnapshotToUi(_latestSnapshot);
        }

        await Task.Run(() => _fanGuard.EvaluateTelemetry(_latestSnapshot));
        UpdateModeAndFanButtons();
        EnsureBackgroundTimerState();

        string subtitle = _fanGuard.IsZeroRpmActive
            ? _localizationService.GetString("Osd_ZeroRpmOn", "0 RPM Active (<50°C)")
            : _localizationService.GetString("Fan_ZeroRpmWaiting", "0 RPM Standby (≥50°C)");
        ShowOsd(_localizationService.GetString("Mode_ZeroRpm", "0 RPM"), subtitle, "🔇");
    }

    private async void BtnModeQuiet_Click(object sender, RoutedEventArgs e) => await SwitchProfileAsync(ThermalProfile.Quiet);
    private async void BtnModeBalanced_Click(object sender, RoutedEventArgs e) => await SwitchProfileAsync(ThermalProfile.Balanced);
    private async void BtnModePerformance_Click(object sender, RoutedEventArgs e) => await SwitchProfileAsync(ThermalProfile.Performance);

    private async Task SwitchProfileAsync(ThermalProfile profile)
    {
        await Task.Run(() => _fanGuard.ApplyThermalProfile(profile));
        _configService.Current.QuietZeroRpmEnabled = false;
        _configService.Current.SelectedProfile = profile.ToString();
        _configService.Save();
        if (_latestSnapshot != null)
            await Task.Run(() => _fanGuard.EvaluateTelemetry(_latestSnapshot));
        UpdateModeAndFanButtons();
        EnsureBackgroundTimerState();
        int tdpW = HpWmiClient.GetTargetTdpForProfile(profile);
        ShowOsd(GetProfileDisplayName(profile), $"{_localizationService.GetString("Section_Performance", "Performance Mode")} • {tdpW}W", "⚡");
    }

    // === SAFE FAN CONTROL ===
    private async void BtnFanAuto_Click(object sender, RoutedEventArgs e)
    {
        await Task.Run(() => _fanGuard.SwitchToAuto());
        UpdateModeAndFanButtons();
        EnsureBackgroundTimerState();
        ShowOsd(_localizationService.GetString("Fan_Auto", "Auto (BIOS)"), _localizationService.GetString("Section_FanControl", "Fan"), "❄");
    }

    private async void BtnFanManual_Click(object sender, RoutedEventArgs e)
    {
        _showingCurvePanel = false;
        UpdateModeAndFanButtons();
        await ApplyManualSliderLevelAsync();
    }

    private async void BtnApplyManualFan_Click(object sender, RoutedEventArgs e) => await ApplyManualSliderLevelAsync();

    private void BtnFanCurve_Click(object sender, RoutedEventArgs e)
    {
        _showingCurvePanel = true;
        UpdateModeAndFanButtons();
        RedrawCurveGraph();
        _ = Dispatcher.BeginInvoke(PositionNearTray, DispatcherPriority.Loaded);
    }

    private void LoadCurveSlidersFromConfig()
    {
        bool valid = _configService.Current.CustomCurveTemps is { Length: 6 } &&
                     _configService.Current.CustomCurveLevels is { Length: 6 };

        _curveTemps = valid ? [.. _configService.Current.CustomCurveTemps] : [.. FanCurveEvaluator.DefaultTemps];
        _curveLevels = valid ? [.. _configService.Current.CustomCurveLevels] : [.. FanCurveEvaluator.DefaultLevels];

        for (int i = 0; i < _curveTemps.Length; i++)
        {
            _curveTemps[i] = Math.Clamp(_curveTemps[i], 30, 86);
            _curveLevels[i] = HpWmiClient.ClampSafeLevel(_curveLevels[i]);
        }

        _fanGuard.UpdateCurvePoints(_curveTemps, _curveLevels);
    }

    private void ChkCurveSnap_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _configService.Current.CurveSnapToGrid = ChkCurveSnap.IsChecked == true;
        _configService.Save();
    }

    private static double CurveTempToX(double t) =>
        CurvePlotLeft + Math.Clamp((t - CurveMinTemp) / (CurveMaxTemp - CurveMinTemp), 0, 1) * (CurvePlotRight - CurvePlotLeft);

    private static double CurveLevelToY(double lvl) =>
        CurvePlotBottom - Math.Clamp((lvl - CurveMinLevel) / (CurveMaxLevel - CurveMinLevel), 0, 1) * (CurvePlotBottom - CurvePlotTop);

    private static double CurveXToTemp(double x) =>
        CurveMinTemp + Math.Clamp((x - CurvePlotLeft) / (CurvePlotRight - CurvePlotLeft), 0, 1) * (CurveMaxTemp - CurveMinTemp);

    private static double CurveYToLevel(double y) =>
        CurveMinLevel + Math.Clamp((CurvePlotBottom - y) / (CurvePlotBottom - CurvePlotTop), 0, 1) * (CurveMaxLevel - CurveMinLevel);

    private int FindNearestCurveNode(System.Windows.Point pt, double maxDistPx = 16.0)
    {
        int bestIdx = -1;
        double bestDistSq = maxDistPx * maxDistPx;
        for (int i = 0; i < _curveTemps.Length; i++)
        {
            double dx = CurveTempToX(_curveTemps[i]) - pt.X;
            double dy = CurveLevelToY(_curveLevels[i]) - pt.Y;
            double dSq = dx * dx + dy * dy;
            if (dSq <= bestDistSq)
            {
                bestDistSq = dSq;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private void CurveCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(CurveCanvas);
        int idx = FindNearestCurveNode(pos);
        if (idx >= 0)
        {
            _draggingNodeIndex = idx;
            CurveCanvas.CaptureMouse();
            TxtCurveReadout.Text = $"{_curveTemps[idx]}°C → {_curveLevels[idx] * 100} RPM (CPU = GPU)";
            RedrawCurveGraph();
        }
    }

    private void CurveCanvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var pos = e.GetPosition(CurveCanvas);

        if (_draggingNodeIndex >= 0 && e.LeftButton == MouseButtonState.Pressed)
        {
            int idx = _draggingNodeIndex;
            double rawT = CurveXToTemp(pos.X);
            double rawL = CurveYToLevel(pos.Y);

            bool snap = _configService.Current.CurveSnapToGrid;
            int newT = snap ? (int)(Math.Round(rawT / 2.0) * 2.0) : (int)Math.Round(rawT);
            int newL = snap ? (int)(Math.Round(rawL / 2.0) * 2.0) : (int)Math.Round(rawL);

            // Keep nodes neatly ordered horizontally (min 3°C spacing)
            int minT = idx == 0 ? 30 : _curveTemps[idx - 1] + 3;
            int maxT = idx == _curveTemps.Length - 1 ? 86 : _curveTemps[idx + 1] - 3;
            newT = Math.Clamp(newT, minT, maxT);
            newL = HpWmiClient.ClampSafeLevel(newL);

            _curveTemps[idx] = newT;
            _curveLevels[idx] = newL;

            // Smooth monotonic enforcement (like G-Helper): pull neighbors if dragged past them
            for (int i = idx + 1; i < _curveLevels.Length; i++)
                if (_curveLevels[i] < _curveLevels[i - 1]) _curveLevels[i] = _curveLevels[i - 1];
            for (int i = idx - 1; i >= 0; i--)
                if (_curveLevels[i] > _curveLevels[i + 1]) _curveLevels[i] = _curveLevels[i + 1];

            TxtCurveReadout.Text = $"{_curveTemps[idx]}°C → {_curveLevels[idx] * 100} RPM (CPU = GPU)";
            RedrawCurveGraph();
            return;
        }

        int hover = FindNearestCurveNode(pos);
        if (hover != _hoveredNodeIndex)
        {
            _hoveredNodeIndex = hover;
            TxtCurveReadout.Text = hover >= 0
                ? $"{_curveTemps[hover]}°C → {_curveLevels[hover] * 100} RPM (CPU = GPU)"
                : "CPU = GPU";
            RedrawCurveGraph();
        }
    }

    private void CurveCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingNodeIndex >= 0)
        {
            _draggingNodeIndex = -1;
            CurveCanvas.ReleaseMouseCapture();

            _configService.Current.CustomCurveTemps = [.. _curveTemps];
            _configService.Current.CustomCurveLevels = [.. _curveLevels];
            _configService.Save();
            _fanGuard.UpdateCurvePoints(_curveTemps, _curveLevels);
            RedrawCurveGraph();
        }
    }

    private void CurveCanvas_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_draggingNodeIndex < 0 && _hoveredNodeIndex >= 0)
        {
            _hoveredNodeIndex = -1;
            TxtCurveReadout.Text = "CPU = GPU";
            RedrawCurveGraph();
        }
    }

    private void BtnResetCurve_Click(object sender, RoutedEventArgs e)
    {
        _curveTemps = [.. FanCurveEvaluator.DefaultTemps];
        _curveLevels = [.. FanCurveEvaluator.DefaultLevels];
        _configService.Current.CustomCurveTemps = [.. _curveTemps];
        _configService.Current.CustomCurveLevels = [.. _curveLevels];
        _configService.Save();

        _fanGuard.UpdateCurvePoints(_curveTemps, _curveLevels);
        TxtCurveReadout.Text = "CPU = GPU";
        RedrawCurveGraph();
    }

    private async void BtnApplyCurve_Click(object sender, RoutedEventArgs e)
    {
        if (!_configService.Current.DualFanCalibrationVerified)
        {
            ShowFailsafeBanner(new FailsafeEventArgs("Fan_VerifyRequired", ""));
            UpdateModeAndFanButtons();
            return;
        }

        if (_latestSnapshot == null)
        {
            _latestSnapshot = await Task.Run(() => _sensorService.Sample());
            ApplySnapshotToUi(_latestSnapshot);
        }

        _configService.Current.CustomCurveTemps = [.. _curveTemps];
        _configService.Current.CustomCurveLevels = [.. _curveLevels];
        _configService.Save();

        var res = await Task.Run(() => _fanGuard.EnableCustomCurve(_curveTemps, _curveLevels, _latestSnapshot));
        if (!res.Success && !string.IsNullOrWhiteSpace(res.Error))
        {
            ShowFailsafeBanner(new FailsafeEventArgs("", res.Error));
        }
        else
        {
            FailsafeBanner.Visibility = Visibility.Collapsed;
            EnsureBackgroundTimerState();
            ShowOsd(_localizationService.GetString("Fan_CustomCurve", "Custom Curve"),
                $"CPU = GPU ~{res.AppliedLevel * 100} RPM • {_localizationService.GetString("Fan_WatchdogOn", "Watchdog Active")}", "📈");
        }

        UpdateModeAndFanButtons();
        RedrawCurveGraph();
    }

    private void RedrawCurveGraph()
    {
        if (CurveCanvas == null) return;
        CurveCanvas.Children.Clear();

        var gridBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 38, 54));
        var axisBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139));
        var lineBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
        var fillBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(36, 56, 189, 248));
        var nodeBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184));
        var activeNodeBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
        var liveDotBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(52, 211, 153));
        var darkStroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(11, 14, 20));

        // 1. Horizontal grid lines & Y-axis RPM labels (1800..5400 step 600)
        for (int lvl = 18; lvl <= 54; lvl += 6)
        {
            double y = CurveLevelToY(lvl);
            CurveCanvas.Children.Add(new Line
            {
                X1 = CurvePlotLeft,
                Y1 = y,
                X2 = CurvePlotRight,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1
            });

            var lbl = new TextBlock
            {
                Text = (lvl * 100).ToString(),
                Foreground = axisBrush,
                FontSize = 9.5,
                Width = 34,
                TextAlignment = TextAlignment.Right
            };
            Canvas.SetLeft(lbl, 2);
            Canvas.SetTop(lbl, y - 6.5);
            CurveCanvas.Children.Add(lbl);
        }

        // 2. Vertical grid lines & X-axis Temp labels (30..90°C step 10)
        for (int t = 30; t <= 90; t += 10)
        {
            double x = CurveTempToX(t);
            CurveCanvas.Children.Add(new Line
            {
                X1 = x,
                Y1 = CurvePlotTop,
                X2 = x,
                Y2 = CurvePlotBottom,
                Stroke = gridBrush,
                StrokeThickness = 1
            });

            var lbl = new TextBlock
            {
                Text = $"{t}°",
                Foreground = axisBrush,
                FontSize = 9.5,
                Width = 24,
                TextAlignment = TextAlignment.Center
            };
            Canvas.SetLeft(lbl, x - 12);
            Canvas.SetTop(lbl, CurvePlotBottom + 4);
            CurveCanvas.Children.Add(lbl);
        }

        // 3. Curve polyline + translucent filled area
        var linePts = new PointCollection();
        var areaPts = new PointCollection();

        double firstY = CurveLevelToY(_curveLevels[0]);
        double lastY = CurveLevelToY(_curveLevels[^1]);

        areaPts.Add(new System.Windows.Point(CurvePlotLeft, CurvePlotBottom));
        areaPts.Add(new System.Windows.Point(CurvePlotLeft, firstY));
        linePts.Add(new System.Windows.Point(CurvePlotLeft, firstY));

        for (int i = 0; i < _curveTemps.Length; i++)
        {
            var pt = new System.Windows.Point(CurveTempToX(_curveTemps[i]), CurveLevelToY(_curveLevels[i]));
            linePts.Add(pt);
            areaPts.Add(pt);
        }

        linePts.Add(new System.Windows.Point(CurvePlotRight, lastY));
        areaPts.Add(new System.Windows.Point(CurvePlotRight, lastY));
        areaPts.Add(new System.Windows.Point(CurvePlotRight, CurvePlotBottom));

        CurveCanvas.Children.Add(new Polygon { Points = areaPts, Fill = fillBrush });
        CurveCanvas.Children.Add(new Polyline
        {
            Points = linePts,
            Stroke = lineBrush,
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round
        });

        // 4. Live current temperature green indicator dot
        if (_latestSnapshot?.CpuTempC.HasValue == true)
        {
            double curT = Math.Max(_latestSnapshot.CpuTempC.Value, _latestSnapshot.GpuTempC ?? 0.0);
            int curLvl = FanCurveEvaluator.EvaluateLevel(curT, FanFailsafeGuard.BuildPoints(_curveTemps, _curveLevels));
            double lx = CurveTempToX(curT);
            double ly = CurveLevelToY(curLvl);

            var liveDot = new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = liveDotBrush,
                Stroke = darkStroke,
                StrokeThickness = 1.5
            };
            Canvas.SetLeft(liveDot, lx - 4.5);
            Canvas.SetTop(liveDot, ly - 4.5);
            CurveCanvas.Children.Add(liveDot);
        }

        // 5. 6 Draggable circular nodes
        for (int i = 0; i < _curveTemps.Length; i++)
        {
            bool active = (i == _draggingNodeIndex || i == _hoveredNodeIndex);
            double size = active ? 13.0 : 11.0;
            var dot = new Ellipse
            {
                Width = size,
                Height = size,
                Fill = active ? activeNodeBrush : nodeBrush,
                Stroke = darkStroke,
                StrokeThickness = 1.5
            };
            Canvas.SetLeft(dot, CurveTempToX(_curveTemps[i]) - size / 2.0);
            Canvas.SetTop(dot, CurveLevelToY(_curveLevels[i]) - size / 2.0);
            CurveCanvas.Children.Add(dot);
        }
    }

    private async Task ApplyManualSliderLevelAsync()
    {
        if (!_configService.Current.DualFanCalibrationVerified)
        {
            ShowFailsafeBanner(new FailsafeEventArgs("Fan_VerifyRequired", ""));
            UpdateModeAndFanButtons();
            return;
        }

        int level = HpWmiClient.ClampSafeLevel((int)Math.Round(SliderFanLevel.Value));

        if (_latestSnapshot == null)
        {
            _latestSnapshot = await Task.Run(() => _sensorService.Sample());
            ApplySnapshotToUi(_latestSnapshot);
        }

        var res = await Task.Run(() => _fanGuard.EnableSafeManual(level, _latestSnapshot));
        if (!res.Success && !string.IsNullOrWhiteSpace(res.Error))
        {
            ShowFailsafeBanner(new FailsafeEventArgs("", res.Error));
        }
        else
        {
            FailsafeBanner.Visibility = Visibility.Collapsed;
            EnsureBackgroundTimerState();
            int gpuApplied = HpWmiClient.ComputeGpuLevel(res.AppliedLevel);
            ShowOsd($"{_localizationService.GetString("Fan_SafeManual", "Safe Manual")}: CPU ~{res.AppliedLevel * 100} / GPU ~{gpuApplied * 100} RPM",
                _localizationService.GetString("Fan_WatchdogOn", "Watchdog Active"), "❄");
        }

        UpdateModeAndFanButtons();
    }

    private void SliderFanLevel_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateSliderLabel();

    // === GPU (MUX) SWITCH ===
    private async void BtnGpuHybrid_Click(object sender, RoutedEventArgs e) => await SwitchGpuModeAsync(GpuSwitchMode.Hybrid);
    private async void BtnGpuDiscrete_Click(object sender, RoutedEventArgs e) => await SwitchGpuModeAsync(GpuSwitchMode.Discrete);

    private async Task SwitchGpuModeAsync(GpuSwitchMode target)
    {
        if (!_gpuModeState.Supported) return;

        string title = _localizationService.GetString("Gpu_MuxConfirmTitle", "Switch GPU Mode");
        string text = _localizationService.GetString("Gpu_MuxConfirmText", "Switching GPU mode requires a restart. Continue?");
        var confirm = System.Windows.MessageBox.Show(this, text, title, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var res = await Task.Run(() => _wmiClient.SetGpuMode(target));
        if (res.Success)
        {
            _gpuModeState = _gpuModeState with { Mode = target };
            UpdateGpuMuxUi();
            string msg = _localizationService.GetString("Gpu_MuxApplied", "MUX mode saved! Restart Windows.");
            ShowFailsafeBanner(new FailsafeEventArgs("", msg));
            ShowOsd(target == GpuSwitchMode.Discrete
                ? _localizationService.GetString("Gpu_Discrete", "Discrete")
                : _localizationService.GetString("Gpu_Hybrid", "Hybrid"), msg, "🖥");
        }
        else
        {
            ShowFailsafeBanner(new FailsafeEventArgs("", $"MUX WMI Error: {res.Error ?? $"RC={res.ReturnCode}"}"));
        }
    }

    private void UpdateDisplayRefreshUi()
    {
        var modernStyle = (Style)FindResource("ModernButton");
        var accentStyle = (Style)FindResource("AccentButton");

        TxtCurrentHz.Text = $"{_displayInfo.CurrentHz} Hz";
        BtnHzMin.Content = $"{_displayInfo.MinHz} Hz";
        BtnHzMax.Content = $"{_displayInfo.MaxHz} Hz";

        bool hasMultiple = _displayInfo.MaxHz > _displayInfo.MinHz;
        BtnHzMin.IsEnabled = hasMultiple;
        BtnHzMax.IsEnabled = hasMultiple;

        BtnHzMin.Style = _displayInfo.CurrentHz <= _displayInfo.MinHz ? accentStyle : modernStyle;
        BtnHzMax.Style = _displayInfo.CurrentHz >= _displayInfo.MaxHz && hasMultiple ? accentStyle : modernStyle;
    }

    private async void BtnHzMin_Click(object sender, RoutedEventArgs e) => await SetRefreshRateAsync(_displayInfo.MinHz);
    private async void BtnHzMax_Click(object sender, RoutedEventArgs e) => await SetRefreshRateAsync(_displayInfo.MaxHz);

    private async Task SetRefreshRateAsync(int targetHz, bool showOsd = true)
    {
        var (ok, updated) = await Task.Run(() =>
        {
            bool changed = _displayService.SetRefreshRate(targetHz);
            return (changed, _displayService.GetInfo());
        });

        _displayInfo = updated;
        UpdateDisplayRefreshUi();

        if (ok && showOsd)
        {
            string fmt = _localizationService.GetString("Osd_RefreshChanged", "Display Refresh Rate: {0} Hz");
            ShowOsd(string.Format(fmt, _displayInfo.CurrentHz), icon: "🖥");
        }
    }

    private void ChkAutoAcDc_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _configService.Current.AutoAcDcEnabled = ChkAutoAcDc.IsChecked == true;
        _configService.Save();
    }

    private void ChkTrayTempIcon_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = ChkTrayTempIcon.IsChecked == true;
        _configService.Current.TrayTempIconEnabled = enabled;
        _configService.Save();

        int? maxFan = _latestSnapshot?.CpuFanRpm.HasValue == true
            ? Math.Max(_latestSnapshot.CpuFanRpm.Value, _latestSnapshot.GpuFanRpm ?? 0)
            : null;
        _updateTrayTelemetry(_latestSnapshot?.CpuTempC, _latestSnapshot?.GpuTempC, maxFan, enabled);
        EnsureBackgroundTimerState();
    }

    private void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.StatusChange) return;

        bool isAcNow = WinForms.SystemInformation.PowerStatus.PowerLineStatus == WinForms.PowerLineStatus.Online;
        if (_lastAcOnline == isAcNow) return;
        _lastAcOnline = isAcNow;

        if (!_configService.Current.AutoAcDcEnabled) return;

        _ = Dispatcher.BeginInvoke(async () => await ApplyAutoAcDcProfileAsync(isAcNow));
    }

    private async Task ApplyAutoAcDcProfileAsync(bool isAcOnline)
    {
        if (isAcOnline)
        {
            // Plugged In -> Max Hz + Balanced + CPU Boost On
            await Task.Run(() =>
            {
                _displayService.SetRefreshRate(_displayInfo.MaxHz);
                _fanGuard.ApplyThermalProfile(ThermalProfile.Balanced);
                _powerService.SetCpuBoost(true);
            });

            _displayInfo = await Task.Run(() => _displayService.GetInfo());
            _configService.Current.QuietZeroRpmEnabled = false;
            _configService.Current.SelectedProfile = "Balanced";
            _configService.Save();

            _isInitializing = true;
            ChkCpuBoost.IsChecked = true;
            _isInitializing = false;

            UpdateDisplayRefreshUi();
            UpdateModeAndFanButtons();
            EnsureBackgroundTimerState();

            string fmt = _localizationService.GetString("Osd_AcProfileApplied", "AC Mode: {0} Hz • Balanced • Boost On");
            ShowOsd(string.Format(fmt, _displayInfo.CurrentHz), icon: "🔌");
        }
        else
        {
            // Unplugged (Battery) -> Min Hz (60Hz) + Library (0 RPM <50°C) + CPU Boost Off
            await Task.Run(() =>
            {
                _displayService.SetRefreshRate(_displayInfo.MinHz);
                _fanGuard.EnableZeroRpmMode();
                _powerService.SetCpuBoost(false);
                if (_latestSnapshot != null)
                    _fanGuard.EvaluateTelemetry(_latestSnapshot);
            });

            _displayInfo = await Task.Run(() => _displayService.GetInfo());
            _configService.Current.QuietZeroRpmEnabled = true;
            _configService.Current.SelectedProfile = "ZeroRpm";
            _configService.Save();

            _isInitializing = true;
            ChkCpuBoost.IsChecked = false;
            _isInitializing = false;

            UpdateDisplayRefreshUi();
            UpdateModeAndFanButtons();
            EnsureBackgroundTimerState();

            string fmt = _localizationService.GetString("Osd_BatteryProfileApplied", "Battery Mode: {0} Hz • Library • Boost Off");
            ShowOsd(string.Format(fmt, _displayInfo.CurrentHz), icon: "🔋");
        }
    }

    // === CPU TURBO BOOST ===
    private async void ChkCpuBoost_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enable = ChkCpuBoost.IsChecked == true;
        await Task.Run(() => _powerService.SetCpuBoost(enable));
        ShowOsd(_localizationService.GetString(enable ? "Osd_BoostOn" : "Osd_BoostOff", $"CPU Boost: {enable}"), icon: "⚙");
    }

    // === BATTERY LIMIT & OVERLAY ===
    private async void ChkBatteryLimit_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = ChkBatteryLimit.IsChecked == true;
        _configService.Current.BatteryLimitEnabled = enabled;
        _configService.Save();

        await Task.Run(() =>
        {
            _batteryService.Configure(enabled, _configService.Current.BatteryChargeLimit);
            if (_latestSnapshot != null)
                _batteryService.Evaluate(_latestSnapshot.BatteryPercent, _latestSnapshot.IsPluggedIn);
        });

        UpdateBatteryBadge();
        EnsureBackgroundTimerState();
        ShowOsd(TxtBatteryLimitBadge.Text, _localizationService.GetString("Battery_Limit80", "Battery 80%"), "🔋");
    }

    private void ChkOsd_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _configService.Current.OsdEnabled = ChkOsd.IsChecked == true;
        _configService.Save();
        if (_configService.Current.OsdEnabled)
        {
            ShowOsd(_localizationService.GetString("Overlay_Osd", "OSD Enabled"), "V-Helper", "V");
        }
    }

    private void ChkHud_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = ChkHud.IsChecked == true;
        _configService.Current.HudOverlayEnabled = enabled;
        _configService.Save();

        if (enabled)
        {
            _hudWindow.ShowOverlay(_configService.Current.HudCorner);
            if (_latestSnapshot != null)
                _hudWindow.UpdateValues(_latestSnapshot, GetProfileDisplayName(_fanGuard.ActiveProfile), _fanGuard.CurrentMode == FanControlMode.SafeManual);
        }
        else
        {
            _hudWindow.Hide();
        }

        EnsureBackgroundTimerState();
    }

    private void BtnHudCorner_Click(object sender, RoutedEventArgs e)
    {
        int idx = Array.IndexOf(HudCorners, _configService.Current.HudCorner);
        string next = HudCorners[(idx + 1) % HudCorners.Length];
        _configService.Current.HudCorner = next;
        _configService.Save();

        UpdateHudCornerButton();
        _hudWindow.SetCorner(next);
    }

    // === HP / OMEN SERVICES ===
    private async void BtnStopHpSvc_Click(object sender, RoutedEventArgs e)
    {
        BtnStopHpSvc.IsEnabled = false;
        BtnStartHpSvc.IsEnabled = false;
        try
        {
            await Task.Run(() => _hpServiceManager.StopAll());
            RefreshHpServiceCountsUi();
            ShowOsd(_localizationService.GetString("Services_OsdStopped", "HP Services Stopped"), icon: "⏹");
        }
        finally
        {
            BtnStopHpSvc.IsEnabled = true;
            BtnStartHpSvc.IsEnabled = true;
        }
    }

    private async void BtnStartHpSvc_Click(object sender, RoutedEventArgs e)
    {
        BtnStopHpSvc.IsEnabled = false;
        BtnStartHpSvc.IsEnabled = false;
        try
        {
            await Task.Run(() => _hpServiceManager.StartAll());
            RefreshHpServiceCountsUi();
            ShowOsd(_localizationService.GetString("Services_OsdStarted", "HP Services Started"), icon: "▶");
        }
        finally
        {
            BtnStopHpSvc.IsEnabled = true;
            BtnStartHpSvc.IsEnabled = true;
        }
    }

    // === STARTUP ===
    private async void ChkStartWithWindows_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enable = ChkStartWithWindows.IsChecked == true;
        bool ok = await Task.Run(() => _startupService.SetEnabled(enable));
        if (ok)
        {
            _configService.Current.StartWithWindows = enable;
            _configService.Save();
        }
        else
        {
            _isInitializing = true;
            ChkStartWithWindows.IsChecked = !enable;
            _isInitializing = false;
        }
    }

    // === DIAGNOSTICS ===
    private async void BtnFanCalibration_Click(object sender, RoutedEventArgs e)
    {
        if (_isCalibrating) return;
        _isCalibrating = true;
        BtnFanCalibration.IsEnabled = false;
        BtnDualFanVerify.IsEnabled = false;
        BtnFanAuto.IsEnabled = false;
        BtnFanManual.IsEnabled = false;
        BtnFanCurve.IsEnabled = false;
        BtnApplyManualFan.IsEnabled = false;
        BtnApplyCurve.IsEnabled = false;
        SliderFanLevel.IsEnabled = false;

        TxtProbeOutput.Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(PositionNearTray, DispatcherPriority.Loaded);

        try
        {
            await Task.Run(() => _fanGuard.SwitchToAuto());

            var (reportText, savedPath, bothFansVerified, autoRecovered) = await _wmiClient.RunSafeCalibrationTestAsync(
                _fanGuard.ActiveProfile,
                progress => _ = Dispatcher.BeginInvoke(() => TxtProbeOutput.Text = progress));

            bool passed = bothFansVerified && autoRecovered;
            _configService.Current.DualFanCalibrationVerified = passed;
            _configService.Save();

            string savedPrefix = _localizationService.GetString("Probe_SavedPrefix", "Saved:");
            TxtProbeOutput.Text = $"{reportText}\n{savedPrefix} {savedPath}";

            if (passed)
            {
                FailsafeBanner.Visibility = Visibility.Collapsed;
                ShowOsd(_localizationService.GetString("Fan_VerifyPassed", "Both fans verified!"), icon: "✅");
            }
            else
            {
                ShowFailsafeBanner(new FailsafeEventArgs("Fan_VerifyFailed", ""));
                ShowOsd(_localizationService.GetString("Fan_VerifyFailed", "Dual-fan verification failed"), icon: "⚠");
            }
        }
        catch (Exception ex)
        {
            TxtProbeOutput.Text = $"ERROR: {ex.Message}";
            _configService.Current.DualFanCalibrationVerified = false;
            _configService.Save();
            _fanGuard.SwitchToAuto();
        }
        finally
        {
            _isCalibrating = false;
            BtnFanCalibration.IsEnabled = true;
            BtnDualFanVerify.IsEnabled = true;
            BtnFanAuto.IsEnabled = true;
            UpdateModeAndFanButtons();
            _ = Dispatcher.BeginInvoke(PositionNearTray, DispatcherPriority.Loaded);
        }
    }

    private async void BtnRunProbe_Click(object sender, RoutedEventArgs e)
    {
        BtnRunProbe.IsEnabled = false;
        TxtProbeOutput.Visibility = Visibility.Visible;
        TxtProbeOutput.Text = _localizationService.GetString("Probe_Running", "Querying HP BIOS WMI...");
        _ = Dispatcher.BeginInvoke(PositionNearTray, DispatcherPriority.Loaded);

        try
        {
            var (reportText, savedPath, _) = await Task.Run(() => _probeService.RunReadOnlyWmiProbe());
            string savedPrefix = _localizationService.GetString("Probe_SavedPrefix", "Saved:");
            TxtProbeOutput.Text = $"{reportText}\n{savedPrefix} {savedPath}";
        }
        catch (Exception ex)
        {
            TxtProbeOutput.Text = $"ERROR: {ex.Message}";
        }
        finally
        {
            BtnRunProbe.IsEnabled = true;
            _ = Dispatcher.BeginInvoke(PositionNearTray, DispatcherPriority.Loaded);
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void BtnLanguage_Click(object sender, RoutedEventArgs e)
    {
        var nextLang = _configService.Current.Language == "tr" ? "en" : "tr";
        _configService.Current.Language = nextLang;
        _configService.Save();
        _localizationService.ApplyLanguage(nextLang);
    }

    private void BtnHide_Click(object sender, RoutedEventArgs e) => Hide();

    private void BtnQuit_Click(object sender, RoutedEventArgs e)
    {
        ((App)System.Windows.Application.Current).ExitApplication();
    }
}
