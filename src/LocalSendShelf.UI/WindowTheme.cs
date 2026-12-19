using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using LocalSendShelf.Core.Abstractions;

namespace LocalSendShelf.UI;

internal static class WindowTheme
{
    public static void Attach(Window window, IWindowIntegrationService integration)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        void Apply()
        {
            bool dark = integration.IsSystemDarkModeEnabled();
            void SetBrush(string name, Brush brush)
            {
                brush.Freeze();
                window.Resources[name] = brush;
                if (Application.Current is { Resources: var appResources })
                    appResources[name] = brush;
            }

            void Solid(string name, string light, string night) =>
                SetBrush(name, new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light)));

            void Gradient(string name, string lightStart, string lightEnd, string nightStart, string nightEnd, Point start, Point end)
            {
                var c1 = (Color)ColorConverter.ConvertFromString(dark ? nightStart : lightStart);
                var c2 = (Color)ColorConverter.ConvertFromString(dark ? nightEnd : lightEnd);
                SetBrush(name, new LinearGradientBrush(c1, c2, start, end));
            }

            // Core layered surfaces (paired with Win11 DWM Acrylic backdrop)
            Solid("Canvas", "#ECF3F6FB", "#E8161920");
            Solid("HeaderBg", "#CCFFFFFF", "#B81D212A");
            Solid("FooterBg", "#B8EEF2F8", "#C813161C");
            Solid("Surface", "#FAFFFFFF", "#F4222630");
            Solid("SurfaceSubtle", "#F0EFF3F9", "#FF1A1E26");
            Solid("SurfaceElevated", "#FFFFFFFF", "#FF262B37");
            Solid("Hover", "#0F0F172A", "#14FFFFFF");
            Solid("Pressed", "#1A0F172A", "#22FFFFFF");
            Solid("Line", "#140F172A", "#18FFFFFF");
            Solid("LineStrong", "#240F172A", "#29FFFFFF");
            Solid("WindowBorder", "#1F0F172A", "#24FFFFFF");
            Solid("CardHighlight", "#80FFFFFF", "#1CFFFFFF");

            // Typography hierarchy
            Solid("Ink", "#0F172A", "#F3F6FC");
            Solid("InkSecondary", "#334155", "#CBD5E1");
            Solid("Muted", "#64748B", "#94A3B8");
            Solid("Subtle", "#94A3B8", "#64748B");

            // Refined Win11 Cobalt / Indigo accent
            Solid("Accent", "#2563EB", "#3B82F6");
            Solid("AccentText", "#2563EB", "#60A5FA");
            Solid("AccentHover", "#1D4ED8", "#60A5FA");
            Solid("AccentPressed", "#1E40AF", "#2563EB");
            Solid("Tint", "#172563EB", "#263B82F6");
            Solid("TintHover", "#242563EB", "#3B3B82F6");
            Solid("TintBorder", "#362563EB", "#4D60A5FA");
            Solid("OnAccent", "#FFFFFF", "#FFFFFF");

            // Semantic feedback (restrained coral danger, warm amber warning, fresh green status)
            Solid("Danger", "#DC2626", "#F87171");
            Solid("DangerHover", "#B91C1C", "#EF4444");
            Solid("DangerTint", "#16DC2626", "#26F87171");
            Solid("DangerBorder", "#38DC2626", "#48F87171");
            Solid("Warning", "#D97706", "#FBBF24");
            Solid("WarningTint", "#18D97706", "#22FBBF24");
            Solid("WarningBorder", "#3AD97706", "#44FBBF24");
            Solid("Success", "#16A34A", "#4ADE80");

            // Floating Toast pill
            Solid("ToastBg", "#F2171B24", "#F5282E3B");
            Solid("ToastBorder", "#26FFFFFF", "#30FFFFFF");
            Solid("ToastInk", "#F8FAFC", "#F8FAFC");

            // Photo hover frosted-dark capsule (always sleek dark glass over colorful photos)
            Solid("ScrimPillBg", "#DF12161F", "#E612161F");
            Solid("ScrimPillBorder", "#2EFFFFFF", "#33FFFFFF");
            Solid("ScrimHover", "#26FFFFFF", "#2AFFFFFF");
            Solid("ScrimPressed", "#38FFFFFF", "#3BFFFFFF");
            Solid("ScrimSeparator", "#24FFFFFF", "#26FFFFFF");
            Solid("HeicTagBg", "#BA0F141D", "#C40F141D");

            // Subtle brand & focal gradients
            Gradient("BrandGradient", "#3B82F6", "#1D4ED8", "#60A5FA", "#2563EB", new Point(0, 0), new Point(1, 1));
            Gradient("DragPillBg", "#1A2563EB", "#103B82F6", "#2B3B82F6", "#1C60A5FA", new Point(0, 0), new Point(1, 0));
            Gradient("DragPillHoverBg", "#292563EB", "#1D3B82F6", "#403B82F6", "#2E60A5FA", new Point(0, 0), new Point(1, 0));
            Gradient("PhotoScrim", "#000C1018", "#B30C1018", "#000C1018", "#BD0C1018", new Point(0, 0), new Point(0, 1));

            // Segmented control active surface
            Solid("SegmentTrack", "#120F172A", "#FF161920");
            Solid("SegmentActive", "#FFFFFFFF", "#FF2E3443");
            Solid("SegmentActiveBorder", "#1A0F172A", "#26FFFFFF");

            integration.ApplyWin11Backdrop(hwnd, dark);
        }

        Apply();
        HwndSource.FromHwnd(hwnd)?.AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
        {
            const int SettingsChanged = 0x001A, ThemeChanged = 0x031A;
            if (msg is SettingsChanged or ThemeChanged) Apply();
            return 0;
        });
    }
}
