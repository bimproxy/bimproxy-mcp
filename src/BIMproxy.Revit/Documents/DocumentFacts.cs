// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Units;

namespace BIMproxy.Revit.Documents;

/// <summary>
/// Reads facts about a Revit document for <c>get_document_info</c> and <c>get_model_overview</c>. Main thread only.
/// Every API member used here exists with the same behaviour in Revit 2024 to 2027,
/// so no version conditional is needed.
/// </summary>
public static class DocumentFacts
{
    // Below one micrometre expressed in feet: any real shared-coordinate offset is far larger.
    private const double OffsetToleranceFeet = 1e-6;

    // Below 1e-9 radians: a rotation set by a user is never that small.
    private const double AngleToleranceRadians = 1e-9;

    /// <summary>Returns the contract document kind (<c>project</c> or <c>family</c>).</summary>
    /// <param name="document">The document.</param>
    /// <returns>The document kind name.</returns>
    public static string GetKind(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return document.IsFamilyDocument ? DocumentKindNames.Family : DocumentKindNames.Project;
    }

    /// <summary>Reads the coordinate systems summary of a project document relative to the internal origin.</summary>
    /// <param name="document">The project document.</param>
    /// <param name="withholdSurveyPoint">True at the Protected and Strict privacy levels: the survey point is left out.</param>
    /// <returns>Base points in metres (<c>internal</c> frame), angle to true north in degrees, and shared-coordinates flag.</returns>
    public static DocumentCoordinates GetCoordinates(Document document, bool withholdSurveyPoint = false)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        BasePoint projectBase = BasePoint.GetProjectBasePoint(document);
        BasePoint survey = BasePoint.GetSurveyPoint(document);

        // ProjectPosition at the internal origin reports the shared-coordinate transformation of the active project location.
        using ProjectPosition position = document.ActiveProjectLocation.GetProjectPosition(XYZ.Zero);
        double angleDegrees = Quantities.RoundNumber(UnitUtils.ConvertFromInternalUnits(position.Angle, UnitTypeId.Degrees));

        return new DocumentCoordinates(
            ToPoint(projectBase.Position),
            withholdSurveyPoint ? null : ToPoint(survey.Position),
            angleDegrees,
            HasSharedCoordinates(position));
    }

    /// <summary>Returns the Revit version (e.g. <c>2027</c>) that last saved the file of the document.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The version, or null when the document was never saved or its file cannot be read.</returns>
    public static string? GetSavedInRevitVersion(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        string path = document.PathName;
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            using BasicFileInfo info = BasicFileInfo.Extract(path);
            return info.Format;
        }
        catch (Autodesk.Revit.Exceptions.FileArgumentNotFoundException)
        {
            // The file moved or is a cloud model without a local file: the saved version is simply unknown.
            return null;
        }
        catch (Autodesk.Revit.Exceptions.FileAccessException)
        {
            // The file cannot be read on disk (permissions or exclusive lock): the saved version is unknown.
            return null;
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Documented: newer file structure or a file saved by a very old Revit without basic file data.
            return null;
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // The path is not a local Revit file (for example a cloud path): unknown as well.
            return null;
        }
    }

    /// <summary>Returns the length unit of the project units of a document.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The Forge unit id and the display symbol.</returns>
    public static DocumentLengthUnit GetLengthUnit(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        // FormatOptions of the Units class never use defaults (documented), so the unit and symbol ids can be read.
        using Units units = document.GetUnits();
        using FormatOptions options = units.GetFormatOptions(SpecTypeId.Length);
        ForgeTypeId unit = options.GetUnitTypeId();

        string? symbol = null;
        if (options.CanHaveSymbol())
        {
            ForgeTypeId symbolId = options.GetSymbolTypeId();
            if (!string.IsNullOrEmpty(symbolId.TypeId))
            {
                symbol = GetSymbolLabel(symbolId);
            }
        }

        return new DocumentLengthUnit(unit.TypeId, symbol);
    }

    /// <summary>
    /// Tells whether a project has shared coordinates: its shared coordinate system differs from the internal one.
    /// Revit exposes no flag for "acquired coordinates", so the position of the internal origin in shared coordinates
    /// and the angle to true north are compared with the defaults of a new project (all zero).
    /// </summary>
    /// <param name="position">Project position of the internal origin in the active project location.</param>
    /// <returns>True when any offset or rotation is set.</returns>
    public static bool HasSharedCoordinates(ProjectPosition position)
    {
        if (position is null)
        {
            throw new ArgumentNullException(nameof(position));
        }

        return Math.Abs(position.EastWest) > OffsetToleranceFeet
            || Math.Abs(position.NorthSouth) > OffsetToleranceFeet
            || Math.Abs(position.Elevation) > OffsetToleranceFeet
            || Math.Abs(position.Angle) > AngleToleranceRadians;
    }

    private static DocumentPoint ToPoint(XYZ internalPoint) => new(
        Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(internalPoint.X, UnitTypeId.Meters)),
        Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(internalPoint.Y, UnitTypeId.Meters)),
        Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(internalPoint.Z, UnitTypeId.Meters)));

    private static string? GetSymbolLabel(ForgeTypeId symbolId)
    {
        try
        {
            return LabelUtils.GetLabelForSymbol(symbolId);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // Documented: a symbol without definition has no label; the unit id still identifies the unit.
            return null;
        }
    }
}
