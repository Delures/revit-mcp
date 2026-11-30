using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Commands.Creation;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    /// <summary>
    /// Executes <c>create_annotations</c>: dimension chains, tags and text notes.
    /// </summary>
    public class CreateAnnotationsHandler
    {
        private class WarningCollectorContext : IScriptExecutionContext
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

        public CreateAnnotationsResult Execute(UIApplication app, CreateAnnotationsRequest request)
        {
            var result = new CreateAnnotationsResult
            {
                Mode = request.Mode?.ToLowerInvariant() ?? AnnotationModes.Dimension
            };

            var uiDoc = app.ActiveUIDocument;
            Document? doc = uiDoc?.Document;
            if (doc == null)
            {
                result.Success = false;
                result.ErrorMessage = "No active document open.";
                return result;
            }

            if (!AnnotationRequestValidator.TryValidate(request, out string? validationError))
            {
                result.Success = false;
                result.ErrorMessage = validationError;
                return result;
            }

            View? view = ResolveView(doc, uiDoc!, request.ViewId);
            if (view == null)
            {
                result.Success = false;
                result.ErrorMessage = request.ViewId.HasValue
                    ? $"View {request.ViewId.Value} was not found."
                    : "No active view available for annotation.";
                return result;
            }

            var scriptContext = new WarningCollectorContext();

            try
            {
                string txName = HumanFriendlyNaming.ResolveTransactionName(request.TransactionName, result.Mode, "annotate");
                using (var tx = new Transaction(doc, txName))
                {
                    var failOpt = tx.GetFailureHandlingOptions();
                    failOpt.SetFailuresPreprocessor(new SmartFailuresPreprocessor(scriptContext));
                    tx.SetFailureHandlingOptions(failOpt);
                    tx.Start();

                    switch (result.Mode)
                    {
                        case AnnotationModes.Dimension:
                        {
                            var created = AnnotationCreator.CreateDimensionChain(doc, view, request, result.Failures);
                            result.CreatedElementIds.Add(created.id);
                            result.ElementSummary = created.summary;
                            break;
                        }

                        case AnnotationModes.Tag:
                        {
                            var created = AnnotationCreator.CreateTags(doc, view, request, result.Failures);
                            result.CreatedElementIds.AddRange(created.Select(c => c.id));
                            result.ElementSummary = created.Count == 0
                                ? $"No tags created on '{view.Name}'."
                                : $"Created {created.Count} tag(s) on '{view.Name}'.";
                            break;
                        }

                        case AnnotationModes.TextNote:
                        {
                            var created = AnnotationCreator.CreateTextNote(doc, view, request);
                            result.CreatedElementIds.Add(created.id);
                            result.ElementSummary = created.summary;
                            break;
                        }

                        default:
                            result.Success = false;
                            result.ErrorMessage =
                                $"Unknown annotation mode '{result.Mode}'. Supported: {AnnotationModes.Dimension}, {AnnotationModes.Tag}, {AnnotationModes.TextNote}.";
                            tx.RollBack();
                            return result;
                    }

                    tx.Commit();
                }

                result.CreatedCount = result.CreatedElementIds.Count;
                result.Warnings = scriptContext.GetWarnings().ToList();
                result.Success = result.CreatedCount > 0;
                if (!result.Success)
                {
                    result.ErrorMessage = result.Failures.Count > 0
                        ? "No annotations were created. See failures for details."
                        : "No annotations were created.";
                }

                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"Failed to create annotations ({result.Mode}): {ex.Message}";
                return result;
            }
        }

        private static View? ResolveView(Document doc, UIDocument uiDoc, long? viewId)
        {
            if (!viewId.HasValue || viewId.Value <= 0)
            {
                return uiDoc.ActiveView;
            }

            return doc.GetElement(ElementIdExtensions.FromLongId(viewId.Value)) as View;
        }
    }
}
