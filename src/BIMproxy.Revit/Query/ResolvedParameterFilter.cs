// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Query;

namespace BIMproxy.Revit.Query;

/// <summary>A query parameter filter resolved against the document; <c>CompareVisible</c> compares the aliased texts.</summary>
internal sealed record ResolvedParameterFilter(
    ValidatedParameterFilter Filter,
    ResolvedQueryParameter Parameter,
    bool CompareVisible);
