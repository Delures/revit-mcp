using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Activity
{
    public static class ActivityStatuses
    {
        public const string Running = "Running";
        public const string Success = "Success";
        public const string Error = "Error";
    }

    public sealed class ActivityDocumentRef
    {
        [JsonPropertyName("documentKey")]
        public string? DocumentKey { get; set; }

        [JsonPropertyName("documentTitle")]
        public string? DocumentTitle { get; set; }
    }

    public sealed class ActivityEvent
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        [JsonPropertyName("timestampUtc")]
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

        [JsonPropertyName("processId")]
        public int? ProcessId { get; set; }

        [JsonPropertyName("revitVersion")]
        public string? RevitVersion { get; set; }

        [JsonPropertyName("documentKey")]
        public string? DocumentKey { get; set; }

        [JsonPropertyName("documentTitle")]
        public string? DocumentTitle { get; set; }

        [JsonPropertyName("affectedDocuments")]
        public List<ActivityDocumentRef>? AffectedDocuments { get; set; }

        [JsonPropertyName("agentName")]
        public string AgentName { get; set; } = "Agent";

        [JsonPropertyName("toolName")]
        public string? ToolName { get; set; }

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = ActivityStatuses.Success;

        [JsonPropertyName("durationMs")]
        public long? DurationMs { get; set; }

        [JsonPropertyName("progress")]
        public double? Progress { get; set; }

        [JsonPropertyName("progressText")]
        public string? ProgressText { get; set; }

        [JsonPropertyName("affectedElementIds")]
        public List<long>? AffectedElementIds { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }
    }
}
