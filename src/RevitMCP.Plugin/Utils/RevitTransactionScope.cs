using System;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Failures;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Utils
{
    /// <summary>
    /// Unified handle wrapping either a top-level <see cref="Transaction"/> or a nested
    /// <see cref="SubTransaction"/> when <see cref="Document.IsModifiable"/> is already true.
    /// </summary>
    public sealed class RevitTransactionHandle : IDisposable
    {
        private readonly Transaction? _transaction;
        private readonly SubTransaction? _subTransaction;

        private RevitTransactionHandle(Transaction transaction)
        {
            _transaction = transaction;
        }

        private RevitTransactionHandle(SubTransaction subTransaction)
        {
            _subTransaction = subTransaction;
        }

        public bool IsSubTransaction => _subTransaction != null;

        public static RevitTransactionHandle Start(
            Document doc,
            string transactionName,
            IScriptExecutionContext? warningContext = null)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));

            if (doc.IsModifiable)
            {
                var sub = new SubTransaction(doc);
                sub.Start();
                return new RevitTransactionHandle(sub);
            }

            var tx = new Transaction(doc, string.IsNullOrWhiteSpace(transactionName) ? "Revit MCP" : transactionName);
            var failureOptions = tx.GetFailureHandlingOptions();
            failureOptions.SetFailuresPreprocessor(
                warningContext != null ? new SmartFailuresPreprocessor(warningContext) : new SmartFailuresPreprocessor());
            failureOptions.SetClearAfterRollback(true);
            tx.SetFailureHandlingOptions(failureOptions);
            tx.Start();
            return new RevitTransactionHandle(tx);
        }

        public TransactionStatus GetStatus()
        {
            return _transaction != null ? _transaction.GetStatus() : _subTransaction!.GetStatus();
        }

        public bool HasStarted()
        {
            return _transaction != null ? _transaction.HasStarted() : _subTransaction!.HasStarted();
        }

        public bool HasEnded()
        {
            return _transaction != null ? _transaction.HasEnded() : _subTransaction!.HasEnded();
        }

        public TransactionStatus Commit()
        {
            return _transaction != null ? _transaction.Commit() : _subTransaction!.Commit();
        }

        public TransactionStatus RollBack()
        {
            return _transaction != null ? _transaction.RollBack() : _subTransaction!.RollBack();
        }

        public void Dispose()
        {
            _transaction?.Dispose();
            _subTransaction?.Dispose();
        }

        public static string FormatCommitFailure(TransactionStatus status, IScriptExecutionContext? warningContext)
        {
            string baseMessage = $"Revit transaction did not commit (status: {status}).";
            if (warningContext == null)
            {
                return baseMessage;
            }

            var warnings = warningContext.GetWarnings();
            if (warnings == null || warnings.Count == 0)
            {
                return baseMessage;
            }

            var errorMessages = warnings
                .Where(w => string.Equals(w.Severity, "Error", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(w.Message))
                .Select(w => w.Message)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (errorMessages.Count == 0)
            {
                errorMessages = warnings
                    .Where(w => !string.IsNullOrWhiteSpace(w.Message))
                    .Select(w => w.Message)
                    .Distinct(StringComparer.Ordinal)
                    .Take(3)
                    .ToList();
            }

            return errorMessages.Count > 0
                ? $"{baseMessage} Revit failures: {string.Join("; ", errorMessages)}"
                : baseMessage;
        }
    }

    /// <summary>
    /// Runs work inside a <see cref="Transaction"/> when the document is idle, or a
    /// <see cref="SubTransaction"/> when the caller already has an open transaction.
    /// </summary>
    public static class RevitTransactionScope
    {
        public static void Execute(
            Document doc,
            string transactionName,
            IScriptExecutionContext? warningContext,
            Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            Execute(doc, transactionName, warningContext, () =>
            {
                action();
                return true;
            });
        }

        public static T Execute<T>(
            Document doc,
            string transactionName,
            IScriptExecutionContext? warningContext,
            Func<T> action)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));
            if (action == null) throw new ArgumentNullException(nameof(action));

            using (var scope = RevitTransactionHandle.Start(doc, transactionName, warningContext))
            {
                try
                {
                    T result = action();
                    if (scope.GetStatus() == TransactionStatus.Started)
                    {
                        scope.Commit();
                    }
                    return result;
                }
                catch
                {
                    if (scope.HasStarted() && !scope.HasEnded())
                    {
                        scope.RollBack();
                    }
                    throw;
                }
            }
        }
    }
}
