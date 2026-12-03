// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Privacy;

/// <summary>Gives the egress filter of a call: the configured privacy level with the alias table of the call's project.</summary>
public interface IEgressFilterFactory
{
    /// <summary>Gets the configured privacy level.</summary>
    PrivacyLevel Level { get; }

    /// <summary>Gets the filter for a project; a filter with an empty, throw-away table when the key is null.</summary>
    /// <param name="projectKey">Project key, or null when no document is known.</param>
    /// <returns>The filter.</returns>
    EgressFilter ForProject(string? projectKey);
}

/// <summary>Default <see cref="IEgressFilterFactory"/> over an <see cref="IAliasTableProvider"/>.</summary>
public sealed class EgressFilterFactory : IEgressFilterFactory
{
    private readonly IAliasTableProvider _tables;

    /// <summary>Initializes a new instance of the <see cref="EgressFilterFactory"/> class.</summary>
    /// <param name="level">Configured privacy level.</param>
    /// <param name="tables">Per-project alias tables.</param>
    public EgressFilterFactory(PrivacyLevel level, IAliasTableProvider tables)
    {
        Level = level;
        _tables = tables ?? throw new ArgumentNullException(nameof(tables));
    }

    /// <inheritdoc />
    public PrivacyLevel Level { get; }

    /// <inheritdoc />
    public EgressFilter ForProject(string? projectKey) =>
        new(Level, projectKey is null ? new AliasTable() : _tables.GetTable(projectKey));
}
