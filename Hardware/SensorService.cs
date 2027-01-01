using System.Diagnostics;
using System.Globalization;
using System.ServiceProcess;
using LibreHardwareMonitor.Hardware;
using WinForms = System.Windows.Forms;

namespace VHelper.Hardware;

public sealed record LiveTelemetrySnapshot(
    double? CpuTempC,
    double? CpuLoadPct,
    double? CpuPowerW,
    double? GpuTempC,
    double? GpuLoadPct,
    double? GpuPowerW,
    int? CpuFanRpm,
    int? GpuFanRpm,
    int CpuFanLevel,
    int GpuFanLevel,
    int? BatteryPercent,
    bool IsPluggedIn,
    double? BatteryRateW,
    DateTime SampledAtUtc,
    DateTime? LastValidCpuTempUtc,
    DateTime? LastValidGpuTempUtc,
    string CpuTempSource = "None");

public sealed class SensorService : IDisposable
{
    private readonly HpWmiClient _wmiClient;
    private readonly object _lhmLock = new();
    private Computer? _computer;
    private bool _lhmInitialized;

    private PerformanceCounter? _acpiThermalCounter;
    private PerformanceCounter? _cpuLoadCounter;
    private bool _perfCountersInitialized;

    private DateTime? _lastValidCpuTempUtc;
    private DateTime? _lastValidGpuTempUtc;

    public SensorService(HpWmiClient wmiClient)
    {
        _wmiClient = wmiClient;
    }

    public static bool IsPawnIoInstalled()
    {
        try
        {
            using var sc = new ServiceController("PawnIO");
            _ = sc.Status;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void EnsureLhmInitialized()
    {
        if (_lhmInitialized) return;
        lock (_lhmLock)
        {
            if (_lhmInitialized) return;
            try
            {
                _computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsBatteryEnabled = true,
                    IsMotherboardEnabled = false,
                    IsMemoryEnabled = false,
                    IsStorageEnabled = false,
                    IsNetworkEnabled = false
                };
                _computer.Open();
            }
            catch
            {
                _computer = null;
            }
            finally
            {
                _lhmInitialized = true;
            }
        }
    }

    private void EnsurePerfCountersInitialized()
    {
        if (_perfCountersInitialized) return;
        _perfCountersInitialized = true;

        try
        {
            var cat = new PerformanceCounterCategory("Thermal Zone Information");
            var instances = cat.GetInstanceNames();

            // Prefer \_TZ.TSZ0 (HP Victus primary CPU/SoC ACPI thermal zone), otherwise pick highest valid zone
            string? bestInstance = instances.FirstOrDefault(i => i.Contains("TSZ0", StringComparison.OrdinalIgnoreCase));
            if (bestInstance == null)
            {
                double bestTemp = -999;
                foreach (var inst in instances)
                {
                    try
                    {
                        using var probe = new PerformanceCounter("Thermal Zone Information", "High Precision Temperature", inst, true);
                        double c = (probe.NextValue() / 10.0) - 273.15;
                        if (c > 10 && c < 115 && c > bestTemp)
                        {
                            bestTemp = c;
                            bestInstance = inst;
                        }
                    }
                    catch { }
                }
            }

            if (bestInstance != null)
            {
                _acpiThermalCounter = new PerformanceCounter("Thermal Zone Information", "High Precision Temperature", bestInstance, true);
                _ = _acpiThermalCounter.NextValue();
            }
        }
        catch { }

        try
        {
            _cpuLoadCounter = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", true);
            _ = _cpuLoadCounter.NextValue();
        }
        catch { }
    }

    public LiveTelemetrySnapshot Sample()
    {
        EnsureLhmInitialized();
        EnsurePerfCountersInitialized();

        double? cpuTemp = null;
        string cpuTempSource = "None";
        double? cpuLoad = null;
        double? cpuPower = null;
        double? gpuTemp = null;
        double? gpuLoad = null;
        double? gpuPower = null;
        int? batteryPct = null;
        double? batteryRateW = null;

        lock (_lhmLock)
        {
            if (_computer != null)
            {
                try
                {
                    foreach (var hw in _computer.Hardware)
                    {
                        hw.Update();
                        foreach (var sub in hw.SubHardware)
                            sub.Update();

                        if (hw.HardwareType == HardwareType.Cpu)
                        {
                            foreach (var sensor in hw.Sensors)
                            {
                                if (sensor.SensorType == SensorType.Temperature &&
                                    sensor.Value.HasValue &&
                                    sensor.Value.Value > 10 &&
                                    sensor.Value.Value < 120)
                                {
                                    string name = sensor.Name ?? "";
                                    if (name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                                        name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                                        name.Contains("Core (Tctl", StringComparison.OrdinalIgnoreCase))
                                    {
                                        cpuTemp = sensor.Value.Value;
                                        cpuTempSource = "LHM";
                                    }
                                    else if (!cpuTemp.HasValue)
                                    {
                                        cpuTemp = sensor.Value.Value;
                                        cpuTempSource = "LHM";
                                    }
                                }
                                else if (sensor.SensorType == SensorType.Load &&
                                         string.Equals(sensor.Name, "CPU Total", StringComparison.OrdinalIgnoreCase) &&
                                         sensor.Value.HasValue)
                                {
                                    cpuLoad = sensor.Value.Value;
                                }
                                else if (sensor.SensorType == SensorType.Power &&
                                         sensor.Name != null &&
                                         sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) &&
                                         sensor.Value.HasValue)
                                {
                                    cpuPower = sensor.Value.Value;
                                }
                            }
                        }
                        else if (hw.HardwareType == HardwareType.GpuNvidia)
                        {
                            foreach (var sensor in hw.Sensors)
                            {
                                if (sensor.SensorType == SensorType.Temperature &&
                                    sensor.Name != null &&
                                    sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) &&
                                    sensor.Value.HasValue)
                                {
                                    gpuTemp = sensor.Value.Value;
                                }
                                else if (sensor.SensorType == SensorType.Load &&
                                         sensor.Name != null &&
                                         sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) &&
                                         sensor.Value.HasValue)
                                {
                                    gpuLoad = sensor.Value.Value;
                                }
                                else if (sensor.SensorType == SensorType.Power &&
                                         sensor.Name != null &&
                                         sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) &&
                                         sensor.Value.HasValue)
                                {
                                    gpuPower = sensor.Value.Value;
                                }
                            }
                        }
                        else if (hw.HardwareType == HardwareType.Battery)
                        {
                            foreach (var sensor in hw.Sensors)
                            {
                                if (sensor.SensorType == SensorType.Level &&
                                    sensor.Name != null &&
                                    sensor.Name.Contains("Charge", StringComparison.OrdinalIgnoreCase) &&
                                    sensor.Value.HasValue)
                                {
                                    batteryPct = (int)Math.Round(sensor.Value.Value);
                                }
                                else if (sensor.SensorType == SensorType.Power && sensor.Value.HasValue)
                                {
                                    batteryRateW = sensor.Value.Value;
                                }
                            }
                        }
                    }
                }
                catch { }
            }
        }

        // HVCI-safe fallback: Windows native ACPI Thermal Zone (\_TZ.TSZ0) when WinRing0/LHM CPU driver is blocked
        if (!cpuTemp.HasValue && _acpiThermalCounter != null)
        {
            try
            {
                double c = (_acpiThermalCounter.NextValue() / 10.0) - 273.15;
                if (c > 10 && c < 120)
                {
                    cpuTemp = c;
                    cpuTempSource = "ACPI";
                }
            }
            catch { }
        }

        if (!cpuLoad.HasValue && _cpuLoadCounter != null)
        {
            try
            {
                cpuLoad = Math.Clamp(_cpuLoadCounter.NextValue(), 0, 100);
            }
            catch { }
        }

        // Fallback GPU read via nvidia-smi if LHM missed RTX 4050
        if (!gpuTemp.HasValue)
        {
            var (t, l, p) = ReadNvidiaSmiFallback();
            gpuTemp ??= t;
            gpuLoad ??= l;
            gpuPower ??= p;
        }

        // Zero-allocation native Windows PowerStatus read
        bool isPluggedIn = false;
        try
        {
            var ps = WinForms.SystemInformation.PowerStatus;
            isPluggedIn = ps.PowerLineStatus == WinForms.PowerLineStatus.Online;
            if (!batteryPct.HasValue && ps.BatteryLifePercent is >= 0f and <= 1f)
            {
                batteryPct = (int)Math.Round(ps.BatteryLifePercent * 100f);
            }
        }
        catch { }

        // Read live HP WMI 0x2D fan speeds (RPM/100 units)
        var fans = _wmiClient.GetFanLevels();
        int? cpuFanRpm = fans.Success ? fans.CpuRpmApprox : null;
        int? gpuFanRpm = fans.Success ? fans.GpuRpmApprox : null;

        DateTime now = DateTime.UtcNow;
        if (cpuTemp.HasValue && cpuTemp.Value > 5 && cpuTemp.Value < 125)
            _lastValidCpuTempUtc = now;
        else
            cpuTemp = null;

        if (gpuTemp.HasValue && gpuTemp.Value > 5 && gpuTemp.Value < 125)
            _lastValidGpuTempUtc = now;
        else
            gpuTemp = null;

        return new LiveTelemetrySnapshot(
            cpuTemp,
            cpuLoad,
            cpuPower,
            gpuTemp,
            gpuLoad,
            gpuPower,
            cpuFanRpm,
            gpuFanRpm,
            fans.CpuLevel,
            fans.GpuLevel,
            batteryPct,
            isPluggedIn,
            batteryRateW,
            now,
            _lastValidCpuTempUtc,
            _lastValidGpuTempUtc,
            cpuTempSource);
    }

    private static (double? Temp, double? Load, double? Power) ReadNvidiaSmiFallback()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=temperature.gpu,utilization.gpu,power.draw --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return (null, null, null);

            string output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(1200);

            if (!string.IsNullOrWhiteSpace(output))
            {
                var parts = output.Split(',');
                double? temp = parts.Length > 0 && double.TryParse(parts[0].Trim(), CultureInfo.InvariantCulture, out var t) ? t : null;
                double? load = parts.Length > 1 && double.TryParse(parts[1].Trim(), CultureInfo.InvariantCulture, out var l) ? l : null;
                double? power = parts.Length > 2 && double.TryParse(parts[2].Trim(), CultureInfo.InvariantCulture, out var p) ? p : null;
                return (temp, load, power);
            }
        }
        catch { }

        return (null, null, null);
    }

    public void Dispose()
    {
        try { _acpiThermalCounter?.Dispose(); } catch { }
        try { _cpuLoadCounter?.Dispose(); } catch { }
        _acpiThermalCounter = null;
        _cpuLoadCounter = null;

        lock (_lhmLock)
        {
            try { _computer?.Close(); } catch { }
            _computer = null;
        }
    }
}
