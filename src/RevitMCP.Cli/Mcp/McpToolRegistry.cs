using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using RevitMCP.Cli.Mcp.Tools;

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
            "query_knowledge",
            "recall_knowledge",
            "knowledge_health",
            "consolidate_knowledge",
            "revit_api_lookup"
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

        public object[] GetToolsListSchema()
        {
            return _tools.Values
                .Select(t => (object)BuildToolSchema(t))
                .ToArray();
        }

        /// <summary>
        /// Full schema of one registered tool, in the same shape as tools/list returns.
        /// Used by describe_tool so discovery and the actual tool list never drift apart.
        /// </summary>
        public JsonObject? GetToolSchema(string name)
        {
            return _tools.TryGetValue(name, out IMcpTool? tool) && tool != null
                ? BuildToolSchema(tool)
                : null;
        }

        private static JsonObject BuildToolSchema(IMcpTool tool)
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

            return new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = schema
            };
        }

        public static McpToolRegistry CreateDefault()
        {
            var registry = new McpToolRegistry();

            // Core tools
            registry.Register(new PingTool());
            registry.Register(new ListRevitInstancesTool());
            registry.Register(new SelectRevitInstanceTool());
            registry.Register(new InspectModelFileTool());
            registry.Register(new LaunchRevitTool());
            registry.Register(new ExecuteCSharpTool());

            // Knowledge tools
            registry.Register(new RecordLessonTool());
            registry.Register(new QueryKnowledgeTool());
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

            // Query & BIM-Map tools
            registry.Register(new QueryElementsTool());
            registry.Register(new GetBimMapTool());
            registry.Register(new SearchBimMapTool());
            registry.Register(new RebuildBimMapTool());
            registry.Register(new ManageCacheTool());

            // Modeling tools
            registry.Register(new TransformElementsTool());
            registry.Register(new CreateElementsTool());
            registry.Register(new ManageDimensionsTool());

            // Analysis, UI & Vision tools
            registry.Register(new ExportViewImageTool());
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
