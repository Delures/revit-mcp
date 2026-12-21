using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Dialogs;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Session;

namespace RevitMCP.Cli.Mcp.Tools
{
    /// <summary>
    /// Out-of-process Win32/UIA tool for inspecting and dismissing modal/popup dialogs in Revit.
    /// Does not require Revit's UI thread to be idle or ExternalEvent to be responsive.
    /// </summary>
    public sealed class ManageDialogsTool : IMcpTool
    {
        private readonly IRevitDialogInspector _inspector;

        public ManageDialogsTool(IRevitDialogInspector? inspector = null)
        {
            _inspector = inspector ?? new Win32RevitDialogInspector();
        }

        public string Name => "manage_dialogs";

        public string Description =>
            "Inspect and dismiss modal or popup dialogs blocking a Revit instance (such as Coordination Review, missing links, warnings, or third-party add-in dialogs). " +
            "Runs out-of-process via Windows UI Automation/Win32, so it works even when Revit UI is blocked ('ModalActive' / RevitUiBusy) and ExternalEvent cannot fire. " +
            "Actions: 'inspect' (list open dialogs with title, message text, and buttons), 'click' (press a button by text or buttonIndex), 'close' (send WM_CLOSE). " +
            "Safety: buttons flagged isDangerous=true (Delete, Save, Overwrite, Upgrade, etc.) require confirmDangerous=true after asking the user.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    description = "Action to perform: 'inspect' (default, also accepts 'list'), 'click', or 'close'.",
                    @enum = new[] { "inspect", "list", "click", "close" }
                },
                windowHandle = new
                {
                    type = "integer",
                    description = "Optional dialog window handle (from 'inspect'). Required only if multiple dialogs are open simultaneously."
                },
                button = new
                {
                    type = "string",
                    description = "For 'click': button label to press (exact match or unique substring, e.g. 'OK', 'ОК', 'Close', 'Закрыть')."
                },
                buttonIndex = new
                {
                    type = "integer",
                    description = "For 'click': 0-based button index from 'inspect' (alternative to 'button')."
                },
                confirmDangerous = new
                {
                    type = "boolean",
                    description = "Set true ONLY after explicit user consent to click a button flagged isDangerous=true (default false)."
                }
            }
        };

        public Task<JsonRpcResponse> ExecuteAsync(
            McpToolContext context,
            object? idValue,
            JsonNode? arguments,
            CancellationToken cancellationToken)
        {
            string action = arguments?["action"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "inspect";
            if (action == "list")
            {
                action = "inspect";
            }

            if (!TryResolveTargetProcess(context, arguments, out int pid, out long mainHwnd, out string? resolveError))
            {
                return Task.FromResult(context.FormatMcpErrorResult(idValue, resolveError!));
            }

            IReadOnlyList<RevitDialogInfo> dialogs = _inspector.ListDialogs(pid, mainHwnd);

            if (action == "inspect")
            {
                var payload = new
                {
                    processId = pid,
                    dialogCount = dialogs.Count,
                    dialogs,
                    hint = dialogs.Count == 0
                        ? "No visible modal or popup dialogs were found for this Revit process."
                        : "Use manage_dialogs with action='click' and button or buttonIndex to dismiss a safe informational dialog. Ask the user before clicking any button with isDangerous=true."
                };

                return Task.FromResult(context.FormatMcpTextResult(
                    idValue,
                    JsonSerializer.Serialize(payload, context.JsonOptions)));
            }

            if (action != "click" && action != "close")
            {
                return Task.FromResult(context.FormatMcpErrorResult(
                    idValue,
                    $"Unknown manage_dialogs action '{action}'. Supported actions: inspect, click, close."));
            }

            if (dialogs.Count == 0)
            {
                var emptyResult = new DialogActionResult
                {
                    Success = false,
                    Action = action,
                    Message = $"No visible dialog windows found for Revit PID {pid}."
                };
                return Task.FromResult(context.FormatMcpTextResult(
                    idValue,
                    JsonSerializer.Serialize(emptyResult, context.JsonOptions)));
            }

            long? requestedHandle = arguments?["windowHandle"]?.GetValue<long>();
            RevitDialogInfo? targetDialog;
            if (requestedHandle.HasValue)
            {
                targetDialog = dialogs.FirstOrDefault(d => d.WindowHandle == requestedHandle.Value);
                if (targetDialog == null)
                {
                    return Task.FromResult(context.FormatMcpErrorResult(
                        idValue,
                        $"Dialog windowHandle {requestedHandle.Value} was not found for Revit PID {pid}. Call manage_dialogs(action='inspect') to see open dialogs."));
                }
            }
            else if (dialogs.Count == 1)
            {
                targetDialog = dialogs[0];
            }
            else
            {
                string summary = string.Join("; ", dialogs.Select(d => $"handle={d.WindowHandle} ('{d.Title}')"));
                return Task.FromResult(context.FormatMcpErrorResult(
                    idValue,
                    $"Multiple dialogs are open ({summary}). Pass 'windowHandle' to select which dialog to act on."));
            }

            if (action == "close")
            {
                DialogActionResult closeResult = _inspector.CloseDialog(pid, targetDialog.WindowHandle);
                closeResult.Dialog = targetDialog;
                return Task.FromResult(context.FormatMcpTextResult(
                    idValue,
                    JsonSerializer.Serialize(closeResult, context.JsonOptions)));
            }

            // action == "click"
            string? buttonText = arguments?["button"]?.GetValue<string>();
            int? buttonIndex = arguments?["buttonIndex"]?.GetValue<int>();
            bool confirmDangerous = arguments?["confirmDangerous"]?.GetValue<bool>() ?? false;

            RevitDialogButtonInfo? matched = DialogButtonClassifier.FindMatchingButton(
                targetDialog.Buttons,
                buttonText,
                buttonIndex,
                out string? matchError);

            if (matched == null)
            {
                return Task.FromResult(context.FormatMcpErrorResult(idValue, matchError!));
            }

            if (matched.IsDangerous && !confirmDangerous)
            {
                var blocked = new DialogActionResult
                {
                    Success = false,
                    Action = "click",
                    RequiresConfirmation = true,
                    Dialog = targetDialog,
                    ClickedButton = matched,
                    Message = $"Button '{matched.Text}' on dialog '{targetDialog.Title}' is flagged as potentially destructive (isDangerous=true). " +
                              "Show the dialog text to the user and retry with confirmDangerous=true only after explicit confirmation."
                };

                return Task.FromResult(context.FormatMcpTextResult(
                    idValue,
                    JsonSerializer.Serialize(blocked, context.JsonOptions)));
            }

            DialogActionResult clickResult = _inspector.ClickButton(pid, targetDialog.WindowHandle, matched);
            clickResult.Dialog = targetDialog;
            return Task.FromResult(context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(clickResult, context.JsonOptions)));
        }

        private static bool TryResolveTargetProcess(
            McpToolContext context,
            JsonNode? arguments,
            out int pid,
            out long mainHwnd,
            out string? error)
        {
            pid = 0;
            mainHwnd = 0;
            error = null;

            // 1. Prefer router's resolved session (respects per-call processId scope and sticky selection)
            RevitSessionInfo? session = context.Router.TryGetTargetSession();
            if (session != null)
            {
                pid = session.ProcessId;
                mainHwnd = session.MainWindowHandle;
                return true;
            }

            // 2. Fallback: explicit processId argument (works even before plugin registers a session, e.g. startup dialogs)
            int? argPid = null;
            try { argPid = arguments?["processId"]?.GetValue<int>(); } catch { }
            if (argPid.HasValue && argPid.Value > 0)
            {
                pid = argPid.Value;
                try
                {
                    using Process proc = Process.GetProcessById(pid);
                    mainHwnd = proc.MainWindowHandle.ToInt64();
                }
                catch
                {
                    error = $"Process with PID {pid} is not running.";
                    return false;
                }
                return true;
            }

            var sessions = context.Router.GetActiveSessions();
            if (sessions.Count > 1)
            {
                string summary = string.Join(", ", sessions.Select(s => $"PID {s.ProcessId} (Revit {s.RevitVersion})"));
                error = $"Multiple Revit instances are running ({summary}). Pass 'processId' or call select_revit_instance first.";
                return false;
            }

            // 3. Last resort: check OS processes named "Revit" (covers startup modal dialogs before plugin heartbeat)
            try
            {
                Process[] revitProcs = Process.GetProcessesByName("Revit");
                try
                {
                    if (revitProcs.Length == 1)
                    {
                        pid = revitProcs[0].Id;
                        mainHwnd = revitProcs[0].MainWindowHandle.ToInt64();
                        return true;
                    }

                    if (revitProcs.Length > 1)
                    {
                        string summary = string.Join(", ", revitProcs.Select(p => $"PID {p.Id}"));
                        error = $"Multiple Revit processes are running ({summary}). Pass 'processId' to target one.";
                        return false;
                    }
                }
                finally
                {
                    foreach (Process p in revitProcs)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch
            {
                // Ignore process enumeration failures
            }

            error = "No running Revit instance was found. Start Revit with launch_revit first.";
            return false;
        }

        public static string TryAppendOpenDialogsSummary(
            string errorMessage,
            int processId,
            long mainWindowHandle = 0,
            IRevitDialogInspector? inspector = null)
        {
            if (processId <= 0)
            {
                return errorMessage;
            }

            try
            {
                var effInspector = inspector ?? new Win32RevitDialogInspector();
                IReadOnlyList<RevitDialogInfo> dialogs = effInspector.ListDialogs(processId, mainWindowHandle);
                if (dialogs.Count == 0)
                {
                    return errorMessage;
                }

                var parts = new List<string>(dialogs.Count);
                foreach (RevitDialogInfo d in dialogs.Take(3))
                {
                    string msgPreview = d.Messages.Count > 0
                        ? string.Join(" | ", d.Messages.Take(3))
                        : string.Empty;
                    if (msgPreview.Length > 240)
                    {
                        msgPreview = msgPreview.Substring(0, 240) + "...";
                    }

                    string buttonsPreview = d.Buttons.Count > 0
                        ? string.Join(", ", d.Buttons.Select(b => $"[{b.Index}] '{b.Text}'" + (b.IsDangerous ? " (dangerous)" : string.Empty)))
                        : "none";

                    parts.Add($"[handle={d.WindowHandle}, title='{d.Title}', message='{msgPreview}', buttons: {buttonsPreview}]");
                }

                return $"{errorMessage} Detected open dialog(s): {string.Join("; ", parts)}";
            }
            catch
            {
                return errorMessage;
            }
        }
    }
}
