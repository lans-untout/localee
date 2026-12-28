using System;
using System.Linq;
using System.Windows;

namespace Localee.App.Services;

public static class ThemeAndLocaleManager
{
    public static void ApplyTheme(string themeName)
    {
        var app = System.Windows.Application.Current;
        if (app is null)
        {
            return;
        }

        var normalized = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase) ? "LightTheme" : "DarkTheme";
        var uri = new Uri($"Resources/Themes/{normalized}.xaml", UriKind.Relative);
        ReplaceDictionary(app.Resources, "/Themes/", uri);
    }

    public static void ApplyLanguage(string language)
    {
        var app = System.Windows.Application.Current;
        if (app is null)
        {
            return;
        }

        var lang = string.Equals(language, "fr", StringComparison.OrdinalIgnoreCase) ? "fr" : "en";
        var uri = new Uri($"Resources/Strings/Strings.{lang}.xaml", UriKind.Relative);
        ReplaceDictionary(app.Resources, "/Strings/", uri);
    }

    private static void ReplaceDictionary(ResourceDictionary root, string marker, Uri newUri)
    {
        var existing = root.MergedDictionaries
            .FirstOrDefault(d => d.Source is not null && d.Source.OriginalString.Contains(marker, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            root.MergedDictionaries.Remove(existing);
        }

        root.MergedDictionaries.Add(new ResourceDictionary { Source = newUri });
    }
}
