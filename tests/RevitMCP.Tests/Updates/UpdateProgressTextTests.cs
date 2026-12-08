using System.Globalization;
using RevitMCP.Shared.Updates;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class UpdateProgressTextTests
    {
        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(0, 100, 0)]
        [InlineData(1, 3, 33)]
        [InlineData(2, 3, 67)]
        [InlineData(50, 100, 50)]
        [InlineData(100, 100, 100)]
        [InlineData(200, 100, 100)]
        [InlineData(-5, 100, 0)]
        public void Percent_ClampsAndRounds(long received, long total, int expected)
        {
            Assert.Equal(expected, UpdateProgressText.Percent(received, total));
        }

        [Fact]
        public void FormatSize_UsesMegabytesAboveOneMegabyte()
        {
            Assert.Equal("1.0 MB", UpdateProgressText.FormatSize(1024 * 1024, "MB", CultureInfo.InvariantCulture));
            Assert.Equal("41.2 MB", UpdateProgressText.FormatSize(43_200_000, "MB", CultureInfo.InvariantCulture));
        }

        [Fact]
        public void FormatSize_UsesKilobytesBelowOneMegabyte()
        {
            Assert.Equal("0.0 KB", UpdateProgressText.FormatSize(0, "MB", CultureInfo.InvariantCulture));
            Assert.Equal("512.0 KB", UpdateProgressText.FormatSize(512 * 1024, "MB", CultureInfo.InvariantCulture));
        }

        [Fact]
        public void FormatDetail_ShowsPercentReceivedAndTotal()
        {
            string detail = UpdateProgressText.FormatDetail(
                43_200_000,
                95_709_347,
                "MB",
                "of",
                CultureInfo.InvariantCulture);

            Assert.StartsWith("45% · ", detail);
            Assert.Contains("41.2 MB of 91.3 MB", detail);
        }

        [Fact]
        public void FormatDetail_WithoutTotalShowsReceivedOnly()
        {
            string detail = UpdateProgressText.FormatDetail(
                1024 * 1024,
                0,
                "MB",
                "of",
                CultureInfo.InvariantCulture);

            Assert.Equal("1.0 MB", detail);
        }

        [Fact]
        public void FormatDetail_UsesCultureSeparator()
        {
            string detail = UpdateProgressText.FormatDetail(
                43_200_000,
                95_709_347,
                "МБ",
                "из",
                new CultureInfo("ru-RU"));

            Assert.StartsWith("45% · ", detail);
            Assert.Contains("41,2 МБ из 91,3 МБ", detail);
        }
    }
}
