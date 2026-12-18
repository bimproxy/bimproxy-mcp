// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.References;

namespace BIMproxy.Core.Chains;

/// <summary>A field path resolved to its source (0 for the base rows, n for the n-th join) and its data class.</summary>
internal sealed record ChainReturnField(
    string Raw,
    int SourceIndex,
    List<ReferenceSegment> Segments,
    List<string> Tokens,
    DataClass? Class,
    IReadOnlyList<ChainFieldClasses.NestedField> Nested,
    string[] Mirror);
