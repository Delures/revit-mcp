using System.Collections.Generic;

namespace RevitMCP.Shared.Commands
{
    /// <summary>
    /// Sidecar map written next to an exported DXF (<c>&lt;name&gt;.elements.json</c>) that links every
    /// DXF entity to the Revit element that produced it. Revit embeds these ids natively in the DXF as
    /// XDATA under the registered application id "REVIT"; this map is the parsed, ready-to-use form so
    /// an agent does not have to parse raw DXF group codes itself.
    /// </summary>
    public class DxfElementMap
    {
        /// <summary>Schema identifier, so consumers can detect the format version.</summary>
        public string Format { get; set; } = "revit-mcp-dxf-element-map/1";

        /// <summary>Self-contained instructions for an agent reading this file with no other context.</summary>
        public string HowTo { get; set; } = string.Empty;

        public long ViewId { get; set; }
        public string ViewName { get; set; } = string.Empty;

        /// <summary>File name of the DXF this map describes (same folder).</summary>
        public string DxfFile { get; set; } = string.Empty;

        /// <summary>
        /// View-UV coordinates (mm) of the DXF origin (0,0). DXF X/Y are world/project mm; convert to the
        /// view UV frame used by cropUvMm / manage_dimensions via U = X + u, V = Y + v.
        /// </summary>
        public UvPointMm? DxfOriginUvMm { get; set; }

        /// <summary>Meaning of the numeric flags in Revit's native "REVIT" XDATA, for re-parsing the raw DXF.</summary>
        public Dictionary<string, string> XdataFlags { get; set; } = new Dictionary<string, string>
        {
            ["1"] = "elementId — Revit ElementId of the element/instance (primary key for Revit lookup)",
            ["5"] = "typeId — ElementId of the element's type / FamilySymbol",
            ["2"] = "categoryId — category id; negative values are BuiltInCategory enum members",
            ["3"] = "annotationElementId — ElementId owning annotation geometry (lines/text inside blocks)"
        };

        /// <summary>Total number of DXF entities described (including any without a Revit id).</summary>
        public int EntityCount { get; set; }

        /// <summary>Number of distinct Revit elements referenced by <see cref="Entities"/>.</summary>
        public int ElementCount { get; set; }

        public List<DxfEntityMapping> Entities { get; set; } = new List<DxfEntityMapping>();
    }

    /// <summary>One DXF entity and the Revit ids Revit attached to it via "REVIT" XDATA.</summary>
    public class DxfEntityMapping
    {
        /// <summary>DXF entity handle (group code 5) — unique key of the entity inside the .dxf.</summary>
        public string Handle { get; set; } = string.Empty;

        /// <summary>DXF entity type (LINE, LWPOLYLINE, ARC, CIRCLE, MTEXT, INSERT, HATCH, …).</summary>
        public string Type { get; set; } = string.Empty;

        /// <summary>DXF layer name (group code 8).</summary>
        public string Layer { get; set; } = string.Empty;

        /// <summary>Revit ElementId of the element that produced this entity (XDATA flag 1). Null if absent.</summary>
        public long? ElementId { get; set; }

        /// <summary>ElementId of the element's type / FamilySymbol (XDATA flag 5).</summary>
        public long? TypeId { get; set; }

        /// <summary>Category id (XDATA flag 2); negative = BuiltInCategory.</summary>
        public long? CategoryId { get; set; }

        /// <summary>ElementId owning annotation geometry (XDATA flag 3), when present.</summary>
        public long? AnnotationElementId { get; set; }

        /// <summary>For INSERT entities: the block name, which itself embeds a Revit id.</summary>
        public string? BlockName { get; set; }
    }
}
