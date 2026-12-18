// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for toolset <c>documents</c> and <c>manage_groups</c> on <c>BIMproxy-Test-Building.rvt</c>.
/// Nothing here moves the open document: <c>save_as</c> is only dry-run or refused, and the model that <c>open_document</c> opens is a
/// copy in a temporary allowed folder, closed again through the Debug dev method <c>bimproxy/dev/closeDocument</c>. No test
/// model name is assumed: levels and types are found by position.
/// </summary>
public sealed class DocumentsSessionInRevitTests
{
    private const string FilesMethod = IpcProtocol.DevMethodPrefix + "files";
    private const string CloseDocumentMethod = IpcProtocol.DevMethodPrefix + "closeDocument";

    [Fact]
    public async Task State_save_checkpoint_and_save_as_respect_the_allowed_folders_and_never_move_the_document()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Assert.SkipUnless(await CountAsync(client, "OST_Walls") >= 2, "Requires BIMproxy-Test-Building.rvt.");
        string temp = Path.Combine(TestInstance.OutputFolder, "bimproxy-docs-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(temp);
        string previousFolders = (await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct)).GetProperty("folders").GetRawText();
        await SaveAsync(dev);
        string? infoCallId = null;

        try
        {
            _ = await dev.Connection.SendRequestAsync(
                FilesMethod,
                Json("{\"folders\":[{\"alias\":\"docs\",\"path\":" + JsonSerializer.Serialize(temp) + ",\"write\":true},{\"alias\":\"docsro\",\"path\":" + JsonSerializer.Serialize(temp) + ",\"write\":false}]}"),
                Ct);

            // 1. The state is in get_document_info: a class of place, never a path.
            JsonElement info = await CallAsync(client, "get_document_info", new());
            JsonElement data = info.GetProperty("data");
            data.GetProperty("pathClass").GetString().Should().Be("disk");
            data.GetProperty("canSave").GetBoolean().Should().BeTrue();
            data.GetProperty("lastSavedUtc").GetString().Should().NotBeNullOrEmpty();
            data.GetProperty("activeViewId").GetInt64().Should().BeGreaterThan(0);
            data.TryGetProperty("worksharingRole", out _).Should().BeFalse("the test model is not workshared");
            info.GetRawText().Should().NotContain(temp.Replace("\\", "\\\\", StringComparison.Ordinal));

            // 2. Nothing unsaved: save has nothing to do and needs no confirmation.
            JsonElement nothing = await WriteAsync(client, "save_document", new() { ["mode"] = "save" });
            nothing.GetProperty("data").GetProperty("data").GetProperty("saved").GetBoolean().Should().BeFalse();

            // 3. Change the project number, then save needs confirmation; a dry run changes nothing on disk.
            string number = "Session-" + Guid.NewGuid().ToString("N")[..6];
            JsonElement set = await WriteAsync(client, "set_project_info", new() { ["number"] = number, ["status"] = "APD" });
            infoCallId = UndoId(set);
            set.GetProperty("data").GetProperty("data").GetProperty("fields").GetArrayLength().Should().Be(2);
            (await IsModifiedAsync(dev)).Should().BeTrue();
            (await CountProjectNumbersAsync(client, number)).Should().Be(1);

            JsonElement dry = await WriteAsync(client, "save_document", new() { ["mode"] = "save", ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("data").GetProperty("saved").GetBoolean().Should().BeFalse();
            (await IsModifiedAsync(dev)).Should().BeTrue("a dry run saves nothing");
            CallToolResult unconfirmed = await RawWriteAsync(client, "save_document", new() { ["mode"] = "save" });
            unconfirmed.IsError.Should().BeTrue();
            Text(unconfirmed).Should().Contain("confirmation_required");
            (await IsModifiedAsync(dev)).Should().BeTrue("nothing is saved without confirmation");

            // 4. Checkpoints: the copy holds the last saved state, refuses read-only folders and escapes, and never overwrites.
            JsonElement created = await WriteAsync(client, "checkpoint", new() { ["operation"] = "create", ["folder"] = "docs", ["name"] = "before docs" });
            created.GetProperty("data").GetProperty("data").GetProperty("documentHasUnsavedChanges").GetBoolean().Should().BeTrue();
            string[] files = Directory.GetFiles(temp, "*.rvt");
            files.Should().HaveCount(1);
            Path.GetFileName(files[0]).Should().StartWith("before-docs-");
            created.GetRawText().Should().NotContain(temp.Replace("\\", "\\\\", StringComparison.Ordinal), "full paths never leave BIMproxy");
            (await IsModifiedAsync(dev)).Should().BeTrue("a checkpoint does not touch the open document");
            (await ActivePathAsync(dev)).Should().NotStartWith(temp, "the open document stays on its own file");

            JsonElement listed = await WriteAsync(client, "checkpoint", new() { ["operation"] = "list", ["folder"] = "docs" });
            listed.GetProperty("data").GetProperty("data").GetProperty("checkpoints").GetArrayLength().Should().Be(1);
            CallToolResult readOnly = await RawWriteAsync(client, "checkpoint", new() { ["operation"] = "create", ["folder"] = "docsro" });
            Text(readOnly).Should().Contain("folder_not_allowed");
            CallToolResult escape = await RawWriteAsync(client, "checkpoint", new() { ["operation"] = "create", ["folder"] = "docs", ["subfolder"] = ".." });
            Text(escape).Should().Contain("folder_not_allowed");
            CallToolResult unknown = await RawWriteAsync(client, "checkpoint", new() { ["operation"] = "create", ["folder"] = "nope" });
            Text(unknown).Should().Contain("folder_not_allowed");

            // 5. save: confirmed, it writes the document; the undo of the project information then restores the values.
            JsonElement saved = await WriteAsync(client, "save_document", new() { ["mode"] = "save", ["confirm"] = true });
            saved.GetProperty("data").GetProperty("data").GetProperty("saved").GetBoolean().Should().BeTrue();
            (await IsModifiedAsync(dev)).Should().BeFalse();
            await UndoAsync(client, set);
            infoCallId = null;
            (await CountProjectNumbersAsync(client, number)).Should().Be(0);
            await SaveAsync(dev);

            // 6. save_as: dry run and refusals only, the document never moves.
            JsonElement asDry = await WriteAsync(client, "save_document", new() { ["mode"] = "save_as", ["folder"] = "docs", ["fileName"] = "copy-docs", ["dryRun"] = true });
            asDry.GetProperty("data").GetProperty("data").GetProperty("saved").GetBoolean().Should().BeFalse();
            File.Exists(Path.Combine(temp, "copy-docs.rvt")).Should().BeFalse();
            Text(await RawWriteAsync(client, "save_document", new() { ["mode"] = "save_as", ["folder"] = "docsro", ["fileName"] = "x" })).Should().Contain("folder_not_allowed");
            Text(await RawWriteAsync(client, "save_document", new() { ["mode"] = "save_as", ["folder"] = "docs", ["fileName"] = "..\\evil" })).Should().Contain("invalid_arguments");
            Text(await RawWriteAsync(client, "save_document", new() { ["mode"] = "save_as", ["folder"] = "docs" })).Should().Contain("invalid_arguments");
            File.WriteAllText(Path.Combine(temp, "taken.rvt"), "not a model");
            CallToolResult exists = await RawWriteAsync(client, "save_document", new() { ["mode"] = "save_as", ["folder"] = "docs", ["fileName"] = "taken", ["confirm"] = true });
            exists.IsError.Should().BeTrue("an existing file is not replaced without 'overwrite'");
            File.ReadAllText(Path.Combine(temp, "taken.rvt")).Should().Be("not a model");
            CallToolResult noConfirm = await RawWriteAsync(client, "save_document", new() { ["mode"] = "save_as", ["folder"] = "docs", ["fileName"] = "taken", ["overwrite"] = true });
            Text(noConfirm).Should().Contain("confirmation_required");
            File.ReadAllText(Path.Combine(temp, "taken.rvt")).Should().Be("not a model");
            Text(await RawWriteAsync(client, "save_document", new() { ["mode"] = "save_as", ["folder"] = "docs", ["subfolder"] = "..", ["fileName"] = "x" })).Should().Contain("folder_not_allowed");
            (await ActivePathAsync(dev)).Should().NotStartWith(temp, "the open document never moved");
        }
        finally
        {
            if (infoCallId is not null)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = infoCallId, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            await SaveAsync(dev);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Open_document_reads_a_copy_from_an_allowed_folder_refuses_bad_requests_and_the_copy_is_closed_again()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Assert.SkipUnless(await CountAsync(client, "OST_Walls") >= 2, "Requires BIMproxy-Test-Building.rvt.");
        string original = await ActivePathAsync(dev);
        string temp = Path.Combine(TestInstance.OutputFolder, "bimproxy-docs-open-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(temp);
        string copy = Path.Combine(temp, "docs-copy.rvt");
        CopyShared(original, copy);

        // The test models link BIMproxy-Test-Link.rvt by relative path: copy it next to the copy, or Revit asks about the unresolved reference.
        string linkSource = Path.Combine(Path.GetDirectoryName(original)!, "BIMproxy-Test-Link.rvt");
        if (File.Exists(linkSource))
        {
            CopyShared(linkSource, Path.Combine(temp, "BIMproxy-Test-Link.rvt"));
        }

        string previousFolders = (await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct)).GetProperty("folders").GetRawText();
        bool opened = false;

        try
        {
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":[{\"alias\":\"docsopen\",\"path\":" + JsonSerializer.Serialize(temp) + ",\"write\":false}]}"), Ct);
            int before = (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("totalCount").GetInt32();

            // Refusals first: nothing is opened.
            Text(await RawWriteAsync(client, "open_document", new() { ["folder"] = "docsopen", ["path"] = "../escape.rvt" })).Should().Contain("folder_not_allowed");
            Text(await RawWriteAsync(client, "open_document", new() { ["folder"] = "nope", ["path"] = "docs-copy.rvt" })).Should().Contain("folder_not_allowed");
            Text(await RawWriteAsync(client, "open_document", new() { ["folder"] = "docsopen", ["path"] = "missing.rvt" })).Should().Contain("invalid_arguments");
            File.WriteAllText(Path.Combine(temp, "family.rfa"), "x");
            Text(await RawWriteAsync(client, "open_document", new() { ["folder"] = "docsopen", ["path"] = "family.rfa" })).Should().Contain("invalid_arguments");
            File.WriteAllText(Path.Combine(temp, "broken.rvt"), "not a model");
            Text(await RawWriteAsync(client, "open_document", new() { ["folder"] = "docsopen", ["path"] = "broken.rvt" })).Should().Contain("invalid_arguments");
            (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(before);

            // A dry run checks the file and opens nothing.
            JsonElement dry = await WriteAsync(client, "open_document", new() { ["folder"] = "docsopen", ["path"] = "docs-copy.rvt", ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("data").GetProperty("opened").GetBoolean().Should().BeFalse();
            (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(before);

            // The real open makes the copy the active document and returns its id.
            JsonElement open = await WriteAsync(client, "open_document", new() { ["folder"] = "docsopen", ["path"] = "docs-copy.rvt" });
            opened = true;
            open.GetProperty("data").GetProperty("data").GetProperty("opened").GetBoolean().Should().BeTrue();
            string openedId = open.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;
            open.GetRawText().Should().NotContain(temp.Replace("\\", "\\\\", StringComparison.Ordinal), "full paths never leave BIMproxy");
            JsonElement listing = await CallAsync(client, "list_documents", new());
            listing.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(before + 1);
            listing.GetProperty("data").GetProperty("items").EnumerateArray().Single(d => d.GetProperty("documentId").GetString() == openedId).GetProperty("isActive").GetBoolean().Should().BeTrue();

            // The same file cannot be opened twice.
            Text(await RawWriteAsync(client, "open_document", new() { ["folder"] = "docsopen", ["path"] = "docs-copy.rvt" })).Should().Contain("invalid_arguments");

            // The recent documents come from the journal and never hold a path.
            JsonElement recent = await CallAsync(client, "run_tool", new() { ["tool"] = "list_recent_documents", ["arguments"] = new Dictionary<string, object?>() });
            recent.GetProperty("data").GetProperty("items").GetArrayLength().Should().BeGreaterThan(0);
            recent.GetRawText().Should().NotContain(temp.Replace("\\", "\\\\", StringComparison.Ordinal));
        }
        finally
        {
            if (opened)
            {
                _ = await dev.Connection.SendRequestAsync(CloseDocumentMethod, Json("{\"path\":" + JsonSerializer.Serialize(copy) + ",\"activatePath\":" + JsonSerializer.Serialize(original) + "}"), Ct);
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            Directory.Delete(temp, recursive: true);
        }

        (await ActivePathAsync(dev)).Should().Be(original);
    }

    [Fact]
    public async Task Saved_selections_are_saved_loaded_and_deleted_and_a_saved_one_is_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long[] walls = await WallIdsAsync(client, 2);
        Assert.SkipUnless(walls.Length == 2, "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);
        string suffix = Guid.NewGuid().ToString("N")[..6];
        string nameA = "Group A " + suffix;
        string nameB = "Group B " + suffix;
        var pending = new List<string>();

        try
        {
            // A dry run saves nothing; a saved selection is undone by deleting it.
            _ = await WriteAsync(client, "manage_selections", new() { ["operation"] = "save", ["name"] = nameA, ["ids"] = walls, ["dryRun"] = true });
            (await SelectionNamesAsync(client)).Should().NotContain(nameA);
            JsonElement savedA = await WriteAsync(client, "manage_selections", new() { ["operation"] = "save", ["name"] = nameA, ["ids"] = walls });
            pending.Add(UndoId(savedA));
            (await SelectionNamesAsync(client)).Should().Contain(nameA);
            await UndoAsync(client, savedA);
            pending.Clear();
            (await SelectionNamesAsync(client)).Should().NotContain(nameA);

            // Save, load (sets the Revit selection), refuse a duplicate name, delete only with confirmation.
            JsonElement savedB = await WriteAsync(client, "manage_selections", new() { ["operation"] = "save", ["name"] = nameB, ["ids"] = walls });
            pending.Add(UndoId(savedB));
            savedB.GetProperty("data").GetProperty("data").GetProperty("selections")[0].GetProperty("count").GetInt32().Should().Be(2);
            Text(await RawWriteAsync(client, "manage_selections", new() { ["operation"] = "save", ["name"] = nameB, ["ids"] = walls })).Should().Contain("invalid_arguments");

            _ = await CallAsync(client, "set_selection", new() { ["ids"] = Array.Empty<long>() });
            JsonElement loaded = await WriteAsync(client, "manage_selections", new() { ["operation"] = "load", ["name"] = nameB });
            loaded.GetProperty("data").GetProperty("data").GetProperty("selectedCount").GetInt32().Should().Be(2);
            JsonElement current = await CallAsync(client, "get_selection", new());
            current.GetProperty("data").GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).Should().BeEquivalentTo(walls);
            (await IsModifiedAsync(dev)).Should().BeTrue("the saved selection is a change of the model");
            _ = await CallAsync(client, "set_selection", new() { ["ids"] = Array.Empty<long>() });

            Text(await RawWriteAsync(client, "manage_selections", new() { ["operation"] = "delete", ["name"] = nameB })).Should().Contain("confirmation_required");
            (await SelectionNamesAsync(client)).Should().Contain(nameB);
            JsonElement deleted = await WriteAsync(client, "manage_selections", new() { ["operation"] = "delete", ["name"] = nameB, ["confirm"] = true });
            deleted.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse("a deleted selection is not restorable");
            pending.Clear();
            (await SelectionNamesAsync(client)).Should().NotContain(nameB);
        }
        finally
        {
            pending.Reverse();
            foreach (string callId in pending)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Groups_and_assemblies_are_created_listed_and_undone_without_deleting_their_members()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallAsync(client, "list_levels", new());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(levelItems.Length > 0 && await CountAsync(client, "OST_Walls") >= 2, "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);
        long level = levelItems[0].GetProperty("element").GetProperty("id").GetInt64();
        JsonElement wallTypes = await CallAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["limit"] = 5 });
        long wallType = wallTypes.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        int wallsBefore = await CountAsync(client, "OST_Walls");
        var pending = new List<string>();
        long[] members = [];

        try
        {
            // Two free-standing walls away from the building are the members.
            JsonElement createdWalls = await CallAsync(client, "create_wall", new()
            {
                ["points"] = new[] { new[] { 70.0, 0.0 }, new[] { 74.0, 0.0 }, new[] { 74.0, 4.0 } },
                ["baseLevelId"] = level,
                ["height"] = 3.0,
                ["typeId"] = wallType,
                ["idempotencyKey"] = Key("walls"),
            });
            pending.Add(UndoId(createdWalls));
            members = createdWalls.GetProperty("data").GetProperty("data").GetProperty("walls").EnumerateArray().Select(w => w.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            members.Length.Should().Be(2);
            await SaveAsync(dev);

            // The tool is in the elements toolset: write gateway.
            JsonElement described = await CallAsync(client, "describe_tool", new() { ["tool"] = "manage_groups" });
            described.GetProperty("data").GetProperty("callWith").GetString().Should().Be("run_write_tool");

            // Group: a dry run changes nothing; the real one lists with its members; undo dissolves it and the walls stay.
            _ = await WriteAsync(client, "manage_groups", new() { ["operation"] = "create", ["ids"] = members, ["dryRun"] = true });
            (await IsModifiedAsync(dev)).Should().BeFalse("a dry run rolls back");
            JsonElement group = await WriteAsync(client, "manage_groups", new() { ["operation"] = "create", ["ids"] = members, ["name"] = "Group " + Guid.NewGuid().ToString("N")[..6] });
            JsonElement created = group.GetProperty("data").GetProperty("data").GetProperty("containers")[0];
            long groupId = created.GetProperty("element").GetProperty("id").GetInt64();
            created.GetProperty("memberCount").GetInt32().Should().Be(2);
            JsonElement listed = await WriteAsync(client, "manage_groups", new() { ["operation"] = "list" });
            listed.GetProperty("data").GetProperty("data").GetProperty("containers").EnumerateArray().Select(c => c.GetProperty("element").GetProperty("id").GetInt64()).Should().Contain(groupId);
            JsonElement membersResult = await WriteAsync(client, "manage_groups", new() { ["operation"] = "members", ["id"] = groupId });
            membersResult.GetProperty("data").GetProperty("data").GetProperty("members").EnumerateArray().Select(m => m.GetProperty("id").GetInt64()).Should().BeEquivalentTo(members);
            Text(await RawWriteAsync(client, "manage_groups", new() { ["operation"] = "create", ["ids"] = members })).Should().Contain("invalid_arguments", "grouped elements cannot be grouped again");

            await UndoAsync(client, group);
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 2, "undo dissolves the group: its members stay");
            (await GroupIdsAsync(client)).Should().NotContain(groupId);

            // Ungroup: the members stay; the group type is cleaned with purge_unused.
            JsonElement second = await WriteAsync(client, "manage_groups", new() { ["operation"] = "create", ["ids"] = members });
            JsonElement secondGroup = second.GetProperty("data").GetProperty("data").GetProperty("containers")[0];
            long secondId = secondGroup.GetProperty("element").GetProperty("id").GetInt64();
            long secondType = secondGroup.GetProperty("typeId").GetInt64();
            JsonElement ungrouped = await WriteAsync(client, "manage_groups", new() { ["operation"] = "ungroup", ["id"] = secondId });
            ungrouped.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            (await GroupIdsAsync(client)).Should().NotContain(secondId);
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 2);
            _ = await WriteAsync(client, "purge_unused", new() { ["ids"] = new[] { secondType }, ["confirm"] = true });

            // Assembly: created from the walls with their category, undone by disassembling.
            JsonElement assembly = await WriteAsync(client, "manage_groups", new() { ["operation"] = "create", ["target"] = "assembly", ["ids"] = members, ["namingCategory"] = "OST_Walls" });
            long assemblyId = assembly.GetProperty("data").GetProperty("data").GetProperty("containers")[0].GetProperty("element").GetProperty("id").GetInt64();
            JsonElement assemblies = await WriteAsync(client, "manage_groups", new() { ["operation"] = "list", ["target"] = "assembly" });
            assemblies.GetProperty("data").GetProperty("data").GetProperty("containers").EnumerateArray().Select(c => c.GetProperty("element").GetProperty("id").GetInt64()).Should().Contain(assemblyId);
            await UndoAsync(client, assembly);
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 2, "undo disassembles: the members stay");
            JsonElement after = await WriteAsync(client, "manage_groups", new() { ["operation"] = "list", ["target"] = "assembly" });
            after.GetProperty("data").GetProperty("data").GetProperty("containers").GetArrayLength().Should().Be(0);
        }
        finally
        {
            pending.Reverse();
            foreach (string callId in pending)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            // Grouping and ungrouping changed the walls after their creation, so undo_action may refuse with undo_conflict: delete them.
            if (members.Length > 0 && await CountAsync(client, "OST_Walls") > wallsBefore)
            {
                _ = await client.CallToolRoutedAsync(
                    "delete_elements",
                    new Dictionary<string, object?> { ["ids"] = members, ["confirm"] = true, ["idempotencyKey"] = Key("cleanup-delete") },
                    cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }

        (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore);
    }

    [Fact]
    public async Task A_family_file_opens_is_listed_as_a_family_and_closes_with_the_project_shown_again()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Assert.SkipUnless(await CountAsync(client, "OST_Walls") >= 2, "Requires BIMproxy-Test-Building.rvt.");
        string original = await ActivePathAsync(dev);
        string source = Path.Combine(Path.GetDirectoryName(original)!, "BIMproxy-Test-Family.rfa");
        Assert.SkipUnless(File.Exists(source), "Requires tests/models/BIMproxy-Test-Family.rfa.");
        string temp = Path.Combine(TestInstance.OutputFolder, "bimproxy-docs-family-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(temp);
        CopyShared(source, Path.Combine(temp, "family-copy.rfa"));
        string previousFolders = (await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct)).GetProperty("folders").GetRawText();
        string? familyId = null;

        try
        {
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":[{\"alias\":\"docsfam\",\"path\":" + JsonSerializer.Serialize(temp) + ",\"write\":false}]}"), Ct);
            int before = (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("totalCount").GetInt32();
            JsonElement dry = await WriteAsync(client, "open_document", new() { ["folder"] = "docsfam", ["path"] = "family-copy.rfa", ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("data").GetProperty("kind").GetString().Should().Be("family");

            JsonElement open = await WriteAsync(client, "open_document", new() { ["folder"] = "docsfam", ["path"] = "family-copy.rfa" });
            JsonElement data = open.GetProperty("data").GetProperty("data");
            familyId = data.GetProperty("documentId").GetString();
            data.GetProperty("kind").GetString().Should().Be("family");
            (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(before + 1);

            // Closing the shown family switches to the project first; the dry run changes nothing.
            JsonElement closeDry = await WriteAsync(client, "close_document", new() { ["documentId"] = familyId, ["dryRun"] = true });
            closeDry.GetProperty("data").GetProperty("data").GetProperty("switchedActiveDocument").GetBoolean().Should().BeTrue();
            (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(before + 1);
            JsonElement closed = await WriteAsync(client, "close_document", new() { ["documentId"] = familyId });
            closed.GetProperty("data").GetProperty("data").GetProperty("closed").GetBoolean().Should().BeTrue();
            familyId = null;
            (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(before);
            (await ActivePathAsync(dev)).Should().Be(original);

            // The project that is shown and alone cannot be closed.
            if (before == 1)
            {
                string activeId = (await CallAsync(client, "get_document_info", new())).GetProperty("document").GetProperty("documentId").GetString()!;
                Text(await RawWriteAsync(client, "close_document", new() { ["documentId"] = activeId })).Should().Contain("invalid_arguments");
            }
        }
        finally
        {
            if (familyId is not null)
            {
                _ = await dev.Connection.SendRequestAsync(CloseDocumentMethod, Json("{\"path\":" + JsonSerializer.Serialize(Path.Combine(temp, "family-copy.rfa")) + ",\"activatePath\":" + JsonSerializer.Serialize(original) + "}"), Ct);
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task A_new_project_is_made_from_the_default_template_saved_in_an_allowed_folder_and_closed_again()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Assert.SkipUnless(await CountAsync(client, "OST_Walls") >= 2, "Requires BIMproxy-Test-Building.rvt.");
        string original = await ActivePathAsync(dev);
        string temp = Path.Combine(TestInstance.OutputFolder, "bimproxy-docs-new-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(temp);
        string previousFolders = (await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct)).GetProperty("folders").GetRawText();
        string? newId = null;

        try
        {
            _ = await dev.Connection.SendRequestAsync(
                FilesMethod,
                Json("{\"folders\":[{\"alias\":\"docsnew\",\"path\":" + JsonSerializer.Serialize(temp) + ",\"write\":true},{\"alias\":\"docsnewro\",\"path\":" + JsonSerializer.Serialize(temp) + ",\"write\":false}]}"),
                Ct);
            int before = (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("totalCount").GetInt32();

            Text(await RawWriteAsync(client, "new_document", new() { ["folder"] = "docsnewro", ["fileName"] = "fresh" })).Should().Contain("folder_not_allowed");
            Text(await RawWriteAsync(client, "new_document", new() { ["folder"] = "docsnew", ["fileName"] = "fresh", ["templateFolder"] = "docsnew" })).Should().Contain("invalid_arguments");
            Text(await RawWriteAsync(client, "new_document", new() { ["folder"] = "docsnew", ["fileName"] = "fresh", ["templateFolder"] = "docsnew", ["templatePath"] = "x.rvt" })).Should().Contain("invalid_arguments");
            Text(await RawWriteAsync(client, "new_document", new() { ["folder"] = "docsnew", ["fileName"] = "..\\evil" })).Should().Contain("invalid_arguments");

            JsonElement dry = await WriteAsync(client, "new_document", new() { ["folder"] = "docsnew", ["fileName"] = "fresh", ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("data").GetProperty("created").GetBoolean().Should().BeFalse();
            File.Exists(Path.Combine(temp, "fresh.rvt")).Should().BeFalse();

            JsonElement made = await WriteAsync(client, "new_document", new() { ["folder"] = "docsnew", ["fileName"] = "fresh" });
            newId = made.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString();
            made.GetProperty("data").GetProperty("data").GetProperty("created").GetBoolean().Should().BeTrue();
            made.GetRawText().Should().NotContain(temp.Replace("\\", "\\\\", StringComparison.Ordinal), "full paths never leave BIMproxy");
            File.Exists(Path.Combine(temp, "fresh.rvt")).Should().BeTrue();
            (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(before + 1);

            // An existing file is never replaced.
            Text(await RawWriteAsync(client, "new_document", new() { ["folder"] = "docsnew", ["fileName"] = "fresh" })).Should().Contain("invalid_arguments");

            JsonElement closed = await WriteAsync(client, "close_document", new() { ["documentId"] = newId });
            closed.GetProperty("data").GetProperty("data").GetProperty("closed").GetBoolean().Should().BeTrue();
            newId = null;
            (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(before);
            (await ActivePathAsync(dev)).Should().Be(original);
        }
        finally
        {
            if (newId is not null)
            {
                _ = await dev.Connection.SendRequestAsync(CloseDocumentMethod, Json("{\"path\":" + JsonSerializer.Serialize(Path.Combine(temp, "fresh.rvt")) + ",\"activatePath\":" + JsonSerializer.Serialize(original) + "}"), Ct);
            }

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Project_units_are_listed_changed_with_a_dry_run_refused_when_invalid_and_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Assert.SkipUnless(await CountAsync(client, "OST_Walls") >= 2, "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);
        string? pending = null;

        try
        {
            JsonElement all = await WriteAsync(client, "manage_units", new());
            all.GetProperty("data").GetProperty("data").GetProperty("specs").GetArrayLength().Should().BeGreaterThan(5);
            JsonElement length = (await WriteAsync(client, "manage_units", new() { ["spec"] = "length" })).GetProperty("data").GetProperty("data").GetProperty("specs")[0];
            length.GetProperty("validUnits").GetArrayLength().Should().BeGreaterThan(1);
            bool grouping = length.GetProperty("useDigitGrouping").GetBoolean();

            // Refusals change nothing.
            Text(await RawWriteAsync(client, "manage_units", new() { ["operation"] = "set", ["spec"] = "length" })).Should().Contain("invalid_arguments");
            Text(await RawWriteAsync(client, "manage_units", new() { ["operation"] = "set", ["spec"] = "nope", ["useDigitGrouping"] = true })).Should().Contain("invalid_arguments");
            Text(await RawWriteAsync(client, "manage_units", new() { ["operation"] = "set", ["spec"] = "length", ["unit"] = "squareMeters" })).Should().Contain("invalid_arguments");

            JsonElement dry = await WriteAsync(client, "manage_units", new() { ["operation"] = "set", ["spec"] = "length", ["useDigitGrouping"] = !grouping, ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("data").GetProperty("changed").EnumerateArray().Select(c => c.GetString()).Should().Contain("useDigitGrouping");
            (await IsModifiedAsync(dev)).Should().BeFalse("a dry run rolls back");

            JsonElement set = await WriteAsync(client, "manage_units", new() { ["operation"] = "set", ["spec"] = "length", ["useDigitGrouping"] = !grouping });
            pending = UndoId(set);
            set.GetProperty("data").GetProperty("data").GetProperty("specs")[0].GetProperty("useDigitGrouping").GetBoolean().Should().Be(!grouping);

            await UndoAsync(client, set);
            pending = null;
            JsonElement back = (await WriteAsync(client, "manage_units", new() { ["spec"] = "length" })).GetProperty("data").GetProperty("data").GetProperty("specs")[0];
            back.GetProperty("useDigitGrouping").GetBoolean().Should().Be(grouping);
        }
        finally
        {
            if (pending is not null)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = pending, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Printing_lists_printers_and_settings_saves_and_deletes_a_setting_and_never_prints_without_confirmation()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Assert.SkipUnless(await CountAsync(client, "OST_Walls") >= 2, "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);
        string name = "BIMproxy test " + Guid.NewGuid().ToString("N")[..6];
        string? pending = null;

        try
        {
            JsonElement listed = (await WriteAsync(client, "manage_printing", new())).GetProperty("data").GetProperty("data");
            string[] printers = listed.GetProperty("printers").EnumerateArray().Select(p => p.GetString()!).ToArray();
            Assert.SkipUnless(printers.Length > 0, "Requires a printer installed in Windows.");

            JsonElement dry = await WriteAsync(client, "manage_printing", new() { ["operation"] = "save_setting", ["name"] = name, ["orientation"] = "landscape", ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await SettingNamesAsync(client)).Should().NotContain(name);

            JsonElement saved = await WriteAsync(client, "manage_printing", new() { ["operation"] = "save_setting", ["name"] = name, ["orientation"] = "landscape", ["colorDepth"] = "grayScale" });
            pending = UndoId(saved);
            saved.GetProperty("data").GetProperty("data").GetProperty("created").GetBoolean().Should().BeTrue();
            (await SettingNamesAsync(client)).Should().Contain(name);
            (await ActiveStatusAsync(dev)).IsModified.Should().BeTrue("a print setting is a change of the model");

            Text(await RawWriteAsync(client, "manage_printing", new() { ["operation"] = "save_setting", ["name"] = name, ["paperSize"] = "no such paper" })).Should().Contain("invalid_arguments");
            Text(await RawWriteAsync(client, "manage_printing", new() { ["operation"] = "delete_setting", ["name"] = name + " unknown" })).Should().Contain("invalid_arguments");

            // Printing needs a printer from the list, views, and the user's confirmation; nothing is sent here.
            JsonElement views = await CallAsync(client, "list_views", new() { ["viewType"] = "FloorPlan", ["limit"] = 1 });
            long viewId = views.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
            Text(await RawWriteAsync(client, "manage_printing", new() { ["operation"] = "print", ["viewIds"] = new[] { viewId } })).Should().Contain("invalid_arguments");
            Text(await RawWriteAsync(client, "manage_printing", new() { ["operation"] = "print", ["printer"] = "No such printer", ["viewIds"] = new[] { viewId } })).Should().Contain("invalid_arguments");
            Text(await RawWriteAsync(client, "manage_printing", new() { ["operation"] = "print", ["printer"] = printers[0], ["viewIds"] = new[] { viewId } })).Should().Contain("confirmation_required");
            JsonElement printDry = await WriteAsync(client, "manage_printing", new() { ["operation"] = "print", ["printer"] = printers[0], ["viewIds"] = new[] { viewId }, ["dryRun"] = true });
            printDry.GetProperty("data").GetProperty("data").GetProperty("printed").GetInt32().Should().Be(0);

            await UndoAsync(client, saved);
            pending = null;
            (await SettingNamesAsync(client)).Should().NotContain(name);
        }
        finally
        {
            if (pending is not null)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = pending, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    private static async Task<string[]> SettingNamesAsync(McpClient client)
    {
        JsonElement result = await WriteAsync(client, "manage_printing", new());
        return result.GetProperty("data").GetProperty("data").GetProperty("settings").EnumerateArray().Select(s => s.GetString()!).ToArray();
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Key(string step) => "docs-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await RawWriteAsync(client, tool, arguments);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<CallToolResult> RawWriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key(tool);
        }

        return await client.CallToolRoutedAsync("run_write_tool", Gateway(tool, arguments), cancellationToken: Ct);
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { category }, ["fields"] = Array.Empty<string>(), ["limit"] = 1 });
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<int> CountProjectNumbersAsync(McpClient client, string number)
    {
        JsonElement result = await CallAsync(client, "query_elements", new()
        {
            ["categories"] = new[] { "OST_ProjectInformation" },
            ["parameterFilters"] = new[] { new Dictionary<string, object?> { ["parameter"] = "PROJECT_NUMBER", ["op"] = "eq", ["value"] = number } },
            ["fields"] = Array.Empty<string>(),
            ["limit"] = 1,
        });
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<long[]> WallIdsAsync(McpClient client, int count)
    {
        JsonElement result = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["fields"] = Array.Empty<string>(), ["limit"] = count });
        return result.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
    }

    private static async Task<string[]> SelectionNamesAsync(McpClient client)
    {
        JsonElement result = await WriteAsync(client, "manage_selections", new() { ["operation"] = "list" });
        return result.GetProperty("data").GetProperty("data").GetProperty("selections").EnumerateArray().Select(s => s.GetProperty("name").GetString()!).ToArray();
    }

    private static async Task<long[]> GroupIdsAsync(McpClient client)
    {
        JsonElement result = await WriteAsync(client, "manage_groups", new() { ["operation"] = "list" });
        return result.GetProperty("data").GetProperty("data").GetProperty("containers").EnumerateArray().Select(c => c.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
    }

    private static async Task<HostDocumentStatus> ActiveStatusAsync(ClientSession dev)
    {
        JsonElement raw = await dev.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive);
    }

    private static async Task<bool> IsModifiedAsync(ClientSession dev) => (await ActiveStatusAsync(dev)).IsModified;

    private static async Task<string> ActivePathAsync(ClientSession dev) => (await ActiveStatusAsync(dev)).PathName;

    private static async Task SaveAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);

    private static void CopyShared(string source, string target)
    {
        // Revit keeps its own handle on the open model: read it with the widest sharing.
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }
}
