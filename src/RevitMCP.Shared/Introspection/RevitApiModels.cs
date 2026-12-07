using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Introspection
{
    /// <summary>
    /// Request for a read-only lookup over the Revit API assemblies loaded in the running process.
    /// Queries are API names first ("Wall.Create", "FilteredElementCollector") and task words second.
    /// </summary>
    public class ApiLookupRequest
    {
        [JsonPropertyName("query")]
        public string Query { get; set; } = string.Empty;

        /// <summary>any | type | enum | member | method | property | field | event | constructor</summary>
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = "any";

        [JsonPropertyName("includeInherited")]
        public bool IncludeInherited { get; set; }

        [JsonPropertyName("includeObsolete")]
        public bool IncludeObsolete { get; set; } = true;

        [JsonPropertyName("includeDocs")]
        public bool IncludeDocs { get; set; } = true;

        [JsonPropertyName("limit")]
        public int Limit { get; set; } = 10;

        [JsonPropertyName("offset")]
        public int Offset { get; set; }
    }

    public class ApiLookupResult
    {
        [JsonPropertyName("revitVersion")]
        public string RevitVersion { get; set; } = string.Empty;

        [JsonPropertyName("assemblies")]
        public List<ApiAssemblyInfo> Assemblies { get; set; } = new List<ApiAssemblyInfo>();

        [JsonPropertyName("xmlDocs")]
        public bool XmlDocs { get; set; }

        [JsonPropertyName("matches")]
        public List<ApiEntry> Matches { get; set; } = new List<ApiEntry>();

        [JsonPropertyName("candidates")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ApiCandidate>? Candidates { get; set; }

        [JsonPropertyName("truncated")]
        public bool Truncated { get; set; }

        [JsonPropertyName("elapsedMs")]
        public long ElapsedMs { get; set; }

        [JsonPropertyName("warnings")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Warnings { get; set; }
    }

    public class ApiAssemblyInfo
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get; set; } = string.Empty;

        [JsonPropertyName("xmlDoc")]
        public bool XmlDoc { get; set; }
    }

    public class ApiCandidate
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty;

        [JsonPropertyName("reason")]
        public string Reason { get; set; } = string.Empty;
    }

    public class ApiEntry
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("member")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Member { get; set; }

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty;

        [JsonPropertyName("signature")]
        public string Signature { get; set; } = string.Empty;

        [JsonPropertyName("summary")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Summary { get; set; }

        [JsonPropertyName("remarks")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Remarks { get; set; }

        [JsonPropertyName("parameters")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ApiParameter>? Parameters { get; set; }

        [JsonPropertyName("returns")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Returns { get; set; }

        [JsonPropertyName("exceptions")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ApiExceptionDoc>? Exceptions { get; set; }

        [JsonPropertyName("obsolete")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Obsolete { get; set; }

        [JsonPropertyName("enumValues")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ApiEnumValue>? EnumValues { get; set; }

        [JsonPropertyName("enumValuesTruncated")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool EnumValuesTruncated { get; set; }

        [JsonPropertyName("baseType")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BaseType { get; set; }

        [JsonPropertyName("interfaces")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Interfaces { get; set; }

        [JsonPropertyName("documented")]
        public bool Documented { get; set; }

        [JsonPropertyName("inherited")]
        public bool Inherited { get; set; }
    }

    public class ApiParameter
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Description { get; set; }

        [JsonPropertyName("optional")]
        public bool Optional { get; set; }

        [JsonPropertyName("default")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Default { get; set; }

        [JsonPropertyName("params")]
        public bool Params { get; set; }

        [JsonPropertyName("out")]
        public bool Out { get; set; }

        [JsonPropertyName("ref")]
        public bool Ref { get; set; }
    }

    public class ApiExceptionDoc
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("when")]
        public string When { get; set; } = string.Empty;
    }

    public class ApiEnumValue
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("value")]
        public string Value { get; set; } = string.Empty;
    }
}
