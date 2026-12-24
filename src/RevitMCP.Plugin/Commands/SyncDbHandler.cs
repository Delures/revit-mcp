using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Core;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    public static class SyncDbHandler
    {
        private const double FeetToMm = 304.8;
        private const double SqFeetToSqM = 0.09290304;
        private const double CuFeetToCuM = 0.028316846592;
        private const double RadToDeg = 180.0 / Math.PI;

        private static readonly JsonSerializerOptions DumpJsonOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly HashSet<long> ExcludedDefaultCategoryIds = new HashSet<long>
        {
            (long)BuiltInCategory.OST_Lines,
            (long)BuiltInCategory.OST_SketchLines,
            (long)BuiltInCategory.OST_Cameras,
            (long)BuiltInCategory.OST_Constraints,
            (long)BuiltInCategory.OST_CLines,
            (long)BuiltInCategory.OST_RoomSeparationLines,
            (long)BuiltInCategory.OST_MEPSpaceSeparationLines,
            (long)BuiltInCategory.OST_AreaSchemeLines,
            (long)BuiltInCategory.OST_InvisibleLines,
            (long)BuiltInCategory.OST_AxisOfRotation,
            (long)BuiltInCategory.OST_WeakDims
        };

        private static readonly BuiltInParameter[] LevelFallbackParams =
        {
            BuiltInParameter.SCHEDULE_LEVEL_PARAM,
            BuiltInParameter.FAMILY_LEVEL_PARAM,
            BuiltInParameter.WALL_BASE_CONSTRAINT,
            BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM,
            BuiltInParameter.RBS_START_LEVEL_PARAM,
            BuiltInParameter.STAIRS_BASE_LEVEL_PARAM,
            BuiltInParameter.LEVEL_PARAM
        };

        private sealed class CachedParamDef
        {
            public long ParamId;
            public StorageType StorageType;
#if REVIT_2019 || REVIT_2020
            public DisplayUnitType? DisplayUnit;
#else
            public ForgeTypeId? UnitTypeId;
#endif
        }

        private sealed class ParamExportContext
        {
            public readonly Dictionary<long, CachedParamDef> ParamDefs = new Dictionary<long, CachedParamDef>();
            public readonly Dictionary<string, long> GuidToParamId = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<long, bool> ParamIdAllowed = new Dictionary<long, bool>();
            public readonly HashSet<long> SeenOnElement = new HashSet<long>();
            public readonly List<Func<string, bool>>? NameMatchers;
            public int ParamDefCount;
            public int ParameterCount;

            public ParamExportContext(List<string>? normalizedPatterns)
            {
                NameMatchers = BuildWildcardMatchers(normalizedPatterns);
            }

            public bool IsParamAllowed(long effectiveParamId, string? name)
            {
                if (NameMatchers == null) return true;
                if (ParamIdAllowed.TryGetValue(effectiveParamId, out bool allowed)) return allowed;

                bool matched = MatchesAny(NameMatchers, name);
                ParamIdAllowed[effectiveParamId] = matched;
                return matched;
            }
        }

        private static List<Func<string, bool>>? BuildWildcardMatchers(List<string>? patterns)
        {
            if (patterns == null || patterns.Count == 0) return null;
            var matchers = new List<Func<string, bool>>(patterns.Count);
            foreach (string pattern in patterns)
            {
                if (pattern.IndexOf('*') >= 0 || pattern.IndexOf('?') >= 0)
                {
                    string regexPattern = "^" + Regex.Escape(pattern)
                        .Replace("\\*", ".*")
                        .Replace("\\?", ".") + "$";
                    var regex = new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
                    matchers.Add(name => regex.IsMatch(name));
                }
                else
                {
                    string exact = pattern;
                    matchers.Add(name => string.Equals(name, exact, StringComparison.OrdinalIgnoreCase));
                }
            }
            return matchers;
        }

        private static bool MatchesAny(List<Func<string, bool>>? matchers, string? value)
        {
            if (matchers == null) return true;
            if (string.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < matchers.Count; i++)
            {
                if (matchers[i](value!)) return true;
            }
            return false;
        }

        public static SyncDbPluginResult Execute(Document doc, SyncDbRequest request, Action<double?, string?>? reportProgress = null)
        {
            if (doc == null)
            {
                return new SyncDbPluginResult
                {
                    Success = false,
                    ErrorCode = "NO_ACTIVE_DOCUMENT",
                    ErrorMessage = "No active document open in Revit."
                };
            }

            request ??= new SyncDbRequest();
            var sw = Stopwatch.StartNew();

            string docKey = ResolveDocKey(doc);
            string dumpDir = RevitMCP.Shared.McpStorageContext.DbDumpsDirectory;
            Directory.CreateDirectory(dumpDir);
            string dumpFilePath = Path.Combine(dumpDir, $"sync_{Guid.NewGuid():N}.ndjson");

            View? activeView = doc.ActiveView;
            long? activeViewId = activeView != null ? activeView.Id.ToLongId() : (long?)null;
            string? activeViewName = activeView?.Name;

            int levelCount = 0;
            int typeCount = 0;
            int elementCount = 0;
            int lookupCount = 0;
            int linkCount = 0;
            int viewCount = 0;
            int sheetCount = 0;
            int viewportCount = 0;
            int scheduleInstanceCount = 0;
            int geometryCount = 0;
            int spatialElementCount = 0;
            int relationCount = 0;
            var scopeCategories = new List<string>();
            List<string>? scopeParamNames = null;
            if (request.ParamNames != null && request.ParamNames.Count > 0)
            {
                scopeParamNames = request.ParamNames
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => p.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (scopeParamNames.Count == 0) scopeParamNames = null;
            }

            List<string>? scopeLinkNames = null;
            if (request.LinkNames != null && request.LinkNames.Count > 0)
            {
                scopeLinkNames = request.LinkNames
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Select(l => l.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (scopeLinkNames.Count == 0) scopeLinkNames = null;
            }

            bool exportLinks = request.IncludeLinks || (scopeLinkNames != null && scopeLinkNames.Count > 0);

            // Stage 4: compute document version, scope & units hashes, and consult DocumentChangeTracker
            string? docVersionGuid = null;
            int? docNumberOfSaves = null;
            bool docIsModified = false;
            try
            {
                DocumentVersion dv = Document.GetDocumentVersion(doc);
                if (dv != null && dv.IsValidObject)
                {
                    docVersionGuid = dv.VersionGUID.ToString("D");
                    docNumberOfSaves = dv.NumberOfSaves;
                }
            }
            catch
            {
                // Non-fatal fallback
            }
            try { docIsModified = doc.IsModified; } catch { }

            string scopeHash = ComputeScopeHash(
                request.Categories,
                request.ActiveViewOnly,
                request.ActiveViewOnly ? activeViewId : null,
                request.IncludeParams,
                scopeParamNames,
                exportLinks,
                scopeLinkNames,
                request.IncludeViews,
                request.IncludeGeometry,
                request.IncludeRelations);

            Units hostUnitsForHash = doc.GetUnits();
            string unitsHash = ComputeUnitsHash(hostUnitsForHash);
            string pluginSessionId = DocumentChangeTracker.PluginSessionId;
            DocumentChangeTracker.DocChangeSnapshot changeSnap = DocumentChangeTracker.GetSnapshot(docKey);

            // Stage 4 Level 1 & 2 decision (when not forced full and CLI supplied matching KnownState)
            SyncDbKnownState? known = !request.ForceFull ? request.KnownState : null;
            if (known != null &&
                string.Equals(known.DocKey, docKey, StringComparison.Ordinal) &&
                string.Equals(known.ScopeHash, scopeHash, StringComparison.Ordinal) &&
                string.Equals(known.UnitsHash, unitsHash, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(docVersionGuid))
            {
                bool sameSession = string.Equals(known.PluginSessionId, pluginSessionId, StringComparison.Ordinal);
                bool versionMatches = string.Equals(known.DocVersionGuid, docVersionGuid, StringComparison.Ordinal) &&
                                      known.DocNumberOfSaves == docNumberOfSaves;
#if REVIT_2019 || REVIT_2020
                bool sameSessionTrusted = sameSession &&
                                          !changeSnap.RequiresFullSync &&
                                          (versionMatches || string.Equals(docVersionGuid, changeSnap.LastLocalSaveVersionGuid, StringComparison.Ordinal));
#else
                // Revit 2021+ has both DocumentSynchronizedWithCentral and DocumentReloadedLatest, so inside the same session
                // a VersionGUID change on first edit (IsModified: false -> true) or local Ctrl+S is safe for up_to_date / delta.
                bool sameSessionTrusted = sameSession && !changeSnap.RequiresFullSync;
#endif

                if (versionMatches || sameSessionTrusted)
                {
                    // Level 1: up_to_date (zero export)
                    bool isUpToDate =
                        (sameSession && known.PluginChangeSeq == changeSnap.ChangeSeq && !changeSnap.RequiresFullSync) ||
                        (!sameSession && versionMatches && !docIsModified && !known.DocIsModified && !changeSnap.RequiresFullSync &&
                         changeSnap.DirtyIds.Count == 0 && changeSnap.DeletedIds.Count == 0);

                    if (isUpToDate)
                    {
                        sw.Stop();
                        DocumentChangeTracker.AcknowledgeSynced(docKey, changeSnap.ChangeSeq, docVersionGuid);
                        return new SyncDbPluginResult
                        {
                            Success = true,
                            SyncMode = "up_to_date",
                            DocKey = docKey,
                            DocTitle = doc.Title ?? string.Empty,
                            DocPath = doc.PathName ?? string.Empty,
                            RevitVersion = doc.Application?.VersionNumber ?? string.Empty,
                            IsWorkshared = doc.IsWorkshared,
                            ActiveViewId = activeViewId,
                            ActiveViewName = activeViewName,
                            ExportDurationMs = sw.ElapsedMilliseconds,
                            ScopeCategories = request.Categories != null && request.Categories.Count > 0 ? request.Categories : null,
                            ActiveViewOnly = request.ActiveViewOnly,
                            IncludeParams = request.IncludeParams,
                            ScopeParamNames = scopeParamNames,
                            IncludeLinks = exportLinks,
                            ScopeLinkNames = scopeLinkNames,
                            IncludeViews = request.IncludeViews,
                            IncludeGeometry = request.IncludeGeometry,
                            IncludeRelations = request.IncludeRelations,
                            DocVersionGuid = docVersionGuid,
                            DocNumberOfSaves = docNumberOfSaves,
                            DocIsModified = docIsModified,
                            PluginSessionId = pluginSessionId,
                            PluginChangeSeq = changeSnap.ChangeSeq,
                            ScopeHash = scopeHash,
                            UnitsHash = unitsHash
                        };
                    }

                    // Level 2: lazy delta export within the same Revit session
                    if (sameSession &&
                        !changeSnap.RequiresFullSync &&
                        !exportLinks &&
                        !request.ActiveViewOnly &&
                        !request.IncludeViews &&
                        (changeSnap.DirtyIds.Count > 0 || changeSnap.DeletedIds.Count > 0))
                    {
                        SyncDbPluginResult? deltaResult = TryExecuteDelta(
                            doc,
                            request,
                            docKey,
                            dumpFilePath,
                            activeViewId,
                            activeViewName,
                            scopeParamNames,
                            changeSnap,
                            docVersionGuid,
                            docNumberOfSaves,
                            docIsModified,
                            pluginSessionId,
                            scopeHash,
                            unitsHash,
                            sw);
                        if (deltaResult != null)
                        {
                            return deltaResult;
                        }
                    }
                }
            }

            try
            {
                // 1. Collect levels
                var levelIdToUniqueId = new Dictionary<long, string>();
                var levels = new FilteredElementCollector(doc)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .ToList();

                foreach (var lvl in levels)
                {
                    levelIdToUniqueId[lvl.Id.ToLongId()] = lvl.UniqueId;
                }

                // 2. Collect worksets once (if workshared)
                var worksetNames = new Dictionary<int, string>();
                var worksetLookups = new List<(string UniqueId, long Id, string Name)>();
                if (doc.IsWorkshared)
                {
                    try
                    {
                        foreach (Workset ws in new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset))
                        {
                            string wsName = ws.Name ?? string.Empty;
                            worksetNames[ws.Id.IntegerValue] = wsName;
                            worksetLookups.Add((ws.UniqueId.ToString("D"), ws.Id.IntegerValue, wsName));
                        }
                    }
                    catch
                    {
                        // Non-fatal: some detached/corrupted states may reject workset enumeration.
                    }
                }

                // 3. Resolve requested category filter (if any)
                var requestedCategoryIds = new List<ElementId>();
                if (request.Categories != null && request.Categories.Count > 0)
                {
                    foreach (string rawCat in request.Categories)
                    {
                        if (string.IsNullOrWhiteSpace(rawCat)) continue;
                        ElementId? catId = CategoryResolver.ResolveCategoryId(doc, rawCat.Trim());
                        if (catId != null)
                        {
                            requestedCategoryIds.Add(catId);
                            scopeCategories.Add(rawCat.Trim());
                        }
                    }

                    if (requestedCategoryIds.Count == 0)
                    {
                        return new SyncDbPluginResult
                        {
                            Success = false,
                            ErrorCode = "INVALID_CATEGORIES",
                            ErrorMessage = "None of the specified categories matched any category in the active document."
                        };
                    }
                }

                reportProgress?.Invoke(0.05, null);

                // 4. Build instance collector
                FilteredElementCollector instanceCollector = (request.ActiveViewOnly && activeView != null)
                    ? new FilteredElementCollector(doc, activeView.Id)
                    : new FilteredElementCollector(doc);

                instanceCollector.WhereElementIsNotElementType();

                if (requestedCategoryIds.Count > 0)
                {
                    instanceCollector.WherePasses(new ElementMulticategoryFilter(requestedCategoryIds));
                }

                // Collect referenced types + instances in a single pass
                var exportedTypes = new Dictionary<long, ElementType>();
                var instances = new List<Element>();

                foreach (Element elem in instanceCollector)
                {
                    Category? cat = elem.Category;
                    if (cat == null) continue;

                    long catIdLong = cat.Id.ToLongId();
                    if (requestedCategoryIds.Count == 0)
                    {
                        if (cat.CategoryType != CategoryType.Model) continue;
                        if (string.IsNullOrWhiteSpace(cat.Name)) continue;
                        if (ExcludedDefaultCategoryIds.Contains(catIdLong)) continue;
                    }

                    instances.Add(elem);

                    ElementId typeId = elem.GetTypeId();
                    if (typeId != null && typeId != ElementId.InvalidElementId)
                    {
                        long typeIdLong = typeId.ToLongId();
                        if (!exportedTypes.ContainsKey(typeIdLong))
                        {
                            if (doc.GetElement(typeId) is ElementType et)
                            {
                                exportedTypes[typeIdLong] = et;
                            }
                        }
                    }
                }

                // Include unplaced ElementTypes only when NOT filtering by activeViewOnly
                if (!request.ActiveViewOnly)
                {
                    var typeCollector = new FilteredElementCollector(doc).WhereElementIsElementType();
                    if (requestedCategoryIds.Count > 0)
                    {
                        typeCollector.WherePasses(new ElementMulticategoryFilter(requestedCategoryIds));
                    }

                    foreach (Element elem in typeCollector)
                    {
                        if (!(elem is ElementType et)) continue;
                        Category? cat = et.Category;
                        if (cat == null) continue;

                        long catIdLong = cat.Id.ToLongId();
                        if (requestedCategoryIds.Count == 0)
                        {
                            if (cat.CategoryType != CategoryType.Model) continue;
                            if (string.IsNullOrWhiteSpace(cat.Name)) continue;
                            if (ExcludedDefaultCategoryIds.Contains(catIdLong)) continue;
                        }

                        long typeIdLong = et.Id.ToLongId();
                        if (!exportedTypes.ContainsKey(typeIdLong))
                        {
                            exportedTypes[typeIdLong] = et;
                        }
                    }
                }

                ParamExportContext? paramCtx = request.IncludeParams
                    ? new ParamExportContext(scopeParamNames)
                    : null;

                Units hostUnits = doc.GetUnits();
                Phase? hostLastPhase = GetLastPhase(doc);
                var exportedHostElementIds = new HashSet<long>();

                // Collect RevitLinkInstances if requested (Stage 2B)
                var selectedLinks = new List<(RevitLinkInstance Instance, Document? LinkDoc, string DocTitle, string DocPath)>();
                if (exportLinks)
                {
                    var linkMatchers = BuildWildcardMatchers(scopeLinkNames);
                    foreach (RevitLinkInstance linkInst in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
                    {
                        Document? linkDoc = null;
                        try { linkDoc = linkInst.GetLinkDocument(); } catch { }

                        string linkTitle = linkDoc?.Title ?? string.Empty;
                        string linkPath = linkDoc?.PathName ?? string.Empty;
                        string linkFileName = !string.IsNullOrEmpty(linkPath) ? Path.GetFileName(linkPath) : string.Empty;

                        if (linkMatchers != null)
                        {
                            bool match = MatchesAny(linkMatchers, linkInst.Name) ||
                                         MatchesAny(linkMatchers, linkTitle) ||
                                         MatchesAny(linkMatchers, linkFileName) ||
                                         (!string.IsNullOrEmpty(linkTitle) && MatchesAny(linkMatchers, linkTitle + ".rvt"));
                            if (!match) continue;
                        }

                        selectedLinks.Add((linkInst, linkDoc, linkTitle, linkPath));
                    }
                }

                // 5. Stream NDJSON dump to temp file in strict single-pass import order:
                //    lnk -> lvl -> lkp -> el(type) + [pdef/p] -> el(instance) + [pdef/p]
                using (var fs = new FileStream(dumpFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 65536))
                {
                    // 5.0. Links metadata (Stage 2B)
                    foreach (var lnk in selectedLinks)
                    {
                        var rec = new ModelDbDumpRecord
                        {
                            Kind = "lnk",
                            UniqueId = lnk.Instance.UniqueId,
                            ElementId = lnk.Instance.Id.ToLongId(),
                            Name = lnk.Instance.Name ?? string.Empty,
                            DocTitle = lnk.DocTitle,
                            DocPath = lnk.DocPath,
                            IsLoaded = lnk.LinkDoc != null
                        };
                        writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                        linkCount++;
                    }

                    // 5a. Host Levels
                    foreach (Level lvl in levels)
                    {
                        var rec = new ModelDbDumpRecord
                        {
                            Kind = "lvl",
                            UniqueId = lvl.UniqueId,
                            ElementId = lvl.Id.ToLongId(),
                            Name = lvl.Name ?? string.Empty,
                            ElevMm = Math.Round(lvl.Elevation * FeetToMm, 3)
                        };
                        writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                        levelCount++;
                    }

                    // 5b. Lookup elements (materials, phases, worksets)
                    foreach (Material mat in new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>())
                    {
                        var rec = new ModelDbDumpRecord
                        {
                            Kind = "lkp",
                            UniqueId = mat.UniqueId,
                            ElementId = mat.Id.ToLongId(),
                            LookupKind = "material",
                            Name = mat.Name ?? string.Empty
                        };
                        writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                        lookupCount++;
                    }

                    if (doc.Phases != null)
                    {
                        foreach (Phase phase in doc.Phases)
                        {
                            if (phase == null) continue;
                            var rec = new ModelDbDumpRecord
                            {
                                Kind = "lkp",
                                UniqueId = phase.UniqueId,
                                ElementId = phase.Id.ToLongId(),
                                LookupKind = "phase",
                                Name = phase.Name ?? string.Empty
                            };
                            writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                            lookupCount++;
                        }
                    }

                    foreach (var ws in worksetLookups)
                    {
                        var rec = new ModelDbDumpRecord
                        {
                            Kind = "lkp",
                            UniqueId = ws.UniqueId,
                            ElementId = ws.Id,
                            LookupKind = "workset",
                            Name = ws.Name
                        };
                        writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                        lookupCount++;
                    }

                    // 5c. ElementTypes (is_type = true) + their type parameters
                    foreach (var kvp in exportedTypes)
                    {
                        ElementType et = kvp.Value;

                        var rec = new ModelDbDumpRecord
                        {
                            Kind = "el",
                            UniqueId = et.UniqueId,
                            ElementId = kvp.Key,
                            IsType = true,
                            Category = et.Category?.Name ?? string.Empty,
                            CategoryId = et.Category?.Id.ToLongId() ?? 0,
                            FamilyName = SafeGetFamilyName(et),
                            TypeName = et.Name
                        };
                        writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                        typeCount++;

                        if (paramCtx != null)
                        {
                            ExportElementParameters(et, hostUnits, linkOrdinal: 0, writer, paramCtx);
                        }
                    }

                    // 5d. Instances (is_type = false) + their instance parameters + Stage 5B/5C extensions
                    int totalInstances = instances.Count;
                    int processedInstances = 0;
                    reportProgress?.Invoke(0.15, totalInstances > 0 ? $"0 / {totalInstances}" : null);
                    foreach (Element elem in instances)
                    {
                        exportedHostElementIds.Add(elem.Id.ToLongId());
                        EmitInstanceRecord(
                            doc,
                            elem,
                            linkUniqueId: null,
                            linkOrdinal: 0,
                            docUnits: hostUnits,
                            lastPhase: hostLastPhase,
                            exportedTypes: exportedTypes,
                            levelIdToUniqueId: levelIdToUniqueId,
                            worksetNames: worksetNames,
                            paramCtx: paramCtx,
                            includeGeometry: request.IncludeGeometry,
                            includeRelations: request.IncludeRelations,
                            writer: writer,
                            ref elementCount,
                            ref geometryCount,
                            ref spatialElementCount,
                            ref relationCount);
                        processedInstances++;
                        if (reportProgress != null && (processedInstances % 200 == 0 || processedInstances == totalInstances))
                        {
                            double p = totalInstances > 0
                                ? 0.15 + 0.75 * ((double)processedInstances / totalInstances)
                                : 0.90;
                            reportProgress(p, $"{processedInstances} / {totalInstances}");
                        }
                    }

                    // 5d-views. Stage 5A Documentation (views, sheets, viewports, schedule_instances)
                    if (request.IncludeViews)
                    {
                        ExportDocumentation(
                            doc,
                            hostUnits,
                            exportedTypes,
                            exportedHostElementIds,
                            levelIdToUniqueId,
                            worksetNames,
                            paramCtx,
                            writer,
                            ref typeCount,
                            ref elementCount,
                            ref viewCount,
                            ref sheetCount,
                            ref viewportCount,
                            ref scheduleInstanceCount);
                    }

                    // 5e. Linked documents contents (Stage 2B, strictly ReadOnly)
                    int linkOrdinal = 0;
                    foreach (var lnk in selectedLinks)
                    {
                        if (lnk.LinkDoc == null) continue;
                        linkOrdinal++;
                        ExportLinkedDocument(
                            lnk.LinkDoc,
                            lnk.Instance.UniqueId,
                            linkOrdinal,
                            request.Categories,
                            paramCtx,
                            request.IncludeGeometry,
                            request.IncludeRelations,
                            writer,
                            ref levelCount,
                            ref typeCount,
                            ref elementCount,
                            ref geometryCount,
                            ref spatialElementCount,
                            ref relationCount);
                    }
                }

                sw.Stop();
                DocumentChangeTracker.AcknowledgeSynced(docKey, changeSnap.ChangeSeq, docVersionGuid);

                return new SyncDbPluginResult
                {
                    Success = true,
                    SyncMode = "full",
                    DocKey = docKey,
                    DocTitle = doc.Title ?? string.Empty,
                    DocPath = doc.PathName ?? string.Empty,
                    RevitVersion = doc.Application?.VersionNumber ?? string.Empty,
                    IsWorkshared = doc.IsWorkshared,
                    ActiveViewId = activeViewId,
                    ActiveViewName = activeViewName,
                    DumpFilePath = dumpFilePath,
                    LevelCount = levelCount,
                    TypeCount = typeCount,
                    ElementCount = elementCount,
                    LookupCount = lookupCount,
                    ParamDefCount = paramCtx?.ParamDefCount ?? 0,
                    ParameterCount = paramCtx?.ParameterCount ?? 0,
                    LinkCount = linkCount,
                    ViewCount = viewCount,
                    SheetCount = sheetCount,
                    ViewportCount = viewportCount,
                    ScheduleInstanceCount = scheduleInstanceCount,
                    GeometryCount = geometryCount,
                    SpatialElementCount = spatialElementCount,
                    RelationCount = relationCount,
                    ExportDurationMs = sw.ElapsedMilliseconds,
                    ScopeCategories = scopeCategories.Count > 0 ? scopeCategories : null,
                    ActiveViewOnly = request.ActiveViewOnly,
                    IncludeParams = request.IncludeParams,
                    ScopeParamNames = scopeParamNames,
                    IncludeLinks = exportLinks,
                    ScopeLinkNames = scopeLinkNames,
                    IncludeViews = request.IncludeViews,
                    IncludeGeometry = request.IncludeGeometry,
                    IncludeRelations = request.IncludeRelations,
                    DocVersionGuid = docVersionGuid,
                    DocNumberOfSaves = docNumberOfSaves,
                    DocIsModified = docIsModified,
                    PluginSessionId = pluginSessionId,
                    PluginChangeSeq = changeSnap.ChangeSeq,
                    ScopeHash = scopeHash,
                    UnitsHash = unitsHash
                };
            }
            catch (Exception ex)
            {
                try
                {
                    if (File.Exists(dumpFilePath)) File.Delete(dumpFilePath);
                }
                catch
                {
                    // Ignore cleanup errors.
                }

                return new SyncDbPluginResult
                {
                    Success = false,
                    ErrorCode = "SYNC_DB_EXPORT_FAILED",
                    ErrorMessage = ex.Message
                };
            }
        }

        private static void ExportLinkedDocument(
            Document linkDoc,
            string linkUniqueId,
            int linkOrdinal,
            List<string>? requestedCategories,
            ParamExportContext? paramCtx,
            bool includeGeometry,
            bool includeRelations,
            StreamWriter writer,
            ref int levelCount,
            ref int typeCount,
            ref int elementCount,
            ref int geometryCount,
            ref int spatialElementCount,
            ref int relationCount)
        {
            // 1. Levels in linked doc
            var levelIdToUniqueId = new Dictionary<long, string>();
            var levels = new FilteredElementCollector(linkDoc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .ToList();

            foreach (Level lvl in levels)
            {
                levelIdToUniqueId[lvl.Id.ToLongId()] = lvl.UniqueId;
                var rec = new ModelDbDumpRecord
                {
                    Kind = "lvl",
                    LinkUniqueId = linkUniqueId,
                    UniqueId = lvl.UniqueId,
                    ElementId = lvl.Id.ToLongId(),
                    Name = lvl.Name ?? string.Empty,
                    ElevMm = Math.Round(lvl.Elevation * FeetToMm, 3)
                };
                writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                levelCount++;
            }

            // 2. Category filter in linked doc
            var linkCategoryIds = new List<ElementId>();
            if (requestedCategories != null && requestedCategories.Count > 0)
            {
                foreach (string rawCat in requestedCategories)
                {
                    if (string.IsNullOrWhiteSpace(rawCat)) continue;
                    ElementId? catId = CategoryResolver.ResolveCategoryId(linkDoc, rawCat.Trim());
                    if (catId != null) linkCategoryIds.Add(catId);
                }

                if (linkCategoryIds.Count == 0) return;
            }

            // 3. Collect instances + referenced types
            var instanceCollector = new FilteredElementCollector(linkDoc).WhereElementIsNotElementType();
            if (linkCategoryIds.Count > 0)
            {
                instanceCollector.WherePasses(new ElementMulticategoryFilter(linkCategoryIds));
            }

            var exportedTypes = new Dictionary<long, ElementType>();
            var instances = new List<Element>();

            foreach (Element elem in instanceCollector)
            {
                Category? cat = elem.Category;
                if (cat == null) continue;

                long catIdLong = cat.Id.ToLongId();
                if (linkCategoryIds.Count == 0)
                {
                    if (cat.CategoryType != CategoryType.Model) continue;
                    if (string.IsNullOrWhiteSpace(cat.Name)) continue;
                    if (ExcludedDefaultCategoryIds.Contains(catIdLong)) continue;
                }

                instances.Add(elem);

                ElementId typeId = elem.GetTypeId();
                if (typeId != null && typeId != ElementId.InvalidElementId)
                {
                    long typeIdLong = typeId.ToLongId();
                    if (!exportedTypes.ContainsKey(typeIdLong) && linkDoc.GetElement(typeId) is ElementType et)
                    {
                        exportedTypes[typeIdLong] = et;
                    }
                }
            }

            Units linkUnits = linkDoc.GetUnits();
            Phase? linkLastPhase = GetLastPhase(linkDoc);
            var emptyWorksets = new Dictionary<int, string>();

            // 4. Emit linked ElementTypes + their parameters
            foreach (var kvp in exportedTypes)
            {
                ElementType et = kvp.Value;
                var rec = new ModelDbDumpRecord
                {
                    Kind = "el",
                    LinkUniqueId = linkUniqueId,
                    UniqueId = et.UniqueId,
                    ElementId = kvp.Key,
                    IsType = true,
                    Category = et.Category?.Name ?? string.Empty,
                    CategoryId = et.Category?.Id.ToLongId() ?? 0,
                    FamilyName = SafeGetFamilyName(et),
                    TypeName = et.Name
                };
                writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                typeCount++;

                if (paramCtx != null)
                {
                    ExportElementParameters(et, linkUnits, linkOrdinal, writer, paramCtx);
                }
            }

            // 5. Emit linked Instances + their parameters + Stage 5B/5C extensions
            foreach (Element elem in instances)
            {
                EmitInstanceRecord(
                    linkDoc,
                    elem,
                    linkUniqueId: linkUniqueId,
                    linkOrdinal: linkOrdinal,
                    docUnits: linkUnits,
                    lastPhase: linkLastPhase,
                    exportedTypes: exportedTypes,
                    levelIdToUniqueId: levelIdToUniqueId,
                    worksetNames: emptyWorksets,
                    paramCtx: paramCtx,
                    includeGeometry: includeGeometry,
                    includeRelations: includeRelations,
                    writer: writer,
                    ref elementCount,
                    ref geometryCount,
                    ref spatialElementCount,
                    ref relationCount);
            }
        }

        private static void EmitInstanceRecord(
            Document doc,
            Element elem,
            string? linkUniqueId,
            int linkOrdinal,
            Units docUnits,
            Phase? lastPhase,
            Dictionary<long, ElementType> exportedTypes,
            Dictionary<long, string> levelIdToUniqueId,
            Dictionary<int, string> worksetNames,
            ParamExportContext? paramCtx,
            bool includeGeometry,
            bool includeRelations,
            StreamWriter writer,
            ref int elementCount,
            ref int geometryCount,
            ref int spatialElementCount,
            ref int relationCount)
        {
            ElementId typeId = elem.GetTypeId();
            long typeIdLong = typeId != null ? typeId.ToLongId() : -1;

            string? typeUniqueId = null;
            string? familyName = null;
            string? typeName = null;
            if (typeIdLong > 0 && exportedTypes.TryGetValue(typeIdLong, out ElementType? et))
            {
                typeUniqueId = et.UniqueId;
                familyName = SafeGetFamilyName(et);
                typeName = et.Name;
            }
            else if (elem is FamilyInstance fi)
            {
                familyName = fi.Symbol?.FamilyName;
                typeName = fi.Symbol?.Name;
            }

            string? levelUniqueId = ResolveLevelUniqueId(elem, levelIdToUniqueId);
            string? worksetName = null;
            if (worksetNames.Count > 0 && elem.WorksetId != null)
            {
                worksetNames.TryGetValue(elem.WorksetId.IntegerValue, out worksetName);
            }

            var rec = new ModelDbDumpRecord
            {
                Kind = "el",
                LinkUniqueId = linkUniqueId,
                UniqueId = elem.UniqueId,
                ElementId = elem.Id.ToLongId(),
                IsType = false,
                Category = elem.Category?.Name ?? string.Empty,
                CategoryId = elem.Category?.Id.ToLongId() ?? 0,
                FamilyName = familyName,
                TypeName = typeName,
                TypeUniqueId = typeUniqueId,
                LevelUniqueId = levelUniqueId,
                WorksetName = worksetName
            };
            writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
            elementCount++;

            if (paramCtx != null)
            {
                ExportElementParameters(elem, docUnits, linkOrdinal, writer, paramCtx);
            }

            if (includeGeometry)
            {
                EmitGeometryRecord(elem, writer, ref geometryCount);
                if (elem is SpatialElement se)
                {
                    EmitSpatialElementRecord(se, writer, ref spatialElementCount);
                }
            }

            if (includeRelations)
            {
                EmitRelationRecord(doc, elem, lastPhase, writer, ref relationCount);
            }
        }

        private static void ExportDocumentation(
            Document doc,
            Units hostUnits,
            Dictionary<long, ElementType> exportedTypes,
            HashSet<long> exportedHostElementIds,
            Dictionary<long, string> levelIdToUniqueId,
            Dictionary<int, string> worksetNames,
            ParamExportContext? paramCtx,
            StreamWriter writer,
            ref int typeCount,
            ref int elementCount,
            ref int viewCount,
            ref int sheetCount,
            ref int viewportCount,
            ref int scheduleInstanceCount)
        {
            int addedTypes = 0;
            int addedElements = 0;

            void EnsureElementEmitted(Element elem, string fallbackCategory, long fallbackCategoryId)
            {
                long eid = elem.Id.ToLongId();
                if (!exportedHostElementIds.Add(eid)) return;

                ElementId typeId = elem.GetTypeId();
                long typeIdLong = typeId != null ? typeId.ToLongId() : -1;
                string? typeUniqueId = null;
                string? familyName = null;
                string? typeName = null;

                if (typeIdLong > 0)
                {
                    if (!exportedTypes.TryGetValue(typeIdLong, out ElementType? et))
                    {
                        if (doc.GetElement(typeId) is ElementType resolvedEt)
                        {
                            exportedTypes[typeIdLong] = resolvedEt;
                            et = resolvedEt;

                            var typeRec = new ModelDbDumpRecord
                            {
                                Kind = "el",
                                UniqueId = resolvedEt.UniqueId,
                                ElementId = typeIdLong,
                                IsType = true,
                                Category = resolvedEt.Category?.Name ?? fallbackCategory,
                                CategoryId = resolvedEt.Category?.Id.ToLongId() ?? fallbackCategoryId,
                                FamilyName = SafeGetFamilyName(resolvedEt),
                                TypeName = resolvedEt.Name
                            };
                            writer.WriteLine(JsonSerializer.Serialize(typeRec, DumpJsonOptions));
                            addedTypes++;

                            if (paramCtx != null)
                            {
                                ExportElementParameters(resolvedEt, hostUnits, linkOrdinal: 0, writer, paramCtx);
                            }
                        }
                    }

                    if (et != null)
                    {
                        typeUniqueId = et.UniqueId;
                        familyName = SafeGetFamilyName(et);
                        typeName = et.Name;
                    }
                }

                string? levelUniqueId = ResolveLevelUniqueId(elem, levelIdToUniqueId);
                string? worksetName = null;
                if (worksetNames.Count > 0 && elem.WorksetId != null)
                {
                    worksetNames.TryGetValue(elem.WorksetId.IntegerValue, out worksetName);
                }

                var elRec = new ModelDbDumpRecord
                {
                    Kind = "el",
                    UniqueId = elem.UniqueId,
                    ElementId = eid,
                    IsType = false,
                    Category = elem.Category?.Name ?? fallbackCategory,
                    CategoryId = elem.Category?.Id.ToLongId() ?? fallbackCategoryId,
                    FamilyName = familyName,
                    TypeName = typeName ?? elem.Name,
                    TypeUniqueId = typeUniqueId,
                    LevelUniqueId = levelUniqueId,
                    WorksetName = worksetName
                };
                writer.WriteLine(JsonSerializer.Serialize(elRec, DumpJsonOptions));
                addedElements++;

                if (paramCtx != null)
                {
                    ExportElementParameters(elem, hostUnits, linkOrdinal: 0, writer, paramCtx);
                }
            }

            // 1. Views and Sheets
            foreach (View v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
            {
                if (v == null) continue;
                ViewType vt = v.ViewType;
                if (vt == ViewType.Internal ||
                    vt == ViewType.ProjectBrowser ||
                    vt == ViewType.SystemBrowser ||
                    vt == ViewType.Undefined)
                {
                    continue;
                }

                if (v is ViewSheet sheet)
                {
                    EnsureElementEmitted(sheet, "Sheets", (long)BuiltInCategory.OST_Sheets);

                    var shRec = new ModelDbDumpRecord
                    {
                        Kind = "sh",
                        UniqueId = sheet.UniqueId,
                        SheetNumber = sheet.SheetNumber ?? string.Empty,
                        SheetName = sheet.Name ?? string.Empty,
                        IsPlaceholder = sheet.IsPlaceholder
                    };
                    writer.WriteLine(JsonSerializer.Serialize(shRec, DumpJsonOptions));
                    sheetCount++;
                }
                else
                {
                    string fallbackCat = v is ViewSchedule ? "Schedules" : "Views";
                    long fallbackCid = v is ViewSchedule ? (long)BuiltInCategory.OST_Schedules : (long)BuiltInCategory.OST_Views;
                    EnsureElementEmitted(v, fallbackCat, fallbackCid);

                    int? scale = null;
                    if (!(v is ViewSchedule))
                    {
                        try
                        {
                            int s = v.Scale;
                            if (s > 0) scale = s;
                        }
                        catch { }
                    }

                    string? templateUniqueId = null;
                    if (!v.IsTemplate && v.ViewTemplateId != null && v.ViewTemplateId != ElementId.InvalidElementId)
                    {
                        templateUniqueId = doc.GetElement(v.ViewTemplateId)?.UniqueId;
                    }

                    string? genLevelUniqueId = null;
                    try
                    {
                        Level? genLevel = v.GenLevel;
                        if (genLevel != null)
                        {
                            levelIdToUniqueId.TryGetValue(genLevel.Id.ToLongId(), out genLevelUniqueId);
                        }
                    }
                    catch { }

                    string? discipline = null;
                    try
                    {
                        discipline = v.Discipline.ToString();
                    }
                    catch { }

                    var vwRec = new ModelDbDumpRecord
                    {
                        Kind = "vw",
                        UniqueId = v.UniqueId,
                        Name = v.Name ?? string.Empty,
                        ViewType = vt.ToString(),
                        Scale = scale,
                        IsTemplate = v.IsTemplate,
                        TemplateUniqueId = templateUniqueId,
                        LevelUniqueId = genLevelUniqueId,
                        Discipline = discipline
                    };
                    writer.WriteLine(JsonSerializer.Serialize(vwRec, DumpJsonOptions));
                    viewCount++;
                }
            }

            // 2. Viewports
            foreach (Viewport vp in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>())
            {
                if (vp == null) continue;
                EnsureElementEmitted(vp, "Viewports", (long)BuiltInCategory.OST_Viewports);

                string? sheetUid = vp.SheetId != null && vp.SheetId != ElementId.InvalidElementId
                    ? doc.GetElement(vp.SheetId)?.UniqueId
                    : null;
                string? viewUid = vp.ViewId != null && vp.ViewId != ElementId.InvalidElementId
                    ? doc.GetElement(vp.ViewId)?.UniqueId
                    : null;
                string? detailNumber = null;
                try
                {
                    detailNumber = vp.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER)?.AsString();
                }
                catch { }

                if (sheetUid != null && viewUid != null)
                {
                    var vpRec = new ModelDbDumpRecord
                    {
                        Kind = "vp",
                        UniqueId = vp.UniqueId,
                        SheetUniqueId = sheetUid,
                        ViewUniqueId = viewUid,
                        DetailNumber = detailNumber
                    };
                    writer.WriteLine(JsonSerializer.Serialize(vpRec, DumpJsonOptions));
                    viewportCount++;
                }
            }

            // 3. ScheduleSheetInstances
            foreach (ScheduleSheetInstance ssi in new FilteredElementCollector(doc).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
            {
                if (ssi == null) continue;
                try
                {
                    if (ssi.IsTitleblockRevisionSchedule) continue;
                }
                catch { }

                EnsureElementEmitted(ssi, "Schedule Graphics", (long)BuiltInCategory.OST_ScheduleGraphics);

                string? sheetUid = ssi.OwnerViewId != null && ssi.OwnerViewId != ElementId.InvalidElementId
                    ? doc.GetElement(ssi.OwnerViewId)?.UniqueId
                    : null;
                string? schedUid = ssi.ScheduleId != null && ssi.ScheduleId != ElementId.InvalidElementId
                    ? doc.GetElement(ssi.ScheduleId)?.UniqueId
                    : null;

                if (sheetUid != null && schedUid != null)
                {
                    var sciRec = new ModelDbDumpRecord
                    {
                        Kind = "sci",
                        UniqueId = ssi.UniqueId,
                        SheetUniqueId = sheetUid,
                        ScheduleUniqueId = schedUid
                    };
                    writer.WriteLine(JsonSerializer.Serialize(sciRec, DumpJsonOptions));
                    scheduleInstanceCount++;
                }
            }

            typeCount += addedTypes;
            elementCount += addedElements;
        }

        private static void EmitGeometryRecord(Element elem, StreamWriter writer, ref int geometryCount)
        {
            string? locKind = null;
            double? lx = null, ly = null, lz = null;
            double? ex = null, ey = null, ez = null;
            double? rotDeg = null;
            double? mnx = null, mny = null, mnz = null;
            double? mxx = null, mxy = null, mxz = null;

            try
            {
                Location? loc = elem.Location;
                if (loc is LocationPoint lp && lp.Point != null)
                {
                    locKind = "point";
                    lx = RoundMm(lp.Point.X);
                    ly = RoundMm(lp.Point.Y);
                    lz = RoundMm(lp.Point.Z);
                    try
                    {
                        double r = lp.Rotation * RadToDeg;
                        if (!double.IsNaN(r) && !double.IsInfinity(r))
                        {
                            rotDeg = Math.Round(r, 2);
                        }
                    }
                    catch { }
                }
                else if (loc is LocationCurve lc && lc.Curve != null)
                {
                    Curve c = lc.Curve;
                    locKind = c is Line ? "line" : (c is Arc ? "arc" : "curve");
                    if (c.IsBound)
                    {
                        XYZ p0 = c.GetEndPoint(0);
                        XYZ p1 = c.GetEndPoint(1);
                        lx = RoundMm(p0.X);
                        ly = RoundMm(p0.Y);
                        lz = RoundMm(p0.Z);
                        ex = RoundMm(p1.X);
                        ey = RoundMm(p1.Y);
                        ez = RoundMm(p1.Z);
                    }
                }
                else if (elem is Grid grid && grid.Curve != null)
                {
                    Curve c = grid.Curve;
                    locKind = c is Line ? "line" : (c is Arc ? "arc" : "curve");
                    if (c.IsBound)
                    {
                        XYZ p0 = c.GetEndPoint(0);
                        XYZ p1 = c.GetEndPoint(1);
                        lx = RoundMm(p0.X);
                        ly = RoundMm(p0.Y);
                        lz = RoundMm(p0.Z);
                        ex = RoundMm(p1.X);
                        ey = RoundMm(p1.Y);
                        ez = RoundMm(p1.Z);
                    }
                }
            }
            catch { }

            try
            {
                BoundingBoxXYZ? bb = elem.get_BoundingBox(null);
                if (bb != null && bb.Min != null && bb.Max != null)
                {
                    mnx = RoundMm(bb.Min.X);
                    mny = RoundMm(bb.Min.Y);
                    mnz = RoundMm(bb.Min.Z);
                    mxx = RoundMm(bb.Max.X);
                    mxy = RoundMm(bb.Max.Y);
                    mxz = RoundMm(bb.Max.Z);
                }
            }
            catch { }

            if (locKind == null && !mnx.HasValue) return;

            var geoRec = new ModelDbDumpRecord
            {
                Kind = "geo",
                LocKind = locKind ?? "none",
                LocX = lx,
                LocY = ly,
                LocZ = lz,
                EndX = ex,
                EndY = ey,
                EndZ = ez,
                RotationDeg = rotDeg,
                MinX = mnx,
                MinY = mny,
                MinZ = mnz,
                MaxX = mxx,
                MaxY = mxy,
                MaxZ = mxz
            };
            writer.WriteLine(JsonSerializer.Serialize(geoRec, DumpJsonOptions));
            geometryCount++;
        }

        private static void EmitSpatialElementRecord(SpatialElement se, StreamWriter writer, ref int spatialElementCount)
        {
            string kind = se is Autodesk.Revit.DB.Architecture.Room ? "room"
                : se is Autodesk.Revit.DB.Mechanical.Space ? "space"
                : se is Area ? "area"
                : "spatial";

            string? number = null;
            string? name = null;
            double? areaM2 = null;
            double? volM3 = null;
            bool isPlaced = false;
            bool isEnclosed = false;

            try { number = se.Number; } catch { }
            try
            {
                name = se.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString();
                if (string.IsNullOrEmpty(name)) name = se.Name;
            }
            catch { }

            try
            {
                isPlaced = se.Location != null;
            }
            catch { }

            try
            {
                double a = se.Area;
                if (!double.IsNaN(a) && !double.IsInfinity(a))
                {
                    isEnclosed = a > 1e-6;
                    areaM2 = Math.Round(a * SqFeetToSqM, 4);
                }
            }
            catch { }

            try
            {
                if (se is Autodesk.Revit.DB.Architecture.Room room)
                {
                    double v = room.Volume;
                    if (!double.IsNaN(v) && !double.IsInfinity(v))
                        volM3 = Math.Round(v * CuFeetToCuM, 4);
                }
                else if (se is Autodesk.Revit.DB.Mechanical.Space space)
                {
                    double v = space.Volume;
                    if (!double.IsNaN(v) && !double.IsInfinity(v))
                        volM3 = Math.Round(v * CuFeetToCuM, 4);
                }
            }
            catch { }

            var spRec = new ModelDbDumpRecord
            {
                Kind = "sp",
                SpatialKind = kind,
                SpatialNumber = number,
                Name = name,
                AreaM2 = areaM2,
                VolumeM3 = volM3,
                IsPlaced = isPlaced,
                IsEnclosed = isEnclosed
            };
            writer.WriteLine(JsonSerializer.Serialize(spRec, DumpJsonOptions));
            spatialElementCount++;
        }

        private static void EmitRelationRecord(
            Document doc,
            Element elem,
            Phase? lastPhase,
            StreamWriter writer,
            ref int relationCount)
        {
            string? hostUid = null;
            string? superUid = null;
            string? groupUid = null;
            string? assemblyUid = null;
            string? roomUid = null;
            string? fromRoomUid = null;
            string? toRoomUid = null;

            try
            {
                if (elem is FamilyInstance fi)
                {
                    if (fi.Host != null) hostUid = fi.Host.UniqueId;
                    if (fi.SuperComponent != null) superUid = fi.SuperComponent.UniqueId;

                    Phase? phase = ResolveElementPhase(doc, elem, lastPhase);
                    roomUid = SafeGetRoomUniqueId(fi, phase, mode: 0);
                    fromRoomUid = SafeGetRoomUniqueId(fi, phase, mode: 1);
                    toRoomUid = SafeGetRoomUniqueId(fi, phase, mode: 2);
                }
                else if (elem is Opening op && op.Host != null)
                {
                    hostUid = op.Host.UniqueId;
                }
            }
            catch { }

            try
            {
                if (elem.GroupId != null && elem.GroupId != ElementId.InvalidElementId)
                {
                    groupUid = doc.GetElement(elem.GroupId)?.UniqueId;
                }
            }
            catch { }

            try
            {
                if (elem.AssemblyInstanceId != null && elem.AssemblyInstanceId != ElementId.InvalidElementId)
                {
                    assemblyUid = doc.GetElement(elem.AssemblyInstanceId)?.UniqueId;
                }
            }
            catch { }

            if (hostUid == null && superUid == null && groupUid == null &&
                assemblyUid == null && roomUid == null && fromRoomUid == null && toRoomUid == null)
            {
                return;
            }

            var relRec = new ModelDbDumpRecord
            {
                Kind = "rel",
                HostUniqueId = hostUid,
                SuperComponentUniqueId = superUid,
                GroupUniqueId = groupUid,
                AssemblyUniqueId = assemblyUid,
                RoomUniqueId = roomUid,
                FromRoomUniqueId = fromRoomUid,
                ToRoomUniqueId = toRoomUid
            };
            writer.WriteLine(JsonSerializer.Serialize(relRec, DumpJsonOptions));
            relationCount++;
        }

        private static Phase? GetLastPhase(Document doc)
        {
            try
            {
                PhaseArray? phases = doc.Phases;
                if (phases == null || phases.Size == 0) return null;
                return phases.get_Item(phases.Size - 1);
            }
            catch
            {
                return null;
            }
        }

        private static Phase? ResolveElementPhase(Document doc, Element elem, Phase? lastPhase)
        {
            try
            {
                ElementId createdId = elem.CreatedPhaseId;
                if (createdId != null && createdId != ElementId.InvalidElementId)
                {
                    if (doc.GetElement(createdId) is Phase createdPhase)
                    {
                        return createdPhase;
                    }
                }
            }
            catch { }

            return lastPhase;
        }

        private static string? SafeGetRoomUniqueId(FamilyInstance fi, Phase? phase, int mode)
        {
            try
            {
                Autodesk.Revit.DB.Architecture.Room? r = null;
                if (phase != null)
                {
                    r = mode == 0 ? fi.get_Room(phase)
                        : mode == 1 ? fi.get_FromRoom(phase)
                        : fi.get_ToRoom(phase);
                }
                else
                {
                    r = mode == 0 ? fi.Room
                        : mode == 1 ? fi.FromRoom
                        : fi.ToRoom;
                }

                return r?.UniqueId;
            }
            catch
            {
                return null;
            }
        }

        private static double RoundMm(double feet) => Math.Round(feet * FeetToMm, 2);

        private static void ExportElementParameters(
            Element elem,
            Units docUnits,
            int linkOrdinal,
            StreamWriter writer,
            ParamExportContext ctx)
        {
            // PropertySetElement (Material Assets) can trigger native AccessViolationException
            // on Parameter.StorageType in Revit 2019-2020 (issue #38).
            if (elem is PropertySetElement) return;

            ctx.SeenOnElement.Clear();

            ParameterSet? paramSet;
            try
            {
                paramSet = elem.Parameters;
            }
            catch
            {
                return;
            }

            if (paramSet == null) return;

            foreach (Parameter param in paramSet)
            {
                if (param == null) continue;
                try
                {
                    StorageType st = param.StorageType;
                    if (st == StorageType.None) continue;

                    Definition? def = param.Definition;
                    if (def == null) continue;

                    long rawParamId = param.Id.ToLongId();
                    long paramId = rawParamId;
                    string? sharedGuid = null;

                    if (linkOrdinal > 0 && rawParamId > 0)
                    {
                        if (param.IsShared)
                        {
                            try { sharedGuid = param.GUID.ToString("D"); } catch { }
                        }

                        if (!string.IsNullOrEmpty(sharedGuid) && ctx.GuidToParamId.TryGetValue(sharedGuid!, out long existingId))
                        {
                            paramId = existingId;
                        }
                        else
                        {
                            // Avoid positive local Parameter.Id collisions between host and linked RVT documents
                            paramId = ((long)linkOrdinal << 32) | (uint)rawParamId;
                        }
                    }

                    if (!ctx.SeenOnElement.Add(paramId)) continue;

                    if (!ctx.IsParamAllowed(paramId, def.Name)) continue;

                    if (!ctx.ParamDefs.TryGetValue(paramId, out CachedParamDef? cachedDef))
                    {
                        cachedDef = EmitParamDef(param, def, paramId, sharedGuid, st, docUnits, writer, ctx);
                        ctx.ParamDefs[paramId] = cachedDef;
                    }

                    string? valueText = null;
                    double? valueNum = null;
                    long? valueElementId = null;
                    bool hasValue = param.HasValue;

                    switch (st)
                    {
                        case StorageType.String:
                            if (hasValue)
                            {
                                valueText = param.AsString();
                                if (valueText == null)
                                {
                                    valueText = SafeAsValueString(param);
                                }
                            }
                            break;

                        case StorageType.Integer:
                            if (hasValue)
                            {
                                int intVal = param.AsInteger();
                                valueNum = intVal;
                                valueText = SafeAsValueString(param) ?? intVal.ToString(CultureInfo.InvariantCulture);
                            }
                            break;

                        case StorageType.Double:
                            if (hasValue)
                            {
                                double rawVal = param.AsDouble();
                                double converted = ConvertFromInternal(rawVal, cachedDef);
                                if (!double.IsNaN(converted) && !double.IsInfinity(converted))
                                {
                                    valueNum = converted;
                                }
                                valueText = SafeAsValueString(param);
                            }
                            break;

                        case StorageType.ElementId:
                            if (hasValue)
                            {
                                ElementId eid = param.AsElementId();
                                long idLong = eid != null ? eid.ToLongId() : -1L;
                                if (idLong != -1L)
                                {
                                    valueElementId = idLong;
                                }
                                valueText = SafeAsValueString(param);
                            }
                            break;
                    }

                    // UniqueId omitted intentionally: record attaches to the immediately preceding "el" record.
                    var pRec = new ModelDbDumpRecord
                    {
                        Kind = "p",
                        ParamId = paramId,
                        ValueText = valueText,
                        ValueNum = valueNum,
                        ValueElementId = valueElementId,
                        IsReadOnly = param.IsReadOnly
                    };
                    writer.WriteLine(JsonSerializer.Serialize(pRec, DumpJsonOptions));
                    ctx.ParameterCount++;
                }
                catch
                {
                    // Skip broken individual parameters rather than aborting the whole DB export.
                }
            }
        }

        private static CachedParamDef EmitParamDef(
            Parameter param,
            Definition def,
            long paramId,
            string? precomputedGuid,
            StorageType st,
            Units docUnits,
            StreamWriter writer,
            ParamExportContext ctx)
        {
            var cached = new CachedParamDef
            {
                ParamId = paramId,
                StorageType = st
            };

            string? guid = precomputedGuid;
            if (guid == null && param.IsShared)
            {
                try
                {
                    guid = param.GUID.ToString("D");
                }
                catch
                {
                    // Non-fatal
                }
            }

            if (!string.IsNullOrEmpty(guid) && !ctx.GuidToParamId.ContainsKey(guid!))
            {
                ctx.GuidToParamId[guid!] = paramId;
            }

            string? builtInParam = null;
            if (def is InternalDefinition intDef && intDef.BuiltInParameter != BuiltInParameter.INVALID)
            {
                builtInParam = intDef.BuiltInParameter.ToString();
            }

            string? specTypeId = null;
            string? unitTypeId = null;
            string? unitSymbol = null;

#if REVIT_2019 || REVIT_2020
            try
            {
                specTypeId = def.ParameterType.ToString();
            }
            catch { }

            if (st == StorageType.Double)
            {
                try
                {
                    DisplayUnitType dut = param.DisplayUnitType;
                    cached.DisplayUnit = dut;
                    unitTypeId = dut.ToString();
                    try { unitSymbol = LabelUtils.GetLabelFor(dut); } catch { }
                }
                catch { }
            }
#elif REVIT_2021
            try
            {
                specTypeId = def.ParameterType.ToString();
            }
            catch { }

            if (st == StorageType.Double)
            {
                try
                {
                    ForgeTypeId utId = param.GetUnitTypeId();
                    if (utId != null && !utId.Empty())
                    {
                        cached.UnitTypeId = utId;
                        unitTypeId = utId.TypeId;
                        try { unitSymbol = LabelUtils.GetLabelForUnit(utId); } catch { }
                    }
                }
                catch { }
            }
#else
            ForgeTypeId? dataType = null;
            try
            {
                dataType = def.GetDataType();
                if (dataType != null && !dataType.Empty())
                {
                    specTypeId = dataType.TypeId;
                }
            }
            catch { }

            if (st == StorageType.Double && dataType != null && !dataType.Empty())
            {
                try
                {
                    if (UnitUtils.IsMeasurableSpec(dataType))
                    {
                        FormatOptions fo = docUnits.GetFormatOptions(dataType);
                        ForgeTypeId utId = fo.GetUnitTypeId();
                        if (utId != null && !utId.Empty())
                        {
                            cached.UnitTypeId = utId;
                            unitTypeId = utId.TypeId;

                            try
                            {
                                ForgeTypeId symId = fo.GetSymbolTypeId();
                                if (symId != null && !symId.Empty())
                                {
                                    unitSymbol = LabelUtils.GetLabelForSymbol(symId);
                                }
                            }
                            catch { }

                            if (string.IsNullOrEmpty(unitSymbol))
                            {
                                try { unitSymbol = LabelUtils.GetLabelForUnit(utId); } catch { }
                            }
                        }
                    }
                }
                catch { }
            }
#endif

            var pDefRec = new ModelDbDumpRecord
            {
                Kind = "pdef",
                ParamId = paramId,
                Name = def.Name ?? string.Empty,
                Guid = guid,
                BuiltInParam = builtInParam,
                StorageType = st.ToString(),
                SpecTypeId = specTypeId,
                UnitTypeId = unitTypeId,
                UnitSymbol = unitSymbol
            };
            writer.WriteLine(JsonSerializer.Serialize(pDefRec, DumpJsonOptions));
            ctx.ParamDefCount++;

            return cached;
        }

        private static double ConvertFromInternal(double rawValue, CachedParamDef cached)
        {
#if REVIT_2019 || REVIT_2020
            if (cached.DisplayUnit.HasValue)
            {
                try
                {
                    return UnitUtils.ConvertFromInternalUnits(rawValue, cached.DisplayUnit.Value);
                }
                catch
                {
                    return rawValue;
                }
            }
            return rawValue;
#else
            if (cached.UnitTypeId != null)
            {
                try
                {
                    return UnitUtils.ConvertFromInternalUnits(rawValue, cached.UnitTypeId);
                }
                catch
                {
                    return rawValue;
                }
            }
            return rawValue;
#endif
        }

        private static string? SafeAsValueString(Parameter param)
        {
            try
            {
                return param.AsValueString();
            }
            catch
            {
                return null;
            }
        }

        internal static string ResolveDocKey(Document doc)
        {
            string? uniqueId = doc.ProjectInformation?.UniqueId;
            if (!string.IsNullOrWhiteSpace(uniqueId))
            {
                return uniqueId!;
            }

            if (doc.IsFamilyDocument && doc.OwnerFamily != null && !string.IsNullOrWhiteSpace(doc.OwnerFamily.UniqueId))
            {
                return "fam_" + doc.OwnerFamily.UniqueId;
            }

            string seed = !string.IsNullOrWhiteSpace(doc.PathName)
                ? doc.PathName
                : (doc.Title ?? "untitled");

            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(seed));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return "doc_" + sb;
            }
        }

        private static string? SafeGetFamilyName(ElementType et)
        {
            try
            {
                return et.FamilyName;
            }
            catch
            {
                return null;
            }
        }

        private static string? ResolveLevelUniqueId(Element elem, Dictionary<long, string> levelIdToUniqueId)
        {
            if (levelIdToUniqueId.Count == 0) return null;

            ElementId lvlId = elem.LevelId;
            if (lvlId != null && lvlId != ElementId.InvalidElementId)
            {
                if (levelIdToUniqueId.TryGetValue(lvlId.ToLongId(), out string? uid))
                {
                    return uid;
                }
            }

            foreach (BuiltInParameter bip in LevelFallbackParams)
            {
                Parameter? p = elem.get_Parameter(bip);
                if (p != null && p.StorageType == StorageType.ElementId)
                {
                    ElementId id = p.AsElementId();
                    if (id != null && id != ElementId.InvalidElementId &&
                        levelIdToUniqueId.TryGetValue(id.ToLongId(), out string? uid))
                    {
                        return uid;
                    }
                }
            }

            return null;
        }

        private static SyncDbPluginResult? TryExecuteDelta(
            Document doc,
            SyncDbRequest request,
            string docKey,
            string dumpFilePath,
            long? activeViewId,
            string? activeViewName,
            List<string>? scopeParamNames,
            DocumentChangeTracker.DocChangeSnapshot changeSnap,
            string? docVersionGuid,
            int? docNumberOfSaves,
            bool docIsModified,
            string pluginSessionId,
            string scopeHash,
            string unitsHash,
            Stopwatch sw)
        {
            var scopeCategories = new List<string>();
            var requestedCategoryIdSet = new HashSet<long>();
            if (request.Categories != null && request.Categories.Count > 0)
            {
                foreach (string rawCat in request.Categories)
                {
                    if (string.IsNullOrWhiteSpace(rawCat)) continue;
                    ElementId? catId = CategoryResolver.ResolveCategoryId(doc, rawCat.Trim());
                    if (catId != null)
                    {
                        requestedCategoryIdSet.Add(catId.ToLongId());
                        scopeCategories.Add(rawCat.Trim());
                    }
                }
                if (requestedCategoryIdSet.Count == 0)
                {
                    return null;
                }
            }

            try
            {
                // 1. Levels (always refreshed in full — tiny table)
                var levelIdToUniqueId = new Dictionary<long, string>();
                var levels = new FilteredElementCollector(doc)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .ToList();
                foreach (var lvl in levels)
                {
                    levelIdToUniqueId[lvl.Id.ToLongId()] = lvl.UniqueId;
                }

                // 2. Worksets
                var worksetNames = new Dictionary<int, string>();
                var worksetLookups = new List<(string UniqueId, long Id, string Name)>();
                if (doc.IsWorkshared)
                {
                    try
                    {
                        foreach (Workset ws in new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset))
                        {
                            string wsName = ws.Name ?? string.Empty;
                            worksetNames[ws.Id.IntegerValue] = wsName;
                            worksetLookups.Add((ws.UniqueId.ToString("D"), ws.Id.IntegerValue, wsName));
                        }
                    }
                    catch { }
                }

                // 3. Classify dirty elements
                var deltaTypes = new Dictionary<long, ElementType>();
                var deltaInstances = new List<Element>();
                var deletedIds = new HashSet<long>(changeSnap.DeletedIds);

                foreach (long idLong in changeSnap.DirtyIds)
                {
                    Element? elem = null;
                    try { elem = doc.GetElement(ElementIdExtensions.FromLongId(idLong)); } catch { }
                    if (elem == null)
                    {
                        deletedIds.Add(idLong);
                        continue;
                    }

                    if (elem is Level) continue;

                    Category? cat = elem.Category;
                    if (cat == null) continue;

                    long catIdLong = cat.Id.ToLongId();
                    if (requestedCategoryIdSet.Count > 0)
                    {
                        if (!requestedCategoryIdSet.Contains(catIdLong)) continue;
                    }
                    else
                    {
                        if (cat.CategoryType != CategoryType.Model) continue;
                        if (string.IsNullOrWhiteSpace(cat.Name)) continue;
                        if (ExcludedDefaultCategoryIds.Contains(catIdLong)) continue;
                    }

                    if (elem is ElementType et)
                    {
                        deltaTypes[idLong] = et;
                    }
                    else
                    {
                        deltaInstances.Add(elem);
                        ElementId typeId = elem.GetTypeId();
                        if (typeId != null && typeId != ElementId.InvalidElementId)
                        {
                            long typeIdLong = typeId.ToLongId();
                            if (!deltaTypes.ContainsKey(typeIdLong) && doc.GetElement(typeId) is ElementType instType)
                            {
                                deltaTypes[typeIdLong] = instType;
                            }
                        }
                    }
                }

                ParamExportContext? paramCtx = request.IncludeParams
                    ? new ParamExportContext(scopeParamNames)
                    : null;

                Units hostUnits = doc.GetUnits();
                Phase? hostLastPhase = GetLastPhase(doc);

                int levelCount = 0;
                int lookupCount = 0;
                int typeCount = 0;
                int elementCount = 0;
                int geometryCount = 0;
                int spatialElementCount = 0;
                int relationCount = 0;

                using (var fs = new FileStream(dumpFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 65536))
                {
                    foreach (Level lvl in levels)
                    {
                        var rec = new ModelDbDumpRecord
                        {
                            Kind = "lvl",
                            UniqueId = lvl.UniqueId,
                            ElementId = lvl.Id.ToLongId(),
                            Name = lvl.Name ?? string.Empty,
                            ElevMm = Math.Round(lvl.Elevation * FeetToMm, 3)
                        };
                        writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                        levelCount++;
                    }

                    foreach (Material mat in new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>())
                    {
                        var rec = new ModelDbDumpRecord
                        {
                            Kind = "lkp",
                            UniqueId = mat.UniqueId,
                            ElementId = mat.Id.ToLongId(),
                            LookupKind = "material",
                            Name = mat.Name ?? string.Empty
                        };
                        writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                        lookupCount++;
                    }

                    if (doc.Phases != null)
                    {
                        foreach (Phase phase in doc.Phases)
                        {
                            if (phase == null) continue;
                            var rec = new ModelDbDumpRecord
                            {
                                Kind = "lkp",
                                UniqueId = phase.UniqueId,
                                ElementId = phase.Id.ToLongId(),
                                LookupKind = "phase",
                                Name = phase.Name ?? string.Empty
                            };
                            writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                            lookupCount++;
                        }
                    }

                    foreach (var ws in worksetLookups)
                    {
                        var rec = new ModelDbDumpRecord
                        {
                            Kind = "lkp",
                            UniqueId = ws.UniqueId,
                            ElementId = ws.Id,
                            LookupKind = "workset",
                            Name = ws.Name
                        };
                        writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                        lookupCount++;
                    }

                    foreach (var kvp in deltaTypes)
                    {
                        ElementType et = kvp.Value;
                        var rec = new ModelDbDumpRecord
                        {
                            Kind = "el",
                            UniqueId = et.UniqueId,
                            ElementId = kvp.Key,
                            IsType = true,
                            Category = et.Category?.Name ?? string.Empty,
                            CategoryId = et.Category?.Id.ToLongId() ?? 0,
                            FamilyName = SafeGetFamilyName(et),
                            TypeName = et.Name
                        };
                        writer.WriteLine(JsonSerializer.Serialize(rec, DumpJsonOptions));
                        typeCount++;

                        if (paramCtx != null)
                        {
                            ExportElementParameters(et, hostUnits, linkOrdinal: 0, writer, paramCtx);
                        }
                    }

                    foreach (Element elem in deltaInstances)
                    {
                        EmitInstanceRecord(
                            doc,
                            elem,
                            linkUniqueId: null,
                            linkOrdinal: 0,
                            docUnits: hostUnits,
                            lastPhase: hostLastPhase,
                            exportedTypes: deltaTypes,
                            levelIdToUniqueId: levelIdToUniqueId,
                            worksetNames: worksetNames,
                            paramCtx: paramCtx,
                            includeGeometry: request.IncludeGeometry,
                            includeRelations: request.IncludeRelations,
                            writer: writer,
                            ref elementCount,
                            ref geometryCount,
                            ref spatialElementCount,
                            ref relationCount);
                    }
                }

                sw.Stop();
                DocumentChangeTracker.AcknowledgeSynced(docKey, changeSnap.ChangeSeq, docVersionGuid);

                return new SyncDbPluginResult
                {
                    Success = true,
                    SyncMode = "delta",
                    DocKey = docKey,
                    DocTitle = doc.Title ?? string.Empty,
                    DocPath = doc.PathName ?? string.Empty,
                    RevitVersion = doc.Application?.VersionNumber ?? string.Empty,
                    IsWorkshared = doc.IsWorkshared,
                    ActiveViewId = activeViewId,
                    ActiveViewName = activeViewName,
                    DumpFilePath = dumpFilePath,
                    LevelCount = levelCount,
                    TypeCount = typeCount,
                    ElementCount = elementCount,
                    LookupCount = lookupCount,
                    ParamDefCount = paramCtx?.ParamDefCount ?? 0,
                    ParameterCount = paramCtx?.ParameterCount ?? 0,
                    GeometryCount = geometryCount,
                    SpatialElementCount = spatialElementCount,
                    RelationCount = relationCount,
                    ExportDurationMs = sw.ElapsedMilliseconds,
                    ScopeCategories = scopeCategories.Count > 0 ? scopeCategories : null,
                    ActiveViewOnly = request.ActiveViewOnly,
                    IncludeParams = request.IncludeParams,
                    ScopeParamNames = scopeParamNames,
                    IncludeLinks = false,
                    IncludeViews = request.IncludeViews,
                    IncludeGeometry = request.IncludeGeometry,
                    IncludeRelations = request.IncludeRelations,
                    DocVersionGuid = docVersionGuid,
                    DocNumberOfSaves = docNumberOfSaves,
                    DocIsModified = docIsModified,
                    PluginSessionId = pluginSessionId,
                    PluginChangeSeq = changeSnap.ChangeSeq,
                    ScopeHash = scopeHash,
                    UnitsHash = unitsHash,
                    DeletedElementIds = deletedIds.Count > 0 ? deletedIds.ToList() : null
                };
            }
            catch
            {
                try
                {
                    if (File.Exists(dumpFilePath)) File.Delete(dumpFilePath);
                }
                catch { }
                return null; // Fallback to full sync
            }
        }

        private static string ComputeScopeHash(
            List<string>? categories,
            bool activeViewOnly,
            long? activeViewId,
            bool includeParams,
            List<string>? paramNames,
            bool includeLinks,
            List<string>? linkNames,
            bool includeViews,
            bool includeGeometry,
            bool includeRelations)
        {
            var sb = new StringBuilder();
            sb.Append("cat=");
            if (categories != null && categories.Count > 0)
            {
                sb.Append(string.Join("|", categories
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim().ToLowerInvariant())
                    .Distinct()
                    .OrderBy(c => c, StringComparer.Ordinal)));
            }
            sb.Append(";avo=").Append(activeViewOnly ? "1" : "0");
            if (activeViewOnly && activeViewId.HasValue) sb.Append(':').Append(activeViewId.Value);
            sb.Append(";ip=").Append(includeParams ? "1" : "0");
            sb.Append(";pn=");
            if (paramNames != null && paramNames.Count > 0)
            {
                sb.Append(string.Join("|", paramNames
                    .Select(p => p.Trim().ToLowerInvariant())
                    .Distinct()
                    .OrderBy(p => p, StringComparer.Ordinal)));
            }
            sb.Append(";il=").Append(includeLinks ? "1" : "0");
            sb.Append(";ln=");
            if (linkNames != null && linkNames.Count > 0)
            {
                sb.Append(string.Join("|", linkNames
                    .Select(l => l.Trim().ToLowerInvariant())
                    .Distinct()
                    .OrderBy(l => l, StringComparer.Ordinal)));
            }
            sb.Append(";iv=").Append(includeViews ? "1" : "0");
            sb.Append(";ig=").Append(includeGeometry ? "1" : "0");
            sb.Append(";ir=").Append(includeRelations ? "1" : "0");

            return ComputeShortSha256(sb.ToString());
        }

        private static string ComputeUnitsHash(Units units)
        {
            try
            {
                var sb = new StringBuilder();
#if REVIT_2019 || REVIT_2020
                UnitType[] types = { UnitType.UT_Length, UnitType.UT_Area, UnitType.UT_Volume, UnitType.UT_Angle };
                foreach (UnitType ut in types)
                {
                    FormatOptions fo = units.GetFormatOptions(ut);
                    sb.Append((int)ut).Append('=').Append((int)fo.DisplayUnits).Append(';');
                }
#else
                ForgeTypeId[] specs = { SpecTypeId.Length, SpecTypeId.Area, SpecTypeId.Volume, SpecTypeId.Angle };
                foreach (ForgeTypeId spec in specs)
                {
                    FormatOptions fo = units.GetFormatOptions(spec);
                    sb.Append(spec.TypeId).Append('=').Append(fo.GetUnitTypeId()?.TypeId ?? string.Empty).Append(';');
                }
#endif
                return ComputeShortSha256(sb.ToString());
            }
            catch
            {
                return "units_unknown";
            }
        }

        private static string ComputeShortSha256(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
                var sb = new StringBuilder(32);
                for (int i = 0; i < 16; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }
    }
}
