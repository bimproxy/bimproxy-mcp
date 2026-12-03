// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Contracts.Model;

/// <summary>
/// Reference to a Revit category. Always carries its stable internal identifier (<see cref="BuiltIn"/>,
/// e.g. <c>OST_Walls</c>) alongside its display name in the running Revit language.
/// Logic never keys on <see cref="Name"/>.
/// </summary>
/// <param name="BuiltIn">Stable built-in category identifier (e.g. <c>OST_Walls</c>).</param>
/// <param name="Name">Category display name in the running Revit language (<see cref="DataClass.Technical"/>, or <see cref="DataClass.RevitUi"/> for built-in labels).</param>
public sealed record CategoryRef(string BuiltIn, ModelText Name);
