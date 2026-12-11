using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Commands
{
    /// <summary>
    /// Parses the "REVIT" XDATA that Revit natively embeds in an exported DXF and builds the
    /// <see cref="DxfElementMap"/> sidecar. Pure text/JSON logic — no Revit API dependency — so it is
    /// unit-testable and safe to run after the export transaction has been rolled back.
    /// </summary>
    public static class DxfElementMapReader
    {
        private const string RevitAppId = "REVIT";

        /// <summary>
        /// Extracts one <see cref="DxfEntityMapping"/> per entity in the DXF ENTITIES section, reading the
        /// handle (5), type (0), layer (8), INSERT block name (2) and the "REVIT" XDATA id flags.
        /// </summary>
        public static List<DxfEntityMapping> ParseEntities(string dxfText)
        {
            var result = new List<DxfEntityMapping>();
            if (string.IsNullOrEmpty(dxfText)) return result;

            string[] lines = dxfText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            string? section = null;
            bool pendingSectionName = false;
            DxfEntityMapping? current = null;
            bool inRevitXdata = false;
            int flag = 0;

            for (int i = 0; i + 1 < lines.Length; i += 2)
            {
                if (!int.TryParse(lines[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int group))
                {
                    continue;
                }
                string value = lines[i + 1].Trim();

                if (group == 0)
                {
                    if (current != null)
                    {
                        result.Add(current);
                        current = null;
                    }
                    inRevitXdata = false;
                    flag = 0;

                    if (value == "SECTION")
                    {
                        pendingSectionName = true;
                    }
                    else if (value == "ENDSEC")
                    {
                        section = null;
                    }
                    else if (section == "ENTITIES")
                    {
                        current = new DxfEntityMapping { Type = value };
                    }
                    continue;
                }

                if (pendingSectionName && group == 2)
                {
                    section = value;
                    pendingSectionName = false;
                    continue;
                }

                if (current == null) continue;

                switch (group)
                {
                    case 5:
                        if (current.Handle.Length == 0) current.Handle = value;
                        break;
                    case 8:
                        if (current.Layer.Length == 0) current.Layer = value;
                        break;
                    case 2:
                        if (current.Type == "INSERT" && current.BlockName == null) current.BlockName = value;
                        break;
                    case 1001:
                        inRevitXdata = value == RevitAppId;
                        flag = 0;
                        break;
                    case 1070:
                        if (inRevitXdata) int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out flag);
                        break;
                    case 1000:
                        if (inRevitXdata && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long id))
                        {
                            switch (flag)
                            {
                                case 1: current.ElementId = id; break;
                                case 5: current.TypeId = id; break;
                                case 2: current.CategoryId = id; break;
                                case 3: current.AnnotationElementId = id; break;
                            }
                        }
                        break;
                }
            }

            if (current != null) result.Add(current);
            return result;
        }

        /// <summary>Reads the DXF at <paramref name="dxfPath"/> and builds the fully populated sidecar map.</summary>
        public static DxfElementMap Build(string dxfPath, long viewId, string viewName, UvPointMm? dxfOriginUvMm)
        {
            var entities = ParseEntities(File.ReadAllText(dxfPath));
            return new DxfElementMap
            {
                ViewId = viewId,
                ViewName = viewName,
                DxfFile = Path.GetFileName(dxfPath),
                DxfOriginUvMm = dxfOriginUvMm,
                HowTo =
                    "Each entry maps one DXF entity (keyed by its handle, DXF group code 5) to the Revit element that produced it. " +
                    "elementId is the Revit ElementId: pass it to other Revit MCP tools (query_elements, manage_parameters, " +
                    "inspect_element_geometry, manage_dimensions, manage_selection, ...) to inspect, select or modify that element. " +
                    "typeId is the element's type/FamilySymbol ElementId; categoryId is its category (negative = BuiltInCategory). " +
                    "These ids are Revit's native XDATA (application id 'REVIT') embedded in the .dxf itself, so the mapping can also be " +
                    "re-derived by parsing the DXF (see xdataFlags). DXF X/Y are world/project millimeters; to convert a DXF point to the " +
                    "view UV frame used by cropUvMm / manage_dimensions: U = X + dxfOriginUvMm.u, V = Y + dxfOriginUvMm.v.",
                EntityCount = entities.Count,
                ElementCount = entities.Where(e => e.ElementId.HasValue).Select(e => e.ElementId!.Value).Distinct().Count(),
                Entities = entities
            };
        }

        /// <summary>
        /// Writes the map as <c>&lt;dxfFileNameWithoutExtension&gt;.elements.json</c> next to the DXF and returns
        /// its absolute path. UTF-8, indented, camelCase, null fields omitted.
        /// </summary>
        public static string WriteSidecar(string dxfPath, DxfElementMap map)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(dxfPath)) ?? ".";
            string mapPath = Path.Combine(dir, Path.GetFileNameWithoutExtension(dxfPath) + ".elements.json");
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            };
            File.WriteAllText(mapPath, JsonSerializer.Serialize(map, options), new UTF8Encoding(false));
            return Path.GetFullPath(mapPath);
        }
    }
}
