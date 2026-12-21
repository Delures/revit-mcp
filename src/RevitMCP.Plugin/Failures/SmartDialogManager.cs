using System;
using System.Collections.Generic;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitMCP.Shared.Failures;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Failures
{
    public class SmartDialogManager : IDisposable
    {
        private readonly UIApplication _app;
        private IScriptExecutionContext? _activeContext;
        private bool _isHooked;
        private bool _suppressAlways;
        private readonly List<CapturedDialogRecord> _capturedDialogs = new List<CapturedDialogRecord>();

        public SmartDialogManager(UIApplication app)
        {
            _app = app ?? throw new ArgumentNullException(nameof(app));
            Hook();
        }

        public void SetActiveContext(IScriptExecutionContext? context)
        {
            _activeContext = context;
        }

        /// <summary>
        /// Begin unconditional suppression (used by manage_documents open/close, where no
        /// script context exists but we still must suppress open-file dialogs).
        /// </summary>
        public void BeginSuppression()
        {
            _suppressAlways = true;
        }

        public void EndSuppression()
        {
            _suppressAlways = false;
        }

        /// <summary>All dialogs captured since construction (regardless of active context).</summary>
        public IReadOnlyList<CapturedDialogRecord> GetCapturedDialogs()
        {
            return _capturedDialogs;
        }

        private void Hook()
        {
            if (!_isHooked)
            {
                _app.DialogBoxShowing += OnDialogBoxShowing;
                _isHooked = true;
            }
        }

        private void Unhook()
        {
            if (_isHooked)
            {
                _app.DialogBoxShowing -= OnDialogBoxShowing;
                _isHooked = false;
            }
        }

        private void OnDialogBoxShowing(object? sender, DialogBoxShowingEventArgs e)
        {
            // Interfere only when a script execution is active OR suppression was explicitly requested.
            if (_activeContext == null && !_suppressAlways) return;

            string dialogId = e.DialogId ?? "UnknownDialog";
            string message = string.Empty;
            DialogDecision decision;

            if (e is TaskDialogShowingEventArgs td)
            {
                message = td.Message ?? string.Empty;
                decision = DialogSuppressionPolicy.ResolveTaskDialog(dialogId, message);
            }
            else if (e is MessageBoxShowingEventArgs mb)
            {
                message = mb.Message ?? string.Empty;
                decision = DialogSuppressionPolicy.ResolveMessageBox(dialogId, mb.DialogType, message);
            }
            else
            {
                decision = DialogSuppressionPolicy.ResolveWin32Dialog(dialogId);
            }

            string actionTaken = decision.ActionTaken;
            bool overridden = e.OverrideResult(decision.ResultCode);
            if (!overridden && decision.FallbackResultCode.HasValue)
            {
                overridden = e.OverrideResult(decision.FallbackResultCode.Value);
                if (overridden)
                {
                    actionTaken = $"{decision.ActionTaken}_Fallback({decision.FallbackResultCode.Value})";
                }
            }

            if (!overridden)
            {
                actionTaken = $"{actionTaken}_NotAccepted";
            }

            var record = new CapturedDialogRecord
            {
                DialogId = dialogId,
                Message = message,
                ActionTaken = actionTaken,
                Timestamp = DateTime.UtcNow
            };

            _capturedDialogs.Add(record);
            _activeContext?.AddCapturedDialog(record);
        }

        public void Dispose()
        {
            Unhook();
        }
    }
}
