using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RevitMCP.Shared.ModelFiles
{
    public sealed class RevitInstallation
    {
        public string Version { get; set; } = string.Empty;
        public string ExePath { get; set; } = string.Empty;

        /// <summary>'programfiles' or 'registry'.</summary>
        public string Source { get; set; } = string.Empty;
    }

    /// <summary>
    /// Discovers installed Revit releases so the agent can open a model in the release that
    /// matches the file, instead of silently upgrading it in a newer Revit.
    /// </summary>
    public static class RevitInstallations
    {
        private static readonly Regex RevitFolderRegex = new Regex(@"^Revit\s+(20\d\d)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RevitDisplayNameRegex = new Regex(@"^(?:Autodesk\s+)?Revit\s+(20\d\d)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Installed Revit releases, newest first.</summary>
        public static List<RevitInstallation> Discover()
        {
            var found = new Dictionary<string, RevitInstallation>(StringComparer.OrdinalIgnoreCase);

            foreach (string root in ProgramFilesRoots())
            {
                AddFromDirectory(root, found);
            }

            TryAddFromRegistry(found);

            return found.Values
                .OrderByDescending(i => RevitFileInfoReader.ParseLeadingNumber(i.Version))
                .ThenByDescending(i => i.Version, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static RevitInstallation? Find(string version)
        {
            string normalized = NormalizeVersion(version);
            if (normalized.Length == 0)
            {
                return null;
            }

            return Discover().FirstOrDefault(i => string.Equals(i.Version, normalized, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Accepts "2024", "Revit 2024", "Autodesk Revit 2024" and "2024.1" and returns "2024".</summary>
        public static string NormalizeVersion(string? version)
        {
            if (string.IsNullOrWhiteSpace(version))
            {
                return string.Empty;
            }

            Match match = Regex.Match(version, @"(20\d\d)");
            return match.Success ? match.Groups[1].Value : version!.Trim();
        }

        /// <summary>
        /// True when the Revit MCP add-in manifest is deployed for that release, in either the
        /// per-user or the all-users Addins folder. Launching Revit without it produces no session.
        /// </summary>
        public static bool IsPluginDeployed(string version)
        {
            string normalized = NormalizeVersion(version);
            if (normalized.Length == 0)
            {
                return false;
            }

            foreach (string directory in AddinsDirectories(normalized))
            {
                try
                {
                    if (!Directory.Exists(directory))
                    {
                        continue;
                    }

                    foreach (string manifest in Directory.GetFiles(directory, "*.addin"))
                    {
                        try
                        {
                            if (File.ReadAllText(manifest).IndexOf("RevitMCP", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                return true;
                            }
                        }
                        catch
                        {
                            // Unreadable manifest - keep looking.
                        }
                    }
                }
                catch
                {
                    // Inaccessible folder - keep looking.
                }
            }

            return false;
        }

        public static IEnumerable<string> AddinsDirectories(string version)
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            yield return Path.Combine(appData, "Autodesk", "Revit", "Addins", version);
            yield return Path.Combine(programData, "Autodesk", "Revit", "Addins", version);
        }

        public static string DescribeVersions(IEnumerable<string> versions)
        {
            var ordered = versions
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(v => RevitFileInfoReader.ParseLeadingNumber(v))
                .ToList();

            return ordered.Count == 0 ? "none" : string.Join(", ", ordered);
        }

        private static IEnumerable<string> ProgramFilesRoots()
        {
            var roots = new List<string>();
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                roots.Add(programFiles);
            }

            string programW6432 = Environment.GetEnvironmentVariable("ProgramW6432");
            if (!string.IsNullOrWhiteSpace(programW6432))
            {
                roots.Add(programW6432);
            }

            return roots.Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static void AddFromDirectory(string programFiles, Dictionary<string, RevitInstallation> found)
        {
            try
            {
                string autodesk = Path.Combine(programFiles, "Autodesk");
                if (!Directory.Exists(autodesk))
                {
                    return;
                }

                foreach (string directory in Directory.GetDirectories(autodesk, "Revit 20*"))
                {
                    Match match = RevitFolderRegex.Match(Path.GetFileName(directory));
                    if (!match.Success)
                    {
                        continue;
                    }

                    string exe = Path.Combine(directory, "Revit.exe");
                    if (File.Exists(exe))
                    {
                        Add(found, match.Groups[1].Value, exe, "programfiles");
                    }
                }
            }
            catch
            {
                // A missing or locked Program Files folder is not fatal - registry may still answer.
            }
        }

        private static void TryAddFromRegistry(Dictionary<string, RevitInstallation> found)
        {
            try
            {
                using (var localMachine = Microsoft.Win32.Registry.LocalMachine)
                {
                    string[] uninstallRoots =
                    {
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
                    };

                    foreach (string root in uninstallRoots)
                    {
                        using (var uninstall = localMachine.OpenSubKey(root))
                        {
                            if (uninstall == null)
                            {
                                continue;
                            }

                            foreach (string subKeyName in uninstall.GetSubKeyNames())
                            {
                                using (var key = uninstall.OpenSubKey(subKeyName))
                                {
                                    if (key == null)
                                    {
                                        continue;
                                    }

                                    if (!(key.GetValue("DisplayName") is string displayName) ||
                                        !(key.GetValue("InstallLocation") is string installLocation) ||
                                        string.IsNullOrWhiteSpace(installLocation))
                                    {
                                        continue;
                                    }

                                    Match match = RevitDisplayNameRegex.Match(displayName.Trim());
                                    if (!match.Success)
                                    {
                                        continue;
                                    }

                                    string exe = Path.Combine(installLocation.Trim(), "Revit.exe");
                                    if (File.Exists(exe))
                                    {
                                        Add(found, match.Groups[1].Value, exe, "registry");
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Registry access can fail on non-Windows or locked-down machines; directory scan already ran.
            }
        }

        private static void Add(Dictionary<string, RevitInstallation> found, string version, string exePath, string source)
        {
            if (found.ContainsKey(version))
            {
                return;
            }

            found[version] = new RevitInstallation
            {
                Version = version,
                ExePath = Path.GetFullPath(exePath),
                Source = source
            };
        }
    }
}
