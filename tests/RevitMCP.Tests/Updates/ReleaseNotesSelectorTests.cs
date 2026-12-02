using System;
using System.Collections.Generic;
using RevitMCP.Shared.Updates;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class ReleaseNotesSelectorTests
    {
        private static List<ReleaseEntry> SampleReleases() => new List<ReleaseEntry>
        {
            new ReleaseEntry { Version = "1.0.0", Date = "2026-11-20", Notes = "Initial release" },
            new ReleaseEntry { Version = "1.2.0", Date = "2026-11-25", Notes = "Second update" },
            new ReleaseEntry { Version = "1.1.0", Date = "2026-11-22", Notes = "First update" },
            new ReleaseEntry { Version = "1.3.0", Date = "2026-12-01", Notes = "Third update" }
        };

        [Fact]
        public void SelectRange_SingleStep_ReturnsSingleRelease()
        {
            var result = ReleaseNotesSelector.SelectRange(SampleReleases(), "1.0.0", "1.1.0");

            Assert.Single(result);
            Assert.Equal("1.1.0", result[0].Version);
        }

        [Fact]
        public void SelectRange_MultiVersionJump_ReturnsAllIntermediateDescending()
        {
            var result = ReleaseNotesSelector.SelectRange(SampleReleases(), "1.0.0", "1.3.0");

            Assert.Equal(3, result.Count);
            Assert.Equal("1.3.0", result[0].Version);
            Assert.Equal("1.2.0", result[1].Version);
            Assert.Equal("1.1.0", result[2].Version);
        }

        [Fact]
        public void EvaluateManifest_RespectsVersionComparisonAndSkippedVersion()
        {
            var manifest = new UpdateManifest
            {
                LatestVersion = "1.3.0",
                InstallerFile = "RevitMCP-Setup-1.3.0.exe",
                InstallerUrl = "https://example.com/RevitMCP-Setup-1.3.0.exe",
                Sha256 = new string('a', 64),
                SizeBytes = 1024,
                ReleaseUrl = "https://example.com/releases/tag/v1.3.0",
                Releases = SampleReleases()
            };

            DateTime now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

            // Newer version available
            var avail = ReleaseNotesSelector.EvaluateManifest(manifest, "1.0.0", null, now);
            Assert.NotNull(avail);
            Assert.Equal("1.3.0", avail!.Version);
            Assert.Equal(3, avail.Releases.Count);

            // Same or newer installed -> null
            Assert.Null(ReleaseNotesSelector.EvaluateManifest(manifest, "1.3.0", null, now));
            Assert.Null(ReleaseNotesSelector.EvaluateManifest(manifest, "1.4.0", null, now));

            // Skipped version -> null
            Assert.Null(ReleaseNotesSelector.EvaluateManifest(manifest, "1.0.0", "1.3.0", now));

            // Manual check clears skippedVersion (passes null) -> returns update
            var manual = ReleaseNotesSelector.EvaluateManifest(manifest, "1.0.0", null, now);
            Assert.NotNull(manual);
        }
    }
}
