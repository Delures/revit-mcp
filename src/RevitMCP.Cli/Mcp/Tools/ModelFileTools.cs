using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Dialogs;
using RevitMCP.Shared.ModelFiles;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Session;

namespace RevitMCP.Cli.Mcp.Tools
{
    /// <summary>
    /// Reports the Revit release a model was saved in, plus the installed and running releases,
    /// so the agent can pick a Revit version that opens the file without upgrading it.
    /// Local tool: it reads the file header and needs no Revit instance.
    /// </summary>
    public class InspectModelFileTool : IMcpTool
    {
        public string Name => "inspect_model_file";

        public string Description =>
            "Read the Revit release and worksharing metadata a .rvt/.rfa/.rte/.rft file was last saved with, without opening it, " +
            "and compare it with installed and running Revit releases. Call this BEFORE manage_documents 'open': it returns " +
            "savedInVersion, workshared, worksharingRole ('non_workshared', 'central', 'local', 'workshared_unknown', 'unknown'), " +
            "centralModelPath, installedVersions, runningInstances and a recommendation " +
            "('open_in_running_instance', 'launch_revit', 'confirm_upgrade', 'cannot_open' or 'unknown_version') with the processId or " +
            "release to use. 'unknown_version' means the file could not be read or its release could not be determined — " +
            "inspect the message before opening. 'confirm_upgrade' is a last resort and needs the user's explicit consent: opening a model " +
            "in a newer Revit upgrades its format and the upgrade cannot be undone once saved.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                filePath = new
                {
                    type = "string",
                    description = "Full path to the .rvt, .rfa, .rte or .rft file to inspect."
                }
            },
            required = new[] { "filePath" }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string? filePath = arguments?["filePath"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return Task.FromResult(context.FormatMcpErrorResult(idValue, "filePath is required."));
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(filePath);
            }
            catch (Exception ex)
            {
                return Task.FromResult(context.FormatMcpErrorResult(idValue, $"Invalid file path: {ex.Message}"));
            }

            ModelFileInfo? info = RevitFileInfoReader.TryRead(fullPath, out string? readError);
            List<RevitInstallation> installed = RevitInstallations.Discover();
            List<RevitSessionInfo> sessions = context.Router.GetActiveSessions();

            string? savedInVersion = info?.SavedInVersion;
            int savedInNumber = RevitFileInfoReader.ParseLeadingNumber(savedInVersion);

            RevitSessionInfo? matchingSession = savedInVersion == null
                ? null
                : sessions.FirstOrDefault(s => RevitFileInfoReader.CompareVersions(s.RevitVersion, savedInVersion) == 0);

            RevitInstallation? matchingInstallation = savedInVersion == null
                ? null
                : installed.FirstOrDefault(i => RevitFileInfoReader.CompareVersions(i.Version, savedInVersion) == 0);

            // Newest installed release that can still open the model (same or newer).
            RevitInstallation? newestCompatible = installed
                .Where(i => RevitFileInfoReader.ParseLeadingNumber(i.Version) >= savedInNumber && savedInNumber > 0)
                .OrderByDescending(i => RevitFileInfoReader.ParseLeadingNumber(i.Version))
                .FirstOrDefault();

            RevitSessionInfo? newestCompatibleSession = newestCompatible == null
                ? null
                : sessions.FirstOrDefault(s => RevitFileInfoReader.CompareVersions(s.RevitVersion, newestCompatible.Version) == 0);

            string recommendation;
            bool upgradeRequired = false;
            string message;

            string installedList = RevitInstallations.DescribeVersions(installed.Select(i => i.Version));
            string runningList = sessions.Count == 0
                ? "none"
                : string.Join(", ", sessions.Select(s => $"Revit {s.RevitVersion} (PID {s.ProcessId}{(string.IsNullOrEmpty(s.ActiveDocumentTitle) ? string.Empty : $", doc: {s.ActiveDocumentTitle}")})"));

            if (savedInVersion == null)
            {
                recommendation = "unknown_version";
                message = info == null
                    ? $"Cannot read the model file: {readError}. Installed Revit: {installedList}. Running: {runningList}."
                    : $"The file was found, but its Revit release could not be read ({info.ReadError}). Installed Revit: {installedList}. Running: {runningList}.";
            }
            else if (matchingSession != null)
            {
                recommendation = "open_in_running_instance";
                message = $"The model was saved in Revit {savedInVersion}, and Revit {savedInVersion} is running (PID {matchingSession.ProcessId}). " +
                          $"Open it with manage_documents action 'open' and processId={matchingSession.ProcessId}.";
            }
            else if (matchingInstallation != null)
            {
                recommendation = "launch_revit";
                message = $"The model was saved in Revit {savedInVersion}, which is installed but not running. " +
                          $"Call launch_revit with version '{savedInVersion}' first, then open the model in that instance. " +
                          $"Installed Revit: {installedList}. Running: {runningList}.";
            }
            else if (newestCompatible != null)
            {
                recommendation = "confirm_upgrade";
                upgradeRequired = true;
                string openHint = newestCompatibleSession != null
                    ? $"After the user agrees, retry manage_documents action 'open' with allowUpgrade=true and processId={newestCompatibleSession.ProcessId}."
                    : $"After the user agrees, call launch_revit '{newestCompatible.Version}' and open the model with allowUpgrade=true.";
                message = $"The model was saved in Revit {savedInVersion}, which is not installed. Installed Revit: {installedList}. " +
                          $"Opening it in Revit {newestCompatible.Version} upgrades the model to that release; this is a last resort, " +
                          "not a convenience: the upgrade cannot be undone once saved and it locks out everyone on the older release. " +
                          $"Only proceed if the user explicitly asked for the upgrade. {openHint}";
            }
            else
            {
                recommendation = "cannot_open";
                upgradeRequired = true;
                string installedClause = installed.Count == 0
                    ? "no Revit release is installed"
                    : $"only Revit {installedList} {(installed.Count == 1 ? "is" : "are")} installed";
                message = $"Cannot open the model: it was saved in Revit {savedInVersion}, but {installedClause}. " +
                          "Revit cannot open a model saved in a newer release. " +
                          $"Install Revit {savedInVersion} or newer, or ask the user for an exported/older copy.";
            }

            if (info?.IsWorkshared == true)
            {
                if (string.Equals(info.WorksharingRole, "central", StringComparison.OrdinalIgnoreCase))
                {
                    message += " Worksharing: this file is a CENTRAL model. Open it with createLocal=true (to work in a local copy " +
                               "that supports both local 'save' and 'sync_with_central') or detachMode='preserve_worksets'/'discard_worksets' " +
                               "(for isolated work); avoid opening the central file directly.";
                }
                else if (string.Equals(info.WorksharingRole, "local", StringComparison.OrdinalIgnoreCase))
                {
                    string centralNote = string.IsNullOrWhiteSpace(info.CentralModelPath) ? string.Empty : $" (central: {info.CentralModelPath})";
                    message += $" Worksharing: this file is a LOCAL copy{centralNote}. You can open it directly; 'save' saves locally " +
                               "and 'sync_with_central' synchronizes with central (only when the user asks).";
                }
                else
                {
                    string centralNote = string.IsNullOrWhiteSpace(info.CentralModelPath) ? string.Empty : $" (central: {info.CentralModelPath})";
                    message += $" Worksharing: enabled{centralNote}. Prefer createLocal=true or detachMode when opening a central model.";
                }
            }

            var payload = new
            {
                filePath = fullPath,
                fileExists = File.Exists(fullPath),
                fileKind = info?.Kind,
                savedInVersion,
                savedInBuild = info?.Build,
                workshared = info?.IsWorkshared,
                worksharingRole = info?.WorksharingRole ?? "unknown",
                centralModelPath = info?.CentralModelPath,
                lastSavePath = info?.LastSavePath,
                readError = info?.ReadError ?? readError,
                installedVersions = installed.Select(i => new { version = i.Version, exePath = i.ExePath }),
                runningInstances = sessions.Select(s => new
                {
                    processId = s.ProcessId,
                    revitVersion = s.RevitVersion,
                    activeDocumentTitle = s.ActiveDocumentTitle,
                    activeDocumentPath = s.ActiveDocumentPath
                }),
                matchingRunningProcessId = matchingSession?.ProcessId,
                matchingInstalledVersion = matchingInstallation?.Version,
                upgradeRequired,
                recommendation,
                message
            };

            string json = JsonSerializer.Serialize(payload, context.JsonOptions);
            return Task.FromResult(context.FormatMcpTextResult(idValue, json));
        }
    }

    /// <summary>
    /// Starts a specific installed Revit release and waits until its MCP session registers, so the
    /// agent can open a model in the release it was saved in instead of upgrading it.
    /// </summary>
    public class LaunchRevitTool : IMcpTool
    {
        public string Name => "launch_revit";

        public string Description =>
            "Start an installed Revit release (for example '2023') and wait for its Revit MCP session, then use the returned " +
            "processId with manage_documents action 'open'. By default returns alreadyRunning=true when that release is already open; " +
            "set forceNew=true to launch an additional instance of the same release (can be called multiple times for parallel instances). " +
            "Fails with the installed list when the requested release is not installed, and when the Revit MCP add-in is not " +
            "deployed for it. Prefer the release reported by inspect_model_file as savedInVersion.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                version = new
                {
                    type = "string",
                    description = "Revit release to start: '2024', 'Revit 2024' or 'Autodesk Revit 2024'."
                },
                forceNew = new
                {
                    type = "boolean",
                    description = "When true, always start a new Revit instance even if that release is already running (default false: reuse an already-running instance and return alreadyRunning=true)."
                },
                timeoutSeconds = new
                {
                    type = "integer",
                    description = "How long to wait for the Revit MCP session to appear (default 120, range 15-600)."
                }
            },
            required = new[] { "version" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string? requested = arguments?["version"]?.GetValue<string>();
            string version = RevitInstallations.NormalizeVersion(requested);
            if (version.Length == 0)
            {
                return context.FormatMcpErrorResult(idValue, "version is required, e.g. '2024'.");
            }

            bool forceNew = false;
            if (arguments?["forceNew"] is JsonValue forceNewNode && forceNewNode.TryGetValue(out bool parsedForceNew))
            {
                forceNew = parsedForceNew;
            }

            int timeoutSeconds = 120;
            if (arguments?["timeoutSeconds"] is JsonValue timeoutNode && timeoutNode.TryGetValue(out int parsedTimeout))
            {
                timeoutSeconds = Math.Clamp(parsedTimeout, 15, 600);
            }

            RevitInstallation? installation = RevitInstallations.Find(version);
            if (installation == null)
            {
                string installed = RevitInstallations.DescribeVersions(RevitInstallations.Discover().Select(i => i.Version));
                return context.FormatMcpErrorResult(
                    idValue,
                    $"Revit {version} is not installed. Installed Revit: {installed}.");
            }

            IReadOnlyList<RevitSessionInfo> activeSessionsBeforeLaunch = context.Router.GetActiveSessions();
            if (!forceNew)
            {
                RevitSessionInfo? existing = activeSessionsBeforeLaunch
                    .FirstOrDefault(s => RevitFileInfoReader.CompareVersions(s.RevitVersion, version) == 0);
                if (existing != null)
                {
                    return context.FormatMcpTextResult(idValue, Serialize(context, new
                    {
                        alreadyRunning = true,
                        processId = existing.ProcessId,
                        revitVersion = existing.RevitVersion,
                        uiState = existing.UiState,
                        busyReason = existing.BusyReason,
                        activeDocumentTitle = existing.ActiveDocumentTitle,
                        message = $"Revit {existing.RevitVersion} is already running (PID {existing.ProcessId}, uiState={existing.UiState}). Pass forceNew=true to start an additional instance."
                    }));
                }
            }

            if (!RevitInstallations.IsPluginDeployed(version))
            {
                return context.FormatMcpErrorResult(
                    idValue,
                    $"Revit {version} is installed, but the Revit MCP add-in is not deployed for it " +
                    $"(no RevitMCP .addin manifest in {string.Join(" or ", RevitInstallations.AddinsDirectories(version))}). " +
                    $"Run deploy-addin.ps1 -RevitYear {version} and restart Revit {version}.");
            }

            var preExistingProcessIds = new HashSet<int>(activeSessionsBeforeLaunch.Select(s => s.ProcessId));

            using Process? process = StartRevitProcess(installation.ExePath, out string? startError);
            if (process == null)
            {
                return context.FormatMcpErrorResult(idValue, startError ?? $"Failed to start {installation.ExePath}.");
            }

            int? launchedProcessId = TryGetProcessId(process);
            DateTime startedUtc = DateTime.UtcNow;
            DateTime deadline = startedUtc.AddSeconds(timeoutSeconds);
            RevitSessionInfo? lastSeenSession = null;

            using var dialogWatchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var dialogWatcher = new Win32RevitDialogWatcher();
            Task<IReadOnlyList<RevitDialogInfo>> dialogTask = launchedProcessId.HasValue
                ? dialogWatcher.WaitForPersistentDialogAsync(
                    launchedProcessId.Value,
                    0,
                    TimeSpan.FromSeconds(1.5),
                    dialogWatchCts.Token)
                : Task.FromResult<IReadOnlyList<RevitDialogInfo>>(Array.Empty<RevitDialogInfo>());

            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    try
                    {
                        if (process.HasExited)
                        {
                            return context.FormatMcpErrorResult(
                                idValue,
                                $"Revit {version} exited during startup (exit code {process.ExitCode}). Check the Revit window for a sign-in or licence dialog.");
                        }
                    }
                    catch
                    {
                        // HasExited can throw for a process that is still initializing.
                    }

                    RevitSessionInfo? session = FindLaunchedSession(
                        SessionRegistry.GetActiveSessions(),
                        launchedProcessId,
                        preExistingProcessIds,
                        version);

                    if (session != null)
                    {
                        lastSeenSession = session;
                        bool isReady = !string.Equals(session.UiState, RevitUiStates.Starting, StringComparison.OrdinalIgnoreCase) &&
                                       !string.Equals(session.UiState, RevitUiStates.ModalActive, StringComparison.OrdinalIgnoreCase);

                        if (isReady)
                        {
                            return context.FormatMcpTextResult(idValue, Serialize(context, new
                            {
                                alreadyRunning = false,
                                processId = session.ProcessId,
                                revitVersion = session.RevitVersion,
                                pipeName = session.PipeName,
                                uiState = session.UiState,
                                waitedSeconds = Math.Round((DateTime.UtcNow - startedUtc).TotalSeconds, 1),
                                message = $"Revit {session.RevitVersion} is running (PID {session.ProcessId}, uiState={session.UiState}) with the Revit MCP session ready. " +
                                          $"Open the model with manage_documents action 'open' and processId={session.ProcessId}."
                            }));
                        }
                    }

                    if (dialogTask.Status == TaskStatus.RanToCompletion && dialogTask.Result.Count > 0)
                    {
                        int dialogPid = launchedProcessId ?? 0;
                        return context.FormatMcpTextResult(idValue, Serialize(context, new
                        {
                            status = "modal_blocked",
                            alreadyRunning = false,
                            processId = dialogPid,
                            revitVersion = version,
                            waitedSeconds = Math.Round((DateTime.UtcNow - startedUtc).TotalSeconds, 1),
                            dialogs = dialogTask.Result,
                            message = $"Revit {version} (PID {dialogPid}) is paused by a modal dialog during startup. " +
                                      $"Inspect dialogs above and call manage_dialogs(action='click', processId={dialogPid}, ...) " +
                                      $"to dismiss safe dialogs (ask the user first if any button has isDangerous=true), then call list_revit_instances to verify uiState is Ready."
                        }));
                    }

                    Task delayTask = Task.Delay(500, cancellationToken);
                    await Task.WhenAny(delayTask, dialogTask).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                dialogWatchCts.Cancel();
            }

            if (lastSeenSession != null)
            {
                string reason = string.IsNullOrWhiteSpace(lastSeenSession.BusyReason)
                    ? string.Empty
                    : $" ({lastSeenSession.BusyReason})";

                if (string.Equals(lastSeenSession.UiState, RevitUiStates.ModalActive, StringComparison.OrdinalIgnoreCase))
                {
                    string modalMsg =
                        $"Revit {version} was started (PID {lastSeenSession.ProcessId}) and registered its MCP session, " +
                        $"but a modal dialog is blocking the UI ('{lastSeenSession.UiState}'{reason}) after {timeoutSeconds}s. " +
                        $"Call manage_dialogs(action='inspect', processId={lastSeenSession.ProcessId}) to read the dialog and dismiss it if safe, then call list_revit_instances to verify uiState is Ready.";
                    modalMsg = ManageDialogsTool.TryAppendOpenDialogsSummary(
                        modalMsg,
                        lastSeenSession.ProcessId,
                        lastSeenSession.MainWindowHandle);
                    return context.FormatMcpErrorResult(idValue, modalMsg);
                }

                return context.FormatMcpErrorResult(
                    idValue,
                    $"Revit {version} was started (PID {lastSeenSession.ProcessId}) and registered its MCP session, " +
                    $"but its UI is still in '{lastSeenSession.UiState}' state{reason} after {timeoutSeconds}s. " +
                    "Revit may still be initializing or showing a sign-in/licence dialog. Call list_revit_instances to check progress.");
            }

            string pidLabel = launchedProcessId.HasValue ? $"PID {launchedProcessId.Value}" : "unknown PID";
            return context.FormatMcpErrorResult(
                idValue,
                $"Revit {version} was started ({pidLabel}) but no Revit MCP session appeared within {timeoutSeconds}s. " +
                "Revit may still be loading or showing a sign-in/licence dialog. Call list_revit_instances to check, " +
                "or open the model manually in that window.");
        }

        public static RevitSessionInfo? FindLaunchedSession(
            IReadOnlyList<RevitSessionInfo> sessions,
            int? launchedProcessId,
            IReadOnlySet<int> preExistingProcessIds,
            string version)
        {
            if (launchedProcessId.HasValue && launchedProcessId.Value > 0)
            {
                return sessions.FirstOrDefault(s => s.ProcessId == launchedProcessId.Value);
            }

            return sessions.FirstOrDefault(s =>
                !preExistingProcessIds.Contains(s.ProcessId) &&
                RevitFileInfoReader.CompareVersions(s.RevitVersion, version) == 0);
        }

        private static Process? StartRevitProcess(string exePath, out string? error)
        {
            error = null;
            try
            {
                var startInfo = new ProcessStartInfo(exePath)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty
                };
                return Process.Start(startInfo);
            }
            catch (Exception ex)
            {
                error = $"Failed to start {exePath}: {ex.Message}";
                return null;
            }
        }

        private static int? TryGetProcessId(Process process)
        {
            try
            {
                return process.Id;
            }
            catch
            {
                return null;
            }
        }

        private static string Serialize(McpToolContext context, object payload)
        {
            return JsonSerializer.Serialize(payload, context.JsonOptions);
        }
    }
}
