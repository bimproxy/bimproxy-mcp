// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Writes;

/// <summary>What a write does with the warnings Revit raises (<c>onWarning</c> and <c>acceptWarnings</c>, ADR 0037 section 1).</summary>
public sealed class FailurePolicy
{
    /// <summary>Value of <c>onWarning</c> that keeps every warning (the default).</summary>
    public const string Keep = "keep";

    /// <summary>Value of <c>onWarning</c> that rolls back on a warning that is not accepted.</summary>
    public const string Rollback = "rollback";

    /// <summary>Most names <c>acceptWarnings</c> takes.</summary>
    public const int MaxAcceptedNames = 20;

    /// <summary>Number of close names given back for an unknown name.</summary>
    public const int SuggestionCount = 3;

    /// <summary>The default policy: warnings are kept.</summary>
    public static readonly FailurePolicy KeepAll = new(rollBackOnWarning: false, []);

    private readonly HashSet<string> _accepted;

    private FailurePolicy(bool rollBackOnWarning, IEnumerable<string> accepted)
    {
        RollBackOnWarning = rollBackOnWarning;
        _accepted = new HashSet<string>(accepted, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Gets a value indicating whether a warning that is not accepted cancels the write.</summary>
    public bool RollBackOnWarning { get; }

    /// <summary>Returns whether a warning with this name stays in the model.</summary>
    public bool KeepsWarning(string? failureName) =>
        !RollBackOnWarning || (failureName is not null && _accepted.Contains(failureName));

    /// <summary>Builds the policy of a request, or throws <c>invalid_arguments</c> for a value or a name it does not know.</summary>
    public static FailurePolicy Create(string? onWarning, IReadOnlyList<string>? acceptWarnings, FailureNames names)
    {
        if (names is null)
        {
            throw new ArgumentNullException(nameof(names));
        }

        bool rollBack;
        if (onWarning is null || string.Equals(onWarning.Trim(), Keep, StringComparison.OrdinalIgnoreCase))
        {
            rollBack = false;
        }
        else if (string.Equals(onWarning.Trim(), Rollback, StringComparison.OrdinalIgnoreCase))
        {
            rollBack = true;
        }
        else
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'onWarning' must be 'keep' or 'rollback'.",
                "Omit it to keep Revit warnings, or pass 'rollback' to cancel the write on a warning.");
        }

        if (acceptWarnings is null)
        {
            return rollBack ? new FailurePolicy(true, []) : KeepAll;
        }

        if (acceptWarnings.Count < 1 || acceptWarnings.Count > MaxAcceptedNames)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'acceptWarnings' takes 1 to {0} failure names.", MaxAcceptedNames),
                "Pass the failure names of the warnings to keep, or omit 'acceptWarnings'.");
        }

        var accepted = new List<string>(acceptWarnings.Count);
        foreach (string name in acceptWarnings)
        {
            string? canonical = name is null ? null : names.Canonical(name);
            if (canonical is null)
            {
                string close = string.Join(", ", names.Closest(name ?? string.Empty, SuggestionCount));
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'acceptWarnings' holds a failure name that Revit does not define.",
                    close.Length == 0
                        ? "Use a name from warnings[].failureName."
                        : "Use a name from warnings[].failureName; the closest names are: " + close + ".");
            }

            accepted.Add(canonical);
        }

        return new FailurePolicy(rollBack, accepted);
    }
}
