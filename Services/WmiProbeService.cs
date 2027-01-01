using System.Diagnostics;
using System.IO;
using System.Management;
using System.ServiceProcess;
using System.Text;

namespace VHelper.Services;

public sealed record WmiQueryResult(
    string Label,
    uint Command,
    uint CommandType,
    string Method,
    bool Success,
    uint ReturnCode,
    byte[] Data,
    string? ErrorMessage = null);

public sealed record QuickTelemetry(
    string ModelName,
    string BoardId,
    string BiosVersion,
    int? BatteryPercent,
    bool IsPluggedIn,
    double? GpuTempC,
    double? GpuPowerW,
    int RunningHpServices,
    int TotalHpServices);

public sealed class WmiProbeService
{
    public static readonly string[] KnownHpServices =
    [
        "HPOmenCap",
        "HPAppHelperCap",
        "HPDiagsCap",
        "HPNetworkCap",
        "HPSysInfoCap",
        "HpTouchpointAnalyticsService"
    ];

    public QuickTelemetry ReadQuickTelemetry()
    {
        string model = "HP Victus";
        string board = "8BD4";
        string bios = "-";
        int? batteryPct = null;
        bool pluggedIn = false;

        try
        {
            using var cs = new ManagementObjectSearcher("SELECT Model FROM Win32_ComputerSystem");
            foreach (ManagementObject obj in cs.Get())
            {
                model = obj["Model"]?.ToString()?.Trim() ?? model;
                break;
            }
        }
        catch { }

        try
        {
            using var bb = new ManagementObjectSearcher("SELECT Product FROM Win32_BaseBoard");
            foreach (ManagementObject obj in bb.Get())
            {
                board = obj["Product"]?.ToString()?.Trim() ?? board;
                break;
            }
        }
        catch { }

        try
        {
            using var b = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
            foreach (ManagementObject obj in b.Get())
            {
                bios = obj["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? bios;
                break;
            }
        }
        catch { }

        try
        {
            using var bat = new ManagementObjectSearcher("SELECT EstimatedChargeRemaining, BatteryStatus FROM Win32_Battery");
            foreach (ManagementObject obj in bat.Get())
            {
                if (obj["EstimatedChargeRemaining"] != null)
                    batteryPct = Convert.ToInt32(obj["EstimatedChargeRemaining"]);
                if (obj["BatteryStatus"] != null)
                {
                    int status = Convert.ToInt32(obj["BatteryStatus"]);
                    pluggedIn = status is 2 or 6 or 7 or 8 or 9;
                }
                break;
            }
        }
        catch { }

        var (gpuTemp, gpuPower) = ReadNvidiaQuick();
        var (runningHp, totalHp) = CountHpServices();

        return new QuickTelemetry(model, board, bios, batteryPct, pluggedIn, gpuTemp, gpuPower, runningHp, totalHp);
    }

    public (int Running, int Total) CountHpServices()
    {
        int running = 0;
        int total = 0;

        foreach (var svcName in KnownHpServices)
        {
            try
            {
                using var sc = new ServiceController(svcName);
                var status = sc.Status;
                total++;
                if (status == ServiceControllerStatus.Running || status == ServiceControllerStatus.StartPending)
                    running++;
            }
            catch
            {
                // Service not installed on this machine
            }
        }

        return (running, total);
    }

    private static (double? TempC, double? PowerW) ReadNvidiaQuick()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=temperature.gpu,power.draw --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return (null, null);

            string output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(1500);

            if (!string.IsNullOrWhiteSpace(output))
            {
                var parts = output.Split(',');
                double? temp = parts.Length > 0 && double.TryParse(parts[0].Trim(), System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : null;
                double? power = parts.Length > 1 && double.TryParse(parts[1].Trim(), System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : null;
                return (temp, power);
            }
        }
        catch { }

        return (null, null);
    }

    /// <summary>
    /// Executes strictly READ-ONLY HP WMI queries on root\wmi:hpqBIntM.
    /// NEVER writes fan speeds, NEVER sends Max Fan / 100%, NEVER modifies BIOS state.
    /// </summary>
    public (string ReportText, string SavedPath, List<WmiQueryResult> Results) RunReadOnlyWmiProbe()
    {
        var sb = new StringBuilder();
        var results = new List<WmiQueryResult>();

        var quick = ReadQuickTelemetry();
        sb.AppendLine("=== V-Helper Phase 0 Read-Only HP WMI Probe ===");
        sb.AppendLine($"Timestamp : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Model     : {quick.ModelName}");
        sb.AppendLine($"Board ID  : {quick.BoardId}");
        sb.AppendLine($"BIOS      : {quick.BiosVersion}");
        sb.AppendLine($"Battery   : {quick.BatteryPercent?.ToString() ?? "?"}% (AC: {quick.IsPluggedIn})");
        sb.AppendLine($"NVIDIA GPU: {quick.GpuTempC?.ToString("0.0") ?? "?"} C | {quick.GpuPowerW?.ToString("0.0") ?? "?"} W");
        sb.AppendLine($"HP Svcs   : {quick.RunningHpServices}/{quick.TotalHpServices} running");
        sb.AppendLine("Safety    : 100% READ-ONLY (zero write opcodes, zero fan writes, zero Max Fan)");
        sb.AppendLine();

        // Strictly read-only opcodes only
        (string Label, uint Cmd, uint CmdType, string Method)[] readQueries =
        [
            ("FanCount (0x10)",           0x20008, 0x10, "hpqBIOSInt4"),
            ("GpuPowerGet (0x21)",        0x20008, 0x21, "hpqBIOSInt4"),
            ("SysDesignData (0x28)",      0x20008, 0x28, "hpqBIOSInt128"),
            ("VictusSFanGet (0x2D)",      0x20008, 0x2D, "hpqBIOSInt128"),
            ("VictusSFanTable (0x2F)",    0x20008, 0x2F, "hpqBIOSInt128"),
            ("GpuModeLegacy (0x01/0x52)", 0x00001, 0x52, "hpqBIOSInt4"),
            ("GpuModeGM (0x20008/0x52)",  0x20008, 0x52, "hpqBIOSInt4"),
            ("BatteryGBCO (0x01/0x2B)",   0x00001, 0x2B, "hpqBIOSInt4"),
            ("BatteryGBCO (0x20008/0x2B)",0x20008, 0x2B, "hpqBIOSInt4")
        ];

        sb.AppendLine("=== HP BIOS WMI (root\\wmi : hpqBIntM) Read Queries ===");
        foreach (var q in readQueries)
        {
            var res = InvokeReadOnlyBiosMethod(q.Label, q.Cmd, q.CmdType, q.Method);
            results.Add(res);

            if (res.ErrorMessage != null)
            {
                sb.AppendLine($"[ERR ] {res.Label,-26} | {res.ErrorMessage}");
            }
            else
            {
                string status = res.ReturnCode == 0 ? "PASS" : $"RC={res.ReturnCode}";
                int previewLen = Math.Min(32, res.Data.Length);
                string hex = previewLen > 0
                    ? string.Join(" ", res.Data.Take(previewLen).Select(b => b.ToString("X2")))
                    : "(empty)";
                sb.AppendLine($"[{status,-4}] {res.Label,-26} | Bytes: {hex}");

                if (res.ReturnCode == 0 && q.CmdType == 0x2D && res.Data.Length >= 2)
                {
                    sb.AppendLine($"       -> Decoded 0x2D raw bytes[0..3]: [{string.Join(", ", res.Data.Take(Math.Min(4, res.Data.Length)))}] (possible RPM/100 or raw RPM pairs)");
                }
                if (res.ReturnCode == 0 && q.CmdType == 0x52 && res.Data.Length >= 1)
                {
                    string modeHint = res.Data[0] switch
                    {
                        0 => "Hybrid",
                        1 => "Discrete (dGPU)",
                        2 => "Optimus",
                        _ => $"Unknown (0x{res.Data[0]:X2})"
                    };
                    sb.AppendLine($"       -> Decoded 0x52 GPU Mode byte[0] = {res.Data[0]} ({modeHint})");
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine("=== Active HP/OMEN Services ===");
        foreach (var svcName in KnownHpServices)
        {
            try
            {
                using var sc = new ServiceController(svcName);
                sb.AppendLine($"  {svcName,-30} : {sc.Status} ({sc.DisplayName})");
            }
            catch
            {
                sb.AppendLine($"  {svcName,-30} : Not Installed");
            }
        }

        string reportText = sb.ToString();
        string savedPath = SaveReport(reportText);
        return (reportText, savedPath, results);
    }

    private static WmiQueryResult InvokeReadOnlyBiosMethod(string label, uint command, uint commandType, string methodName)
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\wmi");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM hpqBIntM"));
            ManagementObject? instance = null;
            foreach (ManagementObject obj in searcher.Get())
            {
                instance = obj;
                break;
            }

            if (instance == null)
            {
                return new WmiQueryResult(label, command, commandType, methodName, false, uint.MaxValue, [], "hpqBIntM instance not found");
            }

            using (instance)
            using (var dataInClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null))
            using (var dataIn = dataInClass.CreateInstance())
            {
                dataIn["Sign"] = Encoding.ASCII.GetBytes("SECU");
                dataIn["Command"] = command;
                dataIn["CommandType"] = commandType;
                dataIn["Size"] = 4u;
                dataIn["hpqBData"] = new byte[] { 0, 0, 0, 0 };

                using var inParams = instance.GetMethodParameters(methodName);
                inParams["InData"] = dataIn;

                using var outParams = instance.InvokeMethod(methodName, inParams, null);
                var outData = (ManagementBaseObject)outParams["OutData"];

                uint returnCode = Convert.ToUInt32(outData["rwReturnCode"]);
                byte[] data = outData["Data"] as byte[] ?? [];

                return new WmiQueryResult(label, command, commandType, methodName, returnCode == 0, returnCode, data);
            }
        }
        catch (Exception ex)
        {
            return new WmiQueryResult(label, command, commandType, methodName, false, uint.MaxValue, [], ex.Message);
        }
    }

    private static string SaveReport(string reportText)
    {
        string primaryPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "V-Helper",
            "wmi_probe_report.txt");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(primaryPath)!);
            File.WriteAllText(primaryPath, reportText, Encoding.UTF8);
        }
        catch { }

        // Also mirror to AppBaseDirectory and project root (if running from bin/Debug/...)
        try
        {
            string localPath = Path.Combine(AppContext.BaseDirectory, "wmi_probe_report.txt");
            File.WriteAllText(localPath, reportText, Encoding.UTF8);

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 4 && dir?.Parent != null; i++)
            {
                dir = dir.Parent;
                if (File.Exists(Path.Combine(dir.FullName, "VHelper.csproj")))
                {
                    string projReport = Path.Combine(dir.FullName, "wmi_probe_report.txt");
                    File.WriteAllText(projReport, reportText, Encoding.UTF8);
                    return projReport;
                }
            }

            return localPath;
        }
        catch
        {
            return primaryPath;
        }
    }
}
