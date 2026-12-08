using System;
using System.IO;
using RevitMCP.Shared.Updates;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class InstalledVersionProbeTests
    {
        [Fact]
        public void NormalizeFileVersion_StripsZeroRevisionAndBuildMetadata()
        {
            Assert.Equal("1.5.0", InstalledVersionProbe.NormalizeFileVersion("1.5.0.0"));
            Assert.Equal("1.5.0", InstalledVersionProbe.NormalizeFileVersion("1.5.0+abc123"));
            Assert.Equal("1.5.0", InstalledVersionProbe.NormalizeFileVersion("1.5.0-beta.1"));
            Assert.Equal("1.5", InstalledVersionProbe.NormalizeFileVersion("1.5"));
        }

        [Fact]
        public void NormalizeFileVersion_RejectsNonZeroRevisionAndGarbage()
        {
            Assert.Null(InstalledVersionProbe.NormalizeFileVersion("1.5.0.7"));
            Assert.Null(InstalledVersionProbe.NormalizeFileVersion("1"));
            Assert.Null(InstalledVersionProbe.NormalizeFileVersion("1.5.0.0.1"));
            Assert.Null(InstalledVersionProbe.NormalizeFileVersion("one.two"));
            Assert.Null(InstalledVersionProbe.NormalizeFileVersion(null));
            Assert.Null(InstalledVersionProbe.NormalizeFileVersion(""));
        }

        [Fact]
        public void Read_MissingInstallationReturnsEmptyVersions()
        {
            string root = Path.Combine(Path.GetTempPath(), "revitmcp-missing-" + Guid.NewGuid().ToString("N"));
            try
            {
                InstalledVersions versions = InstalledVersionProbe.Read(root);

                Assert.Null(versions.Cli);
                Assert.Null(versions.Updater);
                Assert.Empty(versions.Plugins);
                Assert.Equal(0, versions.PluginFilesFound);
                Assert.Null(versions.Minimum);
                Assert.False(versions.IsComplete("1.5.0"));
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }

        [Fact]
        public void Read_NonExecutableFileIsUnreadableWithoutThrowing()
        {
            string root = Path.Combine(Path.GetTempPath(), "revitmcp-probe-" + Guid.NewGuid().ToString("N"));
            string cliDir = Path.Combine(root, "bin", "cli");
            Directory.CreateDirectory(cliDir);
            File.WriteAllText(Path.Combine(cliDir, "RevitMCP.Cli.exe"), "not a portable executable");

            try
            {
                InstalledVersions versions = InstalledVersionProbe.Read(root);

                Assert.Null(versions.Cli);
                Assert.Null(versions.Minimum);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [Fact]
        public void IsComplete_RequiresAllPluginFilesAndMinimumVersion()
        {
            var versions = new InstalledVersions
            {
                Cli = "1.5.0",
                Updater = "1.5.0",
                PluginFilesFound = 2,
                Minimum = "1.5.0"
            };
            versions.Plugins.Add("1.5.0");

            Assert.False(versions.IsComplete("1.5.0"));
            Assert.True(versions.IsAtLeast("1.5.0"));

            versions.Plugins.Add("1.5.0");
            Assert.True(versions.IsComplete("1.5.0"));
            Assert.False(versions.IsComplete("1.5.1"));
        }

        [Fact]
        public void IsAtLeast_FalseWhenMinimumMissing()
        {
            var versions = new InstalledVersions();

            Assert.False(versions.IsAtLeast("1.5.0"));
            Assert.False(versions.IsComplete("1.5.0"));
        }
    }
}
