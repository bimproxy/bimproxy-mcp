// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Requests;

namespace BIMproxy.Contracts.Tools.Vision;

/// <summary>Stable view direction values of the 3D vision tools (project north along +Y).</summary>
public static class ViewDirections
{
    /// <summary>Isometric from the south-west, above (the Revit default 3D orientation).</summary>
    public const string SouthWest = "southwest";

    /// <summary>Isometric from the south-east, above.</summary>
    public const string SouthEast = "southeast";

    /// <summary>Isometric from the north-west, above.</summary>
    public const string NorthWest = "northwest";

    /// <summary>Isometric from the north-east, above.</summary>
    public const string NorthEast = "northeast";

    /// <summary>Looking down from above.</summary>
    public const string Top = "top";

    /// <summary>Looking from the south (towards +Y).</summary>
    public const string South = "south";

    /// <summary>Looking from the north (towards -Y).</summary>
    public const string North = "north";

    /// <summary>Looking from the east (towards -X).</summary>
    public const string East = "east";

    /// <summary>Looking from the west (towards +X).</summary>
    public const string West = "west";
}

/// <summary>Stable values of <see cref="OcrCheck.Status"/>.</summary>
public static class OcrStatuses
{
    /// <summary>The local OCR read the image and found no sensitive text.</summary>
    public const string Passed = "passed";

    /// <summary>The local OCR found sensitive text: those areas were covered by opaque boxes.</summary>
    public const string Redacted = "redacted";

    /// <summary>No check: the privacy level is Open.</summary>
    public const string Skipped = "skipped";
}

/// <summary>Base of every capture request: the image width.</summary>
public abstract record CaptureRequest : DocumentRequest
{
    /// <summary>Gets the image width in pixels.</summary>
    [Description("Image width in pixels (default 1024).")]
    [ValueRange(256, 2048)]
    [DescribeOnly]
    public int? Width { get; init; }
}

/// <summary>
/// Base of the capture tools that can keep their view in the model (<c>permanent</c>): adds the dry run and the
/// idempotency key of the write tools. A dry run never keeps anything.
/// </summary>
public abstract record PermanentViewRequest : CaptureRequest
{
    /// <summary>Gets the idempotency key.</summary>
    [Description("Unique key; a retry with the same key never creates the permanent view twice. Only useful with 'permanent': true.")]
    public string? IdempotencyKey { get; init; }

    /// <summary>Gets a value indicating whether to capture without keeping any view.</summary>
    [Description("true: capture a temporary view only, even with 'permanent': true; nothing is kept in the model.")]
    public bool DryRun { get; init; }
}

/// <summary>Arguments of <c>capture_view</c>.</summary>
public sealed record CaptureViewRequest : CaptureRequest
{
    /// <summary>Gets the id of the view to capture.</summary>
    [Description("ElementId of the view (from list_views).")]
    public required long ViewId { get; init; }

    /// <summary>Gets the ids of the elements to frame (1 to 200); not with <see cref="Box"/>.</summary>
    [DescribeOnly]
    public IReadOnlyList<long>? ElementIds { get; init; }

    /// <summary>Gets the box to frame; not with <see cref="ElementIds"/>.</summary>
    [DescribeOnly]
    public FrameBox? Box { get; init; }

    /// <summary>Gets the margin around the elements, in metres (0 to 50, default 0.5).</summary>
    [ValueRange(0, 50)]
    [DescribeOnly]
    public double? Margin { get; init; }
}

/// <summary>Box to frame a capture on, [x, y, z] in project metres. No descriptions: the tool text says it (size budget).</summary>
public sealed record FrameBox
{
    /// <summary>Gets the minimum corner.</summary>
    public required IReadOnlyList<double> Min { get; init; }

    /// <summary>Gets the maximum corner.</summary>
    public required IReadOnlyList<double> Max { get; init; }
}

/// <summary>Arguments of <c>capture_sheet</c>.</summary>
public sealed record CaptureSheetRequest : CaptureRequest
{
    /// <summary>Gets the id of the sheet to capture.</summary>
    [Description("64-bit ElementId of the sheet to capture, from list_sheets. Required.")]
    public required long SheetId { get; init; }
}

/// <summary>Arguments of <c>capture_elements</c>.</summary>
public sealed record CaptureElementsRequest : CaptureRequest
{
    /// <summary>Gets the ids of the elements to show.</summary>
    [Description("ElementIds of model elements to isolate.")]
    [ItemCount(1, 200)]
    public required IReadOnlyList<long> Ids { get; init; }

    /// <summary>Gets the view direction.</summary>
    [Description("View direction (default southwest): the four diagonals are isometric from above, 'top' is a plan, the others look horizontally from that side.")]
    [AllowedStringValues(ViewDirections.SouthWest, ViewDirections.SouthEast, ViewDirections.NorthWest, ViewDirections.NorthEast, ViewDirections.Top, ViewDirections.South, ViewDirections.North, ViewDirections.East, ViewDirections.West)]
    public string? Direction { get; init; }
}

/// <summary>A horizontal line in project coordinates, in metres.</summary>
[Description("Horizontal line in project coordinates (metres, relative to the project base point).")]
public sealed record SectionLine
{
    /// <summary>Gets the start point [x, y].</summary>
    [Description("Start point [x, y] in metres. Required.")]
    public required IReadOnlyList<double> Start { get; init; }

    /// <summary>Gets the end point [x, y].</summary>
    [Description("End point [x, y] in metres. Required; at least 0.1 m away from start.")]
    public required IReadOnlyList<double> End { get; init; }
}

/// <summary>Arguments of <c>create_section</c>.</summary>
public sealed record CreateSectionRequest : PermanentViewRequest
{
    /// <summary>Gets the ids of the elements to cut.</summary>
    [Description("1 to 50 64-bit ElementId values to cut. The section passes through their centre, perpendicular to a single wall, otherwise across the longest horizontal side of their bounding box. Give either 'ids' or 'line'.")]
    [ItemCount(1, 50)]
    public IReadOnlyList<long>? Ids { get; init; }

    /// <summary>Gets the section line.</summary>
    [Description("Section line in project coordinates: the viewer stands on the right of start->end and looks to its left, so only what lies within 'depth' on the LEFT side of the line is shown (for start [0,0] -> end [10,0] that is y between 0 and +depth). To cut through elements, prefer 'ids'. Give either 'ids' or 'line'.")]
    public SectionLine? Line { get; init; }

    /// <summary>Gets the depth.</summary>
    [Description("Depth of the view beyond the cut, in metres (0.1-100, default 3).")]
    [ValueRange(0.1, 100)]
    public double? Depth { get; init; }

    /// <summary>Gets the scale.</summary>
    [Description("Scale denominator 1:N (10-1000, default 50).")]
    [ValueRange(10, 1000)]
    public int? Scale { get; init; }

    /// <summary>Gets a value indicating whether the section is kept in the model.</summary>
    [Description("When true, the section view is kept in the model (one undo entry, named 'BIMproxy Section <n>'). Default false: temporary, nothing is left in the model.")]
    public bool Permanent { get; init; }

    /// <summary>Gets the optional id of a section or detail view family type.</summary>
    [Description("Optional 64-bit ElementId of a section or detail view family type; a detail type makes a detail section. Default: the first section type; a wrong id lists the valid ones.")]
    public long? ViewFamilyTypeId { get; init; }
}

/// <summary>Arguments of <c>create_3d_view_with_section_box</c>.</summary>
public sealed record Create3DViewRequest : PermanentViewRequest
{
    /// <summary>Gets the ids of the elements framing the box.</summary>
    [Description("1 to 200 64-bit ElementId values; the section box fits their bounding box plus 'margin'. Give either 'ids' or 'box'.")]
    [ItemCount(1, 200)]
    public IReadOnlyList<long>? Ids { get; init; }

    /// <summary>Gets the explicit box.</summary>
    [Description("Section box in project coordinates (metres, relative to the project base point). Give either 'ids' or 'box'.")]
    public BoxRequest? Box { get; init; }

    /// <summary>Gets the margin around the elements.</summary>
    [Description("Margin added around the elements, in metres (0-50, default 1). Ignored with 'box'.")]
    [ValueRange(0, 50)]
    public double? Margin { get; init; }

    /// <summary>Gets the view direction.</summary>
    [Description("View direction (default southwest): the four diagonals are isometric from above, 'top' is a plan, the others look horizontally from that side.")]
    [AllowedStringValues(ViewDirections.SouthWest, ViewDirections.SouthEast, ViewDirections.NorthWest, ViewDirections.NorthEast, ViewDirections.Top, ViewDirections.South, ViewDirections.North, ViewDirections.East, ViewDirections.West)]
    public string? Direction { get; init; }

    /// <summary>Gets a value indicating whether the view is kept in the model.</summary>
    [Description("When true, the 3D view is kept in the model (one undo entry, named 'BIMproxy 3D <n>'). Default false: temporary, nothing is left in the model.")]
    public bool Permanent { get; init; }
}

/// <summary>An axis-aligned box given by the AI.</summary>
[Description("Axis-aligned box in project coordinates, metres.")]
public sealed record BoxRequest
{
    /// <summary>Gets the minimum corner.</summary>
    [Description("Minimum corner [x, y, z] in metres. Required.")]
    public required IReadOnlyList<double> Min { get; init; }

    /// <summary>Gets the maximum corner.</summary>
    [Description("Maximum corner [x, y, z] in metres. Required; larger than min on every axis.")]
    public required IReadOnlyList<double> Max { get; init; }
}

/// <summary>The view that was captured.</summary>
/// <param name="Element">The existing or permanent view; null for a temporary view</param>
/// <param name="Name">Name of the existing view (untrusted); null for a temporary view</param>
/// <param name="Scale">Scale denominator (1:N), or null when not applicable</param>
/// <param name="ViewType">Revit <c>ViewType</c> enum name</param>
/// <param name="Temporary">Whether the view existed only during the call</param>
[Description("The captured view.")]
public sealed record CapturedView(ElementRef? Element, ModelText? Name, string ViewType, int? Scale, bool Temporary);

/// <summary>Facts about the image.</summary>
/// <param name="Bytes">Size in bytes</param>
/// <param name="Format">"png" or "jpeg"</param>
/// <param name="Width">Width in pixels</param>
/// <param name="Height">Height in pixels</param>
[Description("Image format and size.")]
public sealed record ImageFacts(string Format, int Width, int Height, int Bytes);

/// <summary>Result of the local OCR check.</summary>
[Description("Result of the local OCR check of the image.")]
public sealed record OcrCheck(string Status, int RedactedAreas);

/// <summary>A category visible in the captured view.</summary>
[Description("Category visible in the captured view, with its element count.")]
public sealed record VisibleCategory(CategoryRef Category, int Count);

/// <summary>Result of every capture tool. The image itself follows as an MCP image block.</summary>
/// <param name="VisibleCategories">Up to 20 categories with the most visible elements</param>
/// <param name="View">The captured view</param>
/// <param name="Direction">View direction, for 3D captures</param>
/// <param name="SectionBox">Section box or section volume in project coordinates, when one was set</param>
/// <param name="Image">Image facts</param>
/// <param name="Masked">What was hidden before export</param>
/// <param name="Ocr">Result of the local OCR check</param>
/// <param name="Frame">Box shown when <c>capture_view</c> was framed, in project coordinates; null for a whole view</param>
/// <param name="MetresPerPixel">Model metres across one image pixel (plan, section, elevation); null in 3D</param>
[Description("Description of a captured image of the model; the image follows as an image content block.")]
public sealed record CaptureResult(
    CapturedView View,
    string? Direction,
    BoundingBox3D? SectionBox,
    ImageFacts Image,
    IReadOnlyList<string> Masked,
    OcrCheck Ocr,
    IReadOnlyList<VisibleCategory> VisibleCategories,
    BoundingBox3D? Frame = null,
    double? MetresPerPixel = null);
