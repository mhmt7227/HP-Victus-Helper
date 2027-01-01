using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VHelper.UI;

/// <summary>
/// G-Helper style bottom-center On-Screen Display (OSD) toast.
/// Click-through, non-activating, and hidden from Alt+Tab so it never disturbs games.
/// </summary>
public partial class OsdWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    private readonly DispatcherTimer _hideTimer;

    public OsdWindow()
    {
        InitializeComponent();

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Hide();
        };

        SourceInitialized += (_, _) => ApplyClickThroughStyle();
    }

    private void ApplyClickThroughStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
    }

    public void ShowMessage(string title, string? subtitle = null, string iconGlyph = "V")
    {
        _hideTimer.Stop();

        TxtIcon.Text = iconGlyph;
        TxtTitle.Text = title;

        if (string.IsNullOrWhiteSpace(subtitle))
        {
            TxtSubtitle.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtSubtitle.Text = subtitle;
            TxtSubtitle.Visibility = Visibility.Visible;
        }

        Show();
        UpdateLayout();
        PositionBottomCenter();

        _hideTimer.Start();
    }

    private void PositionBottomCenter()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - ActualWidth) / 2.0;
        Top = workArea.Bottom - ActualHeight - 42;
    }
}
