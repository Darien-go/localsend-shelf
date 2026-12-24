using System.Globalization;

namespace LocalSendShelf.Core.Localization;

public static class UiStrings
{
    public const string Auto = "auto";
    public const string ZhCn = "zh-CN";
    public const string EnUs = "en-US";

    private static volatile string _configuredLanguage = Auto;

    public static event Action? LanguageChanged;

    public static string ConfiguredLanguage => _configuredLanguage;

    public static bool IsEnglish => ResolveIsEnglish(_configuredLanguage, CultureInfo.CurrentUICulture);

    public static string EffectiveLanguage => IsEnglish ? EnUs : ZhCn;

    public static string NormalizeLanguageSetting(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Auto;

        string trimmed = value.Trim();
        if (trimmed.Equals(EnUs, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("en", StringComparison.OrdinalIgnoreCase))
            return EnUs;

        if (trimmed.Equals(ZhCn, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("zh", StringComparison.OrdinalIgnoreCase))
            return ZhCn;

        return Auto;
    }

    public static void SetLanguage(string? setting)
    {
        string normalized = NormalizeLanguageSetting(setting);
        if (string.Equals(_configuredLanguage, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        _configuredLanguage = normalized;
        LanguageChanged?.Invoke();
    }

    public static bool ResolveIsEnglish(string? configuredLanguage, CultureInfo uiCulture)
    {
        string normalized = NormalizeLanguageSetting(configuredLanguage);
        if (normalized.Equals(EnUs, StringComparison.OrdinalIgnoreCase))
            return true;
        if (normalized.Equals(ZhCn, StringComparison.OrdinalIgnoreCase))
            return false;

        return !uiCulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
    }

    public static string T(string zh, string en) => IsEnglish ? en : zh;
}
