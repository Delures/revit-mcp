using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Formulas;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Units;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    /// <summary>
    /// Batch family parameter CRUD in the Family Editor.
    /// One transaction for the whole batch: add/remove/update/rename are validated together,
    /// dryRun applies everything and rolls back, onError=rollback is all-or-nothing.
    /// </summary>
    public static class FamilyParametersHandler
    {
        private const string StatusApplied = "applied";
        private const string StatusWouldApply = "would_apply";
        private const string StatusRolledBack = "rolled_back";
        private const string StatusFailed = "failed";
        private const string StatusSkipped = "skipped";
        private const string StatusBlocked = "blocked";
        private const string StatusNotFound = "not_found";
        private const string StatusNotProcessed = "not_processed";

        public static FamilyParametersResult Execute(UIApplication app, FamilyParametersRequest request)
        {
            string action = (request.Action ?? "list").Trim().ToLowerInvariant();

            var result = new FamilyParametersResult
            {
                Action = action,
                DryRun = request.DryRun
            };

            Document? doc = app.ActiveUIDocument?.Document;
            if (doc == null)
            {
                result.Success = false;
                result.ErrorMessage = "No active document.";
                return result;
            }

            if (!doc.IsFamilyDocument)
            {
                result.Success = false;
                result.ErrorMessage = "The active document is not a family document. Open a .rfa in the Family Editor first.";
                return result;
            }

            FamilyManager familyManager = doc.FamilyManager;
            if (familyManager == null)
            {
                result.Success = false;
                result.ErrorMessage = "The family manager is not available for this document.";
                return result;
            }

            if (action == "list")
            {
                ExecuteList(familyManager, request, result);
                return result;
            }

            if (!IsSupportedAction(action))
            {
                result.Success = false;
                result.ErrorMessage = action == "make_reporting"
                    ? $"Action '{action}' is planned but not implemented yet. Available: list, add, remove, update, rename, set_formula, copy."
                    : $"Unknown action '{action}'. Available: list, add, remove, update, rename, set_formula, copy.";
                return result;
            }

            string? onError = Normalize(request.OnError);
            if (onError != null &&
                !string.Equals(onError, "rollback", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(onError, "continue", StringComparison.OrdinalIgnoreCase))
            {
                result.Success = false;
                result.ErrorMessage = $"Unknown onError value '{onError}'. Use 'rollback' (default) or 'continue'.";
                return result;
            }

            // A dry run exists to validate the batch, so by default it keeps going after a failed
            // item. A copy is a best-effort port, so it also continues by default; an explicit
            // onError='rollback' still stops at the first failure.
            bool continueOnError = onError == null
                ? (request.DryRun || action == "copy")
                : string.Equals(onError, "continue", StringComparison.OrdinalIgnoreCase);

            if (action == "copy")
            {
                ExecuteCopy(app, doc, familyManager, request, continueOnError, result);
                return result;
            }

            List<FamilyParameterEditItem> items = request.Items ?? new List<FamilyParameterEditItem>();
            if (items.Count == 0)
            {
                result.Success = false;
                result.ErrorMessage = $"The 'items' list is required for action '{action}'.";
                return result;
            }

            ExecuteBatch(app, doc, familyManager, request, action, items, continueOnError, result);
            return result;
        }

        private static bool IsSupportedAction(string action)
        {
            return action == "add" || action == "remove" || action == "update" ||
                   action == "rename" || action == "set_formula" || action == "copy";
        }

        private static void ExecuteList(FamilyManager familyManager, FamilyParametersRequest request, FamilyParametersResult result)
        {
            List<FamilyParameterInfo> parameters = InspectFamilyHandler.BuildParameters(familyManager, true);

            if (request.Names != null && request.Names.Count > 0)
            {
                var wanted = new HashSet<string>(
                    request.Names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!),
                    StringComparer.OrdinalIgnoreCase);
                parameters = parameters.Where(p => wanted.Contains(p.Name)).ToList();
            }

            result.Parameters = parameters;
            if (request.IncludeDataTypes)
            {
                result.AvailableDataTypes = FamilyDataTypeCatalog.ListCanonicalNames();
            }

            result.Success = true;
        }

        // ---------- copy ----------

        private sealed class CopySourceParameter
        {
            public string Name = string.Empty;
            public bool IsInstance;
            public bool IsShared;
            public bool IsReporting;
            public bool HasFormula;
            public string? SharedGuid;
            public string? Formula;
            public string? DataTypeLabel;

#if REVIT_2019 || REVIT_2020 || REVIT_2021
            public ParameterType ParameterType;
            public BuiltInParameterGroup Group;
#else
            public ForgeTypeId? SpecTypeId;
            public ForgeTypeId? GroupId;
#endif
        }

        private static void ExecuteCopy(
            UIApplication app,
            Document doc,
            FamilyManager familyManager,
            FamilyParametersRequest request,
            bool continueOnError,
            FamilyParametersResult result)
        {
            FamilyParameterCopyRequest? spec = request.Copy;
            if (spec == null)
            {
                result.Success = false;
                result.ErrorMessage = "Action 'copy' requires a 'copy' object: from:{path|document}, optional matchBy, include, exclude, includeFormulas.";
                return;
            }

            string matchBy = (Normalize(spec.MatchBy) ?? "guid").ToLowerInvariant();
            if (matchBy != "guid" && matchBy != "name")
            {
                result.Success = false;
                result.ErrorMessage = $"Unknown matchBy value '{spec.MatchBy}'. Use 'guid' (default) or 'name'.";
                return;
            }

            if (spec.From == null)
            {
                result.Success = false;
                result.ErrorMessage = "copy.from is required: pass from.path for a saved .rfa or from.document for an open family.";
                return;
            }

            bool ownsSource = false;
            Document? source = null;
            List<CopySourceParameter> sourceParameters;

            try
            {
                source = ResolveSourceDocument(app, doc, spec.From, result, out ownsSource);
                if (source == null) return;

                result.Source = DescribeSource(source);
                sourceParameters = ReadSourceParameters(source);

                if (sourceParameters.Count == 0)
                {
                    result.Success = false;
                    result.ErrorMessage = $"The source family '{result.Source}' has no copyable parameters; built-in parameters are skipped.";
                    return;
                }
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"Could not read the source family: {ex.Message}";
                return;
            }
            finally
            {
                // Everything needed from the source is already copied into plain values, so a file
                // we opened ourselves is closed before the transaction starts.
                if (ownsSource && source != null)
                {
                    try { source.Close(false); } catch { }
                }
            }

            var items = new List<FamilyParameterEditItem>(sourceParameters.Count);
            var plan = new List<CopySourceParameter?>(sourceParameters.Count);
            int filtered = 0;

            foreach (CopySourceParameter parameter in sourceParameters)
            {
                bool include = FamilyParameterFilters.ShouldCopy(parameter.Name, spec.Include, spec.Exclude);
                if (!include) filtered++;

                items.Add(new FamilyParameterEditItem
                {
                    Name = parameter.Name,
                    DataType = parameter.DataTypeLabel,
                    Instance = parameter.IsInstance,
                    Formula = spec.IncludeFormulas ? parameter.Formula : null,
                    Shared = parameter.IsShared
                        ? new FamilySharedParameterSpec { Guid = parameter.SharedGuid, Name = parameter.Name }
                        : null
                });
                plan.Add(include ? parameter : null);
            }

            if (filtered == sourceParameters.Count)
            {
                result.Success = false;
                result.ErrorMessage = $"All {sourceParameters.Count} source parameters are excluded by the include/exclude filters.";
                return;
            }

            ExecuteBatch(
                app, doc, familyManager, request, "copy", items, continueOnError, result,
                (index, itemResult) => ApplyCopyItem(app, familyManager, matchBy, plan[index], items[index], itemResult),
                itemResults => ApplyCopyFormulas(doc, familyManager, items, itemResults));
        }

        private static Document? ResolveSourceDocument(
            UIApplication app,
            Document active,
            FamilyCopySource from,
            FamilyParametersResult result,
            out bool owned)
        {
            owned = false;

            if (from.ProcessId.HasValue)
            {
                result.Success = false;
                result.ErrorMessage =
                    "copy.from.processId is not supported: family_parameters runs inside one Revit process. " +
                    "Save the source family and pass from.path, or open it and pass from.document.";
                return null;
            }

            string? path = Normalize(from.Path);
            string? title = Normalize(from.Document);
            if (path == null && title == null)
            {
                result.Success = false;
                result.ErrorMessage = "copy.from needs 'path' (a saved .rfa) or 'document' (a title or path of an open family).";
                return null;
            }

            Document? source;

            if (path != null)
            {
                string fullPath;
                try { fullPath = Path.GetFullPath(path); }
                catch (Exception ex)
                {
                    result.Success = false;
                    result.ErrorMessage = $"Invalid copy.from.path '{path}': {ex.Message}";
                    return null;
                }

                source = FindOpenDocument(app, fullPath, null);
                if (source == null)
                {
                    if (!File.Exists(fullPath))
                    {
                        result.Success = false;
                        result.ErrorMessage = $"Source family '{fullPath}' does not exist.";
                        return null;
                    }

                    try
                    {
                        source = app.Application.OpenDocumentFile(fullPath);
                        owned = true;
                    }
                    catch (Exception ex)
                    {
                        result.Success = false;
                        result.ErrorMessage = $"Could not open the source family '{fullPath}': {ex.Message}";
                        return null;
                    }
                }
            }
            else
            {
                source = FindOpenDocument(app, null, title);
                if (source == null)
                {
                    result.Success = false;
                    result.ErrorMessage = $"No open document matches '{title}'. Open it first or pass copy.from.path.";
                    return null;
                }
            }

            if (!source.IsFamilyDocument)
            {
                result.Success = false;
                result.ErrorMessage = $"The source document '{DescribeSource(source)}' is not a family document (.rfa).";
                return null;
            }

            if (ReferenceEquals(source, active) || SameDocumentPath(source, active))
            {
                result.Success = false;
                result.ErrorMessage = "The source and the destination are the same family document.";
                return null;
            }

            return source;
        }

        private static Document? FindOpenDocument(UIApplication app, string? fullPath, string? title)
        {
            foreach (Document document in app.Application.Documents)
            {
                try
                {
                    if (fullPath != null && HasPath(document, fullPath)) return document;

                    if (title != null)
                    {
                        if (string.Equals(document.Title, title, StringComparison.OrdinalIgnoreCase)) return document;

                        string pathName = document.PathName ?? string.Empty;
                        if (pathName.Length > 0 &&
                            (string.Equals(pathName, title, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(Path.GetFileName(pathName), title, StringComparison.OrdinalIgnoreCase)))
                        {
                            return document;
                        }
                    }
                }
                catch
                {
                    // A document can disappear while the collection is enumerated; skip it.
                }
            }

            return null;
        }

        private static bool HasPath(Document document, string fullPath)
        {
            try
            {
                string path = document.PathName ?? string.Empty;
                if (path.Length == 0) return false;
                return string.Equals(Path.GetFullPath(path), fullPath, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool SameDocumentPath(Document left, Document right)
        {
            try
            {
                string leftPath = left.PathName ?? string.Empty;
                string rightPath = right.PathName ?? string.Empty;
                return leftPath.Length > 0 && rightPath.Length > 0 &&
                       string.Equals(Path.GetFullPath(leftPath), Path.GetFullPath(rightPath), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string DescribeSource(Document source)
        {
            try
            {
                return string.IsNullOrWhiteSpace(source.PathName) ? source.Title : source.PathName;
            }
            catch
            {
                return "(source family)";
            }
        }

        private static List<CopySourceParameter> ReadSourceParameters(Document source)
        {
            var list = new List<CopySourceParameter>();

            FamilyManager? manager = source.FamilyManager;
            if (manager == null) return list;

            foreach (FamilyParameter parameter in manager.Parameters)
            {
                if (IsBuiltInParameter(parameter)) continue;

                Definition? definition;
                try { definition = parameter.Definition; } catch { continue; }
                if (definition == null) continue;

                string? name = definition.Name;
                if (string.IsNullOrWhiteSpace(name)) continue;

                var copy = new CopySourceParameter
                {
                    Name = name!,
                    IsInstance = SafeIsInstance(parameter),
                    IsShared = SafeIsShared(parameter),
                    IsReporting = SafeIsReporting(parameter),
                    Formula = SafeFormula(parameter)
                };
                copy.HasFormula = copy.Formula != null;
                copy.SharedGuid = copy.IsShared ? SafeSharedGuid(parameter) : null;

                InspectFamilyHandler.DescribeDataType(parameter, out string? label, out string? _);
                copy.DataTypeLabel = label;

                try
                {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                    copy.ParameterType = definition.ParameterType;
                    copy.Group = definition.ParameterGroup;
#else
                    copy.SpecTypeId = definition.GetDataType();
                    copy.GroupId = definition.GetGroupTypeId();
#endif
                }
                catch
                {
                    // A missing spec is reported when the parameter is added.
                }

                list.Add(copy);
            }

            return list;
        }

        private static void ApplyCopyItem(
            UIApplication app,
            FamilyManager familyManager,
            string matchBy,
            CopySourceParameter? source,
            FamilyParameterEditItem item,
            FamilyParameterEditResult itemResult)
        {
            if (source == null)
            {
                SetStatus(itemResult, StatusSkipped, "Excluded by the copy filters.");
                return;
            }

            if (source.IsReporting)
            {
                SetStatus(itemResult, StatusSkipped,
                    "Reporting parameters are not copied: the reporting flag comes from a labelled dimension, not from the definition.");
                return;
            }

            FamilyParameter? existing = FindParameter(familyManager, source.Name, null);
            if (existing != null)
            {
                if (matchBy == "name" || SameParameterIdentity(existing, source))
                {
                    SetStatus(itemResult, StatusSkipped, "Already exists in the destination family.");
                    return;
                }

                SetStatus(itemResult, StatusBlocked,
                    "The name is already used by a different parameter in the destination family.");
                return;
            }

            if (matchBy == "guid" && source.IsShared && source.SharedGuid != null)
            {
                FamilyParameter? byGuid = FindParameterByGuid(familyManager, source.SharedGuid);
                if (byGuid != null)
                {
                    string? existingName = null;
                    try { existingName = byGuid.Definition?.Name; } catch { }
                    SetStatus(itemResult, StatusSkipped,
                        $"The same shared parameter (GUID {source.SharedGuid}) already exists as '{(string.IsNullOrEmpty(existingName) ? "(unnamed)" : existingName)}'.");
                    return;
                }
            }

            FamilyParameter parameter;

            try
            {
                if (source.IsShared)
                {
                    ExternalDefinition? definition = FindSharedDefinition(app.Application, source.SharedGuid, source.Name);
                    if (definition == null)
                    {
                        SetStatus(itemResult, StatusBlocked,
                            $"Shared parameter '{source.Name}'{(source.SharedGuid == null ? string.Empty : $" ({source.SharedGuid})")} " +
                            "was not found in the shared parameter file. Check Manage > Shared Parameters.");
                        return;
                    }

#if REVIT_2019 || REVIT_2020 || REVIT_2021
                    parameter = familyManager.AddParameter(definition, source.Group, source.IsInstance);
#else
                    ForgeTypeId group = source.GroupId ?? GroupTypeId.Data;
                    parameter = familyManager.AddParameter(definition, group, source.IsInstance);
#endif
                }
                else
                {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                    parameter = familyManager.AddParameter(source.Name, source.Group, source.ParameterType, source.IsInstance);
#else
                    if (source.SpecTypeId == null)
                    {
                        SetStatus(itemResult, StatusFailed, "The source parameter has no data type and cannot be re-created.");
                        return;
                    }

                    ForgeTypeId group = source.GroupId ?? GroupTypeId.Data;
                    parameter = familyManager.AddParameter(source.Name, group, source.SpecTypeId, source.IsInstance);
#endif
                }
            }
            catch (Exception ex)
            {
                SetStatus(itemResult, StatusFailed, ex.Message);
                return;
            }

            itemResult.ParameterId = parameter.Id.ToLongId();
            itemResult.Name = parameter.Definition?.Name ?? source.Name;
            itemResult.DataType = source.DataTypeLabel;
            itemResult.Formula = item.Formula;
            itemResult.Status = StatusApplied;
            itemResult.Message = source.HasFormula && item.Formula == null
                ? "Copied without its formula (includeFormulas=false)."
                : "Copied.";
        }

        private static bool SameParameterIdentity(FamilyParameter existing, CopySourceParameter source)
        {
            if (!source.IsShared || source.SharedGuid == null)
            {
                return !SafeIsShared(existing);
            }

            return string.Equals(SafeSharedGuid(existing), source.SharedGuid, StringComparison.OrdinalIgnoreCase);
        }

        private static FamilyParameter? FindParameterByGuid(FamilyManager familyManager, string guid)
        {
            foreach (FamilyParameter parameter in familyManager.Parameters)
            {
                if (!SafeIsShared(parameter)) continue;
                if (string.Equals(SafeSharedGuid(parameter), guid, StringComparison.OrdinalIgnoreCase)) return parameter;
            }

            return null;
        }

        private static void ApplyCopyFormulas(
            Document doc,
            FamilyManager familyManager,
            List<FamilyParameterEditItem> items,
            List<FamilyParameterEditResult> results)
        {
            for (int i = 0; i < items.Count && i < results.Count; i++)
            {
                FamilyParameterEditResult result = results[i];
                if (result.Status != StatusApplied) continue;
                if (string.IsNullOrWhiteSpace(items[i].Formula)) continue;

                var formulaResult = new FamilyParameterEditResult
                {
                    Index = i,
                    Name = items[i].Name,
                    Status = StatusNotProcessed
                };

                try
                {
                    ApplySetFormula(doc, familyManager, items[i], formulaResult);
                }
                catch (Exception ex)
                {
                    formulaResult.Status = StatusFailed;
                    formulaResult.Message = ex.Message;
                }

                result.Formula = formulaResult.Formula;
                result.FormulaType = formulaResult.FormulaType;

                if (formulaResult.Status == StatusApplied)
                {
                    result.Message = "Copied with its formula.";
                }
                else
                {
                    // The parameter itself is copied; a formula that cannot be applied is a warning.
                    result.Message = "Copied; the formula was skipped.";
                    AddWarning(result, $"Formula was not copied: {formulaResult.Message}");
                }

                if (formulaResult.Warnings != null)
                {
                    foreach (string warning in formulaResult.Warnings)
                    {
                        AddWarning(result, warning);
                    }
                }
            }
        }

        private static void ExecuteBatch(
            UIApplication app,
            Document doc,
            FamilyManager familyManager,
            FamilyParametersRequest request,
            string action,
            List<FamilyParameterEditItem> items,
            bool continueOnError,
            FamilyParametersResult result,
            Action<int, FamilyParameterEditResult>? applyOverride = null,
            Action<List<FamilyParameterEditResult>>? afterLoop = null)
        {
            var itemResults = new List<FamilyParameterEditResult>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                itemResults.Add(new FamilyParameterEditResult
                {
                    Index = i,
                    Name = items[i] == null ? null : items[i].Name,
                    Status = StatusNotProcessed
                });
            }
            result.Items = itemResults;

            var warningContext = new WarningCollectorContext();
            int firstFailureIndex = -1;
            bool transactionEndedByRevit = false;

            string txName = HumanFriendlyNaming.ResolveTransactionName(
                request.TransactionName, action, "family parameters");

            using (var trans = new Transaction(doc, txName))
            {
                var failureOptions = trans.GetFailureHandlingOptions();
                failureOptions.SetFailuresPreprocessor(new SmartFailuresPreprocessor(warningContext));
                failureOptions.SetClearAfterRollback(true);
                trans.SetFailureHandlingOptions(failureOptions);

                trans.Start();

                for (int i = 0; i < items.Count; i++)
                {
                    FamilyParameterEditResult itemResult = itemResults[i];

                    if (items[i] == null)
                    {
                        itemResult.Status = StatusFailed;
                        itemResult.Message = "Item is null.";
                        if (!continueOnError)
                        {
                            firstFailureIndex = i;
                            break;
                        }
                        continue;
                    }

                    if (trans.GetStatus() != TransactionStatus.Started)
                    {
                        // Revit rolled the transaction back on an unresolved failure. Items already
                        // marked "applied" are re-marked below; the rest never ran.
                        transactionEndedByRevit = true;
                        break;
                    }

                    try
                    {
                        if (applyOverride != null)
                        {
                            applyOverride(i, itemResult);
                        }
                        else
                        {
                            ApplyItem(app, doc, familyManager, action, items[i], itemResult);
                        }
                    }
                    catch (Exception ex)
                    {
                        itemResult.Status = StatusFailed;
                        itemResult.Message = ex.Message;
                    }

                    if (IsFailure(itemResult.Status) && !continueOnError)
                    {
                        firstFailureIndex = i;
                        break;
                    }
                }

                if (afterLoop != null && firstFailureIndex < 0 && trans.GetStatus() == TransactionStatus.Started)
                {
                    afterLoop(itemResults);
                }

                if (trans.GetStatus() != TransactionStatus.Started)
                {
                    transactionEndedByRevit = true;
                }

                bool aborted = firstFailureIndex >= 0;
                bool rollback = request.DryRun || aborted || transactionEndedByRevit;

                if (rollback)
                {
                    if (trans.GetStatus() == TransactionStatus.Started)
                    {
                        trans.RollBack();
                    }

                    foreach (FamilyParameterEditResult itemResult in itemResults)
                    {
                        if (itemResult.Status != StatusApplied) continue;

                        itemResult.Status = request.DryRun && !aborted && !transactionEndedByRevit
                            ? StatusWouldApply
                            : StatusRolledBack;
                    }

                    if (request.DryRun)
                    {
                        result.ErrorMessage = transactionEndedByRevit
                            ? "Dry run: Revit rolled back the transaction on an unresolved failure (see warnings)."
                            : null;
                    }
                    else if (transactionEndedByRevit)
                    {
                        result.ErrorMessage = "Revit rolled back the whole transaction on an unresolved failure (see warnings).";
                    }
                    else if (aborted)
                    {
                        string failingName = items[firstFailureIndex] == null
                            ? "(null item)"
                            : (items[firstFailureIndex].Name ?? "(unnamed)");
                        result.ErrorMessage = $"Batch rolled back at item #{firstFailureIndex + 1} ('{failingName}').";
                    }
                }
                else
                {
                    TransactionStatus committed = trans.Commit();
                    if (committed != TransactionStatus.Committed)
                    {
                        foreach (FamilyParameterEditResult itemResult in itemResults)
                        {
                            if (itemResult.Status == StatusApplied) itemResult.Status = StatusRolledBack;
                        }
                        result.ErrorMessage = $"Commit failed with status {committed}.";
                    }
                }
            }

            IReadOnlyList<WarningRecord> warnings = warningContext.GetWarnings();
            if (warnings.Count > 0)
            {
                result.Warnings = new List<WarningRecord>(warnings);
            }

            Summarize(itemResults, result);
            result.Success = result.TotalFailed == 0 && string.IsNullOrEmpty(result.ErrorMessage);
        }

        private static bool IsFailure(string status)
        {
            return status == StatusFailed || status == StatusBlocked || status == StatusNotFound;
        }

        private static void Summarize(List<FamilyParameterEditResult> items, FamilyParametersResult result)
        {
            result.TotalApplied = items.Count(i => i.Status == StatusApplied || i.Status == StatusWouldApply);
            result.TotalFailed = items.Count(i => IsFailure(i.Status));
            result.TotalSkipped = items.Count - result.TotalApplied - result.TotalFailed;
        }

        private static void ApplyItem(
            UIApplication app,
            Document doc,
            FamilyManager familyManager,
            string action,
            FamilyParameterEditItem item,
            FamilyParameterEditResult itemResult)
        {
            switch (action)
            {
                case "add":
                    ApplyAdd(app, familyManager, item, itemResult);
                    break;
                case "remove":
                    ApplyRemove(doc, familyManager, item, itemResult);
                    break;
                case "update":
                    ApplyUpdate(familyManager, item, itemResult);
                    break;
                case "rename":
                    ApplyRename(familyManager, item, itemResult);
                    break;
                case "set_formula":
                    ApplySetFormula(doc, familyManager, item, itemResult);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported action '{action}'.");
            }
        }

        // ---------- add ----------

        private static void ApplyAdd(
            UIApplication app,
            FamilyManager familyManager,
            FamilyParameterEditItem item,
            FamilyParameterEditResult itemResult)
        {
            string? name = Normalize(item.Name);
            if (name == null)
            {
                SetStatus(itemResult, StatusFailed, "Parameter 'name' is required for 'add'.");
                return;
            }

            if (FindParameter(familyManager, name, item.Id) != null)
            {
                SetStatus(itemResult, StatusBlocked, $"A family parameter named '{name}' already exists.");
                return;
            }

            bool isInstance = item.Instance ?? false;
            FamilyParameter parameter;

            try
            {
                if (item.Shared != null)
                {
                    parameter = AddSharedParameter(app, familyManager, item, name, isInstance);
                }
                else
                {
                    string? dataType = Normalize(item.DataType);
                    if (dataType == null)
                    {
                        SetStatus(itemResult, StatusFailed,
                            "'dataType' is required for a non-shared parameter. Pass a label or TypeId from inspect_family parameters[].dataType / dataTypeId.");
                        return;
                    }

                    parameter = AddRegularParameter(familyManager, name, item, dataType, isInstance);
                }
            }
            catch (Exception ex)
            {
                SetStatus(itemResult, StatusFailed, ex.Message);
                return;
            }

            itemResult.ParameterId = parameter.Id.ToLongId();
            itemResult.Name = parameter.Definition?.Name ?? name;
            InspectFamilyHandler.DescribeDataType(parameter, out string? label, out string? _);
            itemResult.DataType = label ?? item.DataType;
            itemResult.Status = StatusApplied;

            // The parameter exists even if a value cannot be set (wrong unit for the spec, no
            // family type, ...). That is a warning, not a failed add.
            try
            {
                ApplyItemValues(familyManager, parameter, item, itemResult);
            }
            catch (Exception ex)
            {
                AddWarning(itemResult, $"Parameter added, but values were not set: {ex.Message}");
            }
        }

#if REVIT_2019 || REVIT_2020 || REVIT_2021
        private static FamilyParameter AddRegularParameter(
            FamilyManager familyManager,
            string name,
            FamilyParameterEditItem item,
            string dataType,
            bool isInstance)
        {
            if (!FamilyDataTypeCatalog.TryResolve(dataType, out ParameterType parameterType))
            {
                throw new InvalidOperationException(
                    $"Unknown data type '{dataType}'. Use a label from inspect_family parameters[].dataType, " +
                    "a ParameterType name, or call family_parameters list with includeDataTypes=true.");
            }

            BuiltInParameterGroup group = FamilyGroupCatalog.Resolve(item.Group);
            return familyManager.AddParameter(name, group, parameterType, isInstance);
        }
#else
        private static FamilyParameter AddRegularParameter(
            FamilyManager familyManager,
            string name,
            FamilyParameterEditItem item,
            string dataType,
            bool isInstance)
        {
            if (!FamilyDataTypeCatalog.TryResolve(dataType, out ForgeTypeId specTypeId))
            {
                throw new InvalidOperationException(
                    $"Unknown data type '{dataType}'. Use a label or spec TypeId from inspect_family " +
                    "parameters[].dataType / dataTypeId, or call family_parameters list with includeDataTypes=true.");
            }

            ForgeTypeId group = FamilyGroupCatalog.Resolve(item.Group);
            return familyManager.AddParameter(name, group, specTypeId, isInstance);
        }
#endif

        private static FamilyParameter AddSharedParameter(
            UIApplication app,
            FamilyManager familyManager,
            FamilyParameterEditItem item,
            string name,
            bool isInstance)
        {
            string? guidText = Normalize(item.Shared!.Guid);
            string? definitionName = Normalize(item.Shared!.Name) ?? name;

            if (guidText != null && !Guid.TryParse(guidText, out _))
            {
                throw new InvalidOperationException($"Shared parameter GUID '{guidText}' is not a valid GUID.");
            }

            ExternalDefinition? definition = FindSharedDefinition(app.Application, guidText, definitionName);
            if (definition == null)
            {
                string file = string.Empty;
                try { file = app.Application.SharedParametersFilename ?? string.Empty; } catch { }

                throw new InvalidOperationException(
                    $"Shared parameter '{definitionName}'{(guidText == null ? string.Empty : $" ({guidText})")} was not found" +
                    (string.IsNullOrWhiteSpace(file)
                        ? " - no shared parameter file is configured in Revit (Manage > Shared Parameters)."
                        : $" in '{file}'."));
            }

            var group = FamilyGroupCatalog.Resolve(item.Group);
            return familyManager.AddParameter(definition, group, isInstance);
        }

        private static ExternalDefinition? FindSharedDefinition(Application app, string? guidText, string name)
        {
            DefinitionFile? file;
            try { file = app.OpenSharedParameterFile(); }
            catch { return null; }

            if (file == null) return null;

            Guid? guid = null;
            if (!string.IsNullOrWhiteSpace(guidText) && Guid.TryParse(guidText, out Guid parsed))
            {
                guid = parsed;
            }

            foreach (DefinitionGroup group in file.Groups)
            {
                foreach (Definition definition in group.Definitions)
                {
                    ExternalDefinition? external = definition as ExternalDefinition;
                    if (external == null) continue;

                    if (guid.HasValue)
                    {
                        if (external.GUID == guid.Value) return external;
                    }
                    else if (string.Equals(external.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return external;
                    }
                }
            }

            return null;
        }

        // ---------- update ----------

        private static void ApplyUpdate(
            FamilyManager familyManager,
            FamilyParameterEditItem item,
            FamilyParameterEditResult itemResult)
        {
            FamilyParameter? parameter = FindParameter(familyManager, item.Name, item.Id);
            if (parameter == null)
            {
                SetStatus(itemResult, StatusNotFound, $"Family parameter '{DescribeTarget(item)}' was not found.");
                return;
            }

            itemResult.ParameterId = parameter.Id.ToLongId();
            itemResult.Name = parameter.Definition?.Name ?? itemResult.Name;
            InspectFamilyHandler.DescribeDataType(parameter, out string? label, out string? _);
            itemResult.DataType = label;

            if (IsDeterminedByFormula(parameter, out string? formula))
            {
                SetStatus(itemResult, StatusBlocked,
                    $"Parameter is determined by the formula '{formula}'. Change the formula instead of the value.");
                return;
            }

            if (SafeIsReporting(parameter))
            {
                SetStatus(itemResult, StatusBlocked,
                    "Parameter is reporting: its value is driven by the dimension it labels and cannot be set.");
                return;
            }

            if (parameter.StorageType == StorageType.ElementId)
            {
                SetStatus(itemResult, StatusBlocked,
                    "FamilyType/ElementId parameters are not supported by family_parameters yet.");
                return;
            }

            bool hasValue = item.Value != null;
            bool hasValues = item.Values != null && item.Values.Count > 0;
            if (!hasValue && !hasValues)
            {
                SetStatus(itemResult, StatusSkipped, "No 'value' or 'values' supplied.");
                return;
            }

            if (familyManager.CurrentType == null)
            {
                SetStatus(itemResult, StatusBlocked,
                    "The family has no type; create a type before setting parameter values.");
                return;
            }

            ApplyItemValues(familyManager, parameter, item, itemResult);
            itemResult.Status = StatusApplied;
        }

        // ---------- rename ----------

        private static void ApplyRename(
            FamilyManager familyManager,
            FamilyParameterEditItem item,
            FamilyParameterEditResult itemResult)
        {
            FamilyParameter? parameter = FindParameter(familyManager, item.Name, item.Id);
            if (parameter == null)
            {
                SetStatus(itemResult, StatusNotFound, $"Family parameter '{DescribeTarget(item)}' was not found.");
                return;
            }

            itemResult.ParameterId = parameter.Id.ToLongId();
            itemResult.Name = parameter.Definition?.Name ?? itemResult.Name;

            string? newName = Normalize(item.NewName);
            if (newName == null)
            {
                SetStatus(itemResult, StatusFailed, "'newName' is required for 'rename'.");
                return;
            }

            string currentName = parameter.Definition?.Name ?? string.Empty;
            if (string.Equals(currentName, newName, StringComparison.Ordinal))
            {
                SetStatus(itemResult, StatusSkipped, "Name is unchanged.");
                return;
            }

            if (SafeIsShared(parameter))
            {
                SetStatus(itemResult, StatusBlocked,
                    "Shared parameters cannot be renamed: the name comes from the shared parameter definition.");
                return;
            }

            if (IsBuiltInParameter(parameter))
            {
                SetStatus(itemResult, StatusBlocked,
                    "Built-in parameters cannot be renamed.");
                return;
            }

            if (FindParameter(familyManager, newName, null) != null)
            {
                SetStatus(itemResult, StatusBlocked, $"A family parameter named '{newName}' already exists.");
                return;
            }

            familyManager.RenameParameter(parameter, newName);
            itemResult.Status = StatusApplied;
            itemResult.Message = $"'{currentName}' -> '{newName}'.";
        }

        // ---------- set_formula ----------

        private static void ApplySetFormula(
            Document doc,
            FamilyManager familyManager,
            FamilyParameterEditItem item,
            FamilyParameterEditResult itemResult)
        {
            FamilyParameter? parameter = FindParameter(familyManager, item.Name, item.Id);
            if (parameter == null)
            {
                SetStatus(itemResult, StatusNotFound, $"Family parameter '{DescribeTarget(item)}' was not found.");
                return;
            }

            itemResult.ParameterId = parameter.Id.ToLongId();
            itemResult.Name = parameter.Definition?.Name ?? itemResult.Name;
            InspectFamilyHandler.DescribeDataType(parameter, out string? dataTypeLabel, out string? _);
            itemResult.DataType = dataTypeLabel;

            string? formula = item.Formula == null ? null : item.Formula!.Trim();
            if (formula != null && formula.Length == 0) formula = null;
            itemResult.Formula = formula;

            if (IsBuiltInParameter(parameter))
            {
                SetStatus(itemResult, StatusBlocked, "Built-in parameters cannot have formulas.");
                return;
            }

            if (SafeIsReporting(parameter))
            {
                SetStatus(itemResult, StatusBlocked,
                    "A reporting parameter is driven by its dimension. Remove the dimension label before assigning a formula.");
                return;
            }

            if (parameter.StorageType == StorageType.ElementId)
            {
                SetStatus(itemResult, StatusBlocked, "FamilyType/ElementId parameters cannot have formulas.");
                return;
            }

            if (familyManager.CurrentType == null)
            {
                SetStatus(itemResult, StatusBlocked,
                    "The family has no type; create a type before assigning a formula (Revit requires one).");
                return;
            }

            if (formula == null)
            {
                // Clearing a formula is always valid and needs no analysis.
                try
                {
                    // RevitAPI.xml: pass null to clean the formula; an empty string is not documented.
                    familyManager.SetFormula(parameter, null);
                }
                catch (Exception ex)
                {
                    SetStatus(itemResult, StatusFailed, $"Could not clear the formula: {ex.Message}");
                    return;
                }

                itemResult.Status = StatusApplied;
                itemResult.Message = "Formula cleared.";
                return;
            }

            string targetDimension = DimensionOf(parameter);
            List<FormulaParameterInfo> parameters = BuildFormulaParameterList(familyManager);
            string parameterName = parameter.Definition?.Name ?? string.Empty;

            FormulaAnalysis analysis = FamilyFormulaAnalyzer.Analyze(
                formula, targetDimension, parameters, parameterName);
            itemResult.FormulaType = analysis.ResultDimension;
            AddAnalysisWarnings(itemResult, analysis);

            if (analysis.HasBlockingIssues)
            {
                SetStatus(itemResult, StatusFailed,
                    BuildIssueMessage("Revit will reject the formula", analysis.PrimaryIssue));
                return;
            }

            // Revit cannot store a type-level value that varies per instance: a type parameter
            // formula may reference type parameters only. Revit's own rejection names no cause.
            if (!SafeIsInstance(parameter))
            {
                List<string> instanceRefs = analysis.ReferencedParameters
                    .Where(p => p.IsInstance)
                    .Select(p => p.Name)
                    .ToList();

                if (instanceRefs.Count > 0)
                {
                    SetStatus(itemResult, StatusBlocked,
                        $"A type parameter's formula cannot reference instance parameter(s): {string.Join(", ", instanceRefs)}. " +
                        $"Set 'instance: true' on '{parameterName}', or reference type parameters only.");
                    return;
                }
            }

            try
            {
                familyManager.SetFormula(parameter, formula);
            }
            catch (Exception ex)
            {
                string message = $"Revit rejected the formula: {ex.Message}";
                string? culprit = ProbeFragments(doc, familyManager, parameter, analysis, parameters, targetDimension);
                if (culprit != null)
                {
                    message += $" The subexpression '{culprit}' is rejected too.";
                }
                else if (analysis.Warnings.Count == 0)
                {
                    message += " Check that every referenced parameter has the expected data type and that no parameter forms a cycle.";
                }

                SetStatus(itemResult, StatusFailed, message);
                return;
            }

            itemResult.Status = StatusApplied;
            itemResult.Message = analysis.ResultDimension == null
                ? "Formula set."
                : $"Formula set; the result is {DescribeDimension(analysis.ResultDimension)}.";
        }

        /// <summary>
        /// Localizes a Revit rejection by re-testing subexpressions on a temporary parameter with
        /// the same data type. The whole probe lives in a subtransaction that is always rolled back,
        /// so no scratch parameter survives. Only fragments that the analyzer considers clean and
        /// dimensionally compatible are probed, otherwise a context-dependent fragment (e.g. the
        /// condition of an if()) would be blamed for a type mismatch with the target parameter.
        /// </summary>
        private static string? ProbeFragments(
            Document doc,
            FamilyManager familyManager,
            FamilyParameter target,
            FormulaAnalysis analysis,
            List<FormulaParameterInfo> parameters,
            string targetDimension)
        {
            if (analysis.Fragments.Count == 0) return null;

            var probes = new SubTransaction(doc);
            try
            {
                if (probes.Start() != TransactionStatus.Started) return null;

                FamilyParameter? scratch = TryAddScratchParameter(familyManager, target);
                if (scratch == null)
                {
                    probes.RollBack();
                    return null;
                }

                string? culprit = null;
                int attempts = 0;
                foreach (FormulaFragment fragment in analysis.Fragments)
                {
                    if (attempts++ >= 12) break;
                    if (string.IsNullOrWhiteSpace(fragment.Text)) continue;

                    FormulaAnalysis check = FamilyFormulaAnalyzer.Analyze(
                        fragment.Text, targetDimension, parameters, null);
                    if (check.HasBlockingIssues || check.Warnings.Count > 0) continue;

                    try
                    {
                        familyManager.SetFormula(scratch, fragment.Text);
                    }
                    catch
                    {
                        culprit = fragment.Text;
                        break;
                    }
                }

                probes.RollBack();
                return culprit;
            }
            catch
            {
                try
                {
                    if (probes.GetStatus() == TransactionStatus.Started) probes.RollBack();
                }
                catch
                {
                    // The outer transaction still owns the failure; nothing else to do here.
                }

                return null;
            }
        }

        private static FamilyParameter? TryAddScratchParameter(FamilyManager familyManager, FamilyParameter target)
        {
            string name = "__formula_probe";
            int suffix = 0;
            while (FindParameter(familyManager, name, null) != null)
            {
                suffix++;
                name = "__formula_probe_" + suffix.ToString(CultureInfo.InvariantCulture);
            }

            try
            {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                ParameterType parameterType = target.Definition.ParameterType;
                return familyManager.AddParameter(name, BuiltInParameterGroup.PG_DATA, parameterType, false);
#else
                ForgeTypeId specTypeId = target.Definition.GetDataType();
                return familyManager.AddParameter(name, GroupTypeId.Data, specTypeId, false);
#endif
            }
            catch
            {
                return null;
            }
        }

        private static List<FormulaParameterInfo> BuildFormulaParameterList(FamilyManager familyManager)
        {
            var list = new List<FormulaParameterInfo>();

            foreach (FamilyParameter parameter in familyManager.Parameters)
            {
                string? name = parameter.Definition?.Name;
                if (string.IsNullOrEmpty(name)) continue;

                list.Add(new FormulaParameterInfo
                {
                    Name = name!,
                    Dimension = DimensionOf(parameter),
                    IsReporting = SafeIsReporting(parameter),
                    IsInstance = SafeIsInstance(parameter)
                });
            }

            return list;
        }

        private static string DimensionOf(FamilyParameter parameter)
        {
            InspectFamilyHandler.DescribeDataType(parameter, out string? label, out string? raw);
            return FormulaDimensions.FromSpec(raw, label);
        }

        private static void AddAnalysisWarnings(FamilyParameterEditResult itemResult, FormulaAnalysis analysis)
        {
            foreach (FormulaIssue warning in analysis.Warnings)
            {
                string text = warning.Message;
                if (!string.IsNullOrEmpty(warning.Node)) text += $" (at '{warning.Node}')";
                AddWarning(itemResult, text);
            }
        }

        private static string BuildIssueMessage(string prefix, FormulaIssue? issue)
        {
            if (issue == null) return prefix + ".";

            string text = prefix + ": " + issue.Message;
            if (!string.IsNullOrEmpty(issue.Node)) text += $" (at '{issue.Node}')";
            return text;
        }

        private static string DescribeDimension(string dimension)
        {
            switch (dimension)
            {
                case FormulaDimensions.Number: return "a unitless Number";
                case FormulaDimensions.Length: return "a Length";
                case FormulaDimensions.Area: return "an Area";
                case FormulaDimensions.Volume: return "a Volume";
                case FormulaDimensions.Angle: return "an Angle";
                case FormulaDimensions.Boolean: return "Yes/No";
                case FormulaDimensions.Text: return "Text";
                default: return "an unknown type";
            }
        }

        // ---------- remove ----------

        private static void ApplyRemove(
            Document doc,
            FamilyManager familyManager,
            FamilyParameterEditItem item,
            FamilyParameterEditResult itemResult)
        {
            FamilyParameter? parameter = FindParameter(familyManager, item.Name, item.Id);
            if (parameter == null)
            {
                SetStatus(itemResult, StatusNotFound, $"Family parameter '{DescribeTarget(item)}' was not found.");
                return;
            }

            itemResult.ParameterId = parameter.Id.ToLongId();
            itemResult.Name = parameter.Definition?.Name ?? itemResult.Name;

            if (IsBuiltInParameter(parameter))
            {
                SetStatus(itemResult, StatusBlocked,
                    "Built-in parameters cannot be removed (Revit API restriction).");
                return;
            }

            List<string> dependencies = CollectDependencies(doc, familyManager, parameter);
            if (dependencies.Count > 0 && !(item.Force ?? false))
            {
                itemResult.Dependencies = dependencies;
                SetStatus(itemResult, StatusBlocked,
                    "Parameter is referenced. Pass force=true to remove it; Revit removes dependent formulas automatically.");
                return;
            }

            if (dependencies.Count > 0)
            {
                itemResult.Dependencies = dependencies;
                AddWarning(itemResult,
                    "Dependent formulas were removed by Revit and dimension labels were unbound.");
            }

            familyManager.RemoveParameter(parameter);
            itemResult.Status = StatusApplied;
        }

        private static List<string> CollectDependencies(
            Document doc,
            FamilyManager familyManager,
            FamilyParameter target)
        {
            var dependencies = new List<string>();
            string name = target.Definition?.Name ?? string.Empty;

            if (name.Length > 0)
            {
                var token = new Regex(
                    @"(?<![\w])" + Regex.Escape(name) + @"(?![\w])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

                foreach (FamilyParameter other in familyManager.Parameters)
                {
                    if (SameParameter(other, target)) continue;

                    string? formula = SafeFormula(other);
                    if (string.IsNullOrWhiteSpace(formula)) continue;
                    if (!token.IsMatch(formula!)) continue;

                    dependencies.Add($"formula: {other.Definition?.Name} = {formula}");
                }
            }

            foreach (View view in GetViews(doc))
            {
                List<Element> dimensions;
                try
                {
                    dimensions = new FilteredElementCollector(doc, view.Id)
                        .OfClass(typeof(Dimension))
                        .ToElements()
                        .ToList();
                }
                catch
                {
                    continue;
                }

                foreach (Dimension dimension in dimensions.Cast<Dimension>())
                {
                    try
                    {
                        FamilyParameter? label = dimension.FamilyLabel;
                        if (label == null || !SameParameter(label, target)) continue;

                        dependencies.Add(
                            $"dimension: id {dimension.Id.ToLongId()} in view '{view.Name}'");
                    }
                    catch
                    {
                        // Unlabelled dimensions throw "This dimension can not be labeled".
                    }
                }
            }

            return dependencies;
        }

        private static IEnumerable<View> GetViews(Document doc)
        {
            return new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .Where(v => !v.IsTemplate)
                .OrderBy(v => v.Id.ToLongId());
        }

        // ---------- values ----------

        private static void ApplyItemValues(
            FamilyManager familyManager,
            FamilyParameter parameter,
            FamilyParameterEditItem item,
            FamilyParameterEditResult itemResult)
        {
            bool hasSingle = item.Value != null;
            bool hasPerType = item.Values != null && item.Values.Count > 0;

            if (!hasSingle && !hasPerType) return;

            if (familyManager.CurrentType == null)
            {
                throw new InvalidOperationException(
                    "The family has no type; create a type before setting parameter values.");
            }

            var resolved = new List<KeyValuePair<FamilyType, object?>>();
            if (hasPerType)
            {
                var missing = new List<string>();
                foreach (KeyValuePair<string, object?> entry in item.Values!)
                {
                    FamilyType? type = FindType(familyManager, entry.Key);
                    if (type == null)
                    {
                        missing.Add(entry.Key);
                        continue;
                    }

                    resolved.Add(new KeyValuePair<FamilyType, object?>(type, entry.Value));
                }

                if (missing.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Unknown family type(s): {string.Join(", ", missing)}. " +
                        $"Available types: {DescribeTypes(familyManager)}.");
                }
            }

            FamilyType? originalType = familyManager.CurrentType;
            try
            {
                if (hasSingle)
                {
                    SetValue(familyManager, parameter, item.Value, item.Unit);
                }

                foreach (KeyValuePair<FamilyType, object?> entry in resolved)
                {
                    familyManager.CurrentType = entry.Key;
                    SetValue(familyManager, parameter, entry.Value, item.Unit);
                }
            }
            finally
            {
                if (originalType != null)
                {
                    try { familyManager.CurrentType = originalType; } catch { }
                }
            }
        }

        private static void SetValue(
            FamilyManager familyManager,
            FamilyParameter parameter,
            object? rawValue,
            string? unit)
        {
            switch (parameter.StorageType)
            {
                case StorageType.Double:
                {
                    double value = ToDouble(rawValue);
                    string? normalizedUnit = ValidateUnit(unit);
                    familyManager.Set(parameter, RevitUnitConverter.ConvertToInternal(value, normalizedUnit));
                    break;
                }
                case StorageType.Integer:
                {
                    RejectUnit(unit);
                    familyManager.Set(parameter, ToInt(rawValue));
                    break;
                }
                case StorageType.String:
                {
                    RejectUnit(unit);
                    familyManager.Set(parameter, ToText(rawValue));
                    break;
                }
                default:
                    throw new InvalidOperationException(
                        $"Storage type {parameter.StorageType} is not supported by family_parameters.");
            }
        }

        private static string? ValidateUnit(string? unit)
        {
            if (string.IsNullOrWhiteSpace(unit)) return null;

            switch (unit!.Trim().ToLowerInvariant())
            {
                case "mm":
                case "cm":
                case "m":
                case "in":
                case "ft":
                case "m2":
                case "mm2":
                case "m3":
                case "deg":
                case "rad":
                    return unit!.Trim().ToLowerInvariant();
                default:
                    throw new ArgumentException(
                        $"Unknown unit '{unit}'. Use mm, cm, m, in, ft, m2, mm2, m3, deg or rad. " +
                        "Omit 'unit' to pass a value in Revit internal units.");
            }
        }

        private static void RejectUnit(string? unit)
        {
            if (!string.IsNullOrWhiteSpace(unit))
            {
                throw new ArgumentException("'unit' is only supported for numeric (double) parameters.");
            }
        }

        private static double ToDouble(object? value)
        {
            if (value is JsonElement element)
            {
                switch (element.ValueKind)
                {
                    case JsonValueKind.Number:
                        return element.GetDouble();
                    case JsonValueKind.String:
                    {
                        string? text = element.GetString();
                        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                        {
                            return parsed;
                        }

                        throw new ArgumentException(
                            $"'{text}' is not a number. Pass the number in 'value' and the unit in 'unit' (e.g. value=17300, unit=\"mm\").");
                    }
                    case JsonValueKind.True:
                        return 1;
                    case JsonValueKind.False:
                        return 0;
                    default:
                        throw new ArgumentException(
                            $"Unsupported JSON value '{element.ValueKind}' for a numeric parameter.");
                }
            }

            if (value is bool flag) return flag ? 1 : 0;
            if (value == null) throw new ArgumentException("Value is null.");

            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        private static int ToInt(object? value)
        {
            return (int)Math.Round(ToDouble(value), MidpointRounding.AwayFromZero);
        }

        private static string ToText(object? value)
        {
            if (value is JsonElement element)
            {
                return element.ValueKind == JsonValueKind.String
                    ? element.GetString() ?? string.Empty
                    : element.ToString();
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        // ---------- lookup helpers ----------

        private static FamilyParameter? FindParameter(FamilyManager familyManager, string? name, long? id)
        {
            if (id.HasValue)
            {
                foreach (FamilyParameter parameter in familyManager.Parameters)
                {
                    if (parameter.Id.ToLongId() == id.Value) return parameter;
                }
            }

            string? normalized = Normalize(name);
            if (normalized == null) return null;

            foreach (FamilyParameter parameter in familyManager.Parameters)
            {
                if (string.Equals(parameter.Definition?.Name, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return parameter;
                }
            }

            return null;
        }

        private static FamilyType? FindType(FamilyManager familyManager, string name)
        {
            foreach (FamilyType type in familyManager.Types)
            {
                string? typeName;
                try { typeName = type.Name; } catch { continue; }

                if (string.Equals(typeName, name, StringComparison.OrdinalIgnoreCase)) return type;
            }

            return null;
        }

        private static bool SameParameter(FamilyParameter? left, FamilyParameter right)
        {
            if (left == null) return false;
            try { return left.Id.ToLongId() == right.Id.ToLongId(); }
            catch { return false; }
        }

        private static string DescribeTypes(FamilyManager familyManager)
        {
            var names = new List<string>();
            foreach (FamilyType type in familyManager.Types)
            {
                try { names.Add(type.Name); } catch { }
            }

            if (names.Count == 0) return "(none)";
            if (names.Count <= 20) return string.Join(", ", names);

            return string.Join(", ", names.Take(20)) + $", ... ({names.Count} total)";
        }

        private static string DescribeTarget(FamilyParameterEditItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.Name)) return item.Name!;
            return item.Id.HasValue ? $"id {item.Id.Value}" : "(unnamed)";
        }

        private static string? Normalize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return value!.Trim();
        }

        private static void SetStatus(FamilyParameterEditResult itemResult, string status, string message)
        {
            itemResult.Status = status;
            itemResult.Message = message;
        }

        private static void AddWarning(FamilyParameterEditResult itemResult, string message)
        {
            if (itemResult.Warnings == null)
            {
                itemResult.Warnings = new List<string>();
            }
            itemResult.Warnings.Add(message);
        }

        // ---------- safe property access ----------

        private static bool IsDeterminedByFormula(FamilyParameter parameter, out string? formula)
        {
            formula = null;
            try
            {
                if (!parameter.IsDeterminedByFormula) return false;
            }
            catch
            {
                return false;
            }

            formula = SafeFormula(parameter);
            return true;
        }

        private static string? SafeFormula(FamilyParameter parameter)
        {
            try
            {
                string? formula = parameter.Formula;
                return string.IsNullOrWhiteSpace(formula) ? null : formula;
            }
            catch
            {
                return null;
            }
        }

        private static bool SafeIsReporting(FamilyParameter parameter)
        {
            try { return parameter.IsReporting; } catch { return false; }
        }

        private static bool SafeIsShared(FamilyParameter parameter)
        {
            try { return parameter.IsShared; } catch { return false; }
        }

        private static bool SafeIsInstance(FamilyParameter parameter)
        {
            try { return parameter.IsInstance; } catch { return false; }
        }

        private static string? SafeSharedGuid(FamilyParameter parameter)
        {
            try
            {
                if (!parameter.IsShared) return null;
                return (parameter.Definition as ExternalDefinition)?.GUID.ToString("D");
            }
            catch
            {
                return null;
            }
        }

        private static bool IsBuiltInParameter(FamilyParameter parameter)
        {
            try
            {
                InternalDefinition? definition = parameter.Definition as InternalDefinition;
                return definition != null && definition.BuiltInParameter != BuiltInParameter.INVALID;
            }
            catch
            {
                return false;
            }
        }

        private sealed class WarningCollectorContext : IScriptExecutionContext
        {
            private readonly List<WarningRecord> _warnings = new List<WarningRecord>();
            private readonly List<CapturedDialogRecord> _dialogs = new List<CapturedDialogRecord>();
            private readonly List<string> _logs = new List<string>();
            private readonly List<long> _affected = new List<long>();

            public void Log(object? message) => _logs.Add(message?.ToString() ?? string.Empty);
            public void Print(object? message) => _logs.Add(message?.ToString() ?? string.Empty);
            public void TrackElement(long elementId) => _affected.Add(elementId);
            public void AddAffectedElements(IEnumerable<long> ids) { if (ids != null) _affected.AddRange(ids); }
            public void AddWarning(WarningRecord warning) => _warnings.Add(warning);
            public IReadOnlyList<WarningRecord> GetWarnings() => _warnings;
            public void AddCapturedDialog(CapturedDialogRecord dialog) => _dialogs.Add(dialog);
            public IReadOnlyList<CapturedDialogRecord> GetCapturedDialogs() => _dialogs;
            public IReadOnlyList<string> GetLogs() => _logs;
            public IReadOnlyList<long> GetAffectedElementIds() => _affected;
        }
    }
}
