using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Scripting
{
    /// <summary>
    /// One element touched by a dry run. The document is rolled back, so this record is the only
    /// evidence of what the script would have changed. Added and deleted elements are found by
    /// diffing element ids; modified ones are the ids the script reported through
    /// <c>AddAffectedElements</c> (a full geometry diff is not available in every Revit version).
    /// </summary>
    public class ScriptChangeRecord
    {
        [JsonPropertyName("elementId")]
        public long ElementId { get; set; }

        /// <summary>'added', 'modified' or 'deleted'.</summary>
        [JsonPropertyName("change")]
        public string Change { get; set; } = "modified";

        [JsonPropertyName("elementClass")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ElementClass { get; set; }

        [JsonPropertyName("name")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }

        [JsonPropertyName("category")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Category { get; set; }
    }

    /// <summary>
    /// Before/after measurement around a dry run. Numeric keys (elementCount, formVolume,
    /// pathLength) use before/after/delta; family parameters use beforeText/afterText because a
    /// parameter can be a string. Only parameters that changed are reported.
    /// </summary>
    public class ScriptMeasurement
    {
        [JsonPropertyName("key")]
        public string Key { get; set; } = string.Empty;

        [JsonPropertyName("unit")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Unit { get; set; }

        [JsonPropertyName("before")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? Before { get; set; }

        [JsonPropertyName("after")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? After { get; set; }

        [JsonPropertyName("delta")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? Delta { get; set; }

        [JsonPropertyName("beforeText")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BeforeText { get; set; }

        [JsonPropertyName("afterText")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AfterText { get; set; }

        [JsonPropertyName("changed")]
        public bool Changed { get; set; }
    }
}
