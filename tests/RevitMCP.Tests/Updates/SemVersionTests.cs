using RevitMCP.Shared.Updates;
using Xunit;

namespace RevitMCP.Tests.Updates
{
    public class SemVersionTests
    {
        [Theory]
        [InlineData("1.0.0", 1, 0, 0, null)]
        [InlineData("v1.2.3", 1, 2, 3, null)]
        [InlineData("V2.5", 2, 5, 0, null)]
        [InlineData("1.3.0-beta.1+abc123", 1, 3, 0, "beta.1")]
        public void TryParse_ValidVersions_Succeeds(
            string input,
            int major,
            int minor,
            int patch,
            string? preRelease)
        {
            Assert.True(SemVersion.TryParse(input, out var version));
            Assert.NotNull(version);
            Assert.Equal(major, version!.Major);
            Assert.Equal(minor, version.Minor);
            Assert.Equal(patch, version.Patch);
            Assert.Equal(preRelease, version.PreRelease);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("v")]
        [InlineData("1")]
        [InlineData("1.2.3.4")]
        [InlineData("1.2.a")]
        [InlineData("1.2.3-")]
        [InlineData("1.2.3-alpha..1")]
        public void TryParse_InvalidVersions_ReturnsFalse(string? input)
        {
            Assert.False(SemVersion.TryParse(input, out var version));
            Assert.Null(version);
        }

        [Fact]
        public void Compare_FollowsSemVerPrecedence()
        {
            SemVersion.TryParse("1.0.0", out var v100);
            SemVersion.TryParse("1.1.0-alpha.1", out var v110Alpha1);
            SemVersion.TryParse("1.1.0-alpha.2", out var v110Alpha2);
            SemVersion.TryParse("1.1.0-beta", out var v110Beta);
            SemVersion.TryParse("1.1.0", out var v110);
            SemVersion.TryParse("1.2.0", out var v120);

            Assert.True(v100! < v110Alpha1!);
            Assert.True(v110Alpha1! < v110Alpha2!);
            Assert.True(v110Alpha2! < v110Beta!);
            Assert.True(v110Beta! < v110!);
            Assert.True(v110! < v120!);
            Assert.True(v120! > v100!);
        }
    }
}
