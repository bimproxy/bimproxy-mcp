// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.Vision;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Levels;

/// <summary>
/// <c>create_level</c> (core, Write): creates a level at the requested project-frame elevation (metres),
/// optionally sets Building Story, and optionally creates a floor plan view on the latest phase.
/// </summary>
public sealed class CreateLevelHandler : RevitWriteHandler<CreateLevelRequest, CreateLevelResult>
{
    /// <summary>Warning code emitted when <c>createFloorPlan</c> is true but no FloorPlan ViewFamilyType exists.</summary>
    public const string NoFloorPlanTypeWarning = "no_floor_plan_type";

    private const double ElevationToleranceFeet = 1e-9;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateLevelHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CreateLevelTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateLevelRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateLevelRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateLevelResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateLevelResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateLevelRequest> context)
    {
        Document document = context.Document.Document;
        string name = ValidateName(context.Request.Name);
        ValidateElevation(context.Request.Elevation);
        EnsureUniqueLevelName(document, name, excludeId: null);

        bool createFloorPlan = context.Request.CreateFloorPlan ?? true;
        ViewFamilyType? floorPlanType = createFloorPlan ? FindFloorPlanType(document) : null;
        int createCount = floorPlanType is not null ? 2 : 1;
        string summary = floorPlanType is not null
            ? "Create 1 level and 1 floor plan view."
            : "Create 1 level.";

        return new WritePlan(
            CreateCount: createCount,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary);
    }

    /// <inheritdoc />
    protected override CreateLevelResult Apply(WriteContext<CreateLevelRequest> context)
    {
        Document document = context.Document.Document;
        string name = ValidateName(context.Request.Name);
        double requestedElevationMetres = context.Request.Elevation;
        ValidateElevation(requestedElevationMetres);

        double projectBaseZ = LevelReader.GetProjectBaseZ(document);
        double targetInternalZ = projectBaseZ + UnitUtils.ConvertToInternalUnits(requestedElevationMetres, UnitTypeId.Meters);

        return context.Transaction("BIMproxy: create level", () =>
        {
            Level level;
            try
            {
                // Level.Create: creates a level at internal Z (decimal feet).
                level = Level.Create(document, targetInternalZ);

                // Normalize regardless of Elevation Base (Project / Survey / Internal) so ProjectElevation matches targetInternalZ.
                if (Math.Abs(level.ProjectElevation - targetInternalZ) > ElevationToleranceFeet)
                {
                    level.Elevation += targetInternalZ - level.ProjectElevation;
                }

                level.Name = name;
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the requested level name or elevation.",
                    "Ensure the level name is unique and contains no forbidden characters (\\ : { } [ ] | ; < > ? ` ~), and that the elevation is within Revit's range.",
                    ex);
            }

            if (context.Request.BuildingStory is { } isStory)
            {
                Parameter? storyParam = level.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY);
                if (storyParam is { IsReadOnly: false })
                {
                    ParameterWrites.SetParameterOrThrow(storyParam, isStory ? 1 : 0, "the building story flag of the level");
                }
            }

            context.RecordCreated(level);
            double actualElevationMetres = LevelReader.ToProjectElevationMetres(level, projectBaseZ);
            ModelText levelName = _text.Create(level.Name, DataClass.Technical);
            context.RecordChange(level.Id, "name", null, ParameterData.FromText(levelName));
            context.RecordChange(level.Id, "elevation", null, ParameterData.FromDouble(actualElevationMetres));

            ElementRef? floorPlanRef = null;
            if (context.Request.CreateFloorPlan ?? true)
            {
                ViewFamilyType? floorPlanType = FindFloorPlanType(document);
                if (floorPlanType is not null)
                {
                    // ViewPlan.Create: since Revit 2013; VisionViews.ShowLatestPhase ensures elements built in the latest phase are visible.
                    ViewPlan floorPlan = ViewPlan.Create(document, floorPlanType.Id, level.Id);
                    VisionViews.ShowLatestPhase(document, floorPlan);
                    context.RecordCreated(floorPlan);
                    floorPlanRef = RevitElements.ToRef(floorPlan);
                }
                else
                {
                    context.Warn(
                        NoFloorPlanTypeWarning,
                        "No FloorPlan ViewFamilyType exists in this document; the level was created without a floor plan view.");
                }
            }

            bool buildingStory = level.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY)?.AsInteger() == 1;
            var levelInfo = new LevelInfo(
                RevitElements.ToRef(level),
                levelName,
                actualElevationMetres,
                buildingStory);

            return new CreateLevelResult(levelInfo, floorPlanRef);
        });
    }

    internal static string ValidateName(string? rawName)
    {
        string trimmed = rawName?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'name' must not be empty.",
                "Provide a non-empty, unique level name.");
        }

        return trimmed;
    }

    internal static void ValidateElevation(double elevation)
    {
        if (!CoordinateFrameTransform.IsFinite(elevation))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'elevation' must be a finite number in metres.",
                "Pass a finite elevation in metres in the project coordinate frame.");
        }
    }

    internal static void EnsureUniqueLevelName(Document document, string name, ElementId? excludeId)
    {
        using var collector = new FilteredElementCollector(document);
        bool exists = collector
            .OfClass(typeof(Level))
            .Cast<Level>()
            .Any(existing =>
                (excludeId is null || existing.Id != excludeId)
                && string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase));

        if (exists)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A level with this name already exists in the document.",
                "Choose a unique level name (inspect existing levels with list_levels) and retry.");
        }
    }

    private static ViewFamilyType? FindFloorPlanType(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        return collector
            .OfClass(typeof(ViewFamilyType))
            .Cast<ViewFamilyType>()
            .FirstOrDefault(vft => vft.ViewFamily == ViewFamily.FloorPlan);
    }
}
