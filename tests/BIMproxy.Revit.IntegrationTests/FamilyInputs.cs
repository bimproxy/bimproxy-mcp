// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Families a test brings into the model itself: from the Revit 2027 libraries (through an allowed folder alias) or from a family
/// template made into a family with the family editor. Each load is queued for undo; a family that cannot be had adds its reason
/// to <c>skipped</c> and returns null, so the calling test skips instead of passing without having run.
/// </summary>
internal static class FamilyInputs
{
    private const string LibraryAlias = "familylib";
    private const string TemplateAlias = "familytemplates";
    private const string OutputAlias = "familyout";

    private static string Autodesk => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", "RVT 2027");

    /// <summary>
    /// Loads the first family of the libraries whose file name holds one of the names (tried in order; the first one that exists
    /// wins, a file named exactly so before the others) and returns its first type. A family already in the model is not loaded again.
    /// </summary>
    public static async Task<long?> FromLibraryAsync(
        McpClient client,
        ClientSession dev,
        List<string> undoCallIds,
        HashSet<string> confirmedUndos,
        List<string> skipped,
        string what,
        params string[] nameContains)
    {
        string libraries = Path.Combine(Autodesk, "Libraries");
        if (!Directory.Exists(libraries))
        {
            skipped.Add(what + ": no family library under " + libraries);
            return null;
        }

        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"" + LibraryAlias + "\",\"path\":" + JsonSerializer.Serialize(libraries) + ",\"write\":false}]");
        try
        {
            JsonElement? file = null;
            foreach (string name in nameContains)
            {
                JsonElement listed = await ReadJsonAsync(client, "list_family_files", new() { ["folder"] = LibraryAlias, ["nameContains"] = name, ["limit"] = 100 });
                file = listed.GetProperty("data").GetProperty("items").EnumerateArray()
                    .Where(f => !f.GetProperty("typeCatalog").GetBoolean())
                    .OrderBy(f => string.Equals(f.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(f => f.GetProperty("path").GetString(), StringComparer.Ordinal)
                    .Select(f => (JsonElement?)f)
                    .FirstOrDefault();
                if (file is not null)
                {
                    break;
                }
            }

            if (file is not { } found)
            {
                skipped.Add(what + ": no family file named like '" + string.Join("', '", nameContains) + "' in the libraries");
                return null;
            }

            if (found.GetProperty("loaded").GetBoolean())
            {
                JsonElement types = await CallJsonAsync(client, "list_types", new() { ["familyName"] = found.GetProperty("name").GetString() });
                return types.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
            }

            JsonElement loaded = await WriteJsonAsync(client, "load_family", new() { ["folder"] = LibraryAlias, ["path"] = found.GetProperty("path").GetString() });
            undoCallIds.Add(UndoId(loaded));
            _ = confirmedUndos.Add(undoCallIds[^1]);
            return loaded.GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("element").GetProperty("id").GetInt64();
        }
        finally
        {
            _ = await SetFoldersAsync(dev, previousFolders);
        }
    }

    /// <summary>
    /// Makes a family from the family template file (searched below Family Templates), saves it in the test output folder and
    /// loads it; returns its first type.
    /// </summary>
    public static async Task<long?> FromTemplateAsync(
        McpClient client,
        ClientSession dev,
        List<string> undoCallIds,
        HashSet<string> confirmedUndos,
        List<string> skipped,
        string what,
        string templateFileName)
    {
        string templates = Path.Combine(Autodesk, "Family Templates");
        string? relative = Directory.Exists(templates)
            ? Directory.EnumerateFiles(templates, templateFileName, SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(templates, p).Replace('\\', '/'))
                .OrderBy(p => p, StringComparer.Ordinal)
                .FirstOrDefault()
            : null;
        if (relative is null)
        {
            skipped.Add(what + ": the template " + templateFileName + " is not installed");
            return null;
        }

        string familyName = "BIMproxy " + Guid.NewGuid().ToString("N")[..8];
        string output = Path.Combine(TestInstance.OutputFolder, "bimproxy-family-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(output);
        string previousFolders = await SetFoldersAsync(
            dev,
            "[{\"alias\":\"" + TemplateAlias + "\",\"path\":" + JsonSerializer.Serialize(templates) + ",\"write\":false},{\"alias\":\"" + OutputAlias + "\",\"path\":" + JsonSerializer.Serialize(output) + ",\"write\":true}]");
        string? familyDocument = null;
        try
        {
            JsonElement created = await WriteJsonAsync(client, "edit_family", new() { ["operation"] = "new_family", ["templateFolder"] = TemplateAlias, ["templatePath"] = relative });
            familyDocument = created.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;
            JsonElement saved = await WriteJsonAsync(client, "save_document", new() { ["documentId"] = familyDocument, ["mode"] = "save_as", ["folder"] = OutputAlias, ["fileName"] = familyName, ["confirm"] = true });
            familyDocument = saved.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;
            File.Exists(Path.Combine(output, familyName + ".rfa")).Should().BeTrue();

            JsonElement loaded = await WriteJsonAsync(client, "load_family", new() { ["familyDocumentId"] = familyDocument });
            undoCallIds.Add(UndoId(loaded));
            _ = confirmedUndos.Add(undoCallIds[^1]);
            JsonElement types = loaded.GetProperty("data").GetProperty("data").GetProperty("types");
            types.GetArrayLength().Should().BeGreaterThan(0, "a family made from a template has a type once loaded");
            return types[0].GetProperty("element").GetProperty("id").GetInt64();
        }
        finally
        {
            if (familyDocument is not null)
            {
                _ = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("close_document", new() { ["documentId"] = familyDocument, ["discardChanges"] = true, ["confirm"] = true, ["idempotencyKey"] = Key("family-close") }),
                    cancellationToken: Ct);
            }

            _ = await SetFoldersAsync(dev, previousFolders);
        }
    }
}
