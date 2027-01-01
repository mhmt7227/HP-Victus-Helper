using Microsoft.Win32;

namespace VHelper.Hardware;

public enum FanControlMode
{
    Auto,
    SafeManual,
    CustomCurve
}

public sealed record FailsafeEventArgs(string ReasonKey, string Details);

/// <summary>
/// Multi-layer safety controller for HP Victus 8BD4 fan modes:
/// 1) Thermal threshold failsafe (CPU >= 85°C / ACPI >= 75°C or GPU >= 82°C -> instant Auto revert)
/// 2) Sensor failure / stale data failsafe (>5 seconds without valid CPU temp -> instant Auto revert)
/// 3) Quiet Library Zero-RPM (<50°C) with hysteresis and Watchdog
/// 4) Custom 4-point Fan Curve (50/65/75/82°C -> [18..54] RPM/100) with median smoothing, hysteresis &amp; Watchdog
/// 5) Pre-sleep (Suspend), post-resume (Resume), SessionEnding, and external Watchdog protection
/// </summary>
public sealed class FanFailsafeGuard : IDisposable
{
    public const double CpuThermalLimitC = 85.0;
    public const double AcpiZoneThermalLimitC = 75.0;
    public const double GpuThermalLimitC = 82.0;

    public const double ZeroRpmWakeTempC = 50.0;
    public const double ZeroRpmReenterTempC = 46.0;
    public static readonly TimeSpan ZeroRpmCoolHoldDuration = TimeSpan.FromSeconds(8);

    public static readonly TimeSpan SensorStaleTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ManualKeepAliveInterval = TimeSpan.FromSeconds(45);

    private readonly HpWmiClient _wmi;
    private readonly WatchdogManager _watchdog;
    private readonly FanCurveEvaluator _curveEvaluator = new();
    private readonly object _stateLock = new();

    private FanControlMode _mode = FanControlMode.Auto;
    private ThermalProfile _activeProfile = ThermalProfile.Balanced;
    private int _manualLevel = 25;
    private FanCurvePoint[] _curvePoints = BuildPoints(FanCurveEvaluator.DefaultTemps, FanCurveEvaluator.DefaultLevels);
    private bool _quietZeroRpmEnabled;
    private bool _isZeroRpmActive;
    private bool _hadZeroRpmThermalWake;
    private DateTime? _coolBelowReenterSinceUtc;
    private DateTime _lastManualRefreshUtc = DateTime.MinValue;
    private bool _disposed;

    public FanControlMode CurrentMode
    {
        get { lock (_stateLock) return _mode; }
    }

    public ThermalProfile ActiveProfile
    {
        get { lock (_stateLock) return _activeProfile; }
    }

    public int ManualLevel
    {
        get { lock (_stateLock) return _manualLevel; }
    }

    public bool QuietZeroRpmEnabled
    {
        get { lock (_stateLock) return _quietZeroRpmEnabled; }
    }

    public bool IsZeroRpmActive
    {
        get { lock (_stateLock) return _isZeroRpmActive; }
    }

    public bool IsWatchdogActive => _watchdog.IsRunning;

    public event EventHandler<FailsafeEventArgs>? FailsafeTriggered;
    public event EventHandler<bool>? ZeroRpmStateChanged;
    public event EventHandler? StateChanged;

    public FanFailsafeGuard(HpWmiClient wmi, WatchdogManager watchdog)
    {
        _wmi = wmi;
        _watchdog = watchdog;

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
    }

    public static FanCurvePoint[] BuildPoints(int[]? temps, int[]? levels)
    {
        bool valid = temps != null && levels != null && temps.Length == levels.Length && temps.Length >= 2;
        int[] srcT = valid ? temps! : FanCurveEvaluator.DefaultTemps;
        int[] srcL = valid ? levels! : FanCurveEvaluator.DefaultLevels;

        var pts = new FanCurvePoint[srcT.Length];
        for (int i = 0; i < srcT.Length; i++)
        {
            int t = Math.Clamp(srcT[i], 30, 88);
            int l = HpWmiClient.ClampSafeLevel(srcL[i]);
            pts[i] = new FanCurvePoint(t, l);
        }
        return pts;
    }

    public void UpdateCurvePoints(int[] temps, int[] levels)
    {
        lock (_stateLock)
        {
            _curvePoints = BuildPoints(temps, levels);
        }
    }

    private static double GetEffectiveCpuLimit(LiveTelemetrySnapshot snap) =>
        string.Equals(snap.CpuTempSource, "ACPI", StringComparison.OrdinalIgnoreCase)
            ? AcpiZoneThermalLimitC
            : CpuThermalLimitC;

    public void SetQuietZeroRpmEnabled(bool enabled)
    {
        bool exitZeroRpm = false;
        ThermalProfile profile;

        lock (_stateLock)
        {
            _quietZeroRpmEnabled = enabled;
            _hadZeroRpmThermalWake = false;
            _coolBelowReenterSinceUtc = null;
            profile = _activeProfile;

            if (!enabled && _isZeroRpmActive)
            {
                _isZeroRpmActive = false;
                exitZeroRpm = true;
            }
        }

        if (exitZeroRpm)
        {
            _wmi.RestoreAutoFans(profile);
            if (CurrentMode == FanControlMode.Auto)
                _watchdog.StopGracefully();
            ZeroRpmStateChanged?.Invoke(this, false);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void EnableZeroRpmMode()
    {
        lock (_stateLock)
        {
            _mode = FanControlMode.Auto;
            _activeProfile = ThermalProfile.Quiet;
            _quietZeroRpmEnabled = true;
            _hadZeroRpmThermalWake = false;
            _coolBelowReenterSinceUtc = null;
        }

        _wmi.SetThermalProfile(ThermalProfile.Quiet, biosAutoFan: true);
        _wmi.ApplyProfilePowerBudget(ThermalProfile.Quiet);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public (bool Success, string? Error) ApplyThermalProfile(ThermalProfile profile)
    {
        bool isManualOrCurve;
        int currentLvl;
        bool wasZeroRpm;

        lock (_stateLock)
        {
            _activeProfile = profile;
            _quietZeroRpmEnabled = false;
            isManualOrCurve = _mode is FanControlMode.SafeManual or FanControlMode.CustomCurve;
            currentLvl = _manualLevel;
            wasZeroRpm = _isZeroRpmActive;
            _isZeroRpmActive = false;
            _coolBelowReenterSinceUtc = null;
            _hadZeroRpmThermalWake = false;
        }

        if (wasZeroRpm && !isManualOrCurve)
        {
            _watchdog.StopGracefully();
            ZeroRpmStateChanged?.Invoke(this, false);
        }

        var res = _wmi.SetThermalProfile(profile, biosAutoFan: !isManualOrCurve);
        _wmi.ApplyProfilePowerBudget(profile);

        if (isManualOrCurve)
        {
            bool equalFans = CurrentMode == FanControlMode.CustomCurve;
            _wmi.SetSafeManualFanLevel(currentLvl, profile, equalCpuGpu: equalFans);
            lock (_stateLock)
            {
                _lastManualRefreshUtc = DateTime.UtcNow;
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return (res.Success, res.Error);
    }

    private (bool Safe, string? Error) ValidateSafeEntry(LiveTelemetrySnapshot? latestSample)
    {
        if (latestSample == null || !latestSample.CpuTempC.HasValue)
            return (false, "CPU temperature sensor unavailable; staying in BIOS Auto for safety.");

        double cpuLimit = GetEffectiveCpuLimit(latestSample);
        if (latestSample.CpuTempC.Value >= cpuLimit)
            return (false, $"CPU/Zone temp ({latestSample.CpuTempC.Value:0}°C) >= {cpuLimit:0}°C; staying in BIOS Auto.");

        if (latestSample.GpuTempC.HasValue && latestSample.GpuTempC.Value >= GpuThermalLimitC)
            return (false, $"GPU temp ({latestSample.GpuTempC.Value:0}°C) >= {GpuThermalLimitC:0}°C; staying in BIOS Auto.");

        return (true, null);
    }

    public (bool Success, int AppliedLevel, string? Error) EnableSafeManual(
        int requestedLevel,
        LiveTelemetrySnapshot? latestSample)
    {
        var check = ValidateSafeEntry(latestSample);
        if (!check.Safe)
            return (false, 0, check.Error);

        int clamped = HpWmiClient.ClampSafeLevel(requestedLevel);
        ThermalProfile profile;
        bool wasZeroRpm;

        lock (_stateLock)
        {
            profile = _activeProfile;
            wasZeroRpm = _isZeroRpmActive;
            _isZeroRpmActive = false;
            _quietZeroRpmEnabled = false;
        }

        _watchdog.StartForManualMode(profile);
        var res = _wmi.SetSafeManualFanLevel(clamped, profile);

        if (res.Success)
        {
            lock (_stateLock)
            {
                _mode = FanControlMode.SafeManual;
                _manualLevel = res.AppliedLevel;
                _lastManualRefreshUtc = DateTime.UtcNow;
            }

            if (wasZeroRpm)
                ZeroRpmStateChanged?.Invoke(this, false);

            StateChanged?.Invoke(this, EventArgs.Empty);
            return (true, res.AppliedLevel, null);
        }

        _watchdog.StopGracefully();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return (false, clamped, res.Error ?? $"WMI RC={res.ReturnCode}");
    }

    public (bool Success, int AppliedLevel, string? Error) EnableCustomCurve(
        int[] curveTemps,
        int[] curveLevels,
        LiveTelemetrySnapshot? latestSample)
    {
        var check = ValidateSafeEntry(latestSample);
        if (!check.Safe)
            return (false, 0, check.Error);

        var points = BuildPoints(curveTemps, curveLevels);
        double tempForCurve = Math.Max(latestSample!.CpuTempC!.Value, latestSample.GpuTempC ?? 0.0);
        int initialLevel = FanCurveEvaluator.EvaluateLevel(tempForCurve, points);

        ThermalProfile profile;
        bool wasZeroRpm;

        lock (_stateLock)
        {
            _curvePoints = points;
            _curveEvaluator.ResetHistory();
            _curveEvaluator.SmoothTemperature(tempForCurve);
            profile = _activeProfile;
            wasZeroRpm = _isZeroRpmActive;
            _isZeroRpmActive = false;
            _quietZeroRpmEnabled = false;
        }

        _watchdog.StartForManualMode(profile);
        var res = _wmi.SetSafeManualFanLevel(initialLevel, profile, equalCpuGpu: true);

        if (res.Success)
        {
            lock (_stateLock)
            {
                _mode = FanControlMode.CustomCurve;
                _manualLevel = res.AppliedLevel;
                _lastManualRefreshUtc = DateTime.UtcNow;
            }

            if (wasZeroRpm)
                ZeroRpmStateChanged?.Invoke(this, false);

            StateChanged?.Invoke(this, EventArgs.Empty);
            return (true, res.AppliedLevel, null);
        }

        _watchdog.StopGracefully();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return (false, initialLevel, res.Error ?? $"WMI RC={res.ReturnCode}");
    }

    public void SwitchToAuto(string? failsafeReasonKey = null, string? details = null)
    {
        ThermalProfile profile;
        bool wasControlled;
        bool wasZeroRpm;

        lock (_stateLock)
        {
            wasControlled = _mode != FanControlMode.Auto || _isZeroRpmActive;
            wasZeroRpm = _isZeroRpmActive;
            profile = _activeProfile;
            _mode = FanControlMode.Auto;
            _isZeroRpmActive = false;
            _coolBelowReenterSinceUtc = null;
        }

        _wmi.RestoreAutoFans(profile);
        _watchdog.StopGracefully();

        if (wasZeroRpm)
            ZeroRpmStateChanged?.Invoke(this, false);

        StateChanged?.Invoke(this, EventArgs.Empty);

        if (wasControlled && failsafeReasonKey != null)
        {
            FailsafeTriggered?.Invoke(this, new FailsafeEventArgs(failsafeReasonKey, details ?? ""));
        }
    }

    public void EvaluateTelemetry(LiveTelemetrySnapshot snapshot)
    {
        FanControlMode mode;
        int currentLvl;
        FanCurvePoint[] curvePts;
        ThermalProfile profile;
        bool quietZeroRpmEnabled;
        bool isZeroRpmActive;
        bool hadThermalWake;
        DateTime? coolSince;
        DateTime lastRefresh;

        lock (_stateLock)
        {
            mode = _mode;
            currentLvl = _manualLevel;
            curvePts = _curvePoints;
            profile = _activeProfile;
            quietZeroRpmEnabled = _quietZeroRpmEnabled;
            isZeroRpmActive = _isZeroRpmActive;
            hadThermalWake = _hadZeroRpmThermalWake;
            coolSince = _coolBelowReenterSinceUtc;
            lastRefresh = _lastManualRefreshUtc;
        }

        bool cpuSensorStale = !snapshot.CpuTempC.HasValue ||
                              !snapshot.LastValidCpuTempUtc.HasValue ||
                              (snapshot.SampledAtUtc - snapshot.LastValidCpuTempUtc.Value) > SensorStaleTimeout;

        // === BRANCH A: SAFE MANUAL OR CUSTOM FAN CURVE ===
        if (mode is FanControlMode.SafeManual or FanControlMode.CustomCurve)
        {
            if (cpuSensorStale)
            {
                SwitchToAuto("Failsafe_SensorLost", "CPU sensor unreadable (>5s)");
                return;
            }

            double cpuLimit = GetEffectiveCpuLimit(snapshot);
            if (snapshot.CpuTempC!.Value >= cpuLimit)
            {
                SwitchToAuto("Failsafe_CpuHot", $"CPU/{snapshot.CpuTempSource} {snapshot.CpuTempC.Value:0.0}°C >= {cpuLimit:0}°C");
                return;
            }

            if (snapshot.GpuTempC.HasValue && snapshot.GpuTempC.Value >= GpuThermalLimitC)
            {
                SwitchToAuto("Failsafe_GpuHot", $"GPU {snapshot.GpuTempC.Value:0.0}°C >= {GpuThermalLimitC:0}°C");
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            TimeSpan elapsed = nowUtc - lastRefresh;

            if (mode == FanControlMode.CustomCurve)
            {
                double rawMax = Math.Max(snapshot.CpuTempC.Value, snapshot.GpuTempC ?? 0.0);
                double smoothed;
                lock (_stateLock)
                {
                    smoothed = _curveEvaluator.SmoothTemperature(rawMax);
                }

                int desiredLevel = FanCurveEvaluator.EvaluateLevel(smoothed, curvePts);
                if (FanCurveEvaluator.ShouldUpdateFanLevel(currentLvl, desiredLevel, elapsed) ||
                    elapsed >= ManualKeepAliveInterval)
                {
                    var res = _wmi.SetSafeManualFanLevel(desiredLevel, profile, equalCpuGpu: true);
                    if (res.Success)
                    {
                        lock (_stateLock)
                        {
                            _manualLevel = res.AppliedLevel;
                            _lastManualRefreshUtc = nowUtc;
                        }
                        if (res.AppliedLevel != currentLvl)
                            StateChanged?.Invoke(this, EventArgs.Empty);
                    }
                }
            }
            else if (elapsed >= ManualKeepAliveInterval)
            {
                _wmi.SetSafeManualFanLevel(currentLvl, profile);
                lock (_stateLock)
                {
                    _lastManualRefreshUtc = nowUtc;
                }
            }
            return;
        }

        // === BRANCH B: LIBRARY MODE ZERO-RPM (< 50°C) ===
        if (profile != ThermalProfile.Quiet || !quietZeroRpmEnabled)
        {
            if (isZeroRpmActive)
                ExitZeroRpmToBiosAuto(ThermalProfile.Quiet, thermalWake: false);
            return;
        }

        if (cpuSensorStale)
        {
            if (isZeroRpmActive)
                ExitZeroRpmToBiosAuto(ThermalProfile.Quiet, thermalWake: true);
            return;
        }

        double maxTempC = Math.Max(snapshot.CpuTempC!.Value, snapshot.GpuTempC ?? 0.0);

        if (isZeroRpmActive)
        {
            if (maxTempC >= ZeroRpmWakeTempC)
            {
                ExitZeroRpmToBiosAuto(ThermalProfile.Quiet, thermalWake: true);
                return;
            }

            if ((DateTime.UtcNow - lastRefresh) >= ManualKeepAliveInterval)
            {
                _wmi.SetQuietZeroRpm();
                lock (_stateLock)
                {
                    _lastManualRefreshUtc = DateTime.UtcNow;
                }
            }
        }
        else
        {
            bool readyToEnter = false;
            if (hadThermalWake)
            {
                if (maxTempC <= ZeroRpmReenterTempC)
                {
                    if (!coolSince.HasValue)
                    {
                        lock (_stateLock) _coolBelowReenterSinceUtc = snapshot.SampledAtUtc;
                    }
                    else if ((snapshot.SampledAtUtc - coolSince.Value) >= ZeroRpmCoolHoldDuration)
                    {
                        readyToEnter = true;
                    }
                }
                else
                {
                    lock (_stateLock) _coolBelowReenterSinceUtc = null;
                }
            }
            else if (maxTempC < ZeroRpmWakeTempC)
            {
                readyToEnter = true;
            }

            if (readyToEnter)
            {
                _watchdog.StartForManualMode(ThermalProfile.Quiet);
                if (_wmi.SetQuietZeroRpm())
                {
                    lock (_stateLock)
                    {
                        _isZeroRpmActive = true;
                        _coolBelowReenterSinceUtc = null;
                        _lastManualRefreshUtc = DateTime.UtcNow;
                    }
                    ZeroRpmStateChanged?.Invoke(this, true);
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    _watchdog.StopGracefully();
                }
            }
        }
    }

    private void ExitZeroRpmToBiosAuto(ThermalProfile profile, bool thermalWake)
    {
        lock (_stateLock)
        {
            _isZeroRpmActive = false;
            _coolBelowReenterSinceUtc = null;
            if (thermalWake)
                _hadZeroRpmThermalWake = true;
        }

        _wmi.RestoreAutoFans(profile);
        _watchdog.StopGracefully();

        ZeroRpmStateChanged?.Invoke(this, false);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            SwitchToAuto("Failsafe_Sleep", "Pre-sleep Suspend Auto revert");
        }
        else if (e.Mode == PowerModes.Resume)
        {
            ThermalProfile profile;
            lock (_stateLock)
            {
                profile = _activeProfile;
                _mode = FanControlMode.Auto;
                _isZeroRpmActive = false;
            }
            _wmi.RestoreAutoFans(profile);
            _watchdog.StopGracefully();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        SwitchToAuto("Failsafe_Shutdown", $"SessionEnding ({e.Reason})");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;

        SwitchToAuto();
    }
}
