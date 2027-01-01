using System.Windows;

namespace VHelper.Services;

public sealed class LocalizationService
{
    private readonly System.Windows.Application _app;
    private ResourceDictionary? _currentLanguageDict;

    public string CurrentLanguage { get; private set; } = "tr";

    public event EventHandler<string>? LanguageChanged;

    public LocalizationService(System.Windows.Application app)
    {
        _app = app;
    }

    public void ApplyLanguage(string langCode)
    {
        var normalized = string.Equals(langCode, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "tr";
        var sourceUri = new Uri($"Localization/Strings.{normalized}.xaml", UriKind.Relative);
        var newDict = new ResourceDictionary { Source = sourceUri };

        var merged = _app.Resources.MergedDictionaries;

        if (_currentLanguageDict != null)
        {
            merged.Remove(_currentLanguageDict);
        }
        else
        {
            // Remove initial startup dictionary if present
            var existing = merged.FirstOrDefault(d =>
                d.Source != null &&
                d.Source.OriginalString.Contains("Localization/Strings.", StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                merged.Remove(existing);
            }
        }

        merged.Add(newDict);
        _currentLanguageDict = newDict;
        CurrentLanguage = normalized;

        LanguageChanged?.Invoke(this, normalized);
    }

    public string GetString(string key, string fallback = "")
    {
        if (_app.Resources.Contains(key) && _app.Resources[key] is string value)
        {
            return value;
        }
        return fallback;
    }
}
