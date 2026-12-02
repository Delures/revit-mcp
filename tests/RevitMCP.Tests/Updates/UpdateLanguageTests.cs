using System.Collections.Generic;
using System.Globalization;
using RevitMCP.Shared.Updates;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class UpdateLanguageTests
    {
        [Theory]
        [InlineData("ru-RU", "ru-RU", "RU", "ru")]
        [InlineData("be-BY", "be-BY", "BY", "ru")]
        [InlineData("en-US", "ru-RU", "US", "ru")]
        [InlineData("en-US", "en-US", "RU", "ru")]
        [InlineData("en-US", "en-US", "BY", "ru")]
        [InlineData("en-US", "en-US", "US", "en")]
        [InlineData("de-DE", "de-DE", "DE", "en")]
        [InlineData("uk-UA", "uk-UA", "UA", "en")]
        public void DetectDefaultLanguage_MatchesRussiaAndBelarusAsRussianAndOthersAsEnglish(
            string uiCultureName,
            string currentCultureName,
            string regionIso,
            string expected)
        {
            var ui = CultureInfo.GetCultureInfo(uiCultureName);
            var cur = CultureInfo.GetCultureInfo(currentCultureName);

            string actual = UpdateLanguage.DetectDefaultLanguage(ui, cur, regionIso);

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void ResolveLanguage_ExplicitPreferenceOverridesOsCultureAndRegion()
        {
            var ru = CultureInfo.GetCultureInfo("ru-RU");
            var en = CultureInfo.GetCultureInfo("en-US");

            Assert.Equal("en", UpdateLanguage.ResolveLanguage("en", ru, ru, "RU"));
            Assert.Equal("ru", UpdateLanguage.ResolveLanguage("ru", en, en, "US"));
            Assert.Equal("ru", UpdateLanguage.ResolveLanguage("be-BY", en, en, "US"));
        }

        [Fact]
        public void ResolveNotes_SelectsRequestedLanguageWithFallbacks()
        {
            var entry = new ReleaseEntry
            {
                Version = "1.2.0",
                Date = "2026-12-02",
                Notes = "Fallback English notes",
                NotesByLang = new Dictionary<string, string>
                {
                    ["en"] = "English user notes",
                    ["ru"] = "Русские заметки"
                }
            };

            Assert.Equal("Русские заметки", UpdateLanguage.ResolveNotes(entry, "ru"));
            Assert.Equal("English user notes", UpdateLanguage.ResolveNotes(entry, "en"));

            var onlyLegacy = new ReleaseEntry
            {
                Version = "1.0.0",
                Notes = "Legacy notes"
            };
            Assert.Equal("Legacy notes", UpdateLanguage.ResolveNotes(onlyLegacy, "ru"));
        }
    }
}
