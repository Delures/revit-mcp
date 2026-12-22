using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Cli.Database
{
    public partial class ModelDbStore
    {
        /// <summary>
        /// Stage 4: reads freshness metadata from an existing local model.db so the plugin
        /// can decide between "up_to_date", "delta", or "full" sync.
        /// </summary>
        public SyncDbKnownState? TryReadKnownState(string? docKey = null)
        {
            string? targetDocKey = !string.IsNullOrWhiteSpace(docKey) ? docKey : LastSyncedDocKey;
            string? dbPath = !string.IsNullOrWhiteSpace(targetDocKey)
                ? GetModelDbPath(targetDocKey!)
                : FindMostRecentModelDbPath();

            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            {
                return null;
            }

            try
            {
                lock (_syncLock)
                {
                    if (!File.Exists(dbPath)) return null;

                    var connString = new SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = SqliteOpenMode.ReadOnly,
                        Pooling = false
                    }.ToString();

                    using var conn = new SqliteConnection(connString);
                    conn.Open();

                    var meta = ReadAllMeta(conn);
                    if (!meta.TryGetValue("doc_key", out string? storedDocKey) || string.IsNullOrWhiteSpace(storedDocKey))
                    {
                        return null;
                    }

                    meta.TryGetValue("doc_version_guid", out string? docVerGuid);
                    meta.TryGetValue("plugin_session_id", out string? sessionId);
                    meta.TryGetValue("scope_hash", out string? scopeHash);
                    meta.TryGetValue("units_hash", out string? unitsHash);

                    int? saves = null;
                    if (meta.TryGetValue("doc_number_of_saves", out string? savesStr) &&
                        int.TryParse(savesStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSaves))
                    {
                        saves = parsedSaves;
                    }

                    long changeSeq = 0;
                    if (meta.TryGetValue("plugin_change_seq", out string? seqStr) &&
                        long.TryParse(seqStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSeq))
                    {
                        changeSeq = parsedSeq;
                    }

                    bool isModified = meta.TryGetValue("doc_is_modified", out string? modStr) && modStr == "1";

                    return new SyncDbKnownState
                    {
                        DocKey = storedDocKey,
                        DocVersionGuid = docVerGuid,
                        DocNumberOfSaves = saves,
                        DocIsModified = isModified,
                        PluginSessionId = sessionId,
                        PluginChangeSeq = changeSeq,
                        ScopeHash = scopeHash,
                        UnitsHash = unitsHash
                    };
                }
            }
            catch
            {
                return null;
            }
        }

        private string? FindMostRecentModelDbPath()
        {
            try
            {
                if (!Directory.Exists(_rootDirectory)) return null;
                string? newest = null;
                DateTime newestUtc = DateTime.MinValue;
                foreach (string dir in Directory.GetDirectories(_rootDirectory))
                {
                    string candidate = Path.Combine(dir, "model.db");
                    if (!File.Exists(candidate)) continue;
                    DateTime mtime = File.GetLastWriteTimeUtc(candidate);
                    if (mtime > newestUtc)
                    {
                        newestUtc = mtime;
                        newest = candidate;
                    }
                }
                return newest;
            }
            catch
            {
                return null;
            }
        }

        private static void WriteFreshnessMeta(SqliteConnection conn, SqliteTransaction tx, SyncDbPluginResult pluginResult)
        {
            if (!string.IsNullOrEmpty(pluginResult.DocVersionGuid))
                UpsertMeta(conn, tx, "doc_version_guid", pluginResult.DocVersionGuid!);
            if (pluginResult.DocNumberOfSaves.HasValue)
                UpsertMeta(conn, tx, "doc_number_of_saves", pluginResult.DocNumberOfSaves.Value.ToString(CultureInfo.InvariantCulture));
            UpsertMeta(conn, tx, "doc_is_modified", pluginResult.DocIsModified ? "1" : "0");
            if (!string.IsNullOrEmpty(pluginResult.PluginSessionId))
                UpsertMeta(conn, tx, "plugin_session_id", pluginResult.PluginSessionId!);
            UpsertMeta(conn, tx, "plugin_change_seq", pluginResult.PluginChangeSeq.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(pluginResult.ScopeHash))
                UpsertMeta(conn, tx, "scope_hash", pluginResult.ScopeHash!);
            if (!string.IsNullOrEmpty(pluginResult.UnitsHash))
                UpsertMeta(conn, tx, "units_hash", pluginResult.UnitsHash!);
        }

        private SyncDbResult BuildUpToDateResult(SyncDbPluginResult pluginResult)
        {
            var sw = Stopwatch.StartNew();
            string dbPath = GetModelDbPath(pluginResult.DocKey);

            lock (_syncLock)
            {
                if (!File.Exists(dbPath))
                {
                    return new SyncDbResult
                    {
                        Success = false,
                        ErrorCode = "MODEL_DB_NOT_FOUND",
                        ErrorMessage = $"Local model database not found at {dbPath}. Re-run sync_db with forceFull=true."
                    };
                }

                var connString = new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false
                }.ToString();

                using var conn = new SqliteConnection(connString);
                conn.Open();

                var meta = ReadAllMeta(conn);

                // If local Ctrl+S updated VersionGUID / NumberOfSaves / IsModified without changing model data,
                // persist the refreshed version markers so a future Revit restart still recognizes up_to_date.
                bool metaNeedsRefresh =
                    (!string.IsNullOrEmpty(pluginResult.DocVersionGuid) &&
                     (!meta.TryGetValue("doc_version_guid", out string? oldVer) || !string.Equals(oldVer, pluginResult.DocVersionGuid, StringComparison.Ordinal))) ||
                    (pluginResult.DocNumberOfSaves.HasValue &&
                     (!meta.TryGetValue("doc_number_of_saves", out string? oldSaves) || oldSaves != pluginResult.DocNumberOfSaves.Value.ToString(CultureInfo.InvariantCulture))) ||
                    (!meta.TryGetValue("doc_is_modified", out string? oldMod) || oldMod != (pluginResult.DocIsModified ? "1" : "0"));

                if (metaNeedsRefresh)
                {
                    using var tx = conn.BeginTransaction();
                    WriteFreshnessMeta(conn, tx, pluginResult);
                    tx.Commit();
                }
                long dbRevision = meta.TryGetValue("db_revision", out string? revStr) &&
                                  long.TryParse(revStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long rev)
                    ? rev
                    : 0;
                string syncedAtUtc = meta.TryGetValue("synced_at_utc", out string? ts) ? ts : string.Empty;

                var counts = ReadTableCounts(conn);
                _lastSyncedDocKey = pluginResult.DocKey;
                sw.Stop();

                return new SyncDbResult
                {
                    Success = true,
                    SyncMode = "up_to_date",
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
                    LevelCount = counts.Levels,
                    TypeCount = counts.Types,
                    ElementCount = counts.Elements,
                    LookupCount = counts.Lookups,
                    ParamDefCount = counts.ParamDefs,
                    ParameterCount = counts.Parameters,
                    LinkCount = counts.Links,
                    ViewCount = counts.Views,
                    SheetCount = counts.Sheets,
                    ViewportCount = counts.Viewports,
                    ScheduleInstanceCount = counts.ScheduleInstances,
                    GeometryCount = counts.Geometries,
                    SpatialElementCount = counts.SpatialElements,
                    RelationCount = counts.Relations,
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

        private SyncDbResult ImportDeltaDump(SyncDbPluginResult pluginResult, bool deleteDumpFile)
        {
            var sw = Stopwatch.StartNew();
            string dbPath = GetModelDbPath(pluginResult.DocKey);

            try
            {
                lock (_syncLock)
                {
                    long dbRevision;
                    int deltaUpdatedElements = 0;
                    int deltaDeletedElements = 0;
                    string syncedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

                    var connString = new SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = SqliteOpenMode.ReadWrite,
                        Pooling = false
                    }.ToString();

                    TableCounts counts;
                    using (var conn = new SqliteConnection(connString))
                    {
                        conn.Open();
                        EnsureSchema(conn);

                        using var tx = conn.BeginTransaction();

                        // 1. Delete elements removed in Revit (ON DELETE CASCADE removes parameters & Stage 5 rows)
                        if (pluginResult.DeletedElementIds != null && pluginResult.DeletedElementIds.Count > 0)
                        {
                            using var delCmd = conn.CreateCommand();
                            delCmd.Transaction = tx;
                            delCmd.CommandText = "DELETE FROM elements WHERE link_row_id = 0 AND element_id = $eid;";
                            var pDelEid = delCmd.Parameters.Add("$eid", SqliteType.Integer);
                            delCmd.Prepare();

                            foreach (long eid in pluginResult.DeletedElementIds)
                            {
                                pDelEid.Value = eid;
                                deltaDeletedElements += delCmd.ExecuteNonQuery();
                            }
                        }

                        // 2. Refresh levels & lookup_elements (small tables)
                        ExecuteNonQuery(conn, tx, "CREATE TEMP TABLE IF NOT EXISTS _seen_levels_delta (u TEXT PRIMARY KEY); DELETE FROM _seen_levels_delta;");
                        ExecuteNonQuery(conn, tx, "DELETE FROM lookup_elements;");

                        var levelUidToRowId = new Dictionary<string, long>(StringComparer.Ordinal);
                        var elementUidToRowId = new Dictionary<string, long>(StringComparer.Ordinal);
                        var deferredTypeLinks = new List<(long RowId, string TypeUid)>();
                        var deferredLevelLinks = new List<(long RowId, string LevelUid)>();
                        var deferredRelations = new List<(long ElementRowId, ModelDbDumpRecord Rec)>();

                        using var upsertLevelCmd = conn.CreateCommand();
                        upsertLevelCmd.Transaction = tx;
                        upsertLevelCmd.CommandText = @"
                            INSERT INTO levels (link_row_id, unique_id, element_id, name, elev_mm)
                            VALUES (0, $u, $eid, $n, $elev)
                            ON CONFLICT(link_row_id, unique_id) DO UPDATE SET
                                element_id = excluded.element_id,
                                name = excluded.name,
                                elev_mm = excluded.elev_mm
                            RETURNING row_id;";
                        var pLvlU = upsertLevelCmd.Parameters.Add("$u", SqliteType.Text);
                        var pLvlEid = upsertLevelCmd.Parameters.Add("$eid", SqliteType.Integer);
                        var pLvlN = upsertLevelCmd.Parameters.Add("$n", SqliteType.Text);
                        var pLvlElev = upsertLevelCmd.Parameters.Add("$elev", SqliteType.Real);
                        upsertLevelCmd.Prepare();

                        using var markLvlSeenCmd = conn.CreateCommand();
                        markLvlSeenCmd.Transaction = tx;
                        markLvlSeenCmd.CommandText = "INSERT OR IGNORE INTO _seen_levels_delta (u) VALUES ($u);";
                        var pSeenLvlU = markLvlSeenCmd.Parameters.Add("$u", SqliteType.Text);
                        markLvlSeenCmd.Prepare();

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
                            VALUES (0, $u, $eid, $isType, $cat, $cid, $fam, $tn, $typeRowId, $levelRowId, $ws)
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

                        using var clearElChildrenCmd = conn.CreateCommand();
                        clearElChildrenCmd.Transaction = tx;
                        clearElChildrenCmd.CommandText = @"
                            DELETE FROM parameters WHERE element_row_id = $erid;
                            DELETE FROM geometry WHERE element_row_id = $erid;
                            DELETE FROM spatial_elements WHERE element_row_id = $erid;
                            DELETE FROM element_relations WHERE element_row_id = $erid;";
                        var pClearErid = clearElChildrenCmd.Parameters.Add("$erid", SqliteType.Integer);
                        clearElChildrenCmd.Prepare();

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

                        using var upsertGeoCmd = conn.CreateCommand();
                        upsertGeoCmd.Transaction = tx;
                        upsertGeoCmd.CommandText = @"
                            INSERT OR REPLACE INTO geometry (
                                element_row_id, loc_kind, loc_x_mm, loc_y_mm, loc_z_mm,
                                end_x_mm, end_y_mm, end_z_mm, rotation_deg,
                                min_x_mm, min_y_mm, min_z_mm, max_x_mm, max_y_mm, max_z_mm)
                            VALUES ($erid, $lk, $lx, $ly, $lz, $ex, $ey, $ez, $rot, $minx, $miny, $minz, $maxx, $maxy, $maxz);";
                        var pGeoErid = upsertGeoCmd.Parameters.Add("$erid", SqliteType.Integer);
                        var pGeoLk = upsertGeoCmd.Parameters.Add("$lk", SqliteType.Text);
                        var pGeoLx = upsertGeoCmd.Parameters.Add("$lx", SqliteType.Real);
                        var pGeoLy = upsertGeoCmd.Parameters.Add("$ly", SqliteType.Real);
                        var pGeoLz = upsertGeoCmd.Parameters.Add("$lz", SqliteType.Real);
                        var pGeoEx = upsertGeoCmd.Parameters.Add("$ex", SqliteType.Real);
                        var pGeoEy = upsertGeoCmd.Parameters.Add("$ey", SqliteType.Real);
                        var pGeoEz = upsertGeoCmd.Parameters.Add("$ez", SqliteType.Real);
                        var pGeoRot = upsertGeoCmd.Parameters.Add("$rot", SqliteType.Real);
                        var pGeoMinX = upsertGeoCmd.Parameters.Add("$minx", SqliteType.Real);
                        var pGeoMinY = upsertGeoCmd.Parameters.Add("$miny", SqliteType.Real);
                        var pGeoMinZ = upsertGeoCmd.Parameters.Add("$minz", SqliteType.Real);
                        var pGeoMaxX = upsertGeoCmd.Parameters.Add("$maxx", SqliteType.Real);
                        var pGeoMaxY = upsertGeoCmd.Parameters.Add("$maxy", SqliteType.Real);
                        var pGeoMaxZ = upsertGeoCmd.Parameters.Add("$maxz", SqliteType.Real);
                        upsertGeoCmd.Prepare();

                        using var upsertSpatialCmd = conn.CreateCommand();
                        upsertSpatialCmd.Transaction = tx;
                        upsertSpatialCmd.CommandText = @"
                            INSERT OR REPLACE INTO spatial_elements (
                                element_row_id, kind, number, name, area_m2, volume_m3, is_placed, is_enclosed)
                            VALUES ($erid, $k, $num, $n, $area, $vol, $pl, $enc);";
                        var pSpErid = upsertSpatialCmd.Parameters.Add("$erid", SqliteType.Integer);
                        var pSpKind = upsertSpatialCmd.Parameters.Add("$k", SqliteType.Text);
                        var pSpNum = upsertSpatialCmd.Parameters.Add("$num", SqliteType.Text);
                        var pSpName = upsertSpatialCmd.Parameters.Add("$n", SqliteType.Text);
                        var pSpArea = upsertSpatialCmd.Parameters.Add("$area", SqliteType.Real);
                        var pSpVol = upsertSpatialCmd.Parameters.Add("$vol", SqliteType.Real);
                        var pSpPlaced = upsertSpatialCmd.Parameters.Add("$pl", SqliteType.Integer);
                        var pSpEnclosed = upsertSpatialCmd.Parameters.Add("$enc", SqliteType.Integer);
                        upsertSpatialCmd.Prepare();

                        using var lookupElRowCmd = conn.CreateCommand();
                        lookupElRowCmd.Transaction = tx;
                        lookupElRowCmd.CommandText = "SELECT row_id FROM elements WHERE link_row_id = 0 AND unique_id = $u;";
                        var pFindElU = lookupElRowCmd.Parameters.Add("$u", SqliteType.Text);
                        lookupElRowCmd.Prepare();

                        long currentElementRowId = 0;

                        if (!string.IsNullOrWhiteSpace(pluginResult.DumpFilePath) && File.Exists(pluginResult.DumpFilePath))
                        {
                            using var reader = new StreamReader(pluginResult.DumpFilePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536);
                            string? line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                if (string.IsNullOrWhiteSpace(line)) continue;
                                ModelDbDumpRecord? rec = JsonSerializer.Deserialize<ModelDbDumpRecord>(line, DumpJsonOptions);
                                if (rec == null || string.IsNullOrEmpty(rec.Kind)) continue;

                                switch (rec.Kind)
                                {
                                    case "lvl":
                                    {
                                        if (string.IsNullOrEmpty(rec.UniqueId)) continue;
                                        pLvlU.Value = rec.UniqueId!;
                                        pLvlEid.Value = rec.ElementId;
                                        pLvlN.Value = rec.Name ?? string.Empty;
                                        pLvlElev.Value = rec.ElevMm ?? 0.0;
                                        long rowId = Convert.ToInt64(upsertLevelCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                                        levelUidToRowId[rec.UniqueId!] = rowId;
                                        pSeenLvlU.Value = rec.UniqueId!;
                                        markLvlSeenCmd.ExecuteNonQuery();
                                        break;
                                    }

                                    case "lkp":
                                    {
                                        if (string.IsNullOrEmpty(rec.UniqueId)) continue;
                                        pLkpU.Value = rec.UniqueId!;
                                        pLkpEid.Value = rec.ElementId;
                                        pLkpKind.Value = rec.LookupKind ?? "unknown";
                                        pLkpN.Value = rec.Name ?? string.Empty;
                                        upsertLookupCmd.ExecuteNonQuery();
                                        break;
                                    }

                                    case "el":
                                    {
                                        if (string.IsNullOrEmpty(rec.UniqueId)) continue;

                                        object typeRowVal = DBNull.Value;
                                        bool deferType = false;
                                        if (!rec.IsType && !string.IsNullOrEmpty(rec.TypeUniqueId))
                                        {
                                            if (TryResolveHostElementRowId(rec.TypeUniqueId!, elementUidToRowId, lookupElRowCmd, pFindElU, out long tr))
                                                typeRowVal = tr;
                                            else
                                                deferType = true;
                                        }

                                        object levelRowVal = DBNull.Value;
                                        bool deferLevel = false;
                                        if (!rec.IsType && !string.IsNullOrEmpty(rec.LevelUniqueId))
                                        {
                                            if (levelUidToRowId.TryGetValue(rec.LevelUniqueId!, out long lr))
                                                levelRowVal = lr;
                                            else
                                                deferLevel = true;
                                        }

                                        pElU.Value = rec.UniqueId!;
                                        pElEid.Value = rec.ElementId;
                                        pElIsType.Value = rec.IsType ? 1 : 0;
                                        pElCat.Value = rec.Category ?? string.Empty;
                                        pElCid.Value = rec.CategoryId;
                                        pElFam.Value = (object?)rec.FamilyName ?? DBNull.Value;
                                        pElTn.Value = (object?)rec.TypeName ?? DBNull.Value;
                                        pElTypeRow.Value = typeRowVal;
                                        pElLevelRow.Value = levelRowVal;
                                        pElWs.Value = (object?)rec.WorksetName ?? DBNull.Value;

                                        long rowId = Convert.ToInt64(upsertElementCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                                        elementUidToRowId[rec.UniqueId!] = rowId;
                                        currentElementRowId = rowId;

                                        // Clear stale child rows for this updated element before re-inserting fresh ones
                                        pClearErid.Value = rowId;
                                        clearElChildrenCmd.ExecuteNonQuery();

                                        if (deferType) deferredTypeLinks.Add((rowId, rec.TypeUniqueId!));
                                        if (deferLevel) deferredLevelLinks.Add((rowId, rec.LevelUniqueId!));
                                        deltaUpdatedElements++;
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
                                        break;
                                    }

                                    case "p":
                                    {
                                        if (!rec.ParamId.HasValue) continue;
                                        long targetRowId = currentElementRowId;
                                        if (!string.IsNullOrEmpty(rec.UniqueId))
                                        {
                                            if (!TryResolveHostElementRowId(rec.UniqueId!, elementUidToRowId, lookupElRowCmd, pFindElU, out targetRowId))
                                                continue;
                                        }
                                        if (targetRowId <= 0) continue;

                                        pParErid.Value = targetRowId;
                                        pParPid.Value = rec.ParamId.Value;
                                        pParVt.Value = (object?)rec.ValueText ?? DBNull.Value;
                                        pParVn.Value = rec.ValueNum.HasValue ? (object)rec.ValueNum.Value : DBNull.Value;
                                        pParVe.Value = rec.ValueElementId.HasValue ? (object)rec.ValueElementId.Value : DBNull.Value;
                                        pParRo.Value = rec.IsReadOnly ? 1 : 0;
                                        upsertParamCmd.ExecuteNonQuery();
                                        break;
                                    }

                                    case "geo":
                                    {
                                        long targetRowId = currentElementRowId;
                                        if (!string.IsNullOrEmpty(rec.UniqueId) &&
                                            !TryResolveHostElementRowId(rec.UniqueId!, elementUidToRowId, lookupElRowCmd, pFindElU, out targetRowId))
                                            continue;
                                        if (targetRowId <= 0) continue;

                                        pGeoErid.Value = targetRowId;
                                        pGeoLk.Value = (object?)rec.LocKind ?? DBNull.Value;
                                        pGeoLx.Value = rec.LocX.HasValue ? (object)rec.LocX.Value : DBNull.Value;
                                        pGeoLy.Value = rec.LocY.HasValue ? (object)rec.LocY.Value : DBNull.Value;
                                        pGeoLz.Value = rec.LocZ.HasValue ? (object)rec.LocZ.Value : DBNull.Value;
                                        pGeoEx.Value = rec.EndX.HasValue ? (object)rec.EndX.Value : DBNull.Value;
                                        pGeoEy.Value = rec.EndY.HasValue ? (object)rec.EndY.Value : DBNull.Value;
                                        pGeoEz.Value = rec.EndZ.HasValue ? (object)rec.EndZ.Value : DBNull.Value;
                                        pGeoRot.Value = rec.RotationDeg.HasValue ? (object)rec.RotationDeg.Value : DBNull.Value;
                                        pGeoMinX.Value = rec.MinX.HasValue ? (object)rec.MinX.Value : DBNull.Value;
                                        pGeoMinY.Value = rec.MinY.HasValue ? (object)rec.MinY.Value : DBNull.Value;
                                        pGeoMinZ.Value = rec.MinZ.HasValue ? (object)rec.MinZ.Value : DBNull.Value;
                                        pGeoMaxX.Value = rec.MaxX.HasValue ? (object)rec.MaxX.Value : DBNull.Value;
                                        pGeoMaxY.Value = rec.MaxY.HasValue ? (object)rec.MaxY.Value : DBNull.Value;
                                        pGeoMaxZ.Value = rec.MaxZ.HasValue ? (object)rec.MaxZ.Value : DBNull.Value;
                                        upsertGeoCmd.ExecuteNonQuery();
                                        break;
                                    }

                                    case "sp":
                                    {
                                        long targetRowId = currentElementRowId;
                                        if (!string.IsNullOrEmpty(rec.UniqueId) &&
                                            !TryResolveHostElementRowId(rec.UniqueId!, elementUidToRowId, lookupElRowCmd, pFindElU, out targetRowId))
                                            continue;
                                        if (targetRowId <= 0) continue;

                                        pSpErid.Value = targetRowId;
                                        pSpKind.Value = rec.SpatialKind ?? "room";
                                        pSpNum.Value = (object?)rec.SpatialNumber ?? DBNull.Value;
                                        pSpName.Value = (object?)rec.Name ?? DBNull.Value;
                                        pSpArea.Value = rec.AreaM2.HasValue ? (object)rec.AreaM2.Value : DBNull.Value;
                                        pSpVol.Value = rec.VolumeM3.HasValue ? (object)rec.VolumeM3.Value : DBNull.Value;
                                        pSpPlaced.Value = rec.IsPlaced ? 1 : 0;
                                        pSpEnclosed.Value = rec.IsEnclosed ? 1 : 0;
                                        upsertSpatialCmd.ExecuteNonQuery();
                                        break;
                                    }

                                    case "rel":
                                    {
                                        long targetRowId = currentElementRowId;
                                        if (!string.IsNullOrEmpty(rec.UniqueId) &&
                                            !TryResolveHostElementRowId(rec.UniqueId!, elementUidToRowId, lookupElRowCmd, pFindElU, out targetRowId))
                                            continue;
                                        if (targetRowId <= 0) continue;
                                        deferredRelations.Add((targetRowId, rec));
                                        break;
                                    }
                                }
                            }
                        }

                        // Resolve deferred relations against both delta elements and existing model.db rows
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

                            foreach (var (erid, rec) in deferredRelations)
                            {
                                object hVal = ResolveOptionalHostRowId(rec.HostUniqueId, elementUidToRowId, lookupElRowCmd, pFindElU);
                                object scpVal = ResolveOptionalHostRowId(rec.SuperComponentUniqueId, elementUidToRowId, lookupElRowCmd, pFindElU);
                                object grpVal = ResolveOptionalHostRowId(rec.GroupUniqueId, elementUidToRowId, lookupElRowCmd, pFindElU);
                                object asmVal = ResolveOptionalHostRowId(rec.AssemblyUniqueId, elementUidToRowId, lookupElRowCmd, pFindElU);
                                object rmVal = ResolveOptionalHostRowId(rec.RoomUniqueId, elementUidToRowId, lookupElRowCmd, pFindElU);
                                object frmVal = ResolveOptionalHostRowId(rec.FromRoomUniqueId, elementUidToRowId, lookupElRowCmd, pFindElU);
                                object trmVal = ResolveOptionalHostRowId(rec.ToRoomUniqueId, elementUidToRowId, lookupElRowCmd, pFindElU);

                                if (hVal == DBNull.Value && scpVal == DBNull.Value && grpVal == DBNull.Value &&
                                    asmVal == DBNull.Value && rmVal == DBNull.Value && frmVal == DBNull.Value && trmVal == DBNull.Value)
                                    continue;

                                pErid.Value = erid;
                                pH.Value = hVal;
                                pScp.Value = scpVal;
                                pGrp.Value = grpVal;
                                pAsm.Value = asmVal;
                                pRm.Value = rmVal;
                                pFrm.Value = frmVal;
                                pTrm.Value = trmVal;
                                cmd.ExecuteNonQuery();
                            }
                        }

                        if (deferredTypeLinks.Count > 0)
                        {
                            using var updTypeCmd = conn.CreateCommand();
                            updTypeCmd.Transaction = tx;
                            updTypeCmd.CommandText = "UPDATE elements SET type_row_id = $tr WHERE row_id = $rid;";
                            var pTr = updTypeCmd.Parameters.Add("$tr", SqliteType.Integer);
                            var pRid = updTypeCmd.Parameters.Add("$rid", SqliteType.Integer);
                            updTypeCmd.Prepare();

                            foreach (var (rowId, typeUid) in deferredTypeLinks)
                            {
                                if (TryResolveHostElementRowId(typeUid, elementUidToRowId, lookupElRowCmd, pFindElU, out long tr))
                                {
                                    pTr.Value = tr;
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

                            foreach (var (rowId, levelUid) in deferredLevelLinks)
                            {
                                if (levelUidToRowId.TryGetValue(levelUid, out long lr))
                                {
                                    pLr.Value = lr;
                                    pRid.Value = rowId;
                                    updLvlCmd.ExecuteNonQuery();
                                }
                            }
                        }

                        // Prune removed host levels
                        ExecuteNonQuery(conn, tx, "DELETE FROM levels WHERE link_row_id = 0 AND unique_id NOT IN (SELECT u FROM _seen_levels_delta);");

                        // Bump revision & update freshness metadata
                        long currentRev = ReadMetaLong(conn, tx, "db_revision");
                        dbRevision = currentRev + 1;
                        UpsertMeta(conn, tx, "synced_at_utc", syncedAtUtc);
                        UpsertMeta(conn, tx, "db_revision", dbRevision.ToString(CultureInfo.InvariantCulture));
                        if (pluginResult.ActiveViewId.HasValue)
                            UpsertMeta(conn, tx, "active_view_id", pluginResult.ActiveViewId.Value.ToString(CultureInfo.InvariantCulture));
                        if (!string.IsNullOrEmpty(pluginResult.ActiveViewName))
                            UpsertMeta(conn, tx, "active_view_name", pluginResult.ActiveViewName!);
                        WriteFreshnessMeta(conn, tx, pluginResult);

                        tx.Commit();
                        counts = ReadTableCounts(conn);
                    }

                    _lastSyncedDocKey = pluginResult.DocKey;
                    sw.Stop();

                    return new SyncDbResult
                    {
                        Success = true,
                        SyncMode = "delta",
                        DeltaUpdatedElements = deltaUpdatedElements,
                        DeltaDeletedElements = deltaDeletedElements,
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
                        LevelCount = counts.Levels,
                        TypeCount = counts.Types,
                        ElementCount = counts.Elements,
                        LookupCount = counts.Lookups,
                        ParamDefCount = counts.ParamDefs,
                        ParameterCount = counts.Parameters,
                        LinkCount = counts.Links,
                        ViewCount = counts.Views,
                        SheetCount = counts.Sheets,
                        ViewportCount = counts.Viewports,
                        ScheduleInstanceCount = counts.ScheduleInstances,
                        GeometryCount = counts.Geometries,
                        SpatialElementCount = counts.SpatialElements,
                        RelationCount = counts.Relations,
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
                    ErrorCode = "SYNC_DB_DELTA_IMPORT_FAILED",
                    ErrorMessage = ex.Message
                };
            }
            finally
            {
                if (deleteDumpFile && !string.IsNullOrWhiteSpace(pluginResult.DumpFilePath))
                {
                    TryDeleteFile(pluginResult.DumpFilePath);
                }
            }
        }

        private static bool TryResolveHostElementRowId(
            string uniqueId,
            Dictionary<string, long> cache,
            SqliteCommand lookupCmd,
            SqliteParameter pUid,
            out long rowId)
        {
            if (cache.TryGetValue(uniqueId, out rowId))
            {
                return true;
            }

            pUid.Value = uniqueId;
            object? scalar = lookupCmd.ExecuteScalar();
            if (scalar != null && scalar != DBNull.Value)
            {
                rowId = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
                cache[uniqueId] = rowId;
                return true;
            }

            rowId = 0;
            return false;
        }

        private static object ResolveOptionalHostRowId(
            string? uniqueId,
            Dictionary<string, long> cache,
            SqliteCommand lookupCmd,
            SqliteParameter pUid)
        {
            if (string.IsNullOrEmpty(uniqueId)) return DBNull.Value;
            return TryResolveHostElementRowId(uniqueId!, cache, lookupCmd, pUid, out long rowId)
                ? (object)rowId
                : DBNull.Value;
        }

        private static Dictionary<string, string> ReadAllMeta(SqliteConnection conn)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM meta;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result[reader.GetString(0)] = reader.GetString(1);
            }
            return result;
        }

        private readonly struct TableCounts
        {
            public int Levels { get; init; }
            public int Types { get; init; }
            public int Elements { get; init; }
            public int Lookups { get; init; }
            public int ParamDefs { get; init; }
            public int Parameters { get; init; }
            public int Links { get; init; }
            public int Views { get; init; }
            public int Sheets { get; init; }
            public int Viewports { get; init; }
            public int ScheduleInstances { get; init; }
            public int Geometries { get; init; }
            public int SpatialElements { get; init; }
            public int Relations { get; init; }
        }

        private static TableCounts ReadTableCounts(SqliteConnection conn)
        {
            return new TableCounts
            {
                Levels = QueryScalarInt(conn, "SELECT COUNT(*) FROM levels;"),
                Types = QueryScalarInt(conn, "SELECT COUNT(*) FROM elements WHERE is_type = 1;"),
                Elements = QueryScalarInt(conn, "SELECT COUNT(*) FROM elements WHERE is_type = 0;"),
                Lookups = QueryScalarInt(conn, "SELECT COUNT(*) FROM lookup_elements;"),
                ParamDefs = QueryScalarInt(conn, "SELECT COUNT(*) FROM param_defs;"),
                Parameters = QueryScalarInt(conn, "SELECT COUNT(*) FROM parameters;"),
                Links = QueryScalarInt(conn, "SELECT COUNT(*) FROM links;"),
                Views = QueryScalarInt(conn, "SELECT COUNT(*) FROM views;"),
                Sheets = QueryScalarInt(conn, "SELECT COUNT(*) FROM sheets;"),
                Viewports = QueryScalarInt(conn, "SELECT COUNT(*) FROM viewports;"),
                ScheduleInstances = QueryScalarInt(conn, "SELECT COUNT(*) FROM schedule_instances;"),
                Geometries = QueryScalarInt(conn, "SELECT COUNT(*) FROM geometry;"),
                SpatialElements = QueryScalarInt(conn, "SELECT COUNT(*) FROM spatial_elements;"),
                Relations = QueryScalarInt(conn, "SELECT COUNT(*) FROM element_relations;")
            };
        }

        private static int QueryScalarInt(SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            object? val = cmd.ExecuteScalar();
            return val != null && val != DBNull.Value ? Convert.ToInt32(val, CultureInfo.InvariantCulture) : 0;
        }

        public static readonly TimeSpan DefaultDbMaxAge = TimeSpan.FromDays(7);
        public const int DefaultMaxDbCount = 10;
        public const long DefaultMaxTotalBytes = 1024L * 1024L * 1024L; // 1 GB
        private static readonly TimeSpan DefaultCleanupInterval = TimeSpan.FromHours(1);
        private static readonly TimeSpan OrphanDumpMaxAge = TimeSpan.FromHours(1);

        private readonly object _cleanupLock = new();
        private DateTime _lastCleanupUtc = DateTime.MinValue;

        /// <summary>
        /// Runs <see cref="CleanupStaleDatabases"/> at most once per hour (or on first call).
        /// Safe to invoke at CLI startup and after sync_db.
        /// </summary>
        public int TryCleanupIfDue(string? protectedDocKey = null, DateTime? utcNow = null)
        {
            DateTime now = utcNow ?? DateTime.UtcNow;
            lock (_cleanupLock)
            {
                if (_lastCleanupUtc != DateTime.MinValue && (now - _lastCleanupUtc) < DefaultCleanupInterval)
                {
                    return 0;
                }
                _lastCleanupUtc = now;
            }

            return CleanupStaleDatabases(
                DefaultDbMaxAge,
                DefaultMaxDbCount,
                DefaultMaxTotalBytes,
                protectedDocKey,
                now);
        }

        /// <summary>
        /// Prunes old per-document SQLite cache directories strictly inside <see cref="_rootDirectory"/>
        /// by age (default 7 days), count (default 10), and total size (default 1 GB), plus orphaned
        /// NDJSON dump files older than 1 hour. Never removes <paramref name="protectedDocKey"/> or the
        /// most recently synced document.
        /// </summary>
        public int CleanupStaleDatabases(
            TimeSpan? maxAge = null,
            int? maxCount = null,
            long? maxTotalBytes = null,
            string? protectedDocKey = null,
            DateTime? utcNow = null,
            string? dumpsDirectory = null)
        {
            DateTime now = utcNow ?? DateTime.UtcNow;
            TimeSpan ageLimit = maxAge ?? DefaultDbMaxAge;
            int countLimit = maxCount ?? DefaultMaxDbCount;
            long sizeLimit = maxTotalBytes ?? DefaultMaxTotalBytes;

            string? activeKey = !string.IsNullOrWhiteSpace(protectedDocKey) ? protectedDocKey : LastSyncedDocKey;
            string? protectedFolderName = !string.IsNullOrWhiteSpace(activeKey) ? SanitizePathSegment(activeKey!) : null;

            int removed = 0;

            try
            {
                if (Directory.Exists(_rootDirectory))
                {
                    var entries = new List<(string Path, string Name, DateTime LastWriteUtc, long Bytes, bool IsProtected)>();
                    foreach (string dir in Directory.GetDirectories(_rootDirectory))
                    {
                        string name = Path.GetFileName(dir);
                        bool isProtected = protectedFolderName != null &&
                                           string.Equals(name, protectedFolderName, StringComparison.OrdinalIgnoreCase);

                        DateTime lastWrite = Directory.GetLastWriteTimeUtc(dir);
                        long bytes = 0;
                        try
                        {
                            foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                            {
                                var fi = new FileInfo(file);
                                bytes += fi.Length;
                                if (fi.LastWriteTimeUtc > lastWrite)
                                {
                                    lastWrite = fi.LastWriteTimeUtc;
                                }
                            }
                        }
                        catch
                        {
                            // Best-effort size/timestamp scan
                        }

                        entries.Add((dir, name, lastWrite, bytes, isProtected));
                    }

                    // Newest first so eviction always removes oldest directories first
                    entries.Sort((a, b) => b.LastWriteUtc.CompareTo(a.LastWriteUtc));

                    var kept = new List<(string Path, string Name, DateTime LastWriteUtc, long Bytes, bool IsProtected)>(entries.Count);
                    foreach (var entry in entries)
                    {
                        if (!entry.IsProtected && (now - entry.LastWriteUtc) > ageLimit)
                        {
                            if (TryDeleteDirectory(entry.Path))
                            {
                                removed++;
                                continue;
                            }
                        }
                        kept.Add(entry);
                    }

                    long runningBytes = 0;
                    for (int i = 0; i < kept.Count; i++)
                    {
                        runningBytes += kept[i].Bytes;
                    }

                    int remainingCount = kept.Count;
                    for (int i = kept.Count - 1; i >= 0 && (remainingCount > countLimit || runningBytes > sizeLimit); i--)
                    {
                        var candidate = kept[i];
                        if (candidate.IsProtected) continue;

                        if (TryDeleteDirectory(candidate.Path))
                        {
                            removed++;
                            remainingCount--;
                            runningBytes -= candidate.Bytes;
                        }
                    }
                }
            }
            catch
            {
                // Best-effort cleanup; never fail MCP operations
            }

            // Clean up orphaned NDJSON dump files older than 1 hour (e.g. after a crash mid-sync)
            try
            {
                string dumpDir = !string.IsNullOrWhiteSpace(dumpsDirectory)
                    ? dumpsDirectory!
                    : Path.Combine(Path.GetTempPath(), "RevitMCP", "db-dumps");

                if (Directory.Exists(dumpDir))
                {
                    foreach (string file in Directory.GetFiles(dumpDir, "sync_*.ndjson"))
                    {
                        try
                        {
                            if ((now - File.GetLastWriteTimeUtc(file)) > OrphanDumpMaxAge)
                            {
                                File.Delete(file);
                                removed++;
                            }
                        }
                        catch
                        {
                            // File may be in use by an active sync
                        }
                    }
                }
            }
            catch
            {
                // Best-effort
            }

            return removed;
        }

        private static bool TryDeleteDirectory(string path)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
