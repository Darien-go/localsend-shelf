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
    private const uint MonitorDefaultToPrimary = 1, MdtEffectiveDpi = 0, DefaultDpi = 96;
    private const uint GaRoot = 2;
    private const int MaxEnumeratedWindowsPerClass = 64;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaSystemBackdropType = 38;
    private const uint DwmwcpRound = 2;
    private static readonly nint HwndTopmost = -1;
    private static readonly HwndSourceHook MouseHook = PreventActivation;
    private static readonly string[] TaskbarAndTrayOverflowClassNames =
    [
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland"
    ];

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
        int dark = darkMode ? 1 : 0, round = (int)DwmwcpRound, transientWindow = 3;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref transientWindow, sizeof(int));
    }

    public void ApplyWindowChromePolish(nint hwnd, bool isMainShelf, uint borderColorRef, uint captionColorRef)
    {
        if (hwnd == 0)
            return;

        foreach (var (attribute, value) in BuildWindowChromePolishAttributes(isMainShelf, borderColorRef, captionColorRef))
        {
            uint nativeValue = value;
            _ = DwmSetWindowAttribute(hwnd, attribute, ref nativeValue, sizeof(uint));
        }
    }

    internal static IReadOnlyList<(int Attribute, uint Value)> BuildWindowChromePolishAttributes(
        bool isMainShelf,
        uint borderColorRef,
        uint captionColorRef)
    {
        var attributes = new List<(int Attribute, uint Value)>(4)
        {
            (DwmwaUseImmersiveDarkMode, 1u),
            (DwmwaWindowCornerPreference, DwmwcpRound)
        };

        if (borderColorRef != 0)
            attributes.Add((DwmwaBorderColor, borderColorRef));

        if (!isMainShelf && captionColorRef != 0)
            attributes.Add((DwmwaCaptionColor, captionColorRef));

        return attributes;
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
        nint targetMonitor = ResolveTrayMonitor();
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(targetMonitor, ref info))
        {
            var work = global::System.Windows.SystemParameters.WorkArea;
            return (work.Right - windowWidthDip - marginDip, work.Bottom - windowHeightDip - marginDip);
        }

        var (dpiX, dpiY) = ResolveMonitorDpi(targetMonitor, hwnd);
        uint windowDpi = ResolveWindowDpi(hwnd);
        return ComputeBottomRightAnchorDip(
            info.Work, dpiX, dpiY, windowDpi, windowWidthDip, windowHeightDip, marginDip);
    }

    public void PositionBottomRightAndShowNoActivate(
        nint hwnd, double windowWidthDip, double windowHeightDip, double marginDip = 12)
    {
        if (hwnd == 0)
            return;

        nint targetMonitor = ResolveTrayMonitor();
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(targetMonitor, ref info))
        {
            ShowNoActivate(hwnd);
            return;
        }

        uint initialWindowDpi = GetDpiForWindow(hwnd);
        var (dpiX, dpiY) = ResolveMonitorDpi(targetMonitor, hwnd);
        var (x, y, widthPx, heightPx) = ComputePhysicalBottomRightRect(
            info.Work, dpiX, dpiY, windowWidthDip, windowHeightDip, marginDip);

        // Pass 1: move onto the target monitor and show without activating.
        // Crossing a DPI boundary may synchronously deliver WM_DPICHANGED.
        SetWindowPos(hwnd, HwndTopmost, x, y, widthPx, heightPx, SwpNoActivate | SwpShowWindow);
        ShowWindow(hwnd, SwShowNoActivate);

        // Pass 2: verify actual bounds and DPI after transition; re-lock if WM_DPICHANGED
        // or initial show shifted/resized the window.
        uint postShowWindowDpi = GetDpiForWindow(hwnd);
        if (postShowWindowDpi != initialWindowDpi && GetMonitorInfoW(targetMonitor, ref info))
        {
            (dpiX, dpiY) = ResolveMonitorDpi(targetMonitor, hwnd);
            (x, y, widthPx, heightPx) = ComputePhysicalBottomRightRect(
                info.Work, dpiX, dpiY, windowWidthDip, windowHeightDip, marginDip);
        }

        if (!GetWindowRect(hwnd, out Rect actual) ||
            actual.Left != x ||
            actual.Top != y ||
            actual.Width != widthPx ||
            actual.Height != heightPx)
        {
            SetWindowPos(hwnd, HwndTopmost, x, y, widthPx, heightPx, SwpNoActivate);
        }
    }

    internal static (int Left, int Top, int Width, int Height) ComputePhysicalBottomRightRect(
        Rect workArea,
        uint targetDpi,
        double windowWidthDip,
        double windowHeightDip,
        double marginDip) =>
        ComputePhysicalBottomRightRect(workArea, targetDpi, targetDpi, windowWidthDip, windowHeightDip, marginDip);

    internal static (int Left, int Top, int Width, int Height) ComputePhysicalBottomRightRect(
        Rect workArea,
        uint targetDpiX,
        uint targetDpiY,
        double windowWidthDip,
        double windowHeightDip,
        double marginDip)
    {
        uint dpiX = targetDpiX > 0 ? targetDpiX : DefaultDpi;
        uint dpiY = targetDpiY > 0 ? targetDpiY : DefaultDpi;

        double safeWidthDip = double.IsFinite(windowWidthDip) && windowWidthDip > 0 ? windowWidthDip : 1;
        double safeHeightDip = double.IsFinite(windowHeightDip) && windowHeightDip > 0 ? windowHeightDip : 1;
        double safeMarginDip = double.IsFinite(marginDip) ? marginDip : 0;

        int widthPx = Math.Max(1, (int)Math.Round(safeWidthDip * dpiX / 96.0));
        int heightPx = Math.Max(1, (int)Math.Round(safeHeightDip * dpiY / 96.0));
        int marginXPx = (int)Math.Round(safeMarginDip * dpiX / 96.0);
        int marginYPx = (int)Math.Round(safeMarginDip * dpiY / 96.0);

        int x = workArea.Right - widthPx - marginXPx;
        int y = workArea.Bottom - heightPx - marginYPx;

        x = Math.Clamp(x, workArea.Left, Math.Max(workArea.Left, workArea.Right - widthPx));
        y = Math.Clamp(y, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - heightPx));

        return (x, y, widthPx, heightPx);
    }

    internal static (double Left, double Top) ComputeBottomRightAnchorDip(
        Rect workArea,
        uint targetDpi,
        uint windowDpi,
        double windowWidthDip,
        double windowHeightDip,
        double marginDip) =>
        ComputeBottomRightAnchorDip(workArea, targetDpi, targetDpi, windowDpi, windowWidthDip, windowHeightDip, marginDip);

    internal static (double Left, double Top) ComputeBottomRightAnchorDip(
        Rect workArea,
        uint targetDpiX,
        uint targetDpiY,
        uint windowDpi,
        double windowWidthDip,
        double windowHeightDip,
        double marginDip)
    {
        uint safeTargetDpiX = targetDpiX > 0 ? targetDpiX : DefaultDpi;
        uint safeTargetDpiY = targetDpiY > 0 ? targetDpiY : DefaultDpi;
        uint safeWindowDpi = windowDpi > 0 ? windowDpi : DefaultDpi;

        double safeWidthDip = double.IsFinite(windowWidthDip) && windowWidthDip > 0 ? windowWidthDip : 1;
        double safeHeightDip = double.IsFinite(windowHeightDip) && windowHeightDip > 0 ? windowHeightDip : 1;
        double safeMarginDip = double.IsFinite(marginDip) ? marginDip : 0;

        double widthPx = safeWidthDip * safeTargetDpiX / 96.0;
        double heightPx = safeHeightDip * safeTargetDpiY / 96.0;
        double marginXPx = safeMarginDip * safeTargetDpiX / 96.0;
        double marginYPx = safeMarginDip * safeTargetDpiY / 96.0;

        double xPx = Math.Clamp(
            workArea.Right - widthPx - marginXPx,
            workArea.Left,
            Math.Max(workArea.Left, workArea.Right - widthPx));
        double yPx = Math.Clamp(
            workArea.Bottom - heightPx - marginYPx,
            workArea.Top,
            Math.Max(workArea.Top, workArea.Bottom - heightPx));

        return (xPx * 96.0 / safeWindowDpi, yPx * 96.0 / safeWindowDpi);
    }

    private static nint ResolveTrayMonitor()
    {
        nint trayHwnd = FindWindowW("Shell_TrayWnd", null);
        if (trayHwnd != 0)
        {
            nint trayMonitor = MonitorFromWindow(trayHwnd, MonitorDefaultToPrimary);
            if (trayMonitor != 0)
                return trayMonitor;
        }

        return MonitorFromPoint(Point.Empty, MonitorDefaultToPrimary);
    }

    private static (uint DpiX, uint DpiY) ResolveMonitorDpi(nint monitor, nint fallbackHwnd)
    {
        if (monitor != 0 &&
            GetDpiForMonitor(monitor, MdtEffectiveDpi, out uint dpiX, out uint dpiY) == 0 &&
            dpiX > 0 && dpiY > 0)
        {
            return (dpiX, dpiY);
        }

        uint fallback = ResolveWindowDpi(fallbackHwnd);
        return (fallback, fallback);
    }

    private static uint ResolveWindowDpi(nint hwnd)
    {
        if (hwnd != 0)
        {
            uint windowDpi = GetDpiForWindow(hwnd);
            if (windowDpi > 0)
                return windowDpi;
        }

        uint systemDpi = GetDpiForSystem();
        return systemDpi > 0 ? systemDpi : DefaultDpi;
    }

    public bool IsFullscreenAppActive() =>
        SHQueryUserNotificationState(out int state) == 0 && state is 2 or 3 or 4;

    public bool IsCursorOverTaskbarOrTrayOverflow()
    {
        if (!GetCursorPos(out var pt))
            return false;

        string? rootClassAtPoint = null;
        nint pointHwnd = WindowFromPoint(pt);
        if (pointHwnd != 0)
        {
            nint rootHwnd = GetAncestor(pointHwnd, GaRoot);
            if (rootHwnd == 0)
                rootHwnd = pointHwnd;

            if (IsWindowVisible(rootHwnd))
                rootClassAtPoint = GetWindowClassName(rootHwnd);
        }

        return IsPointOverTaskbarOrTrayOverflow(
            pt.X,
            pt.Y,
            rootClassAtPoint,
            EnumerateTaskbarAndTrayOverflowWindows());
    }

    internal static bool IsTaskbarOrTrayOverflowClassName(string? className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return false;

        foreach (string known in TaskbarAndTrayOverflowClassNames)
        {
            if (string.Equals(className, known, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    internal static bool ContainsPoint(Rect rect, int x, int y) =>
        x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;

    internal static bool IsPointOverTaskbarOrTrayOverflow(
        int x,
        int y,
        string? rootWindowClassAtPoint,
        IEnumerable<(string? ClassName, bool IsVisible, Rect Bounds)> candidateWindows)
    {
        if (IsTaskbarOrTrayOverflowClassName(rootWindowClassAtPoint))
            return true;

        foreach (var (className, isVisible, bounds) in candidateWindows)
        {
            if (isVisible &&
                IsTaskbarOrTrayOverflowClassName(className) &&
                ContainsPoint(bounds, x, y))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<(string? ClassName, bool IsVisible, Rect Bounds)> EnumerateTaskbarAndTrayOverflowWindows()
    {
        foreach (string className in TaskbarAndTrayOverflowClassNames)
        {
            nint current = 0;
            for (int i = 0; i < MaxEnumeratedWindowsPerClass; i++)
            {
                current = FindWindowExW(0, current, className, null);
                if (current == 0)
                    break;

                if (IsWindowVisible(current) && GetWindowRect(current, out var bounds))
                    yield return (className, true, bounds);
            }
        }
    }

    private static string? GetWindowClassName(nint hwnd)
    {
        if (hwnd == 0)
            return null;

        var buffer = new char[256];
        int length = GetClassNameW(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePoint
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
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
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref uint value, int size);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? className, string? windowName);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hwndParent, nint hwndChildAfter, string? className, string? windowName);
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint WindowFromPoint(NativePoint point);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, [Out] char[] className, int maxCount);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, uint dpiType, out uint dpiX, out uint dpiY);
    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
