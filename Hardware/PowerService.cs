using System.Runtime.InteropServices;

namespace VHelper.Hardware;

/// <summary>
/// Controls Windows Processor Performance Boost Mode (PERFBOOSTMODE) directly via Win32 powrprof.dll.
/// Works even when PERFBOOSTMODE is hidden from powercfg /q on HP Victus Windows 11 images, with zero subprocesses.
/// </summary>
public sealed class PowerService
{
    private static Guid SubProcessorGuid = new("54533251-82be-4824-96c1-47b60b740d00");
    private static Guid PerfBoostModeGuid = new("be337238-0d82-4146-a960-4f3749d470c7");

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        out uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        uint dcValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static bool TryGetActiveScheme(out Guid scheme)
    {
        scheme = Guid.Empty;
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) != 0 || ptr == IntPtr.Zero)
            return false;

        try
        {
            scheme = Marshal.PtrToStructure<Guid>(ptr);
            return true;
        }
        finally
        {
            LocalFree(ptr);
        }
    }

    public bool? IsCpuBoostEnabled()
    {
        try
        {
            if (!TryGetActiveScheme(out Guid scheme))
                return null;

            uint rc = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessorGuid, ref PerfBoostModeGuid, out uint val);
            return rc == 0 ? val != 0 : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Sets CPU Turbo Boost for both AC and DC on the active Windows power scheme.
    /// enabled=false -> 0 (Disabled, lowers gaming temps by 10-15°C).
    /// enabled=true  -> 2 (Aggressive, full Ryzen boost).
    /// </summary>
    public bool SetCpuBoost(bool enabled)
    {
        try
        {
            if (!TryGetActiveScheme(out Guid scheme))
                return false;

            uint val = enabled ? 2u : 0u;
            uint r1 = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessorGuid, ref PerfBoostModeGuid, val);
            uint r2 = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref SubProcessorGuid, ref PerfBoostModeGuid, val);
            uint r3 = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
            return r1 == 0 && r2 == 0 && r3 == 0;
        }
        catch
        {
            return false;
        }
    }
}
