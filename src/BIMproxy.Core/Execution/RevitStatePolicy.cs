// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Execution;

/// <summary>Immutable snapshot of the Revit application states observed by the state monitor.</summary>
/// <param name="ActiveDialogId">Technical identifier of the open modal dialog, or null when none is known.</param>
/// <param name="SynchronizingDocumentIds">Opaque ids of documents currently synchronizing with central.</param>
public sealed record RevitStateSnapshot(string? ActiveDialogId, IReadOnlyCollection<string> SynchronizingDocumentIds)
{
    /// <summary>Gets an empty snapshot representing an idle Revit session.</summary>
    public static RevitStateSnapshot Idle { get; } = new(null, Array.Empty<string>());

    /// <summary>Gets a value indicating whether a modal dialog is currently known to be open.</summary>
    public bool HasActiveDialog => !string.IsNullOrEmpty(ActiveDialogId);

    /// <summary>Gets a value indicating whether at least one document is currently synchronizing with central.</summary>
    public bool IsAnyDocumentSynchronizing => SynchronizingDocumentIds.Count > 0;

    /// <summary>Returns whether the given document is currently synchronizing with central.</summary>
    /// <param name="documentId">Opaque document id.</param>
    /// <returns>True when the document is synchronizing.</returns>
    public bool IsDocumentSynchronizing(string documentId) =>
        SynchronizingDocumentIds.Contains(documentId, StringComparer.Ordinal);
}

/// <summary>
/// Thread-safe, Revit-independent state tracker fed by Revit events (dialogs, idling, worksharing sync).
/// </summary>
public sealed class RevitStateTracker
{
    private const int MaxTechnicalIdLength = 128;

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _synchronizing = new(StringComparer.Ordinal);
    private string? _activeDialogId;

    /// <summary>Gets a value indicating whether a modal dialog is currently recorded as open.</summary>
    public bool HasActiveDialog
    {
        get
        {
            lock (_gate)
            {
                return _activeDialogId is not null;
            }
        }
    }

    /// <summary>Records that Revit is showing a modal dialog.</summary>
    /// <param name="dialogId">Technical dialog identifier reported by Revit, or null/empty when unavailable.</param>
    /// <param name="fallbackId">Technical fallback identifier used when <paramref name="dialogId"/> is empty.</param>
    public void RecordDialog(string? dialogId, string fallbackId = "UnknownDialog")
    {
        string sanitized = SanitizeTechnicalId(dialogId, fallbackId);
        lock (_gate)
        {
            _activeDialogId = sanitized;
        }
    }

    /// <summary>Clears any recorded modal dialog (called when Revit returns to idle or executes a queue callback).</summary>
    public void ClearDialog()
    {
        lock (_gate)
        {
            _activeDialogId = null;
        }
    }

    /// <summary>Marks a document as currently synchronizing with central (reference-counted for overlapping operations).</summary>
    /// <param name="documentId">Opaque document id.</param>
    public void BeginSynchronizing(string documentId)
    {
        if (string.IsNullOrEmpty(documentId))
        {
            return;
        }

        lock (_gate)
        {
            _synchronizing[documentId] = _synchronizing.TryGetValue(documentId, out int count) ? count + 1 : 1;
        }
    }

    /// <summary>Marks one synchronizing operation for a document as finished.</summary>
    /// <param name="documentId">Opaque document id.</param>
    public void EndSynchronizing(string documentId)
    {
        if (string.IsNullOrEmpty(documentId))
        {
            return;
        }

        lock (_gate)
        {
            if (!_synchronizing.TryGetValue(documentId, out int count))
            {
                return;
            }

            if (count <= 1)
            {
                _synchronizing.Remove(documentId);
            }
            else
            {
                _synchronizing[documentId] = count - 1;
            }
        }
    }

    /// <summary>Clears all tracked per-document state when a document closes.</summary>
    /// <param name="documentId">Opaque document id.</param>
    public void ClearDocument(string documentId)
    {
        if (string.IsNullOrEmpty(documentId))
        {
            return;
        }

        lock (_gate)
        {
            _synchronizing.Remove(documentId);
        }
    }

    /// <summary>Returns whether a specific document is currently synchronizing.</summary>
    /// <param name="documentId">Opaque document id.</param>
    /// <returns>True when synchronizing.</returns>
    public bool IsDocumentSynchronizing(string documentId)
    {
        if (string.IsNullOrEmpty(documentId))
        {
            return false;
        }

        lock (_gate)
        {
            return _synchronizing.ContainsKey(documentId);
        }
    }

    /// <summary>Returns an immutable snapshot of the current tracked state.</summary>
    /// <returns>The snapshot.</returns>
    public RevitStateSnapshot Snapshot()
    {
        lock (_gate)
        {
            string[] syncing = _synchronizing.Count == 0
                ? Array.Empty<string>()
                : _synchronizing.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray();
            return new RevitStateSnapshot(_activeDialogId, syncing);
        }
    }

    /// <summary>Sanitizes a technical identifier (strips control characters, trims, bounds length).</summary>
    /// <param name="raw">Raw technical identifier.</param>
    /// <param name="fallback">Fallback identifier when <paramref name="raw"/> is empty.</param>
    /// <returns>A non-empty technical string.</returns>
    public static string SanitizeTechnicalId(string? raw, string fallback)
    {
        string safeFallback = string.IsNullOrWhiteSpace(fallback) ? "UnknownDialog" : fallback.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return safeFallback;
        }

        var builder = new StringBuilder(Math.Min(raw!.Length, MaxTechnicalIdLength));
        foreach (char c in raw.Trim())
        {
            if (char.IsControl(c))
            {
                continue;
            }

            builder.Append(c);
            if (builder.Length == MaxTechnicalIdLength)
            {
                break;
            }
        }

        return builder.Length == 0 ? safeFallback : builder.ToString();
    }
}

/// <summary>Document-level state read on Revit's main thread right before running a tool handler.</summary>
/// <param name="DocumentId">Opaque document id.</param>
/// <param name="IsFamilyDocument">Whether the document is a Revit family (<c>.rfa</c>).</param>
/// <param name="IsReadOnly">Whether Revit reports <c>Document.IsReadOnly</c>.</param>
/// <param name="ActiveEditMode">Technical edit mode name (e.g. <c>Sketch</c>, <c>Group</c>), or null when none.</param>
/// <param name="IsSynchronizing">Whether the document is currently synchronizing with central.</param>
public sealed record DocumentStateSnapshot(
    string DocumentId,
    bool IsFamilyDocument,
    bool IsReadOnly,
    string? ActiveEditMode,
    bool IsSynchronizing);

/// <summary>
/// Pure decision and error-mapping rules for incompatible Revit states.
/// Never includes model text in messages, hints, or waiting causes.
/// </summary>
public static class RevitStatePolicy
{
    /// <summary>Default waiting cause published when no more specific Revit state is known.</summary>
    public const string DefaultBusyCause = "Revit is busy";

    /// <summary>Waiting cause published when a document is synchronizing with central.</summary>
    public const string SynchronizingCause = "Document synchronizing with central";

    /// <summary>Returns the technical waiting cause to publish in <see cref="Activity.ActivityState.WaitingForRevit"/>.</summary>
    /// <param name="state">Current Revit state snapshot.</param>
    /// <returns>Technical cause text (dialog id, sync status, or <see cref="DefaultBusyCause"/>).</returns>
    public static string DescribeWaitingCause(RevitStateSnapshot state)
    {
        if (state is null)
        {
            throw new ArgumentNullException(nameof(state));
        }

        if (state.HasActiveDialog)
        {
            return state.ActiveDialogId!;
        }

        if (state.IsAnyDocumentSynchronizing)
        {
            return SynchronizingCause;
        }

        return DefaultBusyCause;
    }

    /// <summary>Builds the structured error when a queued work item cannot start in time.</summary>
    /// <param name="state">Current Revit state snapshot.</param>
    /// <param name="messageOverride">Optional custom technical message.</param>
    /// <returns>A <see cref="BimproxyException"/> with the most specific known error code.</returns>
    public static BimproxyException CreateQueueTimeoutError(RevitStateSnapshot state, string? messageOverride = null)
    {
        if (state is null)
        {
            throw new ArgumentNullException(nameof(state));
        }

        if (state.HasActiveDialog)
        {
            string dialogId = state.ActiveDialogId!;
            IReadOnlyDictionary<string, ModelText> details = ErrorDetails.Technical(("dialogId", dialogId));
            return new BimproxyException(
                ErrorCodes.RevitDialogOpen,
                messageOverride ?? "A Revit modal dialog is open and blocking execution.",
                string.Format(CultureInfo.InvariantCulture, "A Revit dialog is open ({0}). Ask the user to close it, then retry.", dialogId),
                details);
        }

        if (state.IsAnyDocumentSynchronizing)
        {
            return new BimproxyException(
                ErrorCodes.DocumentSynchronizing,
                messageOverride ?? "A Revit document is currently synchronizing with central.",
                "Wait for Revit to finish synchronizing with the central model, then retry.");
        }

        return new BimproxyException(
            ErrorCodes.RevitBusy,
            messageOverride ?? "Revit did not become available in time.",
            "Revit may show a dialog, be in an edit mode (sketch, group, in-place family) or run a command. Ask the user to finish it, then retry.");
    }

    /// <summary>Checks whether a tool may run on a resolved document; throws <see cref="BimproxyException"/> when not.</summary>
    /// <param name="document">Resolved document state.</param>
    /// <param name="descriptor">Tool descriptor.</param>
    /// <param name="ignoreReadOnly">True for tools that never modify this document (they target no document): a read-only document is accepted.</param>
    public static void EnsureDocumentReady(DocumentStateSnapshot document, ToolDescriptor descriptor, bool ignoreReadOnly = false)
    {
        BimproxyException? failure = ValidateDocument(document, descriptor, ignoreReadOnly);
        if (failure is not null)
        {
            throw failure;
        }
    }

    /// <summary>Evaluates document compatibility rules and returns the refusal error, or null when allowed.</summary>
    /// <param name="document">Resolved document state.</param>
    /// <param name="descriptor">Tool descriptor.</param>
    /// <param name="ignoreReadOnly">True for tools that never modify this document (they target no document): a read-only document is accepted.</param>
    /// <returns>A <see cref="BimproxyException"/> if the document state is incompatible; otherwise null.</returns>
    public static BimproxyException? ValidateDocument(DocumentStateSnapshot document, ToolDescriptor descriptor, bool ignoreReadOnly = false)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (descriptor is null)
        {
            throw new ArgumentNullException(nameof(descriptor));
        }

        if (document.IsSynchronizing)
        {
            return new BimproxyException(
                ErrorCodes.DocumentSynchronizing,
                "The target Revit document is currently synchronizing with central.",
                "Wait for Revit to finish synchronizing with the central model, then retry.");
        }

        DocumentKinds actualKind = document.IsFamilyDocument ? DocumentKinds.Family : DocumentKinds.Project;
        if ((descriptor.DocumentKinds & actualKind) == 0)
        {
            string actual = document.IsFamilyDocument ? "family" : "project";
            string expected = DescribeDocumentKinds(descriptor.DocumentKinds);
            string hint = document.IsFamilyDocument
                ? "The target document is a family document (.rfa), but this tool requires a project document (.rvt). Ask the user to switch to a project document or pass a project 'documentId'."
                : "The target document is a project document (.rvt), but this tool requires a family document (.rfa). Ask the user to switch to a family document or pass a family 'documentId'.";
            IReadOnlyDictionary<string, ModelText> details = ErrorDetails.Technical(("actual", actual), ("expected", expected));
            return new BimproxyException(
                ErrorCodes.WrongDocumentKind,
                string.Format(CultureInfo.InvariantCulture, "This tool does not support {0} documents.", actual),
                hint,
                details);
        }

        if (!string.IsNullOrWhiteSpace(document.ActiveEditMode))
        {
            string editMode = document.ActiveEditMode!.Trim();
            IReadOnlyDictionary<string, ModelText> details = ErrorDetails.Technical(("editMode", editMode));
            return new BimproxyException(
                ErrorCodes.RevitEditMode,
                "The target Revit document is currently in an edit mode.",
                string.Format(CultureInfo.InvariantCulture, "Revit is in edit mode ({0}). Ask the user to finish or cancel the edit mode, then retry.", editMode),
                details);
        }

        if (document.IsReadOnly && !ignoreReadOnly && descriptor.Risk != RiskLevel.Read)
        {
            return new BimproxyException(
                ErrorCodes.DocumentReadOnly,
                "The target Revit document is read-only.",
                "The document is currently read-only and cannot be modified. Ask the user to check permissions or finish the blocking operation, then retry.");
        }

        return null;
    }

    private static string DescribeDocumentKinds(DocumentKinds kinds)
    {
        bool project = (kinds & DocumentKinds.Project) != 0;
        bool family = (kinds & DocumentKinds.Family) != 0;
        if (project && family)
        {
            return "project,family";
        }

        if (project)
        {
            return "project";
        }

        if (family)
        {
            return "family";
        }

        return "none";
    }
}
