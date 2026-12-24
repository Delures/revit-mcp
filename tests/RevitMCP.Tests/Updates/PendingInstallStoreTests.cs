using System;
using System.IO;
using RevitMCP.Shared.Updates;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class PendingInstallStoreTests : IDisposable
    {
        private readonly string _root;

        public PendingInstallStoreTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "revitmcp-pending-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, true);
            }
            catch
            {
                // Ignore temp cleanup.
            }
        }

        private PendingInstallRecord Sample()
        {
            return new PendingInstallRecord
            {
                FromVersion = "1.4.1",
                ToVersion = "1.5.0",
                InstallerPath = @"C:\Users\User\AppData\Local\RevitMCP\updates\RevitMCP-Setup-1.5.0.exe",
                Sha256 = "abc123",
                StartedAtUtc = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc),
                Attempts = 2
            };
        }

        [Fact]
        public void Load_MissingFileReturnsNull()
        {
            Assert.Null(UpdateStateStore.LoadPendingInstall(_root));
        }

        [Fact]
        public void SaveAndLoad_RoundTrips()
        {
            PendingInstallRecord original = Sample();
            UpdateStateStore.SavePendingInstall(_root, original);

            PendingInstallRecord? loaded = UpdateStateStore.LoadPendingInstall(_root);

            Assert.NotNull(loaded);
            Assert.Equal(original.FromVersion, loaded!.FromVersion);
            Assert.Equal(original.ToVersion, loaded.ToVersion);
            Assert.Equal(original.InstallerPath, loaded.InstallerPath);
            Assert.Equal(original.Sha256, loaded.Sha256);
            Assert.Equal(original.Attempts, loaded.Attempts);
            Assert.Equal(original.StartedAtUtc, loaded.StartedAtUtc);
        }

        [Fact]
        public void Save_OverwritesAtomically()
        {
            UpdateStateStore.SavePendingInstall(_root, Sample());

            PendingInstallRecord updated = Sample();
            updated.ToVersion = "1.5.1";
            updated.Attempts = 3;
            UpdateStateStore.SavePendingInstall(_root, updated);

            PendingInstallRecord? loaded = UpdateStateStore.LoadPendingInstall(_root);
            Assert.Equal("1.5.1", loaded?.ToVersion);
            Assert.Equal(3, loaded?.Attempts);
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(UpdateStateStore.GetPendingInstallPath(_root))!, "pending-install.json"));
        }

        [Fact]
        public void Load_CorruptJsonReturnsNull()
        {
            string pendingPath = UpdateStateStore.GetPendingInstallPath(_root);
            Directory.CreateDirectory(Path.GetDirectoryName(pendingPath)!);
            File.WriteAllText(pendingPath, "{ this is not json");

            Assert.Null(UpdateStateStore.LoadPendingInstall(_root));
        }

        [Fact]
        public void Clear_RemovesMarkerAndIsIdempotent()
        {
            UpdateStateStore.SavePendingInstall(_root, Sample());
            UpdateStateStore.ClearPendingInstall(_root);

            Assert.Null(UpdateStateStore.LoadPendingInstall(_root));
            UpdateStateStore.ClearPendingInstall(_root);
        }

        [Fact]
        public void Save_ThrowsForNullRecord()
        {
            Assert.Throws<ArgumentNullException>(() =>
                UpdateStateStore.SavePendingInstall(_root, null!));
        }
    }
}
