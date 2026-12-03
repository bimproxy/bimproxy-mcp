// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Revit.Tools;

/// <summary>Recognizes the exceptions Revit throws when it refuses an operation (never a bug of BIMproxy).</summary>
internal static class RevitRefusal
{
    /// <summary>
    /// Gets whether <paramref name="ex"/> is a Revit refusal: <c>ApplicationException</c>, <c>InvalidOperationException</c> or
    /// <c>ArgumentException</c> of <c>Autodesk.Revit.Exceptions</c>. Use it in a <c>catch ... when</c> filter.
    /// </summary>
    /// <param name="ex">The exception.</param>
    /// <returns>True for a Revit refusal.</returns>
    public static bool Is(Exception ex) =>
        ex is Autodesk.Revit.Exceptions.ApplicationException
            or Autodesk.Revit.Exceptions.InvalidOperationException
            or Autodesk.Revit.Exceptions.ArgumentException;

    /// <summary>
    /// Maps a Revit refusal that no handler anticipated to an actionable <c>revit_failure</c> (instead of an
    /// <c>internal_error</c> that tells the AI not to retry). The Revit message is filtered like every Revit text.
    /// </summary>
    /// <param name="ex">The Revit refusal.</param>
    /// <returns>The exception to throw.</returns>
    public static BimproxyException ToException(Exception ex) =>
        new(
            ErrorCodes.RevitFailure,
            "Revit refused this operation: " + RevitMessage.Of(ex),
            "Revit rejected a value or the state of an element (read-only, out of range, not allowed here). Adjust the arguments, check the elements with get_element, then retry; do not repeat the same call unchanged.");
}
