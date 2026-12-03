// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Expert;

namespace BIMproxy.Core.Expert;

/// <summary>What the audit journal keeps of a script call (ADR 0027 §2): the code, the purpose, the mode and the limits, not the binary.</summary>
public static class ScriptJournal
{
    /// <summary>Approval label recorded when the user refused a script (or did not answer).</summary>
    public const string RefusedLabel = "refused-user";

    /// <summary>Returns the arguments to store in the journal: the compiled assembly is replaced by its size, the seal is dropped.</summary>
    /// <param name="tool">Tool name.</param>
    /// <param name="argumentsJson">The exact arguments received.</param>
    /// <returns>The arguments to journal.</returns>
    public static string RedactArguments(string tool, string argumentsJson)
    {
        if (!string.Equals(tool, ExecuteCsharpTool.Name, StringComparison.Ordinal))
        {
            return argumentsJson;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return argumentsJson;
            }

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    if (string.Equals(property.Name, "seal", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (string.Equals(property.Name, "assembly", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                    {
                        writer.WriteString(property.Name, "(compiled assembly: " + (property.Value.GetString()!.Length * 3 / 4).ToString(CultureInfo.InvariantCulture) + " bytes)");
                        continue;
                    }

                    property.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (JsonException)
        {
            // Not an object we can read: the journal keeps what was received, which never holds a valid assembly then.
            return argumentsJson;
        }
    }

    /// <summary>Returns the approval label of a failed call that deserves its own (the user refused the script), else null.</summary>
    /// <param name="errorCode">Error code of the call, or null.</param>
    /// <returns>The label, or null.</returns>
    public static string? ApprovalLabelFor(string? errorCode) =>
        string.Equals(errorCode, ErrorCodes.UserRefused, StringComparison.Ordinal) ? RefusedLabel : null;
}
