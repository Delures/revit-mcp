using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Cli.Scripting;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Scripting;
using Xunit;

namespace RevitMCP.Tests
{
    public class McpOutputGuardTests
    {
        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "revitmcp-output-guard-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static McpToolContext CreateToolContext(string tempDir, McpOutputGuard guard)
        {
            return new McpToolContext(
                new RevitSessionRouter(),
                new AgentKnowledgeManager(Path.Combine(tempDir, "knowledge")),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
                new ScriptScratchStore(Path.Combine(tempDir, "scripts")),
                outputGuard: guard);
        }

        [Fact]
        public void Guard_ReturnsTextUnchanged_WhenWithinLimit()
        {
            string tempDir = CreateTempDir();
            try
            {
                string outDir = Path.Combine(tempDir, "outputs");
                var guard = new McpOutputGuard(outDir, maxChars: 1024);
                string payload = "{\"ok\":true,\"items\":[1,2,3]}";

                string guarded = guard.Guard(payload, "query_sql");

                Assert.Equal(payload, guarded);
                Assert.False(Directory.Exists(outDir));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Guard_TruncatesAndSpillsJsonPayload_WithHeadAndTailPreviews()
        {
            string tempDir = CreateTempDir();
            try
            {
                string outDir = Path.Combine(tempDir, "outputs");
                var guard = new McpOutputGuard(outDir, maxChars: 1000, headChars: 200, tailChars: 100);
                string payload = "{\"start\":\"HEAD_MARKER\",\"data\":\"" + new string('x', 3000) + "\",\"end\":\"TAIL_MARKER\"}";

                string guarded = guard.Guard(payload, "execute_csharp");

                Assert.True(guarded.Length < payload.Length);
                JsonNode envelope = JsonNode.Parse(guarded)!;
                Assert.True(envelope["truncated"]!.GetValue<bool>());
                Assert.Equal("execute_csharp", envelope["tool"]!.GetValue<string>());
                Assert.Equal(payload.Length, envelope["totalChars"]!.GetValue<int>());
                Assert.Equal(Encoding.UTF8.GetByteCount(payload), envelope["totalBytes"]!.GetValue<long>());
                Assert.Equal(1000, envelope["maxChars"]!.GetValue<int>());
                Assert.True(envelope["omittedChars"]!.GetValue<int>() > 0);
                Assert.Contains("HEAD_MARKER", envelope["previewHead"]!.GetValue<string>());
                Assert.Contains("TAIL_MARKER", envelope["previewTail"]!.GetValue<string>());

                string savedTo = envelope["savedTo"]!.GetValue<string>();
                Assert.StartsWith(outDir, savedTo, StringComparison.OrdinalIgnoreCase);
                Assert.EndsWith(".json", savedTo, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("execute-csharp", Path.GetFileName(savedTo), StringComparison.Ordinal);
                Assert.True(File.Exists(savedTo));
                Assert.Equal(payload, File.ReadAllText(savedTo, Encoding.UTF8));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Guard_UsesTxtExtension_ForNonJsonPayload()
        {
            string tempDir = CreateTempDir();
            try
            {
                string outDir = Path.Combine(tempDir, "outputs");
                var guard = new McpOutputGuard(outDir, maxChars: 600);
                string payload = "Plain text log:\n" + new string('A', 2000);

                string guarded = guard.Guard(payload, "query_elements");
                JsonNode envelope = JsonNode.Parse(guarded)!;
                string savedTo = envelope["savedTo"]!.GetValue<string>();

                Assert.EndsWith(".txt", savedTo, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(payload, File.ReadAllText(savedTo, Encoding.UTF8));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Guard_DoesNotSplitUtf16SurrogatePairs()
        {
            string tempDir = CreateTempDir();
            try
            {
                string outDir = Path.Combine(tempDir, "outputs");
                var guard = new McpOutputGuard(outDir, maxChars: 600, headChars: 101, tailChars: 101);
                // Repeated 2-char UTF-16 surrogate pair (😀) guarantees odd slice boundaries land mid-pair.
                string payload = string.Concat(System.Linq.Enumerable.Repeat("😀", 1000));

                string guarded = guard.Guard(payload, "execute_csharp");
                JsonNode envelope = JsonNode.Parse(guarded)!;
                string head = envelope["previewHead"]!.GetValue<string>();
                string tail = envelope["previewTail"]!.GetValue<string>();

                Assert.False(char.IsHighSurrogate(head[^1]));
                Assert.False(char.IsLowSurrogate(tail[0]));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Cleanup_RemovesExpiredAndExcessSpillFilesOnly()
        {
            string tempDir = CreateTempDir();
            try
            {
                string outDir = Path.Combine(tempDir, "outputs");
                Directory.CreateDirectory(outDir);
                var guard = new McpOutputGuard(outDir, maxAge: TimeSpan.FromDays(3), maxFiles: 2);
                DateTime now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

                string expired = Path.Combine(outDir, "old.json");
                File.WriteAllText(expired, "{}");
                File.SetLastWriteTimeUtc(expired, now.AddDays(-5));

                string otherExt = Path.Combine(outDir, "keep.md");
                File.WriteAllText(otherExt, "keep");
                File.SetLastWriteTimeUtc(otherExt, now.AddDays(-10));

                string subDir = Path.Combine(outDir, "nested");
                Directory.CreateDirectory(subDir);
                string nestedFile = Path.Combine(subDir, "keep.json");
                File.WriteAllText(nestedFile, "{}");
                File.SetLastWriteTimeUtc(nestedFile, now.AddDays(-10));

                string f1 = Path.Combine(outDir, "f1.json");
                string f2 = Path.Combine(outDir, "f2.txt");
                string f3 = Path.Combine(outDir, "f3.json");
                File.WriteAllText(f1, "{}");
                File.WriteAllText(f2, "txt");
                File.WriteAllText(f3, "{}");
                File.SetLastWriteTimeUtc(f1, now.AddMinutes(-30));
                File.SetLastWriteTimeUtc(f2, now.AddMinutes(-20));
                File.SetLastWriteTimeUtc(f3, now.AddMinutes(-10));

                int deleted = guard.Cleanup(utcNow: now);

                Assert.Equal(2, deleted); // expired + oldest (f1)
                Assert.False(File.Exists(expired));
                Assert.False(File.Exists(f1));
                Assert.True(File.Exists(f2));
                Assert.True(File.Exists(f3));
                Assert.True(File.Exists(otherExt));
                Assert.True(File.Exists(nestedFile));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void FormatMcpTextResult_And_FormatScriptResultWithImage_GuardTextWhilePreservingImageBlock()
        {
            string tempDir = CreateTempDir();
            try
            {
                string outDir = Path.Combine(tempDir, "outputs");
                var guard = new McpOutputGuard(outDir, maxChars: 800, headChars: 200, tailChars: 100);
                McpToolContext context = CreateToolContext(tempDir, guard);

                using (context.PushToolName("query_sql"))
                {
                    JsonRpcResponse textResp = context.FormatMcpTextResult(1, "{\"rows\":[\"" + new string('z', 2500) + "\"]}");
                    var textNode = JsonNode.Parse(JsonSerializer.Serialize(textResp.Result!, textResp.Result!.GetType()))!;
                    string guardedText = textNode["content"]![0]!["text"]!.GetValue<string>();
                    JsonNode envelope = JsonNode.Parse(guardedText)!;
                    Assert.True(envelope["truncated"]!.GetValue<bool>());
                    Assert.Equal("query_sql", envelope["tool"]!.GetValue<string>());
                }

                var scriptResult = new ExecuteScriptResult
                {
                    Success = true,
                    ConsoleOutput = new string('L', 3000),
                    Images = new List<ScriptImageRecord>
                    {
                        new()
                        {
                            MimeType = "image/png",
                            Base64Data = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAAB",
                            ViewName = "Level 1",
                            Width = 100,
                            Height = 100
                        }
                    }
                };

                JsonRpcResponse imgResp = ExecuteCSharpTool.FormatScriptResult(context, 2, scriptResult);
                var imgNode = JsonNode.Parse(JsonSerializer.Serialize(imgResp.Result!, imgResp.Result!.GetType()))!;
                JsonArray content = imgNode["content"]!.AsArray();
                Assert.Equal(2, content.Count);
                Assert.Equal("image", content[0]!["type"]!.GetValue<string>());
                Assert.Equal("iVBORw0KGgoAAAANSUhEUgAAAAEAAAAB", content[0]!["data"]!.GetValue<string>());
                Assert.Equal("text", content[1]!["type"]!.GetValue<string>());

                JsonNode scriptEnvelope = JsonNode.Parse(content[1]!["text"]!.GetValue<string>())!;
                Assert.True(scriptEnvelope["truncated"]!.GetValue<bool>());
                Assert.Equal("execute_csharp", scriptEnvelope["tool"]!.GetValue<string>());
                Assert.True(File.Exists(scriptEnvelope["savedTo"]!.GetValue<string>()));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
