// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BenchmarkDotNet.Running;

namespace BIMproxy.Benchmarks;

internal static class Program
{
    private static void Main(string[] args)
    {
        string[] effectiveArgs = args.Length == 0 ? ["--filter", "*"] : args;
        _ = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(effectiveArgs);
    }
}
