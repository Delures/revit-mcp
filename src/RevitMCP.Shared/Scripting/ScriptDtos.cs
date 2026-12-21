using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Shared.Scripting
{
    public class ExecuteScriptRequest : IAgentTransactionAction
    {
        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;

        /// <summary>
        /// Optional source file path for Roslyn #line mapping and stack traces.
        /// Populated by the CLI layer from scriptPath or after auto-saving inline code.
        /// </summary>
        [JsonPropertyName("scriptPath")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ScriptPath { get; set; }

        [JsonPropertyName("arguments")]
        public Dictionary<string, object>? Arguments { get; set; }

        [JsonPropertyName("actionSummary")]
        public string? ActionSummary { get; set; }

        [JsonPropertyName("agentName")]
        public string? AgentName { get; set; }

        [JsonPropertyName("transactionName")]
        public string? TransactionName { get; set; }

        /// <summary>
        /// Apply the code and roll everything back. Every transaction opened through
        /// <c>context.WithTransaction</c> is undone, and the plugin wraps the whole script in a
        /// transaction group so transactions opened directly in the code are undone too.
        /// The result still reports what would have changed.
        /// </summary>
        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }
    }

    public class WarningRecord
    {
        [JsonPropertyName("severity")]
        public string Severity { get; set; } = "Warning";

        [JsonPropertyName("definitionId")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DefinitionId { get; set; }

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("elementIds")]
        public List<long> ElementIds { get; set; } = new List<long>();

        [JsonPropertyName("actionTaken")]
        public string ActionTaken { get; set; } = "AutoSuppressed";
    }

    public class CapturedDialogRecord
    {
        [JsonPropertyName("dialogId")]
        public string DialogId { get; set; } = string.Empty;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("actionTaken")]
        public string ActionTaken { get; set; } = "ClickedOk";

        [JsonPropertyName("timestamp")]
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    public class ExecuteScriptResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("returnValue")]
        public object? ReturnValue { get; set; }

        [JsonPropertyName("consoleOutput")]
        public string? ConsoleOutput { get; set; }

        [JsonPropertyName("executionTimeMs")]
        public long ExecutionTimeMs { get; set; }

        [JsonPropertyName("errorCode")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("affectedElementIds")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<long>? AffectedElementIds { get; set; }

        [JsonPropertyName("warnings")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<WarningRecord>? Warnings { get; set; }

        [JsonPropertyName("capturedDialogs")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<CapturedDialogRecord>? CapturedDialogs { get; set; }

        /// <summary>True when the call was requested as a dry run and its changes were rolled back.</summary>
        [JsonPropertyName("dryRun")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool DryRun { get; set; }

        /// <summary>
        /// Dry run only: true when the enclosing transaction (or group) was rolled back.
        /// Null when no transaction or group was opened.
        /// </summary>
        [JsonPropertyName("rolledBack")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? RolledBack { get; set; }

        /// <summary>Dry run only: what the script would have added, modified or deleted.</summary>
        [JsonPropertyName("changes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ScriptChangeRecord>? Changes { get; set; }

        /// <summary>Number of changes not listed because the 'changes' list is capped.</summary>
        [JsonPropertyName("changesTruncated")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? ChangesTruncated { get; set; }

        /// <summary>
        /// Dry run only: element count, form volume, path length and the family parameter values
        /// that the script would have changed.
        /// </summary>
        [JsonPropertyName("measurements")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ScriptMeasurement>? Measurements { get; set; }

        /// <summary>
        /// Knowledge envelope for this call: canonical rules, lessons that matched the code or the error,
        /// and a gap template when a failure matched nothing. Filled by the CLI layer, not by the plugin.
        /// </summary>
        [JsonPropertyName("knowledge")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Knowledge.KnowledgeEnvelope? Knowledge { get; set; }

        /// <summary>
        /// Filled by the CLI layer on failure: a deterministic diagnosis, the involved API member
        /// reflected from the running Revit version, and a lesson draft. It never changes the model.
        /// </summary>
        [JsonPropertyName("diagnosis")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ExecutionDiagnosis? Diagnosis { get; set; }

        /// <summary>
        /// Compact trace of calls made through context.Tools / Tools inside the script.
        /// Populated both on success and when a later step fails.
        /// </summary>
        [JsonPropertyName("toolCalls")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ScriptToolCallRecord>? ToolCalls { get; set; }

        /// <summary>
        /// Path to the .cs file on disk that was executed (either the caller's scriptPath
        /// or the auto-saved scratch file in %TEMP%\RevitMCP\scripts). Edit this file and
        /// pass it back via scriptPath to iterate without rewriting the whole script.
        /// </summary>
        [JsonPropertyName("scriptPath")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ScriptPath { get; set; }

        /// <summary>
        /// Images captured by Tools.ExportViewImage calls during script execution.
        /// Emitted by the CLI as native MCP image content blocks, with Base64Data stripped from text JSON.
        /// </summary>
        [JsonPropertyName("images")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ScriptImageRecord>? Images { get; set; }
    }

    public class ScriptToolCallRecord
    {
        [JsonPropertyName("tool")]
        public string Tool { get; set; } = string.Empty;

        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("affectedCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? AffectedCount { get; set; }

        [JsonPropertyName("errorMessage")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ErrorMessage { get; set; }
    }

    public class ScriptImageRecord
    {
        [JsonPropertyName("mimeType")]
        public string MimeType { get; set; } = "image/png";

        [JsonPropertyName("base64Data")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Base64Data { get; set; }

        [JsonPropertyName("viewName")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ViewName { get; set; }

        [JsonPropertyName("width")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Width { get; set; }

        [JsonPropertyName("height")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Height { get; set; }
    }
}
