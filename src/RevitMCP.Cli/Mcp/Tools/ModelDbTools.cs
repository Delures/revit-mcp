using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    internal static class ModelDbToolJson
    {
        public static readonly JsonSerializerOptions CompactOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        };
    }

    public class SyncDbTool : IMcpTool
    {
        public string Name => "sync_db";
        public string Description =>
            "Export the active Revit document (and optionally loaded RevitLinkInstance files) into a local SQLite read-model (core tables: meta, links, levels, elements, param_defs, parameters, lookup_elements; optional extensions: views, sheets, viewports, schedule_instances, geometry, spatial_elements, element_relations; views: v_types, v_element_params, v_sheet_views). TIP for large models: pass categories + paramNames (or includeParams=false for structure overview) for fast syncs. If an external script (e.g. Python sqlite3) reads the returned dbPath directly, open it read-only (file:<dbPath>?mode=ro) to avoid locking subsequent sync_db calls.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = McpToolSchema.ActionSummaryDescription
                },
                categories = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Optional list of category names or BuiltInCategory names (e.g. ['Walls', 'OST_StructuralColumns']). Strongly recommended on large models."
                },
                activeViewOnly = new
                {
                    type = "boolean",
                    description = "If true, export only elements visible in the active view and the types they reference (default false)."
                },
                includeParams = new
                {
                    type = "boolean",
                    description = "If true, export param_defs and element/type parameters (default true). Set false for fast structure-only snapshots."
                },
                paramNames = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Optional list of parameter names or wildcard patterns (e.g. ['ADSK_*', 'Марка', '*Объем*']) to restrict parameter export for faster syncs."
                },
                includeLinks = new
                {
                    type = "boolean",
                    description = "If true, also export loaded RevitLinkInstance documents (link_row_id > 0, strictly ReadOnly; default false)."
                },
                linkNames = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Optional list of linked RVT file names or wildcard patterns (e.g. ['АР_Корпус1.rvt', '*АР*']). Implicitly enables includeLinks."
                },
                includeViews = new
                {
                    type = "boolean",
                    description = "If true, export Stage 5A documentation tables (views, sheets, viewports, schedule_instances + v_sheet_views) along with their elements/parameters (default false)."
                },
                includeGeometry = new
                {
                    type = "boolean",
                    description = "If true, export Stage 5B spatial metadata: geometry (location + BoundingBox in mm, Internal Origin) and spatial_elements (Room/Space/Area status, area_m2, volume_m3) — useful for level assignment by Z and zone/grid grouping (default false)."
                },
                includeRelations = new
                {
                    type = "boolean",
                    description = "If true, export Stage 5C element_relations (host_row_id, super_component_row_id, group_row_id, assembly_row_id, room_row_id, from_room_row_id, to_room_row_id; default false)."
                },
                forceFull = new
                {
                    type = "boolean",
                    description = "If true, recreate the SQLite database file from scratch (default false)."
                }
            },
            required = new[] { "actionSummary" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<SyncDbRequest>(json, ModelDbToolJson.CompactOptions) ?? new SyncDbRequest();

            if (!req.ForceFull)
            {
                req.KnownState = context.ModelDbStore.TryReadKnownState();
            }

            SyncDbPluginResult pluginResult = await client.SyncDbAsync(req, cancellationToken).ConfigureAwait(false);
            SyncDbResult result = context.ModelDbStore.ImportDump(pluginResult, forceFull: req.ForceFull);

            return context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(result, ModelDbToolJson.CompactOptions),
                isError: !result.Success);
        }
    }

    public class QuerySqlTool : IMcpTool
    {
        public string Name => "query_sql";
        public string Description =>
            "Run a ReadOnly SQL query (SELECT / WITH) against the local SQLite model snapshot (and attached staging.db if present). Key schemas: elements(row_id, link_row_id, unique_id, element_id, is_type, category, category_id, family_name, type_name, type_row_id, level_row_id, workset_name), param_defs(param_id, name, guid, built_in_param, storage_type, unit_symbol), parameters(element_row_id, param_id, value_text, value_num, value_element_id, is_readonly), levels(row_id, link_row_id, unique_id, element_id, name, elev_mm), links(link_row_id, unique_id, element_id, name, doc_title, is_loaded), lookup_elements(unique_id, element_id, kind, name), meta(key, value); optional extensions (keyed by element_row_id): views, sheets, viewports, schedule_instances, geometry, spatial_elements, element_relations; views: v_types, v_element_params, v_sheet_views, v_staged_diff; staging: staging.staged_param_updates, staging.staged_type_changes, staging.staged_deletes.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                sql = new
                {
                    type = "string",
                    description = "Read-only SQL query (SELECT / WITH). Tables: meta, links, levels, elements, param_defs, lookup_elements, parameters, views, sheets, viewports, schedule_instances, geometry, spatial_elements, element_relations, staging.staged_*; views: v_types, v_element_params, v_sheet_views, v_staged_diff."
                },
                limit = new
                {
                    type = "integer",
                    description = "Maximum number of rows to return (default 200, max 1000)."
                },
                docKey = new
                {
                    type = "string",
                    description = "Optional document key returned by sync_db. Omit to query the most recently synced document."
                }
            },
            required = new[] { "sql" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<QuerySqlRequest>(json, ModelDbToolJson.CompactOptions) ?? new QuerySqlRequest();

            QuerySqlResult result = context.ModelDbStore.QuerySql(req);

            return context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(result, ModelDbToolJson.CompactOptions),
                isError: !result.Success);
        }
    }

    public class StageSqlTool : IMcpTool
    {
        public string Name => "stage_sql";
        public string Description =>
            "Stage parameter updates, type changes, or element deletions into local staging.db (tables: staged_param_updates, staged_type_changes, staged_deletes) while reading from model.db attached as read-only 'model'. Inspect diff via query_sql on v_staged_diff before calling apply_changes.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                sql = new
                {
                    type = "string",
                    description = "One or more SQL DML statements (INSERT/UPDATE/DELETE) targeting staged_param_updates, staged_type_changes, or staged_deletes. Read model snapshot via 'model.*' (e.g. INSERT OR REPLACE INTO staged_param_updates (target_unique_id, param_id, new_value_text) SELECT owner_unique_id, param_id, 'Val' FROM model.v_element_params WHERE link_row_id = 0 AND ...)."
                },
                docKey = new
                {
                    type = "string",
                    description = "Optional document key returned by sync_db. Omit to target the most recently synced document."
                }
            },
            required = new[] { "sql" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<StageSqlRequest>(json, ModelDbToolJson.CompactOptions) ?? new StageSqlRequest();

            StageSqlResult result = context.ModelDbStore.StageSql(req);

            return context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(result, ModelDbToolJson.CompactOptions),
                isError: !result.Success);
        }
    }

    public class ApplyChangesTool : IMcpTool
    {
        public const int MaxTypeChangesPerBatch = 25;
        public const int MaxDeletesPerBatch = 100;
        public const int MaxParamUpdatesPerBatch = 500;
        public const int MaxWarningElementIds = 15;

        public string Name => "apply_changes";
        public string Description =>
            "Apply pending changes from staging.db to the active Revit document (order: staged_type_changes -> staged_param_updates -> staged_deletes). Automatically splits large best_effort queues into safe batches (25 type changes / 500 param updates / 100 deletes per batch) with incremental staging.db & model.db commits and live Revit activity reporting.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = McpToolSchema.ActionSummaryDescription
                },
                transactionName = new
                {
                    type = "string",
                    description = "Name of the Revit TransactionGroup (visible as one Undo step per batch in Revit)."
                },
                errorPolicy = new
                {
                    type = "string",
                    @enum = new[] { "best_effort", "atomic" },
                    description = "'best_effort' (default: split large queues into safe batches, apply valid rows, record failures/skips) or 'atomic' (single TransactionGroup; roll back all on any real error)."
                },
                dryRun = new
                {
                    type = "boolean",
                    description = "If true, execute all checks and writes inside a single TransactionGroup then RollBack without modifying Revit or staging.db statuses (default false)."
                },
                chunkSize = new
                {
                    type = "integer",
                    description = "Number of parameter changes per transaction chunk / batch (default 500)."
                },
                onlyEmpty = new
                {
                    type = "boolean",
                    description = "If true, only fill empty parameters and skip already-filled ones (default false)."
                },
                clearApplied = new
                {
                    type = "boolean",
                    description = "If true, remove applied rows from staging.db after commit; failed and skipped rows are always kept for inspection (default true)."
                },
                docKey = new
                {
                    type = "string",
                    description = "Optional document key returned by sync_db. Omit to target the most recently synced document."
                }
            },
            required = new[] { "actionSummary", "transactionName" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ApplyChangesRequest>(json, ModelDbToolJson.CompactOptions) ?? new ApplyChangesRequest();

            if (string.IsNullOrWhiteSpace(req.TransactionName))
            {
                var err = new ApplyChangesResult
                {
                    Success = false,
                    Status = "error",
                    ErrorCode = "INVALID_REQUEST",
                    ErrorMessage = "transactionName is required."
                };
                return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(err, ModelDbToolJson.CompactOptions), isError: true);
            }

            if (!context.ModelDbStore.TryBuildPendingChangesPackage(
                req,
                out ApplyChangesPluginRequest? pluginReq,
                out string? docKey,
                out var preRejected,
                out string? errCode,
                out string? errMsg))
            {
                var err = new ApplyChangesResult
                {
                    Success = false,
                    Status = "error",
                    DocKey = docKey,
                    ErrorCode = errCode,
                    ErrorMessage = errMsg
                };
                return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(err, ModelDbToolJson.CompactOptions), isError: true);
            }

            int pluginQueued = pluginReq!.TypeChanges.Count + pluginReq.ParamUpdates.Count + pluginReq.Deletes.Count;

            if (pluginQueued == 0)
            {
                var emptyPluginRes = new ApplyChangesPluginResult
                {
                    Success = preRejected.Count == 0,
                    Status = preRejected.Count == 0 ? "ok" : "partial",
                    DryRun = req.DryRun
                };
                ApplyChangesResult emptyFinal = context.ModelDbStore.CommitApplyResults(docKey!, req, emptyPluginRes, preRejected);
                return context.FormatMcpTextResult(
                    idValue,
                    JsonSerializer.Serialize(emptyFinal, ModelDbToolJson.CompactOptions),
                    isError: !emptyFinal.Success);
            }

            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            List<ApplyChangesPluginRequest> batches = BuildBatches(pluginReq);

            if (batches.Count == 1)
            {
                ApplyChangesPluginResult singleRes = await client.ApplyChangesAsync(batches[0], cancellationToken).ConfigureAwait(false);
                ApplyChangesResult finalSingle = context.ModelDbStore.CommitApplyResults(docKey!, req, singleRes, preRejected);
                finalSingle.BatchesExecuted = 1;
                if (finalSingle.Warnings != null)
                {
                    finalSingle.Warnings = CompactWarnings(finalSingle.Warnings, MaxWarningElementIds);
                }
                return context.FormatMcpTextResult(
                    idValue,
                    JsonSerializer.Serialize(finalSingle, ModelDbToolJson.CompactOptions),
                    isError: !finalSingle.Success);
            }

            // Multi-batch execution for large best_effort queues:
            // Commit each batch incrementally to staging.db & model.db so completed work is preserved if a later batch fails or hits Revit UI busy.
            var aggSummary = new ApplyChangesSummary();
            var aggWarnings = new List<ApplyChangeWarning>();
            var aggErrorsByCode = new Dictionary<string, ApplyChangeErrorGroup>(StringComparer.OrdinalIgnoreCase);
            long totalDurationMs = 0;
            long lastDbRevision = 0;
            int batchesExecuted = 0;
            string? fatalErrorCode = null;
            string? fatalErrorMessage = null;
            StagedQueueCounts remainingPending = new StagedQueueCounts();

            for (int i = 0; i < batches.Count; i++)
            {
                var batchReq = batches[i];
                var batchPreRejected = i == 0 ? preRejected : new List<StagedChangeOutcome>();

                ApplyChangesPluginResult batchPluginRes = await client.ApplyChangesAsync(batchReq, cancellationToken).ConfigureAwait(false);
                batchesExecuted++;
                totalDurationMs += batchPluginRes.DurationMs;

                ApplyChangesResult batchCommitted = context.ModelDbStore.CommitApplyResults(docKey!, req, batchPluginRes, batchPreRejected);
                lastDbRevision = batchCommitted.DbRevision;
                remainingPending = batchCommitted.RemainingPending;

                MergeSummary(aggSummary, batchCommitted.Summary);
                if (batchCommitted.Warnings != null) aggWarnings.AddRange(batchCommitted.Warnings);
                if (batchCommitted.Errors != null) MergeErrors(aggErrorsByCode, batchCommitted.Errors);

                if (string.Equals(batchCommitted.Status, "error", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(batchCommitted.Status, "rolled_back", StringComparison.OrdinalIgnoreCase))
                {
                    fatalErrorCode = batchCommitted.ErrorCode;
                    fatalErrorMessage = $"Stopped at batch {i + 1}/{batches.Count}: {batchCommitted.ErrorMessage}";
                    break;
                }
            }

            string aggStatus;
            bool aggSuccess;
            if (fatalErrorCode != null)
            {
                aggStatus = aggSummary.Applied > 0 ? "partial" : "error";
                aggSuccess = false;
            }
            else if (aggSummary.Failed > 0)
            {
                aggStatus = "partial";
                aggSuccess = true;
            }
            else
            {
                aggStatus = "ok";
                aggSuccess = true;
            }

            var compactedWarnings = CompactWarnings(aggWarnings, MaxWarningElementIds);
            var errorList = aggErrorsByCode.Values.ToList();

            var aggregated = new ApplyChangesResult
            {
                Success = aggSuccess,
                Status = aggStatus,
                ErrorCode = fatalErrorCode,
                ErrorMessage = fatalErrorMessage,
                DocKey = docKey,
                DryRun = req.DryRun,
                DbRevision = lastDbRevision,
                DurationMs = totalDurationMs,
                Summary = aggSummary,
                Warnings = compactedWarnings.Count > 0 ? compactedWarnings : null,
                Errors = errorList.Count > 0 ? errorList : null,
                RemainingPending = remainingPending,
                BatchesExecuted = batchesExecuted
            };

            return context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(aggregated, ModelDbToolJson.CompactOptions),
                isError: !aggregated.Success);
        }

        public static List<ApplyChangesPluginRequest> BuildBatches(ApplyChangesPluginRequest full)
        {
            bool isAtomic = string.Equals(full.ErrorPolicy, "atomic", StringComparison.OrdinalIgnoreCase);
            if (full.DryRun || isAtomic)
            {
                return new List<ApplyChangesPluginRequest> { full };
            }

            int paramBatchLimit = full.ChunkSize > 0
                ? Math.Min(full.ChunkSize, MaxParamUpdatesPerBatch)
                : MaxParamUpdatesPerBatch;

            var batches = new List<ApplyChangesPluginRequest>();

            // Strict order preserved: TypeChanges (25) -> ParamUpdates (500) -> Deletes (100)
            for (int i = 0; i < full.TypeChanges.Count; i += MaxTypeChangesPerBatch)
            {
                var slice = full.TypeChanges.GetRange(i, Math.Min(MaxTypeChangesPerBatch, full.TypeChanges.Count - i));
                batches.Add(CloneHeader(full, typeChanges: slice));
            }

            for (int i = 0; i < full.ParamUpdates.Count; i += paramBatchLimit)
            {
                var slice = full.ParamUpdates.GetRange(i, Math.Min(paramBatchLimit, full.ParamUpdates.Count - i));
                batches.Add(CloneHeader(full, paramUpdates: slice));
            }

            for (int i = 0; i < full.Deletes.Count; i += MaxDeletesPerBatch)
            {
                var slice = full.Deletes.GetRange(i, Math.Min(MaxDeletesPerBatch, full.Deletes.Count - i));
                batches.Add(CloneHeader(full, deletes: slice));
            }

            if (batches.Count <= 1)
            {
                return new List<ApplyChangesPluginRequest> { full };
            }

            string baseSummary = !string.IsNullOrWhiteSpace(full.ActionSummary)
                ? full.ActionSummary!.Trim()
                : full.TransactionName;

            for (int idx = 0; idx < batches.Count; idx++)
            {
                var b = batches[idx];
                string kindLabel = b.TypeChanges.Count > 0 ? $"{b.TypeChanges.Count} types"
                    : b.ParamUpdates.Count > 0 ? $"{b.ParamUpdates.Count} params"
                    : $"{b.Deletes.Count} deletes";

                b.TransactionName = $"{full.TransactionName} ({idx + 1}/{batches.Count})";
                b.ActionSummary = $"{baseSummary} [batch {idx + 1}/{batches.Count}: {kindLabel}]";
            }

            return batches;
        }

        private static ApplyChangesPluginRequest CloneHeader(
            ApplyChangesPluginRequest src,
            List<StagedTypeChangeItem>? typeChanges = null,
            List<StagedParamUpdateItem>? paramUpdates = null,
            List<StagedDeleteItem>? deletes = null)
        {
            return new ApplyChangesPluginRequest
            {
                ActionSummary = src.ActionSummary,
                ExpectedDocKey = src.ExpectedDocKey,
                TransactionName = src.TransactionName,
                ErrorPolicy = src.ErrorPolicy,
                DryRun = src.DryRun,
                ChunkSize = src.ChunkSize,
                OnlyEmpty = src.OnlyEmpty,
                TypeChanges = typeChanges ?? new List<StagedTypeChangeItem>(),
                ParamUpdates = paramUpdates ?? new List<StagedParamUpdateItem>(),
                Deletes = deletes ?? new List<StagedDeleteItem>()
            };
        }

        public static List<ApplyChangeWarning> CompactWarnings(List<ApplyChangeWarning> rawWarnings, int maxIdsPerWarning)
        {
            if (rawWarnings == null || rawWarnings.Count == 0)
                return new List<ApplyChangeWarning>();

            var grouped = new Dictionary<string, (HashSet<long> Ids, int MinCount)>(StringComparer.Ordinal);
            var order = new List<string>();

            foreach (var w in rawWarnings)
            {
                string msg = string.IsNullOrWhiteSpace(w.Message) ? "(warning)" : w.Message.Trim();
                if (!grouped.TryGetValue(msg, out var entry))
                {
                    entry = (new HashSet<long>(), 0);
                    order.Add(msg);
                }

                if (w.ElementIds != null)
                {
                    foreach (long id in w.ElementIds)
                    {
                        if (id > 0) entry.Ids.Add(id);
                    }
                }

                int reportedCount = Math.Max(w.ElementCount, w.ElementIds?.Count ?? 0);
                entry.MinCount = Math.Max(entry.MinCount, reportedCount);
                grouped[msg] = entry;
            }

            var result = new List<ApplyChangeWarning>(order.Count);
            foreach (string msg in order)
            {
                var (ids, minCount) = grouped[msg];
                int total = Math.Max(ids.Count, minCount);
                bool truncated = ids.Count > maxIdsPerWarning || total > maxIdsPerWarning;
                result.Add(new ApplyChangeWarning
                {
                    Message = msg,
                    ElementCount = total,
                    ElementIds = ids.Count > 0 ? ids.Take(maxIdsPerWarning).ToList() : null,
                    Truncated = truncated
                });
            }

            return result;
        }

        private static void MergeSummary(ApplyChangesSummary target, ApplyChangesSummary part)
        {
            if (part == null) return;
            target.Applied += part.Applied;
            target.SkippedReadonly += part.SkippedReadonly;
            target.SkippedCheckedOut += part.SkippedCheckedOut;
            target.SkippedNonEmpty += part.SkippedNonEmpty;
            target.SkippedUnchanged += part.SkippedUnchanged;
            target.SkippedNotFound += part.SkippedNotFound;
            target.SkippedLinked += part.SkippedLinked;
            target.Failed += part.Failed;
        }

        private static void MergeErrors(Dictionary<string, ApplyChangeErrorGroup> target, List<ApplyChangeErrorGroup> part)
        {
            foreach (var g in part)
            {
                if (!target.TryGetValue(g.ErrorCode, out var existing))
                {
                    existing = new ApplyChangeErrorGroup { ErrorCode = g.ErrorCode };
                    target[g.ErrorCode] = existing;
                }
                existing.Count += g.Count;
                foreach (var s in g.Samples)
                {
                    if (existing.Samples.Count < 5)
                    {
                        existing.Samples.Add(s);
                    }
                }
            }
        }
    }
}
