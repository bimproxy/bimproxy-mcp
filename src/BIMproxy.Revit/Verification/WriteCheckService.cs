// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Content;
using BIMproxy.Core.Rules;
using BIMproxy.Revit.Rules;
using BIMproxy.Core.Verification;
using BIMproxy.Core.Writes;

namespace BIMproxy.Revit.Verification;

/// <summary>
/// Computes the check of one write (ADR 0031): reads the facts of what the write touched with <see cref="VerificationProbes"/>,
/// then applies the rules (<see cref="WriteVerifier"/>). Reads only. Always on: there is no setting (ADR 0031 section 5).
/// Called by the write pipeline through <see cref="WriteCheckGuard"/>, which turns any failure into <c>probe_failed</c>.
/// </summary>
public sealed class WriteCheckService
{
    private readonly VerificationProbes _probes;
    private readonly ProjectRulesProvider _rules;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="text">Model text factory (the warning texts of the report).</param>
    /// <param name="rules">Project rules provider (the practice charter of the model, if any).</param>
    public WriteCheckService(ModelTextFactory text, ProjectRulesProvider rules)
    {
        _probes = new VerificationProbes(text);
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
    }

#if DEBUG
    /// <summary>Gets or sets the Debug-only test mode, set through <c>bimproxy/dev/verification</c> (<c>checkMode</c>). Never in a Release build.</summary>
    internal static WriteCheckTestMode TestMode { get; set; } = WriteCheckTestMode.On;
#endif

    /// <summary>Computes the check of a write from its change snapshot and the failures Revit raised. May throw: the caller guards it.</summary>
    /// <param name="document">The document the write changed.</param>
    /// <param name="snapshot">Change snapshot of the write, taken before the group is rolled back or assimilated.</param>
    /// <param name="failures">Warnings and failures captured during the write.</param>
    /// <returns>The check, or null when no rule applies to what the write touched and Revit raised no warning.</returns>
    internal WriteCheck? Compute(Document document, WriteChangeSnapshot snapshot, IReadOnlyList<LastWriteFailure> failures)
    {
#if DEBUG
        switch (TestMode)
        {
            case WriteCheckTestMode.Off:
                return null;
            case WriteCheckTestMode.Fail:
                throw new InvalidOperationException("Test hook: the write check fails on purpose.");
        }
#endif
        PracticeCharter? charter = PracticeCharter.From(_rules.Get(document)?.Rules);
        VerificationFacts facts = _probes.Read(document, snapshot, failures, ProbeDeadline.StartDefault(), charter: charter);
        return WriteVerifier.Evaluate(facts);
    }
}

#if DEBUG
/// <summary>Debug-only modes of the write check, for the integration tests and the timings.</summary>
internal enum WriteCheckTestMode
{
    /// <summary>Normal behaviour.</summary>
    On,

    /// <summary>No check is computed (timing without the check).</summary>
    Off,

    /// <summary>The computation throws (proves that a failing probe never hurts the write).</summary>
    Fail,
}
#endif
