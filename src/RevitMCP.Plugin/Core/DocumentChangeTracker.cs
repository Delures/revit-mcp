using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using RevitMCP.Plugin.Commands;
using RevitMCP.Plugin.Utils;

namespace RevitMCP.Plugin.Core
{
    /// <summary>
    /// Stage 4: ultra-lightweight in-memory change tracker subscribed to Application.DocumentChanged.
    /// Never reads parameters, touches disk, or calls IPC inside the event handler (< 1 ms overhead).
    /// Accumulates dirty/deleted ElementIds per document until the next lazy sync_db call.
    /// </summary>
    public static class DocumentChangeTracker
    {
        public const int MaxDirtyThreshold = 10_000;

        /// <summary>
        /// Unique identifier for the current Revit process / plugin session.
        /// Stored in model.db meta so sync_db can tell whether changeSeq belongs to this session.
        /// </summary>
        public static readonly string PluginSessionId = Guid.NewGuid().ToString("N");

        private sealed class DocState
        {
            public long ChangeSeq;
            public bool RequiresFullSync;
            public string? LastLocalSaveVersionGuid;
            public string? LastSyncedVersionGuid;
            public readonly HashSet<long> DirtyIds = new HashSet<long>();
            public readonly HashSet<long> DeletedIds = new HashSet<long>();
        }

        public readonly struct DocChangeSnapshot
        {
            public long ChangeSeq { get; }
            public bool RequiresFullSync { get; }
            public string? LastLocalSaveVersionGuid { get; }
            public HashSet<long> DirtyIds { get; }
            public HashSet<long> DeletedIds { get; }

            public DocChangeSnapshot(
                long changeSeq,
                bool requiresFullSync,
                string? lastLocalSaveVersionGuid,
                HashSet<long> dirtyIds,
                HashSet<long> deletedIds)
            {
                ChangeSeq = changeSeq;
                RequiresFullSync = requiresFullSync;
                LastLocalSaveVersionGuid = lastLocalSaveVersionGuid;
                DirtyIds = dirtyIds;
                DeletedIds = deletedIds;
            }
        }

        private static readonly object SyncRoot = new object();
        private static readonly Dictionary<string, DocState> States = new Dictionary<string, DocState>(StringComparer.Ordinal);

        public static void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
        {
            try
            {
                if (e == null) return;
                Document? doc = e.GetDocument();
                if (doc == null || doc.IsFamilyDocument) return;

                string docKey = SyncDbHandler.ResolveDocKey(doc);
                if (string.IsNullOrEmpty(docKey)) return;

                ICollection<ElementId> added = e.GetAddedElementIds();
                ICollection<ElementId> modified = e.GetModifiedElementIds();
                ICollection<ElementId> deleted = e.GetDeletedElementIds();

                if ((added == null || added.Count == 0) &&
                    (modified == null || modified.Count == 0) &&
                    (deleted == null || deleted.Count == 0))
                {
                    return;
                }

                lock (SyncRoot)
                {
                    if (!States.TryGetValue(docKey, out DocState? state))
                    {
                        state = new DocState();
                        States[docKey] = state;
                    }

                    state.ChangeSeq++;

                    if (state.RequiresFullSync)
                    {
                        return;
                    }

                    if (deleted != null)
                    {
                        foreach (ElementId eid in deleted)
                        {
                            long idLong = eid.ToLongId();
                            if (idLong <= 0) continue;
                            state.DeletedIds.Add(idLong);
                            state.DirtyIds.Remove(idLong);
                        }
                    }

                    if (added != null)
                    {
                        foreach (ElementId eid in added)
                        {
                            long idLong = eid.ToLongId();
                            if (idLong <= 0) continue;
                            state.DirtyIds.Add(idLong);
                            state.DeletedIds.Remove(idLong);
                        }
                    }

                    if (modified != null)
                    {
                        foreach (ElementId eid in modified)
                        {
                            long idLong = eid.ToLongId();
                            if (idLong <= 0) continue;
                            state.DirtyIds.Add(idLong);
                            state.DeletedIds.Remove(idLong);
                        }
                    }

                    if (state.DirtyIds.Count + state.DeletedIds.Count > MaxDirtyThreshold)
                    {
                        state.RequiresFullSync = true;
                        state.DirtyIds.Clear();
                        state.DeletedIds.Clear();
                    }
                }
            }
            catch
            {
                // Never throw out of a Revit DocumentChanged event handler.
            }
        }

        public static void OnDocumentSynchronizedWithCentral(object? sender, DocumentSynchronizedWithCentralEventArgs e)
        {
            try
            {
                Document? doc = e?.Document;
                if (doc == null || doc.IsFamilyDocument) return;

                string docKey = SyncDbHandler.ResolveDocKey(doc);
                if (string.IsNullOrEmpty(docKey)) return;

                lock (SyncRoot)
                {
                    if (!States.TryGetValue(docKey, out DocState? state))
                    {
                        state = new DocState();
                        States[docKey] = state;
                    }

                    state.ChangeSeq++;
                    state.RequiresFullSync = true;
                    state.LastLocalSaveVersionGuid = null;
                    state.DirtyIds.Clear();
                    state.DeletedIds.Clear();
                }
            }
            catch
            {
                // Non-fatal
            }
        }

        public static void OnDocumentSaved(object? sender, DocumentSavedEventArgs e)
        {
            try
            {
                Document? doc = e?.Document;
                if (doc == null || doc.IsFamilyDocument) return;

                string docKey = SyncDbHandler.ResolveDocKey(doc);
                if (string.IsNullOrEmpty(docKey)) return;

                DocumentVersion dv = Document.GetDocumentVersion(doc);
                if (dv == null || !dv.IsValidObject) return;
                string verGuid = dv.VersionGUID.ToString("D");

                lock (SyncRoot)
                {
                    if (!States.TryGetValue(docKey, out DocState? state))
                    {
                        state = new DocState();
                        States[docKey] = state;
                    }

                    // Local Ctrl+S does not bring external workshared edits: whitelist this VersionGUID.
                    if (!state.RequiresFullSync)
                    {
                        state.LastLocalSaveVersionGuid = verGuid;
                    }
                }
            }
            catch
            {
                // Non-fatal
            }
        }

#if !(REVIT_2019 || REVIT_2020)
        public static void OnDocumentReloadedLatest(object? sender, DocumentReloadedLatestEventArgs e)
        {
            try
            {
                Document? doc = e?.Document;
                if (doc == null || doc.IsFamilyDocument) return;

                string docKey = SyncDbHandler.ResolveDocKey(doc);
                if (string.IsNullOrEmpty(docKey)) return;

                string? currentVerGuid = null;
                try
                {
                    DocumentVersion dv = Document.GetDocumentVersion(doc);
                    if (dv != null && dv.IsValidObject)
                    {
                        currentVerGuid = dv.VersionGUID.ToString("D");
                    }
                }
                catch { }

                lock (SyncRoot)
                {
                    if (!States.TryGetValue(docKey, out DocState? state))
                    {
                        state = new DocState();
                        States[docKey] = state;
                    }

                    // Implicit ReloadLatest during element borrowing (checkout) fires even when central had no new edits.
                    // Only force full sync if VersionGUID actually changed (real external changes arrived from central).
                    if (!string.IsNullOrEmpty(currentVerGuid) &&
                        !string.IsNullOrEmpty(state.LastSyncedVersionGuid) &&
                        string.Equals(currentVerGuid, state.LastSyncedVersionGuid, StringComparison.Ordinal))
                    {
                        return;
                    }

                    state.ChangeSeq++;
                    state.RequiresFullSync = true;
                    state.LastLocalSaveVersionGuid = null;
                    state.DirtyIds.Clear();
                    state.DeletedIds.Clear();
                }
            }
            catch
            {
                // Non-fatal
            }
        }
#endif

        public static DocChangeSnapshot GetSnapshot(string docKey)
        {
            if (string.IsNullOrEmpty(docKey))
            {
                return new DocChangeSnapshot(0, false, null, new HashSet<long>(), new HashSet<long>());
            }

            lock (SyncRoot)
            {
                if (!States.TryGetValue(docKey, out DocState? state))
                {
                    return new DocChangeSnapshot(0, false, null, new HashSet<long>(), new HashSet<long>());
                }

                return new DocChangeSnapshot(
                    state.ChangeSeq,
                    state.RequiresFullSync,
                    state.LastLocalSaveVersionGuid,
                    new HashSet<long>(state.DirtyIds),
                    new HashSet<long>(state.DeletedIds));
            }
        }

        /// <summary>
        /// Clears accumulated dirty/deleted sets after a successful full or delta sync,
        /// provided no newer changes arrived concurrently.
        /// </summary>
        public static void AcknowledgeSynced(string docKey, long syncedChangeSeq, string? syncedVersionGuid = null)
        {
            if (string.IsNullOrEmpty(docKey)) return;

            lock (SyncRoot)
            {
                if (!States.TryGetValue(docKey, out DocState? state))
                {
                    state = new DocState
                    {
                        ChangeSeq = syncedChangeSeq,
                        LastSyncedVersionGuid = syncedVersionGuid
                    };
                    States[docKey] = state;
                    return;
                }

                if (!string.IsNullOrEmpty(syncedVersionGuid))
                {
                    state.LastSyncedVersionGuid = syncedVersionGuid;
                }

                if (state.ChangeSeq == syncedChangeSeq)
                {
                    state.DirtyIds.Clear();
                    state.DeletedIds.Clear();
                    state.RequiresFullSync = false;
                }
            }
        }
    }
}
