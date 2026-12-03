// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Execution;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;

namespace BIMproxy.Revit.Execution;

/// <summary>
/// Checks document and Revit state right after document resolution and before running a tool handler.
/// Main thread only.
/// </summary>
public sealed class RevitStateGuard
{
    private readonly RevitStateMonitor _monitor;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="monitor">Revit state monitor.</param>
    public RevitStateGuard(RevitStateMonitor monitor)
    {
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
    }

    /// <summary>
    /// Refuses incompatible document states (synchronizing, wrong document kind, active edit mode, read-only document
    /// for non-read tools) by throwing a structured <see cref="Core.Errors.BimproxyException"/>.
    /// </summary>
    /// <param name="resolved">Resolved target document.</param>
    /// <param name="descriptor">Descriptor of the tool about to run.</param>
    /// <param name="ignoreReadOnly">True for session tools that never modify this document: a read-only document is accepted.</param>
    public void EnsureReady(ResolvedDocument resolved, ToolDescriptor descriptor, bool ignoreReadOnly = false)
    {
        if (resolved is null)
        {
            throw new ArgumentNullException(nameof(resolved));
        }

        if (descriptor is null)
        {
            throw new ArgumentNullException(nameof(descriptor));
        }

        Document document = resolved.Document;
        var snapshot = new DocumentStateSnapshot(
            resolved.Id,
            document.IsFamilyDocument,
            document.IsReadOnly,
            RevitDocumentState.GetActiveEditModeName(document),
            _monitor.IsDocumentSynchronizing(resolved.Id));

        RevitStatePolicy.EnsureDocumentReady(snapshot, descriptor, ignoreReadOnly);
    }
}
