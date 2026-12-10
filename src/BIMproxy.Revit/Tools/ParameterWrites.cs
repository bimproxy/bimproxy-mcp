// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Revit.Tools;

/// <summary>Writes a Revit parameter and checks the answer.</summary>
internal static class ParameterWrites
{
    /// <summary>Sets a real number (internal units) or throws a <c>revit_failure</c> when Revit refuses it.</summary>
    public static void SetParameterOrThrow(Parameter? parameter, double value, string label) =>
        Check(parameter?.Set(value), label);

    /// <summary>Sets a whole number or throws a <c>revit_failure</c> when Revit refuses it.</summary>
    public static void SetParameterOrThrow(Parameter? parameter, int value, string label) =>
        Check(parameter?.Set(value), label);

    /// <summary>Sets an element reference or throws a <c>revit_failure</c> when Revit refuses it.</summary>
    public static void SetParameterOrThrow(Parameter? parameter, ElementId value, string label) =>
        Check(parameter?.Set(value), label);

    /// <summary>Sets a text or throws a <c>revit_failure</c> when Revit refuses it.</summary>
    public static void SetParameterOrThrow(Parameter? parameter, string value, string label) =>
        Check(parameter?.Set(value), label);

    private static void Check(bool? applied, string label)
    {
        if (applied == false)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to set " + label + ".",
                "The value is out of range or the parameter is read-only for this element. Nothing was changed; use another value or check the element with get_element.");
        }
    }
}
