// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using BenchmarkDotNet.Attributes;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core;
using BIMproxy.Core.Content;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Benchmarks;

/// <summary>
/// Measures <see cref="EgressFilter.Success{T}"/> serialization cost for <c>list_levels</c> responses
/// across page sizes (100 and 500 items) and privacy levels (<see cref="PrivacyLevel.Protected"/> vs <see cref="PrivacyLevel.Open"/>).
/// </summary>
[MemoryDiagnoser]
[SuppressMessage("Design", "CA1515:Consider making public types internal", Justification = "BenchmarkDotNet requires public benchmark classes.")]
public class EgressSerializationBenchmarks
{
    private EgressFilter _filter = null!;
    private ToolResponse<Page<LevelInfo>> _response = null!;
    private EgressFilter _populatedFilter = null!;

    /// <summary>Gets or sets the number of levels in the response page (100 or 500).</summary>
    [Params(100, 500)]
    public int ItemCount { get; set; }

    /// <summary>Gets or sets the active privacy level.</summary>
    [Params(PrivacyLevel.Protected, PrivacyLevel.Open)]
    public PrivacyLevel Level { get; set; }

    /// <summary>Builds the synthetic <c>list_levels</c> response and initializes the egress filter.</summary>
    [GlobalSetup]
    public void GlobalSetup()
    {
        var factory = new ModelTextFactory(BimproxyLimits.Default);
        var items = new List<LevelInfo>(ItemCount);
        for (int i = 0; i < ItemCount; i++)
        {
            string name = i % 10 == 0
                ? string.Create(CultureInfo.InvariantCulture, $"Level {i:D3} - AcmeTower")
                : string.Create(CultureInfo.InvariantCulture, $"Level {i:D3}");

            items.Add(new LevelInfo(
                new ElementRef(1000L + i, string.Create(CultureInfo.InvariantCulture, $"00000000-0000-0000-0000-{i:D12}")),
                factory.Create(name, DataClass.Technical),
                Math.Round(i * 3.2, 3),
                IsBuildingStory: true));
        }

        var page = new Page<LevelInfo>(items, ItemCount, NextCursor: null);
        var document = new DocumentRef(
            "doc-bench-1",
            factory.Create("AcmeTower", DataClass.FilePath),
            IsActive: true);

        _response = new ToolResponse<Page<LevelInfo>>(
            page,
            document,
            ModelVersion: "v1",
            Units: UnitsInfo.MetresProject,
            UntrustedFields: ListLevelsTool.Descriptor.UntrustedFields,
            Warnings: []);

        var aliases = new AliasTable();
        _filter = new EgressFilter(Level, aliases);

        // A project that already knows its sensitive values (identity, people, addresses, several hundred in a real project):
        // the egress tripwire then scans every string of the response.
        var populated = new AliasTable();
        _ = populated.GetOrAdd("AcmeTower", Aliases.Project);
        _ = populated.GetOrAdd("Acme Holding SA", Aliases.Client);
        _ = populated.GetOrAdd("Jean Canari", Aliases.Person);
        _ = populated.GetOrAdd("1 rue du Canari 75001 Paris", Aliases.Address);
        for (int i = 0; i < 300; i++)
        {
            _ = populated.GetOrAdd(string.Create(CultureInfo.InvariantCulture, $"Contractor {i:D3} Ltd"), Aliases.Client);
        }

        _populatedFilter = new EgressFilter(Level, populated);
    }

    /// <summary>Serializes the <c>list_levels</c> response through <see cref="EgressFilter.Success{T}"/>.</summary>
    /// <returns>The anonymized MCP tool call result.</returns>
    [Benchmark]
    public ToolCallResult SerializeListLevels() =>
        _filter.Success(_response, ContractsJsonContext.Default.ToolResponsePageLevelInfo);

    /// <summary>
    /// Serializes the same response with a populated alias table: the cost of the egress tripwire (a last scan of every string of
    /// the response, at the Protected level; none at the Open level).
    /// </summary>
    /// <returns>The anonymized MCP tool call result.</returns>
    [Benchmark]
    public ToolCallResult SerializeListLevelsPopulatedTable() =>
        _populatedFilter.Success(_response, ContractsJsonContext.Default.ToolResponsePageLevelInfo);
}
