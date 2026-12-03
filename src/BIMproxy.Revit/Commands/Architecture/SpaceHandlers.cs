// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Commands.Annotation;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Shared builders of the space tools.</summary>
internal static class SpaceSupport
{
    /// <summary>Builds the description of a space.</summary>
    public static SpaceInfo ToInfo(Space space, ModelTextFactory text)
    {
        // Space.Room: since Revit 2008.
        Autodesk.Revit.DB.Architecture.Room? room = space.Area > 0 ? space.Room : null;
        return new SpaceInfo(
            RevitElements.ToRef(space),
            SpatialSupport.NameText(text, space),
            SpatialSupport.NumberText(text, space),
            SpatialSupport.LevelIdOf(space),
            SpatialSupport.SquareMetres(space.Area),
            space.Volume > 0 ? SpatialSupport.CubicMetres(space.Volume) : null,
            room is null ? null : RevitElements.ToRef(room),
            room is null ? null : SpatialSupport.NameText(text, room),
            room is null ? null : SpatialSupport.NumberText(text, room));
    }

    /// <summary>Returns the space with this id, or refuses.</summary>
    public static Space Require(Document document, long id, string parameterName) =>
        id > 0 && document.GetElement(new ElementId(id)) is Space space
            ? space
            : throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + parameterName + "' holds an id that is not a space.",
                "Call list_spaces to find space ids.",
                ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
}

/// <summary>Handler for <c>list_spaces</c> (mep, Read): MEP spaces with their room.</summary>
public sealed class ListSpacesHandler : RevitToolHandler<ListSpacesRequest, Page<SpaceInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListSpacesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SpatialTools.ListSpaces;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListSpacesRequest> RequestTypeInfo => ContractsJsonContext.Default.ListSpacesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<SpaceInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageSpaceInfo;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override Page<SpaceInfo> Execute(ToolCall<ListSpacesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        ListSpacesRequest request = toolCall.Request;

        List<Space> spaces;
        using (var collector = new FilteredElementCollector(document))
        {
            spaces = collector.OfCategory(BuiltInCategory.OST_MEPSpaces).WhereElementIsNotElementType().OfType<Space>()
                .Where(s => request.LevelId is not { } levelId || SpatialSupport.LevelIdOf(s) == levelId)
                .OrderBy(s => SpatialSupport.NumberOf(s), StringComparer.Ordinal).ThenBy(s => RevitElements.ToInt64(s.Id))
                .ToList();
        }

        return Paginator.Paginate(spaces, window, s => SpaceSupport.ToInfo(s, _text));
    }
}

/// <summary>Handler for <c>manage_spaces</c> (mep, Write): create, set and tag MEP spaces.</summary>
public sealed class ManageSpacesHandler : RevitWriteHandler<ManageSpacesRequest, ManageSpacesResult>
{
    private const int MaxSpaces = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public ManageSpacesHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SpatialTools.ManageSpaces;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageSpacesRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageSpacesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageSpacesResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageSpacesResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageSpacesRequest> context)
    {
        ManageSpacesRequest request = context.Request;
        Document document = context.Document.Document;
        switch (request.Operation)
        {
            case SpaceOperations.Create:
                (Level level, Phase phase, XYZ? point, _) = ValidateCreate(document, request);
                int free = point is null
                    ? SpatialSupport.CountCircuits(document, level, phase, freeOnly: false)
                    : 1;
                return new WritePlan(free, 0, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Create up to {0} space(s).", free));
            case SpaceOperations.Set:
                int changing = ValidateSet(document, request).Count;
                return new WritePlan(0, changing, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Set the name or number of {0} space(s).", changing));
            case SpaceOperations.Tag:
                int toTag = TagTargets(document, request).ToTag.Count;
                return new WritePlan(toTag, 0, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Tag {0} space(s).", toTag));
            default:
                throw UnknownOperation();
        }
    }

    /// <inheritdoc />
    protected override ManageSpacesResult Apply(WriteContext<ManageSpacesRequest> context)
    {
        Document document = context.Document.Document;
        ManageSpacesRequest request = context.Request;
        switch (request.Operation)
        {
            case SpaceOperations.Create:
                return Create(context, document, request);
            case SpaceOperations.Set:
                return Set(context, document, request);
            case SpaceOperations.Tag:
                return Tag(context, document, request);
            default:
                throw UnknownOperation();
        }
    }

    private static BimproxyException UnknownOperation() => new(
        ErrorCodes.InvalidArguments,
        "'operation' must be 'create', 'set' or 'tag'.",
        "Pass one of the three operations.");

    private static BimproxyException Refused(string detail) => new(
        ErrorCodes.InvalidArguments,
        "Revit refused to create the space" + (detail.Length == 0 ? "." : ": " + detail),
        "Spaces need a project with MEP capabilities (a mechanical or systems template) and a point in a closed area of the level.");

    private static (Level Level, Phase Phase, XYZ? Point, bool All) ValidateCreate(Document document, ManageSpacesRequest request)
    {
        Level level = WallSupport.ResolveLevel(document, request.LevelId ?? 0, "levelId");
        Phase phase = SpatialSupport.ResolvePhase(document, request.PhaseId, level);
        bool all = request.AllClosedAreas ?? false;
        if (all == (request.Point is not null))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Pass either 'point' or 'allClosedAreas': true.",
                "For example {\"operation\": \"create\", \"levelId\": 123, \"point\": [5, 3]}.");
        }

        SpatialSupport.CheckLength(request.Name, "name");
        SpatialSupport.CheckLength(request.Number, "number");
        if (all && (request.Name is not null || request.Number is not null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' and 'number' apply to one space ('point') only.", "Create the spaces, then use the 'set' operation.");
        }

        if (SpatialSupport.Trimmed(request.Number) is { } number)
        {
            CheckNumberFree(document, number, null);
        }

        XYZ? point = request.Point is null ? null : SpatialSupport.ToInternal(document, request.Point, level.Elevation);
        return (level, phase, point, all);
    }

    private static void CheckNumberFree(Document document, string number, ElementId? except)
    {
        using var collector = new FilteredElementCollector(document);
        if (collector.OfCategory(BuiltInCategory.OST_MEPSpaces).WhereElementIsNotElementType().OfType<Space>()
            .Any(s => s.Id != except && string.Equals(SpatialSupport.NumberOf(s), number, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A space already has this number.", "Choose another number, or omit 'number'.");
        }
    }

    private static List<Space> ValidateSet(Document document, ManageSpacesRequest request)
    {
        List<Space> spaces = SpaceTargets(document, request);
        string? name = SpatialSupport.Trimmed(request.Name);
        string? number = SpatialSupport.Trimmed(request.Number);
        if (name is null && number is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass 'name' and/or 'number'.", "For example {\"operation\": \"set\", \"spaceIds\": [123], \"name\": \"Office\"}.");
        }

        SpatialSupport.CheckLength(request.Name, "name");
        SpatialSupport.CheckLength(request.Number, "number");
        if (number is not null)
        {
            if (spaces.Count != 1)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A number can be set on one space only.", "Pass one id in 'spaceIds', or set only the name.");
            }

            CheckNumberFree(document, number, spaces[0].Id);
        }

        return spaces;
    }

    private static List<Space> SpaceTargets(Document document, ManageSpacesRequest request)
    {
        if (request.SpaceIds is not { Count: > 0 and <= MaxSpaces } ids)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'spaceIds' must hold 1 to 200 space ids.", "Call list_spaces to find space ids.");
        }

        return ids.Distinct().Select(id => SpaceSupport.Require(document, id, "spaceIds")).ToList();
    }

    private static (View View, List<Space> ToTag) TagTargets(Document document, ManageSpacesRequest request)
    {
        if (request.ViewId is not { } viewId)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is required to tag.", "Pass a floor plan from list_views.");
        }

        View view = AnnotationSupport.ResolveTaggableView(document, viewId);
        if (view is not ViewPlan)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Spaces are tagged in plan views.", "Pass a floor plan from list_views.");
        }

        var tagged = new HashSet<long>();
        using (var collector = new FilteredElementCollector(document, view.Id))
        {
            foreach (SpaceTag tag in collector.OfClass(typeof(SpaceTag)).Cast<SpaceTag>())
            {
                if (tag.Space is { } tagged1)
                {
                    _ = tagged.Add(RevitElements.ToInt64(tagged1.Id));
                }
            }
        }

        List<Space> spaces = SpaceTargets(document, request);
        long? viewLevel = (view as ViewPlan)?.GenLevel is { } generated ? RevitElements.ToInt64(generated.Id) : null;
        foreach (Space space in spaces)
        {
            if (SpatialSupport.LevelIdOf(space) != viewLevel)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A space is not on the level of this plan view, it cannot be tagged in it.",
                    "Pass the floor plan of the level of the space (list_views, list_spaces gives 'levelId').",
                    ErrorDetails.Technical(("spaceId", RevitElements.ToInt64(space.Id).ToString(CultureInfo.InvariantCulture))));
            }
        }

        return (view, spaces.Where(s => s.Area > 0 && s.Location is LocationPoint && !tagged.Contains(RevitElements.ToInt64(s.Id))).ToList());
    }

    private ManageSpacesResult Create(WriteContext<ManageSpacesRequest> context, Document document, ManageSpacesRequest request)
    {
        (Level level, Phase phase, XYZ? point, _) = ValidateCreate(document, request);
        string? name = SpatialSupport.Trimmed(request.Name);
        string? number = SpatialSupport.Trimmed(request.Number);
        ViewPlan? plan = point is null ? FindFloorPlan(document, level) : null;
        List<Space> created = context.Transaction("BIMproxy: create spaces", () =>
        {
            var spaces = new List<Space>();
            try
            {
                if (point is null)
                {
                    // Creation.Document.NewSpaces2(Level, Phase, View): since Revit 2013.
                    ICollection<ElementId>? ids = document.Create.NewSpaces2(level, phase, plan);
                    spaces.AddRange((ids ?? []).Select(id => document.GetElement(id)).OfType<Space>());
                }
                else
                {
                    // Creation.Document.NewSpace(Level, Phase, UV): since Revit 2013.
                    Space space = document.Create.NewSpace(level, phase, new UV(point.X, point.Y)) ?? throw Refused(string.Empty);
                    spaces.Add(space);
                }
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.InvalidOperationException or Autodesk.Revit.Exceptions.ArgumentException)
            {
                throw Refused(RevitMessage.Of(ex));
            }

            document.Regenerate();
            foreach (Space space in spaces)
            {
                if (name is not null)
                {
                    _ = space.get_Parameter(BuiltInParameter.ROOM_NAME)?.Set(name);
                }

                if (number is not null)
                {
                    _ = space.get_Parameter(BuiltInParameter.ROOM_NUMBER)?.Set(number);
                }
            }

            return spaces;
        });

        foreach (Space space in created)
        {
            context.RecordCreated(space);
        }

        return new ManageSpacesResult(request.Operation, created.Select(s => SpaceSupport.ToInfo(s, _text)).ToList(), []);
    }

    private static ViewPlan FindFloorPlan(Document document, Level level)
    {
        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                   .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel?.Id == level.Id)
                   .OrderBy(v => RevitElements.ToInt64(v.Id))
                   .FirstOrDefault()
               ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The level has no floor plan.", "Create a floor plan for the level, or create the spaces one by one with 'point'.");
    }

    private ManageSpacesResult Set(WriteContext<ManageSpacesRequest> context, Document document, ManageSpacesRequest request)
    {
        List<Space> spaces = ValidateSet(document, request);
        string? name = SpatialSupport.Trimmed(request.Name);
        string? number = SpatialSupport.Trimmed(request.Number);
        List<Space> changed = context.Transaction("BIMproxy: set spaces", () =>
        {
            var done = new List<Space>();
            foreach (Space space in spaces)
            {
                bool any = false;
                if (name is not null)
                {
                    any |= SpatialSupport.SetText(context, space, BuiltInParameter.ROOM_NAME, name);
                }

                if (number is not null)
                {
                    any |= SpatialSupport.SetText(context, space, BuiltInParameter.ROOM_NUMBER, number);
                }

                if (any)
                {
                    done.Add(space);
                }
            }

            return done;
        });

        foreach (Space space in changed)
        {
            context.RecordModified(space);
        }

        return new ManageSpacesResult(request.Operation, changed.Select(s => SpaceSupport.ToInfo(s, _text)).ToList(), []);
    }

    private static ManageSpacesResult Tag(WriteContext<ManageSpacesRequest> context, Document document, ManageSpacesRequest request)
    {
        (View view, List<Space> toTag) = TagTargets(document, request);
        List<Element> tags = toTag.Count == 0 ? [] : context.Transaction("BIMproxy: tag spaces", () =>
        {
            var created = new List<Element>(toTag.Count);
            foreach (Space space in toTag)
            {
                var at = (LocationPoint)space.Location;

                try
                {
                    // Creation.Document.NewSpaceTag: since Revit 2008.
                    created.Add(document.Create.NewSpaceTag(space, new UV(at.Point.X, at.Point.Y), view));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused to tag the space " + RevitElements.ToInt64(space.Id).ToString(CultureInfo.InvariantCulture) + ": " + RevitMessage.Of(ex),
                        "Check that the space is placed and on the level of the plan view.",
                        ex);
                }
            }

            return created;
        });
        foreach (Element tag in tags)
        {
            context.RecordCreated(tag);
        }

        return new ManageSpacesResult(request.Operation, [], tags.Select(RevitElements.ToRef).ToList());
    }
}
