using System.Runtime.InteropServices;
using System.Windows.Interop;
using LocalSendShelf.Core.Abstractions;
using Microsoft.Win32;

namespace LocalSendShelf.System;

public sealed class WindowIntegrationService : IWindowIntegrationService
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x80, WsExNoActivate = 0x08000000, WsExAppWindow = 0x40000;
    private const int WmMouseActivate = 0x0021, MaNoActivate = 3;
    private const int SwHide = 0, SwShowNoActivate = 4;
    private const uint SwpNoSize = 1, SwpNoMove = 2, SwpNoActivate = 0x10, SwpShowWindow = 0x40;
    private static readonly nint HwndTopmost = -1;
    private static readonly HwndSourceHook MouseHook = PreventActivation;

    public void ConfigureShelfWindow(nint hwnd)
    {
        var style = GetWindowLongPtrW(hwnd, GwlExStyle);
        SetWindowLongPtrW(hwnd, GwlExStyle, (style & ~WsExAppWindow) | WsExToolWindow | WsExNoActivate);
        var source = HwndSource.FromHwnd(hwnd);
        source?.RemoveHook(MouseHook);
        source?.AddHook(MouseHook);
    }

    private static nint PreventActivation(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != WmMouseActivate) return 0;
        handled = true;
        return MaNoActivate;
    }

    public void ShowNoActivate(nint hwnd)
    {
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
        ShowWindow(hwnd, SwShowNoActivate);
    }

    public void HideWindow(nint hwnd) => ShowWindow(hwnd, SwHide);

    public void ApplyWin11Backdrop(nint hwnd, bool darkMode)
    {
        const int immersiveDarkMode = 20, cornerPreference = 33, backdropType = 38;
        int dark = darkMode ? 1 : 0, round = 2, transientWindow = 3;
        DwmSetWindowAttribute(hwnd, immersiveDarkMode, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, cornerPreference, ref round, sizeof(int));
        DwmSetWindowAttribute(hwnd, backdropType, ref transientWindow, sizeof(int));
    }

    public bool IsSystemDarkModeEnabled()
    {
        try
        {
            const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            return Registry.GetValue(key, "AppsUseLightTheme", 1) is 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or global::System.Security.SecurityException or global::System.IO.IOException)
        {
            return false;
        }
    }

    public (double Left, double Top) ComputeBottomRightAnchor(
        nint hwnd, double windowWidthDip, double windowHeightDip, double marginDip = 12)
    {
        // (0,0) belongs to the primary display, even when the HWND is on a different monitor.
        const uint monitorDefaultToPrimary = 1, effectiveDpi = 0;
        nint primary = MonitorFromPoint(Point.Empty, monitorDefaultToPrimary);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(primary, ref info))
        {
            var work = global::System.Windows.SystemParameters.WorkArea;
            return (work.Right - windowWidthDip - marginDip, work.Bottom - windowHeightDip - marginDip);
        }

        if (GetDpiForMonitor(primary, effectiveDpi, out uint dpiX, out uint dpiY) != 0 || dpiX == 0 || dpiY == 0)
        {
            var dpi = GetDpiForWindow(hwnd);
            dpiX = dpiY = dpi == 0 ? 96u : dpi;
        }
        return (info.Work.Right * 96d / dpiX - windowWidthDip - marginDip,
                info.Work.Bottom * 96d / dpiY - windowHeightDip - marginDip);
    }

    public bool IsFullscreenAppActive() =>
        SHQueryUserNotificationState(out int state) == 0 && state is 2 or 3 or 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, uint dpiType, out uint dpiX, out uint dpiY);
    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
