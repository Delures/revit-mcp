using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Shared;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Cli.Mcp
{
    public class McpToolRegistry
    {
        private static readonly HashSet<string> LocalOnlyTools = new(StringComparer.OrdinalIgnoreCase)
        {
            "list_revit_instances",
            "select_revit_instance",
            "inspect_model_file",
            "launch_revit",
            "describe_tool",
            "record_lesson",
            "recall_knowledge",
            "knowledge_health",
            "consolidate_knowledge",
            "revit_api_lookup",
            "get_job_status",
            "cancel_job",
            "query_sql",
            "stage_sql"
        };

        private readonly Dictionary<string, IMcpTool> _tools = new(StringComparer.OrdinalIgnoreCase);

        public void Register(IMcpTool tool)
        {
            if (tool == null) throw new ArgumentNullException(nameof(tool));
            _tools[tool.Name] = tool;
        }

        public bool TryGetTool(string name, out IMcpTool? tool)
        {
            return _tools.TryGetValue(name, out tool);
        }

        public IReadOnlyCollection<IMcpTool> GetAllTools() => _tools.Values;

        public static bool IsHiddenInCodeProfile(string toolName)
        {
            return ScriptToolCatalog.TryGet(toolName, out _) &&
                   !string.Equals(toolName, "manage_documents", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(toolName, "export_view_image", StringComparison.OrdinalIgnoreCase);
        }

        public object[] GetToolsListSchema(McpToolProfile profile = McpToolProfile.Full)
        {
            bool includeMultiStepHint = profile == McpToolProfile.Full;
            IEnumerable<IMcpTool> tools = _tools.Values;
            if (profile == McpToolProfile.Code)
            {
                tools = tools.Where(t => !IsHiddenInCodeProfile(t.Name));
            }

            return tools
                .Select(t => (object)BuildToolSchema(t, includeMultiStepHint))
                .ToArray();
        }

        /// <summary>
        /// Full schema of one registered tool, in the same shape as tools/list returns.
        /// Used by describe_tool so discovery and the actual tool list never drift apart.
        /// </summary>
        public JsonObject? GetToolSchema(string name)
        {
            return _tools.TryGetValue(name, out IMcpTool? tool) && tool != null
                ? BuildToolSchema(tool, includeMultiStepHint: false)
                : null;
        }

        private static JsonObject BuildToolSchema(IMcpTool tool, bool includeMultiStepHint)
        {
            JsonObject schema = JsonSerializer.SerializeToNode(tool.InputSchema) as JsonObject ?? new JsonObject();

            // Every Revit-backed tool accepts a per-call processId; local tools do not need it.
            if (!LocalOnlyTools.Contains(tool.Name))
            {
                JsonObject? properties = schema["properties"] as JsonObject;
                if (properties == null)
                {
                    properties = new JsonObject();
                    schema["properties"] = properties;
                }

                if (!properties.ContainsKey("processId"))
                {
                    properties["processId"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["description"] = "Optional Revit process ID (PID) for this call. Overrides select_revit_instance for this call only; omit to use the selected instance."
                    };
                }
            }

            string description = tool.Description;
            if (includeMultiStepHint &&
                IsHiddenInCodeProfile(tool.Name) &&
                ScriptToolCatalog.TryGet(tool.Name, out ScriptToolDescriptor? descriptor) &&
                descriptor != null)
            {
                description +=
                    $" [Multi-step tip: when chaining 2+ model actions or looping over elements, call Tools.{descriptor.FacadeMethodName}(...) inside a single execute_csharp call instead of separate tool calls.]";
            }

            return new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = description,
                ["inputSchema"] = schema
            };
        }

        public static McpToolRegistry CreateDefault(McpJobManager? jobManager = null)
        {
            var registry = new McpToolRegistry();
            var effectiveJobManager = jobManager ?? new McpJobManager();

            // Core tools
            registry.Register(new PingTool());
            registry.Register(new ListRevitInstancesTool());
            registry.Register(new SelectRevitInstanceTool());
            registry.Register(new InspectModelFileTool());
            registry.Register(new LaunchRevitTool());
            registry.Register(new ManageDialogsTool());
            registry.Register(new ExecuteCSharpTool());
            registry.Register(new GetJobStatusTool(effectiveJobManager));
            registry.Register(new CancelJobTool(effectiveJobManager));

            // Knowledge tools
            registry.Register(new RecordLessonTool());
            registry.Register(new RecallKnowledgeTool());
            registry.Register(new KnowledgeHealthTool());
            registry.Register(new ConsolidateKnowledgeTool());

            // API introspection
            registry.Register(new RevitApiLookupTool());

            // Document, Parameter & Schedule tools
            registry.Register(new ManageDocumentsTool());
            registry.Register(new InspectSchemaTool());
            registry.Register(new ManageParametersTool());
            registry.Register(new ExportScheduleTool());

            // Family tools
            registry.Register(new InspectFamilyTool());
            registry.Register(new FamilyParametersTool());

            // Query & SQLite Model DB tools
            registry.Register(new QueryElementsTool());
            registry.Register(new SyncDbTool());
            registry.Register(new QuerySqlTool());
            registry.Register(new StageSqlTool());
            registry.Register(new ApplyChangesTool());

            // Modeling tools
            registry.Register(new TransformElementsTool());
            registry.Register(new CreateElementsTool());
            registry.Register(new ManageDimensionsTool());

            // Analysis, UI & Vision tools
            registry.Register(new ExportViewImageTool());
            registry.Register(new ExportViewDxfTool());
            registry.Register(new CheckIntersectionsTool());
            registry.Register(new ManageSelectionTool());
            registry.Register(new InspectElementGeometryTool());
            registry.Register(new VisualOverrideTool());

            // Discovery: returns the exact schema of any registered tool.
            registry.Register(new DescribeToolTool(registry));

            return registry;
        }
    }
}
