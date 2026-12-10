// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core.Privacy;
using BIMproxy.Server.Diagnostics;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>
/// Unit and process-level tests for <see cref="ServerFileLoggerProvider"/>, <see cref="ServerLogging"/>,
/// and <see cref="ToolCallLogging"/>.
/// </summary>
public sealed class ServerFileLoggerTests : IDisposable
{
    private readonly List<string> _tempPaths = [];

    public void Dispose()
    {
        foreach (string path in _tempPaths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                else if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void Writes_single_line_utc_entries_with_level_category_event_id_and_message()
    {
        string dir = NewTempDir();
        // +02:00 offset: UTC is 2026-11-27T12:05:06.1234567Z.
        var fixedTime = new DateTimeOffset(2026, 11, 27, 14, 5, 6, 123, TimeSpan.FromHours(2)).AddTicks(4567);

        using (var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            MinimumLevel = LogLevel.Information,
            UtcClock = () => fixedTime,
        }))
        {
            ILogger logger = provider.CreateLogger("BIMproxy.Server.TestCategory");
            WriteLog(logger, LogLevel.Warning, new EventId(2042, "TestEvent"), "First line\r\nSecond line\nThird line");
        }

        string file = Path.Combine(dir, "server-20261127.log");
        File.Exists(file).Should().BeTrue();
        string[] lines = File.ReadAllLines(file);
        lines.Should().ContainSingle();
        lines[0].Should().Be("2026-11-27T12:05:06.1234567Z WARNING BIMproxy.Server.TestCategory [2042] First line Second line Third line");
    }

    [Fact]
    public void Exception_logs_type_name_only_and_never_exception_message()
    {
        string dir = NewTempDir();
        var fixedTime = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        const string canary = "CANARY_EXCEPTION_MESSAGE_98123";

        using (var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            MinimumLevel = LogLevel.Information,
            UtcClock = () => fixedTime,
        }))
        {
            ILogger logger = provider.CreateLogger("BIMproxy.Server.Test");
            WriteLog(logger, LogLevel.Error, new EventId(99), "Unexpected failure", new InvalidOperationException(canary));
        }

        string[] lines = File.ReadAllLines(Path.Combine(dir, "server-20261127.log"));
        lines.Should().ContainSingle();
        lines[0].Should().Contain("ERROR BIMproxy.Server.Test [99] Unexpected failure (exception=InvalidOperationException)");
        lines[0].Should().NotContain(canary);
    }

    [Fact]
    public void Rolls_by_utc_date_across_midnight()
    {
        string dir = NewTempDir();
        // 23:30 UTC on Nov 27 (even if local offset is +02:00 -> Nov 28 local, UTC is still Nov 27).
        DateTimeOffset now = new(2026, 11, 28, 1, 30, 0, TimeSpan.FromHours(2));

        using (var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            MinimumLevel = LogLevel.Information,
            UtcClock = () => now,
        }))
        {
            ILogger logger = provider.CreateLogger("RollDate");
            WriteLog(logger, LogLevel.Information, new EventId(1), "Before midnight UTC");

            now = now.AddHours(1); // 00:30 UTC on Nov 28.
            WriteLog(logger, LogLevel.Information, new EventId(2), "After midnight UTC");
        }

        string day1 = Path.Combine(dir, "server-20261127.log");
        string day2 = Path.Combine(dir, "server-20261128.log");
        File.Exists(day1).Should().BeTrue();
        File.Exists(day2).Should().BeTrue();
        File.ReadAllText(day1).Should().Contain("Before midnight UTC").And.NotContain("After midnight UTC");
        File.ReadAllText(day2).Should().Contain("After midnight UTC").And.NotContain("Before midnight UTC");
    }

    [Fact]
    public void Rolls_by_size_to_numbered_segments_and_continues_after_restart()
    {
        string dir = NewTempDir();
        var fixedTime = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        const long maxBytes = 220;

        using (var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            MinimumLevel = LogLevel.Information,
            MaxFileBytes = maxBytes,
            UtcClock = () => fixedTime,
        }))
        {
            ILogger logger = provider.CreateLogger("RollSize");
            for (int i = 0; i < 6; i++)
            {
                WriteLog(logger, LogLevel.Information, new EventId(i), FormattableString.Invariant($"Entry payload number {i} padding-xxxxxxxxxxxx"));
            }
        }

        string[] firstRunFiles = Directory.GetFiles(dir, "server-20261127*.log")
            .Select(Path.GetFileName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray()!;
        firstRunFiles.Should().Contain(["server-20261127.log", "server-20261127-1.log", "server-20261127-2.log"]);
        foreach (string file in Directory.GetFiles(dir, "server-20261127*.log"))
        {
            new FileInfo(file).Length.Should().BeLessThanOrEqualTo(maxBytes);
        }

        // Simulate a restart on the same day: writes continue at the latest segment (or roll past it), never overwriting segment 0.
        long segment0LengthBefore = new FileInfo(Path.Combine(dir, "server-20261127.log")).Length;
        using (var restarted = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            MinimumLevel = LogLevel.Information,
            MaxFileBytes = maxBytes,
            UtcClock = () => fixedTime,
        }))
        {
            ILogger logger = restarted.CreateLogger("RollSize");
            WriteLog(logger, LogLevel.Information, new EventId(100), "After restart payload padding-xxxxxxxxxxxx");
            WriteLog(logger, LogLevel.Information, new EventId(101), "After restart second payload padding-xxxxxxxxxxxx");
        }

        new FileInfo(Path.Combine(dir, "server-20261127.log")).Length.Should().Be(segment0LengthBefore);
        string combined = string.Concat(Directory.GetFiles(dir, "server-20261127-*.log").Select(File.ReadAllText));
        combined.Should().Contain("After restart payload");
        combined.Should().Contain("After restart second payload");
    }

    [Fact]
    public void Retention_keeps_14_newest_server_files_and_preserves_other_logs()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);

        // Unrelated files in the shared logs folder must never be deleted.
        string addinLog = Path.Combine(dir, "addin-20261001.log");
        string loaderLog = Path.Combine(dir, "loader.log");
        File.WriteAllText(addinLog, "addin");
        File.WriteAllText(loaderLog, "loader");

        DateTimeOffset now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

        using (var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            MinimumLevel = LogLevel.Information,
            UtcClock = () => now,
        }))
        {
            ILogger logger = provider.CreateLogger("Retention");
            for (int day = 0; day < 18; day++)
            {
                now = new DateTimeOffset(2026, 11, 1 + day, 12, 0, 0, TimeSpan.Zero);
                WriteLog(logger, LogLevel.Information, new EventId(day), FormattableString.Invariant($"Day {day}"));
            }
        }

        string[] kept = Directory.GetFiles(dir, "server-*.log")
            .Select(Path.GetFileName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray()!;
        kept.Should().HaveCount(14);
        kept[0].Should().Be("server-20261105.log");
        kept[^1].Should().Be("server-20261118.log");
        File.Exists(addinLog).Should().BeTrue();
        File.Exists(loaderLog).Should().BeTrue();
    }

    [Fact]
    public void Retention_sorts_segments_numerically_and_never_recreates_deleted_segment_zero()
    {
        string dir = NewTempDir();
        var fixedTime = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        // Force 1 line per file by setting MaxFileBytes smaller than 2 lines.
        using (var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            MinimumLevel = LogLevel.Information,
            MaxFileBytes = 100,
            MaxRetainedFiles = 14,
            UtcClock = () => fixedTime,
        }))
        {
            ILogger logger = provider.CreateLogger("SegRetention");
            for (int i = 0; i < 18; i++)
            {
                WriteLog(logger, LogLevel.Information, new EventId(i), FormattableString.Invariant($"Segment entry {i} padding-xxxxxxxxxxxxxxxxxxxxxxxxxxxx"));
            }
        }

        string[] kept = Directory.GetFiles(dir, "server-*.log")
            .Select(Path.GetFileName)
            .ToArray()!;
        kept.Should().HaveCount(14);
        // Segments 0..17 were written; newest 14 are segments 4..17 (not lexicographical -10 before -2).
        kept.Should().NotContain("server-20261127.log");
        kept.Should().NotContain("server-20261127-3.log");
        kept.Should().Contain("server-20261127-4.log");
        kept.Should().Contain("server-20261127-10.log");
        kept.Should().Contain("server-20261127-17.log");
    }

    [Theory]
    [InlineData(null, LogLevel.Information)]
    [InlineData("", LogLevel.Information)]
    [InlineData("   ", LogLevel.Information)]
    [InlineData("invalid", LogLevel.Information)]
    [InlineData("verbose", LogLevel.Information)]
    [InlineData("99", LogLevel.Information)]
    [InlineData("0", LogLevel.Information)]
    [InlineData("-1", LogLevel.Information)]
    [InlineData("Trace", LogLevel.Trace)]
    [InlineData("debug", LogLevel.Debug)]
    [InlineData("INFORMATION", LogLevel.Information)]
    [InlineData(" Warning ", LogLevel.Warning)]
    [InlineData("Error", LogLevel.Error)]
    [InlineData("Critical", LogLevel.Critical)]
    [InlineData("None", LogLevel.None)]
    public void Parses_log_level_with_information_fallback(string? raw, LogLevel expected)
    {
        ServerFileLoggerProvider.ParseLogLevel(raw).Should().Be(expected);
    }

    [Fact]
    public void Minimum_level_filters_entries_and_none_disables_all_logging()
    {
        string dir = NewTempDir();
        var fixedTime = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        using (var warningProvider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            MinimumLevel = LogLevel.Warning,
            UtcClock = () => fixedTime,
        }))
        {
            ILogger logger = warningProvider.CreateLogger("Filter");
            logger.IsEnabled(LogLevel.Information).Should().BeFalse();
            logger.IsEnabled(LogLevel.Warning).Should().BeTrue();
            WriteLog(logger, LogLevel.Information, default, "Hidden info");
            WriteLog(logger, LogLevel.Warning, default, "Visible warning");
        }

        string content = File.ReadAllText(Path.Combine(dir, "server-20261127.log"));
        content.Should().NotContain("Hidden info").And.Contain("Visible warning");

        string noneDir = NewTempDir();
        using (var noneProvider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = noneDir,
            MinimumLevel = LogLevel.None,
            UtcClock = () => fixedTime,
        }))
        {
            ILogger logger = noneProvider.CreateLogger("Filter");
            logger.IsEnabled(LogLevel.Critical).Should().BeFalse();
            WriteLog(logger, LogLevel.Critical, default, "Should not be written");
        }

        Directory.GetFiles(noneDir, "server-*.log").Should().BeEmpty();
    }

    [Fact]
    public void Log_file_is_readable_while_logger_writes_and_directory_has_user_only_acl()
    {
        string dir = NewTempDir();
        var fixedTime = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        using var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            MinimumLevel = LogLevel.Information,
            UtcClock = () => fixedTime,
        });

        ILogger logger = provider.CreateLogger("ShareRead");
        WriteLog(logger, LogLevel.Information, default, "First entry");

        string file = Path.Combine(dir, "server-20261127.log");
        using (var readerStream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(readerStream, Encoding.UTF8))
        {
            reader.ReadToEnd().Should().Contain("First entry");

            // Keep the read handle open while the logger appends a second entry.
            WriteLog(logger, LogLevel.Information, default, "Second entry while open");

            reader.ReadToEnd().Should().Contain("Second entry while open");
        }

        // Directory ACL is restricted to the current Windows user only (same as SessionStore).
        DirectorySecurity acl = new DirectoryInfo(dir).GetAccessControl();
        acl.AreAccessRulesProtected.Should().BeTrue();
        List<FileSystemAccessRule> rules = acl.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        rules.Should().ContainSingle();
        rules[0].IdentityReference.Should().Be(CurrentUserAcl.CurrentUser);
        rules[0].AccessControlType.Should().Be(AccessControlType.Allow);
        rules[0].FileSystemRights.Should().HaveFlag(FileSystemRights.FullControl);
    }

    [Fact]
    public void Failure_tolerance_never_throws_on_invalid_path_locked_file_or_broken_formatter()
    {
        // 1. Directory path points to an existing regular file.
        string blockingFile = Path.Combine(Path.GetTempPath(), "bimproxy-log-blocker-" + Guid.NewGuid().ToString("N"));
        _tempPaths.Add(blockingFile);
        File.WriteAllText(blockingFile, "not a directory");

        Action useBlockedPath = () =>
        {
            using var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions { Directory = blockingFile });
            WriteLog(provider.CreateLogger("Blocked"), LogLevel.Error, default, "Must not throw");
        };
        useBlockedPath.Should().NotThrow();

        // 2. Empty / whitespace path.
        Action useEmptyPath = () =>
        {
            using var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions { Directory = "   " });
            WriteLog(provider.CreateLogger("Empty"), LogLevel.Error, default, "Must not throw");
        };
        useEmptyPath.Should().NotThrow();

        // 3. Log file exclusively locked by another handle.
        string dir = NewTempDir();
        var fixedTime = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        string logFile = Path.Combine(dir, "server-20261127.log");
        Directory.CreateDirectory(dir);
        using (var exclusiveLock = new FileStream(logFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        using (var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            UtcClock = () => fixedTime,
        }))
        {
            Action writeLocked = () => WriteLog(provider.CreateLogger("Locked"), LogLevel.Warning, default, "Cannot write while locked");
            writeLocked.Should().NotThrow();
        }

        // 4. Formatter throws an exception.
        using (var provider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            UtcClock = () => fixedTime,
        }))
        {
            ILogger logger = provider.CreateLogger("BrokenFormatter");
            Action badFormatter = () => logger.Log(
                LogLevel.Error,
                new EventId(1),
                "state",
                null,
                static (_, _) => throw new InvalidOperationException("formatter bug"));
            badFormatter.Should().NotThrow();
        }

        // 5. Logging after Dispose is ignored without throwing.
        var disposedProvider = new ServerFileLoggerProvider(new ServerFileLoggerOptions
        {
            Directory = dir,
            UtcClock = () => fixedTime,
        });
        ILogger disposedLogger = disposedProvider.CreateLogger("Disposed");
        disposedProvider.Dispose();
        Action writeDisposed = () => WriteLog(disposedLogger, LogLevel.Information, default, "After dispose");
        writeDisposed.Should().NotThrow();
    }

    [Fact]
    public async Task Server_process_never_writes_logs_to_stdout()
    {
        string logDir = NewTempDir();
        string sessionsDir = NewTempDir();
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");

        var startInfo = new ProcessStartInfo("dotnet", $"\"{serverDll}\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment["BIMPROXY_LOG_DIR"] = logDir;
        startInfo.Environment["BIMPROXY_LOG_LEVEL"] = "Trace";
        startInfo.Environment["BIMPROXY_SESSIONS_DIR"] = sessionsDir;

        using var process = Process.Start(startInfo);
        process.Should().NotBeNull();

        Task<string> stderrTask = process!.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);

        // Send a valid MCP initialize message on stdin, wait for its JSON-RPC reply on stdout, then close stdin to stop cleanly.
        const string initializeRequest =
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"stdout-test\",\"version\":\"1.0\"}}}";
        await process.StandardInput.WriteLineAsync(initializeRequest.AsMemory(), TestContext.Current.CancellationToken);
        await process.StandardInput.FlushAsync(TestContext.Current.CancellationToken);

        string? firstStdoutLine = await process.StandardOutput
            .ReadLineAsync(TestContext.Current.CancellationToken)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        firstStdoutLine.Should().NotBeNullOrWhiteSpace("server must answer the initialize request on stdout");

        await WaitForFileAsync(logDir, "server-*.log", TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        process.StandardInput.Close();

        string remainingStdout = await process.StandardOutput
            .ReadToEndAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        string stderr = await stderrTask;

        // Every line emitted on stdout must be pure MCP JSON-RPC, never log text.
        List<string> stdoutLines = [firstStdoutLine!];
        stdoutLines.AddRange(remainingStdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        foreach (string line in stdoutLines)
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            doc.RootElement.GetProperty("jsonrpc").GetString().Should().Be("2.0");
        }

        // Both stderr and the local file sink received logs.
        stderr.Should().NotBeNullOrWhiteSpace();
        string[] logFiles = Directory.GetFiles(logDir, "server-*.log");
        logFiles.Should().ContainSingle();
        File.ReadAllText(logFiles[0]).Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("Information")]
    [InlineData("Trace")]
    public async Task Tool_call_through_fake_revit_logs_metadata_and_never_logs_canary_values(string logLevel)
    {
        string logDir = NewTempDir();
        string sessionsDir = NewTempDir();

        const string argCanary = "CANARY_ARG_CURSOR_7f3a91";
        const string docTitleCanary = "CANARY_DOCUMENT_TITLE_8b2c44.rvt";
        const string levelNameCanary = "CANARY_LEVEL_NAME_9d1e55";

        var canaryResponse = new ToolResponse<Page<LevelInfo>>(
            new Page<LevelInfo>(
                [new LevelInfo(new ElementRef(101, "u-101"), new ModelText(levelNameCanary, false, DataClass.Technical), 0, true)],
                1,
                null),
            new DocumentRef("canary-doc", new ModelText(docTitleCanary, false, DataClass.FilePath), true),
            "canary-doc.epoch.0",
            UnitsInfo.MetresProject,
            ListLevelsTool.Descriptor.UntrustedFields,
            []);

        var aliases = new AliasTable();
        ToolCallResult canaryResult = new EgressFilter(PrivacyLevel.Protected, aliases)
            .Success(canaryResponse, ContractsJsonContext.Default.ToolResponsePageLevelInfo);
        string responseJson = canaryResult.Content[0].Text!;

        // Extract the generated file alias (e.g. CHEMIN_1 / FILE_1) to assert that neither raw text nor aliases appear in logs.
        string documentAlias;
        using (JsonDocument doc = JsonDocument.Parse(responseJson))
        {
            documentAlias = doc.RootElement.GetProperty("document").GetProperty("title").GetString()!;
        }

        documentAlias.Should().NotBeNullOrWhiteSpace().And.NotContain(docTitleCanary);

        await using var revit = new FakeRevitHost(sessionsDir, _ => canaryResult);
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-log-canary-test",
            Command = "dotnet",
            Arguments = [serverDll],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BIMPROXY_SESSIONS_DIR"] = sessionsDir,
                ["BIMPROXY_LOG_DIR"] = logDir,
                ["BIMPROXY_LOG_LEVEL"] = logLevel,
            },
        });

        string unknownToolCorrelationId;
        await using (McpClient client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken))
        {
            // 1. Successful tool call carrying a canary in arguments and returning canaries + aliases in the result.
            CallToolResult okResult = await client.CallToolAsync(
                ListLevelsTool.Name,
                new Dictionary<string, object?> { ["limit"] = 10 },
                cancellationToken: TestContext.Current.CancellationToken);
            okResult.IsError.Should().NotBe(true);
            okResult.Content.OfType<TextContentBlock>().Single().Text.Should().Contain(levelNameCanary).And.Contain(documentAlias);

            // 1 bis. A cursor that was not issued by the server is refused, and its value is never logged.
            CallToolResult foreignCursor = await client.CallToolAsync(
                ListLevelsTool.Name,
                new Dictionary<string, object?> { ["limit"] = 10, ["cursor"] = argCanary },
                cancellationToken: TestContext.Current.CancellationToken);
            foreignCursor.IsError.Should().BeTrue();

            // 2. Failing tool call to verify errorCode + correlationId logging without leaking arguments.
            CallToolResult errResult = await client.CallToolAsync(
                "drop_database",
                new Dictionary<string, object?> { ["secret"] = argCanary },
                cancellationToken: TestContext.Current.CancellationToken);
            errResult.IsError.Should().BeTrue();
            using JsonDocument errDoc = JsonDocument.Parse(errResult.Content.OfType<TextContentBlock>().Single().Text);
            unknownToolCorrelationId = errDoc.RootElement.GetProperty("error").GetProperty("correlationId").GetString()!;
        }

        string[] logFiles = Directory.GetFiles(logDir, "server-*.log");
        logFiles.Should().ContainSingle();
        string fullLog = File.ReadAllText(logFiles[0]);
        string[] lines = File.ReadAllLines(logFiles[0]);

        // Every line is single-line UTC structured format.
        var linePattern = new Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z [A-Z]+ \S+ \[\d+\] .+$", RegexOptions.CultureInvariant);
        lines.Should().NotBeEmpty();
        foreach (string line in lines)
        {
            linePattern.IsMatch(line).Should().BeTrue("each log entry must be one UTC line, got: " + line);
        }

        // Metadata is present for both the successful and failing calls.
        fullLog.Should().Contain("tool=list_levels")
            .And.Contain("correlationId=")
            .And.Contain("durationMs=")
            .And.Contain("errorCode=none");
        fullLog.Should().Contain("tool=drop_database")
            .And.Contain("correlationId=" + unknownToolCorrelationId)
            .And.Contain("errorCode=tool_not_found");

        // Zero model data, arguments, results, document titles, or aliases in the log file.
        fullLog.Should().NotContain(argCanary);
        fullLog.Should().NotContain(docTitleCanary);
        fullLog.Should().NotContain(levelNameCanary);
        fullLog.Should().NotContain(documentAlias);
    }

    private static void WriteLog(ILogger logger, LogLevel level, EventId eventId, string message, Exception? exception = null) =>
        logger.Log(level, eventId, message, exception, static (msg, _) => msg);

    private string NewTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), "bimproxy-server-logs-test-" + Guid.NewGuid().ToString("N"));
        _tempPaths.Add(path);
        return path;
    }

    private static async Task WaitForFileAsync(string directory, string pattern, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        while (!deadline.IsCancellationRequested)
        {
            if (Directory.Exists(directory) && Directory.GetFiles(directory, pattern).Length > 0)
            {
                return;
            }

            await Task.Delay(25, deadline.Token);
        }

        throw new TimeoutException($"Expected a file matching '{pattern}' in '{directory}' within {timeout}.");
    }
}
