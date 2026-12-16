using System;
using System.Collections.Generic;
using RevitMCP.Plugin.Scripting;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Commands
{
    public sealed class PluginCommandOutcome
    {
        public bool Success { get; set; } = true;
        public IReadOnlyList<long>? AffectedElementIds { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public IReadOnlyList<WarningRecord>? Warnings { get; set; }
    }

    public interface IPluginCommand
    {
        string Method { get; }
        Type RequestType { get; }
        Type ResultType { get; }
        bool IsReadOnly { get; }

        object Execute(IRevitScriptContext ctx, object request);
        PluginCommandOutcome InspectOutcome(object result);
    }

    public sealed class PluginCommand<TRequest, TResult> : IPluginCommand
        where TRequest : class, new()
        where TResult : class
    {
        private readonly Func<IRevitScriptContext, TRequest, TResult> _executor;
        private readonly Func<TResult, PluginCommandOutcome> _outcomeInspector;

        public PluginCommand(
            string method,
            bool isReadOnly,
            Func<IRevitScriptContext, TRequest, TResult> executor,
            Func<TResult, PluginCommandOutcome>? outcomeInspector = null)
        {
            if (string.IsNullOrWhiteSpace(method)) throw new ArgumentException("Method name is required.", nameof(method));
            Method = method;
            IsReadOnly = isReadOnly;
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
            _outcomeInspector = outcomeInspector ?? (_ => new PluginCommandOutcome { Success = true });
        }

        public string Method { get; }
        public Type RequestType => typeof(TRequest);
        public Type ResultType => typeof(TResult);
        public bool IsReadOnly { get; }

        public object Execute(IRevitScriptContext ctx, object request)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            TRequest typedRequest = request as TRequest ?? new TRequest();
            return _executor(ctx, typedRequest);
        }

        public PluginCommandOutcome InspectOutcome(object result)
        {
            if (result is TResult typedResult)
            {
                return _outcomeInspector(typedResult);
            }

            return new PluginCommandOutcome
            {
                Success = false,
                ErrorMessage = $"Unexpected result type '{result?.GetType().Name ?? "null"}' for command '{Method}'."
            };
        }
    }
}
