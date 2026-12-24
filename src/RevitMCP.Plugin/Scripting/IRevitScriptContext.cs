using System;
using System.Collections.Generic;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Scripting
{
    public interface IRevitScriptContext : IScriptToolAwareContext
    {
        UIApplication App { get; }
        Application Application { get; }
        UIDocument? UIDoc { get; }
        Document? Doc { get; }
        bool DryRun { get; }
        bool IsInTransactionOrGroup { get; }

        void UseDocument(Document? doc);

        T WithTransaction<T>(string transactionName, Func<T> action);
        void WithTransaction(string transactionName, Action action);
        T WithTransaction<T>(Func<T> action);
        void WithTransaction(Action action);

        T WithTransactionGroup<T>(string groupName, Func<T> action);
        void WithTransactionGroup(string groupName, Action action);

        void AddAffectedElements(IEnumerable<ElementId> elementIds);
        void ReportProgress(double? progress, string? message = null);
    }
}
