// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Query;

/// <summary>Storage type kind for pure parameter filter validation and evaluation (Revit-independent).</summary>
public enum ParameterStorageKind
{
    /// <summary>No storage type.</summary>
    None = 0,

    /// <summary>String storage type.</summary>
    Text = 1,

    /// <summary>32-bit integer storage type (includes Yes/No booleans and enums).</summary>
    WholeNumber = 2,

    /// <summary>Double-precision floating-point storage type (SI units).</summary>
    RealNumber = 3,

    /// <summary>64-bit ElementId storage type.</summary>
    ElementId = 4,
}

/// <summary>
/// Pure operator semantics per parameter storage type. Matches Revit <c>ParameterFilterRuleFactory</c> semantics:
/// case-insensitive string matching, exact integer/ElementId comparisons, and 1e-9 SI tolerance for doubles.
/// </summary>
public static class ParameterFilterEvaluator
{
    /// <summary>Default comparison tolerance for double values in SI units (1e-9 m = 1 nm).</summary>
    public const double DoubleTolerance = 1e-9;

    /// <summary>Validates that <paramref name="filter"/>'s operator and value type are compatible with <paramref name="storageKind"/>.</summary>
    /// <param name="filter">Validated parameter filter.</param>
    /// <param name="storageKind">Target parameter storage type.</param>
    /// <exception cref="BimproxyException">When the operator or value type does not match the storage type.</exception>
    public static void ValidateForStorageType(ValidatedParameterFilter filter, ParameterStorageKind storageKind)
    {
        if (filter is null)
        {
            throw new ArgumentNullException(nameof(filter));
        }

        if (filter.Op is QueryOperator.HasValue or QueryOperator.HasNoValue)
        {
            return;
        }

        switch (storageKind)
        {
            case ParameterStorageKind.Text:
                if (!filter.Value.TryAsString(out _))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "String parameter filter requires a JSON string 'value'.",
                        "Pass a string value (e.g. \"W-01\") for string parameters.");
                }

                break;

            case ParameterStorageKind.WholeNumber:
                if (filter.Op is QueryOperator.Contains or QueryOperator.StartsWith)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "String operators ('contains', 'startsWith') cannot be used on an integer parameter.",
                        "Use 'eq', 'ne', 'lt', 'le', 'gt', 'ge', 'hasValue', or 'hasNoValue' for integer parameters.");
                }

                if (!filter.Value.TryAsInt32(out _))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Integer parameter filter requires a 32-bit integer (or boolean for Yes/No) 'value'.",
                        "Pass an integer (e.g. 0, 1, 42) or boolean (true/false) for integer parameters.");
                }

                break;

            case ParameterStorageKind.RealNumber:
                if (filter.Op is QueryOperator.Contains or QueryOperator.StartsWith)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "String operators ('contains', 'startsWith') cannot be used on a numeric parameter.",
                        "Use 'eq', 'ne', 'lt', 'le', 'gt', 'ge', 'hasValue', or 'hasNoValue' for numeric parameters.");
                }

                if (!filter.Value.TryAsDouble(out _))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Numeric parameter filter requires a finite numeric 'value' in SI units.",
                        "Pass a number in SI units (metres, m2, m3, degrees) for double parameters.");
                }

                break;

            case ParameterStorageKind.ElementId:
                if (filter.Op is not (QueryOperator.Eq or QueryOperator.Ne))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "ElementId parameters only support 'eq', 'ne', 'hasValue', and 'hasNoValue'.",
                        "Use 'eq' or 'ne' with a 64-bit integer ElementId, or 'hasValue'/'hasNoValue'.");
                }

                if (!filter.Value.TryAsInt64(out _))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "ElementId parameter filter requires a 64-bit integer 'value'.",
                        "Pass the target 64-bit ElementId as a JSON integer.");
                }

                break;

            case ParameterStorageKind.None:
            default:
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "This parameter has storage type 'none' and only supports 'hasValue' and 'hasNoValue'.",
                    "Use 'hasValue' or 'hasNoValue', or choose a typed parameter.");
        }
    }

    /// <summary>Evaluates <see cref="QueryOperator.HasValue"/> or <see cref="QueryOperator.HasNoValue"/>.</summary>
    /// <param name="op">Either <c>HasValue</c> or <c>HasNoValue</c>.</param>
    /// <param name="parameterExists">Whether the element defines this parameter at all.</param>
    /// <param name="hasEffectiveValue">Whether the parameter has a non-empty, valid value.</param>
    /// <returns>True when the predicate matches.</returns>
    public static bool EvaluatePresence(QueryOperator op, bool parameterExists, bool hasEffectiveValue)
    {
        if (!parameterExists)
        {
            return false;
        }

        return op switch
        {
            QueryOperator.HasValue => hasEffectiveValue,
            QueryOperator.HasNoValue => !hasEffectiveValue,
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Expected HasValue or HasNoValue."),
        };
    }

    /// <summary>Evaluates a string predicate using case-insensitive ordinal semantics (matching Revit 2023+ string filter rules).</summary>
    /// <param name="actual">Actual parameter string value (null when unset).</param>
    /// <param name="op">Comparison operator.</param>
    /// <param name="expected">Target string value.</param>
    /// <returns>True when the predicate matches.</returns>
    public static bool EvaluateString(string? actual, QueryOperator op, string expected)
    {
        if (op is QueryOperator.HasValue or QueryOperator.HasNoValue)
        {
            return EvaluatePresence(op, parameterExists: true, !string.IsNullOrEmpty(actual));
        }

        if (actual is null)
        {
            return false;
        }

        return op switch
        {
            QueryOperator.Eq => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
            QueryOperator.Ne => !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
            QueryOperator.Contains => actual.IndexOf(expected, StringComparison.OrdinalIgnoreCase) >= 0,
            QueryOperator.StartsWith => actual.StartsWith(expected, StringComparison.OrdinalIgnoreCase),
            QueryOperator.Lt => string.Compare(actual, expected, StringComparison.OrdinalIgnoreCase) < 0,
            QueryOperator.Le => string.Compare(actual, expected, StringComparison.OrdinalIgnoreCase) <= 0,
            QueryOperator.Gt => string.Compare(actual, expected, StringComparison.OrdinalIgnoreCase) > 0,
            QueryOperator.Ge => string.Compare(actual, expected, StringComparison.OrdinalIgnoreCase) >= 0,
            _ => false,
        };
    }

    /// <summary>Evaluates a 32-bit integer predicate.</summary>
    /// <param name="actual">Actual integer value (null when unset).</param>
    /// <param name="op">Comparison operator.</param>
    /// <param name="expected">Target integer value.</param>
    /// <returns>True when the predicate matches.</returns>
    public static bool EvaluateInteger(int? actual, QueryOperator op, int expected)
    {
        if (op is QueryOperator.HasValue or QueryOperator.HasNoValue)
        {
            return EvaluatePresence(op, parameterExists: true, actual.HasValue);
        }

        if (!actual.HasValue)
        {
            return false;
        }

        int value = actual.Value;
        return op switch
        {
            QueryOperator.Eq => value == expected,
            QueryOperator.Ne => value != expected,
            QueryOperator.Lt => value < expected,
            QueryOperator.Le => value <= expected,
            QueryOperator.Gt => value > expected,
            QueryOperator.Ge => value >= expected,
            _ => false,
        };
    }

    /// <summary>Evaluates a floating-point predicate in SI units with tolerance <paramref name="tolerance"/> (default 1e-9).</summary>
    /// <param name="actual">Actual numeric value in SI units (null when unset or non-finite).</param>
    /// <param name="op">Comparison operator.</param>
    /// <param name="expected">Target numeric value in SI units.</param>
    /// <param name="tolerance">Comparison tolerance (default <see cref="DoubleTolerance"/>).</param>
    /// <returns>True when the predicate matches.</returns>
    public static bool EvaluateDouble(double? actual, QueryOperator op, double expected, double tolerance = DoubleTolerance)
    {
        if (op is QueryOperator.HasValue or QueryOperator.HasNoValue)
        {
            return EvaluatePresence(op, parameterExists: true, actual.HasValue);
        }

        if (!actual.HasValue || double.IsNaN(actual.Value) || double.IsInfinity(actual.Value))
        {
            return false;
        }

        double value = actual.Value;
        return op switch
        {
            QueryOperator.Eq => Math.Abs(value - expected) <= tolerance,
            QueryOperator.Ne => Math.Abs(value - expected) > tolerance,
            QueryOperator.Lt => value < expected - tolerance,
            QueryOperator.Le => value <= expected + tolerance,
            QueryOperator.Gt => value > expected + tolerance,
            QueryOperator.Ge => value >= expected - tolerance,
            _ => false,
        };
    }

    /// <summary>Evaluates an ElementId predicate (<c>eq</c>, <c>ne</c>, <c>hasValue</c>, <c>hasNoValue</c>).</summary>
    /// <param name="actualElementId">Actual 64-bit ElementId (null or &lt;= -1 when unset/invalid).</param>
    /// <param name="op">Comparison operator.</param>
    /// <param name="expectedElementId">Target 64-bit ElementId.</param>
    /// <returns>True when the predicate matches.</returns>
    public static bool EvaluateElementId(long? actualElementId, QueryOperator op, long expectedElementId)
    {
        bool hasValidId = actualElementId.HasValue && actualElementId.Value != -1;
        if (op is QueryOperator.HasValue or QueryOperator.HasNoValue)
        {
            return EvaluatePresence(op, parameterExists: true, hasValidId);
        }

        if (!actualElementId.HasValue)
        {
            return false;
        }

        return op switch
        {
            QueryOperator.Eq => actualElementId.Value == expectedElementId,
            QueryOperator.Ne => actualElementId.Value != expectedElementId,
            _ => false,
        };
    }
}

/// <summary>Outcome of a time-sliced keyset scan.</summary>
/// <typeparam name="TItem">Projected item type.</typeparam>
/// <param name="Items">Projected matching items on this page.</param>
/// <param name="TotalCount">Exact total count when cheaply known; null otherwise.</param>
/// <param name="NextCursor">Keyset cursor to continue scanning; null when complete.</param>
/// <param name="PartialScan">True when the scan stopped early due to the time budget.</param>
public sealed record QueryScanResult<TItem>(
    IReadOnlyList<TItem> Items,
    int? TotalCount,
    string? NextCursor,
    bool PartialScan);

/// <summary>
/// Pure keyset time-sliced scanner over ascending 64-bit ElementIds.
/// Guarantees forward progress (at least one candidate processed per call), ascending id order,
/// zero duplicates across pages, and graceful <c>partial_scan</c> cutoffs when the time budget is hit.
/// </summary>
public static class QueryPageScanner
{
    /// <summary>Scans <paramref name="sortedCandidateIds"/> starting strictly after <see cref="QueryPageWindow.AfterId"/>.</summary>
    /// <typeparam name="TItem">Projected item type.</typeparam>
    /// <param name="sortedCandidateIds">Candidate 64-bit ElementIds sorted in strictly ascending order.</param>
    /// <param name="window">Validated keyset window.</param>
    /// <param name="hasInMemoryFilter">True when <paramref name="tryMatchAndProject"/> may reject candidates (making total count unknown without scanning all).</param>
    /// <param name="elapsed">Clock returning elapsed scan duration.</param>
    /// <param name="budget">Maximum scan duration before returning a <c>partial_scan</c>.</param>
    /// <param name="tryMatchAndProject">Returns the projected item when the candidate matches, or null to skip.</param>
    /// <param name="cancellationToken">Cancellation token observed between candidates.</param>
    /// <returns>The scan result.</returns>
    public static QueryScanResult<TItem> Scan<TItem>(
        IReadOnlyList<long> sortedCandidateIds,
        QueryPageWindow window,
        bool hasInMemoryFilter,
        Func<TimeSpan> elapsed,
        TimeSpan budget,
        Func<long, TItem?> tryMatchAndProject,
        CancellationToken cancellationToken)
        where TItem : class
    {
        if (sortedCandidateIds is null)
        {
            throw new ArgumentNullException(nameof(sortedCandidateIds));
        }

        if (elapsed is null)
        {
            throw new ArgumentNullException(nameof(elapsed));
        }

        if (tryMatchAndProject is null)
        {
            throw new ArgumentNullException(nameof(tryMatchAndProject));
        }

        int startIndex = window.AfterId.HasValue
            ? FindFirstGreaterIndex(sortedCandidateIds, window.AfterId.Value)
            : 0;

        if (startIndex >= sortedCandidateIds.Count)
        {
            int? emptyTotal = !hasInMemoryFilter
                ? sortedCandidateIds.Count
                : (window.AfterId is null ? 0 : null);
            return new QueryScanResult<TItem>(Array.Empty<TItem>(), emptyTotal, NextCursor: null, PartialScan: false);
        }

        var items = new List<TItem>(Math.Min(window.Limit, sortedCandidateIds.Count - startIndex));
        int scanned = 0;
        long lastScannedId = 0;

        for (int i = startIndex; i < sortedCandidateIds.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Always process at least one candidate per call so cursor progress is guaranteed even on slow scans.
            if (scanned > 0 && elapsed() >= budget)
            {
                return new QueryScanResult<TItem>(
                    items,
                    TotalCount: null,
                    NextCursor: QueryCursor.Encode(lastScannedId),
                    PartialScan: true);
            }

            long candidateId = sortedCandidateIds[i];
            TItem? item = tryMatchAndProject(candidateId);
            scanned++;
            lastScannedId = candidateId;

            if (item is null)
            {
                continue;
            }

            items.Add(item);
            if (items.Count == window.Limit)
            {
                bool hasMoreCandidates = i + 1 < sortedCandidateIds.Count;
                if (!hasMoreCandidates)
                {
                    int? exactTotal = !hasInMemoryFilter
                        ? sortedCandidateIds.Count
                        : (window.AfterId is null ? items.Count : null);
                    return new QueryScanResult<TItem>(items, exactTotal, NextCursor: null, PartialScan: false);
                }

                int? totalCount = !hasInMemoryFilter ? sortedCandidateIds.Count : null;
                return new QueryScanResult<TItem>(
                    items,
                    totalCount,
                    NextCursor: QueryCursor.Encode(lastScannedId),
                    PartialScan: false);
            }
        }

        int? finishedTotal = !hasInMemoryFilter
            ? sortedCandidateIds.Count
            : (window.AfterId is null ? items.Count : null);
        return new QueryScanResult<TItem>(items, finishedTotal, NextCursor: null, PartialScan: false);
    }

    private static int FindFirstGreaterIndex(IReadOnlyList<long> sorted, long target)
    {
        int low = 0;
        int high = sorted.Count;
        while (low < high)
        {
            int mid = low + ((high - low) / 2);
            if (sorted[mid] <= target)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }
}
