// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>One validated operation of <c>manage_curtain_wall</c>.</summary>
/// <param name="Index">Zero-based index in the request</param>
/// <param name="Op">The operation</param>
/// <param name="Vertical">Direction of <c>set_layout</c> and <c>add_grid_lines</c></param>
/// <param name="Layout">Layout of <c>set_layout</c></param>
/// <param name="Positions">Positions of <c>add_grid_lines</c>, in metres</param>
/// <param name="Ids">Grid line or panel ids given; empty with <paramref name="All"/></param>
/// <param name="All">Every panel or grid line</param>
/// <param name="Type">Panel or mullion type of <c>set_panels</c> and <c>set_mullions</c></param>
internal sealed record CurtainStep(
    int Index,
    string Op,
    bool? Vertical,
    CurtainLayoutSpec? Layout,
    IReadOnlyList<double> Positions,
    IReadOnlyList<long> Ids,
    bool All,
    ElementType? Type);

/// <summary>What <c>manage_curtain_wall</c> will do, checked against the model and not applied.</summary>
/// <param name="Wall">The wall</param>
/// <param name="Steps">The operations</param>
/// <param name="Vertical">Vertical layout after the <c>set_layout</c> operations, or null when none sets it</param>
/// <param name="Horizontal">Horizontal layout after the <c>set_layout</c> operations, or null when none sets it</param>
/// <param name="CreateCount">Grid lines to add</param>
/// <param name="ModifyCount">Panels, mullions and wall types to change</param>
/// <param name="DeleteCount">Grid lines and mullions to remove</param>
/// <param name="RemovesElements">True when an operation removes grid lines or mullions</param>
internal sealed record CurtainPlan(
    CurtainWall Wall,
    IReadOnlyList<CurtainStep> Steps,
    CurtainLayoutSpec? Vertical,
    CurtainLayoutSpec? Horizontal,
    int CreateCount,
    int ModifyCount,
    int DeleteCount,
    bool RemovesElements);

/// <summary>Validates the operations of <c>manage_curtain_wall</c> against the model without changing it.</summary>
internal static class CurtainWallPlanner
{
    /// <summary>Plans the request, or throws the refusal of the first operation that cannot be done.</summary>
    public static CurtainPlan Plan(Document document, ManageCurtainWallRequest request)
    {
        if (request.Id <= 0 || document.GetElement(new ElementId(request.Id)) is not Wall element)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "No wall has this id.", "Pass the id of a curtain wall (query_elements, category OST_Walls).");
        }

        CurtainWall wall = CurtainWall.TryOpen(element)
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This wall is not a curtain wall.",
                "Pass a wall of a curtain wall type, for example one made by create_wall with a curtain wall type.");

        List<CurtainLine> lines = wall.ReadLines();
        var lineIds = new HashSet<long>(lines.Select(static l => l.Id));
        var positions = new Dictionary<bool, List<double>>
        {
            [true] = [.. lines.Where(static l => l.IsVertical).Select(static l => l.PositionMetres)],
            [false] = [.. lines.Where(static l => !l.IsVertical).Select(static l => l.PositionMetres)],
        };
        var layoutSet = new HashSet<bool>();
        var panelIds = new HashSet<long>(wall.Grid.GetPanelIds().Select(RevitElements.ToInt64));
        int addedLines = 0;

        WallType wallType = wall.Wall.WallType;
        CurtainLayoutSpec? vertical = null;
        CurtainLayoutSpec? horizontal = null;
        (Dictionary<long, List<Mullion>> ByLine, List<Mullion> OnNoLine)? mullionMap = null;
        int create = 0;
        int modify = 0;
        int delete = 0;
        bool removes = false;

        var steps = new List<CurtainStep>(request.Operations.Count);
        for (int i = 0; i < request.Operations.Count; i++)
        {
            CurtainOperation operation = request.Operations[i];
            string op = operation.Op;
            Check(i, operation);
            switch (op)
            {
                case CurtainOperations.SetLayout:
                    {
                        bool isVertical = Direction(i, op, operation);
                        if (CurtainLayoutSupport.Read(wallType, isVertical) is null)
                        {
                            throw Refuse(i, op, "this wall type has no grid layout to set.", "Use add_grid_lines, or pick a curtain wall type that exposes its grid layout.");
                        }

                        if (!CurtainGridMath.TryParseLayout(operation.Layout, operation.Value, out CurtainLayoutSpec spec, out string? error))
                        {
                            throw Refuse(i, op, error!, "Layouts: none; fixed_distance and maximum_spacing with metres; fixed_number with a whole number.");
                        }

                        if (isVertical)
                        {
                            vertical = spec;
                        }
                        else
                        {
                            horizontal = spec;
                        }

                        _ = layoutSet.Add(isVertical);
                        steps.Add(new CurtainStep(i, op, isVertical, spec, [], [], false, null));
                        modify++;
                        break;
                    }

                case CurtainOperations.AddGridLines:
                    {
                        bool isVertical = Direction(i, op, operation);
                        double extent = isVertical ? wall.LengthMetres : wall.HeightMetres;
                        IReadOnlyList<double> requested = operation.Positions ?? Spaced(i, op, operation.Spacing!.Value, extent);

                        // A layout set earlier in the request moves the automatic lines: they cannot be predicted here.
                        IReadOnlyCollection<double> existing = layoutSet.Contains(isVertical) ? [] : positions[isVertical];
                        if (CurtainGridMath.FirstPositionIssue(existing, requested, extent) is { } issue)
                        {
                            throw Refuse(
                                i,
                                op,
                                PositionMessage(issue, requested[issue.Index], extent),
                                "Positions are metres from the start of the wall along its curve (vertical) or from its base (horizontal), strictly inside the wall and not on a line: see get_curtain_grid.");
                        }

                        positions[isVertical].AddRange(requested);
                        addedLines += requested.Count;
                        create += requested.Count;
                        steps.Add(new CurtainStep(i, op, isVertical, null, requested, [], false, null));
                        break;
                    }

                case CurtainOperations.RemoveGridLines:
                    {
                        IReadOnlyList<long> ids = KnownLines(i, op, operation.LineIds!, lineIds);
                        foreach (long id in ids)
                        {
                            _ = lineIds.Remove(id);
                        }

                        delete += ids.Count;
                        removes = true;
                        steps.Add(new CurtainStep(i, op, null, null, [], ids, false, null));
                        break;
                    }

                case CurtainOperations.SetPanels:
                    {
                        ElementType type = ResolveType(document, i, op, operation.TypeId, panel: true);
                        IReadOnlyList<long> ids = Ids(i, op, operation.PanelIds, operation.All, "panelIds");
                        if (ids.Cast<long?>().FirstOrDefault(id => !panelIds.Contains(id!.Value)) is { } unknown)
                        {
                            throw Refuse(i, op, "element " + unknown.ToString(CultureInfo.InvariantCulture) + " is not a panel of this wall.", "Read the panel ids with get_curtain_grid.");
                        }

                        modify += ids.Count > 0 ? ids.Count : panelIds.Count;
                        steps.Add(new CurtainStep(i, op, null, null, [], ids, operation.All == true, type));
                        break;
                    }

                case CurtainOperations.SetMullions:
                case CurtainOperations.RemoveMullions:
                    {
                        bool set = op == CurtainOperations.SetMullions;
                        ElementType? type = set ? ResolveType(document, i, op, operation.TypeId, panel: false) : null;
                        IReadOnlyList<long> ids = Ids(i, op, operation.LineIds, operation.All, "lineIds");
                        if (ids.Count > 0)
                        {
                            _ = KnownLines(i, op, ids, lineIds);
                        }
                        else if (lineIds.Count == 0 && addedLines == 0 && vertical is not { Kind: not CurtainLayoutKind.None } && horizontal is not { Kind: not CurtainLayoutKind.None })
                        {
                            throw Refuse(i, op, "the wall has no grid line.", "Add lines with add_grid_lines or set_layout first.");
                        }

                        mullionMap ??= wall.MapMullions(lines);
                        int onLines = ids.Count > 0
                            ? ids.Sum(id => mullionMap.Value.ByLine.TryGetValue(id, out List<Mullion>? found) ? found.Count : 0)
                            : mullionMap.Value.ByLine.Values.Sum(static found => found.Count);
                        if (set)
                        {
                            modify += Math.Max(onLines, ids.Count > 0 ? ids.Count : lineIds.Count);
                        }
                        else
                        {
                            delete += onLines;
                            removes = true;
                        }

                        steps.Add(new CurtainStep(i, op, null, null, [], ids, operation.All == true, type));
                        break;
                    }

                default:
                    throw Refuse(i, op, "unknown operation.", "Operations: set_layout, add_grid_lines, remove_grid_lines, set_panels, set_mullions, remove_mullions.");
            }
        }

        return new CurtainPlan(wall, steps, vertical, horizontal, create, modify, delete, removes);
    }

    /// <summary>Builds the refusal of an operation.</summary>
    public static BimproxyException Refuse(int index, string op, string message, string hint) =>
        new(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): {2}", index, op, message),
            hint + " Nothing was changed.",
            ErrorDetails.Technical(("operationIndex", index.ToString(CultureInfo.InvariantCulture))));

    private static bool Direction(int index, string op, CurtainOperation operation) => operation.Direction switch
    {
        CurtainDirections.Vertical => true,
        CurtainDirections.Horizontal => false,
        _ => throw Refuse(index, op, "'direction' must be 'vertical' or 'horizontal'.", "Vertical lines are placed from the start of the wall, horizontal ones from its base."),
    };

    // Each operation takes its own arguments: a stray one is a mistake worth telling.
    private static void Check(int index, CurtainOperation operation)
    {
        string op = operation.Op;
        bool setLayout = op == CurtainOperations.SetLayout;
        bool add = op == CurtainOperations.AddGridLines;
        bool lineOp = op is CurtainOperations.RemoveGridLines or CurtainOperations.SetMullions or CurtainOperations.RemoveMullions;
        bool panels = op == CurtainOperations.SetPanels;
        bool typed = panels || op == CurtainOperations.SetMullions;
        bool all = panels || op is CurtainOperations.SetMullions or CurtainOperations.RemoveMullions;

        var stray = new List<string>();
        if (operation.Direction is not null && !(setLayout || add))
        {
            stray.Add("direction");
        }

        if ((operation.Layout is not null || operation.Value is not null) && !setLayout)
        {
            stray.Add(operation.Layout is not null ? "layout" : "value");
        }

        if (operation.Positions is not null && !add)
        {
            stray.Add("positions");
        }

        if (operation.Spacing is not null && !add)
        {
            stray.Add("spacing");
        }

        if (operation.LineIds is not null && !lineOp)
        {
            stray.Add("lineIds");
        }

        if (operation.PanelIds is not null && !panels)
        {
            stray.Add("panelIds");
        }

        if (operation.All is not null && !all)
        {
            stray.Add("all");
        }

        if (operation.TypeId is not null && !typed)
        {
            stray.Add("typeId");
        }

        if (stray.Count > 0)
        {
            throw Refuse(index, op, "'" + stray[0] + "' does not apply to this operation.", "See the arguments of each operation in the tool description.");
        }

        if (add && (operation.Positions is { Count: > 0 }) == (operation.Spacing is not null))
        {
            throw Refuse(index, op, "give either 'positions' or 'spacing'.", "Positions: 1 to 100 metres. Spacing: a line every that many metres.");
        }

        if (op == CurtainOperations.RemoveGridLines && operation.LineIds is not { Count: > 0 })
        {
            throw Refuse(index, op, "'lineIds' is required.", "Read the grid line ids with get_curtain_grid.");
        }
    }

    private static IReadOnlyList<double> Spaced(int index, string op, double spacing, double extent) =>
        CurtainGridMath.SpacedPositions(spacing, extent) switch
        {
            null => throw Refuse(
                index,
                op,
                string.Format(CultureInfo.InvariantCulture, "'spacing' must be 0.01 to 100 m and give at most {0} lines.", CurtainGridMath.MaxDivisions),
                "Use a larger spacing, or several operations with positions."),
            { Count: 0 } => throw Refuse(
                index,
                op,
                string.Format(CultureInfo.InvariantCulture, "a spacing of {0} m gives no line inside the wall (0 to {1:0.###} m).", spacing, extent),
                "Use a spacing smaller than the wall."),
            { } positions => positions,
        };

    private static IReadOnlyList<long> Ids(int index, string op, IReadOnlyList<long>? given, bool? all, string name)
    {
        bool hasIds = given is { Count: > 0 };
        if (hasIds == (all == true))
        {
            throw Refuse(index, op, "give either '" + name + "' or 'all': true.", "Read the ids with get_curtain_grid.");
        }

        return given ?? [];
    }

    private static IReadOnlyList<long> KnownLines(int index, string op, IReadOnlyList<long> ids, HashSet<long> lineIds)
    {
        return ids.Cast<long?>().FirstOrDefault(id => !lineIds.Contains(id!.Value)) is { } unknown
            ? throw Refuse(index, op, "element " + unknown.ToString(CultureInfo.InvariantCulture) + " is not a grid line of this wall.", "Read the grid line ids with get_curtain_grid.")
            : ids;
    }

    private static ElementType ResolveType(Document document, int index, string op, long? typeId, bool panel)
    {
        if (typeId is not { } id)
        {
            throw Refuse(index, op, "'typeId' is required.", panel ? "Use list_types with category OST_CurtainWallPanels, or a basic wall type." : "Use list_types with category OST_CurtainWallMullions.");
        }

        ElementType? type = id > 0 ? document.GetElement(new ElementId(id)) as ElementType : null;
        bool accepted = panel ? type is PanelType || type is WallType { Kind: WallKind.Basic } : type is MullionType;
        return accepted && type is not null
            ? type
            : throw Refuse(
                index,
                op,
                panel ? "'typeId' is not a panel type or a basic wall type." : "'typeId' is not a mullion type.",
                panel ? "Use list_types with category OST_CurtainWallPanels, or a basic wall type." : "Use list_types with category OST_CurtainWallMullions.");
    }

    private static string PositionMessage(CurtainPositionIssue issue, double value, double extent) => issue.Problem switch
    {
        CurtainPositionProblem.OnExistingLine => string.Format(CultureInfo.InvariantCulture, "position {0} m is on an existing grid line.", value),
        CurtainPositionProblem.Duplicate => string.Format(CultureInfo.InvariantCulture, "position {0} m is given twice.", value),
        _ => string.Format(CultureInfo.InvariantCulture, "position {0} m is not inside the wall (0 to {1:0.###} m).", value, extent),
    };
}
