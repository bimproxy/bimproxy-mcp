// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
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
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Levels;

/// <summary>
/// <c>modify_level</c> (core, Write): renames and/or moves an existing level in project coordinates (metres),
/// recording inverse undo operations and before/after value changes.
/// </summary>
public sealed class ModifyLevelHandler : RevitWriteHandler<ModifyLevelRequest, ModifyLevelResult>
{
    private const double ElevationToleranceFeet = 1e-9;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public ModifyLevelHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ModifyLevelTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ModifyLevelRequest> RequestTypeInfo => ContractsJsonContext.Default.ModifyLevelRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ModifyLevelResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultModifyLevelResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ModifyLevelRequest> context)
    {
        Document document = context.Document.Document;
        ModifyLevelRequest request = context.Request;

        if (request.Name is null && request.Elevation is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "At least one of 'name' or 'elevation' must be provided.",
                "Pass a new 'name', a new 'elevation' in metres, or both.");
        }

        Level level = ResolveLevel(document, request.Id);

        bool willRename = false;
        if (request.Name is not null)
        {
            string newName = CreateLevelHandler.ValidateName(request.Name);
            CreateLevelHandler.EnsureUniqueLevelName(document, newName, excludeId: level.Id);
            willRename = !string.Equals(newName, level.Name, StringComparison.Ordinal);
        }

        bool willMove = false;
        if (request.Elevation is { } targetElevMetres)
        {
            CreateLevelHandler.ValidateElevation(targetElevMetres);
            double projectBaseZ = LevelReader.GetProjectBaseZ(document);
            double targetInternalZ = projectBaseZ + UnitUtils.ConvertToInternalUnits(targetElevMetres, UnitTypeId.Meters);
            willMove = Math.Abs(level.ProjectElevation - targetInternalZ) > ElevationToleranceFeet;
        }

        int modifyCount = willRename || willMove ? 1 : 0;
        string summary = (willRename, willMove) switch
        {
            (true, true) => "Modify 1 level (rename and change elevation).",
            (true, false) => "Modify 1 level (rename).",
            (false, true) => "Modify 1 level (change elevation).",
            (false, false) => "Modify 1 level (no changes).",
        };

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: modifyCount,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary);
    }

    /// <inheritdoc />
    protected override ModifyLevelResult Apply(WriteContext<ModifyLevelRequest> context)
    {
        Document document = context.Document.Document;
        ModifyLevelRequest request = context.Request;
        Level level = ResolveLevel(document, request.Id);
        double projectBaseZ = LevelReader.GetProjectBaseZ(document);

        string? newName = request.Name is not null ? CreateLevelHandler.ValidateName(request.Name) : null;
        bool shouldRename = newName is not null && !string.Equals(newName, level.Name, StringComparison.Ordinal);

        double? targetInternalZ = null;
        bool shouldMove = false;
        if (request.Elevation is { } targetElevMetres)
        {
            CreateLevelHandler.ValidateElevation(targetElevMetres);
            double internalZ = projectBaseZ + UnitUtils.ConvertToInternalUnits(targetElevMetres, UnitTypeId.Meters);
            targetInternalZ = internalZ;
            shouldMove = Math.Abs(level.ProjectElevation - internalZ) > ElevationToleranceFeet;
        }

        if (!shouldRename && !shouldMove)
        {
            return new ModifyLevelResult(BuildLevelInfo(level, projectBaseZ));
        }

        return context.Transaction("BIMproxy: modify level", () =>
        {
            Level current = ResolveLevel(document, request.Id);

            if (shouldRename)
            {
                string beforeName = current.Name;
                context.RecordUndoElementName(current);
                try
                {
                    current.Name = newName!;
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused the requested level name.",
                        "Ensure the level name is unique and contains no forbidden characters (\\ : { } [ ] | ; < > ? ` ~).",
                        ex);
                }

                context.RecordChange(
                    current.Id,
                    "name",
                    ParameterData.FromText(_text.Create(beforeName, DataClass.Technical)),
                    ParameterData.FromText(_text.Create(current.Name, DataClass.Technical)));
            }

            if (shouldMove && targetInternalZ is { } internalZ)
            {
                double beforeElevMetres = LevelReader.ToProjectElevationMetres(current, projectBaseZ);
                context.RecordUndoLevelElevation(current);

                // Keep Elevation Base offset consistent so ProjectElevation becomes targetInternalZ.
                double targetLevelElevation = internalZ + (current.Elevation - current.ProjectElevation);
                try
                {
                    current.Elevation = targetLevelElevation;
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused the requested level elevation.",
                        "Ensure the elevation is finite and within Revit's valid elevation range.",
                        ex);
                }

                double afterElevMetres = LevelReader.ToProjectElevationMetres(current, projectBaseZ);
                context.RecordChange(
                    current.Id,
                    "elevation",
                    ParameterData.FromDouble(beforeElevMetres),
                    ParameterData.FromDouble(afterElevMetres));
            }

            context.RecordModified(current);
            return new ModifyLevelResult(BuildLevelInfo(current, projectBaseZ));
        });
    }

    internal static Level ResolveLevel(Document document, long id)
    {
        if (id <= 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'id' must be a positive 64-bit element id.",
                "Pass a valid level id returned by list_levels.");
        }

        if (document.GetElement(new ElementId(id)) is not Level level)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "No level found with the supplied 'id'.",
                "Inspect existing levels with list_levels and pass a valid level id.");
        }

        return level;
    }

    private LevelInfo BuildLevelInfo(Level level, double projectBaseZ) =>
        new(
            RevitElements.ToRef(level),
            _text.Create(level.Name, DataClass.Technical),
            LevelReader.ToProjectElevationMetres(level, projectBaseZ),
            level.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY)?.AsInteger() == 1);
}
