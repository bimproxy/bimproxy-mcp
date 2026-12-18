// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Architecture;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>Project settings with no element of their own (area and volume computation, revision numbering) and their undo.</summary>
internal static class DocumentSettingsSupport
{
    /// <summary>Undo key of the area and volume computation settings.</summary>
    public const string AreaVolumeKey = "areaVolume";

    /// <summary>Undo key of the revision numbering settings.</summary>
    public const string RevisionNumberingKey = "revisionNumbering";

    /// <summary>Undo key of the state of a color fill scheme.</summary>
    public const string ColorFillKey = "colorFill";

    /// <summary>Captures the area and volume settings: compute volumes and the room boundary location.</summary>
    public static UndoOperation CaptureAreaVolume(Document document, ProjectInfo info)
    {
        AreaVolumeSettings settings = AreaVolumeSettings.GetAreaVolumeSettings(document);
        string value = string.Join(
            ";",
            settings.ComputeVolumes ? "1" : "0",
            ((int)settings.GetSpatialElementBoundaryLocation(SpatialElementType.Room)).ToString(CultureInfo.InvariantCulture));
        return new UndoOperation(RevitElements.ToInt64(info.Id), info.UniqueId, UndoOperationKind.RestoreDocumentSettings, AreaVolumeKey, StringValue: value);
    }

    /// <summary>Captures the revision numbering and the revision cloud spacing.</summary>
    public static UndoOperation CaptureRevisionNumbering(Document document, ProjectInfo info)
    {
        RevisionSettings settings = RevisionSettings.GetRevisionSettings(document);
        string value = string.Join(
            ";",
            ((int)settings.RevisionNumbering).ToString(CultureInfo.InvariantCulture),
            settings.RevisionCloudSpacing.ToString("R", CultureInfo.InvariantCulture));
        return new UndoOperation(RevitElements.ToInt64(info.Id), info.UniqueId, UndoOperationKind.RestoreDocumentSettings, RevisionNumberingKey, StringValue: value);
    }

    /// <summary>Applies one inverse operation of kind <see cref="UndoOperationKind.RestoreDocumentSettings"/>.</summary>
    public static void Undo(Document document, Element element, UndoOperation op)
    {
        switch (op.ParameterKey)
        {
            case AreaVolumeKey when op.StringValue?.Split(';') is { Length: 2 } area:
                AreaVolumeSettings settings = AreaVolumeSettings.GetAreaVolumeSettings(document);
                settings.ComputeVolumes = area[0] == "1";
                settings.SetSpatialElementBoundaryLocation((SpatialElementBoundaryLocation)int.Parse(area[1], CultureInfo.InvariantCulture), SpatialElementType.Room);
                break;
            case RevisionNumberingKey when op.StringValue?.Split(';') is { Length: 2 } revisions:
                RevisionSettings revisionSettings = RevisionSettings.GetRevisionSettings(document);
                revisionSettings.RevisionNumbering = (RevisionNumbering)int.Parse(revisions[0], CultureInfo.InvariantCulture);
                revisionSettings.RevisionCloudSpacing = double.Parse(revisions[1], CultureInfo.InvariantCulture);
                break;
            case ColorFillKey:
                ColorFillSupport.Undo(element, op);
                break;
        }
    }
}
