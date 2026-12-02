using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Packaging;
using System.Windows;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Localization
{
    /// <summary>
    /// Shared WPF ResourceDictionary loader and runtime switcher for UI localization.
    /// </summary>
    public static class UiLocalization
    {
        private const string LanguageMarkerKey = "Loc.LanguageCode";
        private static readonly ConcurrentDictionary<string, ResourceDictionary> Cache =
            new ConcurrentDictionary<string, ResourceDictionary>(StringComparer.OrdinalIgnoreCase);

        public static void ApplyTo(ResourceDictionary targetResources, string? language)
        {
            if (targetResources == null) return;

            string lang = UpdateLanguage.Normalize(language) ?? UpdateLanguage.English;
            ResourceDictionary fresh = LoadDictionary(lang);

            var merged = targetResources.MergedDictionaries;
            for (int i = 0; i < merged.Count; i++)
            {
                if (merged[i].Contains(LanguageMarkerKey))
                {
                    merged[i] = fresh;
                    return;
                }
            }

            merged.Add(fresh);
        }

        public static string Get(string key, string? language = null)
        {
            string lang = UpdateLanguage.Normalize(language) ?? UpdateLanguage.English;

            if (TryLookup(GetCached(lang), key, out string? value) && value != null)
                return value;

            if (!string.Equals(lang, UpdateLanguage.English, StringComparison.OrdinalIgnoreCase) &&
                TryLookup(GetCached(UpdateLanguage.English), key, out string? fallback) &&
                fallback != null)
            {
                return fallback;
            }

            return key;
        }

        public static string Format(string key, string? language, params object[] args)
        {
            string template = Get(key, language);
            try
            {
                return string.Format(CultureInfo.InvariantCulture, template, args);
            }
            catch
            {
                return template;
            }
        }

        private static ResourceDictionary GetCached(string lang)
        {
            return Cache.GetOrAdd(lang, LoadDictionary);
        }

        private static ResourceDictionary LoadDictionary(string lang)
        {
            EnsurePackUriScheme();
            string assemblyName = typeof(UiLocalization).Assembly.GetName().Name ?? "RevitMCP";

            try
            {
                var uri = new Uri(
                    $"pack://application:,,,/{assemblyName};component/Localization/Strings.{lang}.xaml",
                    UriKind.Absolute);
                return new ResourceDictionary { Source = uri };
            }
            catch
            {
                if (!string.Equals(lang, UpdateLanguage.English, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var fallbackUri = new Uri(
                            $"pack://application:,,,/{assemblyName};component/Localization/Strings.{UpdateLanguage.English}.xaml",
                            UriKind.Absolute);
                        return new ResourceDictionary { Source = fallbackUri };
                    }
                    catch
                    {
                        // Return empty dictionary below
                    }
                }
                return new ResourceDictionary();
            }
        }

        private static void EnsurePackUriScheme()
        {
            if (!UriParser.IsKnownScheme(PackUriHelper.UriSchemePack))
            {
                _ = PackUriHelper.UriSchemePack;
            }
        }

        private static bool TryLookup(ResourceDictionary dict, string key, out string? value)
        {
            if (dict.Contains(key) && dict[key] is string str)
            {
                value = str;
                return true;
            }

            value = null;
            return false;
        }
    }
}
