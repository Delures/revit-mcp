using System;
using System.IO;
using System.Text.Json;
using RevitMCP.Shared.Commands;
using Xunit;

namespace RevitMCP.Tests
{
    /// <summary>
    /// Tests for the DXF -> Revit element map sidecar: parsing Revit's native "REVIT" XDATA and the
    /// result DTO fields. Pure logic, no Revit API needed.
    /// </summary>
    public class DxfElementMapTests
    {
        // Minimal DXF mirroring Revit's real output: a BLOCKS section (must be ignored) and an ENTITIES
        // section with an INSERT (flags 1/5/2 + block name), an MTEXT and LINE for one level (element 339),
        // and a HATCH that carries no REVIT XDATA.
        private const string SampleDxf = """
            0
            SECTION
            2
            BLOCKS
            0
            LINE
            5
            AA
            8
            0
            1001
            REVIT
            1002
            {
            1070
            3
            1000
            999
            1002
            }
            0
            ENDSEC
            0
            SECTION
            2
            ENTITIES
            0
            INSERT
            5
            99
            8
            S-COLS
            2
            ColumnBlock-123
            1001
            REVIT
            1002
            {
            1070
            1
            1000
            2999317
            1002
            }
            1002
            {
            1070
            5
            1000
            816889
            1002
            }
            1002
            {
            1070
            2
            1000
            -2001330
            1002
            }
            0
            MTEXT
            5
            A6
            8
            A-FLOR-LEVL
            1
            +0,000
            1001
            REVIT
            1002
            {
            1070
            1
            1000
            339
            1002
            }
            1002
            {
            1070
            5
            1000
            114942
            1002
            }
            1002
            {
            1070
            2
            1000
            -2006020
            1002
            }
            0
            LINE
            5
            AE
            8
            A-FLOR-LEVL
            1001
            REVIT
            1002
            {
            1070
            1
            1000
            339
            1002
            }
            0
            HATCH
            5
            B1
            8
            A-FLOR
            0
            ENDSEC
            0
            EOF
            """;

        [Fact]
        public void ParseEntities_ExtractsRevitXdataIds_AndSkipsBlocksSection()
        {
            var entities = DxfElementMapReader.ParseEntities(SampleDxf);

            // Only the 4 ENTITIES-section entities; the BLOCKS LINE (handle AA) is excluded.
            Assert.Equal(4, entities.Count);
            Assert.DoesNotContain(entities, e => e.Handle == "AA");

            var insert = entities[0];
            Assert.Equal("INSERT", insert.Type);
            Assert.Equal("99", insert.Handle);
            Assert.Equal("S-COLS", insert.Layer);
            Assert.Equal("ColumnBlock-123", insert.BlockName);
            Assert.Equal(2999317, insert.ElementId);
            Assert.Equal(816889, insert.TypeId);
            Assert.Equal(-2001330, insert.CategoryId);

            var mtext = entities[1];
            Assert.Equal("MTEXT", mtext.Type);
            Assert.Equal(339, mtext.ElementId);
            Assert.Equal(114942, mtext.TypeId);
            Assert.Equal(-2006020, mtext.CategoryId);

            var line = entities[2];
            Assert.Equal("LINE", line.Type);
            Assert.Equal(339, line.ElementId);
            Assert.Null(line.TypeId);
            Assert.Null(line.CategoryId);

            var hatch = entities[3];
            Assert.Equal("HATCH", hatch.Type);
            Assert.Null(hatch.ElementId);
        }

        [Fact]
        public void ParseEntities_EmptyOrNoEntities_ReturnsEmpty()
        {
            Assert.Empty(DxfElementMapReader.ParseEntities(string.Empty));
            Assert.Empty(DxfElementMapReader.ParseEntities("0\nSECTION\n2\nHEADER\n0\nENDSEC\n0\nEOF\n"));
        }

        [Fact]
        public void Build_CountsEntitiesAndDistinctElements()
        {
            string dir = Path.Combine(Path.GetTempPath(), "RevitMCP_DxfMapTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string dxfPath = Path.Combine(dir, "view.dxf");
            try
            {
                File.WriteAllText(dxfPath, SampleDxf);
                var map = DxfElementMapReader.Build(dxfPath, 2999326, "Сечение 0", new UvPointMm(2000, 500));

                Assert.Equal(4, map.EntityCount);
                Assert.Equal(2, map.ElementCount); // 2999317 and 339
                Assert.Equal(2999326, map.ViewId);
                Assert.Equal("view.dxf", map.DxfFile);
                Assert.Equal(2000, map.DxfOriginUvMm!.U);
                Assert.Equal(500, map.DxfOriginUvMm.V);
                Assert.False(string.IsNullOrWhiteSpace(map.HowTo));
                Assert.Contains("elementId", map.XdataFlags["1"]);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void WriteSidecar_ProducesReadableCamelCaseJson_NextToDxf()
        {
            string dir = Path.Combine(Path.GetTempPath(), "RevitMCP_DxfMapTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string dxfPath = Path.Combine(dir, "view.dxf");
            try
            {
                File.WriteAllText(dxfPath, SampleDxf);
                var map = DxfElementMapReader.Build(dxfPath, 1, "V", new UvPointMm(0, 0));
                string mapPath = DxfElementMapReader.WriteSidecar(dxfPath, map);

                Assert.Equal(Path.Combine(dir, "view.elements.json"), mapPath);
                Assert.True(File.Exists(mapPath));

                string json = File.ReadAllText(mapPath);
                Assert.Contains("\"elementId\"", json);   // camelCase
                Assert.Contains("\"howTo\"", json);
                Assert.DoesNotContain("\"annotationElementId\": null", json); // nulls omitted

                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var roundTrip = JsonSerializer.Deserialize<DxfElementMap>(json, options);
                Assert.NotNull(roundTrip);
                Assert.Equal(4, roundTrip!.EntityCount);
                Assert.Equal(2, roundTrip.ElementCount);
                Assert.Equal(2999317, roundTrip.Entities[0].ElementId);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void ExportViewDxfResult_ElementMapFields_CamelCaseRoundtrip()
        {
            var options = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true
            };
            var result = new ExportViewDxfResult
            {
                ViewId = 2999326,
                ViewName = "Сечение 0",
                SavedPath = @"C:\Temp\view.dxf",
                DxfOriginUvMm = new UvPointMm(2000, 500),
                ElementMapPath = @"C:\Temp\view.elements.json",
                EntityCount = 11,
                ElementCount = 3
            };

            string json = JsonSerializer.Serialize(result, options);
            Assert.Contains("\"elementMapPath\"", json);
            Assert.Contains("\"entityCount\"", json);
            Assert.Contains("\"elementCount\"", json);

            var back = JsonSerializer.Deserialize<ExportViewDxfResult>(json, options);
            Assert.NotNull(back);
            Assert.Equal(@"C:\Temp\view.elements.json", back!.ElementMapPath);
            Assert.Equal(11, back.EntityCount);
            Assert.Equal(3, back.ElementCount);
            Assert.Equal(2000, back.DxfOriginUvMm!.U);
        }
    }
}
