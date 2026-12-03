// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace BIMproxy.Server.Tests;

/// <summary>The real server process folds accents (it must not run with invariant globalization) and refuses to start otherwise.</summary>
public sealed class PrivacySelfCheckProcessTests
{
    [Fact]
    public async Task The_real_server_process_finds_accented_personal_data()
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var start = new ProcessStartInfo("dotnet", "\"" + serverDll + "\" --privacy-self-check")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        process.WaitForExit(30_000).Should().BeTrue();

        process.ExitCode.Should().Be(0, "the privacy self-check runs the accent folding of the server process (stderr: {0})", await error);
        (await output).Should().Contain("ok");
    }

    [Fact]
    public void The_server_runtime_configuration_does_not_enable_invariant_globalization()
    {
        string runtimeConfig = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.runtimeconfig.json"));

        runtimeConfig.Should().NotContain("System.Globalization.Invariant\": true");
    }
}
