// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Contracts.Model;

/// <summary>Identifies the Revit document a response refers to.</summary>
/// <param name="DocumentId">Opaque document identifier, valid for the Revit session. Pass it back as <c>documentId</c>.</param>
/// <param name="Title">Document title, read from the file (untrusted).</param>
/// <param name="IsActive">Whether this is the active document in Revit.</param>
public sealed record DocumentRef(string DocumentId, ModelText Title, bool IsActive);
