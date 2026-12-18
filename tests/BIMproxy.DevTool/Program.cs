// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Rpc;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.DevTool;

/// <summary>Developer tool for scripts/.</summary>
internal static class Program
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    // Same variable as the MCP server: pins the Revit process when several run.
    private const string ProcessVariable = "BIMPROXY_REVIT_PID";

    private static async Task<int> Main(string[] args)
    {
        // Callers read the output as UTF-8 (scripts/eval.ps1 matches names with accents).
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        if (args.Length == 0)
        {
            return Usage();
        }

        try
        {
            return args[0] switch
            {
                "sessions" => ListSessions(),
                "status" => await WithSessionAsync(PrintStatusAsync).ConfigureAwait(false),
                "can-close" when args.Length == 2 => await WithSessionAsync(s => CanCloseAsync(s, args[1])).ConfigureAwait(false),
                "wait-ready" when args.Length == 2 => await WaitReadyAsync(TimeSpan.FromSeconds(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture))).ConfigureAwait(false),
                "generate-models" when args.Length >= 2 => await WithSessionAsync(s => GenerateModelsAsync(s, args[1], args.Length > 2 ? args[2] : null)).ConfigureAwait(false),
                "call" when args.Length >= 2 => await WithSessionAsync(s => CallAsync(s, args[1], args.Length > 2 ? args[2] : "{}")).ConfigureAwait(false),
                "dev" when args.Length >= 2 => await WithSessionAsync(s => DevAsync(s, args[1], args.Length > 2 ? args[2] : "{}")).ConfigureAwait(false),
                _ => Usage(),
            };
        }
        catch (TransportException ex)
        {
            await Console.Error.WriteLineAsync("Transport error: " + ex.Message).ConfigureAwait(false);
            return 1;
        }
        catch (JsonRpcException ex)
        {
            await Console.Error.WriteLineAsync($"Add-in error {ex.Code}: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
        catch (JsonException ex)
        {
            await Console.Error.WriteLineAsync("Invalid JSON arguments (in Windows PowerShell 5.1, escape inner quotes as \\\"): " + ex.Message).ConfigureAwait(false);
            return 1;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("""
            Usage: BIMproxy.DevTool <command>
              sessions                         List live BIMproxy sessions.
            The other commands use the Revit process in BIMPROXY_REVIT_PID when it is set, else the first session.
              status                           Print the open documents of the Revit instance.
              can-close <work-folder>          Exit 0 only if every open document is an unmodified copy in <work-folder>.
              wait-ready <seconds>             Wait until a BIMproxy instance answers.
              generate-models <dir> [template] Generate the test models (Debug add-in only).
              call <tool> [json-arguments]     Call a tool directly and print the exact result (@file reads the arguments from a UTF-8 file).
              dev <method> [json-params]       Call a Debug dev method (e.g. dev mutateLevel {"action":"save"}); @file reads the parameters from a UTF-8 file.
            """);
        return 1;
    }

    private static int ListSessions()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        foreach (SessionInfo session in sessions)
        {
            Console.WriteLine($"pid={session.ProcessId} revit={session.HostVersion} protocol={session.ProtocolVersion} started={session.ProcessStartTimeUtc:O}");
        }

        return sessions.Count == 0 ? 2 : 0;
    }

    private static async Task<int> WithSessionAsync(Func<ClientSession, Task<int>> action)
    {
        SessionInfo? target = FindSession();
        if (target is null)
        {
            await Console.Error.WriteLineAsync("No running Revit instance with BIMproxy" + PinnedSuffix() + ".").ConfigureAwait(false);
            return 2;
        }

        using ClientSession session = await PipeClient.ConnectAsync(target, "BIMproxy.DevTool", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, CancellationToken.None).ConfigureAwait(false);
        return await action(session).ConfigureAwait(false);
    }

    private static SessionInfo? FindSession()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        int? pinned = PinnedProcessId();
        return pinned is { } pid ? sessions.FirstOrDefault(s => s.ProcessId == pid) : sessions.Count > 0 ? sessions[0] : null;
    }

    private static int? PinnedProcessId() =>
        int.TryParse(Environment.GetEnvironmentVariable(ProcessVariable), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int pid) && pid > 0 ? pid : null;

    private static string PinnedSuffix() => PinnedProcessId() is { } pid ? " for process " + pid : string.Empty;

    private static async Task<HostStatusResult> GetStatusAsync(ClientSession session)
    {
        JsonElement result = await session.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, EmptyObject(), CancellationToken.None).ConfigureAwait(false);
        return result.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
    }

    private static async Task<int> PrintStatusAsync(ClientSession session)
    {
        HostStatusResult status = await GetStatusAsync(session).ConfigureAwait(false);
        Console.WriteLine($"Revit {status.HostVersion} pid={status.ProcessId} documents={status.Documents.Count}");
        foreach (HostDocumentStatus document in status.Documents)
        {
            Console.WriteLine($"  {(document.IsActive ? "*" : " ")} {document.Title} modified={document.IsModified} path={document.PathName}");
        }

        return 0;
    }

    private static async Task<int> CanCloseAsync(ClientSession session, string workFolder)
    {
        string root = Path.GetFullPath(workFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        HostStatusResult status = await GetStatusAsync(session).ConfigureAwait(false);
        List<HostDocumentStatus> unsafeDocuments = status.Documents
            .Where(d => d.IsModified || string.IsNullOrEmpty(d.PathName) || !Path.GetFullPath(d.PathName).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (HostDocumentStatus document in unsafeDocuments)
        {
            await Console.Error.WriteLineAsync($"Not safe to close: '{document.Title}' (modified={document.IsModified}, path={document.PathName})").ConfigureAwait(false);
        }

        return unsafeDocuments.Count == 0 ? 0 : 3;
    }

    private static async Task<int> WaitReadyAsync(TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (PinnedProcessId() is { } pid && !IsRunning(pid))
            {
                await Console.Error.WriteLineAsync("Revit process " + pid + " exited before BIMproxy was ready.").ConfigureAwait(false);
                return 2;
            }

            if (FindSession() is { } target)
            {
                try
                {
                    using ClientSession session = await PipeClient.ConnectAsync(target, "BIMproxy.DevTool", "0", MaxMessageBytes, TimeSpan.FromSeconds(5), NullLogger.Instance, CancellationToken.None).ConfigureAwait(false);
                    await GetStatusAsync(session).ConfigureAwait(false);
                    Console.WriteLine("BIMproxy is ready (Revit pid " + target.ProcessId + ").");
                    return 0;
                }
                catch (TransportException)
                {
                    // Revit still starting: retry.
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }

        await Console.Error.WriteLineAsync("Timed out waiting for BIMproxy" + PinnedSuffix() + ".").ConfigureAwait(false);
        return 2;
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            // No process with this id.
            return false;
        }
    }

    private static async Task<int> GenerateModelsAsync(ClientSession session, string directory, string? template)
    {
        string parameters = JsonSerializer.Serialize(new Dictionary<string, string?> { ["outputDirectory"] = Path.GetFullPath(directory), ["templatePath"] = template }, DevToolJsonContext.Default.DictionaryStringString);
        JsonElement result = await session.Connection.SendRequestAsync(IpcProtocol.DevMethodPrefix + "generateTestModels", Parse(parameters), CancellationToken.None).ConfigureAwait(false);
        Console.WriteLine(result.GetRawText());
        return 0;
    }

    private static string ReadArgument(string argument) =>
        argument.StartsWith('@') ? File.ReadAllText(argument.Substring(1), System.Text.Encoding.UTF8) : argument;

    private static async Task<int> CallAsync(ClientSession session, string tool, string arguments)
    {
        var call = new ToolCallParams(tool, Parse(ReadArgument(arguments)), Guid.NewGuid().ToString("N"), "BIMproxy.DevTool");
        JsonElement result = await session.Connection.SendRequestAsync(IpcProtocol.ToolsCallMethod, JsonSerializer.SerializeToElement(call, ContractsJsonContext.Default.ToolCallParams), CancellationToken.None).ConfigureAwait(false);
        ToolCallResult toolResult = result.Deserialize(ContractsJsonContext.Default.ToolCallResult)!;
        foreach (ContentBlock block in toolResult.Content)
        {
            Console.WriteLine(block.Text);
        }

        return toolResult.IsError ? 1 : 0;
    }

    private static async Task<int> DevAsync(ClientSession session, string method, string parameters)
    {
        JsonElement result = await session.Connection.SendRequestAsync(IpcProtocol.DevMethodPrefix + method, Parse(ReadArgument(parameters)), CancellationToken.None).ConfigureAwait(false);
        Console.WriteLine(result.GetRawText());
        return 0;
    }

    private static JsonElement EmptyObject() => Parse("{}");

    private static JsonElement Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

/// <summary>Source-generated JSON metadata of the dev tool.</summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, string?>))]
internal sealed partial class DevToolJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
