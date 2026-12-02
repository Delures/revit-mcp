using System;
using System.Collections.Generic;
using System.Globalization;

namespace RevitMCP.Shared.Updates
{
    public sealed class LocalizedReleaseItem
    {
        public string Version { get; set; } = string.Empty;
        public string Date { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
    }

    /// <summary>
    /// Language resolution and localization helpers for What's New and Updater UI.
    /// Defaults to Russian for Russia/Belarus (by UI culture, locale, or region) and English for all others.
    /// </summary>
    public static class UpdateLanguage
    {
        public const string English = "en";
        public const string Russian = "ru";
        public static readonly string[] SupportedLanguages = { English, Russian };

        public static string? Normalize(string? lang)
        {
            if (string.IsNullOrWhiteSpace(lang))
                return null;

            string trimmed = lang!.Trim().ToLowerInvariant();
            if (trimmed == "ru" || trimmed.StartsWith("ru-", StringComparison.Ordinal) ||
                trimmed == "be" || trimmed.StartsWith("be-", StringComparison.Ordinal))
            {
                return Russian;
            }

            if (trimmed == "en" || trimmed.StartsWith("en-", StringComparison.Ordinal))
            {
                return English;
            }

            return null;
        }

        public static string DetectDefaultLanguage(
            CultureInfo? uiCulture = null,
            CultureInfo? currentCulture = null,
            string? regionIso = null)
        {
            CultureInfo effectiveUi = uiCulture ?? CultureInfo.CurrentUICulture;
            CultureInfo effectiveCurrent = currentCulture ?? CultureInfo.CurrentCulture;

            string uiLang = effectiveUi?.TwoLetterISOLanguageName ?? string.Empty;
            string curLang = effectiveCurrent?.TwoLetterISOLanguageName ?? string.Empty;

            if (IsRuOrBeLanguage(uiLang) || IsRuOrBeLanguage(curLang))
                return Russian;

            string? region = regionIso;
            if (string.IsNullOrWhiteSpace(region))
            {
                try
                {
                    region = RegionInfo.CurrentRegion?.TwoLetterISORegionName;
                }
                catch
                {
                    region = null;
                }
            }

            if (!string.IsNullOrWhiteSpace(region))
            {
                string r = region!.Trim().ToUpperInvariant();
                if (r == "RU" || r == "BY")
                    return Russian;
            }

            return English;
        }

        public static string ResolveLanguage(
            string? preferredLanguage,
            CultureInfo? uiCulture = null,
            CultureInfo? currentCulture = null,
            string? regionIso = null)
        {
            return Normalize(preferredLanguage) ?? DetectDefaultLanguage(uiCulture, currentCulture, regionIso);
        }

        public static string Toggle(string? currentLanguage)
        {
            string normalized = Normalize(currentLanguage) ?? English;
            int idx = Array.IndexOf(SupportedLanguages, normalized);
            int next = idx >= 0 ? (idx + 1) % SupportedLanguages.Length : 0;
            return SupportedLanguages[next];
        }

        public static string ResolveNotes(ReleaseEntry? entry, string? language)
        {
            if (entry == null)
                return string.Empty;

            string target = Normalize(language) ?? English;
            if (entry.NotesByLang != null && entry.NotesByLang.Count > 0)
            {
                foreach (var kv in entry.NotesByLang)
                {
                    if (string.Equals(kv.Key, target, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        return kv.Value;
                    }
                }

                foreach (var kv in entry.NotesByLang)
                {
                    if (string.Equals(kv.Key, English, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        return kv.Value;
                    }
                }

                foreach (var kv in entry.NotesByLang)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                    {
                        return kv.Value;
                    }
                }
            }

            return entry.Notes ?? string.Empty;
        }

        public static List<LocalizedReleaseItem> ToLocalizedItems(IEnumerable<ReleaseEntry>? entries, string? language)
        {
            var items = new List<LocalizedReleaseItem>();
            if (entries == null)
                return items;

            foreach (var entry in entries)
            {
                if (entry == null) continue;
                items.Add(new LocalizedReleaseItem
                {
                    Version = entry.Version,
                    Date = entry.Date,
                    Notes = ResolveNotes(entry, language)
                });
            }
            return items;
        }

        private static bool IsRuOrBeLanguage(string twoLetterIso)
        {
            if (string.IsNullOrWhiteSpace(twoLetterIso))
                return false;
            string code = twoLetterIso.Trim().ToLowerInvariant();
            return code == "ru" || code == "be";
        }
    }
}
