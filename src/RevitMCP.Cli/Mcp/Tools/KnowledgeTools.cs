using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class RecordLessonTool : IMcpTool
    {
        public string Name => "record_lesson";
        public string Description =>
            "Record or update a lesson in long-term memory (%LocalAppData%/RevitMCP/knowledge). " +
            "A lesson needs a scope: appliesWhen or symptoms. Similar entries are rejected with 'needs_resolution' — " +
            "then either pass mergeInto to update the existing entry or distinctReason explaining why both are needed.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                topic = new
                {
                    type = "string",
                    description = "Concise topic title (e.g. 'Dimension.Curve requires a bound curve')."
                },
                content = new
                {
                    type = "string",
                    description = "Markdown body: what happened, what was tried, what worked."
                },
                category = new
                {
                    type = "string",
                    description = "Category (e.g. 'Annotations', 'Geometry', 'Parameters', 'Transactions', 'MEP', 'General')."
                },
                revitVersions = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Applicable Revit versions (e.g. ['2024', '2025'] or ['2019-2024']). Empty means all versions."
                },
                appliesWhen = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "When the rule applies, e.g. ['dimensioning walls in plan', 'Revit 2023', 'linked model']. Required unless symptoms is given."
                },
                symptoms = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Exact error text or observable symptom, e.g. ['ArgumentException: The input curve is not bound.']. Required unless appliesWhen is given."
                },
                cause = new
                {
                    type = "string",
                    description = "Root cause in one or two sentences."
                },
                rule = new
                {
                    type = "string",
                    description = "The rule itself, one or two sentences. This is what the agent sees in every execute_csharp call once the entry becomes canonical."
                },
                codeRef = new
                {
                    type = "string",
                    description = "Where the lesson lives in code, e.g. 'src/Foo/Bar.cs:120'."
                },
                mergeInto = new
                {
                    type = "string",
                    description = "Id of an existing entry to merge this lesson into instead of creating a new one."
                },
                distinctReason = new
                {
                    type = "string",
                    description = "Why this lesson is different from the similar entry (>= 20 chars). Required to accept a highly similar entry."
                }
            },
            required = new[] { "topic", "content" }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<RecordLessonRequest>(json, context.JsonOptions);
            if (req == null || string.IsNullOrWhiteSpace(req.Topic) || string.IsNullOrWhiteSpace(req.Content))
            {
                return Task.FromResult(context.FormatMcpErrorResult(idValue, "Both 'topic' and 'content' are required for record_lesson."));
            }

            var result = context.KnowledgeManager.RecordLesson(req);
            bool isError = result.Status == "rejected";
            return Task.FromResult(context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions), isError));
        }
    }

    public class RecallKnowledgeTool : IMcpTool
    {
        public string Name => "recall_knowledge";
        public string Description =>
            "Long-term memory lookup. Default mode: ranked recall before starting a task — canonical rules plus the " +
            "lessons that match your task text or error text, filtered by Revit version and status (archived/superseded " +
            "withheld). Use it before improvising an approach you may have solved before, and after a failure. " +
            "Set rawSearch=true for an unranked audit search over ALL lessons (including archived/superseded/conflicted) " +
            "by substring, returning full bodies — this replaces the former query_knowledge tool.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                task = new
                {
                    type = "string",
                    description = "Default mode: what you are about to do, in plain words (e.g. 'dimension structural columns in plan'); required. rawSearch mode: the search text (substring over topic/category/content); may be empty to list every lesson."
                },
                rawSearch = new
                {
                    type = "boolean",
                    description = "If true, return the raw matching lessons unranked and unfiltered by version/status (including archived/superseded/conflicted), with full bodies — for auditing the knowledge base. Default false (ranked recall)."
                },
                errorText = new
                {
                    type = "string",
                    description = "Optional exact error output, so symptom matches rank first (default mode only)."
                },
                categories = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Optional category filter. Default mode: exact-match filter (e.g. ['Annotations', 'Geometry']). rawSearch mode: substring filter — a lesson matches if its category contains any of these."
                },
                limit = new
                {
                    type = "integer",
                    description = "Maximum number of lessons (default mode only; default 5)."
                },
                maxChars = new
                {
                    type = "integer",
                    description = "Character budget for the answer (default mode only; default 6000)."
                },
                includeBody = new
                {
                    type = "boolean",
                    description = "Default mode: return full lesson bodies instead of the one-paragraph rule (default false). rawSearch mode always returns full bodies."
                }
            },
            required = new[] { "task" }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<RecallKnowledgeRequest>(json, context.JsonOptions);
            if (req == null)
            {
                return Task.FromResult(context.FormatMcpErrorResult(idValue, "Invalid arguments for recall_knowledge."));
            }

            if (req.RawSearch)
            {
                // Unranked audit search (former query_knowledge): substring over topic/category/content,
                // no version/status filtering, full lesson bodies. Empty task lists everything.
                var lessons = context.KnowledgeManager.Query(req.Task ?? string.Empty, null);
                if (req.Categories != null && req.Categories.Count > 0)
                {
                    var cats = req.Categories;
                    lessons = lessons.Where(l => cats.Any(c =>
                        l.Category.IndexOf(c, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
                }
                return Task.FromResult(context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(lessons, context.JsonOptions)));
            }

            if (string.IsNullOrWhiteSpace(req.Task))
            {
                return Task.FromResult(context.FormatMcpErrorResult(idValue, "'task' is required for recall_knowledge (or set rawSearch=true for an audit search)."));
            }

            string? targetVersion = context.Router.TryGetTargetSession()?.RevitVersion;
            var retriever = new KnowledgeRetriever(context.KnowledgeManager);
            var injection = retriever.Build(
                req.Task,
                req.ErrorText,
                req.Categories,
                targetVersion,
                req.Limit ?? KnowledgeRetriever.MaxLessons,
                req.MaxChars ?? KnowledgeRetriever.TotalCharBudget,
                req.IncludeBody);

            return Task.FromResult(context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(injection.Envelope, context.JsonOptions)));
        }
    }

    public class KnowledgeHealthTool : IMcpTool
    {
        public string Name => "knowledge_health";
        public string Description =>
            "Report the state of long-term memory: counts per status, unresolved conflicts, duplicate clusters, " +
            "stale drafts, errors that no lesson covers, and entries tied to one project. Run it before a big task " +
            "and after a consolidation pass.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                now = new
                {
                    type = "string",
                    description = "Optional ISO-8601 reference time for deterministic reports; defaults to the current time."
                }
            }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            DateTime? now = null;
            string? raw = arguments?["now"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(raw) && DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
            {
                now = parsed;
            }

            var report = context.KnowledgeManager.GetHealth(now);
            return Task.FromResult(context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(report, context.JsonOptions)));
        }
    }

    public class ConsolidateKnowledgeTool : IMcpTool
    {
        public string Name => "consolidate_knowledge";
        public string Description =>
            "Tidy long-term memory: merge duplicate entries, flag contradictory rules, confirm proven lessons, " +
            "demote rules that keep failing and archive drafts nobody used. Runs as a dry run unless you pass " +
            "dryRun = false, so the plan can be reviewed first.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                dryRun = new
                {
                    type = "boolean",
                    description = "When true (default) only the plan is returned and nothing is written."
                },
                now = new
                {
                    type = "string",
                    description = "Optional ISO-8601 reference time for deterministic results."
                }
            }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            bool dryRun = arguments?["dryRun"]?.GetValue<bool>() ?? true;
            DateTime? now = null;
            string? raw = arguments?["now"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(raw) && DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
            {
                now = parsed;
            }

            var plan = context.KnowledgeManager.Consolidate(dryRun, now);
            return Task.FromResult(context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(plan, context.JsonOptions)));
        }
    }
}
