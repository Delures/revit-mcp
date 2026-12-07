using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Commands
{
    /// <summary>
    /// Read-only structured snapshot of the active family document (family editor).
    /// Replaces hand-written execute_csharp dump scripts: parameters, types, dimensions with
    /// resolved references, reference planes/points, curve elements and forms in one call.
    /// </summary>
    public class InspectFamilyRequest : IAgentAction
    {
        /// <summary>
        /// Sections to collect. Empty/null means every section.
        /// </summary>
        [JsonPropertyName("sections")]
        public List<string>? Sections { get; set; }

        /// <summary>
        /// Optional element id filter applied to every collection section.
        /// </summary>
        [JsonPropertyName("elementIds")]
        public List<long>? ElementIds { get; set; }

        [JsonPropertyName("limit")]
        public int Limit { get; set; } = 500;

        [JsonPropertyName("offset")]
        public int Offset { get; set; } = 0;

        /// <summary>
        /// Include parameter values for the current family type (default true).
        /// </summary>
        [JsonPropertyName("includeTypeValues")]
        public bool IncludeTypeValues { get; set; } = true;

        [JsonPropertyName("actionSummary")]
        public string? ActionSummary { get; set; }

        [JsonPropertyName("agentName")]
        public string? AgentName { get; set; }
    }

    public class InspectFamilyResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; } = true;

        [JsonPropertyName("message")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Message { get; set; }

        [JsonPropertyName("document")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FamilyDocumentInfo? Document { get; set; }

        [JsonPropertyName("parameters")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<FamilyParameterInfo>? Parameters { get; set; }

        [JsonPropertyName("types")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<FamilyTypeInfo>? Types { get; set; }

        [JsonPropertyName("dimensions")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<FamilyDimensionInfo>? Dimensions { get; set; }

        [JsonPropertyName("refPlanes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<FamilyRefPlaneInfo>? RefPlanes { get; set; }

        [JsonPropertyName("refPoints")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<FamilyRefPointInfo>? RefPoints { get; set; }

        [JsonPropertyName("curveElements")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<FamilyCurveElementInfo>? CurveElements { get; set; }

        [JsonPropertyName("forms")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<FamilyFormInfo>? Forms { get; set; }

        [JsonPropertyName("sections")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Sections { get; set; }

        [JsonPropertyName("counts")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? Counts { get; set; }

        [JsonPropertyName("truncated")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Truncated { get; set; }
    }

    public class FamilyDocumentInfo
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("pathName")]
        public string? PathName { get; set; }

        [JsonPropertyName("isFamily")]
        public bool IsFamily { get; set; }

        [JsonPropertyName("familyName")]
        public string? FamilyName { get; set; }

        [JsonPropertyName("category")]
        public string? Category { get; set; }

        [JsonPropertyName("placementType")]
        public string? PlacementType { get; set; }

        [JsonPropertyName("currentType")]
        public string? CurrentType { get; set; }

        [JsonPropertyName("typeCount")]
        public int TypeCount { get; set; }

        [JsonPropertyName("parameterCount")]
        public int ParameterCount { get; set; }

        [JsonPropertyName("revitVersion")]
        public string? RevitVersion { get; set; }
    }

    public class FamilyParameterInfo
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Localized data type label, e.g. "Length" / "Длина".</summary>
        [JsonPropertyName("dataType")]
        public string? DataType { get; set; }

        /// <summary>Raw data type identifier (ParameterType name / spec TypeId).</summary>
        [JsonPropertyName("dataTypeId")]
        public string? DataTypeId { get; set; }

        [JsonPropertyName("storageType")]
        public string? StorageType { get; set; }

        [JsonPropertyName("instance")]
        public bool Instance { get; set; }

        [JsonPropertyName("reporting")]
        public bool Reporting { get; set; }

        [JsonPropertyName("formula")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Formula { get; set; }

        [JsonPropertyName("group")]
        public string? Group { get; set; }

        [JsonPropertyName("shared")]
        public bool Shared { get; set; }

        [JsonPropertyName("guid")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Guid { get; set; }

        [JsonPropertyName("userModifiable")]
        public bool UserModifiable { get; set; }

        [JsonPropertyName("canAssignFormula")]
        public bool CanAssignFormula { get; set; }

        [JsonPropertyName("determinedByFormula")]
        public bool DeterminedByFormula { get; set; }

        [JsonPropertyName("currentValue")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CurrentValue { get; set; }
    }

    public class FamilyTypeInfo
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("isCurrent")]
        public bool IsCurrent { get; set; }

        [JsonPropertyName("values")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? Values { get; set; }
    }

    public class FamilyDimensionInfo
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("viewId")]
        public long ViewId { get; set; }

        [JsonPropertyName("viewName")]
        public string? ViewName { get; set; }

        /// <summary>Linear, Angular, Radial, Diameter, ArcLength, Spot or Unknown.</summary>
        [JsonPropertyName("shape")]
        public string? Shape { get; set; }

        /// <summary>Revit-formatted value with units, e.g. "17300" or "45.0°".</summary>
        [JsonPropertyName("valueString")]
        public string? ValueString { get; set; }

        /// <summary>Raw internal value (feet for linear dimensions, radians for angular).</summary>
        [JsonPropertyName("valueInternal")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? ValueInternal { get; set; }

        /// <summary>Millimeters for linear-like dimensions; null for angular.</summary>
        [JsonPropertyName("valueMm")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? ValueMm { get; set; }

        /// <summary>Degrees for angular dimensions; null otherwise.</summary>
        [JsonPropertyName("valueDeg")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? ValueDeg { get; set; }

        [JsonPropertyName("segments")]
        public int Segments { get; set; }

        [JsonPropertyName("labelParamName")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LabelParamName { get; set; }

        [JsonPropertyName("labelReporting")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? LabelReporting { get; set; }

        [JsonPropertyName("labelableHeuristic")]
        public bool LabelableHeuristic { get; set; }

        [JsonPropertyName("references")]
        public List<FamilyDimensionReferenceInfo> References { get; set; } = new List<FamilyDimensionReferenceInfo>();
    }

    public class FamilyDimensionReferenceInfo
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("elementId")]
        public long ElementId { get; set; }

        [JsonPropertyName("elementClass")]
        public string? ElementClass { get; set; }

        [JsonPropertyName("elementName")]
        public string? ElementName { get; set; }

        /// <summary>ElementReferenceType without the REFERENCE_TYPE_ prefix: NONE, LINEAR, SURFACE, ...</summary>
        [JsonPropertyName("refType")]
        public string? RefType { get; set; }

        /// <summary>
        /// True when the reference points at real geometry. A reporting parameter can be used in a
        /// formula only when every reference is geometric (host elements); NONE means it is not.
        /// </summary>
        [JsonPropertyName("isGeometric")]
        public bool IsGeometric { get; set; }

        [JsonPropertyName("isPoint")]
        public bool IsPoint { get; set; }

        [JsonPropertyName("stable")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Stable { get; set; }
    }

    public class FamilyRefPlaneInfo
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("originMm")]
        public double[]? OriginMm { get; set; }

        [JsonPropertyName("direction")]
        public double[]? Direction { get; set; }

        /// <summary>Unit normal of the plane (not converted to millimeters).</summary>
        [JsonPropertyName("normal")]
        public double[]? Normal { get; set; }

        [JsonPropertyName("bubbleEndMm")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double[]? BubbleEndMm { get; set; }

        [JsonPropertyName("freeEndMm")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double[]? FreeEndMm { get; set; }
    }

    public class FamilyRefPointInfo
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("positionMm")]
        public double[]? PositionMm { get; set; }

        /// <summary>AdaptiveComponentFamilyUtils.IsAdaptivePoint - points that drive an adaptive family.</summary>
        [JsonPropertyName("adaptive")]
        public bool Adaptive { get; set; }

        /// <summary>Point the user places in the project (IsAdaptivePlacementPoint).</summary>
        [JsonPropertyName("placementPoint")]
        public bool PlacementPoint { get; set; }

        /// <summary>Shape handle point (IsAdaptiveShapeHandlePoint).</summary>
        [JsonPropertyName("shapeHandle")]
        public bool ShapeHandle { get; set; }

        [JsonPropertyName("visible")]
        public bool Visible { get; set; }
    }

    public class FamilyCurveElementInfo
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("className")]
        public string? ClassName { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("category")]
        public string? Category { get; set; }

        [JsonPropertyName("isReferenceLine")]
        public bool IsReferenceLine { get; set; }

        /// <summary>ReferencePoint ids this curve is built on (CurveByPoints only).</summary>
        [JsonPropertyName("pointIds")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<long>? PointIds { get; set; }

        [JsonPropertyName("curveType")]
        public string? CurveType { get; set; }

        [JsonPropertyName("lengthMm")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? LengthMm { get; set; }

        [JsonPropertyName("radiusMm")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? RadiusMm { get; set; }

        [JsonPropertyName("startMm")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double[]? StartMm { get; set; }

        [JsonPropertyName("endMm")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double[]? EndMm { get; set; }
    }

    public class FamilyFormInfo
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("isSolid")]
        public bool IsSolid { get; set; }

        [JsonPropertyName("profileCount")]
        public int ProfileCount { get; set; }

        [JsonPropertyName("pathCurveCount")]
        public int PathCurveCount { get; set; }

        [JsonPropertyName("volumeM3")]
        public double VolumeM3 { get; set; }

        [JsonPropertyName("surfaceAreaM2")]
        public double SurfaceAreaM2 { get; set; }
    }
}
