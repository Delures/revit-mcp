using System;
using System.Collections.Generic;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Scripting
{
    public class RevitScriptContext : IRevitScriptContext
    {
        private readonly UIApplication _app;
        private readonly bool _dryRun;
        private readonly List<string> _logs = new List<string>();
        private readonly List<long> _affectedElementIds = new List<long>();
        private readonly List<WarningRecord> _warnings = new List<WarningRecord>();
        private readonly List<CapturedDialogRecord> _capturedDialogs = new List<CapturedDialogRecord>();
        private readonly List<ScriptChangeRecord> _dryRunChanges = new List<ScriptChangeRecord>();
        private readonly List<ScriptMeasurement> _dryRunMeasurements = new List<ScriptMeasurement>();
        private int _dryRunChangesTruncated;
        private bool _dryRunRolledBack;
        private int _transactionDepth;
        private Document? _preferredDocument;

        public RevitScriptContext(UIApplication app, bool dryRun = false)
        {
            _app = app ?? throw new ArgumentNullException(nameof(app));
            _dryRun = dryRun;
        }

        public UIApplication App => _app;
        public Application Application => _app.Application;
        public UIDocument? UIDoc => _app.ActiveUIDocument;

        /// <summary>
        /// Document the script works on: the active UI document, or an explicitly selected
        /// document, or any open document when Revit has no active UI document.
        /// </summary>
        public Document? Doc => _app.ActiveUIDocument?.Document ?? ResolveFallbackDocument();

        /// <summary>
        /// Select the document the script works on, e.g. one created inside the script with
        /// <c>App.Application.NewProjectDocument(...)</c>. Needed when Revit has no active
        /// document, because a created document is not necessarily activated in the UI.
        /// </summary>
        public void UseDocument(Document? doc)
        {
            _preferredDocument = doc;
        }

        private Document? ResolveFallbackDocument()
        {
            if (_preferredDocument != null && _preferredDocument.IsValidObject)
            {
                return _preferredDocument;
            }

            try
            {
                foreach (Document doc in _app.Application.Documents)
                {
                    if (!doc.IsLinked && doc.IsValidObject)
                    {
                        return doc;
                    }
                }
            }
            catch
            {
                // Revit may be shutting down; treat as "no document".
            }

            return null;
        }
        public bool DryRun => _dryRun;

        public T WithTransaction<T>(string transactionName, Func<T> action)
        {
            if (Doc == null)
            {
                throw new InvalidOperationException(
                    "No document to run a transaction in. Create one with manage_documents action 'new_project' or 'new_family', open one with 'open', or call App.Application.NewProjectDocument(...) inside the script and then context.UseDocument(doc).");
            }

            bool outermost = _dryRun && _transactionDepth == 0;
            ScriptDryRunSnapshot? before = outermost ? ScriptDryRunRecorder.Capture(Doc) : null;

            using (var trans = new Transaction(Doc, transactionName))
            {
                // Attach SmartFailuresPreprocessor to automatically suppress benign warnings (e.g. Duplicate Mark)
                var failureOptions = trans.GetFailureHandlingOptions();
                failureOptions.SetFailuresPreprocessor(new SmartFailuresPreprocessor(this));
                failureOptions.SetClearAfterRollback(true);
                trans.SetFailureHandlingOptions(failureOptions);

                trans.Start();
                _transactionDepth++;
                try
                {
                    T result = action();

                    if (_dryRun && outermost)
                    {
                        CaptureDryRun(Doc, before!);
                        if (trans.GetStatus() == TransactionStatus.Started) trans.RollBack();
                        _dryRunRolledBack = true;
                    }
                    else
                    {
                        trans.Commit();
                    }

                    return result;
                }
                catch
                {
                    if (_dryRun && outermost) CaptureDryRun(Doc, before!);

                    if (trans.HasStarted() && !trans.HasEnded())
                    {
                        trans.RollBack();
                    }
                    throw;
                }
                finally
                {
                    _transactionDepth--;
                }
            }
        }

        public void WithTransaction(string transactionName, Action action)
        {
            WithTransaction(transactionName, () =>
            {
                action();
                return true;
            });
        }

        public T WithTransactionGroup<T>(string groupName, Func<T> action)
        {
            if (Doc == null)
            {
                throw new InvalidOperationException(
                    "No document to group transactions in (dryRun needs one). Create one with manage_documents action 'new_project' or 'new_family', or call App.Application.NewProjectDocument(...) inside the script and then context.UseDocument(doc).");
            }

            bool outermost = _dryRun && _transactionDepth == 0;
            ScriptDryRunSnapshot? before = outermost ? ScriptDryRunRecorder.Capture(Doc) : null;

            using (var group = new TransactionGroup(Doc, groupName))
            {
                group.Start();
                _transactionDepth++;
                try
                {
                    T result = action();

                    if (_dryRun && outermost)
                    {
                        CaptureDryRun(Doc, before!);
                        if (group.GetStatus() == TransactionStatus.Started) group.RollBack();
                        _dryRunRolledBack = true;
                    }
                    else
                    {
                        group.Assimilate();
                    }

                    return result;
                }
                catch
                {
                    if (_dryRun && outermost) CaptureDryRun(Doc, before!);

                    if (group.HasStarted() && !group.HasEnded())
                    {
                        group.RollBack();
                    }
                    throw;
                }
                finally
                {
                    _transactionDepth--;
                }
            }
        }

        public void WithTransactionGroup(string groupName, Action action)
        {
            WithTransactionGroup(groupName, () =>
            {
                action();
                return true;
            });
        }

        /// <summary>
        /// Copy the dry-run evidence into the response. Called by the IPC handler after the script
        /// returns; a read-only script legitimately has no changes and leaves rolledBack null.
        /// </summary>
        public void AttachDryRunReport(ExecuteScriptResult result)
        {
            if (result == null || !_dryRun) return;

            result.DryRun = true;
            if (_dryRunRolledBack) result.RolledBack = true;
            if (_dryRunChanges.Count > 0) result.Changes = new List<ScriptChangeRecord>(_dryRunChanges);
            if (_dryRunChangesTruncated > 0) result.ChangesTruncated = _dryRunChangesTruncated;
            if (_dryRunMeasurements.Count > 0) result.Measurements = new List<ScriptMeasurement>(_dryRunMeasurements);

            // The rollback removed or restored these elements, so the pane's "Select" button would
            // select nothing. Keep the evidence in changes[]; do not advertise ids to select.
            result.AffectedElementIds = null;
        }

        private void CaptureDryRun(Document doc, ScriptDryRunSnapshot before)
        {
            try
            {
                // Make newly created geometry measurable before the transaction is rolled back.
                try { doc.Regenerate(); } catch { }

                ScriptDryRunSnapshot after = ScriptDryRunRecorder.Capture(doc);

                List<ScriptChangeRecord> changes = ScriptDryRunRecorder.BuildChanges(
                    before, after, _affectedElementIds, out int truncated);

                _dryRunChanges.Clear();
                _dryRunChanges.AddRange(changes);
                _dryRunChangesTruncated = truncated;

                _dryRunMeasurements.Clear();
                _dryRunMeasurements.AddRange(ScriptDryRunRecorder.BuildMeasurements(before, after));
            }
            catch
            {
                // Dry-run reporting must never replace the script's own result with a probe error.
            }
        }

        public void Print(object? message)
        {
            string text = message?.ToString() ?? "null";
            _logs.Add(text);
        }

        public void Log(object? message) => Print(message);

        public IReadOnlyList<string> GetLogs()
        {
            return _logs.AsReadOnly();
        }

        public void AddAffectedElements(IEnumerable<ElementId> elementIds)
        {
            if (elementIds == null) return;
            foreach (var id in elementIds)
            {
                _affectedElementIds.Add(id.ToLongId());
            }
        }

        public void AddAffectedElements(IEnumerable<long> elementIds)
        {
            if (elementIds == null) return;
            _affectedElementIds.AddRange(elementIds);
        }

        public IReadOnlyList<long> GetAffectedElementIds()
        {
            return _affectedElementIds.AsReadOnly();
        }

        public void AddWarning(WarningRecord warning)
        {
            if (warning != null) _warnings.Add(warning);
        }

        public IReadOnlyList<WarningRecord> GetWarnings()
        {
            return _warnings.AsReadOnly();
        }

        public void AddCapturedDialog(CapturedDialogRecord dialog)
        {
            if (dialog != null) _capturedDialogs.Add(dialog);
        }

        public IReadOnlyList<CapturedDialogRecord> GetCapturedDialogs()
        {
            return _capturedDialogs.AsReadOnly();
        }
    }
}
