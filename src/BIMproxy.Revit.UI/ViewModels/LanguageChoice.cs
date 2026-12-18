// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Revit.UI.ViewModels;

/// <summary>One entry of the language menu: the code that is saved and the name in the language it names.</summary>
/// <param name="Code">Code of the language (<c>en</c> or <c>fr</c>)</param>
/// <param name="Name">Name of the language in that language ("English", "Français")</param>
public sealed record LanguageChoice(string Code, string Name);
