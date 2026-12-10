// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Contracts.Model;

/// <summary>
/// Reference to a Revit parameter. Always carries its stable internal identifier (<see cref="BuiltIn"/> for
/// built-in parameters, <see cref="SharedGuid"/> for shared parameters) alongside its display name. Logic never
/// keys on <see cref="Name"/>.
/// </summary>
/// <param name="BuiltIn">Built-in parameter identifier (e.g. <c>WALL_BASE_OFFSET</c>), or null when not built-in.</param>
/// <param name="SharedGuid">Shared parameter GUID in standard hyphenated format, or null when not shared.</param>
/// <param name="Name">Parameter display name (<see cref="DataClass.Technical"/>, or <see cref="DataClass.RevitUi"/> for built-in labels).</param>
public sealed record ParameterRef(string? BuiltIn, string? SharedGuid, ModelText Name);
