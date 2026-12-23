using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RevitMCP.Shared.Session;

namespace RevitMCP.App.Services
{
    public static class RevitSelectionClient
    {
        private static readonly UTF8Encoding Utf8NoBom = new(false);

        public static async Task<(bool Ok, string? Error)> SelectElementsAsync(int? processId, List<long> elementIds)
        {
            if (elementIds == null || elementIds.Count == 0)
            {
                return (false, "No elements to select.");
            }

            List<RevitSessionInfo> sessions = SessionRegistry.GetActiveSessions();
            RevitSessionInfo? target = processId.HasValue
                ? sessions.FirstOrDefault(s => s.ProcessId == processId.Value)
                : sessions.FirstOrDefault();

            if (target == null)
            {
                return (false, "Target Revit instance is not running.");
            }

            try
            {
                using var pipe = new NamedPipeClientStream(".", target.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(1500).ConfigureAwait(false);

                var rpcRequest = new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "manage_selection",
                    @params = new
                    {
                        Action = "set",
                        ElementIds = elementIds
                    }
                };

                string payload = JsonSerializer.Serialize(rpcRequest) + "\n";
                byte[] bytes = Utf8NoBom.GetBytes(payload);
                await pipe.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                await pipe.FlushAsync().ConfigureAwait(false);

                using var reader = new StreamReader(pipe, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                string? responseLine = await reader.ReadLineAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(responseLine))
                {
                    return (true, null);
                }

                using JsonDocument doc = JsonDocument.Parse(responseLine);
                if (doc.RootElement.TryGetProperty("error", out JsonElement errEl) &&
                    errEl.ValueKind == JsonValueKind.Object &&
                    errEl.TryGetProperty("message", out JsonElement msgEl))
                {
                    return (false, msgEl.GetString());
                }

                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }
    }
}
