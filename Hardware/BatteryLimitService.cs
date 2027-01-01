namespace VHelper.Hardware;

public enum BatteryChargeState
{
    Unknown,
    NormalCharging,
    InhibitedAtLimit,
    AlertFallbackOnly
}

/// <summary>
/// Controls HP Victus hardware battery charge limit via root\wmi:hpqBIntM (Command 1=GBCC read / 2=SBCC write, CommandType 0x2B).
/// Uses hpqBIOSInt0 for SBCC writes (matching kralonur/hp-charge-limit-rs &amp; Linux hp-wmi) and verifies via GBCC readback.
/// Modes (little-endian uint32): Auto=0x0000, Inhibit(SBIS)=0x0500, Hold(SBTC)=0x0300.
/// </summary>
public sealed class BatteryLimitService
{
    private const uint CmdRead = 0x00001;
    private const uint CmdWrite = 0x00002;
    private const uint OpBatteryChargeControl = 0x2B;
    private const uint RcInvalidParameters = 5;

    private readonly HpWmiClient _wmi;
    private bool _enabled;
    private int _limitPercent = 80;
    private bool _hardwareWriteSupported = true;
    private bool _alertAlreadyShownForCycle;
    private byte? _lastReportedGbccByte;

    public BatteryChargeState CurrentState { get; private set; } = BatteryChargeState.NormalCharging;
    public bool HardwareWriteSupported => _hardwareWriteSupported;
    public bool IsEnabled => _enabled;
    public byte? LastReportedGbccByte => _lastReportedGbccByte;

    public event EventHandler<string>? BatteryNotification;

    public BatteryLimitService(HpWmiClient wmi)
    {
        _wmi = wmi;
    }

    public (bool Success, uint ReturnCode, byte ModeByte, string ModeName) ReadHardwareState()
    {
        var (ok, rc, data, _) = _wmi.InvokeBios(CmdRead, OpBatteryChargeControl, "hpqBIOSInt4", [0, 0, 0, 0]);
        if (!ok && rc == RcInvalidParameters)
        {
            (ok, rc, data, _) = _wmi.InvokeBios(CmdRead, OpBatteryChargeControl, "hpqBIOSInt4", []);
        }

        if (!ok || data.Length == 0)
            return (false, rc, 0xFF, "unreadable");

        byte b = data[0];
        _lastReportedGbccByte = b;
        return (true, rc, b, DescribeGbcc(b));
    }

    public static string DescribeGbcc(byte code) => code switch
    {
        0 => "Auto",
        1 => "Charging",
        2 => "Discharging",
        3 => "Hold (SBTC)",
        4 => "Inhibit (SBIS)",
        5 => "Inhibit Variant",
        6 => "Inhibit Armed",
        0xFF => "No Battery",
        _ => $"0x{code:X2}"
    };

    public static bool IsInhibitOrHoldByte(byte code) => code is 3 or 4 or 5 or 6;

    public void Configure(bool enabled, int limitPercent = 80)
    {
        _enabled = enabled;
        _limitPercent = Math.Clamp(limitPercent, 60, 95);
        _hardwareWriteSupported = true; // Re-enable probe on fresh toggle
        _alertAlreadyShownForCycle = false;

        if (!enabled)
        {
            // Always restore normal charging (Auto = 0x0000) when user disables the limit
            TrySetHardwareMode(0x0000);
            CurrentState = BatteryChargeState.NormalCharging;
        }
    }

    /// <summary>
    /// Evaluates current battery percentage &amp; AC state with hysteresis (pause >= limit, resume <= limit - 5).
    /// Also verifies EC GBCC readback so sleep/wake resets are automatically re-applied.
    /// </summary>
    public void Evaluate(int? batteryPercent, bool isPluggedIn)
    {
        if (!_enabled || !batteryPercent.HasValue)
            return;

        int pct = batteryPercent.Value;

        if (!isPluggedIn)
        {
            _alertAlreadyShownForCycle = false;
            if (CurrentState == BatteryChargeState.InhibitedAtLimit)
            {
                TrySetHardwareMode(0x0000);
                CurrentState = BatteryChargeState.NormalCharging;
            }
            return;
        }

        // Plugged in and at or above limit -> pause charging via SBCC (hpqBIOSInt0)
        if (pct >= _limitPercent)
        {
            bool needsWrite = CurrentState != BatteryChargeState.InhibitedAtLimit;

            // If we think we're inhibited, verify EC hasn't reset back to Auto/Charging (e.g. after sleep)
            if (!needsWrite && _hardwareWriteSupported)
            {
                var read = ReadHardwareState();
                if (read.Success && !IsInhibitOrHoldByte(read.ModeByte))
                    needsWrite = true;
            }

            if (needsWrite)
            {
                if (_hardwareWriteSupported && TryInhibitCharging())
                {
                    CurrentState = BatteryChargeState.InhibitedAtLimit;
                    if (!_alertAlreadyShownForCycle)
                    {
                        _alertAlreadyShownForCycle = true;
                        BatteryNotification?.Invoke(this, "Battery_OsdPaused");
                    }
                }
                else
                {
                    _hardwareWriteSupported = false;
                    CurrentState = BatteryChargeState.AlertFallbackOnly;
                    if (!_alertAlreadyShownForCycle)
                    {
                        _alertAlreadyShownForCycle = true;
                        BatteryNotification?.Invoke(this, "Battery_OsdAlert80");
                    }
                }
            }
        }
        // Hysteresis resume threshold (e.g. <= 75% for 80% cap)
        else if (pct <= _limitPercent - 5)
        {
            _alertAlreadyShownForCycle = false;
            if (CurrentState == BatteryChargeState.InhibitedAtLimit)
            {
                TrySetHardwareMode(0x0000);
                CurrentState = BatteryChargeState.NormalCharging;
            }
        }
    }

    private bool TryInhibitCharging()
    {
        // Primary: SBIS Inhibit (0x0500) -> stops charging cleanly, white LED
        if (TrySetHardwareMode(0x0500))
        {
            var verify = ReadHardwareState();
            if (!verify.Success || IsInhibitOrHoldByte(verify.ModeByte))
                return true;
        }

        // Secondary fallback: SBTC Hold (0x0300)
        if (TrySetHardwareMode(0x0300))
        {
            var verify = ReadHardwareState();
            if (!verify.Success || IsInhibitOrHoldByte(verify.ModeByte))
                return true;
        }

        return false;
    }

    private bool TrySetHardwareMode(uint modeDword)
    {
        // Exact SBCC little-endian 4-byte payload via hpqBIOSInt0 (NO_REPLY), matching hp-charge-limit-rs
        byte[] payload = BitConverter.GetBytes(modeDword);
        var (ok, _, _, _) = _wmi.InvokeBios(CmdWrite, OpBatteryChargeControl, "hpqBIOSInt0", payload);
        if (!ok)
        {
            // Fallback to hpqBIOSInt4 on firmware variants that expect a 4-byte reply
            (ok, _, _, _) = _wmi.InvokeBios(CmdWrite, OpBatteryChargeControl, "hpqBIOSInt4", payload);
        }
        return ok;
    }
}
