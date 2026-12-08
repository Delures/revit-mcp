using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace RevitMCP.Shared.Updates
{
    /// <summary>Versions read from the installed binaries, not from update-config.json.</summary>
    public sealed class InstalledVersions
    {
        public string? Cli { get; set; }
        public string? Updater { get; set; }
        public List<string> Plugins { get; set; } = new List<string>();

        /// <summary>Number of Revit plugin folders that contained a plugin DLL.</summary>
        public int PluginFilesFound { get; set; }

        /// <summary>Lowest readable version across CLI, updater and plugins, or null when nothing is readable.</summary>
        public string? Minimum { get; set; }

        public bool IsComplete(string targetVersion)
        {
            if (Cli == null || Updater == null)
                return false;

            if (PluginFilesFound == 0 || Plugins.Count != PluginFilesFound)
                return false;

            return IsAtLeast(targetVersion);
        }

        public bool IsAtLeast(string targetVersion)
        {
            if (!SemVersion.TryParse(Minimum, out SemVersion? minimum) || minimum == null)
                return false;

            if (!SemVersion.TryParse(targetVersion, out SemVersion? target) || target == null)
                return false;

            return minimum >= target;
        }
    }

    /// <summary>
    /// Reads the real versions of the installed CLI, updater and Revit plugins. A half-finished
    /// installer run can leave update-config.json at the new version while the binaries are still
    /// old, so recovery decisions must not trust the config alone.
    /// </summary>
    public static class InstalledVersionProbe
    {
        private static readonly string[] RevitYears =
        {
            "2019", "2020", "2021", "2022", "2023", "2024", "2025", "2026", "2027"
        };

        public static InstalledVersions Read(string rootDirectory)
        {
            var result = new InstalledVersions();
            if (string.IsNullOrWhiteSpace(rootDirectory))
                return result;

            try
            {
                result.Cli = TryReadFileVersion(
                    Path.Combine(rootDirectory, "bin", "cli", "RevitMCP.Cli.exe"));
                result.Updater = TryReadFileVersion(
                    Path.Combine(rootDirectory, "bin", "updater", "RevitMCP.Updater.exe"));

                foreach (string year in RevitYears)
                {
                    string path = Path.Combine(rootDirectory, "bin", year, "RevitMCP.Plugin.dll");
                    if (!File.Exists(path))
                        continue;

                    result.PluginFilesFound++;
                    string? version = TryReadFileVersion(path);
                    if (version != null)
                        result.Plugins.Add(version);
                }

                result.Minimum = FindMinimum(result);
            }
            catch
            {
                // A probe failure must never break the updater.
            }

            return result;
        }

        /// <summary>
        /// Converts a Windows file version (for example "1.5.0.0") to a SemVersion-compatible
        /// "1.5.0". A non-zero fourth component means the build was produced outside a release
        /// pipeline, so the version is treated as unreadable.
        /// </summary>
        public static string? NormalizeFileVersion(string? fileVersion)
        {
            if (string.IsNullOrWhiteSpace(fileVersion))
                return null;

            string value = fileVersion!.Trim();

            int plus = value.IndexOf('+');
            if (plus >= 0)
                value = value.Substring(0, plus);

            int dash = value.IndexOf('-');
            if (dash >= 0)
                value = value.Substring(0, dash);

            string[] parts = value.Split('.');
            if (parts.Length < 2 || parts.Length > 4)
                return null;

            var numbers = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out numbers[i]) ||
                    numbers[i] < 0)
                {
                    return null;
                }
            }

            if (parts.Length == 4 && numbers[3] != 0)
                return null;

            if (parts.Length >= 3)
                return $"{numbers[0]}.{numbers[1]}.{numbers[2]}";

            return $"{numbers[0]}.{numbers[1]}";
        }

        private static string? TryReadFileVersion(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                return NormalizeFileVersion(info.FileVersion) ??
                       NormalizeFileVersion(info.ProductVersion);
            }
            catch
            {
                return null;
            }
        }

        private static string? FindMinimum(InstalledVersions versions)
        {
            SemVersion? minimum = null;
            string? minimumText = null;

            void Consider(string? text)
            {
                if (!SemVersion.TryParse(text, out SemVersion? parsed) || parsed == null)
                    return;

                if (minimum == null || parsed < minimum)
                {
                    minimum = parsed;
                    minimumText = text;
                }
            }

            Consider(versions.Cli);
            Consider(versions.Updater);
            foreach (string plugin in versions.Plugins)
                Consider(plugin);

            return minimumText;
        }
    }
}
