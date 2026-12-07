using System.Collections.Generic;
using System.Text.Json.Serialization;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Shared.Commands
{
    /// <summary>
    /// Batch editing of family document parameters (Family Editor).
    /// Every action accepts a list of items and runs them in one transaction with optional rollback,
    /// so a bulk rename/retype/port is one call instead of one call per parameter.
    /// </summary>
    public class FamilyParametersRequest : IAgentTransactionAction
    {
        /// <summary>list | add | remove | update | rename | set_formula</summary>
        [JsonPropertyName("action")]
        public string Action { get; set; } = "list";

        [JsonPropertyName("items")]
        public List<FamilyParameterEditItem>? Items { get; set; }

        /// <summary>Optional name filter for the 'list' action (case-insensitive exact match).</summary>
        [JsonPropertyName("names")]
        public List<string>? Names { get; set; }

        /// <summary>Return the accepted 'dataType' names for this Revit version ('list' action only).</summary>
        [JsonPropertyName("includeDataTypes")]
        public bool IncludeDataTypes { get; set; }

        /// <summary>rollback (default) rolls everything back on the first failure; continue keeps successful items.</summary>
        [JsonPropertyName("onError")]
        public string? OnError { get; set; }

        /// <summary>Apply and roll back: validates the whole batch against Revit without changing the family.</summary>
        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("actionSummary")]
        public string? ActionSummary { get; set; }

        [JsonPropertyName("agentName")]
        public string? AgentName { get; set; }

        [JsonPropertyName("transactionName")]
        public string? TransactionName { get; set; }

        /// <summary>'copy' only: where the parameters come from and how they are filtered.</summary>
        [JsonPropertyName("copy")]
        public FamilyParameterCopyRequest? Copy { get; set; }
    }

    public class FamilyParameterCopyRequest
    {
        /// <summary>Source family: an open document or a saved .rfa file.</summary>
        [JsonPropertyName("from")]
        public FamilyCopySource? From { get; set; }

        /// <summary>
        /// How to detect that a parameter already exists in the destination:
        /// 'guid' (default; shared parameters by GUID, regular ones by name) or 'name'.
        /// </summary>
        [JsonPropertyName("matchBy")]
        public string? MatchBy { get; set; }

        /// <summary>Copy only these names; empty or omitted copies everything. Supports * and ? wildcards.</summary>
        [JsonPropertyName("include")]
        public List<string>? Include { get; set; }

        /// <summary>Never copy these names. Supports * and ? wildcards; wins over 'include'.</summary>
        [JsonPropertyName("exclude")]
        public List<string>? Exclude { get; set; }

        /// <summary>Copy formulas too (default true). A formula that cannot be applied leaves the parameter copied with a warning.</summary>
        [JsonPropertyName("includeFormulas")]
        public bool IncludeFormulas { get; set; } = true;
    }

    public class FamilyCopySource
    {
        /// <summary>Absolute or relative path to a saved .rfa. Opened for reading and closed afterwards.</summary>
        [JsonPropertyName("path")]
        public string? Path { get; set; }

        /// <summary>Title or path of an already open family document.</summary>
        [JsonPropertyName("document")]
        public string? Document { get; set; }

        /// <summary>Not supported: the tool runs inside one Revit process. Use 'path' or 'document'.</summary>
        [JsonPropertyName("processId")]
        public int? ProcessId { get; set; }
    }

    public class FamilyParameterEditItem
    {
        /// <summary>Existing parameter name (add/update/rename/remove) or new name (add).</summary>
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        /// <summary>Existing parameter id; alternative to 'name'.</summary>
        [JsonPropertyName("id")]
        public long? Id { get; set; }

        [JsonPropertyName("newName")]
        public string? NewName { get; set; }

        /// <summary>
        /// Data type for 'add': 'Length', 'Area', 'Angle', 'Text', 'YesNo', 'Number', ... Localized
        /// labels and spec TypeIds are accepted too (resolved against the running Revit assembly).
        /// </summary>
        [JsonPropertyName("dataType")]
        public string? DataType { get; set; }

        [JsonPropertyName("instance")]
        public bool? Instance { get; set; }

        /// <summary>Parameter group for 'add' (e.g. 'Data', 'Geometry', 'PG_GEOMETRY'). Default: Data.</summary>
        [JsonPropertyName("group")]
        public string? Group { get; set; }

        /// <summary>Add as a shared parameter loaded from the project shared parameter file.</summary>
        [JsonPropertyName("shared")]
        public FamilySharedParameterSpec? Shared { get; set; }

        /// <summary>Value for the current family type (number, bool, string).</summary>
        [JsonPropertyName("value")]
        public object? Value { get; set; }

        /// <summary>Unit for double values: mm, cm, m, m2, m3, deg. Without a unit the value is in internal units.</summary>
        [JsonPropertyName("unit")]
        public string? Unit { get; set; }

        /// <summary>'set_formula' only: the formula. An empty string clears the formula.</summary>
        [JsonPropertyName("formula")]
        public string? Formula { get; set; }

        /// <summary>Per-type values: { "Type name": value }.</summary>
        [JsonPropertyName("values")]
        public Dictionary<string, object?>? Values { get; set; }

        /// <summary>
        /// 'remove' only: remove even when formulas or dimensions depend on the parameter.
        /// Revit drops dependent formulas automatically; dependent dimension labels are unbound.
        /// </summary>
        [JsonPropertyName("force")]
        public bool? Force { get; set; }
    }

    public class FamilySharedParameterSpec
    {
        [JsonPropertyName("guid")]
        public string? Guid { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    public class FamilyParametersResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; } = true;

        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("totalApplied")]
        public int TotalApplied { get; set; }

        [JsonPropertyName("totalFailed")]
        public int TotalFailed { get; set; }

        [JsonPropertyName("totalSkipped")]
        public int TotalSkipped { get; set; }

        [JsonPropertyName("items")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<FamilyParameterEditResult>? Items { get; set; }

        /// <summary>Parameter snapshot for the 'list' action.</summary>
        [JsonPropertyName("parameters")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<FamilyParameterInfo>? Parameters { get; set; }

        /// <summary>Accepted 'dataType' aliases resolved from the running Revit assembly.</summary>
        [JsonPropertyName("availableDataTypes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? AvailableDataTypes { get; set; }

        [JsonPropertyName("warnings")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<WarningRecord>? Warnings { get; set; }

        /// <summary>'copy' only: the resolved source family (path or document title).</summary>
        [JsonPropertyName("source")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Source { get; set; }

        [JsonPropertyName("errorMessage")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ErrorMessage { get; set; }
    }

    public class FamilyParameterEditResult
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        /// <summary>applied | would_apply | rolled_back | failed | skipped | blocked | not_found | not_processed</summary>
        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("parameterId")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? ParameterId { get; set; }

        [JsonPropertyName("dataType")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DataType { get; set; }

        /// <summary>Formula applied (or the current formula for a blocked set_formula).</summary>
        [JsonPropertyName("formula")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Formula { get; set; }

        /// <summary>Dimension the formula evaluates to, when the analyzer could determine it.</summary>
        [JsonPropertyName("formulaType")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? FormulaType { get; set; }

        [JsonPropertyName("message")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Message { get; set; }

        /// <summary>Formulas or dimensions that reference the parameter and block removal.</summary>
        [JsonPropertyName("dependencies")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Dependencies { get; set; }

        /// <summary>Non-fatal problems (e.g. the parameter was added but its value could not be set).</summary>
        [JsonPropertyName("warnings")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Warnings { get; set; }
    }
}
