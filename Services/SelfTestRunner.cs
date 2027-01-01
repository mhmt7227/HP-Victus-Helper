using VHelper.Hardware;

namespace VHelper.Services;

/// <summary>
/// Non-destructive automated verification suite ("--self-test").
/// Verifies 8BD4 fan clamping invariants, thermal/sensor failsafe refusals, native CPU Boost API, and HP service discovery.
/// </summary>
public static class SelfTestRunner
{
    public static int Run()
    {
        int passed = 0;
        int failed = 0;

        void Assert(string name, bool condition, string detail = "")
        {
            if (condition)
            {
                passed++;
                Console.WriteLine($"[PASS] {name}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
            }
            else
            {
                failed++;
                Console.WriteLine($"[FAIL] {name}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
            }
        }

        Console.WriteLine("=== V-Helper Automated Safety & Logic Self-Test ===");

        // 1. 8BD4 Fan level hard bounds (RPM/100: floor=18, cap=54 for both CPU & GPU, BIOS +3 GPU offset, never 0, never 100)
        Assert("FanClamp floor (0 -> 18)", HpWmiClient.ClampSafeLevel(0) == 18, $"got {HpWmiClient.ClampSafeLevel(0)}");
        Assert("FanClamp floor (-5 -> 18)", HpWmiClient.ClampSafeLevel(-5) == 18, $"got {HpWmiClient.ClampSafeLevel(-5)}");
        Assert("FanClamp mid (25 -> 25)", HpWmiClient.ClampSafeLevel(25) == 25, $"got {HpWmiClient.ClampSafeLevel(25)}");
        Assert("FanClamp cap (54 -> 54)", HpWmiClient.ClampSafeLevel(54) == 54, $"got {HpWmiClient.ClampSafeLevel(54)}");
        Assert("FanClamp over-cap (58 -> 54)", HpWmiClient.ClampSafeLevel(58) == 54, $"got {HpWmiClient.ClampSafeLevel(58)}");
        Assert("FanClamp Max/100 blocked (100 -> 54)", HpWmiClient.ClampSafeLevel(100) == 54, $"got {HpWmiClient.ClampSafeLevel(100)}");
        Assert("GpuFan BIOS +3 at CPU 18 (18 -> 21)", HpWmiClient.ComputeGpuLevel(18) == 21, $"got {HpWmiClient.ComputeGpuLevel(18)}");
        Assert("GpuFan BIOS +3 at CPU 35 (35 -> 38)", HpWmiClient.ComputeGpuLevel(35) == 38, $"got {HpWmiClient.ComputeGpuLevel(35)}");
        Assert("GpuFan capped at 54 for CPU 52 (52 -> 54)", HpWmiClient.ComputeGpuLevel(52) == 54, $"got {HpWmiClient.ComputeGpuLevel(52)}");
        Assert("GpuFan capped at 54 for CPU 54 (54 -> 54)", HpWmiClient.ComputeGpuLevel(54) == 54, $"got {HpWmiClient.ComputeGpuLevel(54)}");
        Assert("TDP profile map Balanced == 30W", HpWmiClient.GetTargetTdpForProfile(ThermalProfile.Balanced) == 30);
        Assert("TDP clamp bounds (5 -> 15, 99 -> 45)", HpWmiClient.ClampConcurrentTdp(5) == 15 && HpWmiClient.ClampConcurrentTdp(99) == 45);

        // 1b. Custom Fan Curve interpolation, clamping & anti-hunting hysteresis
        var curvePts = FanFailsafeGuard.BuildPoints([40, 50, 60, 70, 78, 84], [18, 22, 28, 36, 45, 54]);
        Assert("FanCurve below 40°C holds 18", FanCurveEvaluator.EvaluateLevel(35, curvePts) == 18);
        Assert("FanCurve midpoint 65°C == 32", FanCurveEvaluator.EvaluateLevel(65, curvePts) == 32);
        Assert("FanCurve above 84°C caps at 54", FanCurveEvaluator.EvaluateLevel(88, curvePts) == 54);
        var unsafePts = FanFailsafeGuard.BuildPoints([40, 50, 60, 70, 78, 84], [0, 10, 30, 40, 80, 100]);
        Assert("FanCurve clamps 0->18 and 100->54",
            FanCurveEvaluator.EvaluateLevel(35, unsafePts) == 18 && FanCurveEvaluator.EvaluateLevel(90, unsafePts) == 54);
        Assert("FanCurve hysteresis ignores 1-level drop",
            !FanCurveEvaluator.ShouldUpdateFanLevel(30, 29, TimeSpan.FromSeconds(10)));
        Assert("FanCurve ramps UP promptly after 4s",
            FanCurveEvaluator.ShouldUpdateFanLevel(30, 31, TimeSpan.FromSeconds(5)));

        // 2. FanFailsafeGuard pre-entry safety checks (no WMI writes triggered when refused!)
        using var wmi = new HpWmiClient();
        using var wd = new WatchdogManager();
        using var guard = new FanFailsafeGuard(wmi, wd);

        var rNull = guard.EnableSafeManual(25, null);
        Assert("Failsafe refuses manual without CPU sensor", !rNull.Success && guard.CurrentMode == FanControlMode.Auto, rNull.Error ?? "");

        var now = DateTime.UtcNow;
        var hotCpuSnap = new LiveTelemetrySnapshot(86.0, 50, 35, 50.0, 10, 10, 2500, 2500, 25, 25, 100, true, 0, now, now, now);
        var rHotCpu = guard.EnableSafeManual(25, hotCpuSnap);
        Assert("Failsafe refuses manual when CPU >= 85°C", !rHotCpu.Success && guard.CurrentMode == FanControlMode.Auto, rHotCpu.Error ?? "");

        var hotGpuSnap = new LiveTelemetrySnapshot(60.0, 30, 20, 83.0, 95, 70, 2500, 2500, 25, 25, 100, true, 0, now, now, now);
        var rHotGpu = guard.EnableSafeManual(25, hotGpuSnap);
        Assert("Failsafe refuses manual when GPU >= 82°C", !rHotGpu.Success && guard.CurrentMode == FanControlMode.Auto, rHotGpu.Error ?? "");

        // 2b. Deadlock regression test: StateChanged listener reads ActiveProfile & CurrentMode on a separate thread
        bool stateEventCompletedWithoutDeadlock = false;
        guard.StateChanged += (_, _) =>
        {
            var t = Task.Run(() =>
            {
                _ = guard.ActiveProfile;
                _ = guard.CurrentMode;
            });
            stateEventCompletedWithoutDeadlock = t.Wait(1500);
        };
        guard.ApplyThermalProfile(ThermalProfile.Balanced);
        Assert("StateChanged never deadlocks cross-thread readers", stateEventCompletedWithoutDeadlock);

        // 2c. Quiet Mode Zero-RPM (<50°C) safety checks
        guard.ApplyThermalProfile(ThermalProfile.Balanced);
        var coolSnap = new LiveTelemetrySnapshot(42.0, 5, 10, 38.0, 0, 2, 1800, 2100, 18, 21, 100, true, 0, now, now, now, "LHM");
        guard.EvaluateTelemetry(coolSnap);
        Assert("Zero-RPM blocked in Balanced mode", !guard.IsZeroRpmActive);

        guard.EnableZeroRpmMode();
        var warm51Snap = new LiveTelemetrySnapshot(51.0, 20, 18, 40.0, 5, 5, 2200, 2500, 22, 25, 100, true, 0, now, now, now, "LHM");
        guard.EvaluateTelemetry(warm51Snap);
        Assert("Zero-RPM blocked in 0 RPM mode when temp >= 50°C", !guard.IsZeroRpmActive);
        guard.ApplyThermalProfile(ThermalProfile.Balanced);

        // 3. HVCI-safe live CPU temperature & load read
        using var sensorSvc = new SensorService(wmi);
        var liveSnap = sensorSvc.Sample();
        Assert("HVCI-safe CPU/Zone temp readable", liveSnap.CpuTempC.HasValue,
            $"Temp={liveSnap.CpuTempC?.ToString("0.1") ?? "null"}°C Source={liveSnap.CpuTempSource} Load={liveSnap.CpuLoadPct?.ToString("0") ?? "?"}%");

        // 4. Native Win32 powrprof.dll CPU Boost live read
        var powerSvc = new PowerService();
        bool? boost = powerSvc.IsCpuBoostEnabled();
        Assert("Native powrprof.dll reads CPU Boost state", boost.HasValue, $"BoostEnabled={boost}");

        // 5. HP Service discovery
        var hpSvc = new HpServiceManager();
        var (running, total) = hpSvc.GetCounts();
        Assert("HP Services discovered", total >= 1, $"Running={running}/{total}");

        // 6. ConfigService load/save
        var cfg = new ConfigService();
        Assert("ConfigService language valid", cfg.Current.Language is "tr" or "en", $"Lang={cfg.Current.Language}");

        // 7. Task Scheduler elevated autostart XML verification (no HKCU\Run, laptop battery safe, HighestAvailable)
        string taskXml = StartupService.BuildTaskXml(@"C:\V-Helper\V-Helper.exe", @"PC\User");
        bool xmlValid = taskXml.Contains("<RunLevel>HighestAvailable</RunLevel>") &&
                        taskXml.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>") &&
                        taskXml.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>") &&
                        taskXml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
        Assert("Task Scheduler autostart XML uses HighestAvailable + battery-safe settings", xmlValid);

        // 8. Display refresh rate discovery (Win32 EnumDisplaySettings)
        var dispSvc = new DisplayRefreshService();
        var dispInfo = dispSvc.GetInfo();
        Assert("Win32 DisplayRefreshService reads supported rates (Eco >= 60Hz)",
            dispInfo.CurrentHz >= 40 && dispInfo.MinHz >= 60 && dispInfo.SupportedRates.Length >= 1,
            $"Current={dispInfo.CurrentHz}Hz Eco={dispInfo.MinHz}Hz Max={dispInfo.MaxHz}Hz");

        // 9. PawnIO driver detection (LibreHardwareMonitorLib 0.9.6+ replaces WinRing0 with PawnIO)
        bool pawnIo = SensorService.IsPawnIoInstalled();
        Console.WriteLine($"[INFO] PawnIO driver installed: {pawnIo} (LibreHardwareMonitorLib 0.9.6 - zero WinRing0)");

        Console.WriteLine($"=== Summary: {passed} PASSED, {failed} FAILED ===");
        return failed == 0 ? 0 : 1;
    }
}
