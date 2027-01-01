namespace VHelper.Models;

public sealed class AppConfig
{
    public string Language { get; set; } = "tr";
    public bool StartMinimized { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public bool OsdEnabled { get; set; } = true;
    public bool HudOverlayEnabled { get; set; } = false;
    public string HudCorner { get; set; } = "TopRight";
    public int BatteryChargeLimit { get; set; } = 80;
    public bool BatteryLimitEnabled { get; set; } = false;
    public bool DualFanCalibrationVerified { get; set; } = false;
    public bool QuietZeroRpmEnabled { get; set; } = false;
    public bool AutoAcDcEnabled { get; set; } = false;
    public bool TrayTempIconEnabled { get; set; } = true;
    public bool CurveSnapToGrid { get; set; } = true;
    public int[] CustomCurveTemps { get; set; } = [40, 50, 60, 70, 78, 84];
    public int[] CustomCurveLevels { get; set; } = [18, 22, 28, 36, 45, 54];
    public string SelectedProfile { get; set; } = "Balanced";
}
