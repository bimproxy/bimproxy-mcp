// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Revit.Vision;

/// <summary>A line of text read in an image, with its box in image pixels.</summary>
public sealed record OcrLine(string Text, double X, double Y, double Width, double Height);

/// <summary>The result of reading an image with the local OCR.</summary>
public sealed record OcrReadResult(IReadOnlyList<OcrLine> Lines, bool Partial);

/// <summary>
/// Runs the local OCR helper (<c>ocr\BIMproxy.Ocr.exe</c> next to the add-in, or <c>BIMPROXY_OCR_EXE</c>) on an image file
/// (docs/adr/0019-vision.md).
/// </summary>
public sealed partial class OcrClient
{
    /// <summary>Environment variable overriding the helper path.</summary>
    public const string ExecutableVariable = "BIMPROXY_OCR_EXE";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly ILogger<OcrClient> _logger;

    /// <summary>Initializes a new instance.</summary>
    public OcrClient(ILogger<OcrClient> logger)
    {
        _logger = logger;
    }

    /// <summary>Reads the text of an image.</summary>
    public OcrReadResult? Read(string imagePath)
    {
        string exe = Environment.GetEnvironmentVariable(ExecutableVariable)
            ?? Path.Combine(Path.GetDirectoryName(typeof(OcrClient).Assembly.Location) ?? ".", "ocr", "BIMproxy.Ocr.exe");
        if (!File.Exists(exe))
        {
            LogUnavailable(_logger, "helper not found");
            return null;
        }

        // The path is a BIMproxy temporary file (no quote inside); ArgumentList does not exist on .NET Framework.
        var start = new ProcessStartInfo(exe, "\"" + imagePath + "\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using var process = Process.Start(start);
        if (process is null)
        {
            LogUnavailable(_logger, "process did not start");
            return null;
        }

        System.Threading.Tasks.Task<string> output = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync(); // drained so the process never blocks; never logged (may hold text)
        if (!process.WaitForExit((int)Timeout.TotalMilliseconds))
        {
            process.Kill();
            LogUnavailable(_logger, "timeout");
            return null;
        }

        if (process.ExitCode != 0)
        {
            LogUnavailable(_logger, "exit code " + process.ExitCode);
            return null;
        }

        try
        {
            using JsonDocument json = JsonDocument.Parse(output.GetAwaiter().GetResult());

            // A helper that does not say whether it was complete is treated as partial.
            bool partial = !json.RootElement.TryGetProperty("partial", out JsonElement partialElement)
                || partialElement.ValueKind != JsonValueKind.False;
            var lines = new List<OcrLine>();
            foreach (JsonElement line in json.RootElement.GetProperty("lines").EnumerateArray())
            {
                lines.Add(new OcrLine(
                    line.GetProperty("text").GetString() ?? string.Empty,
                    line.GetProperty("x").GetDouble(),
                    line.GetProperty("y").GetDouble(),
                    line.GetProperty("width").GetDouble(),
                    line.GetProperty("height").GetDouble()));
            }

            return new OcrReadResult(lines, partial);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            LogUnavailable(_logger, "invalid output: " + ex.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(EventId = 1101, Level = LogLevel.Warning, Message = "Local OCR unavailable: {Reason}. Captures are refused (fail-closed).")]
    private static partial void LogUnavailable(ILogger logger, string reason);
}
