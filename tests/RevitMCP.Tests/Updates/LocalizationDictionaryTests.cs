using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class LocalizationDictionaryTests
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        private static readonly Regex PlaceholderRegex = new Regex(@"\{(\d+)(?:[^}]*)\}", RegexOptions.Compiled);

        private static string FindLocalizationDirectory()
        {
            DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "src", "Localization");
                if (Directory.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate src/Localization from test output directory.");
        }

        private static Dictionary<string, string> LoadEntries(string filePath)
        {
            var doc = XDocument.Load(filePath);
            Assert.NotNull(doc.Root);

            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var elem in doc.Root!.Elements())
            {
                XAttribute? keyAttr = elem.Attribute(XamlNs + "Key");
                Assert.NotNull(keyAttr);
                string key = keyAttr!.Value;
                Assert.False(string.IsNullOrWhiteSpace(key));
                Assert.False(dict.ContainsKey(key), $"Duplicate x:Key '{key}' in {Path.GetFileName(filePath)}");

                string value = elem.Value;
                Assert.False(string.IsNullOrWhiteSpace(value), $"Empty value for key '{key}' in {Path.GetFileName(filePath)}");
                dict[key] = value;
            }

            return dict;
        }

        [Fact]
        public void StringsEnAndRu_HaveExactKeyParityAndMatchingPlaceholders()
        {
            string locDir = FindLocalizationDirectory();
            string enPath = Path.Combine(locDir, "Strings.en.xaml");
            string ruPath = Path.Combine(locDir, "Strings.ru.xaml");

            Assert.True(File.Exists(enPath));
            Assert.True(File.Exists(ruPath));

            var en = LoadEntries(enPath);
            var ru = LoadEntries(ruPath);

            var missingInRu = en.Keys.Except(ru.Keys).ToList();
            var extraInRu = ru.Keys.Except(en.Keys).ToList();

            Assert.True(missingInRu.Count == 0, "Missing in Strings.ru.xaml: " + string.Join(", ", missingInRu));
            Assert.True(extraInRu.Count == 0, "Extra in Strings.ru.xaml: " + string.Join(", ", extraInRu));

            Assert.Equal("en", en["Loc.LanguageCode"]);
            Assert.Equal("ru", ru["Loc.LanguageCode"]);

            foreach (var kv in en)
            {
                var enPlaceholders = PlaceholderRegex.Matches(kv.Value)
                    .Cast<Match>()
                    .Select(m => m.Groups[1].Value)
                    .Distinct()
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToList();

                var ruPlaceholders = PlaceholderRegex.Matches(ru[kv.Key])
                    .Cast<Match>()
                    .Select(m => m.Groups[1].Value)
                    .Distinct()
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToList();

                Assert.Equal(enPlaceholders, ruPlaceholders);
            }
        }
    }
}
