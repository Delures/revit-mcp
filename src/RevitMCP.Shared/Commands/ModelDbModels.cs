using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Commands
{
    public class SyncDbRequest
    {
        [JsonPropertyName("actionSummary")]
        public string? ActionSummary { get; set; }

        [JsonPropertyName("categories")]
        public List<string>? Categories { get; set; }

        [JsonPropertyName("activeViewOnly")]
        public bool ActiveViewOnly { get; set; }

        [JsonPropertyName("includeParams")]
        public bool IncludeParams { get; set; } = true;

        [JsonPropertyName("paramNames")]
        public List<string>? ParamNames { get; set; }

        [JsonPropertyName("includeLinks")]
        public bool IncludeLinks { get; set; }

        [JsonPropertyName("linkNames")]
        public List<string>? LinkNames { get; set; }

        [JsonPropertyName("includeViews")]
        public bool IncludeViews { get; set; }

        [JsonPropertyName("includeGeometry")]
        public bool IncludeGeometry { get; set; }

        [JsonPropertyName("includeRelations")]
        public bool IncludeRelations { get; set; }

        [JsonPropertyName("forceFull")]
        public bool ForceFull { get; set; }

        /// <summary>
        /// Stage 4: freshness metadata read from local model.db by CLI before calling plugin.
        /// Used to skip export ("up_to_date") or perform delta export ("delta").
        /// </summary>
        [JsonPropertyName("knownState")]
        public SyncDbKnownState? KnownState { get; set; }
    }

    public class SyncDbKnownState
    {
        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }

        [JsonPropertyName("docVersionGuid")]
        public string? DocVersionGuid { get; set; }

        [JsonPropertyName("docNumberOfSaves")]
        public int? DocNumberOfSaves { get; set; }

        [JsonPropertyName("docIsModified")]
        public bool DocIsModified { get; set; }

        [JsonPropertyName("pluginSessionId")]
        public string? PluginSessionId { get; set; }

        [JsonPropertyName("pluginChangeSeq")]
        public long PluginChangeSeq { get; set; }

        [JsonPropertyName("scopeHash")]
        public string? ScopeHash { get; set; }

        [JsonPropertyName("unitsHash")]
        public string? UnitsHash { get; set; }
    }

    public class SyncDbPluginResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("docKey")]
        public string DocKey { get; set; } = string.Empty;

        [JsonPropertyName("docTitle")]
        public string DocTitle { get; set; } = string.Empty;

        [JsonPropertyName("docPath")]
        public string DocPath { get; set; } = string.Empty;

        [JsonPropertyName("revitVersion")]
        public string RevitVersion { get; set; } = string.Empty;

        [JsonPropertyName("isWorkshared")]
        public bool IsWorkshared { get; set; }

        [JsonPropertyName("activeViewId")]
        public long? ActiveViewId { get; set; }

        [JsonPropertyName("activeViewName")]
        public string? ActiveViewName { get; set; }

        [JsonPropertyName("dumpFilePath")]
        public string DumpFilePath { get; set; } = string.Empty;

        [JsonPropertyName("levelCount")]
        public int LevelCount { get; set; }

        [JsonPropertyName("typeCount")]
        public int TypeCount { get; set; }

        [JsonPropertyName("elementCount")]
        public int ElementCount { get; set; }

        [JsonPropertyName("lookupCount")]
        public int LookupCount { get; set; }

        [JsonPropertyName("paramDefCount")]
        public int ParamDefCount { get; set; }

        [JsonPropertyName("parameterCount")]
        public int ParameterCount { get; set; }

        [JsonPropertyName("linkCount")]
        public int LinkCount { get; set; }

        [JsonPropertyName("viewCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ViewCount { get; set; }

        [JsonPropertyName("sheetCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int SheetCount { get; set; }

        [JsonPropertyName("viewportCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ViewportCount { get; set; }

        [JsonPropertyName("scheduleInstanceCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ScheduleInstanceCount { get; set; }

        [JsonPropertyName("geometryCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int GeometryCount { get; set; }

        [JsonPropertyName("spatialElementCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int SpatialElementCount { get; set; }

        [JsonPropertyName("relationCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RelationCount { get; set; }

        [JsonPropertyName("exportDurationMs")]
        public long ExportDurationMs { get; set; }

        [JsonPropertyName("scopeCategories")]
        public List<string>? ScopeCategories { get; set; }

        [JsonPropertyName("activeViewOnly")]
        public bool ActiveViewOnly { get; set; }

        [JsonPropertyName("includeParams")]
        public bool IncludeParams { get; set; }

        [JsonPropertyName("scopeParamNames")]
        public List<string>? ScopeParamNames { get; set; }

        [JsonPropertyName("includeLinks")]
        public bool IncludeLinks { get; set; }

        [JsonPropertyName("scopeLinkNames")]
        public List<string>? ScopeLinkNames { get; set; }

        [JsonPropertyName("includeViews")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IncludeViews { get; set; }

        [JsonPropertyName("includeGeometry")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IncludeGeometry { get; set; }

        [JsonPropertyName("includeRelations")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IncludeRelations { get; set; }

        // Stage 4: freshness & delta metadata
        [JsonPropertyName("syncMode")]
        public string SyncMode { get; set; } = "full";

        [JsonPropertyName("docVersionGuid")]
        public string? DocVersionGuid { get; set; }

        [JsonPropertyName("docNumberOfSaves")]
        public int? DocNumberOfSaves { get; set; }

        [JsonPropertyName("docIsModified")]
        public bool DocIsModified { get; set; }

        [JsonPropertyName("pluginSessionId")]
        public string? PluginSessionId { get; set; }

        [JsonPropertyName("pluginChangeSeq")]
        public long PluginChangeSeq { get; set; }

        [JsonPropertyName("scopeHash")]
        public string? ScopeHash { get; set; }

        [JsonPropertyName("unitsHash")]
        public string? UnitsHash { get; set; }

        [JsonPropertyName("deletedElementIds")]
        public List<long>? DeletedElementIds { get; set; }
    }

    public class SyncDbResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("docKey")]
        public string DocKey { get; set; } = string.Empty;

        [JsonPropertyName("docTitle")]
        public string DocTitle { get; set; } = string.Empty;

        [JsonPropertyName("docPath")]
        public string DocPath { get; set; } = string.Empty;

        [JsonPropertyName("revitVersion")]
        public string RevitVersion { get; set; } = string.Empty;

        [JsonPropertyName("isWorkshared")]
        public bool IsWorkshared { get; set; }

        [JsonPropertyName("activeViewId")]
        public long? ActiveViewId { get; set; }

        [JsonPropertyName("activeViewName")]
        public string? ActiveViewName { get; set; }

        [JsonPropertyName("dbPath")]
        public string DbPath { get; set; } = string.Empty;

        [JsonPropertyName("dbRevision")]
        public long DbRevision { get; set; }

        [JsonPropertyName("syncedAtUtc")]
        public string SyncedAtUtc { get; set; } = string.Empty;

        [JsonPropertyName("levelCount")]
        public int LevelCount { get; set; }

        [JsonPropertyName("typeCount")]
        public int TypeCount { get; set; }

        [JsonPropertyName("elementCount")]
        public int ElementCount { get; set; }

        [JsonPropertyName("lookupCount")]
        public int LookupCount { get; set; }

        [JsonPropertyName("paramDefCount")]
        public int ParamDefCount { get; set; }

        [JsonPropertyName("parameterCount")]
        public int ParameterCount { get; set; }

        [JsonPropertyName("linkCount")]
        public int LinkCount { get; set; }

        [JsonPropertyName("viewCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ViewCount { get; set; }

        [JsonPropertyName("sheetCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int SheetCount { get; set; }

        [JsonPropertyName("viewportCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ViewportCount { get; set; }

        [JsonPropertyName("scheduleInstanceCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ScheduleInstanceCount { get; set; }

        [JsonPropertyName("geometryCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int GeometryCount { get; set; }

        [JsonPropertyName("spatialElementCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int SpatialElementCount { get; set; }

        [JsonPropertyName("relationCount")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RelationCount { get; set; }

        [JsonPropertyName("exportDurationMs")]
        public long ExportDurationMs { get; set; }

        [JsonPropertyName("importDurationMs")]
        public long ImportDurationMs { get; set; }

        [JsonPropertyName("totalDurationMs")]
        public long TotalDurationMs { get; set; }

        [JsonPropertyName("scopeCategories")]
        public List<string>? ScopeCategories { get; set; }

        [JsonPropertyName("activeViewOnly")]
        public bool ActiveViewOnly { get; set; }

        [JsonPropertyName("includeParams")]
        public bool IncludeParams { get; set; }

        [JsonPropertyName("scopeParamNames")]
        public List<string>? ScopeParamNames { get; set; }

        [JsonPropertyName("includeLinks")]
        public bool IncludeLinks { get; set; }

        [JsonPropertyName("scopeLinkNames")]
        public List<string>? ScopeLinkNames { get; set; }

        [JsonPropertyName("includeViews")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IncludeViews { get; set; }

        [JsonPropertyName("includeGeometry")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IncludeGeometry { get; set; }

        [JsonPropertyName("includeRelations")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IncludeRelations { get; set; }

        // Stage 4: sync mode & delta stats
        [JsonPropertyName("syncMode")]
        public string SyncMode { get; set; } = "full";

        [JsonPropertyName("deltaUpdatedElements")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int DeltaUpdatedElements { get; set; }

        [JsonPropertyName("deltaDeletedElements")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int DeltaDeletedElements { get; set; }
    }

    /// <summary>
    /// Compact NDJSON line record streamed by the plugin during sync_db.
    /// Kind is:
    ///   "lnk"  - links (RevitLinkInstance)
    ///   "lvl"  - levels
    ///   "lkp"  - lookup_elements (materials, phases, worksets)
    ///   "el"   - elements / types
    ///   "pdef" - param_defs
    ///   "p"    - parameters (if UniqueId is omitted, attaches to the most recently emitted "el")
    ///   "vw"   - Stage 5A views
    ///   "sh"   - Stage 5A sheets
    ///   "vp"   - Stage 5A viewports
    ///   "sci"  - Stage 5A schedule_instances
    ///   "geo"  - Stage 5B geometry (location + bounding box in mm)
    ///   "sp"   - Stage 5B spatial_elements (Room / Space / Area)
    ///   "rel"  - Stage 5C element_relations (host / super_component / group / assembly / room / from_room / to_room)
    /// </summary>
    public class ModelDbDumpRecord
    {
        [JsonPropertyName("k")]
        public string Kind { get; set; } = string.Empty;

        [JsonPropertyName("u")]
        public string? UniqueId { get; set; }

        [JsonPropertyName("eid")]
        public long? ElementId { get; set; }

        // Link reference for levels/elements exported from a RevitLinkInstance (null = host model, link_row_id = 0)
        [JsonPropertyName("lku")]
        public string? LinkUniqueId { get; set; }

        // Link metadata fields (Kind = "lnk")
        [JsonPropertyName("dt")]
        public string? DocTitle { get; set; }

        [JsonPropertyName("dp")]
        public string? DocPath { get; set; }

        [JsonPropertyName("ld")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsLoaded { get; set; }

        // Level / Lookup / ParamDef name
        [JsonPropertyName("n")]
        public string? Name { get; set; }

        [JsonPropertyName("elev")]
        public double? ElevMm { get; set; }

        // Lookup fields
        [JsonPropertyName("lk")]
        public string? LookupKind { get; set; }

        // Element / Type fields
        [JsonPropertyName("t")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsType { get; set; }

        [JsonPropertyName("cat")]
        public string? Category { get; set; }

        [JsonPropertyName("cid")]
        public long? CategoryId { get; set; }

        [JsonPropertyName("fam")]
        public string? FamilyName { get; set; }

        [JsonPropertyName("tn")]
        public string? TypeName { get; set; }

        [JsonPropertyName("tu")]
        public string? TypeUniqueId { get; set; }

        [JsonPropertyName("lu")]
        public string? LevelUniqueId { get; set; }

        [JsonPropertyName("ws")]
        public string? WorksetName { get; set; }

        // ParamDef / Parameter fields
        [JsonPropertyName("pid")]
        public long? ParamId { get; set; }

        [JsonPropertyName("g")]
        public string? Guid { get; set; }

        [JsonPropertyName("bip")]
        public string? BuiltInParam { get; set; }

        [JsonPropertyName("st")]
        public string? StorageType { get; set; }

        [JsonPropertyName("sp")]
        public string? SpecTypeId { get; set; }

        [JsonPropertyName("ut")]
        public string? UnitTypeId { get; set; }

        [JsonPropertyName("us")]
        public string? UnitSymbol { get; set; }

        [JsonPropertyName("vt")]
        public string? ValueText { get; set; }

        [JsonPropertyName("vn")]
        public double? ValueNum { get; set; }

        [JsonPropertyName("ve")]
        public long? ValueElementId { get; set; }

        [JsonPropertyName("ro")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsReadOnly { get; set; }

        // Stage 5A: views / sheets / viewports / schedule_instances
        [JsonPropertyName("vty")]
        public string? ViewType { get; set; }

        [JsonPropertyName("sc")]
        public int? Scale { get; set; }

        [JsonPropertyName("tpl")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsTemplate { get; set; }

        [JsonPropertyName("tplu")]
        public string? TemplateUniqueId { get; set; }

        [JsonPropertyName("disc")]
        public string? Discipline { get; set; }

        [JsonPropertyName("snum")]
        public string? SheetNumber { get; set; }

        [JsonPropertyName("snam")]
        public string? SheetName { get; set; }

        [JsonPropertyName("ph")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsPlaceholder { get; set; }

        [JsonPropertyName("shu")]
        public string? SheetUniqueId { get; set; }

        [JsonPropertyName("vwu")]
        public string? ViewUniqueId { get; set; }

        [JsonPropertyName("dnum")]
        public string? DetailNumber { get; set; }

        [JsonPropertyName("scu")]
        public string? ScheduleUniqueId { get; set; }

        // Stage 5B: geometry & spatial_elements
        [JsonPropertyName("gk")]
        public string? LocKind { get; set; }

        [JsonPropertyName("lx")]
        public double? LocX { get; set; }

        [JsonPropertyName("ly")]
        public double? LocY { get; set; }

        [JsonPropertyName("lz")]
        public double? LocZ { get; set; }

        [JsonPropertyName("ex")]
        public double? EndX { get; set; }

        [JsonPropertyName("ey")]
        public double? EndY { get; set; }

        [JsonPropertyName("ez")]
        public double? EndZ { get; set; }

        [JsonPropertyName("rot")]
        public double? RotationDeg { get; set; }

        [JsonPropertyName("mnx")]
        public double? MinX { get; set; }

        [JsonPropertyName("mny")]
        public double? MinY { get; set; }

        [JsonPropertyName("mnz")]
        public double? MinZ { get; set; }

        [JsonPropertyName("mxx")]
        public double? MaxX { get; set; }

        [JsonPropertyName("mxy")]
        public double? MaxY { get; set; }

        [JsonPropertyName("mxz")]
        public double? MaxZ { get; set; }

        [JsonPropertyName("spk")]
        public string? SpatialKind { get; set; }

        [JsonPropertyName("spn")]
        public string? SpatialNumber { get; set; }

        [JsonPropertyName("area")]
        public double? AreaM2 { get; set; }

        [JsonPropertyName("vol")]
        public double? VolumeM3 { get; set; }

        [JsonPropertyName("pl")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsPlaced { get; set; }

        [JsonPropertyName("enc")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsEnclosed { get; set; }

        // Stage 5C: element_relations
        [JsonPropertyName("hu")]
        public string? HostUniqueId { get; set; }

        [JsonPropertyName("scpu")]
        public string? SuperComponentUniqueId { get; set; }

        [JsonPropertyName("grpu")]
        public string? GroupUniqueId { get; set; }

        [JsonPropertyName("asmu")]
        public string? AssemblyUniqueId { get; set; }

        [JsonPropertyName("rmu")]
        public string? RoomUniqueId { get; set; }

        [JsonPropertyName("frmu")]
        public string? FromRoomUniqueId { get; set; }

        [JsonPropertyName("trmu")]
        public string? ToRoomUniqueId { get; set; }
    }

    public class QuerySqlRequest
    {
        [JsonPropertyName("sql")]
        public string Sql { get; set; } = string.Empty;

        [JsonPropertyName("limit")]
        public int Limit { get; set; } = 200;

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }
    }

    public class QuerySqlResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }

        [JsonPropertyName("docTitle")]
        public string? DocTitle { get; set; }

        [JsonPropertyName("dbRevision")]
        public long DbRevision { get; set; }

        [JsonPropertyName("columns")]
        public List<string> Columns { get; set; } = new List<string>();

        [JsonPropertyName("rows")]
        public List<object?[]> Rows { get; set; } = new List<object?[]>();

        [JsonPropertyName("rowCount")]
        public int RowCount { get; set; }

        [JsonPropertyName("truncated")]
        public bool Truncated { get; set; }

        [JsonPropertyName("hint")]
        public string? Hint { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }
    }

    // ==================== Stage 3: Staged Apply ====================

    public class StageSqlRequest
    {
        [JsonPropertyName("sql")]
        public string Sql { get; set; } = string.Empty;

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }
    }

    public class StagedQueueCounts
    {
        [JsonPropertyName("paramUpdates")]
        public int ParamUpdates { get; set; }

        [JsonPropertyName("typeChanges")]
        public int TypeChanges { get; set; }

        [JsonPropertyName("deletes")]
        public int Deletes { get; set; }

        [JsonPropertyName("totalPending")]
        public int TotalPending => ParamUpdates + TypeChanges + Deletes;
    }

    public class StageSqlResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }

        [JsonPropertyName("affectedRows")]
        public int AffectedRows { get; set; }

        [JsonPropertyName("pending")]
        public StagedQueueCounts Pending { get; set; } = new StagedQueueCounts();

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }
    }

    public class ApplyChangesRequest
    {
        [JsonPropertyName("actionSummary")]
        public string? ActionSummary { get; set; }

        [JsonPropertyName("transactionName")]
        public string TransactionName { get; set; } = string.Empty;

        [JsonPropertyName("errorPolicy")]
        public string ErrorPolicy { get; set; } = "best_effort";

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("chunkSize")]
        public int ChunkSize { get; set; } = 500;

        [JsonPropertyName("onlyEmpty")]
        public bool OnlyEmpty { get; set; }

        [JsonPropertyName("clearApplied")]
        public bool ClearApplied { get; set; } = true;

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }
    }

    public class StagedTypeChangeItem
    {
        [JsonPropertyName("changeId")]
        public long ChangeId { get; set; }

        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("newTypeUniqueId")]
        public string NewTypeUniqueId { get; set; } = string.Empty;
    }

    public class StagedParamUpdateItem
    {
        [JsonPropertyName("changeId")]
        public long ChangeId { get; set; }

        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("paramId")]
        public long ParamId { get; set; }

        [JsonPropertyName("paramName")]
        public string? ParamName { get; set; }

        [JsonPropertyName("paramGuid")]
        public string? ParamGuid { get; set; }

        [JsonPropertyName("builtInParam")]
        public string? BuiltInParam { get; set; }

        [JsonPropertyName("storageType")]
        public string? StorageType { get; set; }

        [JsonPropertyName("unitTypeId")]
        public string? UnitTypeId { get; set; }

        [JsonPropertyName("newValueText")]
        public string? NewValueText { get; set; }

        [JsonPropertyName("newValueNum")]
        public double? NewValueNum { get; set; }

        [JsonPropertyName("newElementId")]
        public long? NewElementId { get; set; }

        [JsonPropertyName("newElementUniqueId")]
        public string? NewElementUniqueId { get; set; }

        [JsonPropertyName("valueMode")]
        public string ValueMode { get; set; } = "auto";
    }

    public class StagedDeleteItem
    {
        [JsonPropertyName("changeId")]
        public long ChangeId { get; set; }

        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;
    }

    public class ApplyChangesPluginRequest
    {
        [JsonPropertyName("actionSummary")]
        public string? ActionSummary { get; set; }

        [JsonPropertyName("expectedDocKey")]
        public string ExpectedDocKey { get; set; } = string.Empty;

        [JsonPropertyName("transactionName")]
        public string TransactionName { get; set; } = string.Empty;

        [JsonPropertyName("errorPolicy")]
        public string ErrorPolicy { get; set; } = "best_effort";

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("chunkSize")]
        public int ChunkSize { get; set; } = 500;

        [JsonPropertyName("onlyEmpty")]
        public bool OnlyEmpty { get; set; }

        [JsonPropertyName("typeChanges")]
        public List<StagedTypeChangeItem> TypeChanges { get; set; } = new List<StagedTypeChangeItem>();

        [JsonPropertyName("paramUpdates")]
        public List<StagedParamUpdateItem> ParamUpdates { get; set; } = new List<StagedParamUpdateItem>();

        [JsonPropertyName("deletes")]
        public List<StagedDeleteItem> Deletes { get; set; } = new List<StagedDeleteItem>();
    }

    public class ApplyChangesSummary
    {
        [JsonPropertyName("applied")]
        public int Applied { get; set; }

        [JsonPropertyName("skippedReadonly")]
        public int SkippedReadonly { get; set; }

        [JsonPropertyName("skippedCheckedOut")]
        public int SkippedCheckedOut { get; set; }

        [JsonPropertyName("skippedNonEmpty")]
        public int SkippedNonEmpty { get; set; }

        [JsonPropertyName("skippedUnchanged")]
        public int SkippedUnchanged { get; set; }

        [JsonPropertyName("skippedNotFound")]
        public int SkippedNotFound { get; set; }

        [JsonPropertyName("skippedLinked")]
        public int SkippedLinked { get; set; }

        [JsonPropertyName("failed")]
        public int Failed { get; set; }
    }

    public class StagedChangeOutcome
    {
        [JsonPropertyName("queue")]
        public string Queue { get; set; } = string.Empty; // "type" | "param" | "delete"

        [JsonPropertyName("changeId")]
        public long ChangeId { get; set; }

        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("paramId")]
        public long? ParamId { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty; // "applied" | "skipped" | "failed"

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }
    }

    public class ApplyChangeWarning
    {
        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("elementCount")]
        public int ElementCount { get; set; }

        [JsonPropertyName("elementIds")]
        public List<long>? ElementIds { get; set; }

        [JsonPropertyName("truncated")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Truncated { get; set; }
    }

    public class AppliedParamSnapshot
    {
        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("paramId")]
        public long ParamId { get; set; }

        [JsonPropertyName("valueText")]
        public string? ValueText { get; set; }

        [JsonPropertyName("valueNum")]
        public double? ValueNum { get; set; }

        [JsonPropertyName("valueElementId")]
        public long? ValueElementId { get; set; }

        [JsonPropertyName("isReadOnly")]
        public bool IsReadOnly { get; set; }
    }

    public class AppliedTypeSnapshot
    {
        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("newTypeUniqueId")]
        public string NewTypeUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("familyName")]
        public string? FamilyName { get; set; }

        [JsonPropertyName("typeName")]
        public string? TypeName { get; set; }
    }

    public class ApplyChangesPluginResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "error"; // "ok" | "partial" | "rolled_back" | "error"

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("summary")]
        public ApplyChangesSummary Summary { get; set; } = new ApplyChangesSummary();

        [JsonPropertyName("outcomes")]
        public List<StagedChangeOutcome> Outcomes { get; set; } = new List<StagedChangeOutcome>();

        [JsonPropertyName("warnings")]
        public List<ApplyChangeWarning> Warnings { get; set; } = new List<ApplyChangeWarning>();

        [JsonPropertyName("updatedParams")]
        public List<AppliedParamSnapshot> UpdatedParams { get; set; } = new List<AppliedParamSnapshot>();

        [JsonPropertyName("updatedTypes")]
        public List<AppliedTypeSnapshot> UpdatedTypes { get; set; } = new List<AppliedTypeSnapshot>();

        [JsonPropertyName("deletedUniqueIds")]
        public List<string> DeletedUniqueIds { get; set; } = new List<string>();

        [JsonPropertyName("affectedElementIds")]
        public List<long>? AffectedElementIds { get; set; }
    }

    public class ApplyChangeErrorSample
    {
        [JsonPropertyName("changeId")]
        public long ChangeId { get; set; }

        [JsonPropertyName("queue")]
        public string Queue { get; set; } = string.Empty;

        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("paramId")]
        public long? ParamId { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }

    public class ApplyChangeErrorGroup
    {
        [JsonPropertyName("errorCode")]
        public string ErrorCode { get; set; } = string.Empty;

        [JsonPropertyName("count")]
        public int Count { get; set; }

        [JsonPropertyName("samples")]
        public List<ApplyChangeErrorSample> Samples { get; set; } = new List<ApplyChangeErrorSample>();
    }

    public class ApplyChangesResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "error";

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("dbRevision")]
        public long DbRevision { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("summary")]
        public ApplyChangesSummary Summary { get; set; } = new ApplyChangesSummary();

        [JsonPropertyName("warnings")]
        public List<ApplyChangeWarning>? Warnings { get; set; }

        [JsonPropertyName("errors")]
        public List<ApplyChangeErrorGroup>? Errors { get; set; }

        [JsonPropertyName("remainingPending")]
        public StagedQueueCounts RemainingPending { get; set; } = new StagedQueueCounts();

        [JsonPropertyName("batchesExecuted")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int BatchesExecuted { get; set; }
    }

    public class LogActivityRequest
    {
        [JsonPropertyName("agentName")]
        public string? AgentName { get; set; }

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = "Success";

        [JsonPropertyName("durationMs")]
        public double DurationMs { get; set; }

        [JsonPropertyName("affectedElementIds")]
        public List<long>? AffectedElementIds { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }
    }
}
