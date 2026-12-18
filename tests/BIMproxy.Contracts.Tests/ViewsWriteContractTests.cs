// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Views;

namespace BIMproxy.Contracts.Tests;

/// <summary>Contract, serialization and egress tests for the view write tools.</summary>
public sealed class ViewsWriteContractTests
{
    [Fact]
    public void Create_view_request_requires_kind_and_name_and_rejects_unknown_properties()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.CreateViewRequest);
        missing.Should().Throw<JsonException>();

        Action unknown = () => JsonSerializer.Deserialize(
            "{\"kind\":\"floorPlan\",\"name\":\"L01 Plan\",\"extra\":1}",
            ContractsJsonContext.Default.CreateViewRequest);
        unknown.Should().Throw<JsonException>();

        CreateViewRequest? parsed = JsonSerializer.Deserialize(
            "{\"kind\":\"floorPlan\",\"name\":\"L01 Plan\",\"levelId\":311,\"templateId\":901,\"scale\":50,\"dryRun\":true,\"idempotencyKey\":\"k1\",\"modelVersion\":\"d.e.1\"}",
            ContractsJsonContext.Default.CreateViewRequest);

        parsed.Should().NotBeNull();
        parsed!.Kind.Should().Be(CreateViewKinds.FloorPlan);
        parsed.Name.Should().Be("L01 Plan");
        parsed.LevelId.Should().Be(311L);
        parsed.TemplateId.Should().Be(901L);
        parsed.Scale.Should().Be(50);
        parsed.DryRun.Should().BeTrue();
        parsed.IdempotencyKey.Should().Be("k1");
        parsed.ModelVersion.Should().Be("d.e.1");
        parsed.ViewFamilyTypeId.Should().BeNull();

        CreateViewRequest? drafting = JsonSerializer.Deserialize(
            "{\"kind\":\"drafting\",\"name\":\"Details\",\"viewFamilyTypeId\":42}",
            ContractsJsonContext.Default.CreateViewRequest);
        drafting!.Kind.Should().Be(CreateViewKinds.Drafting);
        drafting.ViewFamilyTypeId.Should().Be(42L);
    }

    [Fact]
    public void Create_view_kinds_needing_a_level_are_the_plans()
    {
        CreateViewKinds.All.Where(CreateViewKinds.IsPlan)
            .Should().Equal(CreateViewKinds.FloorPlan, CreateViewKinds.CeilingPlan, CreateViewKinds.StructuralPlan);
        CreateViewKinds.IsPlan(null).Should().BeFalse();
        CreateViewKinds.IsPlan("FloorPlan").Should().BeFalse();
    }

    [Fact]
    public void Rename_duplicate_and_apply_template_requests_deserialize_and_enforce_strict_schema()
    {
        RenameViewRequest? rename = JsonSerializer.Deserialize(
            "{\"viewId\":601,\"name\":\"Ground Floor\"}",
            ContractsJsonContext.Default.RenameViewRequest);
        rename.Should().NotBeNull();
        rename!.ViewId.Should().Be(601L);
        rename.Name.Should().Be("Ground Floor");

        Action renameMissing = () => JsonSerializer.Deserialize("{\"viewId\":601}", ContractsJsonContext.Default.RenameViewRequest);
        renameMissing.Should().Throw<JsonException>();

        DuplicateViewRequest? dupDefault = JsonSerializer.Deserialize(
            "{\"viewId\":601}",
            ContractsJsonContext.Default.DuplicateViewRequest);
        dupDefault.Should().NotBeNull();
        dupDefault!.ViewId.Should().Be(601L);
        dupDefault.Mode.Should().BeNull();
        dupDefault.Name.Should().BeNull();

        DuplicateViewRequest? dupFull = JsonSerializer.Deserialize(
            "{\"viewId\":601,\"mode\":\"withDetailing\",\"name\":\"Copy 1\"}",
            ContractsJsonContext.Default.DuplicateViewRequest);
        dupFull!.Mode.Should().Be(DuplicateViewModes.WithDetailing);
        dupFull.Name.Should().Be("Copy 1");

        ApplyViewTemplateRequest? removeExplicit = JsonSerializer.Deserialize(
            "{\"viewId\":601,\"templateId\":null}",
            ContractsJsonContext.Default.ApplyViewTemplateRequest);
        removeExplicit.Should().NotBeNull();
        removeExplicit!.ViewId.Should().Be(601L);
        removeExplicit.TemplateId.Should().BeNull();

        ApplyViewTemplateRequest? removeOmitted = JsonSerializer.Deserialize(
            "{\"viewId\":601}",
            ContractsJsonContext.Default.ApplyViewTemplateRequest);
        removeOmitted!.TemplateId.Should().BeNull();

        ApplyViewTemplateRequest? apply = JsonSerializer.Deserialize(
            "{\"viewId\":601,\"templateId\":901}",
            ContractsJsonContext.Default.ApplyViewTemplateRequest);
        apply!.TemplateId.Should().Be(901L);
    }

    [Fact]
    public void View_write_responses_have_documented_shape_and_fail_closed_outside_egress()
    {
        var viewInfo = new ViewInfo(
            new ElementRef(610, "u-610"),
            new ModelText("Plan A", false, DataClass.Technical),
            "FloorPlan",
            false,
            new ElementRef(311, "u-311"),
            50);
        var doc = new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true);

        var createResponse = new ToolResponse<WriteResult<CreateViewResult>>(
            new WriteResult<CreateViewResult>(
                new CreateViewResult(viewInfo, new ElementRef(901, "u-901")),
                DryRun: false,
                Summary: "Create floorPlan view.",
                Created: [new ElementRef(610, "u-610")],
                Modified: [],
                Deleted: [],
                Changes: [new ValueChange(610, "name", null, ParameterData.FromText(new ModelText("Plan A", false, DataClass.FreeText)))],
                TotalChanges: 1,
                Undo: UndoAvailability.ForCall("c1")),
            doc,
            "abc.e.4",
            null,
            CreateViewTool.Descriptor.UntrustedFields,
            []);

        Action outsideEgress = () => _ = JsonSerializer.Serialize(createResponse, ContractsJsonContext.Default.ToolResponseWriteResultCreateViewResult);
        outsideEgress.Should().Throw<InvalidOperationException>();

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string createJson = JsonSerializer.Serialize(createResponse, ContractsJsonContext.Default.ToolResponseWriteResultCreateViewResult);
        createJson.Should().Contain("\"view\":{\"element\":{\"id\":610,\"uniqueId\":\"u-610\"},\"name\":\"Plan A\",\"viewType\":\"FloorPlan\",\"isTemplate\":false,\"level\":{\"id\":311,\"uniqueId\":\"u-311\"},\"scale\":50}");
        createJson.Should().Contain("\"template\":{\"id\":901,\"uniqueId\":\"u-901\"}");
        createJson.Should().Contain("\"data.data.view.name\"");

        var renameResponse = new ToolResponse<WriteResult<RenameViewResult>>(
            new WriteResult<RenameViewResult>(
                new RenameViewResult(viewInfo, new ModelText("Old Plan", false, DataClass.Technical)),
                DryRun: false,
                Summary: "Rename view #610.",
                Created: [],
                Modified: [new ElementRef(610, "u-610")],
                Deleted: [],
                Changes: [],
                TotalChanges: 0,
                Undo: UndoAvailability.ForCall("c2")),
            doc,
            "abc.e.5",
            null,
            RenameViewTool.Descriptor.UntrustedFields,
            []);
        string renameJson = JsonSerializer.Serialize(renameResponse, ContractsJsonContext.Default.ToolResponseWriteResultRenameViewResult);
        renameJson.Should().Contain("\"previousName\":\"Old Plan\"");
        renameJson.Should().Contain("\"data.data.previousName\"");

        var dupResponse = new ToolResponse<WriteResult<DuplicateViewResult>>(
            new WriteResult<DuplicateViewResult>(
                new DuplicateViewResult(new ElementRef(601, "u-601"), viewInfo, DuplicateViewModes.AsDependent),
                DryRun: false,
                Summary: "Duplicate view #601 (asDependent).",
                Created: [new ElementRef(610, "u-610")],
                Modified: [],
                Deleted: [],
                Changes: [],
                TotalChanges: 0,
                Undo: UndoAvailability.ForCall("c3")),
            doc,
            "abc.e.6",
            null,
            DuplicateViewTool.Descriptor.UntrustedFields,
            []);
        string dupJson = JsonSerializer.Serialize(dupResponse, ContractsJsonContext.Default.ToolResponseWriteResultDuplicateViewResult);
        dupJson.Should().Contain("\"sourceView\":{\"id\":601,\"uniqueId\":\"u-601\"}");
        dupJson.Should().Contain("\"mode\":\"asDependent\"");

        var templateResponse = new ToolResponse<WriteResult<ApplyViewTemplateResult>>(
            new WriteResult<ApplyViewTemplateResult>(
                new ApplyViewTemplateResult(viewInfo, new ElementRef(901, "u-901"), null),
                DryRun: false,
                Summary: "Remove view template from view #610.",
                Created: [],
                Modified: [new ElementRef(610, "u-610")],
                Deleted: [],
                Changes: [],
                TotalChanges: 0,
                Undo: UndoAvailability.ForCall("c4")),
            doc,
            "abc.e.7",
            null,
            ApplyViewTemplateTool.Descriptor.UntrustedFields,
            []);
        string templateJson = JsonSerializer.Serialize(templateResponse, ContractsJsonContext.Default.ToolResponseWriteResultApplyViewTemplateResult);
        templateJson.Should().Contain("\"previousTemplate\":{\"id\":901,\"uniqueId\":\"u-901\"}");
    }

    [Fact]
    public void Model_text_input_attributes_are_applied_only_to_view_name_fields()
    {
        typeof(CreateViewRequest).GetProperty(nameof(CreateViewRequest.Name))!.IsDefined(typeof(ModelTextInputAttribute), true).Should().BeTrue();
        typeof(CreateViewRequest).GetProperty(nameof(CreateViewRequest.Kind))!.IsDefined(typeof(ModelTextInputAttribute), true).Should().BeFalse();

        typeof(RenameViewRequest).GetProperty(nameof(RenameViewRequest.Name))!.IsDefined(typeof(ModelTextInputAttribute), true).Should().BeTrue();

        typeof(DuplicateViewRequest).GetProperty(nameof(DuplicateViewRequest.Name))!.IsDefined(typeof(ModelTextInputAttribute), true).Should().BeTrue();
        typeof(DuplicateViewRequest).GetProperty(nameof(DuplicateViewRequest.Mode))!.IsDefined(typeof(ModelTextInputAttribute), true).Should().BeFalse();

        typeof(ApplyViewTemplateRequest).GetProperty(nameof(ApplyViewTemplateRequest.IdempotencyKey))!.IsDefined(typeof(ModelTextInputAttribute), true).Should().BeFalse();
    }

    private sealed class ClearRenderer : IModelTextRenderer
    {
        public string Render(ModelText text) => text.Value;
    }
}
