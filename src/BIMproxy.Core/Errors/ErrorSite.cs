// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.Globalization;

namespace BIMproxy.Core.Errors;

/// <summary>
/// Locates an unexpected failure for the audit journal: the exception type and the first stack frame inside BIMproxy.
/// Never the message, which can hold model text.
/// </summary>
public static class ErrorSite
{
    private const string OwnNamespace = "BIMproxy.";

    /// <summary>Describes where <paramref name="exception"/> was thrown, for example <c>System.InvalidOperationException at BIMproxy.X.Y:85</c>.</summary>
    public static string Describe(Exception exception)
    {
        if (exception is null)
        {
            throw new ArgumentNullException(nameof(exception));
        }

        // A wrapper only names the step: the site is the original exception.
        Exception origin = exception;
        while (origin is BimproxyException && origin.InnerException is { } inner)
        {
            origin = inner;
        }

        string type = origin.GetType().FullName ?? origin.GetType().Name;
        foreach (StackFrame frame in new StackTrace(origin, fNeedFileInfo: true).GetFrames() ?? [])
        {
            System.Reflection.MethodBase? method = frame.GetMethod();
            string? owner = method?.DeclaringType?.FullName;
            if (method is null || owner is null || !owner.StartsWith(OwnNamespace, StringComparison.Ordinal))
            {
                continue;
            }

            int line = frame.GetFileLineNumber();
            return type + " at " + owner + "." + method.Name
                + (line > 0 ? ":" + line.ToString(CultureInfo.InvariantCulture) : string.Empty);
        }

        return type;
    }

    /// <summary>Lists the first stack frames of <paramref name="exception"/> as <c>Type.Method:line</c>, never the message.</summary>
    /// <param name="exception">The exception whose origin is listed.</param>
    /// <param name="maximum">The number of frames to list.</param>
    public static string Frames(Exception exception, int maximum = 8)
    {
        if (exception is null)
        {
            throw new ArgumentNullException(nameof(exception));
        }

        Exception origin = exception;
        while (origin is BimproxyException && origin.InnerException is { } inner)
        {
            origin = inner;
        }

        var frames = new System.Collections.Generic.List<string>();
        foreach (StackFrame frame in new StackTrace(origin, fNeedFileInfo: true).GetFrames() ?? [])
        {
            System.Reflection.MethodBase? method = frame.GetMethod();
            if (method is null)
            {
                continue;
            }

            int line = frame.GetFileLineNumber();
            frames.Add((method.DeclaringType?.FullName ?? "?") + "." + method.Name + (line > 0 ? ":" + line.ToString(CultureInfo.InvariantCulture) : string.Empty));
            if (frames.Count == maximum)
            {
                break;
            }
        }

        return (origin.GetType().FullName ?? origin.GetType().Name) + " at " + string.Join(" < ", frames);
    }
}
