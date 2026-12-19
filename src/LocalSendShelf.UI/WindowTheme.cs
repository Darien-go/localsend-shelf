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
            void Brush(string name, string light, string night)
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
                brush.Freeze();
                window.Resources[name] = brush;
            }

            Brush("Canvas", "#F0F5F8FC", "#F0202328");
            Brush("Surface", "#FCFFFFFF", "#FC2C3036");
            Brush("Hover", "#10002145", "#16FFFFFF");
            Brush("Line", "#18092749", "#20FFFFFF");
            Brush("Ink", "#172332", "#F3F6FA");
            Brush("Muted", "#536478", "#BEC9D5");
            Brush("Accent", "#006E69", "#74E2D3");
            Brush("Tint", "#D5F2EF", "#184744");
            Brush("OnAccent", "#FFFFFF", "#073530");
            Brush("Danger", "#AC2A28", "#FFA49C");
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
