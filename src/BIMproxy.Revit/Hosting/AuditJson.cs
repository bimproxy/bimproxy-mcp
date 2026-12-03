// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace BIMproxy.Revit.Hosting;

/// <summary>Builds the small JSON documents of audit entries written by the add-in itself, always escaped by a JSON writer.</summary>
internal static class AuditJson
{
    /// <summary>Builds a JSON document with <paramref name="write"/>.</summary>
    /// <param name="write">Writes the root value.</param>
    /// <returns>The JSON text.</returns>
    public static string Build(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Response journaled when an approval ended without the call running.</summary>
    /// <param name="errorCode">Error code of the call.</param>
    /// <param name="decision">Approval label.</param>
    /// <returns>The JSON text.</returns>
    public static string ApprovalOutcome(string errorCode, string decision) =>
        Build(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("error");
            writer.WriteString("code", errorCode);
            writer.WriteString("decision", decision);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });

    /// <summary>Arguments journaled for a reveal.</summary>
    /// <param name="alias">The alias token.</param>
    /// <returns>The JSON text.</returns>
    public static string RevealArguments(string alias) =>
        Build(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("alias", alias);
            writer.WriteEndObject();
        });

    /// <summary>Response journaled for a reveal.</summary>
    /// <param name="alias">The alias token.</param>
    /// <returns>The JSON text.</returns>
    public static string RevealResponse(string alias) =>
        Build(writer =>
        {
            writer.WriteStartObject();
            writer.WriteBoolean("revealed", true);
            writer.WriteString("alias", alias);
            writer.WriteString("scope", "next_response");
            writer.WriteEndObject();
        });
}
