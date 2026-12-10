// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core;

/// <summary>
/// Hard limits applied by every component. Defaults are safe; enterprise policies may lower them.
/// </summary>
public sealed record BimproxyLimits
{
    /// <summary>Most steps of one <c>read_chain</c> call (ADR 0030 §6). A fixed constant, not a setting or a policy.</summary>
    public const int MaxChainSteps = 10;

    /// <summary>
    /// Most inner tool calls of one <c>read_chain</c> call, pages and <c>ids</c> splits included (ADR 0030 §6). A fixed
    /// constant, not a setting or a policy.
    /// </summary>
    public const int MaxChainInnerCalls = 100;

    /// <summary>
    /// Most items one <c>read_chain</c> step may handle: values reached by a <c>[*]</c> reference, ids of a step, rows
    /// of a <c>return</c> source or join (ADR 0030 §6). A fixed constant, not a setting or a policy.
    /// </summary>
    public const int MaxChainItemsPerStep = 20_000;

    /// <summary>Gets the default limits.</summary>
    public static BimproxyLimits Default { get; } = new();

    /// <summary>Gets the maximum size of one IPC message, in bytes.</summary>
    public int MaxMessageBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Gets the default page size of list tools.</summary>
    public int DefaultPageSize { get; init; } = 100;

    /// <summary>Gets the maximum page size of list tools.</summary>
    public int MaxPageSize { get; init; } = 500;

    /// <summary>Gets the maximum length of a text read from the model before truncation.</summary>
    public int MaxModelTextLength { get; init; } = 2000;

    /// <summary>Gets how long a command may wait for Revit to become available before failing with <c>revit_busy</c>.</summary>
    public TimeSpan QueueWaitTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Gets the maximum duration of a tool call, end to end, as seen by the server.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Gets the maximum duration of a call to a tool flagged <c>LongRunning</c> (export, clashes, batches, statistics).
    /// Progress notifications of the call extend the deadline.
    /// </summary>
    public TimeSpan LongCallTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets the maximum size, in characters, of the text of a tool response sent to the AI (about 100 KB, a quarter of a typical context window).</summary>
    public int MaxResponseChars { get; init; } = 100_000;

    /// <summary>
    /// Gets the size, in characters, above which the server asks the add-in for a smaller page (the response of a paged read is then
    /// cut to this budget and carries <c>nextCursor</c> instead of failing).
    /// </summary>
    public int ResponseBudgetChars { get; init; } = 50_000;

    /// <summary>Gets the maximum nesting depth of the arguments of a tool call.</summary>
    public int MaxArgumentDepth { get; init; } = 28;

    /// <summary>Gets how long a new connection has to authenticate.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);
}
