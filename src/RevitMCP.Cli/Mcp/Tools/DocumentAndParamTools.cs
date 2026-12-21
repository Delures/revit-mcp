using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class ManageParametersTool : IMcpTool
    {
        public string Name => "manage_parameters";
        public string Description => "Batch read or write INSTANCE parameters on project elements (walls, floors, beams, columns, family instances, rooms, ...) by name, BuiltInParameter, or GUID, with automatic metric/SI unit conversion (e.g. mm, m, m2, degrees). Operates on elements in the active document, not on family type definitions. To add/update/rename/remove parameters or formulas inside a FAMILY (shared parameters, per-type values, family types), use family_parameters instead.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary of parameter modification in user's language for the Revit activity pane (e.g. 'Setting concrete cover parameters')."
                },
                transactionName = new
                {
                    type = "string",
                    description = "Short human-readable transaction name in user's language for Revit Undo (e.g. 'Set Parameters', 'Parameter ändern')."
                },
                action = new
                {
                    type = "string",
                    description = "'get' to read parameters, 'set' to modify parameters (default 'get').",
                    @enum = new[] { "get", "set" }
                },
                elementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "Array of element IDs."
                },
                parameters = new
                {
                    type = "array",
                    description = "Array of parameter specs: { name?: string, builtInName?: string, guid?: string, value?: any, unit?: string }.",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            name = new { type = "string", description = "Parameter name (e.g. 'Mark', 'Comments', 'Base Level')." },
                            builtInName = new { type = "string", description = "BuiltInParameter name (e.g. 'ALL_MODEL_MARK', 'WALL_USER_HEIGHT_PARAM')." },
                            guid = new { type = "string", description = "Shared parameter GUID." },
                            value = new { description = "Value to set (string, number, boolean, elementId)." },
                            unit = new { type = "string", description = "User unit for automatic conversion (e.g. 'mm', 'm', 'm2', 'm3', 'degrees')." }
                        }
                    }
                }
            },
            required = new[] { "elementIds" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ManageParametersRequest>(json, context.JsonOptions) ?? new ManageParametersRequest();
            var result = await client.ManageParametersAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }

    public class ManageDocumentsTool : IMcpTool
    {
        public string Name => "manage_documents";
        public string Description =>
            "Manage Revit documents, including creating the first one when no document is open: list, open .rvt/.rfa files, create a new_project or new_family, " +
            "edit_family (open a loadable family from a project in the Family Editor UI via a scratch .rfa copy or in-memory with activate=false), " +
            "activate an already-open document, save, save_as, close, or synchronize with central. " +
            "Use documentTitle to target a non-active document; open with activate=true to bring the opened document to the foreground. " +
            "Before 'open', call inspect_model_file: it checks the saved release (opening an older model is refused unless allowUpgrade=true — upgrading is a last resort requiring explicit user consent) " +
            "and worksharingRole ('non_workshared', 'central', 'local'). " +
            "For a workshared CENTRAL model, pass createLocal=true (with optional localPath) to create and open a local copy, or detachMode ('preserve_worksets'/'discard_worksets') for an isolated detached copy; " +
            "direct opening of a central model is refused by default unless allowDirectCentralOpen=true. " +
            "In a workshared local copy, 'save' saves only the local file, while 'sync_with_central' pushes changes to central and relinquishes worksets (call 'sync_with_central' only when the user asks).";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary of document operation in user's language for the Revit activity pane (e.g. 'Opening project model')."
                },
                action = new
                {
                    type = "string",
                    description = "Action to perform: 'list', 'open', 'new_project', 'new_family', 'edit_family', 'activate', 'save', 'save_as', 'close', 'sync_with_central'.",
                    @enum = new[] { "list", "open", "new_project", "new_family", "edit_family", "activate", "save", "save_as", "close", "sync_with_central" }
                },
                filePath = new
                {
                    type = "string",
                    description = "File path for 'open' or 'save_as'; also a target selector for 'activate' (path of an already-open document)."
                },
                documentTitle = new
                {
                    type = "string",
                    description = "Target an already-open document by title for 'activate', 'save', 'save_as', 'close', 'sync_with_central', or source project for 'edit_family'. Default: the active document."
                },
                familyName = new
                {
                    type = "string",
                    description = "For 'edit_family': loadable family name in the source project (case-insensitive)."
                },
                familyId = new
                {
                    type = "integer",
                    description = "For 'edit_family': optional Family, FamilySymbol, or FamilyInstance element ID in the source project."
                },
                templatePath = new
                {
                    type = "string",
                    description = "Template for 'new_project' (.rte) or 'new_family' (.rft). Optional: new_project uses the Revit default project template (or a metric/imperial blank project), new_family auto-selects a generic template from Application.FamilyTemplatePath."
                },
                savePath = new
                {
                    type = "string",
                    description = "Destination for a document created by 'new_project'/'new_family' or scratch copy of 'edit_family'. Optional: a timestamped file in %LocalAppData%\\RevitMCP\\scratch is used."
                },
                units = new
                {
                    type = "string",
                    description = "Unit system for 'new_project' when no template is available: 'metric' (default) or 'imperial'.",
                    @enum = new[] { "metric", "imperial" }
                },
                save = new
                {
                    type = "boolean",
                    description = "Whether to save changes before closing (for 'close'). Default false."
                },
                comment = new
                {
                    type = "string",
                    description = "Sync comment for 'sync_with_central'."
                },
                showUi = new
                {
                    type = "boolean",
                    description = "Whether to open the document in the Revit UI and activate it (default true). Prefer 'activate' to control activation explicitly."
                },
                activate = new
                {
                    type = "boolean",
                    description = "For 'open', 'new_project'/'new_family', and 'edit_family': bring the document to the foreground in the Revit UI. Default follows showUi (true). When false on 'edit_family', keeps the family open in memory with zero disk writes (use context.UseDocument(doc) in execute_csharp)."
                },
                detachMode = new
                {
                    type = "string",
                    description = "Detach-from-central option for 'open': 'none' (default), 'preserve_worksets' (DetachAndPreserveWorksets), 'discard_worksets' (DetachAndDiscardWorksets). Cannot be combined with createLocal=true.",
                    @enum = new[] { "none", "preserve_worksets", "discard_worksets" }
                },
                createLocal = new
                {
                    type = "boolean",
                    description = "For 'open' on a workshared central model: create a new local copy via WorksharingUtils.CreateNewLocal and open that local copy (default false). Supports both local 'save' and 'sync_with_central'. Cannot be combined with detachMode."
                },
                localPath = new
                {
                    type = "string",
                    description = "Optional destination .rvt file path when createLocal=true. If omitted, a non-colliding '<ModelName>_<User>.rvt' file is created in the user's Documents folder. Fails with LOCAL_FILE_EXISTS if an explicit localPath already exists."
                },
                allowDirectCentralOpen = new
                {
                    type = "boolean",
                    description = "For 'open': allow opening a workshared CENTRAL model directly without createLocal or detachMode (default false -> refuses with CENTRAL_MODEL_REQUIRES_MODE). Set true ONLY when the user explicitly asked to open the central file itself."
                },
                worksets = new
                {
                    description = "Worksets to open for 'open': 'all' (default), 'none', 'editable', or an array of workset names/prefixes."
                },
                audit = new
                {
                    type = "boolean",
                    description = "Whether to run an audit when opening (default false)."
                },
                suppressDialogs = new
                {
                    type = "boolean",
                    description = "Whether to suppress Revit dialogs and warnings during document operations (default true; set false to let Revit show native dialogs)."
                },
                allowUpgrade = new
                {
                    type = "boolean",
                    description = "For 'open': allow opening a model saved in an older Revit, which upgrades the file format irreversibly on save. Last resort only: default false makes the call fail with UPGRADE_REQUIRES_CONFIRMATION. Set true only when the user explicitly asked for the upgrade; never decide this on your own."
                }
            },
            required = new[] { "action" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ManageDocumentsRequest>(json, context.JsonOptions) ?? new ManageDocumentsRequest();
            var result = await client.ManageDocumentsAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }

    public class ExportScheduleTool : IMcpTool
    {
        public string Name => "export_schedule";
        public string Description => "Read Revit schedule tables (ViewSchedule) into structured rows and columns (e.g. steel takeoffs, room finishes, door/window schedules, material takeoffs). Action 'list' returns available schedules, action 'get_data' returns table headers and rows.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary of schedule export in user's language for the Revit activity pane (e.g. 'Exporting rebar schedule')."
                },
                action = new
                {
                    type = "string",
                    description = "'list' to view all schedules in the model, or 'get_data' to extract table rows (default 'get_data').",
                    @enum = new[] { "list", "get_data" }
                },
                scheduleName = new
                {
                    type = "string",
                    description = "Name of the schedule to read (fuzzy match supported, e.g. 'Steel Takeoff', 'Door Schedule')."
                },
                scheduleId = new
                {
                    type = "integer",
                    description = "Optional explicit ViewSchedule element ID."
                },
                maxRows = new
                {
                    type = "integer",
                    description = "Maximum number of rows to return (default 500, max 5000)."
                }
            }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ExportScheduleRequest>(json, context.JsonOptions) ?? new ExportScheduleRequest();
            var result = await client.ExportScheduleAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }
}
