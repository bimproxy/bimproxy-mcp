// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Paging;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Revit.Commands.Annotation;
using BIMproxy.Revit.Commands.Documents;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Shared builders of the area tools.</summary>
internal static class AreaSupport
{
    /// <summary>Builds the description of an area.</summary>
    public static AreaInfo ToInfo(Area area, ModelTextFactory text) => new(
        RevitElements.ToRef(area),
        SpatialSupport.NameText(text, area),
        SpatialSupport.NumberText(text, area),
        SpatialSupport.LevelIdOf(area),
        area.AreaScheme is { } scheme ? RevitElements.ToInt64(scheme.Id) : null,
        SpatialSupport.SquareMetres(area.Area),
        SpatialSupport.PerimeterMetres(area),
        area.Area > 0);

    /// <summary>Reads the area and volume computation settings.</summary>
    public static AreaComputationInfo ReadComputation(Document document)
    {
        AreaVolumeSettings settings = AreaVolumeSettings.GetAreaVolumeSettings(document);
        return new AreaComputationInfo(
            settings.ComputeVolumes,
            BoundaryName(settings.GetSpatialElementBoundaryLocation(SpatialElementType.Room)),
            BoundaryName(settings.GetSpatialElementBoundaryLocation(SpatialElementType.Area)));
    }

    /// <summary>Gets the name of a boundary location in the tool contract.</summary>
    public static string BoundaryName(SpatialElementBoundaryLocation location) => location switch
    {
        SpatialElementBoundaryLocation.Center => RoomBoundaryLocations.Center,
        SpatialElementBoundaryLocation.CoreCenter => RoomBoundaryLocations.CoreCenter,
        SpatialElementBoundaryLocation.CoreBoundary => RoomBoundaryLocations.CoreBoundary,
        _ => RoomBoundaryLocations.Finish,
    };

    /// <summary>Gets the boundary location of a name of the tool contract, or null when unknown.</summary>
    public static SpatialElementBoundaryLocation? ParseBoundary(string? name) => name switch
    {
        RoomBoundaryLocations.Finish => SpatialElementBoundaryLocation.Finish,
        RoomBoundaryLocations.Center => SpatialElementBoundaryLocation.Center,
        RoomBoundaryLocations.CoreCenter => SpatialElementBoundaryLocation.CoreCenter,
        RoomBoundaryLocations.CoreBoundary => SpatialElementBoundaryLocation.CoreBoundary,
        _ => null,
    };

    /// <summary>Returns the area plan view with this id, or refuses.</summary>
    public static ViewPlan RequireAreaPlan(Document document, long? viewId)
    {
        if (viewId is not { } id || id <= 0
            || document.GetElement(new ElementId(id)) is not ViewPlan { IsTemplate: false, ViewType: ViewType.AreaPlan } view)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'viewId' must be an area plan.",
                "Call list_areas to find area plans, or create one with manage_areas 'create_area_plan'.");
        }

        return view;
    }
}

/// <summary>Handler for <c>list_areas</c> (architecture, Read): area schemes, area plans and areas.</summary>
public sealed class ListAreasHandler : RevitToolHandler<ListAreasRequest, ListAreasResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ListAreasHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SpatialTools.ListAreas;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListAreasRequest> RequestTypeInfo => ContractsJsonContext.Default.ListAreasRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ListAreasResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseListAreasResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override ListAreasResult Execute(ToolCall<ListAreasRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        ListAreasRequest request = toolCall.Request;

        List<AreaSchemeInfo> schemes;
        using (var collector = new FilteredElementCollector(document))
        {
            schemes = collector.OfClass(typeof(AreaScheme)).Cast<AreaScheme>()
                .OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => RevitElements.ToInt64(s.Id))
                .Select(s => new AreaSchemeInfo(RevitElements.ToRef(s), _text.Create(s.Name, DataClass.Technical), s.IsGrossBuildingArea))
                .ToList();
        }

        List<AreaPlanInfo> plans;
        using (var collector = new FilteredElementCollector(document))
        {
            plans = collector.OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .Where(v => !v.IsTemplate && v.ViewType == ViewType.AreaPlan)
                .Where(v => request.LevelId is not { } levelId || (v.GenLevel is { } l && RevitElements.ToInt64(l.Id) == levelId))
                .Where(v => request.AreaSchemeId is not { } schemeId || (v.AreaScheme is { } s && RevitElements.ToInt64(s.Id) == schemeId))
                .OrderBy(v => v.Name, StringComparer.Ordinal).ThenBy(v => RevitElements.ToInt64(v.Id))
                .Select(v => new AreaPlanInfo(
                    RevitElements.ToRef(v),
                    _text.Create(v.Name, DataClass.Technical),
                    v.GenLevel is { } level ? RevitElements.ToInt64(level.Id) : null,
                    v.AreaScheme is { } scheme ? RevitElements.ToInt64(scheme.Id) : null))
                .ToList();
        }

        List<Area> areas;
        using (var collector = new FilteredElementCollector(document))
        {
            areas = collector.OfCategory(BuiltInCategory.OST_Areas).WhereElementIsNotElementType().OfType<Area>()
                .Where(a => request.LevelId is not { } levelId || SpatialSupport.LevelIdOf(a) == levelId)
                .Where(a => request.AreaSchemeId is not { } schemeId || (a.AreaScheme is { } s && RevitElements.ToInt64(s.Id) == schemeId))
                .OrderBy(a => SpatialSupport.NumberOf(a), StringComparer.Ordinal).ThenBy(a => RevitElements.ToInt64(a.Id))
                .ToList();
        }

        Page<AreaInfo> page = Paginator.Paginate(areas, window, a => AreaSupport.ToInfo(a, _text));
        return new ListAreasResult(schemes, plans, page.Items, page.TotalCount, page.NextCursor, AreaSupport.ReadComputation(document));
    }
}

/// <summary>Handler for <c>manage_areas</c> (architecture, Write): area plans, areas.</summary>
public sealed class ManageAreasHandler : RevitWriteHandler<ManageAreasRequest, ManageAreasResult>
{
    private const int MaxTags = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageAreasHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SpatialTools.ManageAreas;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageAreasRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageAreasRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageAreasResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageAreasResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageAreasRequest> context)
    {
        ManageAreasRequest request = context.Request;
        Document document = context.Document.Document;
        int count;
        string summary;
        switch (request.Operation)
        {
            case AreaOperations.CreateAreaPlan:
                _ = ResolveScheme(document, request);
                _ = WallSupport.ResolveLevel(document, request.LevelId ?? 0, "levelId");
                count = 1;
                summary = "Create 1 area plan.";
                break;
            case AreaOperations.CreateArea:
                _ = ValidateCreateArea(document, request);
                count = 1;
                summary = "Create 1 area.";
                break;
            case AreaOperations.CreateBoundary:
                count = BuildLines(document, request).Lines.Count;
                summary = string.Format(CultureInfo.InvariantCulture, "Draw {0} area boundary line(s).", count);
                break;
            case AreaOperations.Tag:
                count = TagTargets(document, request).ToTag.Count;
                summary = string.Format(CultureInfo.InvariantCulture, "Tag {0} area(s).", count);
                break;
            case AreaOperations.SetComputation:
                CheckComputation(request);
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Change the area and volume computation settings.");
            default:
                throw UnknownOperation();
        }

        return new WritePlan(count, 0, 0, DeletedElementKinds.None, summary);
    }

    /// <inheritdoc />
    protected override ManageAreasResult Apply(WriteContext<ManageAreasRequest> context)
    {
        Document document = context.Document.Document;
        ManageAreasRequest request = context.Request;
        switch (request.Operation)
        {
            case AreaOperations.CreateAreaPlan:
                return CreateAreaPlan(context, document, request);
            case AreaOperations.CreateArea:
                return CreateArea(context, document, request);
            case AreaOperations.CreateBoundary:
                return CreateBoundary(context, document, request);
            case AreaOperations.Tag:
                return Tag(context, document, request);
            case AreaOperations.SetComputation:
                return SetComputation(context, document, request);
            default:
                throw UnknownOperation();
        }
    }

    private static BimproxyException UnknownOperation() => new(
        ErrorCodes.InvalidArguments,
        "'operation' must be 'create_area_plan', 'create_area', 'create_boundary', 'tag' or 'set_computation'.",
        "Pass one of the five operations.");

    private static void CheckComputation(ManageAreasRequest request)
    {
        if (request.ComputeVolumes is null && request.RoomBoundary is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "set_computation changes nothing.", "Pass 'computeVolumes' or 'roomBoundary'.");
        }

        if (request.RoomBoundary is not null && AreaSupport.ParseBoundary(request.RoomBoundary) is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'roomBoundary'.", "Use finish, center, coreCenter or coreBoundary.");
        }
    }

    private ManageAreasResult SetComputation(WriteContext<ManageAreasRequest> context, Document document, ManageAreasRequest request)
    {
        CheckComputation(request);
        ProjectInfo info = document.ProjectInformation
            ?? throw new BimproxyException(ErrorCodes.WrongDocumentKind, "The document has no project information.", "Use a project document.");
        context.EnsureEditable(info);
        AreaComputationInfo before = AreaSupport.ReadComputation(document);
        context.RecordUndoOperation(DocumentSettingsSupport.CaptureAreaVolume(document, info));
        context.Transaction("BIMproxy: area and volume computation", () =>
        {
            AreaVolumeSettings settings = AreaVolumeSettings.GetAreaVolumeSettings(document);
            if (request.ComputeVolumes is { } compute)
            {
                settings.ComputeVolumes = compute;
            }

            if (AreaSupport.ParseBoundary(request.RoomBoundary) is { } boundary)
            {
                settings.SetSpatialElementBoundaryLocation(boundary, SpatialElementType.Room);
            }
        });
        AreaComputationInfo after = AreaSupport.ReadComputation(document);
        context.RecordChange(info.Id, "areaVolume", Text(before), Text(after));
        context.RecordModified(info);
        return new ManageAreasResult(request.Operation, null, [], [], after);
    }

    private ParameterData Text(AreaComputationInfo state) =>
        ParameterData.FromText(_text.Create(string.Format(CultureInfo.InvariantCulture, "volumes {0}, rooms {1}", state.ComputeVolumes, state.RoomBoundary), DataClass.Technical));

    private static AreaScheme ResolveScheme(Document document, ManageAreasRequest request)
    {
        if ((request.AreaSchemeId is null) == string.IsNullOrWhiteSpace(request.AreaSchemeName))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass either 'areaSchemeId' or 'areaSchemeName'.", "Call list_areas to see the area schemes.");
        }

        using var collector = new FilteredElementCollector(document);
        List<AreaScheme> schemes = collector.OfClass(typeof(AreaScheme)).Cast<AreaScheme>().ToList();
        AreaScheme? found = request.AreaSchemeId is { } id
            ? schemes.FirstOrDefault(s => RevitElements.ToInt64(s.Id) == id)
            : schemes.FirstOrDefault(s => string.Equals(s.Name, request.AreaSchemeName!.Trim(), StringComparison.OrdinalIgnoreCase));
        return found ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "No area scheme matches.", "Call list_areas to see the area schemes of this document.");
    }

    private static (ViewPlan View, XYZ Point) ValidateCreateArea(Document document, ManageAreasRequest request)
    {
        ViewPlan view = AreaSupport.RequireAreaPlan(document, request.ViewId);
        if (request.Point is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'point' is required.", "Pass a point [x, y] inside a region closed by area boundary lines.");
        }

        SpatialSupport.CheckLength(request.Name, "name");
        SpatialSupport.CheckLength(request.Number, "number");
        return (view, SpatialSupport.ToInternal(document, request.Point, view.GenLevel?.Elevation ?? 0));
    }

    private static (ViewPlan View, Level Level, List<Line> Lines) BuildLines(Document document, ManageAreasRequest request)
    {
        ViewPlan view = AreaSupport.RequireAreaPlan(document, request.ViewId);
        Level level = view.GenLevel ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The area plan has no level.", "Use another area plan.");
        IReadOnlyList<IReadOnlyList<double>>? points = request.Points?.Select(p => (IReadOnlyList<double>)[p.X, p.Y]).ToList();

        double minSegmentMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        IReadOnlyList<WallSegment2D> segments = WallPathBuilder.BuildSegments(points, request.Closed ?? false, minSegmentMetres);

        List<Line> lines;
        try
        {
            lines = segments.Select(s => Line.CreateBound(
                SpatialSupport.ToInternal(document, new PlanPoint(s.StartX, s.StartY), level.Elevation),
                SpatialSupport.ToInternal(document, new PlanPoint(s.EndX, s.EndY), level.Elevation))).ToList();
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused a boundary segment (too short or degenerate): " + RevitMessage.Of(ex),
                "Use points at least a few centimetres apart.",
                ex);
        }

        return (view, level, lines);
    }

    private static (ViewPlan View, List<Area> ToTag) TagTargets(Document document, ManageAreasRequest request)
    {
        ViewPlan view = AreaSupport.RequireAreaPlan(document, request.ViewId);
        if (request.AreaIds is not { Count: > 0 and <= MaxTags } ids)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'areaIds' must hold 1 to 200 area ids.", "Call list_areas to find area ids.");
        }

        List<Area> areas = ids.Distinct().Select(id => document.GetElement(new ElementId(id)) as Area
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "An id in 'areaIds' is not an area.", "Call list_areas to find area ids.",
                ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))))).ToList();
        long? viewScheme = view.AreaScheme is { } vs ? RevitElements.ToInt64(vs.Id) : null;
        long? viewLevel = view.GenLevel is { } vl ? RevitElements.ToInt64(vl.Id) : null;
        foreach (Area area in areas)
        {
            long? areaScheme = area.AreaScheme is { } s ? RevitElements.ToInt64(s.Id) : null;
            if (areaScheme != viewScheme || SpatialSupport.LevelIdOf(area) != viewLevel)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An area does not belong to the area scheme or the level of this area plan, it cannot be tagged in it.",
                    "Use the area plan of the area's scheme and level (list_areas gives 'areaSchemeId' and 'levelId' of areas and plans).",
                    ErrorDetails.Technical(("areaId", RevitElements.ToInt64(area.Id).ToString(CultureInfo.InvariantCulture))));
            }
        }

        HashSet<long> tagged = AnnotationSupport.TaggedInView(document, view);
        return (view, areas.Where(a => a.Area > 0 && a.Location is LocationPoint && !tagged.Contains(RevitElements.ToInt64(a.Id))).ToList());
    }

    private static ManageAreasResult CreateAreaPlan(WriteContext<ManageAreasRequest> context, Document document, ManageAreasRequest request)
    {
        AreaScheme scheme = ResolveScheme(document, request);
        Level level = WallSupport.ResolveLevel(document, request.LevelId ?? 0, "levelId");
        ViewPlan view = context.Transaction("BIMproxy: create area plan", () =>
        {
            try
            {
                return ViewPlan.CreateAreaPlan(document, scheme.Id, level.Id);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to create the area plan: " + RevitMessage.Of(ex),
                    "Check the area scheme and the level with list_areas and list_levels.");
            }
        });
        context.RecordCreated(view);
        ElementRef reference = RevitElements.ToRef(view);
        return new ManageAreasResult(request.Operation, reference, [reference], []);
    }

    private ManageAreasResult CreateArea(WriteContext<ManageAreasRequest> context, Document document, ManageAreasRequest request)
    {
        (ViewPlan view, XYZ point) = ValidateCreateArea(document, request);
        string? name = SpatialSupport.Trimmed(request.Name);
        string? number = SpatialSupport.Trimmed(request.Number);
        Area area = context.Transaction("BIMproxy: create area", () =>
        {
            Area created = document.Create.NewArea(view, new UV(point.X, point.Y))
                ?? throw NotEnclosed();
            document.Regenerate();
            if (created.Area <= 0)
            {
                throw NotEnclosed();
            }

            if (name is not null)
            {
                _ = created.get_Parameter(BuiltInParameter.ROOM_NAME)?.Set(name);
            }

            if (number is not null)
            {
                _ = created.get_Parameter(BuiltInParameter.ROOM_NUMBER)?.Set(number);
            }

            return created;
        });
        context.RecordCreated(area);
        return new ManageAreasResult(request.Operation, RevitElements.ToRef(view), [RevitElements.ToRef(area)], [AreaSupport.ToInfo(area, _text)]);
    }

    private static BimproxyException NotEnclosed() => new(
        ErrorCodes.InvalidArguments,
        "The point is not inside a region closed by area boundary lines.",
        "Draw the boundary with manage_areas 'create_boundary' first, then pick a point inside.");

    private static ManageAreasResult CreateBoundary(WriteContext<ManageAreasRequest> context, Document document, ManageAreasRequest request)
    {
        (ViewPlan view, Level level, List<Line> lines) = BuildLines(document, request);
        (SketchPlane plane, List<Element> created) = context.Transaction("BIMproxy: create area boundary", () =>
        {
            SketchPlane sketchPlane = SketchPlane.Create(document, level.Id);
            try
            {
                return (sketchPlane, lines.Select(line => (Element)document.Create.NewAreaBoundaryLine(sketchPlane, line, view)).ToList());
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to draw an area boundary line: " + RevitMessage.Of(ex),
                    "Check that the points are in the area plan and that the lines do not overlap or cross an existing boundary.",
                    ex);
            }
        });
        foreach (Element line in created)
        {
            context.RecordCreated(line);
        }

        // The sketch plane is created with the lines: undo deletes it too, so nothing is left behind.
        context.RecordCreated(plane);

        return new ManageAreasResult(request.Operation, RevitElements.ToRef(view), created.Select(RevitElements.ToRef).ToList(), []);
    }

    private static ManageAreasResult Tag(WriteContext<ManageAreasRequest> context, Document document, ManageAreasRequest request)
    {
        (ViewPlan view, List<Area> toTag) = TagTargets(document, request);
        List<Element> tags = toTag.Count == 0 ? [] : context.Transaction("BIMproxy: tag areas", () =>
        {
            var created = new List<Element>(toTag.Count);
            foreach (Area area in toTag)
            {
                var at = (LocationPoint)area.Location;

                try
                {
                    created.Add(document.Create.NewAreaTag(view, area, new UV(at.Point.X, at.Point.Y)));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused to tag the area " + RevitElements.ToInt64(area.Id).ToString(CultureInfo.InvariantCulture) + ": " + RevitMessage.Of(ex),
                        "Check that the area is placed and belongs to the area scheme and the level of the area plan.",
                        ex);
                }
            }

            return created;
        });
        foreach (Element tag in tags)
        {
            context.RecordCreated(tag);
        }

        return new ManageAreasResult(request.Operation, RevitElements.ToRef(view), tags.Select(RevitElements.ToRef).ToList(), []);
    }
}
