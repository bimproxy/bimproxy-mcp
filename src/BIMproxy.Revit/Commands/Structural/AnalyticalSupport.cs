// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using ModelText = BIMproxy.Contracts.Model.ModelText;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Analytical;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Reads, validates, changes and restores the properties of analytical members and panels (Revit 2024 and later).</summary>
internal static class AnalyticalSupport
{
    private const string NoRelease = "000000";

    /// <summary>Finds the analytical member or panel of <paramref name="hostId"/>: itself, or the one of the structural element.</summary>
    public static AnalyticalElement Resolve(Document document, long? hostId)
    {
        if (hostId is not { } id || id <= 0 || document.GetElement(new ElementId(id)) is not { } host)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'hostId' is required.", "Pass the id of an analytical member or panel, or of its beam, column, wall or floor.");
        }

        return host as AnalyticalElement
            ?? (AnalyticalToPhysicalAssociationManager.GetAnalyticalToPhysicalAssociationManager(document) is { } manager
                && manager.GetAssociatedElementId(host.Id) is { } associated
                && associated != ElementId.InvalidElementId
                    ? document.GetElement(associated) as AnalyticalElement
                    : null)
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The host has no analytical element.",
                "Enable the analytical model of the element in Revit, or pass the analytical member or panel id.");
    }

    /// <summary>Checks the edit against the element, with Revit's own validity checks, before anything changes.</summary>
    public static void Validate(Document document, AnalyticalElement element, AnalyticalEdit? edit)
    {
        if (edit is null || (edit.StartRelease is null && edit.EndRelease is null && edit.Rotation is null && edit.SectionTypeId is null
            && edit.StructuralRole is null && edit.AnalyzeAs is null && edit.MaterialId is null && edit.Thickness is null))
        {
            throw Invalid("'analytical' changes nothing.", "Give at least one property: releases, rotation, sectionTypeId, structuralRole, analyzeAs, materialId or thickness.");
        }

        AnalyticalMember? member = element as AnalyticalMember;
        if (member is null && (edit.StartRelease is not null || edit.EndRelease is not null || edit.Rotation is not null || edit.SectionTypeId is not null))
        {
            throw Invalid("Releases, rotation and section type belong to an analytical member.", "This host is an analytical panel: change its thickness, role, analyze as or material.");
        }

        if (element is not AnalyticalPanel && edit.Thickness is not null)
        {
            throw Invalid("'thickness' belongs to an analytical panel.", "This host is an analytical member.");
        }

        if (edit.StartRelease is not null)
        {
            _ = Release(edit.StartRelease, "startRelease");
        }

        if (edit.EndRelease is not null)
        {
            _ = Release(edit.EndRelease, "endRelease");
        }

        if (edit.Rotation is { } rotation && (double.IsNaN(rotation) || double.IsInfinity(rotation) || Math.Abs(rotation) > 360))
        {
            throw Invalid("'rotation' is out of range.", "Give the rotation in degrees, between -360 and 360.");
        }

        if (edit.SectionTypeId is { } section && (section <= 0 || !member!.IsValidSectionTypeId(new ElementId(section))))
        {
            throw Invalid(
                "'sectionTypeId' cannot be the section of this member.",
                "Use the id of a structural framing or column type (list_types 'OST_StructuralFraming' or 'OST_StructuralColumns').",
                ErrorDetails.Technical(("sectionTypeId", section.ToString(CultureInfo.InvariantCulture))));
        }

        if (edit.StructuralRole is { } role && !element.IsValidStructuralRole(ParseRole(role)))
        {
            throw Invalid("This role is not valid for this analytical element.", "Use a role that suits it: member, beam, girder or column for a member; wall, floor, panel or cladding for a panel.");
        }

        if (edit.AnalyzeAs is { } analyzeAs && !element.IsValidAnalyzeAs(ParseAnalyzeAs(analyzeAs)))
        {
            throw Invalid("This 'analyzeAs' is not valid for this analytical element.", "Use a value that suits it: gravity or lateral for a member; slab_one_way, slab_two_way or slab_on_grade for a floor panel.");
        }

        if (edit.MaterialId is { } material && (material <= 0 || document.GetElement(new ElementId(material)) is not Material))
        {
            throw Invalid("'materialId' is not a material of this document.", "Use an id from list_materials.");
        }

        if (edit.Thickness is { } thickness && (double.IsNaN(thickness) || double.IsInfinity(thickness) || thickness <= 0 || thickness > 10))
        {
            throw Invalid("'thickness' is out of range.", "Give the thickness in metres, between 0 and 10.");
        }
    }

    /// <summary>Changes the properties of the edit.</summary>
    public static void Apply(AnalyticalElement element, AnalyticalEdit edit)
    {
        if (edit.StructuralRole is { } role)
        {
            element.StructuralRole = ParseRole(role);
        }

        if (edit.AnalyzeAs is { } analyzeAs)
        {
            element.AnalyzeAs = ParseAnalyzeAs(analyzeAs);
        }

        if (element is AnalyticalMember member)
        {
            if (edit.StartRelease is not null)
            {
                SetRelease(member, true, Release(edit.StartRelease, "startRelease"));
            }

            if (edit.EndRelease is not null)
            {
                SetRelease(member, false, Release(edit.EndRelease, "endRelease"));
            }

            if (edit.Rotation is { } rotation)
            {
                member.CrossSectionRotation = rotation * Math.PI / 180;
            }

            if (edit.SectionTypeId is { } section)
            {
                member.SectionTypeId = new ElementId(section);
            }
        }

        if (edit.MaterialId is { } material)
        {
            element.MaterialId = new ElementId(material);
        }

        if (edit.Thickness is { } thickness && element is AnalyticalPanel panel)
        {
            panel.Thickness = RevitUnits.ToFeet(thickness);
        }
    }

    /// <summary>Captures the properties a call can change.</summary>
    public static AnalyticalState Capture(AnalyticalElement element)
    {
        string? startType = null;
        string? startFlags = null;
        string? endType = null;
        string? endFlags = null;
        double? rotation = null;
        long? section = null;
        if (element is AnalyticalMember member)
        {
            (startType, startFlags) = ReadRelease(member, true);
            (endType, endFlags) = ReadRelease(member, false);
            rotation = member.CrossSectionRotation;
            section = RevitElements.ToInt64(member.SectionTypeId);
        }

        return new AnalyticalState(
            startType,
            startFlags,
            endType,
            endFlags,
            rotation,
            section,
            element.StructuralRole.ToString(),
            element.AnalyzeAs.ToString(),
            RevitElements.ToInt64(element.MaterialId),
            element is AnalyticalPanel panel ? panel.Thickness : null);
    }

    /// <summary>Describes the properties of the element for the AI.</summary>
    public static AnalyticalInfo ToInfo(AnalyticalElement element)
    {
        AnalyticalState state = Capture(element);
        return new AnalyticalInfo(
            element is AnalyticalMember ? "member" : "panel",
            Release(state.StartType, state.StartFlags),
            Release(state.EndType, state.EndFlags),
            state.Rotation is { } radians ? Math.Round(radians * 180 / Math.PI, 4) : null,
            state.SectionTypeId is > 0 ? state.SectionTypeId : null,
            AnalyticalNames.RoleFromApi(state.Role!),
            AnalyticalNames.AnalyzeAsFromApi(state.AnalyzeAs!),
            state.MaterialId is > 0 ? state.MaterialId : null,
            state.Thickness is { } feet ? RevitUnits.ToRoundedMetres(feet) : null);
    }

    /// <summary>Applies one inverse operation of kind <see cref="UndoOperationKind.RestoreAnalytical"/>.</summary>
    public static void Undo(Element element, UndoOperation op)
    {
        if (element is not AnalyticalElement analytical || op.StringValue is null)
        {
            return;
        }

        try
        {
            Restore(analytical, AnalyticalState.Decode(op.StringValue));
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Conflict(ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw Conflict(ex);
        }
    }

    private static void Restore(AnalyticalElement element, AnalyticalState state)
    {
        if (state.Role is not null)
        {
            element.StructuralRole = Named<AnalyticalStructuralRole>(state.Role);
        }

        if (state.AnalyzeAs is not null)
        {
            element.AnalyzeAs = Named<AnalyzeAs>(state.AnalyzeAs);
        }

        if (element is AnalyticalMember member)
        {
            if (state.StartType is not null)
            {
                SetRelease(member, true, (state.StartType, state.StartFlags ?? NoRelease));
            }

            if (state.EndType is not null)
            {
                SetRelease(member, false, (state.EndType, state.EndFlags ?? NoRelease));
            }

            if (state.Rotation is { } rotation)
            {
                member.CrossSectionRotation = rotation;
            }

            if (state.SectionTypeId is > 0)
            {
                member.SectionTypeId = new ElementId(state.SectionTypeId.Value);
            }
        }

        if (state.MaterialId is { } material)
        {
            element.MaterialId = new ElementId(material);
        }

        if (state.Thickness is { } thickness && element is AnalyticalPanel panel)
        {
            panel.Thickness = thickness;
        }
    }

    // A release as the API names its type, with the flags of a user-defined one.
    private static (string Type, string Flags) Release(AnalyticalReleaseEdit edit, string argument)
    {
        if ((edit.Type is null) == (edit.Released is null))
        {
            throw Invalid("'" + argument + "' needs either 'type' or 'released'.", "Use 'type' for fixed, pinned or bending_moment, 'released' for the forces and moments let free.");
        }

        return edit.Type is { } type
            ? (AnalyticalNames.ReleaseTypeToApi(type), NoRelease)
            : (ReleaseType.UserDefined.ToString(), AnalyticalNames.Flags(edit.Released!));
    }

    private static AnalyticalRelease? Release(string? type, string? flags) =>
        type is null ? null : new AnalyticalRelease(AnalyticalNames.ReleaseTypeFromApi(type), type == nameof(ReleaseType.UserDefined) ? AnalyticalNames.Released(flags ?? NoRelease) : []);

    private static (string Type, string Flags) ReadRelease(AnalyticalMember member, bool start)
    {
        ReleaseType type = member.GetReleaseType(start);
        string flags = NoRelease;
        if (type == ReleaseType.UserDefined)
        {
            foreach (ReleaseConditions conditions in member.GetReleaseConditions())
            {
                if (conditions.Start == start)
                {
                    flags = string.Concat(Flag(conditions.Fx), Flag(conditions.Fy), Flag(conditions.Fz), Flag(conditions.Mx), Flag(conditions.My), Flag(conditions.Mz));
                }
            }
        }

        return (type.ToString(), flags);
    }

    private static string Flag(bool released) => released ? "1" : "0";

    private static void SetRelease(AnalyticalMember member, bool start, (string Type, string Flags) release)
    {
        if (release.Type == nameof(ReleaseType.UserDefined))
        {
            string f = release.Flags;
            member.SetReleaseConditions(new ReleaseConditions(start, f[0] == '1', f[1] == '1', f[2] == '1', f[3] == '1', f[4] == '1', f[5] == '1'));
        }
        else
        {
            member.SetReleaseType(start, Named<ReleaseType>(release.Type));
        }
    }

    private static AnalyticalStructuralRole ParseRole(string name) =>
        Named<AnalyticalStructuralRole>(AnalyticalNames.RoleToApi(name));

    private static AnalyzeAs ParseAnalyzeAs(string name) =>
        Named<AnalyzeAs>(AnalyticalNames.AnalyzeAsToApi(name));

    // Enum.Parse<T> does not exist in .NET Framework (Revit 2024).
    private static T Named<T>(string name)
        where T : struct, Enum =>
        Enum.TryParse(name, out T value) ? value : throw new FormatException("Unknown " + typeof(T).Name + " '" + name + "'.");

    private static BimproxyException Conflict(Exception ex) =>
        new(ErrorCodes.UndoConflict, "Revit refused to restore the previous analytical properties: " + RevitMessage.Of(ex), UndoConflictEvaluator.CtrlZHint, ex);

    private static BimproxyException Invalid(string message, string hint, IReadOnlyDictionary<string, ModelText>? details = null) =>
        new(ErrorCodes.InvalidArguments, message, hint, details);
}
