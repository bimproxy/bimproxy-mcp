// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;

namespace BIMproxy.Revit.Tools;

public sealed partial class WriteContext<TRequest>
{
    /// <summary>
    /// Processes <paramref name="items"/> in internal chunks (default 100) inside the call's <c>TransactionGroup</c>, opening
    /// one sub-transaction per chunk, reporting progress between chunks, and observing cancellation before and after each
    /// chunk.
    /// </summary>
    public void RunInChunks<TItem>(
        IReadOnlyList<TItem> items,
        string transactionName,
        Action<IReadOnlyList<TItem>> processChunk,
        int chunkSize = DefaultChunkSize)
    {
        if (items is null)
        {
            throw new ArgumentNullException(nameof(items));
        }

        if (string.IsNullOrWhiteSpace(transactionName))
        {
            throw new ArgumentException("Transaction name must not be empty.", nameof(transactionName));
        }

        if (processChunk is null)
        {
            throw new ArgumentNullException(nameof(processChunk));
        }

        WriteChunks.Execute(
            items,
            (chunk, chunkIndex, chunkCount) =>
            {
                string txName = chunkCount == 1
                    ? transactionName
                    : string.Format(CultureInfo.InvariantCulture, "{0} ({1}/{2})", transactionName, chunkIndex + 1, chunkCount);
                Transaction(txName, () => processChunk(chunk));
            },
            Report,
            CancellationToken,
            chunkSize);
    }

    /// <summary>
    /// Opens one sub-transaction inside the call's <c>TransactionGroup</c>, executes <paramref name="body"/>, and commits it.
    /// Refuses execution outside <c>Apply</c> or nested inside another transaction.
    /// </summary>
    public void Transaction(string name, Action body)
    {
        if (body is null)
        {
            throw new ArgumentNullException(nameof(body));
        }

        _ = Transaction(name, () =>
        {
            body();
            return 0;
        });
    }

    /// <summary>
    /// Opens one sub-transaction inside the call's <c>TransactionGroup</c>, executes <paramref name="body"/>, and commits it.
    /// Refuses execution outside <c>Apply</c> or nested inside another transaction.
    /// </summary>
    public T Transaction<T>(string name, Func<T> body)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Transaction name must not be empty.", nameof(name));
        }

        if (body is null)
        {
            throw new ArgumentNullException(nameof(body));
        }

        if (!_inApply)
        {
            throw new InvalidOperationException("WriteContext.Transaction may only be called during Apply, never during Plan.");
        }

        if (_inTransaction)
        {
            throw new InvalidOperationException("Nested transactions are not allowed inside WriteContext.Transaction.");
        }

        if (_host is not null)
        {
            _inTransaction = true;
            try
            {
                T hostResult = _host.RunTransaction(name, _configureTransaction, body);
                CommittedTransactionCount++;
                return hostResult;
            }
            finally
            {
                _inTransaction = false;
            }
        }

        return ExecuteLocalTransaction(name, additionalConfigure: null, body);
    }

    private T ExecuteLocalTransaction<T>(string name, Action<Transaction>? additionalConfigure, Func<T> body)
    {
        Document document = Document.Document;
        if (document.IsModifiable)
        {
            throw new InvalidOperationException("A Revit transaction is already open on this document outside WriteContext.Transaction.");
        }

        CancellationToken.ThrowIfCancellationRequested();

        _inTransaction = true;
        try
        {
            var failureHandler = new BimproxyFailureHandler(FailurePolicy);
            using var transaction = new Transaction(document, name);
            if (transaction.Start() != TransactionStatus.Started)
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit refused to start a transaction.",
                    "Check that the document is editable and not in an active Revit command, then retry.");
            }

            ReachedTransaction = true;
            failureHandler.AttachTo(transaction);
            _configureTransaction(transaction);
            additionalConfigure?.Invoke(transaction);
            try
            {
                T result = body();
                _dialogWatch?.ThrowIfDialogShown();
                CancellationToken.ThrowIfCancellationRequested();

                TransactionStatus commitStatus = transaction.Commit();
                _dialogWatch?.ThrowIfDialogShown();

                RecordFailures(failureHandler);
                if (commitStatus != TransactionStatus.Committed)
                {
                    throw new BimproxyException(
                        ErrorCodes.RevitFailure,
                        "Revit rolled back the transaction during commit.",
                        "Inspect the error details or check the model constraints before retrying.");
                }

                ReportWarnings(failureHandler);
                CommittedTransactionCount++;
                return result;
            }
            catch
            {
                if (transaction.GetStatus() == TransactionStatus.Started)
                {
                    _ = transaction.RollBack();
                }

                throw;
            }
        }
        finally
        {
            _inTransaction = false;
        }
    }

    // Keeps what Revit raised in the transaction, and throws when it was an error (or a warning the policy does not keep).
    private void RecordFailures(BimproxyFailureHandler failureHandler)
    {
        foreach (RevitFailureRecord handled in failureHandler.HandledWarnings)
        {
            RaisedFailures.Add(new LastWriteFailure(handled.Severity, Handled: true, handled.Description, handled.ElementIds, BatchStep, handled.FailureId, handled.FailureName, handled.Kept));
        }

        foreach (RevitFailureRecord blocking in failureHandler.BlockingFailures)
        {
            RaisedFailures.Add(new LastWriteFailure(blocking.Severity, Handled: false, blocking.Description, blocking.ElementIds, BatchStep, blocking.FailureId, blocking.FailureName));
        }

        if (failureHandler.BlockingFailures.Count > 0)
        {
            throw FailureClassifier.CreateBlockingException(
                failureHandler.BlockingFailures,
                WorksharingCheck.OwnedByOtherFailureIds,
                WorksharingCheck.OutOfDateFailureIds);
        }
    }

    private void ReportWarnings(BimproxyFailureHandler failureHandler)
    {
        foreach (RevitFailureRecord warning in failureHandler.HandledWarnings)
        {
            WarnRevit(warning);
        }
    }

    /// <summary>
    /// Edits <paramref name="sketch"/> in place inside the call's <c>TransactionGroup</c>: starts a <c>SketchEditScope</c>,
    /// opens one transaction inside it for <paramref name="body"/>, and commits the scope. Any exception cancels the scope.
    /// Refused in <c>Plan</c>, inside another transaction and inside <c>execute_batch</c> (the scope cannot nest in a step's
    /// transaction).
    /// </summary>
    /// <param name="name">Name of the scope and of its transaction</param>
    /// <param name="sketch">The sketch of the floor, ceiling, roof or wall</param>
    /// <param name="body">Edits the sketch with the model curves; it receives the document and the sketch</param>
    public T SketchEdit<T>(string name, Sketch sketch, Func<Document, Sketch, T> body)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("The name must not be empty.", nameof(name));
        }

        if (sketch is null)
        {
            throw new ArgumentNullException(nameof(sketch));
        }

        if (body is null)
        {
            throw new ArgumentNullException(nameof(body));
        }

        if (!_inApply)
        {
            throw new InvalidOperationException("WriteContext.SketchEdit may only be called during Apply, never during Plan.");
        }

        if (_inTransaction)
        {
            throw new InvalidOperationException("A sketch edit cannot start inside a transaction.");
        }

        if (_host is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "edit_sketch cannot run as a step of execute_batch: Revit starts a sketch edit outside any transaction.",
                "Call edit_sketch on its own.");
        }

        Document document = Document.Document;
        if (document.IsModifiable)
        {
            throw new InvalidOperationException("A Revit transaction is already open on this document outside WriteContext.Transaction.");
        }

        CancellationToken.ThrowIfCancellationRequested();

        _inTransaction = true;
        try
        {
            var failureHandler = new BimproxyFailureHandler(FailurePolicy);
            using var scope = new SketchEditScope(document, name);
            StartSketchEdit(scope, sketch.Id);
            ReachedTransaction = true;

            bool committed = false;
            try
            {
                T result;
                using (var transaction = new Transaction(document, name))
                {
                    if (transaction.Start() != TransactionStatus.Started)
                    {
                        throw new BimproxyException(ErrorCodes.RevitFailure, "Revit refused to start a transaction.", "Check that the document is editable, then retry.");
                    }

                    failureHandler.AttachTo(transaction);
                    _configureTransaction(transaction);
                    try
                    {
                        result = body(document, sketch);
                        _dialogWatch?.ThrowIfDialogShown();
                        CancellationToken.ThrowIfCancellationRequested();
                        TransactionStatus status = transaction.Commit();
                        if (status != TransactionStatus.Committed)
                        {
                            RecordFailures(failureHandler);
                            throw new BimproxyException(ErrorCodes.RevitFailure, "Revit rolled back the sketch edit.", "Check that the new loops are closed, simple and fit the element.");
                        }
                    }
                    catch
                    {
                        if (transaction.GetStatus() == TransactionStatus.Started)
                        {
                            _ = transaction.RollBack();
                        }

                        throw;
                    }
                }

                scope.Commit(failureHandler);
                committed = true;
                _dialogWatch?.ThrowIfDialogShown();
                RecordFailures(failureHandler);
                ReportWarnings(failureHandler);
                CommittedTransactionCount++;
                return result;
            }
            catch
            {
                if (!committed)
                {
                    scope.Cancel();
                }

                throw;
            }
        }
        finally
        {
            _inTransaction = false;
        }
    }

    private static void StartSketchEdit(SketchEditScope scope, ElementId sketchId)
    {
        try
        {
            if (!scope.IsSketchEditingSupported(sketchId))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit does not allow this sketch to be edited.", "Edit the sketch in Revit.");
            }

            scope.Start(sketchId);
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to start the sketch edit: " + ex.Message,
                "Close any edit mode open in Revit, then retry.",
                ex);
        }
    }
}
