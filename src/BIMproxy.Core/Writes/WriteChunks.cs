// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

namespace BIMproxy.Core.Writes;

/// <summary>
/// Pure chunking helper for mass write operations: splits work into internal chunks
/// (default 100 items), reports progress between chunks, and checks cancellation before and after every chunk.
/// </summary>
public static class WriteChunks
{
    /// <summary>Default number of items processed per internal chunk inside one Revit <c>TransactionGroup</c>.</summary>
    public const int DefaultChunkSize = 100;

    /// <summary>Returns the number of chunks needed to process <paramref name="totalItems"/> items.</summary>
    /// <param name="totalItems">Total number of items.</param>
    /// <param name="chunkSize">Maximum items per chunk; defaults to <see cref="DefaultChunkSize"/>.</param>
    /// <returns>Zero when <paramref name="totalItems"/> is zero; otherwise at least one.</returns>
    public static int CountChunks(int totalItems, int chunkSize = DefaultChunkSize)
    {
        if (totalItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalItems), "Total item count must not be negative.");
        }

        if (chunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be positive.");
        }

        return totalItems == 0 ? 0 : (totalItems + chunkSize - 1) / chunkSize;
    }

    /// <summary>
    /// Processes <paramref name="items"/> in chunks of at most <paramref name="chunkSize"/> elements,
    /// calling <paramref name="processChunk"/> for each slice, invoking <paramref name="reportProgress"/> after each chunk,
    /// and checking <paramref name="cancellationToken"/> before and after every chunk.
    /// </summary>
    /// <typeparam name="T">Item type.</typeparam>
    /// <param name="items">Items to process.</param>
    /// <param name="processChunk">Chunk processor receiving the slice, zero-based chunk index, and total chunk count.</param>
    /// <param name="reportProgress">Progress reporter receiving <c>(done, total)</c> after each chunk.</param>
    /// <param name="cancellationToken">Cancellation token observed between chunks.</param>
    /// <param name="chunkSize">Maximum items per chunk; defaults to <see cref="DefaultChunkSize"/> (100).</param>
    public static void Execute<T>(
        IReadOnlyList<T> items,
        Action<IReadOnlyList<T>, int, int> processChunk,
        Action<int, int> reportProgress,
        CancellationToken cancellationToken,
        int chunkSize = DefaultChunkSize)
    {
        if (items is null)
        {
            throw new ArgumentNullException(nameof(items));
        }

        if (processChunk is null)
        {
            throw new ArgumentNullException(nameof(processChunk));
        }

        if (reportProgress is null)
        {
            throw new ArgumentNullException(nameof(reportProgress));
        }

        if (chunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be positive.");
        }

        int total = items.Count;
        cancellationToken.ThrowIfCancellationRequested();
        if (total == 0)
        {
            return;
        }

        int chunkCount = CountChunks(total, chunkSize);
        int offset = 0;
        for (int chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int count = Math.Min(chunkSize, total - offset);
            var slice = new ReadOnlySlice<T>(items, offset, count);
            processChunk(slice, chunkIndex, chunkCount);

            offset += count;
            reportProgress(offset, total);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private sealed class ReadOnlySlice<T> : IReadOnlyList<T>
    {
        private readonly IReadOnlyList<T> _source;
        private readonly int _offset;

        public ReadOnlySlice(IReadOnlyList<T> source, int offset, int count)
        {
            _source = source;
            _offset = offset;
            Count = count;
        }

        public int Count { get; }

        public T this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                return _source[_offset + index];
            }
        }

        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < Count; i++)
            {
                yield return _source[_offset + i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
