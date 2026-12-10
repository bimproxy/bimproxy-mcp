// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Writes;

/// <summary>
/// Which elements Revit touches on its own while a write runs. Creating one wall also modifies two plain elements
/// that have no category: the "Données système" data element and an unnamed one that Revit keeps its internal counters in.
/// A BIM user did not model them and cannot see them, so they are never shown as an AI change: not in the <c>modified</c>
/// and <c>deleted</c> lists of a write response and not in the count of the pending pill ("1 AI change", ADR 0032).
/// </summary>
/// <remarks>
/// The rule is narrow on purpose. A category alone is not enough: materials, global and project parameters, fill and line
/// patterns, phases and other elements the user does model have no category but are real changes. Only an element with no
/// category <b>and</b> one of the plain data classes below is internal. Only what a handler did not record on purpose
/// (<see cref="WriteChangeLog.RecordCreated(BIMproxy.Contracts.Model.ElementRef)"/>) is filtered, and only what is shown or counted:
/// the document change history behind the model version and the conflict check of undo is never filtered.
/// </remarks>
public static class InternalElementRules
{
    /// <summary>Revit class name of a plain element with no specific wrapper (the system data elements).</summary>
    public const string PlainElementClass = "Element";

    /// <summary>Returns true when an element is internal data that Revit or BIMproxy touches and the user never modelled.</summary>
    /// <param name="hasCategory">True when the element has a category.</param>
    /// <param name="className">Runtime class name of the element (<c>element.GetType().Name</c>).</param>
    /// <returns>True when the element must not be shown or counted as an AI change.</returns>
    public static bool IsInternal(bool hasCategory, string? className)
    {
        if (hasCategory || string.IsNullOrEmpty(className))
        {
            return false;
        }

        return string.Equals(className, PlainElementClass, StringComparison.Ordinal)
            || string.Equals(className, "DataStorage", StringComparison.Ordinal)
            || string.Equals(className, "SketchPlane", StringComparison.Ordinal);
    }
}
