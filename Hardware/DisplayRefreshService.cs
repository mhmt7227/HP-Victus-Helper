using System.Runtime.InteropServices;

namespace VHelper.Hardware;

public sealed record DisplayRefreshInfo(int CurrentHz, int MinHz, int MaxHz, int[] SupportedRates);

/// <summary>
/// Controls primary display refresh rate directly via Win32 EnumDisplaySettings / ChangeDisplaySettingsEx.
/// Zero external libraries, zero background overhead, 0 MB extra RAM.
/// </summary>
public sealed class DisplayRefreshService
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int DM_DISPLAYFREQUENCY = 0x00400000;
    private const int CDS_UPDATEREGISTRY = 0x00000001;
    private const int DISP_CHANGE_SUCCESSFUL = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(
        string? lpszDeviceName,
        ref DEVMODE lpDevMode,
        IntPtr hwnd,
        uint dwflags,
        IntPtr lParam);

    public DisplayRefreshInfo GetInfo()
    {
        var current = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref current))
            return new DisplayRefreshInfo(60, 60, 60, [60]);

        int currentHz = (int)current.dmDisplayFrequency;
        var rates = new SortedSet<int>();
        if (currentHz > 0)
            rates.Add(currentHz);

        var mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        int idx = 0;
        while (EnumDisplaySettings(null, idx++, ref mode))
        {
            if (mode.dmPelsWidth == current.dmPelsWidth &&
                mode.dmPelsHeight == current.dmPelsHeight &&
                mode.dmBitsPerPel == current.dmBitsPerPel &&
                mode.dmDisplayFrequency >= 40 &&
                mode.dmDisplayFrequency <= 360)
            {
                rates.Add((int)mode.dmDisplayFrequency);
            }
        }

        int[] arr = rates.Count > 0 ? rates.ToArray() : [currentHz > 0 ? currentHz : 60];
        // Prefer 60 Hz as Eco/Battery low rate whenever supported (avoid dropping to 50 Hz PAL modes)
        int minEcoHz = arr.Contains(60)
            ? 60
            : (arr.FirstOrDefault(r => r >= 60) is int ge60 && ge60 > 0 ? ge60 : arr[0]);

        return new DisplayRefreshInfo(currentHz > 0 ? currentHz : arr[0], minEcoHz, arr[^1], arr);
    }

    public bool SetRefreshRate(int targetHz)
    {
        var current = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref current))
            return false;

        if ((int)current.dmDisplayFrequency == targetHz)
            return true;

        current.dmDisplayFrequency = (uint)targetHz;
        current.dmFields = DM_DISPLAYFREQUENCY;

        int rc = ChangeDisplaySettingsEx(null, ref current, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        return rc == DISP_CHANGE_SUCCESSFUL;
    }
}
