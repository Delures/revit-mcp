using System.Collections.Generic;
using System.Text.Json.Serialization;
using RevitMCP.Shared.Introspection;

namespace RevitMCP.Shared.Scripting
{
    /// <summary>
    /// Deterministic post-mortem of a failed execute_csharp call: what failed, which API member
    /// was involved, what the running Revit version documents about it, and a lesson draft.
    /// The draft is never written automatically; the agent decides after the fix works.
    /// </summary>
    public class ExecutionDiagnosis
    {
        [JsonPropertyName("errorClass")]
        public string ErrorClass { get; set; } = "runtime";

        [JsonPropertyName("apiMember")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ApiMember { get; set; }

        [JsonPropertyName("apiSignature")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ApiSignature { get; set; }

        [JsonPropertyName("apiSummary")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ApiSummary { get; set; }

        [JsonPropertyName("documentedExceptions")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ApiExceptionDoc>? DocumentedExceptions { get; set; }

        [JsonPropertyName("hints")]
        public List<string> Hints { get; set; } = new List<string>();

        [JsonPropertyName("suggestions")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ApiCandidate>? Suggestions { get; set; }

        [JsonPropertyName("draftLesson")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DiagnosisLessonDraft? DraftLesson { get; set; }

        [JsonPropertyName("lookupAvailable")]
        public bool LookupAvailable { get; set; }

        [JsonPropertyName("revitVersion")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RevitVersion { get; set; }
    }

    public class DiagnosisLessonDraft
    {
        [JsonPropertyName("topic")]
        public string Topic { get; set; } = string.Empty;

        [JsonPropertyName("appliesWhen")]
        public List<string> AppliesWhen { get; set; } = new List<string>();

        [JsonPropertyName("symptoms")]
        public List<string> Symptoms { get; set; } = new List<string>();

        [JsonPropertyName("cause")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Cause { get; set; }

        [JsonPropertyName("rule")]
        public string Rule { get; set; } = string.Empty;
    }
}
