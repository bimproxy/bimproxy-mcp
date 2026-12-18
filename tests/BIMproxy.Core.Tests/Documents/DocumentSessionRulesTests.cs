// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Selection;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Tests.Documents;

/// <summary>Tests of <see cref="DocumentSessionRules"/>: what the file tools refuse, and how files are named.</summary>
public sealed class DocumentSessionRulesTests
{
    private static DocumentSaveFacts Local(bool readOnly = false, bool hasPath = true) =>
        new(IsCloud: false, IsReadOnly: readOnly, HasPath: hasPath, IsWorkshared: false, IsDetached: false);

    private static OpenFileFacts Open(
        string extension = ".rvt",
        bool alreadyOpen = false,
        bool later = false,
        bool current = true,
        bool workshared = false,
        bool localCopy = false,
        bool? detach = null) =>
        new(extension, alreadyOpen, later, current, workshared, localCopy, detach);

    private static void Refused(Action action, string code = ErrorCodes.InvalidArguments) =>
        action.Should().Throw<BimproxyException>().Which.Code.Should().Be(code);

    [Fact]
    public void Worksharing_is_enabled_only_on_a_local_writable_model_that_is_not_workshared_yet()
    {
        DocumentSessionRules.EnsureCanEnableWorksharing(Local(), canEnable: true);

        Action Enable(DocumentSaveFacts facts, bool can = true) => () => DocumentSessionRules.EnsureCanEnableWorksharing(facts, can);
        Enable(new DocumentSaveFacts(false, false, true, true, false)).Should().Throw<BimproxyException>().Which.Message.Should().Contain("already");
        Enable(new DocumentSaveFacts(true, false, true, false, false)).Should().Throw<BimproxyException>().Which.Message.Should().Contain("cloud");
        Enable(Local(readOnly: true)).Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.DocumentReadOnly);
        Enable(Local(), can: false).Should().Throw<BimproxyException>().Which.Message.Should().Contain("does not allow");
    }

    [Fact]
    public void A_plain_local_document_can_be_saved()
    {
        DocumentSessionRules.EnsureCanSave(Local());
        DocumentSessionRules.CanSave(Local()).Should().BeTrue();
    }

    [Fact]
    public void Saving_is_refused_for_workshared_documents_that_synchronize_with_central()
    {
        var local = new DocumentSaveFacts(false, false, true, IsWorkshared: true, IsDetached: false);
        Refused(() => DocumentSessionRules.EnsureCanSave(local));
        Refused(() => DocumentSessionRules.EnsureCanSaveAs(local));
        DocumentSessionRules.CanSave(local).Should().BeFalse();
    }

    [Fact]
    public void A_detached_workshared_document_can_be_saved()
    {
        var detached = new DocumentSaveFacts(false, false, true, IsWorkshared: true, IsDetached: true);
        DocumentSessionRules.EnsureCanSave(detached);
        DocumentSessionRules.CanSave(detached).Should().BeTrue();
    }

    [Fact]
    public void A_detached_document_whose_path_is_the_central_model_cannot_be_saved_but_can_be_saved_as()
    {
        var onCentral = new DocumentSaveFacts(false, false, true, IsWorkshared: true, IsDetached: true, PathIsCentralModel: true);
        Refused(() => DocumentSessionRules.EnsureCanSave(onCentral));
        DocumentSessionRules.CanSave(onCentral).Should().BeFalse();
        DocumentSessionRules.EnsureCanSaveAs(onCentral);

        var noPath = new DocumentSaveFacts(false, false, false, IsWorkshared: true, IsDetached: true);
        Refused(() => DocumentSessionRules.EnsureCanSave(noPath));
    }

    [Fact]
    public void Saving_is_refused_for_cloud_models_in_every_mode()
    {
        var cloud = new DocumentSaveFacts(IsCloud: true, false, true, false, false);
        Refused(() => DocumentSessionRules.EnsureCanSave(cloud));
        Refused(() => DocumentSessionRules.EnsureCanSaveAs(cloud));
        Refused(() => DocumentSessionRules.EnsureCanCheckpoint(cloud));
        DocumentSessionRules.CanSave(cloud).Should().BeFalse();
    }

    [Fact]
    public void Saving_is_refused_for_read_only_documents_with_the_read_only_code()
    {
        Refused(() => DocumentSessionRules.EnsureCanSave(Local(readOnly: true)), ErrorCodes.DocumentReadOnly);
        DocumentSessionRules.CanSave(Local(readOnly: true)).Should().BeFalse();
    }

    [Fact]
    public void A_document_never_saved_needs_save_as()
    {
        BimproxyException error = Assert.Throws<BimproxyException>(() => DocumentSessionRules.EnsureCanSave(Local(hasPath: false)));
        error.Hint.Should().Contain("save_as");
        DocumentSessionRules.EnsureCanSaveAs(Local(hasPath: false));
        DocumentSessionRules.CanSave(Local(hasPath: false)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    public void CanSave_agrees_with_EnsureCanSave(bool cloud, bool readOnly, bool hasPath, bool expected)
    {
        var facts = new DocumentSaveFacts(cloud, readOnly, hasPath, false, false);
        DocumentSessionRules.CanSave(facts).Should().Be(expected);
        Action action = () => DocumentSessionRules.EnsureCanSave(facts);
        if (expected)
        {
            action.Should().NotThrow();
        }
        else
        {
            action.Should().Throw<BimproxyException>();
        }
    }

    [Fact]
    public void A_checkpoint_needs_a_saved_non_workshared_local_file()
    {
        DocumentSessionRules.EnsureCanCheckpoint(Local());
        Refused(() => DocumentSessionRules.EnsureCanCheckpoint(Local(hasPath: false)));
        Refused(() => DocumentSessionRules.EnsureCanCheckpoint(new DocumentSaveFacts(false, false, true, true, false)));
        Refused(() => DocumentSessionRules.EnsureCanCheckpoint(new DocumentSaveFacts(false, false, true, true, true)));
    }

    [Fact]
    public void A_plain_project_file_opens_without_detaching()
    {
        OpenPlan plan = DocumentSessionRules.PlanOpen(Open());
        plan.Detach.Should().BeFalse();
        plan.UpgradeInMemory.Should().BeFalse();
    }

    [Fact]
    public void A_file_from_an_older_revit_is_upgraded_in_memory()
    {
        DocumentSessionRules.PlanOpen(Open(current: false)).UpgradeInMemory.Should().BeTrue();
    }

    [Fact]
    public void A_file_saved_by_a_newer_revit_is_refused()
    {
        Refused(() => DocumentSessionRules.PlanOpen(Open(later: true, current: false)));
    }

    [Theory]
    [InlineData(".rte")]
    [InlineData(".rft")]
    [InlineData(".txt")]
    [InlineData("")]
    public void Only_rvt_and_rfa_files_open(string extension)
    {
        Refused(() => DocumentSessionRules.PlanOpen(Open(extension: extension)));
        DocumentSessionRules.PlanOpen(Open(extension: ".RVT")).Detach.Should().BeFalse();
        DocumentSessionRules.PlanOpen(Open(extension: ".RFA")).Detach.Should().BeFalse();
    }

    [Fact]
    public void A_family_file_is_never_detached()
    {
        DocumentSessionRules.PlanOpen(Open(extension: ".rfa", workshared: true, detach: false)).Detach.Should().BeFalse();
    }

    [Theory]
    [InlineData(".rte", true)]
    [InlineData(".RTE", true)]
    [InlineData(".rvt", false)]
    [InlineData(".rft", false)]
    [InlineData("", false)]
    public void Only_rte_files_start_a_project(string extension, bool accepted)
    {
        if (accepted)
        {
            DocumentSessionRules.EnsureTemplateFileExtension(extension);
        }
        else
        {
            Refused(() => DocumentSessionRules.EnsureTemplateFileExtension(extension));
        }
    }

    [Fact]
    public void Closing_refuses_unsaved_changes_unless_they_are_discarded()
    {
        Refused(() => DocumentSessionRules.PlanClose(new CloseFacts(false, false, true, false, true, 1)));
        DocumentSessionRules.PlanClose(new CloseFacts(false, false, true, true, true, 1)).Should().BeFalse();
        DocumentSessionRules.PlanClose(new CloseFacts(false, false, false, false, true, 1)).Should().BeFalse();
    }

    [Fact]
    public void Closing_the_shown_document_switches_to_another_one_first()
    {
        DocumentSessionRules.PlanClose(new CloseFacts(false, true, false, false, true, 1)).Should().BeTrue();
    }

    [Fact]
    public void The_last_or_unswitchable_document_and_links_are_never_closed()
    {
        Refused(() => DocumentSessionRules.PlanClose(new CloseFacts(false, true, false, false, false, 0)));
        Refused(() => DocumentSessionRules.PlanClose(new CloseFacts(false, true, false, false, false, 2)));
        Refused(() => DocumentSessionRules.PlanClose(new CloseFacts(true, false, false, false, true, 1)));
    }

    [Fact]
    public void A_file_that_is_already_open_is_refused()
    {
        Refused(() => DocumentSessionRules.PlanOpen(Open(alreadyOpen: true)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public void A_workshared_file_is_always_opened_detached(bool? requested)
    {
        DocumentSessionRules.PlanOpen(Open(workshared: true, detach: requested)).Detach.Should().BeTrue();
    }

    [Fact]
    public void Attaching_to_a_central_model_is_refused()
    {
        Refused(() => DocumentSessionRules.PlanOpen(Open(workshared: true, detach: false)));
    }

    [Fact]
    public void A_local_copy_of_a_central_model_is_refused()
    {
        Refused(() => DocumentSessionRules.PlanOpen(Open(workshared: true, localCopy: true)));
    }

    [Fact]
    public void Detach_is_ignored_for_files_without_worksharing()
    {
        DocumentSessionRules.PlanOpen(Open(detach: false)).Detach.Should().BeFalse();
        DocumentSessionRules.PlanOpen(Open(detach: true)).Detach.Should().BeFalse();
    }

    [Theory]
    [InlineData("Block A", "Block A.rvt")]
    [InlineData("Block A.rvt", "Block A.rvt")]
    [InlineData("Block A.RVT", "Block A.rvt")]
    [InlineData("  v1.2  ", "v1.2.rvt")]
    public void A_model_file_name_gets_the_rvt_extension(string input, string expected)
    {
        DocumentSessionRules.NormalizeModelFileName(input).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".rvt")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..\\evil")]
    [InlineData("C:\\evil")]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData(".hidden")]
    [InlineData("dot.")]
    [InlineData("CON")]
    [InlineData("nul.rvt")]
    [InlineData("Com1")]
    [InlineData("family.rfa")]
    [InlineData("template.rte")]
    public void Unsafe_model_file_names_are_refused(string? input)
    {
        Refused(() => DocumentSessionRules.NormalizeModelFileName(input));
    }

    [Theory]
    [InlineData("Door", "Door.rfa")]
    [InlineData("Door.RFA", "Door.rfa")]
    [InlineData("Door 1.2", "Door 1.2.rfa")]
    public void A_family_file_name_gets_the_rfa_extension(string input, string expected)
    {
        DocumentSessionRules.NormalizeFamilyFileName(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("model.rvt")]
    [InlineData("template.rft")]
    [InlineData("a/b")]
    [InlineData("")]
    public void Unsafe_family_file_names_are_refused(string input)
    {
        Refused(() => DocumentSessionRules.NormalizeFamilyFileName(input));
    }

    [Fact]
    public void A_model_file_name_cannot_be_longer_than_100_characters()
    {
        Refused(() => DocumentSessionRules.NormalizeModelFileName(new string('a', 101)));
        DocumentSessionRules.NormalizeModelFileName(new string('a', 100)).Should().HaveLength(104);
    }

    [Fact]
    public void A_checkpoint_name_is_sanitized_and_stamped_with_the_utc_time()
    {
        var at = new DateTimeOffset(2026, 11, 30, 10, 20, 30, TimeSpan.FromHours(1));
        DocumentSessionRules.CheckpointFileName("before renumbering", at).Should().Be("before-renumbering-20261130-092030.rvt");
        DocumentSessionRules.CheckpointFileName("a/b\\c:d*e", at).Should().Be("a-b-c-d-e-20261130-092030.rvt");
        DocumentSessionRules.CheckpointFileName("  ..x..  ", at).Should().Be("x-20261130-092030.rvt");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("///")]
    [InlineData("con")]
    public void A_checkpoint_without_a_usable_name_is_called_checkpoint(string? name)
    {
        DocumentSessionRules.CheckpointFileName(name, DateTimeOffset.UnixEpoch).Should().StartWith("checkpoint-19700101-000000").And.EndWith(".rvt");
    }

    [Fact]
    public void A_long_checkpoint_name_is_cut_and_stays_a_valid_file_name()
    {
        string name = DocumentSessionRules.CheckpointFileName(new string('x', 500), DateTimeOffset.UnixEpoch);
        name.Length.Should().BeLessThan(100);
        name.IndexOfAny(Path.GetInvalidFileNameChars()).Should().BeLessThan(0);
    }

    [Theory]
    [InlineData("", false, DocumentPathClasses.Unsaved)]
    [InlineData(null, false, DocumentPathClasses.Unsaved)]
    [InlineData("C:\\Models\\a.rvt", false, DocumentPathClasses.Disk)]
    [InlineData("\\\\server\\share\\a.rvt", false, DocumentPathClasses.Network)]
    [InlineData("C:\\Models\\a.rvt", true, DocumentPathClasses.Cloud)]
    [InlineData("", true, DocumentPathClasses.Cloud)]
    public void The_path_class_never_shows_the_path(string? path, bool cloud, string expected)
    {
        DocumentSessionRules.ClassifyPath(path, cloud).Should().Be(expected);
    }

    [Fact]
    public void The_worksharing_role_tells_central_local_and_detached_apart()
    {
        DocumentSessionRules.GetWorksharingRole(false, false, false).Should().BeNull();
        DocumentSessionRules.GetWorksharingRole(true, true, false).Should().Be(DocumentWorksharingRoles.Detached);
        DocumentSessionRules.GetWorksharingRole(true, false, true).Should().Be(DocumentWorksharingRoles.Central);
        DocumentSessionRules.GetWorksharingRole(true, false, false).Should().Be(DocumentWorksharingRoles.Local);
    }

    [Fact]
    public void The_refusal_messages_never_hold_a_path()
    {
        foreach (Action action in new Action[]
        {
            () => DocumentSessionRules.EnsureCanSave(Local(hasPath: false)),
            () => DocumentSessionRules.PlanOpen(Open(workshared: true, detach: false)),
            () => DocumentSessionRules.NormalizeModelFileName("a\\b"),
        })
        {
            BimproxyException error = Assert.Throws<BimproxyException>(action);
            (error.Message + error.Hint).Should().NotContain("C:\\");
        }
    }

    // ----- Contracts of the document tools -----

    private static readonly string[] DocumentTools =
    [
        "save_document", "checkpoint", "open_document", "new_document", "close_document", "manage_units", "manage_energy_settings", "list_recent_documents", "set_project_info", "manage_selections", "list_revit_instances",
    ];

    [Fact]
    public void The_documents_toolset_holds_the_session_tools_and_groups_are_in_elements()
    {
        ToolCatalog.All.Where(t => t.Toolset == Toolsets.Documents).Select(t => t.Name).Should().BeEquivalentTo(DocumentTools);
        ToolCatalog.All.Single(t => t.Name == "manage_groups").Toolset.Should().Be(Toolsets.Elements);
        Toolsets.OptionalNames.Should().Contain(Toolsets.Documents);
    }

    [Fact]
    public void The_new_tools_have_short_descriptions_and_the_right_risk()
    {
        foreach (string name in DocumentTools.Append("manage_groups"))
        {
            ToolDescriptor descriptor = ToolCatalog.All.Single(t => t.Name == name);
            descriptor.Description.Length.Should().BeLessThan(900, name);
            descriptor.Risk.Should().Be(name is "list_recent_documents" or "list_revit_instances" ? RiskLevel.Read : RiskLevel.Write, name);
        }

        ToolCatalog.All.Single(t => t.Name == "get_document_info").Toolset.Should().Be(Toolsets.Core, "the state was merged into the existing core tool");
    }

    [Fact]
    public void Saving_a_document_declares_the_destructive_hint()
    {
        ToolDescriptor save = DocumentFileTools.SaveDocument;
        save.Annotations.Destructive.Should().BeTrue();
        save.Annotations.ReadOnly.Should().BeFalse();
        save.Annotations.OpenWorld.Should().BeFalse();
    }


    [Fact]
    public void Save_document_parses_without_mode()
    {
        SaveDocumentRequest request = JsonSerializer.Deserialize("{\"confirm\":true}", ContractsJsonContext.Default.SaveDocumentRequest)!;
        request.Mode.Should().BeNull("the handler saves by default");
        request.Confirm.Should().BeTrue();
    }
    [Fact]
    public void The_save_modes_and_folder_arguments_match_the_vocabulary()
    {
        Values(typeof(SaveDocumentRequest), nameof(SaveDocumentRequest.Mode)).Should().Equal(SaveModes.Save, SaveModes.SaveAs, SaveModes.EnableWorksharing);
        Values(typeof(CheckpointRequest), nameof(CheckpointRequest.Operation)).Should().Equal(CheckpointOperations.Create, CheckpointOperations.List);
        Values(typeof(ManageSelectionsRequest), nameof(ManageSelectionsRequest.Operation)).Should().Equal(
            SelectionOperations.List, SelectionOperations.Save, SelectionOperations.Load, SelectionOperations.Delete);
        Values(typeof(ManageGroupsRequest), nameof(ManageGroupsRequest.Operation)).Should().Equal(
            GroupOperations.List, GroupOperations.Members, GroupOperations.Create, GroupOperations.Ungroup, GroupOperations.Place, GroupOperations.AssemblyViews);
    }

    [Fact]
    public void No_file_tool_takes_or_returns_a_full_path()
    {
        // Folders are aliases; the result types hold relative paths only.
        foreach (Type type in new[] { typeof(SaveDocumentRequest), typeof(CheckpointRequest), typeof(OpenDocumentRequest) })
        {
            type.GetProperties().Select(p => p.Name).Should().NotContain(new[] { "FullPath", "AbsolutePath", "Directory" });
            type.GetProperty("Folder").Should().NotBeNull("the folder is an alias");
        }

        // An existing target is never replaced without 'overwrite'.
        typeof(SaveDocumentRequest).GetProperty(nameof(SaveDocumentRequest.Overwrite)).Should().NotBeNull();
        typeof(OpenDocumentRequest).GetProperty(nameof(OpenDocumentRequest.DetachFromCentral)).Should().NotBeNull();
    }

    [Fact]
    public void An_alias_that_is_not_allowed_is_refused_for_the_file_tools()
    {
        var folders = new AllowedFolders(FilesSettings.Empty);
        BimproxyException error = Assert.Throws<BimproxyException>(() => folders.Resolve("checkpoints", null, requireWrite: true));
        error.Code.Should().Be(ErrorCodes.FolderNotAllowed);
    }

    private static string[] Values(Type request, string property) =>
        request.GetProperty(property)!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values.ToArray();
}
