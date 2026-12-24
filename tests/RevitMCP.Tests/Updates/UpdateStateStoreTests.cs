using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using RevitMCP.Shared.Updates;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class UpdateStateStoreTests : IDisposable
    {
        private readonly string _tempDir;

        public UpdateStateStoreTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "RevitMCP_UpdateTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
            }
            catch
            {
                // Ignore cleanup failure
            }
        }

        [Fact]
        public void SaveAndLoadState_RoundTripsAllFields()
        {
            string statePath = UpdateStateStore.GetStateFilePath(_tempDir);
            var original = new UpdateState
            {
                LastCheckedUtc = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc),
                AutoCheckEnabled = false,
                SkippedVersion = "1.2.0",
                AvailableUpdate = new AvailableUpdateInfo
                {
                    Version = "1.3.0",
                    InstallerFile = "RevitMCP-Setup-1.3.0.exe",
                    InstallerUrl = "https://example.com/setup.exe",
                    Sha256 = new string('b', 64),
                    SizeBytes = 123456,
                    ReleaseUrl = "https://example.com/rel",
                    DetectedAtUtc = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc),
                    Releases = new List<ReleaseEntry>
                    {
                        new ReleaseEntry { Version = "1.3.0", Date = "2026-12-01", Notes = "Feature X" }
                    }
                },
                LastAppliedUpdate = new AppliedUpdateRecord
                {
                    FromVersion = "1.0.0",
                    ToVersion = "1.1.0",
                    InstalledAtUtc = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Utc),
                    SeenInPane = false,
                    Releases = new List<ReleaseEntry>
                    {
                        new ReleaseEntry { Version = "1.1.0", Date = "2026-11-25", Notes = "Bugfix" }
                    }
                }
            };

            UpdateStateStore.SaveState(statePath, original);
            var loaded = UpdateStateStore.LoadState(statePath);

            Assert.Equal(original.LastCheckedUtc, loaded.LastCheckedUtc);
            Assert.False(loaded.AutoCheckEnabled);
            Assert.Equal("1.2.0", loaded.SkippedVersion);
            Assert.NotNull(loaded.AvailableUpdate);
            Assert.Equal("1.3.0", loaded.AvailableUpdate!.Version);
            Assert.NotNull(loaded.LastAppliedUpdate);
            Assert.Equal("1.0.0", loaded.LastAppliedUpdate!.FromVersion);
            Assert.False(loaded.LastAppliedUpdate.SeenInPane);
        }

        [Fact]
        public void LoadState_CorruptJson_ReturnsDefaultState()
        {
            string statePath = UpdateStateStore.GetStateFilePath(_tempDir);
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            File.WriteAllText(statePath, "{ invalid json !!!", Encoding.UTF8);

            var loaded = UpdateStateStore.LoadState(statePath);

            Assert.NotNull(loaded);
            Assert.True(loaded.AutoCheckEnabled);
            Assert.Null(loaded.LastCheckedUtc);
            Assert.Null(loaded.AvailableUpdate);
        }

        [Fact]
        public void IsCheckDue_RespectsInterval()
        {
            var interval = TimeSpan.FromHours(12);
            var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

            var state = new UpdateState { LastCheckedUtc = null };
            Assert.True(UpdateStateStore.IsCheckDue(state, now, interval));

            state.LastCheckedUtc = now.AddHours(-6);
            Assert.False(UpdateStateStore.IsCheckDue(state, now, interval));

            state.LastCheckedUtc = now.AddHours(-12);
            Assert.True(UpdateStateStore.IsCheckDue(state, now, interval));
        }

        [Fact]
        public void VerifyFileSha256_ValidAndTamperedFiles()
        {
            string filePath = Path.Combine(_tempDir, "payload.bin");
            File.WriteAllBytes(filePath, Encoding.UTF8.GetBytes("revit-mcp-test-payload"));

            string expected = UpdateStateStore.ComputeFileSha256(filePath);
            Assert.Equal(64, expected.Length);
            Assert.True(UpdateStateStore.VerifyFileSha256(filePath, expected.ToUpperInvariant()));

            // Tamper with file
            File.WriteAllBytes(filePath, Encoding.UTF8.GetBytes("revit-mcp-tampered"));
            Assert.False(UpdateStateStore.VerifyFileSha256(filePath, expected));
        }
    }
}
