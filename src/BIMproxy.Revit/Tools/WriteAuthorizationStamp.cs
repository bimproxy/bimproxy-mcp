// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Writes;

namespace BIMproxy.Revit.Tools;

/// <summary>
/// Tells the AI how a write was authorized (<c>authorization</c> of <see cref="WriteResult{TData}"/>). The approval
/// decision of the call (the audit label, see <see cref="ApprovalDecisions"/>) is the single source.
/// </summary>
internal static class WriteAuthorizationStamp
{
    /// <summary>
    /// Sets <c>authorization</c> on a write result that has none. A dry run applies nothing and authorizes nothing: its
    /// <c>authorization</c> stays absent. Any other kind of result is returned unchanged.
    /// </summary>
    public static TData Apply<TData>(TData data, string? decision)
    {
        if (data is IAuthorizedWriteResult { DryRun: false, Authorization: null } result)
        {
            return (TData)result.WithAuthorization(ApprovalDecisions.ToAuthorization(decision));
        }

        return data;
    }
}
