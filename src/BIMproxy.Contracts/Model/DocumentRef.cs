// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Contracts.Model;

/// <summary>Identifies the Revit document a response refers to.</summary>
public sealed record DocumentRef(string DocumentId, ModelText Title, bool IsActive);
