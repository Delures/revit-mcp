using System;
using System.IO;
using System.Linq;
using System.Text;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Shared.ModelFiles;
using Xunit;

namespace RevitMCP.Tests
{
    public class ModelFileVersionTests
    {
        private const int SectorSize = 512;
        private const int MiniSectorSize = 64;

        private static byte[] BasicFileInfoText(string body)
        {
            // Revit stores the stream as UTF-16LE text behind a small binary preamble.
            byte[] preamble = { 0x0E, 0x00, 0x00, 0x00 };
            byte[] text = Encoding.Unicode.GetBytes(body);
            byte[] payload = new byte[preamble.Length + text.Length];
            Array.Copy(preamble, payload, preamble.Length);
            Array.Copy(text, 0, payload, preamble.Length, text.Length);
            return payload;
        }

        private static string SampleBody(string version = "2023", bool workshared = false, string? centralPath = null)
        {
            var builder = new StringBuilder();
            builder.Append("Author: Autodesk Revit\r\n");
            builder.Append("Worksharing: ").Append(workshared ? "Enabled" : "Not enabled").Append("\r\n");
            builder.Append("Central Model Path: ").Append(centralPath ?? string.Empty).Append("\r\n");
            builder.Append("Format: ").Append(version).Append("\r\n");
            builder.Append("Build: 20230510_1100(x64)\r\n");
            builder.Append("Last Save Path: C:\\Models\\sample.rvt\r\n");
            return builder.ToString();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ReadsSavedVersionFromCompoundDocument(bool useMiniStream)
        {
            byte[] payload = BasicFileInfoText(SampleBody());
            if (!useMiniStream)
            {
                // A stream of 4096 bytes or more lives in the regular FAT, not the mini stream.
                Array.Resize(ref payload, 4096);
            }

            string path = WriteTempModel(payload, useMiniStream);
            try
            {
                ModelFileInfo? info = RevitFileInfoReader.TryRead(path, out string? error);

                Assert.Null(error);
                Assert.NotNull(info);
                Assert.Equal("2023", info!.SavedInVersion);
                Assert.Equal("20230510_1100(x64)", info.Build);
                Assert.False(info.IsWorkshared);
                Assert.Equal("C:\\Models\\sample.rvt", info.LastSavePath);
                Assert.Equal("project", info.Kind);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void ReportsWorksharedCentralPath()
        {
            byte[] payload = BasicFileInfoText(SampleBody("2021", workshared: true, centralPath: "R:\\Central\\Model.rvt"));

            var info = new ModelFileInfo();
            RevitFileInfoReader.ParseBasicFileInfo(payload, info);

            Assert.Equal("2021", info.SavedInVersion);
            Assert.True(info.IsWorkshared);
            Assert.Equal("R:\\Central\\Model.rvt", info.CentralModelPath);
        }

        [Fact]
        public void EmptyCentralModelPathStaysNull()
        {
            byte[] payload = BasicFileInfoText(SampleBody("2024"));

            var info = new ModelFileInfo();
            RevitFileInfoReader.ParseBasicFileInfo(payload, info);

            Assert.Equal("2024", info.SavedInVersion);
            Assert.Null(info.CentralModelPath);
            Assert.Equal("C:\\Models\\sample.rvt", info.LastSavePath);
        }

        [Fact]
        public void MissingBasicFileInfoIsReportedNotThrown()
        {
            string path = Path.Combine(Path.GetTempPath(), "revitmcp-" + Guid.NewGuid().ToString("N") + ".rvt");
            File.WriteAllBytes(path, BuildCompoundFile("OtherStream", BasicFileInfoText(SampleBody()), useMiniStream: true));

            try
            {
                ModelFileInfo? info = RevitFileInfoReader.TryRead(path, out string? error);

                Assert.NotNull(info);
                Assert.Null(info!.SavedInVersion);
                Assert.False(string.IsNullOrWhiteSpace(error));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void NonCompoundFileIsReportedNotThrown()
        {
            string path = Path.Combine(Path.GetTempPath(), "revitmcp-" + Guid.NewGuid().ToString("N") + ".rvt");
            File.WriteAllText(path, "not a revit file");

            try
            {
                ModelFileInfo? info = RevitFileInfoReader.TryRead(path, out string? error);

                Assert.NotNull(info);
                Assert.Null(info!.SavedInVersion);
                Assert.Contains("compound", error!, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Theory]
        [InlineData("2021", "2023", -1)]
        [InlineData("2023", "2023", 0)]
        [InlineData("2026", "2024", 1)]
        [InlineData("2021.1", "2021", 1)]
        public void ComparesVersions(string left, string right, int expectedSign)
        {
            int comparison = RevitFileInfoReader.CompareVersions(left, right);
            Assert.Equal(expectedSign, Math.Sign(comparison));
        }

        [Theory]
        [InlineData("2024", "2024")]
        [InlineData("Revit 2024", "2024")]
        [InlineData("Autodesk Revit 2021", "2021")]
        [InlineData("2023.1", "2023")]
        public void NormalizesVersionInput(string input, string expected)
        {
            Assert.Equal(expected, RevitInstallations.NormalizeVersion(input));
        }

        [Fact]
        public void InstalledReleasesAreSortedNewestFirst()
        {
            var installed = RevitInstallations.Discover();

            for (int i = 1; i < installed.Count; i++)
            {
                Assert.True(
                    RevitFileInfoReader.ParseLeadingNumber(installed[i - 1].Version) >=
                    RevitFileInfoReader.ParseLeadingNumber(installed[i].Version),
                    "Installed releases must be sorted newest first.");
            }

            foreach (var installation in installed)
            {
                Assert.Matches(@"^\d{4}$", installation.Version);
                Assert.True(File.Exists(installation.ExePath), $"Revit.exe should exist at {installation.ExePath}");
            }
        }

        [Fact]
        public void ManageDocumentsSchemaExposesAllowUpgrade()
        {
            var schema = System.Text.Json.JsonSerializer.SerializeToNode(new ManageDocumentsTool().InputSchema)!.AsObject();
            var allowUpgrade = schema["properties"]!["allowUpgrade"];

            Assert.NotNull(allowUpgrade);
            Assert.Contains("irreversibl", allowUpgrade!["description"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ModelFileToolsAreLocalOnly()
        {
            var registry = McpToolRegistry.CreateDefault();

            foreach (string name in new[] { "inspect_model_file", "launch_revit" })
            {
                Assert.True(registry.TryGetTool(name, out var tool), $"Tool '{name}' should be registered.");
                Assert.False(string.IsNullOrWhiteSpace(tool!.Description));

                var schema = registry.GetToolSchema(name)!;
                Assert.Null(schema["inputSchema"]!["properties"]!["processId"]);
            }
        }

        private static string WriteTempModel(byte[] payload, bool useMiniStream)
        {
            string path = Path.Combine(Path.GetTempPath(), "revitmcp-" + Guid.NewGuid().ToString("N") + ".rvt");
            File.WriteAllBytes(path, BuildCompoundFile("BasicFileInfo", payload, useMiniStream));
            return path;
        }

        private static byte[] BuildCompoundFile(string streamName, byte[] payload, bool useMiniStream)
        {
            // Sector layout: 0 = FAT, 1 = directory, then either mini FAT + mini stream,
            // or the payload itself split across regular sectors.
            int payloadSectors = (payload.Length + SectorSize - 1) / SectorSize;
            int sectorCount = useMiniStream ? 4 : 2 + payloadSectors;
            byte[] file = new byte[SectorSize * (1 + sectorCount)];

            byte[] signature = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
            Array.Copy(signature, file, signature.Length);
            WriteUInt16(file, 0x18, 0x003E);   // minor version
            WriteUInt16(file, 0x1A, 0x0003);   // major version
            WriteUInt16(file, 0x1C, 0xFFFE);   // byte order
            WriteUInt16(file, 0x1E, 9);        // 512-byte sectors
            WriteUInt16(file, 0x20, 6);        // 64-byte mini sectors
            WriteInt32(file, 0x2C, 1);         // one FAT sector
            WriteInt32(file, 0x30, 1);         // directory starts at sector 1
            WriteInt32(file, 0x38, 4096);      // mini stream cutoff
            WriteInt32(file, 0x3C, useMiniStream ? 2 : -2);
            WriteInt32(file, 0x40, useMiniStream ? 1 : 0);
            WriteInt32(file, 0x44, -2);        // no DIFAT sectors
            WriteInt32(file, 0x48, 0);

            for (int i = 0; i < 109; i++)
            {
                WriteInt32(file, 0x4C + (i * 4), i == 0 ? 0 : -1);
            }

            int fatOffset = SectorOffset(0);
            WriteInt32(file, fatOffset, unchecked((int)0xFFFFFFFD)); // the FAT itself
            for (int i = 1; i < 128; i++)
            {
                WriteInt32(file, fatOffset + (i * 4), -1);
            }

            int directoryOffset = SectorOffset(1);
            byte[] directory = new byte[SectorSize];

            int streamStart = useMiniStream ? 0 : 2;
            int streamSize = payload.Length;
            WriteDirectoryEntry(directory, 0, "Root Entry", 5, useMiniStream ? 3 : -2, useMiniStream ? SectorSize : 0);
            WriteDirectoryEntry(directory, 1, streamName, 2, streamStart, streamSize);
            Array.Copy(directory, 0, file, directoryOffset, directory.Length);

            if (useMiniStream)
            {
                int miniFatOffset = SectorOffset(2);
                int miniSectors = (payload.Length + MiniSectorSize - 1) / MiniSectorSize;
                for (int i = 0; i < 128; i++)
                {
                    WriteInt32(file, miniFatOffset + (i * 4), -1);
                }

                for (int i = 0; i < miniSectors; i++)
                {
                    WriteInt32(file, miniFatOffset + (i * 4), i == miniSectors - 1 ? -2 : i + 1);
                }

                Array.Copy(payload, 0, file, SectorOffset(3), payload.Length);
            }
            else
            {
                WriteInt32(file, fatOffset + (1 * 4), -2); // directory chain
                for (int i = 0; i < payloadSectors; i++)
                {
                    int sector = 2 + i;
                    WriteInt32(file, fatOffset + (sector * 4), i == payloadSectors - 1 ? -2 : sector + 1);
                    Array.Copy(payload, i * SectorSize, file, SectorOffset(sector), Math.Min(SectorSize, payload.Length - (i * SectorSize)));
                }
            }

            return file;
        }

        private static void WriteDirectoryEntry(byte[] directory, int index, string name, byte type, int startSector, int size)
        {
            int offset = index * 128;
            byte[] nameBytes = Encoding.Unicode.GetBytes(name);
            Array.Copy(nameBytes, 0, directory, offset, nameBytes.Length);
            WriteUInt16(directory, offset + 0x40, (ushort)(nameBytes.Length + 2));
            directory[offset + 0x42] = type;
            directory[offset + 0x43] = 1;               // black
            WriteInt32(directory, offset + 0x44, -1);   // left sibling
            WriteInt32(directory, offset + 0x48, -1);   // right sibling
            WriteInt32(directory, offset + 0x4C, -1);   // child
            WriteInt32(directory, offset + 0x74, startSector);
            WriteInt32(directory, offset + 0x78, size);
        }

        private static int SectorOffset(int sector) => SectorSize * (sector + 1);

        private static void WriteInt32(byte[] buffer, int offset, int value) =>
            BitConverter.GetBytes(value).CopyTo(buffer, offset);

        private static void WriteUInt16(byte[] buffer, int offset, ushort value) =>
            BitConverter.GetBytes(value).CopyTo(buffer, offset);
    }
}
