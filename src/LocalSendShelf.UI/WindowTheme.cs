using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Localization;

namespace LocalSendShelf.UI;

internal static class WindowTheme
{
    private const int WmSettingChange = 0x001A;
    private const int WmThemeChanged = 0x031A;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwcpRound = 2;
    private const int DwmsbtNone = 1;

    // COLORREF format: 0x00BBGGRR
    internal const uint DefaultBorderColorRef = 0x00403A36;  // #363A40 subtle 1px border
    internal const uint DefaultCaptionColorRef = 0x00241D1A; // #1A1D24 matches Canvas

    internal const string ZhFontFamilyName = "Microsoft YaHei UI, Segoe UI";
    internal const string EnFontFamilyName = "Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI";

    internal static string ResolveUiFontFamilyName(bool isEnglish) =>
        isEnglish ? EnFontFamilyName : ZhFontFamilyName;

    internal static bool ShouldRefreshForWindowMessage(int msg, nint lParam)
    {
        if (msg == WmThemeChanged)
            return true;
        if (msg != WmSettingChange)
            return false;
        return lParam == 0
            || string.Equals(Marshal.PtrToStringUni(lParam), "ImmersiveColorSet", StringComparison.Ordinal);
    }

    internal static void ApplyResources(ResourceDictionary targetResources)
    {
        void SetBrush(string name, Brush brush)
        {
            brush.Freeze();
            targetResources[name] = brush;
            if (Application.Current is { Resources: var appResources } && !ReferenceEquals(appResources, targetResources))
                appResources[name] = brush;
        }

        void Solid(string name, string hex) =>
            SetBrush(name, new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)));

        // Solid dark slate canvas + surfaces (no ineffective Acrylic translucency)
        Solid("Canvas", "#FF1A1D24");
        Solid("HeaderBg", "#FF1A1D24");
        Solid("FooterBg", "#FF161920");
        Solid("Surface", "#FF252932");
        Solid("SurfaceHover", "#FF2E3440");
        Solid("SurfaceSubtle", "#FF16181E");
        Solid("SurfaceElevated", "#FF20242C");
        Solid("PopoverSurface", "#FF262A33");
        Solid("Hover", "#20FFFFFF");
        Solid("HoverStrong", "#32FFFFFF");
        Solid("Pressed", "#42FFFFFF");
        Solid("Line", "#1EFFFFFF");
        Solid("LineStrong", "#2EFFFFFF");
        Solid("WindowBorder", "#36FFFFFF");

        // Typography hierarchy (Subtle >= 5.0:1 against Canvas)
        Solid("Ink", "#F9FAFB");
        Solid("InkSecondary", "#E5E7EB");
        Solid("Muted", "#9CA3AF");
        Solid("Subtle", "#8B93A1");

        // Teal accent (white on #0F766E = 5.47:1 WCAG AA+)
        Solid("Accent", "#0F766E");
        Solid("AccentHover", "#0D9488");
        Solid("AccentPressed", "#115E59");
        Solid("AccentLight", "#5EEAD4");
        Solid("Tint", "#260F766E");
        Solid("TintHover", "#3D0F766E");
        Solid("TintBorder", "#660F766E");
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
        Solid("WarningTintHover", "#36FBBF24");
        Solid("WarningBorder", "#66FBBF24");

        // Toast, image tags & micro feedback
        Solid("ToastBg", "#F2262A33");
        Solid("ToastInk", "#F9FAFB");
        Solid("TagBg", "#CC12161E");
        Solid("MicroActionBg", "#CC151820");
        Solid("CopiedPillBg", "#F20F766E");
        Solid("PlayOverlayBg", "#99000000");

        // Settings segmented control
        Solid("SegmentTrack", "#FF16181E");
        Solid("SegmentActive", "#FF0F766E");
        Solid("SegmentActiveBorder", "#FF0D9488");

        ApplyLanguageFont(targetResources);
    }

    internal static void ApplyLanguageFont(FrameworkElement element) =>
        ApplyLanguageFont(element.Resources);

    internal static void ApplyLanguageFont(ResourceDictionary targetResources)
    {
        var font = new FontFamily(ResolveUiFontFamilyName(UiStrings.IsEnglish));
        targetResources["UiFont"] = font;
        if (Application.Current is { Resources: var appResources } && !ReferenceEquals(appResources, targetResources))
            appResources["UiFont"] = font;
    }

    public static void Attach(Window window, IWindowIntegrationService integration, bool isMainShelf = false)
    {
        var hwnd = new WindowInteropHelper(window).Handle;

        void Apply()
        {
            ApplyResources(window.Resources);
            integration.ApplyWindowChromePolish(hwnd, isMainShelf, DefaultBorderColorRef, DefaultCaptionColorRef);
            ApplyDwmChrome(hwnd, isMainShelf, DefaultBorderColorRef, DefaultCaptionColorRef);
        }

        void OnLanguageChanged()
        {
            if (window.Dispatcher.CheckAccess())
                ApplyLanguageFont(window.Resources);
            else
                window.Dispatcher.BeginInvoke(() => ApplyLanguageFont(window.Resources));
        }

        Apply();
        UiStrings.LanguageChanged += OnLanguageChanged;
        window.Closed += (_, _) => UiStrings.LanguageChanged -= OnLanguageChanged;

        HwndSource.FromHwnd(hwnd)?.AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
        {
            if (ShouldRefreshForWindowMessage(msg, l)) Apply();
            return 0;
        });
    }

    private static void ApplyDwmChrome(nint hwnd, bool isMainShelf, uint borderColorRef, uint captionColorRef)
    {
        if (hwnd == 0) return;

        int dark = 1;
        int round = DwmwcpRound;
        int noBackdrop = DwmsbtNone;
        uint border = borderColorRef;
        uint caption = captionColorRef;

        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref noBackdrop, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(uint));
        if (!isMainShelf)
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(uint));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref uint value, int size);
}
