using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitMCP.Shared.Updates
{
    /// <summary>
    /// Evaluates remote update manifests and selects changelog entries across multi-version jumps.
    /// </summary>
    public static class ReleaseNotesSelector
    {
        public static List<ReleaseEntry> SelectRange(
            IEnumerable<ReleaseEntry>? allReleases,
            string? fromVersion,
            string? toVersion)
        {
            if (allReleases == null)
                return new List<ReleaseEntry>();

            var parsed = new List<(ReleaseEntry Entry, SemVersion Version)>();
            var unparsed = new List<ReleaseEntry>();

            foreach (var entry in allReleases)
            {
                if (entry == null) continue;
                if (SemVersion.TryParse(entry.Version, out var ver) && ver != null)
                {
                    parsed.Add((entry, ver));
                }
                else
                {
                    unparsed.Add(entry);
                }
            }

            bool hasFrom = SemVersion.TryParse(fromVersion, out var fromVer) && fromVer != null;
            bool hasTo = SemVersion.TryParse(toVersion, out var toVer) && toVer != null;

            if (hasFrom && hasTo && toVer! > fromVer!)
            {
                var inRange = parsed
                    .Where(x => x.Version > fromVer! && x.Version <= toVer!)
                    .OrderByDescending(x => x.Version)
                    .Select(x => x.Entry)
                    .ToList();

                if (inRange.Count > 0)
                    return inRange;
            }

            if (hasTo)
            {
                var exact = parsed
                    .Where(x => x.Version == toVer!)
                    .Select(x => x.Entry)
                    .ToList();
                if (exact.Count > 0)
                    return exact;
            }

            if (parsed.Count > 0)
            {
                return new List<ReleaseEntry>
                {
                    parsed.OrderByDescending(x => x.Version).First().Entry
                };
            }

            return unparsed.Count > 0
                ? new List<ReleaseEntry> { unparsed[0] }
                : new List<ReleaseEntry>();
        }

        public static AvailableUpdateInfo? EvaluateManifest(
            UpdateManifest? manifest,
            string? currentVersion,
            string? skippedVersion,
            DateTime utcNow)
        {
            if (manifest == null)
                return null;

            if (!SemVersion.TryParse(manifest.LatestVersion, out var latestVer) || latestVer == null)
                return null;

            if (!SemVersion.TryParse(currentVersion, out var currentVer) || currentVer == null)
                return null;

            if (latestVer <= currentVer)
                return null;

            if (!string.IsNullOrWhiteSpace(skippedVersion) &&
                SemVersion.TryParse(skippedVersion, out var skippedVer) &&
                skippedVer != null &&
                latestVer == skippedVer)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(manifest.InstallerUrl) ||
                string.IsNullOrWhiteSpace(manifest.Sha256))
            {
                return null;
            }

            var releases = SelectRange(manifest.Releases, currentVersion, manifest.LatestVersion);

            return new AvailableUpdateInfo
            {
                Version = latestVer.ToString(),
                InstallerFile = manifest.InstallerFile,
                InstallerUrl = manifest.InstallerUrl,
                Sha256 = manifest.Sha256,
                SizeBytes = manifest.SizeBytes,
                ReleaseUrl = manifest.ReleaseUrl,
                Releases = releases,
                DetectedAtUtc = utcNow
            };
        }
    }
}
