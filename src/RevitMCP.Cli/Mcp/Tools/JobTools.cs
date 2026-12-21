using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class GetJobStatusTool : IMcpTool
    {
        private readonly McpJobManager _jobManager;

        public GetJobStatusTool(McpJobManager jobManager)
        {
            _jobManager = jobManager ?? throw new ArgumentNullException(nameof(jobManager));
        }

        public string Name => "get_job_status";

        public string Description =>
            "Wait for and retrieve the status or final result of a background job started when a long-running tool call exceeded " +
            "the synchronous timeout. Polls up to waitSeconds (default 20, range 0-50) and returns either the completed tool result " +
            "or an updated 'running' status with jobId.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                jobId = new
                {
                    type = "string",
                    description = "Background job ID returned by a running tool response."
                },
                waitSeconds = new
                {
                    type = "integer",
                    description = "Maximum seconds to wait for job completion before returning status (default 20, range 0-50)."
                }
            },
            required = new[] { "jobId" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string? jobId = arguments?["jobId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(jobId))
            {
                return context.FormatMcpErrorResult(idValue, "jobId is required.");
            }

            int waitSeconds = 20;
            if (arguments?["waitSeconds"] is JsonValue waitNode && waitNode.TryGetValue(out int parsedWait))
            {
                waitSeconds = Math.Clamp(parsedWait, 0, 50);
            }

            if (!_jobManager.TryGetJob(jobId.Trim(), out var job) || job == null)
            {
                return context.FormatMcpErrorResult(idValue, $"Background job '{jobId}' was not found. It may have expired or never existed.");
            }

            if (!job.IsCompleted && waitSeconds > 0)
            {
                var (completed, blockingDialogs) = await _jobManager
                    .WaitForJobAsync(job, TimeSpan.FromSeconds(waitSeconds), cancellationToken)
                    .ConfigureAwait(false);

                if (!completed && blockingDialogs.Count > 0)
                {
                    return job.BuildModalBlockedResponseFor(idValue, context, blockingDialogs);
                }
            }

            return job.BuildResponseFor(idValue, context);
        }
    }

    public class CancelJobTool : IMcpTool
    {
        private readonly McpJobManager _jobManager;

        public CancelJobTool(McpJobManager jobManager)
        {
            _jobManager = jobManager ?? throw new ArgumentNullException(nameof(jobManager));
        }

        public string Name => "cancel_job";

        public string Description =>
            "Cancel a running background job by jobId and return its updated status.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                jobId = new
                {
                    type = "string",
                    description = "Background job ID to cancel."
                }
            },
            required = new[] { "jobId" }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string? jobId = arguments?["jobId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(jobId))
            {
                return Task.FromResult(context.FormatMcpErrorResult(idValue, "jobId is required."));
            }

            if (!_jobManager.TryGetJob(jobId.Trim(), out var job) || job == null)
            {
                return Task.FromResult(context.FormatMcpErrorResult(idValue, $"Background job '{jobId}' was not found."));
            }

            if (job.IsCompleted)
            {
                string doneJson = JsonSerializer.Serialize(new
                {
                    status = job.StatusString,
                    jobId = job.JobId,
                    toolName = job.ToolName,
                    canceled = false,
                    elapsedSeconds = Math.Round(job.Elapsed.TotalSeconds, 1),
                    message = $"Job '{job.JobId}' had already finished with status '{job.StatusString}'."
                }, context.JsonOptions);
                return Task.FromResult(context.FormatMcpTextResult(idValue, doneJson));
            }

            bool canceled = job.Cancel();
            string json = JsonSerializer.Serialize(new
            {
                status = job.StatusString,
                jobId = job.JobId,
                toolName = job.ToolName,
                canceled,
                elapsedSeconds = Math.Round(job.Elapsed.TotalSeconds, 1),
                message = canceled
                    ? $"Cancellation requested for background job '{job.JobId}' ({job.ToolName})."
                    : $"Could not cancel background job '{job.JobId}'."
            }, context.JsonOptions);

            return Task.FromResult(context.FormatMcpTextResult(idValue, json));
        }
    }
}
