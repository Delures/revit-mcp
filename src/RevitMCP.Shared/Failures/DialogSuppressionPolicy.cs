using System;

namespace RevitMCP.Shared.Failures
{
    /// <summary>
    /// Result of resolving how an automated dialog handler should dismiss a Revit dialog.
    /// Numeric ResultCode values match Autodesk.Revit.UI.TaskDialogResult and Win32 ID* constants.
    /// </summary>
    public sealed class DialogDecision
    {
        public int ResultCode { get; }
        public int? FallbackResultCode { get; }
        public string ActionTaken { get; }

        public DialogDecision(int resultCode, string actionTaken, int? fallbackResultCode = null)
        {
            ResultCode = resultCode;
            ActionTaken = actionTaken;
            FallbackResultCode = fallbackResultCode;
        }
    }

    /// <summary>
    /// Pure, Revit-API-independent policy mapping DialogId / message / Win32 MessageBox type
    /// to safe override result codes during agent-driven operations.
    /// </summary>
    public static class DialogSuppressionPolicy
    {
        // Standard Win32 / TaskDialogResult integer codes
        public const int ResultOk = 1;           // IDOK / TaskDialogResult.Ok
        public const int ResultCancel = 2;       // IDCANCEL / TaskDialogResult.Cancel
        public const int ResultRetry = 4;        // IDRETRY / TaskDialogResult.Retry
        public const int ResultIgnore = 5;       // IDIGNORE
        public const int ResultYes = 6;          // IDYES / TaskDialogResult.Yes
        public const int ResultNo = 7;           // IDNO / TaskDialogResult.No
        public const int ResultClose = 8;        // IDCLOSE / TaskDialogResult.Close
        public const int ResultContinue = 11;    // IDCONTINUE
        public const int CommandLink1 = 1001;    // TaskDialogResult.CommandLink1
        public const int CommandLink2 = 1002;    // TaskDialogResult.CommandLink2

        public static DialogDecision ResolveTaskDialog(string? dialogId, string? message)
        {
            string id = dialogId ?? string.Empty;
            string msg = message ?? string.Empty;

            // "Unresolved references" warning dialog on open -> "Ignore and continue" (CommandLink2),
            // NOT Cancel, otherwise the open operation is aborted.
            if (ContainsAny(id, "Unresolved_References", "UnresolvedReferences"))
            {
                return new DialogDecision(CommandLink2, "OverrideResult_CommandLink2_IgnoreAndContinue", ResultClose);
            }

            // Missing third-party updaters -> "Continue working with the file" (CommandLink1)
            if (ContainsAny(id, "Missing_Third_Party_Updater", "ThirdPartyUpdater") ||
                ContainsAny(msg, "third party updater", "стороннего средства обновления"))
            {
                return new DialogDecision(CommandLink1, "OverrideResult_CommandLink1_ContinueWithoutUpdater", ResultOk);
            }

            // Extensible storage schema conflict on open -> continue loading (CommandLink1)
            if (ContainsAny(id, "Schema_Conflict", "SchemaConflict") ||
                ContainsAny(msg, "schema conflict", "конфликт схем"))
            {
                return new DialogDecision(CommandLink1, "OverrideResult_CommandLink1_ContinueSchemaConflict", ResultOk);
            }

            // Coordination review required for linked instance (non-destructive informational notice)
            if (ContainsAny(id, "Coordination_Review", "CoordinationReview", "Monitor") ||
                ContainsAny(msg, "coordination review", "просмотр координации", "просмотра координации"))
            {
                return new DialogDecision(ResultOk, "OverrideResult_Ok_CoordinationReview", ResultClose);
            }

            // Audit confirmation dialog
            if (ContainsAny(id, "Audit_Warning", "AuditWarning"))
            {
                return new DialogDecision(ResultYes, "OverrideResult_Yes_Audit", ResultOk);
            }

            // Central model copied/moved/unreachable informational dialogs -> Close (do not overwrite central)
            if (ContainsAny(id, "Central_Model_Copied", "Cannot_Find_Central", "Unable_To_Access_Central"))
            {
                return new DialogDecision(ResultClose, "OverrideResult_Close_CentralNotice", ResultOk);
            }

            // Family reload: "Overwrite the existing version" is CommandLink1
            if (ContainsAny(id, "Family_Already_Exists", "Family") ||
                ContainsAny(msg, "overwrite the existing", "перезаписать существующ"))
            {
                return new DialogDecision(CommandLink1, "OverrideResult_CommandLink1_Overwrite", ResultOk);
            }

            // Default for informational TaskDialogs: try Ok first, fall back to Close
            return new DialogDecision(ResultOk, "OverrideResult_Ok", ResultClose);
        }

        public static DialogDecision ResolveMessageBox(string? dialogId, int dialogType, string? message)
        {
            string id = dialogId ?? string.Empty;
            string msg = message ?? string.Empty;

            if (ContainsAny(msg, "coordination review", "просмотр координации", "просмотра координации"))
            {
                return new DialogDecision(ResultOk, "OverrideResult_MessageBox_Ok_CoordinationReview", ResultClose);
            }

            // Low 4 bits of Win32 MessageBox style encode the button set (MB_TYPEMASK = 0x0F).
            int buttonType = dialogType & 0x0F;
            return buttonType switch
            {
                0 => new DialogDecision(ResultOk, "OverrideResult_MessageBox_IDOK"),                   // MB_OK
                1 => new DialogDecision(ResultOk, "OverrideResult_MessageBox_IDOK"),                   // MB_OKCANCEL
                2 => new DialogDecision(ResultIgnore, "OverrideResult_MessageBox_IDIGNORE", ResultCancel), // MB_ABORTRETRYIGNORE
                3 => new DialogDecision(ResultYes, "OverrideResult_MessageBox_IDYES", ResultOk),       // MB_YESNOCANCEL
                4 => new DialogDecision(ResultYes, "OverrideResult_MessageBox_IDYES", ResultOk),       // MB_YESNO
                5 => new DialogDecision(ResultCancel, "OverrideResult_MessageBox_IDCANCEL"),           // MB_RETRYCANCEL
                6 => new DialogDecision(ResultContinue, "OverrideResult_MessageBox_IDCONTINUE", ResultCancel), // MB_CANCELTRYCONTINUE
                _ => new DialogDecision(ResultOk, $"OverrideResult_MessageBox_Default_IDOK(id={id})", ResultClose)
            };
        }

        public static DialogDecision ResolveWin32Dialog(string? dialogId)
        {
            string id = dialogId ?? string.Empty;

            // Revit's document-warning dialog (Dialog_Revit_DocWarnDialog) needs OverrideResult(6)
            // to confirm "open anyway" — otherwise open is cancelled with OperationCanceledException.
            if (ContainsAny(id, "DocWarnDialog"))
            {
                return new DialogDecision(ResultYes, "OverrideResult_DocWarnDialog_OpenAnyway", ResultOk);
            }

            if (ContainsAny(id, "CoordinationReview", "Coordination_Review"))
            {
                return new DialogDecision(ResultOk, "OverrideResult_Win32_CoordinationReview", ResultClose);
            }

            return new DialogDecision(ResultOk, "OverrideResult_Win32_IDOK", ResultClose);
        }

        private static bool ContainsAny(string text, params string[] needles)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            foreach (string needle in needles)
            {
                if (text.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
