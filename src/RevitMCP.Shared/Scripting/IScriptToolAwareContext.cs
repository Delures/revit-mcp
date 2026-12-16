using System.Collections.Generic;

namespace RevitMCP.Shared.Scripting
{
    /// <summary>
    /// Extended script execution context providing access to the in-script <see cref="IRevitToolsFacade"/>
    /// plus step tracing and captured image tracking.
    /// Kept separate from <see cref="IScriptExecutionContext"/> so simple warning collectors remain unaffected.
    /// </summary>
    public interface IScriptToolAwareContext : IScriptExecutionContext
    {
        IRevitToolsFacade Tools { get; }

        void RecordToolCall(ScriptToolCallRecord record);
        IReadOnlyList<ScriptToolCallRecord> GetToolCalls();

        void AddImage(ScriptImageRecord image);
        IReadOnlyList<ScriptImageRecord> GetImages();
    }
}
