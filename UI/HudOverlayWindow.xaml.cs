using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using VHelper.Hardware;

namespace VHelper.UI;

/// <summary>
/// Live click-through transparent corner overlay HUD (CPU °C | GPU °C | FAN RPM | Mode).
/// Never intercepts mouse clicks or steals window focus.
/// </summary>
public partial class HudOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    private string _corner = "TopRight";

    public HudOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyClickThroughStyle();
    }

    private void ApplyClickThroughStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
    }

    public void SetCorner(string corner)
    {
        _corner = corner;
        if (IsVisible)
        {
            UpdateLayout();
            PositionInCorner();
        }
    }

    public void UpdateValues(LiveTelemetrySnapshot snap, string modeLabel, bool isManualFan)
    {
        TxtHudCpu.Text = snap.CpuTempC.HasValue ? $"{snap.CpuTempC.Value:0}°C" : "--°C";
        TxtHudGpu.Text = snap.GpuTempC.HasValue ? $"{snap.GpuTempC.Value:0}°C" : "--°C";

        if (snap.CpuFanRpm.HasValue)
        {
            int maxRpm = Math.Max(snap.CpuFanRpm.Value, snap.GpuFanRpm ?? 0);
            TxtHudFan.Text = isManualFan ? $"{maxRpm} M" : $"{maxRpm} RPM";
        }
        else
        {
            TxtHudFan.Text = "-- RPM";
        }

        TxtHudMode.Text = modeLabel;

        if (IsVisible)
        {
            UpdateLayout();
            PositionInCorner();
        }
    }

    public void ShowOverlay(string corner)
    {
        _corner = corner;
        Show();
        UpdateLayout();
        PositionInCorner();
    }

    private void PositionInCorner()
    {
        var workArea = SystemParameters.WorkArea;
        const double margin = 12;

        switch (_corner)
        {
            case "TopLeft":
                Left = workArea.Left + margin;
                Top = workArea.Top + margin;
                break;
            case "BottomLeft":
                Left = workArea.Left + margin;
                Top = workArea.Bottom - ActualHeight - margin;
                break;
            case "BottomRight":
                Left = workArea.Right - ActualWidth - margin;
                Top = workArea.Bottom - ActualHeight - margin;
                break;
            default: // TopRight
                Left = workArea.Right - ActualWidth - margin;
                Top = workArea.Top + margin;
                break;
        }
    }
}
