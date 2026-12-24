using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using LocalSendShelf.Core.Abstractions;

namespace LocalSendShelf.UI;

internal static class WindowTheme
{
    private const int WmSettingChange = 0x001A;
    private const int WmThemeChanged = 0x031A;

    internal static bool ShouldRefreshForWindowMessage(int msg, nint lParam)
    {
        if (msg == WmThemeChanged)
            return true;
        if (msg != WmSettingChange)
            return false;
        return lParam == 0
            || string.Equals(Marshal.PtrToStringUni(lParam), "ImmersiveColorSet", StringComparison.Ordinal);
    }

    public static void Attach(Window window, IWindowIntegrationService integration)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        void Apply()
        {
            void SetBrush(string name, Brush brush)
            {
                brush.Freeze();
                window.Resources[name] = brush;
                if (Application.Current is { Resources: var appResources })
                    appResources[name] = brush;
            }

            void Solid(string name, string hex) =>
                SetBrush(name, new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)));

            // LocalSend signature dark slate + teal (#0D9488) palette (aligned with LocalSend & LocalSendHelper)
            Solid("Canvas", "#F21A1D24");
            Solid("HeaderBg", "#F71A1D24");
            Solid("FooterBg", "#F5161920");
            Solid("Surface", "#FF252932");
            Solid("SurfaceHover", "#FF2E3440");
            Solid("SurfaceSubtle", "#FF16181E");
            Solid("SurfaceElevated", "#FF2B303B");
            Solid("Hover", "#22FFFFFF");
            Solid("HoverStrong", "#36FFFFFF");
            Solid("Pressed", "#44FFFFFF");
            Solid("Line", "#1EFFFFFF");
            Solid("LineStrong", "#2EFFFFFF");
            Solid("WindowBorder", "#36FFFFFF");

            // Typography hierarchy
            Solid("Ink", "#F9FAFB");
            Solid("InkSecondary", "#E5E7EB");
            Solid("Muted", "#9CA3AF");
            Solid("Subtle", "#6B7280");

            // LocalSend signature Teal / Emerald accent
            Solid("Accent", "#0D9488");
            Solid("AccentHover", "#14B8A6");
            Solid("AccentPressed", "#0F766E");
            Solid("AccentLight", "#5EEAD4");
            Solid("Tint", "#260D9488");
            Solid("TintHover", "#3D0D9488");
            Solid("TintBorder", "#660D9488");
            Solid("CardHoverBorder", "#990D9488");
            Solid("OnAccent", "#FFFFFF");

            // Semantic feedback
            Solid("Danger", "#F87171");
            Solid("DangerHover", "#EF4444");
            Solid("DangerBg", "#CCDC2626");
            Solid("DangerTint", "#28EF4444");
            Solid("DangerBorder", "#55F87171");
            Solid("Warning", "#FBBF24");
            Solid("WarningTint", "#22FBBF24");
            Solid("WarningBorder", "#48FBBF24");

            // Toast & image tags
            Solid("ToastBg", "#EB0D9488");
            Solid("ToastInk", "#FFFFFF");
            Solid("TagBg", "#C212161E");
            Solid("MicroActionBg", "#CC151820");
            Solid("MicroActionHover", "#EB0D9488");

            // Settings segmented control
            Solid("SegmentTrack", "#FF16181E");
            Solid("SegmentActive", "#FF0D9488");
            Solid("SegmentActiveBorder", "#FF14B8A6");

            // Always apply Win11 Dark Chrome + Rounded Corners + Acrylic backdrop
            integration.ApplyWin11Backdrop(hwnd, darkMode: true);
        }

        Apply();
        HwndSource.FromHwnd(hwnd)?.AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
        {
            if (ShouldRefreshForWindowMessage(msg, l)) Apply();
            return 0;
        });
    }
}
