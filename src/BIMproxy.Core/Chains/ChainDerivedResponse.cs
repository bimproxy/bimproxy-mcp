// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;

namespace BIMproxy.Core.Chains;

/// <summary>
/// Everything the derived-result entry of the egress filter needs to build the response of <c>read_chain</c>
/// (ADR 0030 §3). Every string of the response is copied from <see cref="SourceEnvelopes"/>, which the add-in has already
/// anonymized; the server never sees a real value.
/// </summary>
public sealed record ChainDerivedResponse
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="result">Result of <see cref="ChainReturnEvaluator.Evaluate"/>: data and the model fields of the data.</param>
    /// <param name="sourceEnvelopes">The anonymized response envelopes of the inner calls (every page and split).</param>
    /// <param name="returnClause">The <c>return</c> clause as the AI sent it (property names it chose may appear in the data).</param>
    /// <param name="privacy">Privacy level stamped by the add-in on the inner responses (<c>strict</c>, <c>protected</c>, <c>open</c>).</param>
    public ChainDerivedResponse(ChainReturnResult result, IReadOnlyList<JsonElement> sourceEnvelopes, JsonElement returnClause, string privacy)
    {
        Result = result ?? throw new ArgumentNullException(nameof(result));
        SourceEnvelopes = sourceEnvelopes ?? throw new ArgumentNullException(nameof(sourceEnvelopes));
        ReturnClause = returnClause;
        Privacy = privacy ?? throw new ArgumentNullException(nameof(privacy));
    }

    /// <summary>Gets the evaluated data and its model fields (paths relative to <c>data</c>).</summary>
    public ChainReturnResult Result { get; }

    /// <summary>Gets the anonymized envelopes of every inner call, in call order.</summary>
    public IReadOnlyList<JsonElement> SourceEnvelopes { get; }

    /// <summary>Gets the return clause of the request.</summary>
    public JsonElement ReturnClause { get; }

    /// <summary>Gets the privacy level of the inner responses.</summary>
    public string Privacy { get; }

    /// <summary>Gets the <c>document</c> of the first inner response, when it had one.</summary>
    public JsonElement? Document { get; init; }

    /// <summary>Gets the <c>modelVersion</c> shared by every inner response.</summary>
    public string? ModelVersion { get; init; }

    /// <summary>Gets the first <c>units</c> of the inner responses, when any had one.</summary>
    public JsonElement? Units { get; init; }

    /// <summary>Gets the warnings of the inner responses to pass on (each a <c>{code, message}</c> object, de-duplicated).</summary>
    public IReadOnlyList<JsonElement> Warnings { get; init; } = [];
}
