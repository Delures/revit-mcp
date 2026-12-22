using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Cli.Database
{
    /// <summary>
    /// Manages local SQLite model snapshots (model.db) per Revit document key in RevitMCP.Cli.
    /// Stage 1: meta, levels, elements (instances + types), v_types.
    /// Stage 2: param_defs, lookup_elements, parameters, v_element_params, single-pass fast import.
    /// </summary>
    public partial class ModelDbStore
    {
        public const int DefaultQueryLimit = 200;
        public const int MaxQueryLimit = 1000;
        private const int QueryTimeoutSeconds = 15;
        private const int CurrentSchemaVersion = 3;

        private static readonly JsonSerializerOptions DumpJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly JsonSerializerOptions MetaJsonOptions = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly HashSet<string> AllowedLeadingKeywords = new(StringComparer.OrdinalIgnoreCase)
        {
            "SELECT",
            "WITH",
            "EXPLAIN"
        };

        private static readonly HashSet<string> ForbiddenSqlKeywords = new(StringComparer.OrdinalIgnoreCase)
        {
            "INSERT",
            "UPDATE",
            "DELETE",
            "REPLACE",
            "DROP",
            "ALTER",
            "CREATE",
            "ATTACH",
            "DETACH",
            "PRAGMA",
            "VACUUM",
            "REINDEX",
            "BEGIN",
            "COMMIT",
            "ROLLBACK",
            "SAVEPOINT",
            "RELEASE"
        };

        private readonly string _rootDirectory;
        private readonly object _syncLock = new();
        private string? _lastSyncedDocKey;

        public ModelDbStore(string? rootDirectory = null)
        {
            _rootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
                ? Path.Combine(Path.GetTempPath(), "RevitMCP", "db")
                : rootDirectory!;
        }

        public string? LastSyncedDocKey
        {
            get
            {
                lock (_syncLock)
                {
                    return _lastSyncedDocKey;
                }
            }
        }

        public string GetModelDbPath(string docKey)
        {
            if (string.IsNullOrWhiteSpace(docKey))
                throw new ArgumentException("docKey must not be empty.", nameof(docKey));

            string safeFolder = SanitizePathSegment(docKey);
            return Path.Combine(_rootDirectory, safeFolder, "model.db");
        }

        public string GetStagingDbPath(string docKey)
        {
            if (string.IsNullOrWhiteSpace(docKey))
                throw new ArgumentException("docKey must not be empty.", nameof(docKey));

            string safeFolder = SanitizePathSegment(docKey);
            return Path.Combine(_rootDirectory, safeFolder, "staging.db");
        }

        public SyncDbResult ImportDump(SyncDbPluginResult pluginResult, bool forceFull = false, bool deleteDumpFile = true)
        {
            if (pluginResult == null) throw new ArgumentNullException(nameof(pluginResult));

            if (!pluginResult.Success)
            {
                return new SyncDbResult
                {
                    Success = false,
                    ErrorCode = pluginResult.ErrorCode ?? "SYNC_DB_EXPORT_FAILED",
                    ErrorMessage = pluginResult.ErrorMessage ?? "Revit plugin failed to export model dump."
                };
            }

            if (string.IsNullOrWhiteSpace(pluginResult.DocKey))
            {
                return new SyncDbResult
                {
                    Success = false,
                    ErrorCode = "INVALID_DOC_KEY",
                    ErrorMessage = "Plugin returned an empty docKey."
                };
            }

            if (string.Equals(pluginResult.SyncMode, "up_to_date", StringComparison.OrdinalIgnoreCase))
            {
                return BuildUpToDateResult(pluginResult);
            }

            if (string.Equals(pluginResult.SyncMode, "delta", StringComparison.OrdinalIgnoreCase) &&
                !forceFull &&
                File.Exists(GetModelDbPath(pluginResult.DocKey)))
            {
                return ImportDeltaDump(pluginResult, deleteDumpFile);
            }

            if (string.IsNullOrWhiteSpace(pluginResult.DumpFilePath) || !File.Exists(pluginResult.DumpFilePath))
            {
                return new SyncDbResult
                {
                    Success = false,
                    ErrorCode = "DUMP_FILE_NOT_FOUND",
                    ErrorMessage = $"Dump file not found: {pluginResult.DumpFilePath}"
                };
            }

            var sw = Stopwatch.StartNew();
            string dbPath = GetModelDbPath(pluginResult.DocKey);
            string dbDir = Path.GetDirectoryName(dbPath)!;

            try
            {
                lock (_syncLock)
                {
                    Directory.CreateDirectory(dbDir);

                    if (forceFull && File.Exists(dbPath))
                    {
                        SqliteConnection.ClearAllPools();
                        TryDeleteFile(dbPath);
                        TryDeleteFile(dbPath + "-wal");
                        TryDeleteFile(dbPath + "-shm");
                    }

                    long dbRevision;
                    int importedLevels = 0;
                    int importedTypes = 0;
                    int importedElements = 0;
                    int importedLookups = 0;
                    int importedParamDefs = 0;
                    int importedParameters = 0;
                    int importedLinks = 0;
                    int importedViews = 0;
                    int importedSheets = 0;
                    int importedViewports = 0;
                    int importedScheduleInstances = 0;
                    int importedGeometries = 0;
                    int importedSpatialElements = 0;
                    int importedRelations = 0;
                    string syncedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

                    var connString = new SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = SqliteOpenMode.ReadWriteCreate,
                        Pooling = false
                    }.ToString();

                    using (var conn = new SqliteConnection(connString))
                    {
                        conn.Open();
                        EnsureSchema(conn);

                        // Fast import pragmas for bulk loading millions of parameters
                        ExecuteNonQuery(conn, null, "PRAGMA temp_store = MEMORY;");
                        ExecuteNonQuery(conn, null, "PRAGMA cache_size = -64000;");
                        ExecuteNonQuery(conn, null, "PRAGMA synchronous = OFF;");

                        try
                        {
                            using var tx = conn.BeginTransaction();

                            // Temp tables track seen keys so stale rows can be pruned without hitting SQLite variable limits.
                            ExecuteNonQuery(conn, tx, "CREATE TEMP TABLE IF NOT EXISTS _seen_links (u TEXT PRIMARY KEY); DELETE FROM _seen_links;");
                            ExecuteNonQuery(conn, tx, "CREATE TEMP TABLE IF NOT EXISTS _seen_levels (lid INTEGER NOT NULL, u TEXT NOT NULL, PRIMARY KEY(lid, u)); DELETE FROM _seen_levels;");
                            ExecuteNonQuery(conn, tx, "CREATE TEMP TABLE IF NOT EXISTS _seen_elements (lid INTEGER NOT NULL, u TEXT NOT NULL, PRIMARY KEY(lid, u)); DELETE FROM _seen_elements;");
                            ExecuteNonQuery(conn, tx, "CREATE TEMP TABLE IF NOT EXISTS _seen_param_defs (pid INTEGER PRIMARY KEY); DELETE FROM _seen_param_defs;");

                            // Clear snapshot tables replaced in full on each sync
                            ExecuteNonQuery(conn, tx, "DELETE FROM parameters;");
                            ExecuteNonQuery(conn, tx, "DELETE FROM lookup_elements;");
                            ExecuteNonQuery(conn, tx, "DELETE FROM schedule_instances;");
                            ExecuteNonQuery(conn, tx, "DELETE FROM viewports;");
                            ExecuteNonQuery(conn, tx, "DELETE FROM sheets;");
                            ExecuteNonQuery(conn, tx, "DELETE FROM views;");
                            ExecuteNonQuery(conn, tx, "DELETE FROM geometry;");
                            ExecuteNonQuery(conn, tx, "DELETE FROM spatial_elements;");
                            ExecuteNonQuery(conn, tx, "DELETE FROM element_relations;");

                            var linkUidToRowId = new Dictionary<string, long>(StringComparer.Ordinal);
                            var levelKeyToRowId = new Dictionary<(long LinkRowId, string UniqueId), long>();
                            var typeKeyToRowId = new Dictionary<(long LinkRowId, string UniqueId), long>();
                            var elementKeyToRowId = new Dictionary<(long LinkRowId, string UniqueId), long>();
                            var deferredTypeLinks = new List<(long RowId, long LinkRowId, string TypeUid)>();
                            var deferredLevelLinks = new List<(long RowId, long LinkRowId, string LevelUid)>();
                            var deferredViews = new List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)>();
                            var deferredViewports = new List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)>();
                            var deferredScheduleInstances = new List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)>();
                            var deferredRelations = new List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)>();

                            using var upsertLinkCmd = conn.CreateCommand();
                            upsertLinkCmd.Transaction = tx;
                            upsertLinkCmd.CommandText = @"
                                INSERT INTO links (unique_id, element_id, name, doc_title, doc_path, is_loaded)
                                VALUES ($u, $eid, $n, $dt, $dp, $ld)
                                ON CONFLICT(unique_id) DO UPDATE SET
                                    element_id = excluded.element_id,
                                    name = excluded.name,
                                    doc_title = excluded.doc_title,
                                    doc_path = excluded.doc_path,
                                    is_loaded = excluded.is_loaded
                                RETURNING link_row_id;";
                            var pLnkU = upsertLinkCmd.Parameters.Add("$u", SqliteType.Text);
                            var pLnkEid = upsertLinkCmd.Parameters.Add("$eid", SqliteType.Integer);
                            var pLnkN = upsertLinkCmd.Parameters.Add("$n", SqliteType.Text);
                            var pLnkDt = upsertLinkCmd.Parameters.Add("$dt", SqliteType.Text);
                            var pLnkDp = upsertLinkCmd.Parameters.Add("$dp", SqliteType.Text);
                            var pLnkLd = upsertLinkCmd.Parameters.Add("$ld", SqliteType.Integer);
                            upsertLinkCmd.Prepare();

                            using var markLinkSeenCmd = conn.CreateCommand();
                            markLinkSeenCmd.Transaction = tx;
                            markLinkSeenCmd.CommandText = "INSERT OR IGNORE INTO _seen_links (u) VALUES ($u);";
                            var pSeenLnkU = markLinkSeenCmd.Parameters.Add("$u", SqliteType.Text);
                            markLinkSeenCmd.Prepare();

                            using var upsertLevelCmd = conn.CreateCommand();
                            upsertLevelCmd.Transaction = tx;
                            upsertLevelCmd.CommandText = @"
                                INSERT INTO levels (link_row_id, unique_id, element_id, name, elev_mm)
                                VALUES ($lid, $u, $eid, $n, $elev)
                                ON CONFLICT(link_row_id, unique_id) DO UPDATE SET
                                    element_id = excluded.element_id,
                                    name = excluded.name,
                                    elev_mm = excluded.elev_mm
                                RETURNING row_id;";
                            var pLvlLid = upsertLevelCmd.Parameters.Add("$lid", SqliteType.Integer);
                            var pLvlU = upsertLevelCmd.Parameters.Add("$u", SqliteType.Text);
                            var pLvlEid = upsertLevelCmd.Parameters.Add("$eid", SqliteType.Integer);
                            var pLvlN = upsertLevelCmd.Parameters.Add("$n", SqliteType.Text);
                            var pLvlElev = upsertLevelCmd.Parameters.Add("$elev", SqliteType.Real);
                            upsertLevelCmd.Prepare();

                            using var markLevelSeenCmd = conn.CreateCommand();
                            markLevelSeenCmd.Transaction = tx;
                            markLevelSeenCmd.CommandText = "INSERT OR IGNORE INTO _seen_levels (lid, u) VALUES ($lid, $u);";
                            var pSeenLvlLid = markLevelSeenCmd.Parameters.Add("$lid", SqliteType.Integer);
                            var pSeenLvlU = markLevelSeenCmd.Parameters.Add("$u", SqliteType.Text);
                            markLevelSeenCmd.Prepare();

                            using var upsertLookupCmd = conn.CreateCommand();
                            upsertLookupCmd.Transaction = tx;
                            upsertLookupCmd.CommandText = @"
                                INSERT INTO lookup_elements (unique_id, element_id, kind, name)
                                VALUES ($u, $eid, $kind, $n)
                                ON CONFLICT(unique_id) DO UPDATE SET
                                    element_id = excluded.element_id,
                                    kind = excluded.kind,
                                    name = excluded.name;";
                            var pLkpU = upsertLookupCmd.Parameters.Add("$u", SqliteType.Text);
                            var pLkpEid = upsertLookupCmd.Parameters.Add("$eid", SqliteType.Integer);
                            var pLkpKind = upsertLookupCmd.Parameters.Add("$kind", SqliteType.Text);
                            var pLkpN = upsertLookupCmd.Parameters.Add("$n", SqliteType.Text);
                            upsertLookupCmd.Prepare();

                            using var upsertElementCmd = conn.CreateCommand();
                            upsertElementCmd.Transaction = tx;
                            upsertElementCmd.CommandText = @"
                                INSERT INTO elements (link_row_id, unique_id, element_id, is_type, category, category_id, family_name, type_name, type_row_id, level_row_id, workset_name)
                                VALUES ($lid, $u, $eid, $isType, $cat, $cid, $fam, $tn, $typeRowId, $levelRowId, $ws)
                                ON CONFLICT(link_row_id, unique_id) DO UPDATE SET
                                    element_id = excluded.element_id,
                                    is_type = excluded.is_type,
                                    category = excluded.category,
                                    category_id = excluded.category_id,
                                    family_name = excluded.family_name,
                                    type_name = excluded.type_name,
                                    type_row_id = excluded.type_row_id,
                                    level_row_id = excluded.level_row_id,
                                    workset_name = excluded.workset_name
                                RETURNING row_id;";
                            var pElLid = upsertElementCmd.Parameters.Add("$lid", SqliteType.Integer);
                            var pElU = upsertElementCmd.Parameters.Add("$u", SqliteType.Text);
                            var pElEid = upsertElementCmd.Parameters.Add("$eid", SqliteType.Integer);
                            var pElIsType = upsertElementCmd.Parameters.Add("$isType", SqliteType.Integer);
                            var pElCat = upsertElementCmd.Parameters.Add("$cat", SqliteType.Text);
                            var pElCid = upsertElementCmd.Parameters.Add("$cid", SqliteType.Integer);
                            var pElFam = upsertElementCmd.Parameters.Add("$fam", SqliteType.Text);
                            var pElTn = upsertElementCmd.Parameters.Add("$tn", SqliteType.Text);
                            var pElTypeRow = upsertElementCmd.Parameters.Add("$typeRowId", SqliteType.Integer);
                            var pElLevelRow = upsertElementCmd.Parameters.Add("$levelRowId", SqliteType.Integer);
                            var pElWs = upsertElementCmd.Parameters.Add("$ws", SqliteType.Text);
                            upsertElementCmd.Prepare();

                            using var markElSeenCmd = conn.CreateCommand();
                            markElSeenCmd.Transaction = tx;
                            markElSeenCmd.CommandText = "INSERT OR IGNORE INTO _seen_elements (lid, u) VALUES ($lid, $u);";
                            var pSeenElLid = markElSeenCmd.Parameters.Add("$lid", SqliteType.Integer);
                            var pSeenElU = markElSeenCmd.Parameters.Add("$u", SqliteType.Text);
                            markElSeenCmd.Prepare();

                            using var upsertParamDefCmd = conn.CreateCommand();
                            upsertParamDefCmd.Transaction = tx;
                            upsertParamDefCmd.CommandText = @"
                                INSERT INTO param_defs (param_id, name, guid, built_in_param, storage_type, spec_type_id, unit_type_id, unit_symbol)
                                VALUES ($pid, $n, $g, $bip, $st, $sp, $ut, $us)
                                ON CONFLICT(param_id) DO UPDATE SET
                                    name = excluded.name,
                                    guid = excluded.guid,
                                    built_in_param = excluded.built_in_param,
                                    storage_type = excluded.storage_type,
                                    spec_type_id = excluded.spec_type_id,
                                    unit_type_id = excluded.unit_type_id,
                                    unit_symbol = excluded.unit_symbol;";
                            var pDefId = upsertParamDefCmd.Parameters.Add("$pid", SqliteType.Integer);
                            var pDefName = upsertParamDefCmd.Parameters.Add("$n", SqliteType.Text);
                            var pDefGuid = upsertParamDefCmd.Parameters.Add("$g", SqliteType.Text);
                            var pDefBip = upsertParamDefCmd.Parameters.Add("$bip", SqliteType.Text);
                            var pDefSt = upsertParamDefCmd.Parameters.Add("$st", SqliteType.Text);
                            var pDefSp = upsertParamDefCmd.Parameters.Add("$sp", SqliteType.Text);
                            var pDefUt = upsertParamDefCmd.Parameters.Add("$ut", SqliteType.Text);
                            var pDefUs = upsertParamDefCmd.Parameters.Add("$us", SqliteType.Text);
                            upsertParamDefCmd.Prepare();

                            using var markParamDefSeenCmd = conn.CreateCommand();
                            markParamDefSeenCmd.Transaction = tx;
                            markParamDefSeenCmd.CommandText = "INSERT OR IGNORE INTO _seen_param_defs (pid) VALUES ($pid);";
                            var pSeenDefId = markParamDefSeenCmd.Parameters.Add("$pid", SqliteType.Integer);
                            markParamDefSeenCmd.Prepare();

                            using var upsertParamCmd = conn.CreateCommand();
                            upsertParamCmd.Transaction = tx;
                            upsertParamCmd.CommandText = @"
                                INSERT OR REPLACE INTO parameters (element_row_id, param_id, value_text, value_num, value_element_id, is_readonly)
                                VALUES ($erid, $pid, $vt, $vn, $ve, $ro);";
                            var pParErid = upsertParamCmd.Parameters.Add("$erid", SqliteType.Integer);
                            var pParPid = upsertParamCmd.Parameters.Add("$pid", SqliteType.Integer);
                            var pParVt = upsertParamCmd.Parameters.Add("$vt", SqliteType.Text);
                            var pParVn = upsertParamCmd.Parameters.Add("$vn", SqliteType.Real);
                            var pParVe = upsertParamCmd.Parameters.Add("$ve", SqliteType.Integer);
                            var pParRo = upsertParamCmd.Parameters.Add("$ro", SqliteType.Integer);
                            upsertParamCmd.Prepare();

                            using var upsertSheetCmd = conn.CreateCommand();
                            upsertSheetCmd.Transaction = tx;
                            upsertSheetCmd.CommandText = @"
                                INSERT OR REPLACE INTO sheets (element_row_id, sheet_number, sheet_name, is_placeholder)
                                VALUES ($erid, $snum, $snam, $ph);";
                            var pShErid = upsertSheetCmd.Parameters.Add("$erid", SqliteType.Integer);
                            var pShNum = upsertSheetCmd.Parameters.Add("$snum", SqliteType.Text);
                            var pShNam = upsertSheetCmd.Parameters.Add("$snam", SqliteType.Text);
                            var pShPh = upsertSheetCmd.Parameters.Add("$ph", SqliteType.Integer);
                            upsertSheetCmd.Prepare();

                            using var upsertGeoCmd = conn.CreateCommand();
                            upsertGeoCmd.Transaction = tx;
                            upsertGeoCmd.CommandText = @"
                                INSERT OR REPLACE INTO geometry (
                                    element_row_id, loc_kind, loc_x_mm, loc_y_mm, loc_z_mm,
                                    end_x_mm, end_y_mm, end_z_mm, rotation_deg,
                                    min_x_mm, min_y_mm, min_z_mm, max_x_mm, max_y_mm, max_z_mm)
                                VALUES ($erid, $gk, $lx, $ly, $lz, $ex, $ey, $ez, $rot, $mnx, $mny, $mnz, $mxx, $mxy, $mxz);";
                            var pGeoErid = upsertGeoCmd.Parameters.Add("$erid", SqliteType.Integer);
                            var pGeoGk = upsertGeoCmd.Parameters.Add("$gk", SqliteType.Text);
                            var pGeoLx = upsertGeoCmd.Parameters.Add("$lx", SqliteType.Real);
                            var pGeoLy = upsertGeoCmd.Parameters.Add("$ly", SqliteType.Real);
                            var pGeoLz = upsertGeoCmd.Parameters.Add("$lz", SqliteType.Real);
                            var pGeoEx = upsertGeoCmd.Parameters.Add("$ex", SqliteType.Real);
                            var pGeoEy = upsertGeoCmd.Parameters.Add("$ey", SqliteType.Real);
                            var pGeoEz = upsertGeoCmd.Parameters.Add("$ez", SqliteType.Real);
                            var pGeoRot = upsertGeoCmd.Parameters.Add("$rot", SqliteType.Real);
                            var pGeoMnx = upsertGeoCmd.Parameters.Add("$mnx", SqliteType.Real);
                            var pGeoMny = upsertGeoCmd.Parameters.Add("$mny", SqliteType.Real);
                            var pGeoMnz = upsertGeoCmd.Parameters.Add("$mnz", SqliteType.Real);
                            var pGeoMxx = upsertGeoCmd.Parameters.Add("$mxx", SqliteType.Real);
                            var pGeoMxy = upsertGeoCmd.Parameters.Add("$mxy", SqliteType.Real);
                            var pGeoMxz = upsertGeoCmd.Parameters.Add("$mxz", SqliteType.Real);
                            upsertGeoCmd.Prepare();

                            using var upsertSpatialCmd = conn.CreateCommand();
                            upsertSpatialCmd.Transaction = tx;
                            upsertSpatialCmd.CommandText = @"
                                INSERT OR REPLACE INTO spatial_elements (element_row_id, kind, number, name, area_m2, volume_m3, is_placed, is_enclosed)
                                VALUES ($erid, $spk, $spn, $n, $area, $vol, $pl, $enc);";
                            var pSpErid = upsertSpatialCmd.Parameters.Add("$erid", SqliteType.Integer);
                            var pSpKind = upsertSpatialCmd.Parameters.Add("$spk", SqliteType.Text);
                            var pSpNum = upsertSpatialCmd.Parameters.Add("$spn", SqliteType.Text);
                            var pSpName = upsertSpatialCmd.Parameters.Add("$n", SqliteType.Text);
                            var pSpArea = upsertSpatialCmd.Parameters.Add("$area", SqliteType.Real);
                            var pSpVol = upsertSpatialCmd.Parameters.Add("$vol", SqliteType.Real);
                            var pSpPlaced = upsertSpatialCmd.Parameters.Add("$pl", SqliteType.Integer);
                            var pSpEnclosed = upsertSpatialCmd.Parameters.Add("$enc", SqliteType.Integer);
                            upsertSpatialCmd.Prepare();

                            long? currentElementRowId = null;
                            long currentElementLinkRowId = 0L;

                            // Single-pass streaming import
                            foreach (ModelDbDumpRecord rec in StreamRecords(pluginResult.DumpFilePath))
                            {
                                switch (rec.Kind)
                                {
                                    case "lnk":
                                    {
                                        currentElementRowId = null;
                                        if (string.IsNullOrWhiteSpace(rec.UniqueId)) continue;

                                        pLnkU.Value = rec.UniqueId;
                                        pLnkEid.Value = rec.ElementId ?? 0L;
                                        pLnkN.Value = rec.Name ?? string.Empty;
                                        pLnkDt.Value = (object?)rec.DocTitle ?? DBNull.Value;
                                        pLnkDp.Value = (object?)rec.DocPath ?? DBNull.Value;
                                        pLnkLd.Value = rec.IsLoaded ? 1 : 0;

                                        long linkRowId = Convert.ToInt64(upsertLinkCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                                        linkUidToRowId[rec.UniqueId] = linkRowId;

                                        pSeenLnkU.Value = rec.UniqueId;
                                        markLinkSeenCmd.ExecuteNonQuery();
                                        importedLinks++;
                                        break;
                                    }

                                    case "lvl":
                                    {
                                        currentElementRowId = null;
                                        if (string.IsNullOrWhiteSpace(rec.UniqueId)) continue;

                                        long linkRowId = ResolveLinkRowId(rec.LinkUniqueId, linkUidToRowId);
                                        pLvlLid.Value = linkRowId;
                                        pLvlU.Value = rec.UniqueId;
                                        pLvlEid.Value = rec.ElementId ?? 0L;
                                        pLvlN.Value = rec.Name ?? string.Empty;
                                        pLvlElev.Value = rec.ElevMm ?? 0.0;

                                        long rowId = Convert.ToInt64(upsertLevelCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                                        levelKeyToRowId[(linkRowId, rec.UniqueId)] = rowId;

                                        pSeenLvlLid.Value = linkRowId;
                                        pSeenLvlU.Value = rec.UniqueId;
                                        markLevelSeenCmd.ExecuteNonQuery();
                                        importedLevels++;
                                        break;
                                    }

                                    case "lkp":
                                    {
                                        currentElementRowId = null;
                                        if (string.IsNullOrWhiteSpace(rec.UniqueId)) continue;

                                        pLkpU.Value = rec.UniqueId;
                                        pLkpEid.Value = rec.ElementId ?? 0L;
                                        pLkpKind.Value = rec.LookupKind ?? string.Empty;
                                        pLkpN.Value = rec.Name ?? string.Empty;
                                        upsertLookupCmd.ExecuteNonQuery();
                                        importedLookups++;
                                        break;
                                    }

                                    case "el":
                                    {
                                        if (string.IsNullOrWhiteSpace(rec.UniqueId))
                                        {
                                            currentElementRowId = null;
                                            continue;
                                        }

                                        long linkRowId = ResolveLinkRowId(rec.LinkUniqueId, linkUidToRowId);
                                        pElLid.Value = linkRowId;
                                        pElU.Value = rec.UniqueId;
                                        pElEid.Value = rec.ElementId ?? 0L;
                                        pElIsType.Value = rec.IsType ? 1 : 0;
                                        pElCat.Value = rec.Category ?? string.Empty;
                                        pElCid.Value = rec.CategoryId ?? 0L;
                                        pElFam.Value = (object?)rec.FamilyName ?? DBNull.Value;
                                        pElTn.Value = (object?)rec.TypeName ?? DBNull.Value;

                                        bool deferType = false;
                                        bool deferLevel = false;

                                        if (rec.IsType)
                                        {
                                            pElTypeRow.Value = DBNull.Value;
                                            pElLevelRow.Value = DBNull.Value;
                                            pElWs.Value = DBNull.Value;
                                        }
                                        else
                                        {
                                            if (!string.IsNullOrEmpty(rec.TypeUniqueId))
                                            {
                                                if (typeKeyToRowId.TryGetValue((linkRowId, rec.TypeUniqueId), out long typeRowId))
                                                {
                                                    pElTypeRow.Value = typeRowId;
                                                }
                                                else
                                                {
                                                    pElTypeRow.Value = DBNull.Value;
                                                    deferType = true;
                                                }
                                            }
                                            else
                                            {
                                                pElTypeRow.Value = DBNull.Value;
                                            }

                                            if (!string.IsNullOrEmpty(rec.LevelUniqueId))
                                            {
                                                if (levelKeyToRowId.TryGetValue((linkRowId, rec.LevelUniqueId), out long levelRowId))
                                                {
                                                    pElLevelRow.Value = levelRowId;
                                                }
                                                else
                                                {
                                                    pElLevelRow.Value = DBNull.Value;
                                                    deferLevel = true;
                                                }
                                            }
                                            else
                                            {
                                                pElLevelRow.Value = DBNull.Value;
                                            }

                                            pElWs.Value = (object?)rec.WorksetName ?? DBNull.Value;
                                        }

                                        long rowId = Convert.ToInt64(upsertElementCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                                        elementKeyToRowId[(linkRowId, rec.UniqueId)] = rowId;
                                        currentElementRowId = rowId;
                                        currentElementLinkRowId = linkRowId;

                                        if (rec.IsType)
                                        {
                                            typeKeyToRowId[(linkRowId, rec.UniqueId)] = rowId;
                                            importedTypes++;
                                        }
                                        else
                                        {
                                            if (deferType) deferredTypeLinks.Add((rowId, linkRowId, rec.TypeUniqueId!));
                                            if (deferLevel) deferredLevelLinks.Add((rowId, linkRowId, rec.LevelUniqueId!));
                                            importedElements++;
                                        }

                                        pSeenElLid.Value = linkRowId;
                                        pSeenElU.Value = rec.UniqueId;
                                        markElSeenCmd.ExecuteNonQuery();
                                        break;
                                    }

                                    case "pdef":
                                    {
                                        if (!rec.ParamId.HasValue) continue;

                                        pDefId.Value = rec.ParamId.Value;
                                        pDefName.Value = rec.Name ?? string.Empty;
                                        pDefGuid.Value = (object?)rec.Guid ?? DBNull.Value;
                                        pDefBip.Value = (object?)rec.BuiltInParam ?? DBNull.Value;
                                        pDefSt.Value = rec.StorageType ?? "String";
                                        pDefSp.Value = (object?)rec.SpecTypeId ?? DBNull.Value;
                                        pDefUt.Value = (object?)rec.UnitTypeId ?? DBNull.Value;
                                        pDefUs.Value = (object?)rec.UnitSymbol ?? DBNull.Value;
                                        upsertParamDefCmd.ExecuteNonQuery();

                                        pSeenDefId.Value = rec.ParamId.Value;
                                        markParamDefSeenCmd.ExecuteNonQuery();
                                        importedParamDefs++;
                                        break;
                                    }

                                    case "p":
                                    {
                                        if (!rec.ParamId.HasValue) continue;

                                        long targetRowId;
                                        if (!string.IsNullOrEmpty(rec.UniqueId))
                                        {
                                            long linkRowId = ResolveLinkRowId(rec.LinkUniqueId, linkUidToRowId);
                                            if (!elementKeyToRowId.TryGetValue((linkRowId, rec.UniqueId), out targetRowId))
                                            {
                                                continue;
                                            }
                                        }
                                        else if (currentElementRowId.HasValue)
                                        {
                                            targetRowId = currentElementRowId.Value;
                                        }
                                        else
                                        {
                                            continue;
                                        }

                                        pParErid.Value = targetRowId;
                                        pParPid.Value = rec.ParamId.Value;
                                        pParVt.Value = (object?)rec.ValueText ?? DBNull.Value;
                                        pParVn.Value = rec.ValueNum.HasValue ? (object)rec.ValueNum.Value : DBNull.Value;
                                        pParVe.Value = rec.ValueElementId.HasValue ? (object)rec.ValueElementId.Value : DBNull.Value;
                                        pParRo.Value = rec.IsReadOnly ? 1 : 0;
                                        upsertParamCmd.ExecuteNonQuery();
                                        importedParameters++;
                                        break;
                                    }

                                    case "vw":
                                    {
                                        if (!TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long targetRowId, out long targetLinkRowId))
                                            continue;
                                        deferredViews.Add((targetRowId, targetLinkRowId, rec));
                                        break;
                                    }

                                    case "sh":
                                    {
                                        if (!TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long targetRowId, out _))
                                            continue;
                                        pShErid.Value = targetRowId;
                                        pShNum.Value = rec.SheetNumber ?? string.Empty;
                                        pShNam.Value = rec.SheetName ?? rec.Name ?? string.Empty;
                                        pShPh.Value = rec.IsPlaceholder ? 1 : 0;
                                        upsertSheetCmd.ExecuteNonQuery();
                                        importedSheets++;
                                        break;
                                    }

                                    case "vp":
                                    {
                                        if (!TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long targetRowId, out long targetLinkRowId))
                                            continue;
                                        deferredViewports.Add((targetRowId, targetLinkRowId, rec));
                                        break;
                                    }

                                    case "sci":
                                    {
                                        if (!TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long targetRowId, out long targetLinkRowId))
                                            continue;
                                        deferredScheduleInstances.Add((targetRowId, targetLinkRowId, rec));
                                        break;
                                    }

                                    case "geo":
                                    {
                                        if (!TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long targetRowId, out _))
                                            continue;
                                        pGeoErid.Value = targetRowId;
                                        pGeoGk.Value = (object?)rec.LocKind ?? DBNull.Value;
                                        pGeoLx.Value = rec.LocX.HasValue ? (object)rec.LocX.Value : DBNull.Value;
                                        pGeoLy.Value = rec.LocY.HasValue ? (object)rec.LocY.Value : DBNull.Value;
                                        pGeoLz.Value = rec.LocZ.HasValue ? (object)rec.LocZ.Value : DBNull.Value;
                                        pGeoEx.Value = rec.EndX.HasValue ? (object)rec.EndX.Value : DBNull.Value;
                                        pGeoEy.Value = rec.EndY.HasValue ? (object)rec.EndY.Value : DBNull.Value;
                                        pGeoEz.Value = rec.EndZ.HasValue ? (object)rec.EndZ.Value : DBNull.Value;
                                        pGeoRot.Value = rec.RotationDeg.HasValue ? (object)rec.RotationDeg.Value : DBNull.Value;
                                        pGeoMnx.Value = rec.MinX.HasValue ? (object)rec.MinX.Value : DBNull.Value;
                                        pGeoMny.Value = rec.MinY.HasValue ? (object)rec.MinY.Value : DBNull.Value;
                                        pGeoMnz.Value = rec.MinZ.HasValue ? (object)rec.MinZ.Value : DBNull.Value;
                                        pGeoMxx.Value = rec.MaxX.HasValue ? (object)rec.MaxX.Value : DBNull.Value;
                                        pGeoMxy.Value = rec.MaxY.HasValue ? (object)rec.MaxY.Value : DBNull.Value;
                                        pGeoMxz.Value = rec.MaxZ.HasValue ? (object)rec.MaxZ.Value : DBNull.Value;
                                        upsertGeoCmd.ExecuteNonQuery();
                                        importedGeometries++;
                                        break;
                                    }

                                    case "sp":
                                    {
                                        if (!TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long targetRowId, out _))
                                            continue;
                                        pSpErid.Value = targetRowId;
                                        pSpKind.Value = rec.SpatialKind ?? "room";
                                        pSpNum.Value = (object?)rec.SpatialNumber ?? DBNull.Value;
                                        pSpName.Value = (object?)rec.Name ?? DBNull.Value;
                                        pSpArea.Value = rec.AreaM2.HasValue ? (object)rec.AreaM2.Value : DBNull.Value;
                                        pSpVol.Value = rec.VolumeM3.HasValue ? (object)rec.VolumeM3.Value : DBNull.Value;
                                        pSpPlaced.Value = rec.IsPlaced ? 1 : 0;
                                        pSpEnclosed.Value = rec.IsEnclosed ? 1 : 0;
                                        upsertSpatialCmd.ExecuteNonQuery();
                                        importedSpatialElements++;
                                        break;
                                    }

                                    case "rel":
                                    {
                                        if (!TryResolveTargetElement(rec, currentElementRowId, currentElementLinkRowId, linkUidToRowId, elementKeyToRowId, out long targetRowId, out long targetLinkRowId))
                                            continue;
                                        deferredRelations.Add((targetRowId, targetLinkRowId, rec));
                                        break;
                                    }
                                }
                            }

                            // Stage 5A: insert deferred views, viewports, schedule_instances with resolved FKs
                            if (deferredViews.Count > 0)
                            {
                                using var cmd = conn.CreateCommand();
                                cmd.Transaction = tx;
                                cmd.CommandText = @"
                                    INSERT OR REPLACE INTO views (element_row_id, name, view_type, scale, is_template, template_row_id, level_row_id, discipline)
                                    VALUES ($erid, $n, $vty, $sc, $tpl, $tplRow, $lvlRow, $disc);";
                                var pErid = cmd.Parameters.Add("$erid", SqliteType.Integer);
                                var pName = cmd.Parameters.Add("$n", SqliteType.Text);
                                var pVty = cmd.Parameters.Add("$vty", SqliteType.Text);
                                var pSc = cmd.Parameters.Add("$sc", SqliteType.Integer);
                                var pTpl = cmd.Parameters.Add("$tpl", SqliteType.Integer);
                                var pTplRow = cmd.Parameters.Add("$tplRow", SqliteType.Integer);
                                var pLvlRow = cmd.Parameters.Add("$lvlRow", SqliteType.Integer);
                                var pDisc = cmd.Parameters.Add("$disc", SqliteType.Text);
                                cmd.Prepare();

                                foreach (var (erid, linkRowId, rec) in deferredViews)
                                {
                                    pErid.Value = erid;
                                    pName.Value = rec.Name ?? string.Empty;
                                    pVty.Value = rec.ViewType ?? string.Empty;
                                    pSc.Value = rec.Scale.HasValue ? (object)rec.Scale.Value : DBNull.Value;
                                    pTpl.Value = rec.IsTemplate ? 1 : 0;
                                    pTplRow.Value = ResolveOptionalElementRowId(rec.TemplateUniqueId, linkRowId, elementKeyToRowId);
                                    pLvlRow.Value = ResolveOptionalLevelRowId(rec.LevelUniqueId, linkRowId, levelKeyToRowId);
                                    pDisc.Value = (object?)rec.Discipline ?? DBNull.Value;
                                    cmd.ExecuteNonQuery();
                                    importedViews++;
                                }
                            }

                            if (deferredViewports.Count > 0)
                            {
                                using var cmd = conn.CreateCommand();
                                cmd.Transaction = tx;
                                cmd.CommandText = @"
                                    INSERT OR REPLACE INTO viewports (element_row_id, sheet_row_id, view_row_id, detail_number)
                                    VALUES ($erid, $shRow, $vwRow, $dnum);";
                                var pErid = cmd.Parameters.Add("$erid", SqliteType.Integer);
                                var pShRow = cmd.Parameters.Add("$shRow", SqliteType.Integer);
                                var pVwRow = cmd.Parameters.Add("$vwRow", SqliteType.Integer);
                                var pDnum = cmd.Parameters.Add("$dnum", SqliteType.Text);
                                cmd.Prepare();

                                foreach (var (erid, linkRowId, rec) in deferredViewports)
                                {
                                    if (string.IsNullOrEmpty(rec.SheetUniqueId) || string.IsNullOrEmpty(rec.ViewUniqueId)) continue;
                                    if (!elementKeyToRowId.TryGetValue((linkRowId, rec.SheetUniqueId!), out long shRow)) continue;
                                    if (!elementKeyToRowId.TryGetValue((linkRowId, rec.ViewUniqueId!), out long vwRow)) continue;

                                    pErid.Value = erid;
                                    pShRow.Value = shRow;
                                    pVwRow.Value = vwRow;
                                    pDnum.Value = (object?)rec.DetailNumber ?? DBNull.Value;
                                    cmd.ExecuteNonQuery();
                                    importedViewports++;
                                }
                            }

                            if (deferredScheduleInstances.Count > 0)
                            {
                                using var cmd = conn.CreateCommand();
                                cmd.Transaction = tx;
                                cmd.CommandText = @"
                                    INSERT OR REPLACE INTO schedule_instances (element_row_id, sheet_row_id, schedule_row_id)
                                    VALUES ($erid, $shRow, $scRow);";
                                var pErid = cmd.Parameters.Add("$erid", SqliteType.Integer);
                                var pShRow = cmd.Parameters.Add("$shRow", SqliteType.Integer);
                                var pScRow = cmd.Parameters.Add("$scRow", SqliteType.Integer);
                                cmd.Prepare();

                                foreach (var (erid, linkRowId, rec) in deferredScheduleInstances)
                                {
                                    if (string.IsNullOrEmpty(rec.SheetUniqueId) || string.IsNullOrEmpty(rec.ScheduleUniqueId)) continue;
                                    if (!elementKeyToRowId.TryGetValue((linkRowId, rec.SheetUniqueId!), out long shRow)) continue;
                                    if (!elementKeyToRowId.TryGetValue((linkRowId, rec.ScheduleUniqueId!), out long scRow)) continue;

                                    pErid.Value = erid;
                                    pShRow.Value = shRow;
                                    pScRow.Value = scRow;
                                    cmd.ExecuteNonQuery();
                                    importedScheduleInstances++;
                                }
                            }

                            // Stage 5C: insert deferred element_relations with resolved FKs
                            if (deferredRelations.Count > 0)
                            {
                                using var cmd = conn.CreateCommand();
                                cmd.Transaction = tx;
                                cmd.CommandText = @"
                                    INSERT OR REPLACE INTO element_relations (
                                        element_row_id, host_row_id, super_component_row_id,
                                        group_row_id, assembly_row_id,
                                        room_row_id, from_room_row_id, to_room_row_id)
                                    VALUES ($erid, $h, $scp, $grp, $asm, $rm, $frm, $trm);";
                                var pErid = cmd.Parameters.Add("$erid", SqliteType.Integer);
                                var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
                                var pScp = cmd.Parameters.Add("$scp", SqliteType.Integer);
                                var pGrp = cmd.Parameters.Add("$grp", SqliteType.Integer);
                                var pAsm = cmd.Parameters.Add("$asm", SqliteType.Integer);
                                var pRm = cmd.Parameters.Add("$rm", SqliteType.Integer);
                                var pFrm = cmd.Parameters.Add("$frm", SqliteType.Integer);
                                var pTrm = cmd.Parameters.Add("$trm", SqliteType.Integer);
                                cmd.Prepare();

                                foreach (var (erid, linkRowId, rec) in deferredRelations)
                                {
                                    object hVal = ResolveOptionalElementRowId(rec.HostUniqueId, linkRowId, elementKeyToRowId);
                                    object scpVal = ResolveOptionalElementRowId(rec.SuperComponentUniqueId, linkRowId, elementKeyToRowId);
                                    object grpVal = ResolveOptionalElementRowId(rec.GroupUniqueId, linkRowId, elementKeyToRowId);
                                    object asmVal = ResolveOptionalElementRowId(rec.AssemblyUniqueId, linkRowId, elementKeyToRowId);
                                    object rmVal = ResolveOptionalElementRowId(rec.RoomUniqueId, linkRowId, elementKeyToRowId);
                                    object frmVal = ResolveOptionalElementRowId(rec.FromRoomUniqueId, linkRowId, elementKeyToRowId);
                                    object trmVal = ResolveOptionalElementRowId(rec.ToRoomUniqueId, linkRowId, elementKeyToRowId);

                                    if (hVal == DBNull.Value && scpVal == DBNull.Value && grpVal == DBNull.Value &&
                                        asmVal == DBNull.Value && rmVal == DBNull.Value && frmVal == DBNull.Value && trmVal == DBNull.Value)
                                    {
                                        continue;
                                    }

                                    pErid.Value = erid;
                                    pH.Value = hVal;
                                    pScp.Value = scpVal;
                                    pGrp.Value = grpVal;
                                    pAsm.Value = asmVal;
                                    pRm.Value = rmVal;
                                    pFrm.Value = frmVal;
                                    pTrm.Value = trmVal;
                                    cmd.ExecuteNonQuery();
                                    importedRelations++;
                                }
                            }

                            // Resolve any out-of-order type/level links (e.g., synthetic dumps in tests)
                            if (deferredTypeLinks.Count > 0)
                            {
                                using var updTypeCmd = conn.CreateCommand();
                                updTypeCmd.Transaction = tx;
                                updTypeCmd.CommandText = "UPDATE elements SET type_row_id = $tr WHERE row_id = $rid;";
                                var pTr = updTypeCmd.Parameters.Add("$tr", SqliteType.Integer);
                                var pRid = updTypeCmd.Parameters.Add("$rid", SqliteType.Integer);
                                updTypeCmd.Prepare();

                                foreach (var (rowId, linkRowId, typeUid) in deferredTypeLinks)
                                {
                                    if (typeKeyToRowId.TryGetValue((linkRowId, typeUid), out long typeRowId))
                                    {
                                        pTr.Value = typeRowId;
                                        pRid.Value = rowId;
                                        updTypeCmd.ExecuteNonQuery();
                                    }
                                }
                            }

                            if (deferredLevelLinks.Count > 0)
                            {
                                using var updLvlCmd = conn.CreateCommand();
                                updLvlCmd.Transaction = tx;
                                updLvlCmd.CommandText = "UPDATE elements SET level_row_id = $lr WHERE row_id = $rid;";
                                var pLr = updLvlCmd.Parameters.Add("$lr", SqliteType.Integer);
                                var pRid = updLvlCmd.Parameters.Add("$rid", SqliteType.Integer);
                                updLvlCmd.Prepare();

                                foreach (var (rowId, linkRowId, levelUid) in deferredLevelLinks)
                                {
                                    if (levelKeyToRowId.TryGetValue((linkRowId, levelUid), out long levelRowId))
                                    {
                                        pLr.Value = levelRowId;
                                        pRid.Value = rowId;
                                        updLvlCmd.ExecuteNonQuery();
                                    }
                                }
                            }

                            // Prune elements, levels, links, and param_defs removed from the synced scope
                            ExecuteNonQuery(conn, tx, "DELETE FROM elements WHERE NOT EXISTS (SELECT 1 FROM _seen_elements s WHERE s.lid = elements.link_row_id AND s.u = elements.unique_id);");
                            ExecuteNonQuery(conn, tx, "DELETE FROM levels WHERE NOT EXISTS (SELECT 1 FROM _seen_levels s WHERE s.lid = levels.link_row_id AND s.u = levels.unique_id);");
                            ExecuteNonQuery(conn, tx, "DELETE FROM links WHERE unique_id NOT IN (SELECT u FROM _seen_links);");
                            ExecuteNonQuery(conn, tx, "DELETE FROM param_defs WHERE param_id NOT IN (SELECT pid FROM _seen_param_defs);");

                            // Update metadata & bump db_revision
                            long currentRev = ReadMetaLong(conn, tx, "db_revision");
                            dbRevision = currentRev + 1;

                            UpsertMeta(conn, tx, "doc_key", pluginResult.DocKey);
                            UpsertMeta(conn, tx, "doc_title", pluginResult.DocTitle ?? string.Empty);
                            UpsertMeta(conn, tx, "doc_path", pluginResult.DocPath ?? string.Empty);
                            UpsertMeta(conn, tx, "revit_version", pluginResult.RevitVersion ?? string.Empty);
                            UpsertMeta(conn, tx, "is_workshared", pluginResult.IsWorkshared ? "1" : "0");
                            UpsertMeta(conn, tx, "synced_at_utc", syncedAtUtc);
                            UpsertMeta(conn, tx, "db_revision", dbRevision.ToString(CultureInfo.InvariantCulture));
                            if (pluginResult.ActiveViewId.HasValue)
                                UpsertMeta(conn, tx, "active_view_id", pluginResult.ActiveViewId.Value.ToString(CultureInfo.InvariantCulture));
                            if (!string.IsNullOrEmpty(pluginResult.ActiveViewName))
                                UpsertMeta(conn, tx, "active_view_name", pluginResult.ActiveViewName!);

                            UpsertMeta(conn, tx, "scope_json", JsonSerializer.Serialize(new
                            {
                                categories = pluginResult.ScopeCategories,
                                activeViewOnly = pluginResult.ActiveViewOnly,
                                includeParams = pluginResult.IncludeParams,
                                paramNames = pluginResult.ScopeParamNames,
                                includeLinks = pluginResult.IncludeLinks,
                                linkNames = pluginResult.ScopeLinkNames,
                                includeViews = pluginResult.IncludeViews,
                                includeGeometry = pluginResult.IncludeGeometry,
                                includeRelations = pluginResult.IncludeRelations
                            }, MetaJsonOptions));
                            WriteFreshnessMeta(conn, tx, pluginResult);

                            tx.Commit();
                        }
                        finally
                        {
                            try
                            {
                                ExecuteNonQuery(conn, null, "PRAGMA synchronous = NORMAL;");
                            }
                            catch
                            {
                                // Best-effort restore
                            }
                        }
                    }

                    _lastSyncedDocKey = pluginResult.DocKey;
                    TryCleanupIfDue(pluginResult.DocKey);
                    sw.Stop();

                    return new SyncDbResult
                    {
                        Success = true,
                        SyncMode = "full",
                        DocKey = pluginResult.DocKey,
                        DocTitle = pluginResult.DocTitle ?? string.Empty,
                        DocPath = pluginResult.DocPath ?? string.Empty,
                        RevitVersion = pluginResult.RevitVersion ?? string.Empty,
                        IsWorkshared = pluginResult.IsWorkshared,
                        ActiveViewId = pluginResult.ActiveViewId,
                        ActiveViewName = pluginResult.ActiveViewName,
                        DbPath = dbPath,
                        DbRevision = dbRevision,
                        SyncedAtUtc = syncedAtUtc,
                        LevelCount = importedLevels,
                        TypeCount = importedTypes,
                        ElementCount = importedElements,
                        LookupCount = importedLookups,
                        ParamDefCount = importedParamDefs,
                        ParameterCount = importedParameters,
                        LinkCount = importedLinks,
                        ViewCount = importedViews,
                        SheetCount = importedSheets,
                        ViewportCount = importedViewports,
                        ScheduleInstanceCount = importedScheduleInstances,
                        GeometryCount = importedGeometries,
                        SpatialElementCount = importedSpatialElements,
                        RelationCount = importedRelations,
                        ExportDurationMs = pluginResult.ExportDurationMs,
                        ImportDurationMs = sw.ElapsedMilliseconds,
                        TotalDurationMs = pluginResult.ExportDurationMs + sw.ElapsedMilliseconds,
                        ScopeCategories = pluginResult.ScopeCategories,
                        ActiveViewOnly = pluginResult.ActiveViewOnly,
                        IncludeParams = pluginResult.IncludeParams,
                        ScopeParamNames = pluginResult.ScopeParamNames,
                        IncludeLinks = pluginResult.IncludeLinks,
                        ScopeLinkNames = pluginResult.ScopeLinkNames,
                        IncludeViews = pluginResult.IncludeViews,
                        IncludeGeometry = pluginResult.IncludeGeometry,
                        IncludeRelations = pluginResult.IncludeRelations
                    };
                }
            }
            catch (Exception ex)
            {
                return new SyncDbResult
                {
                    Success = false,
                    ErrorCode = "SYNC_DB_IMPORT_FAILED",
                    ErrorMessage = ex.Message
                };
            }
            finally
            {
                if (deleteDumpFile)
                {
                    TryDeleteFile(pluginResult.DumpFilePath);
                }
            }
        }

        public QuerySqlResult QuerySql(QuerySqlRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Sql))
            {
                return new QuerySqlResult
                {
                    Success = false,
                    ErrorCode = "INVALID_SQL",
                    ErrorMessage = "sql parameter is required."
                };
            }

            if (!TryValidateReadOnlySql(request.Sql, out string? validationError))
            {
                return new QuerySqlResult
                {
                    Success = false,
                    ErrorCode = "READONLY_SQL_VIOLATION",
                    ErrorMessage = validationError
                };
            }

            string? docKey = !string.IsNullOrWhiteSpace(request.DocKey)
                ? request.DocKey!.Trim()
                : LastSyncedDocKey;

            if (string.IsNullOrWhiteSpace(docKey))
            {
                return new QuerySqlResult
                {
                    Success = false,
                    ErrorCode = "DB_NOT_SYNCED",
                    ErrorMessage = "No synced model database found in this session. Call sync_db first."
                };
            }

            string dbPath = GetModelDbPath(docKey);
            if (!File.Exists(dbPath))
            {
                return new QuerySqlResult
                {
                    Success = false,
                    ErrorCode = "DB_NOT_FOUND",
                    ErrorMessage = $"Model database for docKey '{docKey}' does not exist. Call sync_db first."
                };
            }

            int effectiveLimit = request.Limit <= 0
                ? DefaultQueryLimit
                : Math.Min(request.Limit, MaxQueryLimit);

            var sw = Stopwatch.StartNew();

            try
            {
                var connString = new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString();

                using var conn = new SqliteConnection(connString);
                conn.Open();

                string docTitle = ReadMetaString(conn, null, "doc_title") ?? string.Empty;
                long dbRevision = ReadMetaLong(conn, null, "db_revision");

                string stagingPath = GetStagingDbPath(docKey);
                if (File.Exists(stagingPath))
                {
                    AttachStagingReadOnly(conn, stagingPath);
                }

                using var cmd = conn.CreateCommand();
                cmd.CommandText = request.Sql;
                cmd.CommandTimeout = QueryTimeoutSeconds;

                using var reader = cmd.ExecuteReader();

                int fieldCount = reader.FieldCount;
                var columns = new List<string>(fieldCount);
                for (int i = 0; i < fieldCount; i++)
                {
                    columns.Add(reader.GetName(i));
                }

                var rows = new List<object?[]>(Math.Min(effectiveLimit, 64));
                bool truncated = false;

                while (reader.Read())
                {
                    if (rows.Count >= effectiveLimit)
                    {
                        truncated = true;
                        break;
                    }

                    var row = new object?[fieldCount];
                    for (int i = 0; i < fieldCount; i++)
                    {
                        row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    }
                    rows.Add(row);
                }

                sw.Stop();

                return new QuerySqlResult
                {
                    Success = true,
                    DocKey = docKey,
                    DocTitle = docTitle,
                    DbRevision = dbRevision,
                    Columns = columns,
                    Rows = rows,
                    RowCount = rows.Count,
                    Truncated = truncated,
                    Hint = truncated
                        ? $"Result truncated at {effectiveLimit} rows. Use GROUP BY, WHERE, or LIMIT/OFFSET to narrow down the query."
                        : null,
                    DurationMs = sw.ElapsedMilliseconds
                };
            }
            catch (SqliteException ex)
            {
                return new QuerySqlResult
                {
                    Success = false,
                    DocKey = docKey,
                    ErrorCode = "SQL_EXECUTION_ERROR",
                    ErrorMessage = ex.Message
                };
            }
            catch (Exception ex)
            {
                return new QuerySqlResult
                {
                    Success = false,
                    DocKey = docKey,
                    ErrorCode = "QUERY_SQL_ERROR",
                    ErrorMessage = ex.Message
                };
            }
        }

        public static bool TryValidateReadOnlySql(string sql, out string? error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(sql))
            {
                error = "SQL query must not be empty.";
                return false;
            }

            var tokens = new List<string>();
            int i = 0;
            int n = sql.Length;
            bool sawSemicolon = false;

            while (i < n)
            {
                char c = sql[i];

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                // Single-line comment --
                if (c == '-' && i + 1 < n && sql[i + 1] == '-')
                {
                    i += 2;
                    while (i < n && sql[i] != '\n') i++;
                    continue;
                }

                // Block comment /* ... */
                if (c == '/' && i + 1 < n && sql[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < n && !(sql[i] == '*' && sql[i + 1] == '/')) i++;
                    i = Math.Min(n, i + 2);
                    continue;
                }

                // Any non-whitespace/comment token after a semicolon indicates stacked statements.
                if (sawSemicolon)
                {
                    error = "Multiple SQL statements are not allowed in query_sql.";
                    return false;
                }

                if (c == ';')
                {
                    sawSemicolon = true;
                    i++;
                    continue;
                }

                // String literal '...' or quoted identifier "..." / `...` / [...]
                if (c == '\'' || c == '"' || c == '`')
                {
                    char quote = c;
                    i++;
                    while (i < n)
                    {
                        if (sql[i] == quote)
                        {
                            if (i + 1 < n && sql[i + 1] == quote)
                            {
                                i += 2; // escaped quote
                                continue;
                            }
                            i++;
                            break;
                        }
                        i++;
                    }
                    continue;
                }

                if (c == '[')
                {
                    i++;
                    while (i < n && sql[i] != ']') i++;
                    if (i < n) i++;
                    continue;
                }

                // Identifier / keyword
                if (char.IsLetter(c) || c == '_')
                {
                    int start = i;
                    while (i < n && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                    string word = sql.Substring(start, i - start);
                    tokens.Add(word);

                    if (ForbiddenSqlKeywords.Contains(word))
                    {
                        error = $"Write or administrative SQL keyword '{word.ToUpperInvariant()}' is not allowed in ReadOnly query_sql.";
                        return false;
                    }
                    continue;
                }

                i++;
            }

            if (tokens.Count == 0)
            {
                error = "SQL query contains no executable statement.";
                return false;
            }

            if (!AllowedLeadingKeywords.Contains(tokens[0]))
            {
                error = $"Only SELECT, WITH, or EXPLAIN queries are allowed in query_sql (got '{tokens[0]}').";
                return false;
            }

            return true;
        }

        private static long ResolveLinkRowId(string? linkUniqueId, Dictionary<string, long> linkUidToRowId)
        {
            if (string.IsNullOrEmpty(linkUniqueId)) return 0L;
            return linkUidToRowId.TryGetValue(linkUniqueId!, out long lid) ? lid : 0L;
        }

        private static bool TryResolveTargetElement(
            ModelDbDumpRecord rec,
            long? currentElementRowId,
            long currentElementLinkRowId,
            Dictionary<string, long> linkUidToRowId,
            Dictionary<(long LinkRowId, string UniqueId), long> elementKeyToRowId,
            out long targetRowId,
            out long targetLinkRowId)
        {
            if (!string.IsNullOrEmpty(rec.UniqueId))
            {
                targetLinkRowId = ResolveLinkRowId(rec.LinkUniqueId, linkUidToRowId);
                return elementKeyToRowId.TryGetValue((targetLinkRowId, rec.UniqueId!), out targetRowId);
            }

            if (currentElementRowId.HasValue)
            {
                targetRowId = currentElementRowId.Value;
                targetLinkRowId = currentElementLinkRowId;
                return true;
            }

            targetRowId = 0L;
            targetLinkRowId = 0L;
            return false;
        }

        private static object ResolveOptionalElementRowId(
            string? uniqueId,
            long linkRowId,
            Dictionary<(long LinkRowId, string UniqueId), long> elementKeyToRowId)
        {
            if (!string.IsNullOrEmpty(uniqueId) && elementKeyToRowId.TryGetValue((linkRowId, uniqueId!), out long rid))
            {
                return rid;
            }
            return DBNull.Value;
        }

        private static object ResolveOptionalLevelRowId(
            string? levelUniqueId,
            long linkRowId,
            Dictionary<(long LinkRowId, string UniqueId), long> levelKeyToRowId)
        {
            if (!string.IsNullOrEmpty(levelUniqueId) && levelKeyToRowId.TryGetValue((linkRowId, levelUniqueId!), out long rid))
            {
                return rid;
            }
            return DBNull.Value;
        }

        private static void EnsureSchema(SqliteConnection conn)
        {
            ExecuteNonQuery(conn, null, "PRAGMA foreign_keys = ON;");
            ExecuteNonQuery(conn, null, "PRAGMA journal_mode = WAL;");
            ExecuteNonQuery(conn, null, "PRAGMA synchronous = NORMAL;");

            long schemaVersion = 0;
            using (var vCmd = conn.CreateCommand())
            {
                vCmd.CommandText = "PRAGMA user_version;";
                object? val = vCmd.ExecuteScalar();
                if (val != null && val != DBNull.Value)
                {
                    schemaVersion = Convert.ToInt64(val, CultureInfo.InvariantCulture);
                }
            }

            if (schemaVersion != CurrentSchemaVersion)
            {
                ExecuteNonQuery(conn, null, @"
                    PRAGMA foreign_keys = OFF;
                    DROP VIEW IF EXISTS v_sheet_views;
                    DROP VIEW IF EXISTS v_element_params;
                    DROP VIEW IF EXISTS v_types;
                    DROP TABLE IF EXISTS schedule_instances;
                    DROP TABLE IF EXISTS viewports;
                    DROP TABLE IF EXISTS sheets;
                    DROP TABLE IF EXISTS views;
                    DROP TABLE IF EXISTS geometry;
                    DROP TABLE IF EXISTS spatial_elements;
                    DROP TABLE IF EXISTS element_relations;
                    DROP TABLE IF EXISTS parameters;
                    DROP TABLE IF EXISTS param_defs;
                    DROP TABLE IF EXISTS lookup_elements;
                    DROP TABLE IF EXISTS elements;
                    DROP TABLE IF EXISTS levels;
                    DROP TABLE IF EXISTS links;
                    PRAGMA foreign_keys = ON;
                ");
            }

            ExecuteNonQuery(conn, null, @"
                CREATE TABLE IF NOT EXISTS meta (
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS links (
                    link_row_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    unique_id   TEXT NOT NULL UNIQUE,
                    element_id  INTEGER NOT NULL,
                    name        TEXT NOT NULL,
                    doc_title   TEXT,
                    doc_path    TEXT,
                    is_loaded   INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS levels (
                    row_id      INTEGER PRIMARY KEY AUTOINCREMENT,
                    link_row_id INTEGER NOT NULL DEFAULT 0,
                    unique_id   TEXT NOT NULL,
                    element_id  INTEGER NOT NULL,
                    name        TEXT NOT NULL,
                    elev_mm     REAL NOT NULL,
                    UNIQUE(link_row_id, unique_id)
                );

                CREATE TABLE IF NOT EXISTS elements (
                    row_id        INTEGER PRIMARY KEY AUTOINCREMENT,
                    link_row_id   INTEGER NOT NULL DEFAULT 0,
                    unique_id     TEXT NOT NULL,
                    element_id    INTEGER NOT NULL,
                    is_type       INTEGER NOT NULL DEFAULT 0,
                    category      TEXT NOT NULL,
                    category_id   INTEGER NOT NULL,
                    family_name   TEXT,
                    type_name     TEXT,
                    type_row_id   INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    level_row_id  INTEGER REFERENCES levels(row_id)   ON DELETE SET NULL,
                    workset_name  TEXT,
                    UNIQUE(link_row_id, unique_id)
                );

                CREATE INDEX IF NOT EXISTS idx_elements_eid     ON elements(element_id);
                CREATE INDEX IF NOT EXISTS idx_elements_cat_lvl ON elements(is_type, category, level_row_id);
                CREATE INDEX IF NOT EXISTS idx_elements_type    ON elements(family_name, type_name);
                CREATE INDEX IF NOT EXISTS idx_elements_typerow ON elements(type_row_id);
                CREATE INDEX IF NOT EXISTS idx_elements_link    ON elements(link_row_id, is_type, category);

                CREATE VIEW IF NOT EXISTS v_types AS
                SELECT row_id, link_row_id, unique_id, element_id, category, category_id, family_name, type_name
                FROM elements
                WHERE is_type = 1;

                CREATE TABLE IF NOT EXISTS param_defs (
                    param_id       INTEGER PRIMARY KEY,
                    name           TEXT NOT NULL,
                    guid           TEXT,
                    built_in_param TEXT,
                    storage_type   TEXT NOT NULL,
                    spec_type_id   TEXT,
                    unit_type_id   TEXT,
                    unit_symbol    TEXT
                );

                CREATE INDEX IF NOT EXISTS idx_param_defs_name ON param_defs(name);
                CREATE INDEX IF NOT EXISTS idx_param_defs_guid ON param_defs(guid);

                CREATE TABLE IF NOT EXISTS lookup_elements (
                    unique_id  TEXT PRIMARY KEY,
                    element_id INTEGER NOT NULL,
                    kind       TEXT NOT NULL,
                    name       TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_lookup_kind_name ON lookup_elements(kind, name);

                CREATE TABLE IF NOT EXISTS parameters (
                    element_row_id   INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE,
                    param_id         INTEGER NOT NULL REFERENCES param_defs(param_id),
                    value_text       TEXT,
                    value_num        REAL,
                    value_element_id INTEGER,
                    is_readonly      INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (element_row_id, param_id)
                );

                CREATE INDEX IF NOT EXISTS idx_params_param ON parameters(param_id);

                CREATE VIEW IF NOT EXISTS v_element_params AS
                SELECT
                    e.row_id           AS element_row_id,
                    e.link_row_id      AS link_row_id,
                    e.unique_id        AS element_unique_id,
                    e.unique_id        AS owner_unique_id,
                    e.element_id       AS element_id,
                    e.category         AS category,
                    d.param_id         AS param_id,
                    d.name             AS param_name,
                    d.guid             AS param_guid,
                    d.storage_type     AS storage_type,
                    d.unit_symbol      AS unit_symbol,
                    p.value_text       AS value_text,
                    p.value_num        AS value_num,
                    p.value_element_id AS value_element_id,
                    p.is_readonly      AS is_readonly,
                    0                  AS is_type_param
                FROM elements e
                JOIN parameters p ON p.element_row_id = e.row_id
                JOIN param_defs d ON d.param_id = p.param_id
                WHERE e.is_type = 0
                UNION ALL
                SELECT
                    e.row_id           AS element_row_id,
                    e.link_row_id      AS link_row_id,
                    e.unique_id        AS element_unique_id,
                    t.unique_id        AS owner_unique_id,
                    e.element_id       AS element_id,
                    e.category         AS category,
                    d.param_id         AS param_id,
                    d.name             AS param_name,
                    d.guid             AS param_guid,
                    d.storage_type     AS storage_type,
                    d.unit_symbol      AS unit_symbol,
                    p.value_text       AS value_text,
                    p.value_num        AS value_num,
                    p.value_element_id AS value_element_id,
                    p.is_readonly      AS is_readonly,
                    1                  AS is_type_param
                FROM elements e
                JOIN elements t   ON t.row_id = e.type_row_id
                JOIN parameters p ON p.element_row_id = e.type_row_id
                JOIN param_defs d ON d.param_id = p.param_id
                WHERE e.is_type = 0 AND e.type_row_id IS NOT NULL;

                -- Stage 5A: Documentation (views, sheets, viewports, schedule_instances)
                CREATE TABLE IF NOT EXISTS views (
                    element_row_id  INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    name            TEXT NOT NULL,
                    view_type       TEXT NOT NULL,
                    scale           INTEGER,
                    is_template     INTEGER NOT NULL DEFAULT 0,
                    template_row_id INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    level_row_id    INTEGER REFERENCES levels(row_id)   ON DELETE SET NULL,
                    discipline      TEXT
                );

                CREATE INDEX IF NOT EXISTS idx_views_type_tpl ON views(view_type, is_template);
                CREATE INDEX IF NOT EXISTS idx_views_template ON views(template_row_id);

                CREATE TABLE IF NOT EXISTS sheets (
                    element_row_id INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    sheet_number   TEXT NOT NULL,
                    sheet_name     TEXT NOT NULL,
                    is_placeholder INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_sheets_number ON sheets(sheet_number);

                CREATE TABLE IF NOT EXISTS viewports (
                    element_row_id INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    sheet_row_id   INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE,
                    view_row_id    INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE,
                    detail_number  TEXT
                );

                CREATE INDEX IF NOT EXISTS idx_viewports_sheet ON viewports(sheet_row_id);
                CREATE INDEX IF NOT EXISTS idx_viewports_view  ON viewports(view_row_id);

                CREATE TABLE IF NOT EXISTS schedule_instances (
                    element_row_id  INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    sheet_row_id    INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE,
                    schedule_row_id INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS idx_sched_inst_sheet    ON schedule_instances(sheet_row_id);
                CREATE INDEX IF NOT EXISTS idx_sched_inst_schedule ON schedule_instances(schedule_row_id);

                CREATE VIEW IF NOT EXISTS v_sheet_views AS
                SELECT
                    v.element_row_id   AS view_row_id,
                    ve.unique_id       AS view_unique_id,
                    ve.element_id      AS view_element_id,
                    v.name             AS view_name,
                    v.view_type        AS view_type,
                    v.scale            AS scale,
                    v.is_template      AS is_template,
                    v.template_row_id  AS template_row_id,
                    tv.name            AS template_name,
                    v.level_row_id     AS level_row_id,
                    lvl.name           AS level_name,
                    v.discipline       AS discipline,
                    vp.element_row_id  AS viewport_row_id,
                    vp.detail_number   AS detail_number,
                    sh.element_row_id  AS sheet_row_id,
                    se.unique_id       AS sheet_unique_id,
                    se.element_id      AS sheet_element_id,
                    sh.sheet_number    AS sheet_number,
                    sh.sheet_name      AS sheet_name,
                    sh.is_placeholder  AS sheet_is_placeholder
                FROM views v
                JOIN elements ve       ON ve.row_id = v.element_row_id
                LEFT JOIN views tv     ON tv.element_row_id = v.template_row_id
                LEFT JOIN levels lvl   ON lvl.row_id = v.level_row_id
                LEFT JOIN viewports vp ON vp.view_row_id = v.element_row_id
                LEFT JOIN sheets sh    ON sh.element_row_id = vp.sheet_row_id
                LEFT JOIN elements se  ON se.row_id = sh.element_row_id;

                -- Stage 5B: Spatial metadata (geometry & spatial_elements)
                CREATE TABLE IF NOT EXISTS geometry (
                    element_row_id INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    loc_kind       TEXT,
                    loc_x_mm       REAL,
                    loc_y_mm       REAL,
                    loc_z_mm       REAL,
                    end_x_mm       REAL,
                    end_y_mm       REAL,
                    end_z_mm       REAL,
                    rotation_deg   REAL,
                    min_x_mm       REAL,
                    min_y_mm       REAL,
                    min_z_mm       REAL,
                    max_x_mm       REAL,
                    max_y_mm       REAL,
                    max_z_mm       REAL
                );

                CREATE INDEX IF NOT EXISTS idx_geometry_z ON geometry(min_z_mm, max_z_mm);

                CREATE TABLE IF NOT EXISTS spatial_elements (
                    element_row_id INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    kind           TEXT NOT NULL,
                    number         TEXT,
                    name           TEXT,
                    area_m2        REAL,
                    volume_m3      REAL,
                    is_placed      INTEGER NOT NULL DEFAULT 0,
                    is_enclosed    INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_spatial_kind_status ON spatial_elements(kind, is_placed, is_enclosed);

                -- Stage 5C: Element relations (host, nested family, group, assembly, rooms)
                CREATE TABLE IF NOT EXISTS element_relations (
                    element_row_id         INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    host_row_id            INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    super_component_row_id INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    group_row_id           INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    assembly_row_id        INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    room_row_id            INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    from_room_row_id       INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    to_room_row_id         INTEGER REFERENCES elements(row_id) ON DELETE SET NULL
                );

                CREATE INDEX IF NOT EXISTS idx_rel_host      ON element_relations(host_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_super     ON element_relations(super_component_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_group     ON element_relations(group_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_assembly  ON element_relations(assembly_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_room      ON element_relations(room_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_from_room ON element_relations(from_room_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_to_room   ON element_relations(to_room_row_id);
            ");

            if (schemaVersion != CurrentSchemaVersion)
            {
                ExecuteNonQuery(conn, null, $"PRAGMA user_version = {CurrentSchemaVersion};");
            }
        }

        private static IEnumerable<ModelDbDumpRecord> StreamRecords(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                ModelDbDumpRecord? rec = JsonSerializer.Deserialize<ModelDbDumpRecord>(line, DumpJsonOptions);
                if (rec != null)
                {
                    yield return rec;
                }
            }
        }

        private static void ExecuteNonQuery(SqliteConnection conn, SqliteTransaction? tx, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static string? ReadMetaString(SqliteConnection conn, SqliteTransaction? tx, string key)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT value FROM meta WHERE key = $k;";
            cmd.Parameters.AddWithValue("$k", key);
            object? val = cmd.ExecuteScalar();
            return val == null || val == DBNull.Value ? null : Convert.ToString(val, CultureInfo.InvariantCulture);
        }

        private static long ReadMetaLong(SqliteConnection conn, SqliteTransaction? tx, string key)
        {
            string? raw = ReadMetaString(conn, tx, key);
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val) ? val : 0L;
        }

        private static void UpsertMeta(SqliteConnection conn, SqliteTransaction tx, string key, string value)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO meta (key, value) VALUES ($k, $v)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }

        private static string SanitizePathSegment(string raw)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.Length > 0 ? sb.ToString() : "default";
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
