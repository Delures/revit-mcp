using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;
using SQLitePCL;

namespace RevitMCP.Cli.Database
{
    public partial class ModelDbStore
    {
        private static readonly HashSet<string> AllowedStagingTables = new(StringComparer.OrdinalIgnoreCase)
        {
            "staged_param_updates",
            "staged_type_changes",
            "staged_deletes"
        };

        private static string ToSqliteFileUri(string path, bool readOnly)
        {
            string fullPath = Path.GetFullPath(path).Replace('\\', '/');
            string encoded = Uri.EscapeDataString(fullPath)
                .Replace("%2F", "/")
                .Replace("%3A", ":");
            return readOnly ? $"file:/{encoded.TrimStart('/')}?mode=ro" : $"file:/{encoded.TrimStart('/')}";
        }

        private static void AttachStagingReadOnly(SqliteConnection conn, string stagingPath)
        {
            string escaped = stagingPath.Replace("'", "''");
            ExecuteNonQuery(conn, null, $"ATTACH DATABASE '{escaped}' AS staging;");
            ExecuteNonQuery(conn, null, @"
                CREATE TEMP VIEW IF NOT EXISTS v_staged_diff AS
                SELECT
                    s.change_id,
                    s.status,
                    s.error_code,
                    s.error_message,
                    s.target_unique_id,
                    e.element_id,
                    e.is_type,
                    e.category,
                    e.family_name,
                    e.type_name,
                    s.param_id,
                    d.name AS param_name,
                    d.storage_type,
                    d.unit_symbol,
                    p.value_text AS old_value_text,
                    p.value_num AS old_value_num,
                    p.value_element_id AS old_element_id,
                    s.new_value_text,
                    s.new_value_num,
                    s.new_element_id,
                    s.new_element_unique_id,
                    s.value_mode,
                    s.note
                FROM staging.staged_param_updates s
                LEFT JOIN main.elements e ON e.link_row_id = 0 AND e.unique_id = s.target_unique_id
                LEFT JOIN main.param_defs d ON d.param_id = s.param_id
                LEFT JOIN main.parameters p ON p.element_row_id = e.row_id AND p.param_id = s.param_id;");
        }

        private static void EnsureStagingSchema(SqliteConnection conn)
        {
            ExecuteNonQuery(conn, null, "PRAGMA journal_mode = WAL;");
            ExecuteNonQuery(conn, null, "PRAGMA synchronous = NORMAL;");

            ExecuteNonQuery(conn, null, @"
                CREATE TABLE IF NOT EXISTS staged_param_updates (
                    change_id             INTEGER PRIMARY KEY AUTOINCREMENT,
                    target_unique_id      TEXT NOT NULL,
                    param_id              INTEGER NOT NULL,
                    new_value_text        TEXT,
                    new_value_num         REAL,
                    new_element_id        INTEGER,
                    new_element_unique_id TEXT,
                    value_mode            TEXT NOT NULL DEFAULT 'auto',
                    note                  TEXT,
                    status                TEXT NOT NULL DEFAULT 'pending',
                    error_code            TEXT,
                    error_message         TEXT
                );

                CREATE INDEX IF NOT EXISTS idx_staged_params_status ON staged_param_updates(status);
                CREATE UNIQUE INDEX IF NOT EXISTS ux_staged_params_pending
                    ON staged_param_updates(target_unique_id, param_id)
                    WHERE status = 'pending';

                CREATE TABLE IF NOT EXISTS staged_type_changes (
                    change_id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    target_unique_id   TEXT NOT NULL,
                    new_type_unique_id TEXT NOT NULL,
                    status             TEXT NOT NULL DEFAULT 'pending',
                    error_code         TEXT,
                    error_message      TEXT
                );

                CREATE UNIQUE INDEX IF NOT EXISTS ux_staged_types_pending
                    ON staged_type_changes(target_unique_id)
                    WHERE status = 'pending';

                CREATE TABLE IF NOT EXISTS staged_deletes (
                    change_id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    target_unique_id  TEXT NOT NULL,
                    status            TEXT NOT NULL DEFAULT 'pending',
                    error_code        TEXT,
                    error_message     TEXT
                );

                CREATE UNIQUE INDEX IF NOT EXISTS ux_staged_deletes_pending
                    ON staged_deletes(target_unique_id)
                    WHERE status = 'pending';
            ");
        }

        private static int StageSqlAuthorizer(object userData, int actionCode, string param0, string param1, string dbName, string triggerName)
        {
            switch (actionCode)
            {
                case raw.SQLITE_SELECT:
                case raw.SQLITE_READ:
                case raw.SQLITE_FUNCTION:
                case raw.SQLITE_TRANSACTION:
                    return raw.SQLITE_OK;

                case raw.SQLITE_INSERT:
                case raw.SQLITE_UPDATE:
                case raw.SQLITE_DELETE:
                    if (string.Equals(dbName, "main", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(param0) &&
                        AllowedStagingTables.Contains(param0))
                    {
                        return raw.SQLITE_OK;
                    }
                    return raw.SQLITE_DENY;

                default:
                    return raw.SQLITE_DENY;
            }
        }

        public StageSqlResult StageSql(StageSqlRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Sql))
            {
                return new StageSqlResult
                {
                    Success = false,
                    ErrorCode = "INVALID_SQL",
                    ErrorMessage = "sql parameter is required."
                };
            }

            string? docKey = !string.IsNullOrWhiteSpace(request.DocKey)
                ? request.DocKey!.Trim()
                : LastSyncedDocKey;

            if (string.IsNullOrWhiteSpace(docKey))
            {
                return new StageSqlResult
                {
                    Success = false,
                    ErrorCode = "DB_NOT_SYNCED",
                    ErrorMessage = "No synced model database found in this session. Call sync_db first."
                };
            }

            string modelDbPath = GetModelDbPath(docKey);
            if (!File.Exists(modelDbPath))
            {
                return new StageSqlResult
                {
                    Success = false,
                    DocKey = docKey,
                    ErrorCode = "DB_NOT_FOUND",
                    ErrorMessage = $"Model database for docKey '{docKey}' does not exist. Call sync_db first."
                };
            }

            string stagingDbPath = GetStagingDbPath(docKey);
            var sw = Stopwatch.StartNew();

            try
            {
                lock (_syncLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(stagingDbPath)!);

                    var connString = new SqliteConnectionStringBuilder
                    {
                        DataSource = ToSqliteFileUri(stagingDbPath, readOnly: false),
                        Mode = SqliteOpenMode.ReadWriteCreate,
                        Pooling = false
                    }.ToString();

                    using var conn = new SqliteConnection(connString);
                    conn.Open();
                    EnsureStagingSchema(conn);

                    string modelUri = ToSqliteFileUri(modelDbPath, readOnly: true).Replace("'", "''");
                    ExecuteNonQuery(conn, null, $"ATTACH DATABASE '{modelUri}' AS model;");

                    int affectedRows = 0;

                    using (var tx = conn.BeginTransaction())
                    {
                        raw.sqlite3_set_authorizer(conn.Handle, StageSqlAuthorizer, null);
                        try
                        {
                            using var cmd = conn.CreateCommand();
                            cmd.Transaction = tx;
                            cmd.CommandText = request.Sql;
                            cmd.CommandTimeout = QueryTimeoutSeconds;
                            affectedRows = cmd.ExecuteNonQuery();
                        }
                        finally
                        {
                            raw.sqlite3_set_authorizer(conn.Handle, (strdelegate_authorizer?)null, null);
                        }

                        tx.Commit();
                    }

                    StagedQueueCounts pending = ReadPendingCounts(conn, null);
                    sw.Stop();

                    return new StageSqlResult
                    {
                        Success = true,
                        DocKey = docKey,
                        AffectedRows = affectedRows,
                        Pending = pending,
                        DurationMs = sw.ElapsedMilliseconds
                    };
                }
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_AUTH || ex.Message.IndexOf("not authorized", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return new StageSqlResult
                {
                    Success = false,
                    DocKey = docKey,
                    ErrorCode = "STAGE_SQL_NOT_AUTHORIZED",
                    ErrorMessage = $"Operation blocked by staging authorizer (only SELECT on model.* and INSERT/UPDATE/DELETE on staged_* are permitted): {ex.Message}"
                };
            }
            catch (SqliteException ex)
            {
                return new StageSqlResult
                {
                    Success = false,
                    DocKey = docKey,
                    ErrorCode = "STAGE_SQL_ERROR",
                    ErrorMessage = ex.Message
                };
            }
            catch (Exception ex)
            {
                return new StageSqlResult
                {
                    Success = false,
                    DocKey = docKey,
                    ErrorCode = "STAGE_SQL_ERROR",
                    ErrorMessage = ex.Message
                };
            }
        }

        public bool TryBuildPendingChangesPackage(
            ApplyChangesRequest request,
            out ApplyChangesPluginRequest? pluginRequest,
            out string? resolvedDocKey,
            out List<StagedChangeOutcome> preRejectedOutcomes,
            out string? errorCode,
            out string? errorMessage)
        {
            pluginRequest = null;
            preRejectedOutcomes = new List<StagedChangeOutcome>();
            errorCode = null;
            errorMessage = null;

            resolvedDocKey = !string.IsNullOrWhiteSpace(request.DocKey)
                ? request.DocKey!.Trim()
                : LastSyncedDocKey;

            if (string.IsNullOrWhiteSpace(resolvedDocKey))
            {
                errorCode = "DB_NOT_SYNCED";
                errorMessage = "No synced model database found in this session. Call sync_db first.";
                return false;
            }

            string modelDbPath = GetModelDbPath(resolvedDocKey);
            if (!File.Exists(modelDbPath))
            {
                errorCode = "DB_NOT_FOUND";
                errorMessage = $"Model database for docKey '{resolvedDocKey}' does not exist. Call sync_db first.";
                return false;
            }

            string stagingDbPath = GetStagingDbPath(resolvedDocKey);
            if (!File.Exists(stagingDbPath))
            {
                pluginRequest = new ApplyChangesPluginRequest
                {
                    ActionSummary = request.ActionSummary,
                    ExpectedDocKey = resolvedDocKey,
                    TransactionName = request.TransactionName,
                    ErrorPolicy = NormalizeErrorPolicy(request.ErrorPolicy),
                    DryRun = request.DryRun,
                    ChunkSize = ClampChunkSize(request.ChunkSize),
                    OnlyEmpty = request.OnlyEmpty
                };
                return true;
            }

            lock (_syncLock)
            {
                var connString = new SqliteConnectionStringBuilder
                {
                    DataSource = ToSqliteFileUri(stagingDbPath, readOnly: false),
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                }.ToString();

                using var conn = new SqliteConnection(connString);
                conn.Open();
                EnsureStagingSchema(conn);

                string modelUri = ToSqliteFileUri(modelDbPath, readOnly: true).Replace("'", "''");
                ExecuteNonQuery(conn, null, $"ATTACH DATABASE '{modelUri}' AS model;");

                var pkg = new ApplyChangesPluginRequest
                {
                    ActionSummary = request.ActionSummary,
                    ExpectedDocKey = resolvedDocKey,
                    TransactionName = request.TransactionName,
                    ErrorPolicy = NormalizeErrorPolicy(request.ErrorPolicy),
                    DryRun = request.DryRun,
                    ChunkSize = ClampChunkSize(request.ChunkSize),
                    OnlyEmpty = request.OnlyEmpty
                };

                // Helper set of unique_ids that exist ONLY in linked models (link_row_id > 0) and not in host (link_row_id = 0)
                var linkedOnlyUniqueIds = new HashSet<string>(StringComparer.Ordinal);
                using (var lnkCmd = conn.CreateCommand())
                {
                    lnkCmd.CommandText = @"
                        SELECT DISTINCT e.unique_id
                        FROM model.elements e
                        WHERE e.link_row_id > 0
                          AND NOT EXISTS (
                              SELECT 1 FROM model.elements h
                              WHERE h.link_row_id = 0 AND h.unique_id = e.unique_id
                          );";
                    using var r = lnkCmd.ExecuteReader();
                    while (r.Read())
                    {
                        if (!r.IsDBNull(0)) linkedOnlyUniqueIds.Add(r.GetString(0));
                    }
                }

                // 1. Deletes (collect target_unique_ids first so param updates on deleted elements can be skipped)
                var deletedTargets = new HashSet<string>(StringComparer.Ordinal);
                using (var delCmd = conn.CreateCommand())
                {
                    delCmd.CommandText = "SELECT change_id, target_unique_id FROM staged_deletes WHERE status = 'pending' ORDER BY change_id;";
                    using var r = delCmd.ExecuteReader();
                    while (r.Read())
                    {
                        long cid = r.GetInt64(0);
                        string uid = r.GetString(1);
                        if (linkedOnlyUniqueIds.Contains(uid))
                        {
                            preRejectedOutcomes.Add(new StagedChangeOutcome
                            {
                                Queue = "delete",
                                ChangeId = cid,
                                TargetUniqueId = uid,
                                Status = "failed",
                                ErrorCode = "linked_element_readonly",
                                ErrorMessage = "Linked model elements (link_row_id > 0) are strictly read-only and cannot be deleted."
                            });
                            continue;
                        }

                        deletedTargets.Add(uid);
                        pkg.Deletes.Add(new StagedDeleteItem { ChangeId = cid, TargetUniqueId = uid });
                    }
                }

                // 2. Type changes
                using (var tcCmd = conn.CreateCommand())
                {
                    tcCmd.CommandText = "SELECT change_id, target_unique_id, new_type_unique_id FROM staged_type_changes WHERE status = 'pending' ORDER BY change_id;";
                    using var r = tcCmd.ExecuteReader();
                    while (r.Read())
                    {
                        long cid = r.GetInt64(0);
                        string uid = r.GetString(1);
                        string newTypeUid = r.GetString(2);

                        if (linkedOnlyUniqueIds.Contains(uid))
                        {
                            preRejectedOutcomes.Add(new StagedChangeOutcome
                            {
                                Queue = "type",
                                ChangeId = cid,
                                TargetUniqueId = uid,
                                Status = "failed",
                                ErrorCode = "linked_element_readonly",
                                ErrorMessage = "Linked model elements (link_row_id > 0) are strictly read-only."
                            });
                            continue;
                        }

                        if (deletedTargets.Contains(uid))
                        {
                            preRejectedOutcomes.Add(new StagedChangeOutcome
                            {
                                Queue = "type",
                                ChangeId = cid,
                                TargetUniqueId = uid,
                                Status = "skipped",
                                ErrorCode = "target_scheduled_for_delete",
                                ErrorMessage = "Skipped type change because target element is queued in staged_deletes."
                            });
                            continue;
                        }

                        pkg.TypeChanges.Add(new StagedTypeChangeItem
                        {
                            ChangeId = cid,
                            TargetUniqueId = uid,
                            NewTypeUniqueId = newTypeUid
                        });
                    }
                }

                // 3. Param updates (enriched with model.param_defs metadata)
                using (var puCmd = conn.CreateCommand())
                {
                    puCmd.CommandText = @"
                        SELECT
                            s.change_id,
                            s.target_unique_id,
                            s.param_id,
                            d.name,
                            d.guid,
                            d.built_in_param,
                            d.storage_type,
                            d.unit_type_id,
                            s.new_value_text,
                            s.new_value_num,
                            s.new_element_id,
                            s.new_element_unique_id,
                            s.value_mode
                        FROM staged_param_updates s
                        LEFT JOIN model.param_defs d ON d.param_id = s.param_id
                        WHERE s.status = 'pending'
                        ORDER BY s.change_id;";
                    using var r = puCmd.ExecuteReader();
                    while (r.Read())
                    {
                        long cid = r.GetInt64(0);
                        string uid = r.GetString(1);
                        long pid = r.GetInt64(2);

                        if (linkedOnlyUniqueIds.Contains(uid))
                        {
                            preRejectedOutcomes.Add(new StagedChangeOutcome
                            {
                                Queue = "param",
                                ChangeId = cid,
                                TargetUniqueId = uid,
                                ParamId = pid,
                                Status = "failed",
                                ErrorCode = "linked_element_readonly",
                                ErrorMessage = "Linked model elements (link_row_id > 0) are strictly read-only."
                            });
                            continue;
                        }

                        if (deletedTargets.Contains(uid))
                        {
                            preRejectedOutcomes.Add(new StagedChangeOutcome
                            {
                                Queue = "param",
                                ChangeId = cid,
                                TargetUniqueId = uid,
                                ParamId = pid,
                                Status = "skipped",
                                ErrorCode = "target_scheduled_for_delete",
                                ErrorMessage = "Skipped parameter update because target element is queued in staged_deletes."
                            });
                            continue;
                        }

                        pkg.ParamUpdates.Add(new StagedParamUpdateItem
                        {
                            ChangeId = cid,
                            TargetUniqueId = uid,
                            ParamId = pid,
                            ParamName = r.IsDBNull(3) ? null : r.GetString(3),
                            ParamGuid = r.IsDBNull(4) ? null : r.GetString(4),
                            BuiltInParam = r.IsDBNull(5) ? null : r.GetString(5),
                            StorageType = r.IsDBNull(6) ? null : r.GetString(6),
                            UnitTypeId = r.IsDBNull(7) ? null : r.GetString(7),
                            NewValueText = r.IsDBNull(8) ? null : r.GetString(8),
                            NewValueNum = r.IsDBNull(9) ? (double?)null : r.GetDouble(9),
                            NewElementId = r.IsDBNull(10) ? (long?)null : r.GetInt64(10),
                            NewElementUniqueId = r.IsDBNull(11) ? null : r.GetString(11),
                            ValueMode = r.IsDBNull(12) ? "auto" : r.GetString(12)
                        });
                    }
                }

                pluginRequest = pkg;
                return true;
            }
        }

        public ApplyChangesResult CommitApplyResults(
            string docKey,
            ApplyChangesRequest request,
            ApplyChangesPluginResult pluginResult,
            List<StagedChangeOutcome> preRejectedOutcomes)
        {
            var allOutcomes = new List<StagedChangeOutcome>(preRejectedOutcomes.Count + (pluginResult.Outcomes?.Count ?? 0));
            allOutcomes.AddRange(preRejectedOutcomes);
            if (pluginResult.Outcomes != null)
            {
                allOutcomes.AddRange(pluginResult.Outcomes);
            }

            var summary = pluginResult.Summary ?? new ApplyChangesSummary();
            foreach (var pre in preRejectedOutcomes)
            {
                if (string.Equals(pre.ErrorCode, "linked_element_readonly", StringComparison.Ordinal))
                {
                    summary.SkippedLinked++;
                    summary.Failed++;
                }
            }

            string finalStatus = pluginResult.Status ?? (pluginResult.Success ? "ok" : "error");
            if (finalStatus == "ok" && summary.Failed > 0)
            {
                finalStatus = "partial";
            }

            long dbRevision = 0;
            StagedQueueCounts remainingPending = new StagedQueueCounts();

            string stagingDbPath = GetStagingDbPath(docKey);
            string modelDbPath = GetModelDbPath(docKey);

            lock (_syncLock)
            {
                bool shouldPersistChanges = !request.DryRun &&
                                            !string.Equals(finalStatus, "rolled_back", StringComparison.OrdinalIgnoreCase) &&
                                            !string.Equals(finalStatus, "error", StringComparison.OrdinalIgnoreCase);

                // 1. Update staging.db statuses (only if NOT dry_run and NOT rolled_back/fatal error)
                if (File.Exists(stagingDbPath))
                {
                    var stgConnStr = new SqliteConnectionStringBuilder
                    {
                        DataSource = stagingDbPath,
                        Mode = SqliteOpenMode.ReadWriteCreate,
                        Pooling = false
                    }.ToString();

                    using var stgConn = new SqliteConnection(stgConnStr);
                    stgConn.Open();
                    EnsureStagingSchema(stgConn);

                    if (shouldPersistChanges)
                    {
                        using var tx = stgConn.BeginTransaction();

                        using var updParamCmd = CreateOutcomeUpdateCmd(stgConn, tx, "staged_param_updates");
                        using var updTypeCmd = CreateOutcomeUpdateCmd(stgConn, tx, "staged_type_changes");
                        using var updDelCmd = CreateOutcomeUpdateCmd(stgConn, tx, "staged_deletes");

                        foreach (var o in allOutcomes)
                        {
                            SqliteCommand cmd = o.Queue switch
                            {
                                "type" => updTypeCmd,
                                "delete" => updDelCmd,
                                _ => updParamCmd
                            };
                            cmd.Parameters["$st"].Value = o.Status;
                            cmd.Parameters["$ec"].Value = (object?)o.ErrorCode ?? DBNull.Value;
                            cmd.Parameters["$em"].Value = (object?)o.ErrorMessage ?? DBNull.Value;
                            cmd.Parameters["$id"].Value = o.ChangeId;
                            cmd.ExecuteNonQuery();
                        }

                        if (request.ClearApplied)
                        {
                            ExecuteNonQuery(stgConn, tx, "DELETE FROM staged_param_updates WHERE status = 'applied';");
                            ExecuteNonQuery(stgConn, tx, "DELETE FROM staged_type_changes WHERE status = 'applied';");
                            ExecuteNonQuery(stgConn, tx, "DELETE FROM staged_deletes WHERE status = 'applied';");
                        }

                        tx.Commit();
                    }

                    remainingPending = ReadPendingCounts(stgConn, null);
                }

                // 2. Incrementally sync applied changes into model.db
                if (File.Exists(modelDbPath))
                {
                    var mdlConnStr = new SqliteConnectionStringBuilder
                    {
                        DataSource = modelDbPath,
                        Mode = SqliteOpenMode.ReadWrite,
                        Pooling = false
                    }.ToString();

                    using var mdlConn = new SqliteConnection(mdlConnStr);
                    mdlConn.Open();
                    ExecuteNonQuery(mdlConn, null, "PRAGMA foreign_keys = ON;");

                    bool hasModelUpdates = shouldPersistChanges &&
                        ((pluginResult.UpdatedTypes != null && pluginResult.UpdatedTypes.Count > 0) ||
                         (pluginResult.UpdatedParams != null && pluginResult.UpdatedParams.Count > 0) ||
                         (pluginResult.DeletedUniqueIds != null && pluginResult.DeletedUniqueIds.Count > 0));

                    if (hasModelUpdates)
                    {
                        using var tx = mdlConn.BeginTransaction();

                        if (pluginResult.UpdatedTypes != null && pluginResult.UpdatedTypes.Count > 0)
                        {
                            using var cmd = mdlConn.CreateCommand();
                            cmd.Transaction = tx;
                            cmd.CommandText = @"
                                UPDATE elements
                                SET type_row_id = (SELECT row_id FROM elements WHERE link_row_id = 0 AND unique_id = $newTypeUid),
                                    family_name = COALESCE($fam, family_name),
                                    type_name   = COALESCE($tn, type_name)
                                WHERE link_row_id = 0 AND unique_id = $uid;";
                            var pNewType = cmd.Parameters.Add("$newTypeUid", SqliteType.Text);
                            var pFam = cmd.Parameters.Add("$fam", SqliteType.Text);
                            var pTn = cmd.Parameters.Add("$tn", SqliteType.Text);
                            var pUid = cmd.Parameters.Add("$uid", SqliteType.Text);
                            cmd.Prepare();

                            foreach (var ut in pluginResult.UpdatedTypes)
                            {
                                pNewType.Value = ut.NewTypeUniqueId;
                                pFam.Value = (object?)ut.FamilyName ?? DBNull.Value;
                                pTn.Value = (object?)ut.TypeName ?? DBNull.Value;
                                pUid.Value = ut.TargetUniqueId;
                                cmd.ExecuteNonQuery();
                            }
                        }

                        if (pluginResult.UpdatedParams != null && pluginResult.UpdatedParams.Count > 0)
                        {
                            using var cmd = mdlConn.CreateCommand();
                            cmd.Transaction = tx;
                            cmd.CommandText = @"
                                INSERT OR REPLACE INTO parameters (element_row_id, param_id, value_text, value_num, value_element_id, is_readonly)
                                SELECT row_id, $pid, $vt, $vn, $ve, $ro
                                FROM elements
                                WHERE link_row_id = 0 AND unique_id = $uid;";
                            var pPid = cmd.Parameters.Add("$pid", SqliteType.Integer);
                            var pVt = cmd.Parameters.Add("$vt", SqliteType.Text);
                            var pVn = cmd.Parameters.Add("$vn", SqliteType.Real);
                            var pVe = cmd.Parameters.Add("$ve", SqliteType.Integer);
                            var pRo = cmd.Parameters.Add("$ro", SqliteType.Integer);
                            var pUid = cmd.Parameters.Add("$uid", SqliteType.Text);
                            cmd.Prepare();

                            foreach (var up in pluginResult.UpdatedParams)
                            {
                                pPid.Value = up.ParamId;
                                pVt.Value = (object?)up.ValueText ?? DBNull.Value;
                                pVn.Value = up.ValueNum.HasValue ? (object)up.ValueNum.Value : DBNull.Value;
                                pVe.Value = up.ValueElementId.HasValue ? (object)up.ValueElementId.Value : DBNull.Value;
                                pRo.Value = up.IsReadOnly ? 1 : 0;
                                pUid.Value = up.TargetUniqueId;
                                cmd.ExecuteNonQuery();
                            }
                        }

                        if (pluginResult.DeletedUniqueIds != null && pluginResult.DeletedUniqueIds.Count > 0)
                        {
                            using var cmd = mdlConn.CreateCommand();
                            cmd.Transaction = tx;
                            cmd.CommandText = "DELETE FROM elements WHERE link_row_id = 0 AND unique_id = $uid;";
                            var pUid = cmd.Parameters.Add("$uid", SqliteType.Text);
                            cmd.Prepare();

                            foreach (string delUid in pluginResult.DeletedUniqueIds)
                            {
                                pUid.Value = delUid;
                                cmd.ExecuteNonQuery();
                            }
                        }

                        dbRevision = ReadMetaLong(mdlConn, tx, "db_revision") + 1;
                        UpsertMeta(mdlConn, tx, "db_revision", dbRevision.ToString(CultureInfo.InvariantCulture));
                        tx.Commit();
                    }
                    else
                    {
                        dbRevision = ReadMetaLong(mdlConn, null, "db_revision");
                    }
                }
            }

            // Group errors by error_code (up to 5 samples per group)
            var errorGroups = allOutcomes
                .Where(o => string.Equals(o.Status, "failed", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(o.ErrorCode))
                .GroupBy(o => o.ErrorCode!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new ApplyChangeErrorGroup
                {
                    ErrorCode = g.Key,
                    Count = g.Count(),
                    Samples = g.Take(5).Select(o => new ApplyChangeErrorSample
                    {
                        ChangeId = o.ChangeId,
                        Queue = o.Queue,
                        TargetUniqueId = o.TargetUniqueId,
                        ParamId = o.ParamId,
                        Message = o.ErrorMessage
                    }).ToList()
                })
                .ToList();

            return new ApplyChangesResult
            {
                Success = pluginResult.Success && finalStatus != "error",
                Status = finalStatus,
                ErrorCode = pluginResult.ErrorCode,
                ErrorMessage = pluginResult.ErrorMessage,
                DocKey = docKey,
                DryRun = request.DryRun,
                DbRevision = dbRevision,
                DurationMs = pluginResult.DurationMs,
                Summary = summary,
                Warnings = pluginResult.Warnings != null && pluginResult.Warnings.Count > 0 ? pluginResult.Warnings : null,
                Errors = errorGroups.Count > 0 ? errorGroups : null,
                RemainingPending = remainingPending
            };
        }

        private static SqliteCommand CreateOutcomeUpdateCmd(SqliteConnection conn, SqliteTransaction tx, string tableName)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"UPDATE {tableName} SET status = $st, error_code = $ec, error_message = $em WHERE change_id = $id;";
            cmd.Parameters.Add("$st", SqliteType.Text);
            cmd.Parameters.Add("$ec", SqliteType.Text);
            cmd.Parameters.Add("$em", SqliteType.Text);
            cmd.Parameters.Add("$id", SqliteType.Integer);
            cmd.Prepare();
            return cmd;
        }

        private static StagedQueueCounts ReadPendingCounts(SqliteConnection conn, SqliteTransaction? tx)
        {
            return new StagedQueueCounts
            {
                ParamUpdates = ReadCount(conn, tx, "SELECT COUNT(*) FROM staged_param_updates WHERE status = 'pending';"),
                TypeChanges = ReadCount(conn, tx, "SELECT COUNT(*) FROM staged_type_changes WHERE status = 'pending';"),
                Deletes = ReadCount(conn, tx, "SELECT COUNT(*) FROM staged_deletes WHERE status = 'pending';")
            };
        }

        private static int ReadCount(SqliteConnection conn, SqliteTransaction? tx, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            object? val = cmd.ExecuteScalar();
            return val == null || val == DBNull.Value ? 0 : Convert.ToInt32(val, CultureInfo.InvariantCulture);
        }

        private static string NormalizeErrorPolicy(string? raw)
        {
            return string.Equals(raw, "atomic", StringComparison.OrdinalIgnoreCase)
                ? "atomic"
                : "best_effort";
        }

        private static int ClampChunkSize(int raw)
        {
            if (raw <= 0) return 500;
            return Math.Min(Math.Max(raw, 1), 5000);
        }
    }
}
