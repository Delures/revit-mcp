using RevitMCP.Cli.Updates;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class UpdateCommandTests
    {
        [Fact]
        public void FormatSize_UsesHumanReadableUnits()
        {
            Assert.Equal("0 B", UpdateCommand.FormatSize(0));
            Assert.Equal("1023 B", UpdateCommand.FormatSize(1023));
            Assert.Equal("1.0 KB", UpdateCommand.FormatSize(1024));
            Assert.Equal("1.0 MB", UpdateCommand.FormatSize(1024 * 1024));
            Assert.Equal("91.3 MB", UpdateCommand.FormatSize(95_709_347));
            Assert.Equal("1.50 GB", UpdateCommand.FormatSize(1024L * 1024 * 1024 * 3 / 2));
        }

        [Fact]
        public void DefaultManifestUrl_PointsToTheLatestReleaseAsset()
        {
            Assert.Equal(
                "https://github.com/DraftCodeLab/revit-mcp/releases/latest/download/update-manifest.json",
                UpdateCommand.DefaultManifestUrl);
        }
    }
}
