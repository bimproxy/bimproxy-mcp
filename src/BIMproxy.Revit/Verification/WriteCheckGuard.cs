// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Revit.Verification;

// Pure rules of the write check wiring (ADR 0031 section 2): no Revit API in this file.

/// <summary>When a write gets a check, and the guarantee that computing it never hurts the write.</summary>
internal static class WriteCheckGuard
{
    /// <summary>Gets the report returned when the verification itself failed: nothing examined.</summary>
    public static WriteCheck ProbeFailed { get; } = new(Ok: true, Checked: 0, Skipped: [new WriteCheckSkipped(WriteCheckSkipReasons.ProbeFailed)]);

    /// <summary>
    /// Tells whether a write gets a check: it is not a step of a batch (the batch gets one for all its steps), and it changed
    /// the model or Revit raised a warning.
    /// </summary>
    public static bool Applies(bool isInBatch, int committedTransactions, int raisedFailures) =>
        !isInBatch && (committedTransactions > 0 || raisedFailures > 0);

    /// <summary>Computes the check; any exception becomes <see cref="ProbeFailed"/>. Never throws.</summary>
    public static WriteCheck? Run(Func<WriteCheck?> compute)
    {
#pragma warning disable CA1031 // The check informs and never fails the write (ADR 0031 section 2)
        try
        {
            return compute();
        }
        catch (Exception)
        {
            return ProbeFailed;
        }
#pragma warning restore CA1031
    }
}
