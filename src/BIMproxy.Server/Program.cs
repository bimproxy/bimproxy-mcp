// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using BIMproxy.Core;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Server.Diagnostics;
using BIMproxy.Server.Docs;
using BIMproxy.Server.Expert;
using BIMproxy.Server.Expert.Api;
using BIMproxy.Server.Revit;
using BIMproxy.Server.Tools;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Server;

/// <summary>Entry point of the BIMproxy MCP server (stdio transport).</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length is 1 or 2 && string.Equals(args[0], "--print-tools-markdown", StringComparison.Ordinal))
        {
            // With a folder: one file per page (README.md and one file per toolset). Without: everything on stdout.
            if (args.Length == 2)
            {
                Directory.CreateDirectory(args[1]);
                foreach (KeyValuePair<string, string> file in ToolDocsGenerator.GenerateFiles(new McpToolCatalog()))
                {
                    WriteMarkdown(file.Value, Path.Combine(args[1], file.Key));
                }
            }
            else
            {
                WriteMarkdown(ToolDocsGenerator.Generate(new McpToolCatalog()), null);
            }

            return 0;
        }

        if (args.Length is 1 or 2 && string.Equals(args[0], "--print-data-markdown", StringComparison.Ordinal))
        {
            WriteMarkdown(DataDocsGenerator.Generate(new McpToolCatalog()), args.Length == 2 ? args[1] : null);
            return 0;
        }

        // Accent folding needs the platform's Unicode data: a process without it would let accented personal data through.
        if (!PrivacySelfCheck.Run())
        {
            Console.Error.WriteLine("BIMproxy: the privacy self-check failed (accent folding is unavailable on this computer); the server refuses to start.");
            return 1;
        }

        if (args.Length == 1 && string.Equals(args[0], "--privacy-self-check", StringComparison.Ordinal))
        {
            Console.Out.WriteLine("privacy self-check: ok");
            return 0;
        }

        // Copy the data of the former product folder before anything reads it; failures never block start-up.
        LegacyMigrationResult migration = LegacyDataMigration.Run();
        if (migration.Status == LegacyMigrationStatus.Failed)
        {
            Console.Error.WriteLine("BIMproxy: migration of the former data folder failed (" + string.Join(", ", migration.Problems) + "); it will be retried at the next start.");
        }

        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, DisableDefaults = true });

        ServerLogging.Configure(builder.Logging);

        builder.Services.AddSingleton(BimproxyLimits.Default);
        builder.Services.AddSingleton(EgressFilter.ForServer());
        builder.Services.AddSingleton(_ => new SessionStore());
        builder.Services.AddSingleton<LiveCircuitBreakerSettings>();
        builder.Services.AddSingleton(sp =>
        {
            LiveCircuitBreakerSettings liveSettings = sp.GetRequiredService<LiveCircuitBreakerSettings>();
            return new CircuitBreaker(liveSettings.GetCurrent);
        });
        builder.Services.AddSingleton<ServerApprovalWaiter>();
        builder.Services.AddSingleton<IJsonRpcRequestHandler, ServerIncomingRpcHandler>();
        builder.Services.AddSingleton<RevitGateway>();
        builder.Services.AddSingleton<McpToolCatalog>();
        builder.Services.AddSingleton<SessionToolsetRegistry>();
        builder.Services.AddSingleton<RevitRuntimeLocator>();
        builder.Services.AddSingleton(sp => ExpertServerComposition.CreateApiLookup(sp.GetRequiredService<RevitGateway>(), sp.GetRequiredService<RevitRuntimeLocator>()));
        builder.Services.AddSingleton(sp => new ServerToolExecutor(
            sp.GetRequiredService<McpToolCatalog>(),
            sp.GetRequiredService<EgressFilter>(),
            sp.GetRequiredService<RevitGateway>(),
            ExpertServerComposition.ReadSettings,
            sp.GetRequiredService<RevitApiLookup>()));
        builder.Services.AddSingleton(sp => ExpertServerComposition.Create(sp.GetRequiredService<RevitGateway>(), sp.GetRequiredService<EgressFilter>(), sp.GetRequiredService<RevitRuntimeLocator>()));
        builder.Services.AddSingleton<ToolCallBridge>();
        builder.Services.AddSingleton<ToolCallLogging>();

        builder.Services
            .AddMcpServer(BimproxyMcpServer.ConfigureMetadata)
            .WithStdioServerTransport()
            .WithListToolsHandler((request, _) =>
            {
                McpToolCatalog catalog = request.Services!.GetRequiredService<McpToolCatalog>();
                return BimproxyMcpServer.ListTools(catalog);
            })
            .WithCallToolHandler((request, cancellationToken) =>
            {
                SessionToolsetRegistry sessions = request.Services!.GetRequiredService<SessionToolsetRegistry>();
                ToolCallBridge bridge = request.Services!.GetRequiredService<ToolCallBridge>();
                ToolCallLogging logging = request.Services!.GetRequiredService<ToolCallLogging>();
                return logging.ExecuteAsync(sessions, bridge, request, cancellationToken);
            })
            .WithListResourcesHandler((_, _) => BimproxyMcpServer.ListResources())
            .WithListResourceTemplatesHandler((_, _) => BimproxyMcpServer.ListResourceTemplates())
            .WithReadResourceHandler((request, cancellationToken) => BimproxyMcpServer.ReadResourceAsync(
                request.Services!.GetRequiredService<SessionToolsetRegistry>(),
                request.Services!.GetRequiredService<ToolCallBridge>(),
                request,
                cancellationToken))
            .WithSubscribeToResourcesHandler((request, _) => BimproxyMcpServer.Subscribe(request.Services!.GetRequiredService<SessionToolsetRegistry>(), request))
            .WithUnsubscribeFromResourcesHandler((request, _) => BimproxyMcpServer.Unsubscribe(request.Services!.GetRequiredService<SessionToolsetRegistry>(), request))
            .WithListPromptsHandler((_, _) => BimproxyMcpServer.ListPrompts())
            .WithGetPromptHandler((request, _) => BimproxyMcpServer.GetPrompt(request));

        using IHost host = builder.Build();
        StartupDiagnostics.Log(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("BIMproxy.Server.Startup"));
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }

    private static void WriteMarkdown(string markdown, string? path)
    {
        if (path is null)
        {
            Console.Out.Write(markdown);
            return;
        }

        // UTF-8 without BOM whatever the console code page.
        File.WriteAllText(path, markdown, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
