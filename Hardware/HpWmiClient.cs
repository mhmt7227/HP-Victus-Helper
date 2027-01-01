using System.IO;
using System.Management;
using System.Text;

namespace VHelper.Hardware;

public enum ThermalProfile : byte
{
    Quiet = 0x50,
    Balanced = 0x30,
    Performance = 0x31
}

public sealed record FanLevels(int CpuLevel, int GpuLevel, bool Success, uint ReturnCode)
{
    public int CpuRpmApprox => CpuLevel * 100;
    public int GpuRpmApprox => GpuLevel * 100;
}

public sealed record FanTableEntry(int Index, int CpuRpmApprox, int GpuRpmApprox, int NoiseDb);

public sealed record FanTableResult(
    bool Success,
    uint ReturnCode,
    byte HeaderByte0,
    byte HeaderByte1,
    List<FanTableEntry> Entries,
    byte[] RawBytes);

public enum GpuSwitchMode : byte
{
    Hybrid = 0x00,
    Discrete = 0x01,
    Optimus = 0x02,
    Unknown = 0xFF
}

public sealed record GpuModeResult(bool Supported, GpuSwitchMode Mode, uint ReturnCode, uint UsedCommand);

public sealed class HpWmiClient : IDisposable
{
    private const uint CmdRead = 0x00001;
    private const uint CmdWrite = 0x00002;
    private const uint CmdGameMode = 0x20008;
    private const uint OpFanCount = 0x10;
    private const uint OpSetThermalPolicy = 0x1A;
    private const uint OpGetGpuPower = 0x21;
    private const uint OpSetGpuPower = 0x22;
    private const uint OpSetPowerLimits = 0x29;
    private const uint OpGetFanLevel = 0x2D;
    private const uint OpSetFanLevel = 0x2E;
    private const uint OpGetFanTable = 0x2F;
    private const uint OpGpuMode = 0x52;

    public const int MinConcurrentTdpW = 15;
    public const int QuietConcurrentTdpW = 25;
    public const int BalancedConcurrentTdpW = 30; // Matches 8BD4 SysDesignData (0x28) byte 8 = 0x1E (30W)
    public const int PerformanceConcurrentTdpW = 45; // Matches OGH TppMaxValue = 45W
    public const int MaxConcurrentTdpW = 45;

    public static byte ClampConcurrentTdp(int watts) =>
        (byte)Math.Clamp(watts, MinConcurrentTdpW, MaxConcurrentTdpW);

    public static int GetTargetTdpForProfile(ThermalProfile profile) => profile switch
    {
        ThermalProfile.Quiet => QuietConcurrentTdpW,
        ThermalProfile.Performance => PerformanceConcurrentTdpW,
        _ => BalancedConcurrentTdpW
    };

    /// <summary>
    /// Minimum allowed manual fan level (RPM / 100), matching the first non-zero 8BD4 0x2F BIOS table entry (1800/2100 RPM).
    /// Prevents stalling fans at 0 RPM.
    /// </summary>
    public const int MinSafeManualLevel = 18; // ~1800 RPM CPU / ~2100 RPM GPU

    /// <summary>
    /// Upper manual ceiling (RPM / 100) for BOTH CPU and GPU fans (~5400 RPM).
    /// Uses 8BD4 BIOS F.31 0x2F factory table pairing (GPU = CPU + 3), strictly capped at 54 (~5400 RPM) for both fans.
    /// Max Fan (0x27) / 100% opcode is NEVER implemented anywhere in V-Helper.
    /// </summary>
    public const int MaxSafeManualLevel = 54; // ~5400 RPM max for both CPU and GPU

    private static readonly object WmiLock = new();
    private ManagementScope? _cachedScope;
    private ManagementObject? _cachedInstance;
    private ManagementClass? _cachedDataInClass;

    public static int ClampSafeLevel(int level) =>
        Math.Clamp(level, MinSafeManualLevel, MaxSafeManualLevel);

    /// <summary>
    /// Computes paired GPU fan level matching the 8BD4 0x2F BIOS factory table (CPU + 300 RPM),
    /// strictly bounded to [18..54] (1800..5400 RPM) for both fans.
    /// </summary>
    public static int ComputeGpuLevel(int cpuLevel)
    {
        int clampedCpu = ClampSafeLevel(cpuLevel);
        return Math.Clamp(clampedCpu + 3, MinSafeManualLevel, MaxSafeManualLevel);
    }

    public void Dispose()
    {
        lock (WmiLock)
        {
            ResetWmiCache();
        }
    }

    private void ResetWmiCache()
    {
        try { _cachedDataInClass?.Dispose(); } catch { }
        try { _cachedInstance?.Dispose(); } catch { }
        _cachedDataInClass = null;
        _cachedInstance = null;
        _cachedScope = null;
    }

    private bool EnsureWmiConnected()
    {
        if (_cachedInstance != null && _cachedDataInClass != null && _cachedScope != null)
            return true;

        ResetWmiCache();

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
            return false;

        _cachedScope = scope;
        _cachedInstance = instance;
        _cachedDataInClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null);
        return true;
    }

    public (bool Success, uint ReturnCode, byte[] Data, string? Error) InvokeBios(
        uint command,
        uint commandType,
        string methodName,
        byte[]? payload = null)
    {
        lock (WmiLock)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (!EnsureWmiConnected())
                        return (false, uint.MaxValue, [], "hpqBIntM WMI instance not found");

                    byte[] inputBytes = payload ?? [0, 0, 0, 0];

                    using var dataIn = _cachedDataInClass!.CreateInstance();
                    dataIn["Sign"] = Encoding.ASCII.GetBytes("SECU");
                    dataIn["Command"] = command;
                    dataIn["CommandType"] = commandType;
                    dataIn["Size"] = (uint)inputBytes.Length;
                    dataIn["hpqBData"] = inputBytes;

                    using var inParams = _cachedInstance!.GetMethodParameters(methodName);
                    inParams["InData"] = dataIn;

                    using var outParams = _cachedInstance.InvokeMethod(methodName, inParams, null);
                    var outData = (ManagementBaseObject)outParams["OutData"];

                    uint rc = Convert.ToUInt32(outData["rwReturnCode"]);
                    byte[] data = string.Equals(methodName, "hpqBIOSInt0", StringComparison.OrdinalIgnoreCase)
                        ? []
                        : (outData["Data"] as byte[] ?? []);
                    return (rc == 0, rc, data, null);
                }
                catch (Exception ex)
                {
                    ResetWmiCache();
                    if (attempt == 1)
                        return (false, uint.MaxValue, [], ex.Message);
                }
            }

            return (false, uint.MaxValue, [], "WMI call failed");
        }
    }

    public FanLevels GetFanLevels()
    {
        var (ok, rc, data, _) = InvokeBios(CmdGameMode, OpGetFanLevel, "hpqBIOSInt128", [0, 0, 0, 0]);
        if (!ok || data.Length < 2)
            return new FanLevels(0, 0, false, rc);

        return new FanLevels(data[0], data[1], true, rc);
    }

    public FanTableResult GetFullFanTable()
    {
        var (ok, rc, data, _) = InvokeBios(CmdGameMode, OpGetFanTable, "hpqBIOSInt128", [0, 0, 0, 0]);
        var entries = new List<FanTableEntry>();

        if (!ok || data.Length < 8)
            return new FanTableResult(false, rc, 0, 0, entries, data);

        byte h0 = data[0];
        byte h1 = data[1];

        // Parse 3-byte entries (cpu_rpm/100, gpu_rpm/100, noise_db) starting after header/initial pad.
        // On 8BD4 BIOS F.31, offset 2..4 is [00 00 0F] (0 RPM), and non-zero 3-byte triplets start at offset 5 ([12 15 19] = 1800/2100 RPM up to [3A 3D 34] = 5800/6100 RPM).
        int idx = 0;
        for (int offset = 5; offset + 2 < data.Length; offset += 3)
        {
            byte cpu = data[offset];
            byte gpu = data[offset + 1];
            byte db = data[offset + 2];

            if (cpu == 0 && gpu == 0 && db == 0)
                break;

            entries.Add(new FanTableEntry(idx++, cpu * 100, gpu * 100, db));
        }

        return new FanTableResult(true, rc, h0, h1, entries, data);
    }

    /// <summary>
    /// Sets HP Victus thermal profile (Quiet=0x50, Balanced=0x30, Performance=0x31).
    /// biosAutoFan=true hands fan curve back to BIOS (safe default).
    /// </summary>
    public (bool Success, uint ReturnCode, string? Error) SetThermalProfile(ThermalProfile profile, bool biosAutoFan)
    {
        byte byBios = biosAutoFan ? (byte)0x01 : (byte)0x00;
        byte[] payload = [0xFF, (byte)profile, byBios, 0x00];
        var (ok, rc, _, err) = InvokeBios(CmdGameMode, OpSetThermalPolicy, "hpqBIOSInt4", payload);
        return (ok, rc, err);
    }

    /// <summary>
    /// Reads current HP GPU power settings via 0x20008 / 0x21: {cTGP, PPAB, dState, peakTemp}.
    /// </summary>
    public (bool Success, uint ReturnCode, byte[] Data) GetGpuPower()
    {
        var (ok, rc, data, _) = InvokeBios(CmdGameMode, OpGetGpuPower, "hpqBIOSInt4", [0, 0, 0, 0]);
        return (ok, rc, data);
    }

    /// <summary>
    /// Sets HP GPU power settings via 0x20008 / 0x22 matching OMEN Gaming Hub profiles:
    /// Quiet={0,0,1,75}, Balanced={0,1,1,87}, Performance={1,1,1,87}.
    /// </summary>
    public (bool Success, uint ReturnCode) SetGpuPowerForProfile(ThermalProfile profile)
    {
        byte[] payload = profile switch
        {
            ThermalProfile.Quiet => [0x00, 0x00, 0x01, 75],
            ThermalProfile.Performance => [0x01, 0x01, 0x01, 87],
            _ => [0x00, 0x01, 0x01, 87]
        };

        var (ok, rc, _, _) = InvokeBios(CmdGameMode, OpSetGpuPower, "hpqBIOSInt0", payload);
        if (!ok)
            (ok, rc, _, _) = InvokeBios(CmdGameMode, OpSetGpuPower, "hpqBIOSInt4", payload);
        return (ok, rc);
    }

    /// <summary>
    /// Sets HP BIOS Concurrent TDP limit via 0x20008 / 0x29: {0xFF, 0xFF, 0xFF, watts}.
    /// Matches OMEN Gaming Hub SetConcurrentTdp (8BD4 default 0x1E = 30W in Balanced, 25W Quiet, 45W Performance).
    /// Zero WinRing0 / zero kernel drivers.
    /// </summary>
    public (bool Success, uint ReturnCode, byte AppliedWatts) SetConcurrentTdp(int watts)
    {
        byte safeWatts = ClampConcurrentTdp(watts);
        byte[] payload = [0xFF, 0xFF, 0xFF, safeWatts];

        var (ok, rc, _, _) = InvokeBios(CmdGameMode, OpSetPowerLimits, "hpqBIOSInt0", payload);
        if (!ok)
            (ok, rc, _, _) = InvokeBios(CmdGameMode, OpSetPowerLimits, "hpqBIOSInt4", payload);
        return (ok, rc, safeWatts);
    }

    /// <summary>
    /// Applies both HP WMI Concurrent TDP (25W Quiet / 30W Balanced / 45W Performance) and GPU cTGP/Dynamic Boost.
    /// </summary>
    public void ApplyProfilePowerBudget(ThermalProfile profile)
    {
        SetConcurrentTdp(GetTargetTdpForProfile(profile));
        SetGpuPowerForProfile(profile);
    }

    /// <summary>
    /// Sets manual fan level in RPM/100 units strictly clamped to [18..54] (1800..5400 RPM).
    /// When equalCpuGpu=true (unified custom curve), sends identical [level, level] to both CPU &amp; GPU fans.
    /// Otherwise uses 8BD4 0x2F BIOS factory pairing (GPU = CPU + 300 RPM, capped at 5400).
    /// NEVER sends Max Fan (0x27) or 100%.
    /// </summary>
    public (bool Success, uint ReturnCode, int AppliedLevel, string? Error) SetSafeManualFanLevel(
        int requestedLevel,
        ThermalProfile activeProfile,
        bool equalCpuGpu = false)
    {
        int safeLevel = ClampSafeLevel(requestedLevel);

        // Ensure thermal policy allows manual override (byBios = 0)
        SetThermalProfile(activeProfile, biosAutoFan: false);

        // Refresh fan count state (required by some Victus BIOS revisions before 0x2E)
        InvokeBios(CmdGameMode, OpFanCount, "hpqBIOSInt4", [0, 0, 0, 0]);

        byte cpuLvl = (byte)safeLevel;
        byte gpuLvl = equalCpuGpu ? cpuLvl : (byte)ComputeGpuLevel(safeLevel);
        byte[] payload = [cpuLvl, gpuLvl];

        var (ok, rc, _, err) = InvokeBios(CmdGameMode, OpSetFanLevel, "hpqBIOSInt0", payload);
        if (!ok)
        {
            (ok, rc, _, err) = InvokeBios(CmdGameMode, OpSetFanLevel, "hpqBIOSInt4", payload);
        }

        return (ok, rc, safeLevel, err);
    }

    /// <summary>
    /// Requests 0 RPM (fans off) exclusively for Quiet mode below 50°C under FanFailsafeGuard + Watchdog supervision.
    /// Uses 8BD4 0x2F table entry 0 ([0x00, 0x00]). Manual slider still enforces strict [18..54] bounds.
    /// </summary>
    public bool SetQuietZeroRpm()
    {
        SetThermalProfile(ThermalProfile.Quiet, biosAutoFan: false);
        InvokeBios(CmdGameMode, OpFanCount, "hpqBIOSInt4", [0, 0, 0, 0]);

        byte[] payload = [0x00, 0x00];
        var (ok, _, _, _) = InvokeBios(CmdGameMode, OpSetFanLevel, "hpqBIOSInt0", payload);
        if (!ok)
        {
            (ok, _, _, _) = InvokeBios(CmdGameMode, OpSetFanLevel, "hpqBIOSInt4", payload);
        }
        return ok;
    }

    /// <summary>
    /// Safely restores BIOS automatic fan control. Safe to call repeatedly from failsafe or watchdog.
    /// </summary>
    public bool RestoreAutoFans(ThermalProfile activeProfile)
    {
        // 1. Clear manual fan target [0, 0]
        var r1 = InvokeBios(CmdGameMode, OpSetFanLevel, "hpqBIOSInt4", [0x00, 0x00]);
        // 2. Re-assert thermal profile with byBios = 1 (BIOS auto curve)
        var r2 = SetThermalProfile(activeProfile, biosAutoFan: true);
        // 3. Refresh fan state
        InvokeBios(CmdGameMode, OpFanCount, "hpqBIOSInt4", [0, 0, 0, 0]);

        return r1.Success || r2.Success;
    }

    /// <summary>
    /// Reads hardware MUX GPU mode via HP WMI (tries legacy 0x00001/0x52 first, then 0x20008/0x52).
    /// Returns Supported=false if firmware does not expose MUX via WMI.
    /// </summary>
    public GpuModeResult GetGpuMode()
    {
        foreach (uint cmd in new[] { CmdRead, CmdGameMode })
        {
            var (ok, rc, data, _) = InvokeBios(cmd, OpGpuMode, "hpqBIOSInt4", [0, 0, 0, 0]);
            if (ok && data.Length >= 1 && data[0] <= 2)
            {
                return new GpuModeResult(true, (GpuSwitchMode)data[0], rc, cmd);
            }
        }

        return new GpuModeResult(false, GpuSwitchMode.Unknown, 4, 0);
    }

    /// <summary>
    /// Sets hardware MUX GPU mode (Hybrid=0x00, Discrete=0x01).
    /// ReturnCode 0 or 6 means accepted (typically requires Windows restart to apply).
    /// </summary>
    public (bool Success, bool RebootRequired, uint ReturnCode, string? Error) SetGpuMode(GpuSwitchMode mode)
    {
        if (mode != GpuSwitchMode.Hybrid && mode != GpuSwitchMode.Discrete)
            return (false, false, uint.MaxValue, "Invalid GPU mode");

        byte[] payload = [(byte)mode, 0x00, 0x00, 0x00];
        var (ok, rc, _, err) = InvokeBios(CmdWrite, OpGpuMode, "hpqBIOSInt4", payload);

        // HP BIOS often returns RC=6 ("pending reboot") when MUX switch is accepted
        bool accepted = ok || rc == 6;
        return (accepted, accepted, rc, accepted ? null : (err ?? $"WMI RC={rc}"));
    }

    /// <summary>
    /// Controlled dual-fan calibration &amp; write verification test:
    /// 1) Reads full 128-byte BIOS 0x2F fan table
    /// 2) Reads baseline Auto 0x2D fan speeds
    /// 3) Writes safe moderate pair [25, 28] (CPU ~2500 / GPU ~2800 RPM)
    /// 4) Polls 0x2D 5 times over 10 seconds (2s, 4s, 6s, 8s, 10s) and requires BOTH CPU (&gt;=2200) AND GPU (&gt;=2200) to respond!
    /// 5) Restores Auto mode and verifies recovery over 6 seconds (3s, 6s).
    /// Manual fan mode MUST stay locked if GPU fan does not respond.
    /// </summary>
    public async Task<(string ReportText, string SavedPath, bool BothFansVerified, bool AutoRecovered)> RunSafeCalibrationTestAsync(
        ThermalProfile activeProfile,
        Action<string>? onProgress = null)
    {
        const int testCpuLevel = 25; // Safe moderate speed (~2500 RPM CPU / ~2800 RPM GPU)
        int testGpuLevel = ComputeGpuLevel(testCpuLevel);

        var sb = new StringBuilder();
        sb.AppendLine("=== V-Helper Dual-Fan Calibration & Write Verification Test ===");
        sb.AppendLine($"Timestamp : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Profile   : {activeProfile} (0x{(byte)activeProfile:X2})");
        sb.AppendLine($"TestTarget: CPU={testCpuLevel} (~{testCpuLevel * 100} RPM), GPU={testGpuLevel} (~{testGpuLevel * 100} RPM) | Bounds: [{MinSafeManualLevel}..{MaxSafeManualLevel}]");
        sb.AppendLine();

        // 1. Full 128-byte fan table dump
        onProgress?.Invoke("1/5: BIOS 0x2F fan tablosu okunuyor...");
        var table = GetFullFanTable();
        sb.AppendLine($"[Step 1] Full 0x2F Fan Table: Success={table.Success}, RC={table.ReturnCode}, Length={table.RawBytes.Length}");
        if (table.Entries.Count > 0)
        {
            var minE = table.Entries.First();
            var maxE = table.Entries.Last();
            sb.AppendLine($"         Parsed {table.Entries.Count} steps: Min=({minE.CpuRpmApprox}/{minE.GpuRpmApprox} RPM, {minE.NoiseDb}dB) -> Max=({maxE.CpuRpmApprox}/{maxE.GpuRpmApprox} RPM, {maxE.NoiseDb}dB)");
        }
        sb.AppendLine();

        // 2. Baseline Auto read
        onProgress?.Invoke("2/5: Mevcut Otomatik fan hızı (0x2D) okunuyor...");
        var before = GetFanLevels();
        sb.AppendLine($"[Step 2] Baseline Auto 0x2D: Success={before.Success}, CPU={before.CpuLevel} (~{before.CpuRpmApprox} RPM), GPU={before.GpuLevel} (~{before.GpuRpmApprox} RPM)");

        bool cpuResponded = false;
        bool gpuResponded = false;
        bool bothFansVerified = false;
        bool autoOk = false;

        try
        {
            // 3. Write safe pair [25, 28]
            onProgress?.Invoke($"3/5: Güvenli test çifti yazılıyor (CPU {testCpuLevel * 100} / GPU {testGpuLevel * 100} RPM)...");
            var writeRes = SetSafeManualFanLevel(testCpuLevel, activeProfile);
            sb.AppendLine($"[Step 3] Write 0x2E [{testCpuLevel}, {testGpuLevel}]: Success={writeRes.Success}, RC={writeRes.ReturnCode}, Err={writeRes.Error ?? "none"}");

            // 4. Multi-sample polling over 10 seconds (2s, 4s, 6s, 8s, 10s) to allow GPU fan spin-up from 0 RPM
            int maxCpuSeen = 0;
            int maxGpuSeen = 0;
            sb.AppendLine("[Step 4] Multi-sample 0x2D polling (10 seconds):");
            for (int sec = 2; sec <= 10; sec += 2)
            {
                onProgress?.Invoke($"4/5: CPU & GPU fan tepkisi ölçülüyor ({sec}/10 sn)...");
                await Task.Delay(2000);
                var sample = GetFanLevels();
                if (sample.Success)
                {
                    maxCpuSeen = Math.Max(maxCpuSeen, sample.CpuLevel);
                    maxGpuSeen = Math.Max(maxGpuSeen, sample.GpuLevel);
                }
                sb.AppendLine($"         t={sec,2}s: Success={sample.Success}, CPU={sample.CpuLevel} (~{sample.CpuRpmApprox} RPM), GPU={sample.GpuLevel} (~{sample.GpuRpmApprox} RPM)");
            }

            cpuResponded = writeRes.Success && maxCpuSeen >= 22;
            gpuResponded = writeRes.Success && maxGpuSeen >= 22;
            bothFansVerified = cpuResponded && gpuResponded;

            sb.AppendLine($"         -> CPU Fan Check (>=2200 RPM): {(cpuResponded ? "PASS" : "FAIL")} (Peak={maxCpuSeen * 100} RPM)");
            sb.AppendLine($"         -> GPU Fan Check (>=2200 RPM): {(gpuResponded ? "PASS" : "FAIL")} (Peak={maxGpuSeen * 100} RPM)");
            sb.AppendLine($"         -> Dual-Fan Verdict: {(bothFansVerified ? "VERIFIED (Manual Mode Unlocked)" : "FAILED (Manual Mode stays LOCKED — GPU or CPU did not respond)")}");
        }
        finally
        {
            // 5. ALWAYS restore Auto even if anything throws, verify at 3s and 6s
            onProgress?.Invoke("5/5: Otomatik (BIOS) moda geri dönülüyor ve doğrulanıyor (6 sn)...");
            autoOk = RestoreAutoFans(activeProfile);
            sb.AppendLine($"[Step 5] Restore Auto CallOk={autoOk}:");
            for (int sec = 3; sec <= 6; sec += 3)
            {
                await Task.Delay(3000);
                var after = GetFanLevels();
                sb.AppendLine($"         t=+{sec}s: CPU={after.CpuLevel} (~{after.CpuRpmApprox} RPM), GPU={after.GpuLevel} (~{after.GpuRpmApprox} RPM)");
            }
        }

        string report = sb.ToString();
        string savedPath = SaveCalibrationReport(report);
        return (report, savedPath, bothFansVerified, autoOk);
    }

    private static string SaveCalibrationReport(string reportText)
    {
        string appDataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "V-Helper",
            "fan_calibration_report.txt");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(appDataPath)!);
            File.WriteAllText(appDataPath, reportText, Encoding.UTF8);
        }
        catch { }

        try
        {
            string localPath = Path.Combine(AppContext.BaseDirectory, "fan_calibration_report.txt");
            File.WriteAllText(localPath, reportText, Encoding.UTF8);

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 4 && dir?.Parent != null; i++)
            {
                dir = dir.Parent;
                if (File.Exists(Path.Combine(dir.FullName, "VHelper.csproj")))
                {
                    string projReport = Path.Combine(dir.FullName, "fan_calibration_report.txt");
                    File.WriteAllText(projReport, reportText, Encoding.UTF8);
                    return projReport;
                }
            }

            return localPath;
        }
        catch
        {
            return appDataPath;
        }
    }
}
