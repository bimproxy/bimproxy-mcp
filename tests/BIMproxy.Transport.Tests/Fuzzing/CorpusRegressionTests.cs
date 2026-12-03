// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Transport.Tests.Fuzzing;

/// <summary>
/// Replays every saved regression input in <c>tests/BIMproxy.Transport.Tests/Corpus/</c> so that
/// any malformed input discovered once stays permanently covered.
/// </summary>
public sealed class CorpusRegressionTests
{
    private const int MaxMessageBytes = 1024 * 1024;
    private static readonly string CorpusRoot = Path.Combine(FindRepositoryRoot(), "tests", "BIMproxy.Transport.Tests", "Corpus");

    public static IEnumerable<object[]> JsonRpcCorpusFiles() => EnumerateCorpus("JsonRpc");

    public static IEnumerable<object[]> ListLevelsCorpusFiles() => EnumerateCorpus("ListLevels");

    public static IEnumerable<object[]> FrameCorpusFiles() => EnumerateCorpus("Frames");

    [Theory]
    [MemberData(nameof(JsonRpcCorpusFiles))]
    public void Corpus_JsonRpcMessage_only_throws_JsonException(string relativePath)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(CorpusRoot, relativePath));
        JsonDeserializationFuzzTests.AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.JsonRpcMessage);
    }

    [Theory]
    [MemberData(nameof(ListLevelsCorpusFiles))]
    public void Corpus_ListLevelsRequest_only_throws_JsonException(string relativePath)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(CorpusRoot, relativePath));
        JsonDeserializationFuzzTests.AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.ListLevelsRequest);
    }

    [Fact]
    public async Task Finding01_two_concatenated_garbage_frames_deadlock_pipe()
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(CorpusRoot, "Findings", "finding-01-two-garbage-frames-deadlock.bin"));
        await ReplayFrameAgainstFreshHostAsync(bytes);
    }

    private static async Task ReplayFrameAgainstFreshHostAsync(byte[] bytes)
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        using var stop = new CancellationTokenSource();
        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "corpus-test", "0", "0", "corpus-instance"),
                MaxMessageBytes = MaxMessageBytes,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
            },
            new PipeConnectionFuzzTests.EchoHandler(),
            NullLogger.Instance);

        Task hostTask = host.RunAsync(stop.Token);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));

            await PipeConnectionFuzzTests.SendRawAfterHandshakeAsync(pipeName, token, bytes, MaxMessageBytes, deadline.Token);
            hostTask.IsFaulted.Should().BeFalse();
            await PipeConnectionFuzzTests.VerifyHealthyConnectionAsync(pipeName, token, MaxMessageBytes, deadline.Token);
        }
        finally
        {
            await stop.CancelAsync();
            await hostTask;
        }
    }

    [Theory]
    [MemberData(nameof(FrameCorpusFiles))]
    public async Task Corpus_PipeFrame_never_crashes_or_hangs_host(string relativePath)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(CorpusRoot, relativePath));
        await ReplayFrameAgainstFreshHostAsync(bytes);
    }

    private static IEnumerable<object[]> EnumerateCorpus(string category)
    {
        string folder = Path.Combine(CorpusRoot, category);
        if (!Directory.Exists(folder))
        {
            return [];
        }

        return Directory.GetFiles(folder, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(static f => f, StringComparer.Ordinal)
            .Select(f => new object[] { Path.GetRelativePath(CorpusRoot, f) });
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root (BIMproxy.slnx) not found.");
    }
}
