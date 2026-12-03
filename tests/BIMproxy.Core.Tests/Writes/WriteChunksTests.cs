// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class WriteChunksTests
{
    [Fact]
    public void Count_chunks_computes_exact_chunk_count_for_boundary_sizes()
    {
        WriteChunks.DefaultChunkSize.Should().Be(100);
        WriteChunks.CountChunks(0).Should().Be(0);
        WriteChunks.CountChunks(1).Should().Be(1);
        WriteChunks.CountChunks(99).Should().Be(1);
        WriteChunks.CountChunks(100).Should().Be(1);
        WriteChunks.CountChunks(101).Should().Be(2);
        WriteChunks.CountChunks(250).Should().Be(3);
        WriteChunks.CountChunks(500).Should().Be(5);
    }

    [Fact]
    public void Execute_splits_500_items_into_five_chunks_of_100_and_reports_progress_between_chunks()
    {
        int[] items = Enumerable.Range(1, 500).ToArray();
        var chunkSizes = new List<int>();
        var chunkIndices = new List<(int Index, int Count)>();
        var processed = new List<int>();
        var progress = new List<(int Done, int Total)>();

        WriteChunks.Execute(
            items,
            (chunk, index, count) =>
            {
                chunkSizes.Add(chunk.Count);
                chunkIndices.Add((index, count));
                foreach (int value in chunk)
                {
                    processed.Add(value);
                }
            },
            (done, total) => progress.Add((done, total)),
            CancellationToken.None);

        chunkSizes.Should().Equal(100, 100, 100, 100, 100);
        chunkIndices.Should().Equal((0, 5), (1, 5), (2, 5), (3, 5), (4, 5));
        processed.Should().Equal(items);
        progress.Should().Equal((100, 500), (200, 500), (300, 500), (400, 500), (500, 500));
    }

    [Fact]
    public void Execute_handles_partial_final_chunk_and_empty_input()
    {
        int[] items = Enumerable.Range(0, 250).ToArray();
        var progress = new List<(int Done, int Total)>();
        var sizes = new List<int>();

        WriteChunks.Execute(
            items,
            (chunk, _, _) => sizes.Add(chunk.Count),
            (done, total) => progress.Add((done, total)),
            CancellationToken.None);

        sizes.Should().Equal(100, 100, 50);
        progress.Should().Equal((100, 250), (200, 250), (250, 250));

        int emptyCalls = 0;
        WriteChunks.Execute(
            Array.Empty<int>(),
            (_, _, _) => emptyCalls++,
            (_, _) => emptyCalls++,
            CancellationToken.None);
        emptyCalls.Should().Be(0);
    }

    [Fact]
    public void Cancellation_after_first_chunk_stops_before_second_chunk()
    {
        int[] items = Enumerable.Range(0, 500).ToArray();
        using var cts = new CancellationTokenSource();
        int chunksRun = 0;
        var reported = new List<(int Done, int Total)>();

        Action act = () => WriteChunks.Execute(
            items,
            (_, _, _) => chunksRun++,
            (done, total) =>
            {
                reported.Add((done, total));
                if (done >= 100)
                {
                    cts.Cancel();
                }
            },
            cts.Token);

        act.Should().Throw<OperationCanceledException>();
        chunksRun.Should().Be(1);
        reported.Should().Equal((100, 500));
    }

    [Fact]
    public void Pre_cancelled_token_runs_zero_chunks()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int chunksRun = 0;

        Action act = () => WriteChunks.Execute(
            [1, 2, 3],
            (_, _, _) => chunksRun++,
            (_, _) => chunksRun++,
            cts.Token);

        act.Should().Throw<OperationCanceledException>();
        chunksRun.Should().Be(0);
    }

    [Fact]
    public void Invalid_chunk_size_or_negative_count_throws()
    {
        Action zeroChunk = () => WriteChunks.Execute([1], (_, _, _) => { }, (_, _) => { }, CancellationToken.None, chunkSize: 0);
        Action negativeChunk = () => WriteChunks.CountChunks(10, chunkSize: -5);
        Action negativeTotal = () => WriteChunks.CountChunks(-1);

        zeroChunk.Should().Throw<ArgumentOutOfRangeException>();
        negativeChunk.Should().Throw<ArgumentOutOfRangeException>();
        negativeTotal.Should().Throw<ArgumentOutOfRangeException>();
    }
}
