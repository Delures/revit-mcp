using System;
using System.Collections.Generic;
using System.Diagnostics;
using RevitMCP.Plugin.Commands;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Scripting
{
    /// <summary>
    /// Plugin-side implementation of <see cref="IRevitToolsFacade"/> executing registered commands
    /// directly inside the active Revit UI-thread script context.
    /// </summary>
    public sealed class RevitToolsFacade : RevitToolsFacadeBase
    {
        private readonly IRevitScriptContext _context;
        private readonly PluginCommandRegistry _registry;

        public RevitToolsFacade(IRevitScriptContext context, PluginCommandRegistry registry)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        }

        protected override bool TryResolveRequestType(string toolName, out Type requestType)
        {
            if (_registry.TryGetCommand(toolName, out IPluginCommand? cmd) && cmd != null)
            {
                requestType = cmd.RequestType;
                return true;
            }

            return base.TryResolveRequestType(toolName, out requestType);
        }

        protected override object? ExecuteCore(string toolName, object request, bool throwOnError)
        {
            if (!_registry.TryGetCommand(toolName, out IPluginCommand? command) || command == null)
            {
                string available = string.Join(", ", _registry.GetMethodNames());
                throw new ArgumentException($"Unknown Revit tool '{toolName}'. Available: {available}.", nameof(toolName));
            }

            var sw = Stopwatch.StartNew();
            object result;
            try
            {
                result = command.Execute(_context, request);
            }
            catch (Exception ex)
            {
                sw.Stop();
                _context.RecordToolCall(new ScriptToolCallRecord
                {
                    Tool = command.Method,
                    Success = false,
                    DurationMs = sw.ElapsedMilliseconds,
                    ErrorMessage = $"{ex.GetType().Name}: {ex.Message}"
                });
                throw;
            }

            sw.Stop();
            PluginCommandOutcome outcome = command.InspectOutcome(result);

            int? affectedCount = outcome.AffectedElementIds != null && outcome.AffectedElementIds.Count > 0
                ? outcome.AffectedElementIds.Count
                : (int?)null;

            _context.RecordToolCall(new ScriptToolCallRecord
            {
                Tool = command.Method,
                Success = outcome.Success,
                DurationMs = sw.ElapsedMilliseconds,
                AffectedCount = affectedCount,
                ErrorMessage = outcome.Success ? null : outcome.ErrorMessage
            });

            if (outcome.AffectedElementIds != null && outcome.AffectedElementIds.Count > 0)
            {
                _context.AddAffectedElements(outcome.AffectedElementIds);
            }

            if (outcome.Warnings != null && outcome.Warnings.Count > 0)
            {
                MergeWarnings(outcome.Warnings);
            }

            if (result is ExportViewImageResult img &&
                img.Success &&
                !string.IsNullOrEmpty(img.Base64Data))
            {
                _context.AddImage(new ScriptImageRecord
                {
                    MimeType = string.IsNullOrWhiteSpace(img.MimeType) ? "image/png" : img.MimeType,
                    Base64Data = img.Base64Data,
                    ViewName = img.ViewName,
                    Width = img.Width,
                    Height = img.Height
                });
            }

            if (!outcome.Success && (throwOnError || ThrowOnError))
            {
                throw new ScriptToolCallException(
                    command.Method,
                    outcome.ErrorCode,
                    outcome.ErrorMessage ?? $"Tool '{command.Method}' failed.",
                    result);
            }

            return result;
        }

        private void MergeWarnings(IReadOnlyList<WarningRecord> warnings)
        {
            IReadOnlyList<WarningRecord> existing = _context.GetWarnings();
            foreach (WarningRecord warning in warnings)
            {
                if (warning == null) continue;

                bool duplicate = false;
                foreach (WarningRecord current in existing)
                {
                    if (string.Equals(current.DefinitionId, warning.DefinitionId, StringComparison.Ordinal) &&
                        string.Equals(current.Message, warning.Message, StringComparison.Ordinal))
                    {
                        duplicate = true;
                        break;
                    }
                }

                if (!duplicate)
                {
                    _context.AddWarning(warning);
                }
            }
        }
    }
}
