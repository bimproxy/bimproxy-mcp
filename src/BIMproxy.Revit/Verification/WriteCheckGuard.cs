// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Revit.Verification;

// Pure rules of the write check wiring (ADR 0031 section 2): no Revit API in this file, so that it is compiled into
// BIMproxy.Core.Tests and unit tested without Revit.

/// <summary>
/// When a write gets a check, and the guarantee that computing it never hurts the write: any failure gives a report that
/// says the verification was skipped (<c>probe_failed</c>), never an exception.
/// </summary>
internal static class WriteCheckGuard
{
    /// <summary>Gets the report returned when the verification itself failed: nothing examined, the reason in <c>skipped</c>.</summary>
    public static WriteCheck ProbeFailed { get; } = new(Ok: true, Checked: 0, Skipped: [new WriteCheckSkipped(WriteCheckSkipReasons.ProbeFailed)]);

    /// <summary>Tells whether a write gets a check: it is not a step of a batch (the batch gets one for all its steps), and it changed the model or Revit raised a warning.</summary>
    /// <param name="isInBatch">True when the write is a step of <c>execute_batch</c>.</param>
    /// <param name="committedTransactions">Inner transactions committed during the write (a dry run commits them before the rollback).</param>
    /// <param name="raisedFailures">Warnings and failures Revit raised during the write.</param>
    /// <returns>True when the check is computed.</returns>
    public static bool Applies(bool isInBatch, int committedTransactions, int raisedFailures) =>
        !isInBatch && (committedTransactions > 0 || raisedFailures > 0);

    /// <summary>Computes the check; any exception becomes <see cref="ProbeFailed"/>. Never throws.</summary>
    /// <param name="compute">The computation (probes then rules).</param>
    /// <returns>The check, null when no rule applied, or <see cref="ProbeFailed"/>.</returns>
    public static WriteCheck? Run(Func<WriteCheck?> compute)
    {
#pragma warning disable CA1031 // The check informs and never fails the write (ADR 0031 section 2): every failure is reported as probe_failed.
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
