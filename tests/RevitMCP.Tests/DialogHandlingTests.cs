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
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Shared;
using RevitMCP.Shared.Failures;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;
using Xunit;

namespace RevitMCP.Tests
{
    public class DialogHandlingTests
    {
        private sealed class FakeDialogInspector : IRevitDialogInspector
        {
            public List<RevitDialogInfo> Dialogs { get; set; } = new();
            public List<(long Handle, string ButtonText)> Clicks { get; } = new();
            public List<long> Closes { get; } = new();

            public IReadOnlyList<RevitDialogInfo> ListDialogs(int processId, long mainWindowHandle = 0) => Dialogs;

            public DialogActionResult ClickButton(int processId, long dialogHandle, RevitDialogButtonInfo button)
            {
                Clicks.Add((dialogHandle, button.Text));
                return new DialogActionResult
                {
                    Success = true,
                    Action = "click",
                    ClickedButton = button,
                    Message = $"Clicked '{button.Text}'."
                };
            }

            public DialogActionResult CloseDialog(int processId, long dialogHandle)
            {
                Closes.Add(dialogHandle);
                return new DialogActionResult
                {
                    Success = true,
                    Action = "close",
                    Message = "Closed."
                };
            }
        }

        private static McpToolContext CreateContext()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "revitmcp-dialog-tests-" + Guid.NewGuid().ToString("N"));
            return new McpToolContext(
                new RevitSessionRouter(),
                new AgentKnowledgeManager(tempDir),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }

        private static JsonNode UnwrapTextJson(JsonRpcResponse response)
        {
            object result = response.Result ?? throw new InvalidOperationException("Missing result.");
            var payload = JsonNode.Parse(JsonSerializer.Serialize(result, result.GetType()))!;
            string text = payload["content"]![0]!["text"]!.GetValue<string>();
            return JsonNode.Parse(text)!;
        }

        [Fact]
        public void SuppressionPolicy_ResolvesCoordinationReviewAndKnownTaskDialogs()
        {
            var coordRu = DialogSuppressionPolicy.ResolveTaskDialog(
                "TaskDialog_Monitor",
                "Для экземпляра связи требуется просмотр координации");
            Assert.Equal(DialogSuppressionPolicy.ResultOk, coordRu.ResultCode);
            Assert.Equal(DialogSuppressionPolicy.ResultClose, coordRu.FallbackResultCode);

            var unresolved = DialogSuppressionPolicy.ResolveTaskDialog("TaskDialog_Unresolved_References", "");
            Assert.Equal(DialogSuppressionPolicy.CommandLink2, unresolved.ResultCode);

            var updater = DialogSuppressionPolicy.ResolveTaskDialog("TaskDialog_Missing_Third_Party_Updater", "");
            Assert.Equal(DialogSuppressionPolicy.CommandLink1, updater.ResultCode);

            var schema = DialogSuppressionPolicy.ResolveTaskDialog("TaskDialog_Schema_Conflict", "");
            Assert.Equal(DialogSuppressionPolicy.CommandLink1, schema.ResultCode);

            var docWarn = DialogSuppressionPolicy.ResolveWin32Dialog("Dialog_Revit_DocWarnDialog");
            Assert.Equal(DialogSuppressionPolicy.ResultYes, docWarn.ResultCode);
        }

        [Fact]
        public void SuppressionPolicy_ResolvesMessageBoxByWin32Type()
        {
            Assert.Equal(DialogSuppressionPolicy.ResultOk,
                DialogSuppressionPolicy.ResolveMessageBox("mb", 0, "Info").ResultCode);
            Assert.Equal(DialogSuppressionPolicy.ResultYes,
                DialogSuppressionPolicy.ResolveMessageBox("mb", 4, "Continue?").ResultCode);
            Assert.Equal(DialogSuppressionPolicy.ResultCancel,
                DialogSuppressionPolicy.ResolveMessageBox("mb", 5, "Retry?").ResultCode);
        }

        [Fact]
        public void ButtonClassifier_NormalizesAndFlagsDangerousButtons()
        {
            Assert.Equal("ОК", DialogButtonClassifier.NormalizeButtonText("&ОК"));
            Assert.Equal("Save & Close", DialogButtonClassifier.NormalizeButtonText("&Save && Close"));

            Assert.False(DialogButtonClassifier.IsButtonDangerous(
                "ОК",
                "Просмотр координации",
                new[] { "Для экземпляра связи требуется просмотр координации." }));

            Assert.True(DialogButtonClassifier.IsButtonDangerous(
                "Удалить",
                "Предупреждение",
                Array.Empty<string>()));

            Assert.True(DialogButtonClassifier.IsButtonDangerous(
                "Да",
                "Revit",
                new[] { "Сохранить изменения в файле Project1.rvt?" }));
        }

        [Fact]
        public void ButtonClassifier_MatchesByExactSubstringOrIndex()
        {
            var buttons = new List<RevitDialogButtonInfo>
            {
                new() { Index = 0, Text = "Игнорировать и продолжить" },
                new() { Index = 1, Text = "Отмена" }
            };

            var bySub = DialogButtonClassifier.FindMatchingButton(buttons, "игнорировать", null, out string? err1);
            Assert.Null(err1);
            Assert.Equal(0, bySub!.Index);

            var byIdx = DialogButtonClassifier.FindMatchingButton(buttons, null, 1, out string? err2);
            Assert.Null(err2);
            Assert.Equal("Отмена", byIdx!.Text);

            var missing = DialogButtonClassifier.FindMatchingButton(buttons, "Нет", null, out string? err3);
            Assert.Null(missing);
            Assert.Contains("was not found", err3);
        }

        [Fact]
        public async Task ManageDialogsTool_InspectsAndClicksSafeDialog()
        {
            int currentPid = Process.GetCurrentProcess().Id;
            var inspector = new FakeDialogInspector
            {
                Dialogs = new List<RevitDialogInfo>
                {
                    new()
                    {
                        WindowHandle = 12345,
                        ProcessId = currentPid,
                        Title = "Просмотр координации",
                        ClassName = "#32770",
                        IsModal = true,
                        Messages = new List<string> { "Для экземпляра связи требуется просмотр координации" },
                        Buttons = new List<RevitDialogButtonInfo>
                        {
                            new() { Index = 0, Text = "ОК", WindowHandle = 999, IsDangerous = false }
                        }
                    }
                }
            };

            var tool = new ManageDialogsTool(inspector);
            var ctx = CreateContext();

            var inspectResp = await tool.ExecuteAsync(
                ctx,
                1,
                JsonNode.Parse($"{{\"action\":\"inspect\",\"processId\":{currentPid}}}"),
                CancellationToken.None);
            var inspectBody = UnwrapTextJson(inspectResp);
            Assert.Equal(1, inspectBody["dialogCount"]!.GetValue<int>());
            Assert.Equal("Просмотр координации", inspectBody["dialogs"]![0]!["title"]!.GetValue<string>());

            var clickResp = await tool.ExecuteAsync(
                ctx,
                2,
                JsonNode.Parse($"{{\"action\":\"click\",\"button\":\"ОК\",\"processId\":{currentPid}}}"),
                CancellationToken.None);
            var clickBody = UnwrapTextJson(clickResp);
            Assert.True(clickBody["success"]!.GetValue<bool>());
            Assert.Single(inspector.Clicks);
            Assert.Equal((12345L, "ОК"), inspector.Clicks[0]);
        }

        [Fact]
        public async Task ManageDialogsTool_BlocksDangerousButtonWithoutConfirmation()
        {
            int currentPid = Process.GetCurrentProcess().Id;
            var inspector = new FakeDialogInspector
            {
                Dialogs = new List<RevitDialogInfo>
                {
                    new()
                    {
                        WindowHandle = 777,
                        ProcessId = currentPid,
                        Title = "Revit",
                        Messages = new List<string> { "Сохранить изменения в проекте?" },
                        Buttons = new List<RevitDialogButtonInfo>
                        {
                            new() { Index = 0, Text = "Да", WindowHandle = 111, IsDangerous = true },
                            new() { Index = 1, Text = "Отмена", WindowHandle = 222, IsDangerous = false }
                        }
                    }
                }
            };

            var tool = new ManageDialogsTool(inspector);
            var ctx = CreateContext();

            var blockedResp = await tool.ExecuteAsync(
                ctx,
                1,
                JsonNode.Parse($"{{\"action\":\"click\",\"button\":\"Да\",\"processId\":{currentPid}}}"),
                CancellationToken.None);
            var blockedBody = UnwrapTextJson(blockedResp);
            Assert.False(blockedBody["success"]!.GetValue<bool>());
            Assert.True(blockedBody["requiresConfirmation"]!.GetValue<bool>());
            Assert.Empty(inspector.Clicks);

            var confirmedResp = await tool.ExecuteAsync(
                ctx,
                2,
                JsonNode.Parse($"{{\"action\":\"click\",\"button\":\"Да\",\"confirmDangerous\":true,\"processId\":{currentPid}}}"),
                CancellationToken.None);
            var confirmedBody = UnwrapTextJson(confirmedResp);
            Assert.True(confirmedBody["success"]!.GetValue<bool>());
            Assert.Single(inspector.Clicks);
        }

        [Fact]
        public void ManageDialogsTool_RegisteredAndVisibleInCodeProfile()
        {
            var registry = McpToolRegistry.CreateDefault();
            Assert.True(registry.TryGetTool("manage_dialogs", out _));
            Assert.False(McpToolRegistry.IsHiddenInCodeProfile("manage_dialogs"));

            var schema = registry.GetToolSchema("manage_dialogs");
            Assert.NotNull(schema);
            Assert.NotNull(schema!["inputSchema"]!["properties"]!["processId"]);
        }

        private sealed class FakeDialogWatcher : IRevitDialogWatcher
        {
            private TaskCompletionSource<IReadOnlyList<RevitDialogInfo>> _tcs =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Trigger(params RevitDialogInfo[] dialogs) => _tcs.TrySetResult(dialogs);

            public void Reset() => _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<IReadOnlyList<RevitDialogInfo>> WaitForPersistentDialogAsync(
                int processId,
                long mainWindowHandle,
                TimeSpan persistenceDelay,
                CancellationToken cancellationToken)
            {
                var current = _tcs;
                using var reg = cancellationToken.Register(() => current.TrySetCanceled(cancellationToken));
                try
                {
                    return await current.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return Array.Empty<RevitDialogInfo>();
                }
            }
        }

        [Fact]
        public async Task JobManager_ReturnsModalBlockedEarly_AndKeepsBackgroundJobAlive()
        {
            var watcher = new FakeDialogWatcher();
            var manager = new McpJobManager(
                defaultSyncThreshold: TimeSpan.FromSeconds(25),
                dialogWatcher: watcher,
                dialogPersistenceDelay: TimeSpan.FromMilliseconds(50));
            var ctx = CreateContext();
            var workGate = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Trigger a modal dialog almost immediately while the tool work is still blocked.
            _ = Task.Run(async () =>
            {
                await Task.Delay(50);
                watcher.Trigger(new RevitDialogInfo
                {
                    WindowHandle = 999,
                    ProcessId = 4321,
                    Title = "Просмотр координации",
                    IsModal = true,
                    Messages = new List<string> { "Для экземпляра связи требуется просмотр координации" },
                    Buttons = new List<RevitDialogButtonInfo>
                    {
                        new() { Index = 0, Text = "ОК", IsDangerous = false }
                    }
                });
            });

            var modalResp = await manager.RunWithThresholdAsync(
                "manage_documents",
                1,
                ctx,
                _ => workGate.Task,
                CancellationToken.None,
                syncThresholdOverride: TimeSpan.FromSeconds(10),
                targetProcessId: 4321);

            var modalBody = UnwrapTextJson(modalResp);
            Assert.Equal("modal_blocked", modalBody["status"]!.GetValue<string>());
            string jobId = modalBody["jobId"]!.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(jobId));
            Assert.Equal("Просмотр координации", modalBody["activeDialogs"]![0]!["title"]!.GetValue<string>());

            // Once the dialog is dismissed, the background job completes and get_job_status returns its result.
            watcher.Reset();
            workGate.TrySetResult(ctx.FormatMcpTextResult(1, "{\"opened\":true}"));

            var getStatusTool = new GetJobStatusTool(manager);
            var doneResp = await getStatusTool.ExecuteAsync(
                ctx,
                2,
                JsonNode.Parse($"{{\"jobId\":\"{jobId}\",\"waitSeconds\":5}}"),
                CancellationToken.None);

            var doneBody = UnwrapTextJson(doneResp);
            Assert.True(doneBody["opened"]!.GetValue<bool>());
        }

        [Fact]
        public void TryAppendOpenDialogsSummary_EnrichesModalError()
        {
            var inspector = new FakeDialogInspector
            {
                Dialogs = new List<RevitDialogInfo>
                {
                    new()
                    {
                        WindowHandle = 42,
                        ProcessId = 1000,
                        Title = "Предупреждение",
                        Messages = new List<string> { "Для экземпляра связи требуется просмотр координации" },
                        Buttons = new List<RevitDialogButtonInfo>
                        {
                            new() { Index = 0, Text = "ОК", IsDangerous = false }
                        }
                    }
                }
            };

            string enriched = ManageDialogsTool.TryAppendOpenDialogsSummary(
                "Revit UI is busy (modal dialog).",
                1000,
                0,
                inspector);

            Assert.Contains("Detected open dialog(s):", enriched);
            Assert.Contains("Для экземпляра связи требуется просмотр координации", enriched);
            Assert.Contains("[0] 'ОК'", enriched);
        }
    }
}
