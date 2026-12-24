using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    public static class ApplyChangesHandler
    {
        private sealed class ApplyFailuresPreprocessor : IFailuresPreprocessor
        {
            public readonly List<ApplyChangeWarning> Warnings = new List<ApplyChangeWarning>();
            public readonly List<string> ErrorMessages = new List<string>();
            public readonly HashSet<long> FailingElementIds = new HashSet<long>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
            {
                bool hasError = false;
                IList<FailureMessageAccessor> failures = failuresAccessor.GetFailureMessages();
                foreach (FailureMessageAccessor f in failures)
                {
                    FailureSeverity sev = f.GetSeverity();
                    string desc = f.GetDescriptionText() ?? string.Empty;
                    var ids = new List<long>();
                    foreach (ElementId eid in f.GetFailingElementIds())
                    {
                        long idLong = eid.ToLongId();
                        if (idLong != -1) ids.Add(idLong);
                    }

                    if (sev == FailureSeverity.Warning)
                    {
                        Warnings.Add(new ApplyChangeWarning
                        {
                            Message = desc,
                            ElementIds = ids.Count > 0 ? ids : null
                        });
                        failuresAccessor.DeleteWarning(f);
                    }
                    else if (sev == FailureSeverity.Error)
                    {
                        hasError = true;
                        ErrorMessages.Add(desc);
                        foreach (long idLong in ids)
                        {
                            FailingElementIds.Add(idLong);
                        }
                    }
                }

                if (hasError)
                {
                    FailureHandlingOptions opts = failuresAccessor.GetFailureHandlingOptions();
                    opts.SetClearAfterRollback(true);
                    failuresAccessor.SetFailureHandlingOptions(opts);
                    return FailureProcessingResult.ProceedWithRollBack;
                }

                return FailureProcessingResult.Continue;
            }
        }

        public static ApplyChangesPluginResult Execute(Document doc, ApplyChangesPluginRequest request, Action<double?, string?>? reportProgress = null)
        {
            var sw = Stopwatch.StartNew();

            if (doc == null)
            {
                return ErrorResult("NO_ACTIVE_DOCUMENT", "No active document open in Revit.", request?.DryRun ?? false, sw);
            }

            if (request == null)
            {
                return ErrorResult("INVALID_REQUEST", "ApplyChangesPluginRequest is null.", false, sw);
            }

            if (doc.IsReadOnly)
            {
                return ErrorResult("DOCUMENT_READONLY", "Active Revit document is read-only.", request.DryRun, sw);
            }

            // 1. Verify doc_key matches the active document
            string actualDocKey = SyncDbHandler.ResolveDocKey(doc);
            if (!string.IsNullOrWhiteSpace(request.ExpectedDocKey) &&
                !string.Equals(actualDocKey, request.ExpectedDocKey, StringComparison.Ordinal))
            {
                return ErrorResult(
                    "DOC_KEY_MISMATCH",
                    $"Active Revit document ('{doc.Title}', key={actualDocKey}) does not match staged database key ({request.ExpectedDocKey}). Switch to the matching document or re-run sync_db.",
                    request.DryRun,
                    sw);
            }

            int totalQueued = (request.TypeChanges?.Count ?? 0) +
                              (request.ParamUpdates?.Count ?? 0) +
                              (request.Deletes?.Count ?? 0);

            if (totalQueued == 0)
            {
                sw.Stop();
                return new ApplyChangesPluginResult
                {
                    Success = true,
                    Status = "ok",
                    DryRun = request.DryRun,
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            bool isAtomic = string.Equals(request.ErrorPolicy, "atomic", StringComparison.OrdinalIgnoreCase);
            int chunkSize = request.ChunkSize <= 0 ? 500 : Math.Min(Math.Max(request.ChunkSize, 1), 5000);
            string txGroupName = string.IsNullOrWhiteSpace(request.TransactionName)
                ? "Revit MCP: Apply Staged Changes"
                : request.TransactionName.Trim();

            var result = new ApplyChangesPluginResult
            {
                DryRun = request.DryRun
            };

            bool atomicAborted = false;
            Units docUnits = doc.GetUnits();
            int processedTotal = 0;
            Action<int> onChunkDone = count =>
            {
                processedTotal += count;
                if (reportProgress != null && totalQueued > 0)
                {
                    reportProgress((double)processedTotal / totalQueued, $"{processedTotal} / {totalQueued}");
                }
            };

            try
            {
                reportProgress?.Invoke(0.0, $"0 / {totalQueued}");
                using (var tg = new TransactionGroup(doc, txGroupName))
                {
                    tg.Start();

                    // Order strictly enforced: staged_type_changes -> staged_param_updates -> staged_deletes
                    if (request.TypeChanges != null && request.TypeChanges.Count > 0 && !atomicAborted)
                    {
                        ProcessChunks(
                            doc,
                            request.TypeChanges,
                            chunkSize,
                            isAtomic,
                            "Change types",
                            (item, chunkCtx) => ApplySingleTypeChange(doc, item, chunkCtx),
                            result,
                            ref atomicAborted,
                            onChunkDone);
                    }

                    if (request.ParamUpdates != null && request.ParamUpdates.Count > 0 && !atomicAborted)
                    {
                        ProcessChunks(
                            doc,
                            request.ParamUpdates,
                            chunkSize,
                            isAtomic,
                            "Update parameters",
                            (item, chunkCtx) => ApplySingleParamUpdate(doc, docUnits, item, request.OnlyEmpty, chunkCtx),
                            result,
                            ref atomicAborted,
                            onChunkDone);
                    }

                    if (request.Deletes != null && request.Deletes.Count > 0 && !atomicAborted)
                    {
                        ProcessChunks(
                            doc,
                            request.Deletes,
                            chunkSize,
                            isAtomic,
                            "Delete elements",
                            (item, chunkCtx) => ApplySingleDelete(doc, item, chunkCtx),
                            result,
                            ref atomicAborted,
                            onChunkDone);
                    }

                    if (request.DryRun || atomicAborted)
                    {
                        tg.RollBack();
                    }
                    else
                    {
                        tg.Assimilate();
                    }
                }

                sw.Stop();
                result.DurationMs = sw.ElapsedMilliseconds;

                if (atomicAborted)
                {
                    result.Success = false;
                    result.Status = "rolled_back";
                    result.UpdatedParams.Clear();
                    result.UpdatedTypes.Clear();
                    result.DeletedUniqueIds.Clear();
                    result.AffectedElementIds = null;
                }
                else
                {
                    result.Success = true;
                    result.Status = result.Summary.Failed > 0 ? "partial" : "ok";
                }

                result.Warnings = CompactWarnings(result.Warnings, maxIdsPerWarning: 15);
                return result;
            }
            catch (Exception ex)
            {
                sw.Stop();
                return ErrorResult("APPLY_CHANGES_FATAL", ex.Message, request.DryRun, sw);
            }
        }

        private sealed class ChunkContext
        {
            public readonly List<(StagedChangeOutcome Outcome, long ElementIdLong)> Entries = new List<(StagedChangeOutcome, long)>();
            public readonly List<AppliedParamSnapshot> UpdatedParams = new List<AppliedParamSnapshot>();
            public readonly List<AppliedTypeSnapshot> UpdatedTypes = new List<AppliedTypeSnapshot>();
            public readonly List<string> DeletedUniqueIds = new List<string>();
        }

        private static void ProcessChunks<T>(
            Document doc,
            List<T> items,
            int chunkSize,
            bool isAtomic,
            string txPrefix,
            Func<T, ChunkContext, bool> applyItem,
            ApplyChangesPluginResult result,
            ref bool atomicAborted,
            Action<int>? onChunkDone = null)
        {
            int chunkIndex = 0;
            for (int offset = 0; offset < items.Count && !atomicAborted; offset += chunkSize)
            {
                chunkIndex++;
                int count = Math.Min(chunkSize, items.Count - offset);
                var slice = items.GetRange(offset, count);

                RunChunkWithRetry(
                    doc,
                    slice,
                    $"{txPrefix} ({chunkIndex})",
                    isAtomic,
                    applyItem,
                    result,
                    ref atomicAborted,
                    allowRetry: !isAtomic);

                onChunkDone?.Invoke(count);
            }
        }

        private static void RunChunkWithRetry<T>(
            Document doc,
            List<T> slice,
            string txName,
            bool isAtomic,
            Func<T, ChunkContext, bool> applyItem,
            ApplyChangesPluginResult result,
            ref bool atomicAborted,
            bool allowRetry)
        {
            var chunkCtx = new ChunkContext();
            var preprocessor = new ApplyFailuresPreprocessor();
            bool localFatalForAtomic = false;

            TransactionStatus commitStatus;
            using (var tx = new Transaction(doc, txName))
            {
                FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(preprocessor);
                fho.SetClearAfterRollback(true);
                tx.SetFailureHandlingOptions(fho);

                tx.Start();

                for (int i = 0; i < slice.Count; i++)
                {
                    bool hadError = !applyItem(slice[i], chunkCtx);
                    if (hadError && isAtomic)
                    {
                        localFatalForAtomic = true;
                        break;
                    }
                }

                if (localFatalForAtomic)
                {
                    tx.RollBack();
                    commitStatus = TransactionStatus.RolledBack;
                }
                else
                {
                    commitStatus = tx.Commit();
                }
            }

            if (preprocessor.Warnings.Count > 0)
            {
                result.Warnings.AddRange(preprocessor.Warnings);
            }

            if (localFatalForAtomic)
            {
                atomicAborted = true;
                RecordOutcomes(chunkCtx, result, isCommitted: false);
                return;
            }

            if (commitStatus == TransactionStatus.Committed)
            {
                RecordOutcomes(chunkCtx, result, isCommitted: true);
                return;
            }

            // Transaction rolled back by Revit due to FailureSeverity.Error
            string revitErrText = preprocessor.ErrorMessages.Count > 0
                ? string.Join(" | ", preprocessor.ErrorMessages.Distinct())
                : "Revit rolled back the transaction due to a model error.";

            if (isAtomic)
            {
                atomicAborted = true;
                foreach (var (outcome, _) in chunkCtx.Entries)
                {
                    if (outcome.Status == "applied")
                    {
                        outcome.Status = "failed";
                        outcome.ErrorCode = "revit_error";
                        outcome.ErrorMessage = revitErrText;
                    }
                }
                RecordOutcomes(chunkCtx, result, isCommitted: false);
                return;
            }

            // best_effort: isolate failing elements and retry once without culprits
            if (allowRetry && preprocessor.FailingElementIds.Count > 0)
            {
                var retrySlice = new List<T>();
                var failedEntries = new List<StagedChangeOutcome>();

                for (int i = 0; i < slice.Count && i < chunkCtx.Entries.Count; i++)
                {
                    var (outcome, eid) = chunkCtx.Entries[i];
                    if (outcome.Status == "applied" && eid > 0 && preprocessor.FailingElementIds.Contains(eid))
                    {
                        outcome.Status = "failed";
                        outcome.ErrorCode = "revit_error";
                        outcome.ErrorMessage = revitErrText;
                        failedEntries.Add(outcome);
                    }
                    else if (outcome.Status == "applied")
                    {
                        retrySlice.Add(slice[i]);
                    }
                    else
                    {
                        // Already skipped/failed before commit
                        failedEntries.Add(outcome);
                    }
                }

                if (failedEntries.Count > 0 && retrySlice.Count > 0 && retrySlice.Count < slice.Count)
                {
                    foreach (var o in failedEntries)
                    {
                        AccumulateOutcome(o, result);
                    }

                    RunChunkWithRetry(
                        doc,
                        retrySlice,
                        txName + " (retry)",
                        isAtomic: false,
                        applyItem,
                        result,
                        ref atomicAborted,
                        allowRetry: false);
                    return;
                }
            }

            // Could not isolate or retry also failed: mark all previously applied items as chunk_rolled_back
            foreach (var (outcome, _) in chunkCtx.Entries)
            {
                if (outcome.Status == "applied")
                {
                    outcome.Status = "failed";
                    outcome.ErrorCode = "chunk_rolled_back";
                    outcome.ErrorMessage = revitErrText;
                }
            }
            RecordOutcomes(chunkCtx, result, isCommitted: false);
        }

        private static void RecordOutcomes(ChunkContext chunkCtx, ApplyChangesPluginResult result, bool isCommitted)
        {
            const int MaxAffectedIdsForUi = 200;
            foreach (var (outcome, eid) in chunkCtx.Entries)
            {
                AccumulateOutcome(outcome, result);
                if (isCommitted && outcome.Status == "applied" && eid > 0)
                {
                    result.AffectedElementIds ??= new List<long>();
                    if (result.AffectedElementIds.Count < MaxAffectedIdsForUi && !result.AffectedElementIds.Contains(eid))
                    {
                        result.AffectedElementIds.Add(eid);
                    }
                }
            }

            if (isCommitted)
            {
                result.UpdatedParams.AddRange(chunkCtx.UpdatedParams);
                result.UpdatedTypes.AddRange(chunkCtx.UpdatedTypes);
                result.DeletedUniqueIds.AddRange(chunkCtx.DeletedUniqueIds);
            }
        }

        private static List<ApplyChangeWarning> CompactWarnings(List<ApplyChangeWarning> rawWarnings, int maxIdsPerWarning)
        {
            if (rawWarnings == null || rawWarnings.Count == 0)
                return new List<ApplyChangeWarning>();

            var grouped = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
            var order = new List<string>();

            foreach (var w in rawWarnings)
            {
                string msg = string.IsNullOrWhiteSpace(w.Message) ? "(warning)" : w.Message.Trim();
                if (!grouped.TryGetValue(msg, out var idSet))
                {
                    idSet = new HashSet<long>();
                    grouped[msg] = idSet;
                    order.Add(msg);
                }

                if (w.ElementIds != null)
                {
                    foreach (long id in w.ElementIds)
                    {
                        if (id > 0) idSet.Add(id);
                    }
                }
            }

            var compacted = new List<ApplyChangeWarning>(order.Count);
            foreach (string msg in order)
            {
                var idSet = grouped[msg];
                int total = idSet.Count;
                bool truncated = total > maxIdsPerWarning;
                List<long>? sample = total > 0
                    ? idSet.Take(maxIdsPerWarning).ToList()
                    : null;

                compacted.Add(new ApplyChangeWarning
                {
                    Message = msg,
                    ElementCount = total,
                    ElementIds = sample,
                    Truncated = truncated
                });
            }

            return compacted;
        }

        private static void AccumulateOutcome(StagedChangeOutcome o, ApplyChangesPluginResult result)
        {
            result.Outcomes.Add(o);
            switch (o.Status)
            {
                case "applied":
                    result.Summary.Applied++;
                    break;
                case "skipped":
                    switch (o.ErrorCode)
                    {
                        case "readonly":
                            result.Summary.SkippedReadonly++;
                            break;
                        case "already_filled":
                            result.Summary.SkippedNonEmpty++;
                            break;
                        case "unchanged":
                            result.Summary.SkippedUnchanged++;
                            break;
                    }
                    break;
                case "failed":
                    result.Summary.Failed++;
                    switch (o.ErrorCode)
                    {
                        case "not_found":
                            result.Summary.SkippedNotFound++;
                            break;
                        case "checked_out":
                            result.Summary.SkippedCheckedOut++;
                            break;
                    }
                    break;
            }
        }

        private static bool ApplySingleTypeChange(Document doc, StagedTypeChangeItem item, ChunkContext ctx)
        {
            Element? elem = doc.GetElement(item.TargetUniqueId);
            if (elem == null)
            {
                ctx.Entries.Add((MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "failed", "not_found", $"Element '{item.TargetUniqueId}' not found in active document."), -1));
                return false;
            }

            long eidLong = elem.Id.ToLongId();
            if (IsCheckedOutByOther(doc, elem.Id))
            {
                ctx.Entries.Add((MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "failed", "checked_out", "Element is checked out by another user."), eidLong));
                return false;
            }

            ElementType? newType = doc.GetElement(item.NewTypeUniqueId) as ElementType;
            if (newType == null)
            {
                ctx.Entries.Add((MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "failed", "not_found", $"Target ElementType '{item.NewTypeUniqueId}' not found."), eidLong));
                return false;
            }

            if (elem.GetTypeId() == newType.Id)
            {
                ctx.Entries.Add((MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "skipped", "unchanged", null), eidLong));
                return true;
            }

            if (!elem.IsValidType(newType.Id))
            {
                ctx.Entries.Add((MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "failed", "type_mismatch", $"ElementType '{newType.Name}' is not valid for element {eidLong}."), eidLong));
                return false;
            }

            try
            {
                elem.ChangeTypeId(newType.Id);
                string? famName = null;
                try { famName = newType.FamilyName; } catch { }

                ctx.Entries.Add((MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "applied", null, null), eidLong));
                ctx.UpdatedTypes.Add(new AppliedTypeSnapshot
                {
                    TargetUniqueId = item.TargetUniqueId,
                    NewTypeUniqueId = item.NewTypeUniqueId,
                    FamilyName = famName,
                    TypeName = newType.Name
                });
                return true;
            }
            catch (Exception ex)
            {
                ctx.Entries.Add((MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "failed", "set_failed", ex.Message), eidLong));
                return false;
            }
        }

        private static bool ApplySingleParamUpdate(Document doc, Units docUnits, StagedParamUpdateItem item, bool onlyEmpty, ChunkContext ctx)
        {
            Element? elem = doc.GetElement(item.TargetUniqueId);
            if (elem == null)
            {
                ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "not_found", $"Element '{item.TargetUniqueId}' not found in active document."), -1));
                return false;
            }

            long eidLong = elem.Id.ToLongId();
            if (IsCheckedOutByOther(doc, elem.Id))
            {
                ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "checked_out", "Element is checked out by another user."), eidLong));
                return false;
            }

            Parameter? param = FindParameter(elem, item);
            if (param == null)
            {
                // Check if parameter exists on ElementType instead — do NOT silently mutate the type
                ElementId typeId = elem.GetTypeId();
                if (typeId != null && typeId != ElementId.InvalidElementId && doc.GetElement(typeId) is ElementType et)
                {
                    if (FindParameter(et, item) != null)
                    {
                        ctx.Entries.Add((MakeOutcome(
                            "param",
                            item.ChangeId,
                            item.TargetUniqueId,
                            item.ParamId,
                            "failed",
                            "is_type_param_use_type_id",
                            $"Parameter is a type parameter; use type unique_id '{et.UniqueId}' (owner_unique_id from v_element_params) as target_unique_id."), eidLong));
                        return false;
                    }
                }

                ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "param_not_found", $"Parameter (id={item.ParamId}, name='{item.ParamName}') not found on element."), eidLong));
                return false;
            }

            if (param.IsReadOnly)
            {
                ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "skipped", "readonly", "Parameter is read-only."), eidLong));
                return true;
            }

            if (onlyEmpty && !IsParameterEmpty(param))
            {
                ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "skipped", "already_filled", null), eidLong));
                return true;
            }

            string mode = (item.ValueMode ?? "auto").Trim().ToLowerInvariant();
            try
            {
                if (mode == "clear")
                {
                    if (IsParameterEmpty(param))
                    {
                        ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "skipped", "unchanged", null), eidLong));
                        return true;
                    }

                    bool cleared = ClearParameter(param);
                    if (!cleared)
                    {
                        ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "set_failed", "Failed to clear parameter value."), eidLong));
                        return false;
                    }
                }
                else if (mode == "value_string")
                {
                    string targetStr = item.NewValueText ?? string.Empty;
                    string? currentStr = SafeAsValueString(param);
                    if (string.Equals(currentStr, targetStr, StringComparison.Ordinal))
                    {
                        ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "skipped", "unchanged", null), eidLong));
                        return true;
                    }

                    if (!param.SetValueString(targetStr))
                    {
                        ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "set_failed", $"SetValueString('{targetStr}') returned false."), eidLong));
                        return false;
                    }
                }
                else
                {
                    var setStatus = SetTypedOrAutoParameter(doc, param, item, mode == "typed", out string? errCode, out string? errMsg);
                    if (setStatus == SetOutcome.Unchanged)
                    {
                        ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "skipped", "unchanged", null), eidLong));
                        return true;
                    }
                    if (setStatus == SetOutcome.Failed)
                    {
                        ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", errCode ?? "set_failed", errMsg), eidLong));
                        return false;
                    }
                }

                ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "applied", null, null), eidLong));
                ctx.UpdatedParams.Add(ReadParamSnapshot(item.TargetUniqueId, item.ParamId, param, docUnits));
                return true;
            }
            catch (Exception ex)
            {
                ctx.Entries.Add((MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "set_failed", ex.Message), eidLong));
                return false;
            }
        }

        private static bool ApplySingleDelete(Document doc, StagedDeleteItem item, ChunkContext ctx)
        {
            Element? elem = doc.GetElement(item.TargetUniqueId);
            if (elem == null)
            {
                ctx.Entries.Add((MakeOutcome("delete", item.ChangeId, item.TargetUniqueId, null, "failed", "not_found", $"Element '{item.TargetUniqueId}' not found."), -1));
                return false;
            }

            long eidLong = elem.Id.ToLongId();
            if (IsCheckedOutByOther(doc, elem.Id))
            {
                ctx.Entries.Add((MakeOutcome("delete", item.ChangeId, item.TargetUniqueId, null, "failed", "checked_out", "Element is checked out by another user."), eidLong));
                return false;
            }

            try
            {
                doc.Delete(elem.Id);
                ctx.Entries.Add((MakeOutcome("delete", item.ChangeId, item.TargetUniqueId, null, "applied", null, null), eidLong));
                ctx.DeletedUniqueIds.Add(item.TargetUniqueId);
                return true;
            }
            catch (Exception ex)
            {
                ctx.Entries.Add((MakeOutcome("delete", item.ChangeId, item.TargetUniqueId, null, "failed", "set_failed", ex.Message), eidLong));
                return false;
            }
        }

        private enum SetOutcome { Applied, Unchanged, Failed }

        private static SetOutcome SetTypedOrAutoParameter(
            Document doc,
            Parameter param,
            StagedParamUpdateItem item,
            bool strictTyped,
            out string? errCode,
            out string? errMsg)
        {
            errCode = null;
            errMsg = null;

            switch (param.StorageType)
            {
                case StorageType.String:
                {
                    string newVal = item.NewValueText
                        ?? (item.NewValueNum.HasValue ? item.NewValueNum.Value.ToString(CultureInfo.InvariantCulture) : string.Empty);
                    string? curVal = param.HasValue ? param.AsString() : null;
                    if (string.Equals(curVal ?? string.Empty, newVal, StringComparison.Ordinal))
                    {
                        return SetOutcome.Unchanged;
                    }
                    return param.Set(newVal) ? SetOutcome.Applied : Fail("set_failed", "Parameter.Set(string) returned false.", out errCode, out errMsg);
                }

                case StorageType.Integer:
                {
                    int targetInt;
                    if (item.NewValueNum.HasValue)
                    {
                        targetInt = (int)Math.Round(item.NewValueNum.Value);
                    }
                    else if (!string.IsNullOrWhiteSpace(item.NewValueText))
                    {
                        string raw = item.NewValueText!.Trim();
                        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                        {
                            targetInt = parsed;
                        }
                        else if (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw.Equals("yes", StringComparison.OrdinalIgnoreCase) || raw.Equals("да", StringComparison.OrdinalIgnoreCase))
                        {
                            targetInt = 1;
                        }
                        else if (raw.Equals("false", StringComparison.OrdinalIgnoreCase) || raw.Equals("no", StringComparison.OrdinalIgnoreCase) || raw.Equals("нет", StringComparison.OrdinalIgnoreCase))
                        {
                            targetInt = 0;
                        }
                        else if (!strictTyped)
                        {
                            if (string.Equals(SafeAsValueString(param), raw, StringComparison.Ordinal))
                                return SetOutcome.Unchanged;
                            return param.SetValueString(raw) ? SetOutcome.Applied : Fail("type_mismatch", $"Cannot parse integer or apply SetValueString('{raw}').", out errCode, out errMsg);
                        }
                        else
                        {
                            return Fail("type_mismatch", $"Cannot parse '{raw}' as Integer.", out errCode, out errMsg);
                        }
                    }
                    else
                    {
                        return Fail("type_mismatch", "No integer value provided.", out errCode, out errMsg);
                    }

                    if (param.HasValue && param.AsInteger() == targetInt)
                    {
                        return SetOutcome.Unchanged;
                    }
                    return param.Set(targetInt) ? SetOutcome.Applied : Fail("set_failed", $"Parameter.Set({targetInt}) returned false.", out errCode, out errMsg);
                }

                case StorageType.Double:
                {
                    if (item.NewValueNum.HasValue)
                    {
                        double internalVal = ConvertToInternal(item.NewValueNum.Value, item.UnitTypeId, param);
                        if (param.HasValue && Math.Abs(param.AsDouble() - internalVal) < 1e-9)
                        {
                            return SetOutcome.Unchanged;
                        }
                        return param.Set(internalVal) ? SetOutcome.Applied : Fail("set_failed", $"Parameter.Set({internalVal}) returned false.", out errCode, out errMsg);
                    }

                    if (!string.IsNullOrWhiteSpace(item.NewValueText))
                    {
                        string raw = item.NewValueText!.Trim();
                        if (!strictTyped)
                        {
                            if (string.Equals(SafeAsValueString(param), raw, StringComparison.Ordinal))
                                return SetOutcome.Unchanged;
                            if (param.SetValueString(raw))
                                return SetOutcome.Applied;
                        }

                        if (double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                        {
                            double internalVal = ConvertToInternal(parsed, item.UnitTypeId, param);
                            if (param.HasValue && Math.Abs(param.AsDouble() - internalVal) < 1e-9)
                                return SetOutcome.Unchanged;
                            return param.Set(internalVal) ? SetOutcome.Applied : Fail("set_failed", $"Parameter.Set({internalVal}) returned false.", out errCode, out errMsg);
                        }

                        return Fail("type_mismatch", $"Cannot parse '{raw}' as Double or apply via SetValueString.", out errCode, out errMsg);
                    }

                    return Fail("type_mismatch", "No numeric value provided for Double parameter.", out errCode, out errMsg);
                }

                case StorageType.ElementId:
                {
                    ElementId? targetId = null;

                    if (!string.IsNullOrWhiteSpace(item.NewElementUniqueId))
                    {
                        Element? targetElem = doc.GetElement(item.NewElementUniqueId!);
                        if (targetElem != null)
                        {
                            targetId = targetElem.Id;
                        }
                        else if (doc.IsWorkshared && Guid.TryParse(item.NewElementUniqueId, out Guid wsGuid))
                        {
                            foreach (Workset ws in new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset))
                            {
                                if (ws.UniqueId == wsGuid)
                                {
                                    targetId = ElementIdExtensions.FromLongId(ws.Id.IntegerValue);
                                    break;
                                }
                            }
                        }

                        if (targetId == null)
                        {
                            return Fail("not_found", $"Referenced element '{item.NewElementUniqueId}' not found.", out errCode, out errMsg);
                        }
                    }
                    else if (item.NewElementId.HasValue)
                    {
                        targetId = item.NewElementId.Value < 0
                            ? ElementId.InvalidElementId
                            : ElementIdExtensions.FromLongId(item.NewElementId.Value);
                    }
                    else if (!string.IsNullOrWhiteSpace(item.NewValueText) && !strictTyped)
                    {
                        string raw = item.NewValueText!.Trim();
                        if (string.Equals(SafeAsValueString(param), raw, StringComparison.Ordinal))
                            return SetOutcome.Unchanged;
                        return param.SetValueString(raw) ? SetOutcome.Applied : Fail("set_failed", $"SetValueString('{raw}') failed for ElementId parameter.", out errCode, out errMsg);
                    }
                    else
                    {
                        return Fail("type_mismatch", "No ElementId or unique_id provided for ElementId parameter.", out errCode, out errMsg);
                    }

                    ElementId? curId = param.HasValue ? param.AsElementId() : null;
                    long curLong = curId != null ? curId.ToLongId() : -1L;
                    long targetLong = targetId.ToLongId();
                    if (curLong == targetLong)
                    {
                        return SetOutcome.Unchanged;
                    }

                    return param.Set(targetId) ? SetOutcome.Applied : Fail("set_failed", $"Parameter.Set(ElementId({targetLong})) returned false.", out errCode, out errMsg);
                }

                default:
                    return Fail("type_mismatch", $"Unsupported StorageType '{param.StorageType}'.", out errCode, out errMsg);
            }
        }

        private static SetOutcome Fail(string code, string message, out string? errCode, out string? errMsg)
        {
            errCode = code;
            errMsg = message;
            return SetOutcome.Failed;
        }

        private static bool ClearParameter(Parameter param)
        {
            switch (param.StorageType)
            {
                case StorageType.String:
                    return param.Set(string.Empty);
                case StorageType.ElementId:
                    return param.Set(ElementId.InvalidElementId);
                case StorageType.Integer:
                    return param.Set(0);
                case StorageType.Double:
                    return param.Set(0.0);
                default:
                    return false;
            }
        }

        private static bool IsParameterEmpty(Parameter param)
        {
            if (!param.HasValue) return true;
            switch (param.StorageType)
            {
                case StorageType.String:
                    return string.IsNullOrEmpty(param.AsString());
                case StorageType.ElementId:
                    ElementId eid = param.AsElementId();
                    return eid == null || eid == ElementId.InvalidElementId;
                default:
                    return false;
            }
        }

        private static Parameter? FindParameter(Element elem, StagedParamUpdateItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.ParamGuid) && Guid.TryParse(item.ParamGuid, out Guid guid))
            {
                Parameter? p = elem.get_Parameter(guid);
                if (p != null) return p;
            }

            if (!string.IsNullOrWhiteSpace(item.BuiltInParam) &&
                Enum.TryParse<BuiltInParameter>(item.BuiltInParam, true, out BuiltInParameter bip) &&
                bip != BuiltInParameter.INVALID)
            {
                Parameter? p = elem.get_Parameter(bip);
                if (p != null) return p;
            }

            foreach (Parameter p in elem.Parameters)
            {
                if (p != null && p.Id.ToLongId() == item.ParamId)
                {
                    return p;
                }
            }

            if (!string.IsNullOrWhiteSpace(item.ParamName))
            {
                Parameter? p = elem.LookupParameter(item.ParamName);
                if (p != null) return p;
            }

            return null;
        }

        private static bool IsCheckedOutByOther(Document doc, ElementId elementId)
        {
            if (!doc.IsWorkshared) return false;
            try
            {
                return WorksharingUtils.GetCheckoutStatus(doc, elementId) == CheckoutStatus.OwnedByOtherUser;
            }
            catch
            {
                return false;
            }
        }

        private static double ConvertToInternal(double displayValue, string? unitTypeId, Parameter param)
        {
#if REVIT_2019 || REVIT_2020
            if (!string.IsNullOrWhiteSpace(unitTypeId) && Enum.TryParse<DisplayUnitType>(unitTypeId, true, out DisplayUnitType parsedDut))
            {
                try { return UnitUtils.ConvertToInternalUnits(displayValue, parsedDut); } catch { }
            }
            try
            {
                return UnitUtils.ConvertToInternalUnits(displayValue, param.DisplayUnitType);
            }
            catch
            {
                return displayValue;
            }
#else
            if (!string.IsNullOrWhiteSpace(unitTypeId))
            {
                try
                {
                    var ut = new ForgeTypeId(unitTypeId);
                    if (!ut.Empty())
                    {
                        return UnitUtils.ConvertToInternalUnits(displayValue, ut);
                    }
                }
                catch { }
            }

            try
            {
                ForgeTypeId ut = param.GetUnitTypeId();
                if (ut != null && !ut.Empty())
                {
                    return UnitUtils.ConvertToInternalUnits(displayValue, ut);
                }
            }
            catch { }

            return displayValue;
#endif
        }

        private static AppliedParamSnapshot ReadParamSnapshot(string targetUniqueId, long paramId, Parameter param, Units docUnits)
        {
            var snap = new AppliedParamSnapshot
            {
                TargetUniqueId = targetUniqueId,
                ParamId = paramId,
                IsReadOnly = param.IsReadOnly
            };

            if (!param.HasValue) return snap;

            switch (param.StorageType)
            {
                case StorageType.String:
                    snap.ValueText = param.AsString() ?? SafeAsValueString(param);
                    break;

                case StorageType.Integer:
                    int iv = param.AsInteger();
                    snap.ValueNum = iv;
                    snap.ValueText = SafeAsValueString(param) ?? iv.ToString(CultureInfo.InvariantCulture);
                    break;

                case StorageType.Double:
                    double raw = param.AsDouble();
                    double conv = ConvertFromInternalForSnapshot(raw, param, docUnits);
                    if (!double.IsNaN(conv) && !double.IsInfinity(conv)) snap.ValueNum = conv;
                    snap.ValueText = SafeAsValueString(param);
                    break;

                case StorageType.ElementId:
                    ElementId eid = param.AsElementId();
                    long idLong = eid != null ? eid.ToLongId() : -1L;
                    if (idLong != -1L) snap.ValueElementId = idLong;
                    snap.ValueText = SafeAsValueString(param);
                    break;
            }

            return snap;
        }

        private static double ConvertFromInternalForSnapshot(double raw, Parameter param, Units docUnits)
        {
#if REVIT_2019 || REVIT_2020
            try { return UnitUtils.ConvertFromInternalUnits(raw, param.DisplayUnitType); } catch { return raw; }
#elif REVIT_2021
            try
            {
                ForgeTypeId ut = param.GetUnitTypeId();
                return (ut != null && !ut.Empty()) ? UnitUtils.ConvertFromInternalUnits(raw, ut) : raw;
            }
            catch { return raw; }
#else
            try
            {
                ForgeTypeId? dt = param.Definition?.GetDataType();
                if (dt != null && !dt.Empty() && UnitUtils.IsMeasurableSpec(dt))
                {
                    ForgeTypeId ut = docUnits.GetFormatOptions(dt).GetUnitTypeId();
                    if (ut != null && !ut.Empty())
                    {
                        return UnitUtils.ConvertFromInternalUnits(raw, ut);
                    }
                }
            }
            catch { }
            return raw;
#endif
        }

        private static string? SafeAsValueString(Parameter param)
        {
            try { return param.AsValueString(); } catch { return null; }
        }

        private static StagedChangeOutcome MakeOutcome(
            string queue,
            long changeId,
            string targetUniqueId,
            long? paramId,
            string status,
            string? errorCode,
            string? errorMessage)
        {
            return new StagedChangeOutcome
            {
                Queue = queue,
                ChangeId = changeId,
                TargetUniqueId = targetUniqueId,
                ParamId = paramId,
                Status = status,
                ErrorCode = errorCode,
                ErrorMessage = errorMessage
            };
        }

        private static ApplyChangesPluginResult ErrorResult(string code, string message, bool dryRun, Stopwatch sw)
        {
            sw.Stop();
            return new ApplyChangesPluginResult
            {
                Success = false,
                Status = "error",
                ErrorCode = code,
                ErrorMessage = message,
                DryRun = dryRun,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
    }
}
