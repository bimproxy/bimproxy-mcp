// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Rules;

/// <summary>
/// The practice charter (ADR 0034): which types a category allows. Pure test on names, no Revit type. A category with no
/// entry is not restricted; with no entry at all the charter restricts nothing and tests cost nothing.
/// </summary>
public sealed class PracticeCharter
{
    private readonly IReadOnlyList<AllowedTypesRule> _types;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="allowedTypes">The <c>allowedTypes</c> entries of the merged rules.</param>
    public PracticeCharter(IReadOnlyList<AllowedTypesRule> allowedTypes) => _types = allowedTypes ?? throw new ArgumentNullException(nameof(allowedTypes));

    /// <summary>Gets a value indicating whether at least one category is restricted.</summary>
    public bool HasTypeRules => _types.Count > 0;

    /// <summary>Builds the charter of some rules; null when they restrict no type.</summary>
    /// <param name="rules">The merged rules, or null.</param>
    /// <returns>The charter, or null.</returns>
    public static PracticeCharter? From(ProjectRules? rules) => rules is { AllowedTypes.Count: > 0 } ? new PracticeCharter(rules.AllowedTypes) : null;

    /// <summary>Returns whether a category is restricted by the charter.</summary>
    /// <param name="categoryId">Built-in category id, for example <c>OST_Walls</c>.</param>
    /// <param name="categoryName">Category name.</param>
    /// <returns>True when an entry exists for the category.</returns>
    public bool Restricts(string? categoryId, string? categoryName) => Entry(categoryId, categoryName) is not null;

    /// <summary>Returns whether a type name is allowed in a category.</summary>
    /// <param name="categoryId">Built-in category id, for example <c>OST_Walls</c>.</param>
    /// <param name="categoryName">Category name.</param>
    /// <param name="typeName">Type name.</param>
    /// <returns>True when the category has no entry, or the name equals a listed name or matches the pattern.</returns>
    public bool IsTypeAllowed(string? categoryId, string? categoryName, string? typeName) =>
        Entry(categoryId, categoryName) is not { } entry || entry.Allowed.Allows(typeName);

    private AllowedTypesRule? Entry(string? categoryId, string? categoryName) =>
        _types.FirstOrDefault(t =>
            (!string.IsNullOrEmpty(categoryId) && string.Equals(t.Category, categoryId, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(categoryName) && string.Equals(t.Category, categoryName, StringComparison.OrdinalIgnoreCase)));
}
