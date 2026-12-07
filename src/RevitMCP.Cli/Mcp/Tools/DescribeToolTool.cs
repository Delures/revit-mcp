using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class DescribeToolTool : IMcpTool
    {
        private readonly McpToolRegistry _registry;

        public DescribeToolTool(McpToolRegistry registry)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        }

        public string Name => "describe_tool";
        public string Description =>
            "Return the description and full input schema of one or more Revit MCP tools. " +
            "Use it when a tool's parameters are unclear; the schema matches what tools/list returns, " +
            "including the optional processId parameter.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                name = new
                {
                    type = "string",
                    description = "Single tool name, e.g. 'family_parameters'."
                },
                names = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Several tool names at once, e.g. ['inspect_family', 'family_parameters']."
                }
            }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var requested = new List<string>();

            string? single = arguments?["name"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(single))
            {
                requested.Add(single.Trim());
            }

            if (arguments?["names"] is JsonArray names)
            {
                foreach (JsonNode? node in names)
                {
                    string? value = node?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        requested.Add(value.Trim());
                    }
                }
            }

            if (requested.Count == 0)
            {
                return Task.FromResult(context.FormatMcpErrorResult(
                    idValue,
                    "Provide 'name' or 'names' with at least one tool name. Call tools/list to see available tools."));
            }

            var tools = new JsonArray();
            var unknown = new List<string>();

            foreach (string name in requested.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                JsonObject? schema = _registry.GetToolSchema(name);
                if (schema == null)
                {
                    unknown.Add(name);
                    continue;
                }

                tools.Add(schema);
            }

            if (tools.Count == 0)
            {
                return Task.FromResult(context.FormatMcpErrorResult(
                    idValue,
                    $"Unknown tool(s): {string.Join(", ", unknown)}. Call tools/list to see available tools."));
            }

            var payload = new JsonObject { ["tools"] = tools };
            if (unknown.Count > 0)
            {
                var unknownArray = new JsonArray();
                foreach (string name in unknown)
                {
                    unknownArray.Add(name);
                }

                payload["unknown"] = unknownArray;
            }

            return Task.FromResult(context.FormatMcpTextResult(idValue, payload.ToJsonString(context.JsonOptions)));
        }
    }
}
