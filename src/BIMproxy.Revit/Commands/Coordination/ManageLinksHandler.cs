// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Core.Content;
using BIMproxy.Core.Coordination;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Coordination;

/// <summary><c>manage_links</c> (coordination, Write)</summary>
public sealed partial class ManageLinksHandler : RevitWriteHandler<ManageLinksRequest, ManageLinksResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageLinksHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CoordinationTools.ManageLinks;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageLinksRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageLinksRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageLinksResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageLinksResult;

    /// <inheritdoc />
    protected override bool UsesTransactionGroup(WriteContext<ManageLinksRequest> context)
    {
        ManageLinksPlan plan = CoordinationRules.CheckManageLinks(context.Request);

        // Opening the IFC as a document needs no open transaction: only the link itself is a transaction.
        return !plan.RunsOutsideTransactionGroup && (context.IsDryRun || plan.Operation != ManageLinkOperations.LinkIfc);
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageLinksRequest> context, WriteChangeSnapshot changes)
    {
        if (context.IsDryRun)
        {
            return UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun);
        }

        return CoordinationRules.CheckManageLinks(context.Request).Operation switch
        {
            ManageLinkOperations.Reload or ManageLinkOperations.ReloadFrom or ManageLinkOperations.Unload =>
                UndoAvailability.Unavailable("Revit clears its undo list when a link is reloaded or unloaded: load or unload the link again"),
            ManageLinkOperations.Remove => UndoAvailability.Unavailable("a removed link is restored with Ctrl+Z in Revit, or by linking the file again"),
            ManageLinkOperations.LinkIfc => UndoAvailability.Unavailable("a cache file was written next to the IFC: undo never changes files; remove the link with manage_links"),
            _ => base.BuildUndoHook(context, changes),
        };
    }

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageLinksRequest> context)
    {
        Prepared prepared = Prepare(context);
        ManageLinksPlan args = prepared.Args;
        switch (args.Operation)
        {
            case ManageLinkOperations.LinkRevit:
                return new WritePlan(2, 0, 0, DeletedElementKinds.None, "Link a Revit model (a link type and one instance).");
            case ManageLinkOperations.LinkCad:
                return new WritePlan(2, 0, 0, DeletedElementKinds.None, "Link a CAD file.");
            case ManageLinkOperations.ImportCad:
                return new WritePlan(2, 0, 0, DeletedElementKinds.None, "Import a CAD file.");
            case ManageLinkOperations.LinkIfc:
                return new WritePlan(2, 0, 0, DeletedElementKinds.None, "Link an IFC file (a '.ifc.rvt' cache is written next to it).");
            case ManageLinkOperations.Import3d:
                return new WritePlan(2, 0, 0, DeletedElementKinds.None, "Import a 3D file.");
            case ManageLinkOperations.ImportImage:
                return new WritePlan(2, 0, 0, DeletedElementKinds.None, "Place an image or a PDF page in a view.");
            case ManageLinkOperations.LinkPointCloud:
                return new WritePlan(2, 0, 0, DeletedElementKinds.None, "Link a point cloud.");
            case ManageLinkOperations.Reload:
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Reload a Revit link.");
            case ManageLinkOperations.ReloadFrom:
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Reload a Revit link from another file.");
            case ManageLinkOperations.Unload:
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Unload a Revit link.", AlwaysConfirm: true);
            default:
                int deleted = prepared.Removed.Count + prepared.DependentCount;
                return new WritePlan(
                    0,
                    0,
                    deleted,
                    DeletedElementKinds.None,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Remove a link: delete {0} element(s), {1} of them dependent elements (such as types, views or tags that go with it).",
                        deleted,
                        prepared.DependentCount),
                    AlwaysConfirm: true);
        }
    }

    /// <inheritdoc />
    protected override ManageLinksResult Apply(WriteContext<ManageLinksRequest> context)
    {
        Prepared prepared = Prepare(context);
        ManageLinksPlan args = prepared.Args;
        if (context.IsDryRun)
        {
            return Preview(prepared);
        }

        return args.Operation switch
        {
            ManageLinkOperations.LinkRevit => LinkRevit(context, prepared),
            ManageLinkOperations.LinkCad or ManageLinkOperations.ImportCad => LinkCad(context, prepared),
            ManageLinkOperations.Import3d => Import3d(context, prepared),
            ManageLinkOperations.LinkIfc => LinkIfc(context, prepared),
            ManageLinkOperations.ImportImage => ImportImage(context, prepared),
            ManageLinkOperations.LinkPointCloud => LinkPointCloud(context, prepared),
            ManageLinkOperations.Reload => Reload(context, prepared, fromFile: false),
            ManageLinkOperations.ReloadFrom => Reload(context, prepared, fromFile: true),
            ManageLinkOperations.Unload => Unload(context, prepared),
            _ => Remove(context, prepared),
        };
    }

    private static string StatusOf(string operation) => operation switch
    {
        ManageLinkOperations.LinkRevit or ManageLinkOperations.LinkIfc or ManageLinkOperations.Reload or ManageLinkOperations.ReloadFrom => "loaded",
        ManageLinkOperations.LinkCad or ManageLinkOperations.LinkPointCloud => "linked",
        ManageLinkOperations.ImportCad or ManageLinkOperations.Import3d or ManageLinkOperations.ImportImage => "imported",
        ManageLinkOperations.Unload => "unloaded",
        _ => "removed",
    };

    private static void ThrowUnlessLoaded(LinkLoadResult result, IReadOnlyDictionary<string, Contracts.Model.ModelText>? details = null)
    {
        if (result.LoadResult == LinkLoadResultType.LinkLoaded)
        {
            return;
        }

        (string message, string hint) = result.LoadResult switch
        {
            LinkLoadResultType.LinkNotFound => ("Revit could not find the linked model.", "Check that the file still exists in the allowed folder."),
            LinkLoadResultType.LinkNotOpenable => ("Revit could not open the linked model.", "The file may be damaged or saved by a newer Revit version."),
            LinkLoadResultType.SameModelAsHost or LinkLoadResultType.SameCentralModelAsHost or LinkLoadResultType.LinkOpenAsHost =>
                ("A model cannot be linked into itself.", "Choose another file than the model that is open."),
            LinkLoadResultType.LinkExists => ("This model is already linked.", "Use list_links to find the link, or reload it."),
            _ => ("Revit could not load the linked model.", "Check the file in Revit, then retry."),
        };
        throw new BimproxyException(ErrorCodes.RevitFailure, message, hint, details);
    }

    private static BimproxyException Refused(Exception ex, string message, string hint, IReadOnlyDictionary<string, Contracts.Model.ModelText>? details = null) =>
        details is null
            ? new BimproxyException(ErrorCodes.RevitFailure, message, hint, ex)
            : new BimproxyException(ErrorCodes.RevitFailure, message, hint, details);

    private Dictionary<string, Contracts.Model.ModelText> PreviousFileDetails(string previousName) =>
        new Dictionary<string, Contracts.Model.ModelText>(StringComparer.Ordinal)
        {
            ["previousFile"] = _text.Create(previousName, DataClass.FilePath, Aliases.File),
        };

    private static ImportUnit ToImportUnit(string units) => units switch
    {
        "millimeters" => ImportUnit.Millimeter,
        "centimeters" => ImportUnit.Centimeter,
        "decimeters" => ImportUnit.Decimeter,
        "meters" => ImportUnit.Meter,
        "feet" => ImportUnit.Foot,
        "inches" => ImportUnit.Inch,
        _ => ImportUnit.Default,
    };

    private static ImportPlacement ToImportPlacement(string placement) => placement switch
    {
        LinkPlacements.Center => ImportPlacement.Centered,
        LinkPlacements.Shared => ImportPlacement.Shared,
        _ => ImportPlacement.Origin,
    };

    private static string FileName(string fullPath) => Path.GetFileName(fullPath);

    private ManageLinksResult Preview(Prepared prepared) =>
        new(
            prepared.Args.Operation,
            prepared.RevitType is null ? null : RevitElements.ToRef(prepared.RevitType),
            prepared.Target is { } target && target is not ElementType ? RevitElements.ToRef(target) : null,
            prepared.FullPath is null ? null : _text.Create(FileName(prepared.FullPath), DataClass.FilePath, Aliases.File),
            StatusOf(prepared.Args.Operation),
            prepared.Removed);

    private ManageLinksResult LinkRevit(WriteContext<ManageLinksRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        ElementRef? typeRef = null;
        ElementRef? instanceRef = null;
        context.Transaction("BIMproxy: link Revit model", () =>
        {
            ModelPath path = ModelPathUtils.ConvertUserVisiblePathToModelPath(prepared.FullPath!);
            LinkLoadResult load;
            try
            {
                load = RevitLinkType.Create(document, path, new RevitLinkOptions(false));
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "Revit refused to link this model.", "It may already be linked (see list_links), or the file is not a Revit project.");
            }

            ThrowUnlessLoaded(load);
            RevitLinkType? type = document.GetElement(load.ElementId) as RevitLinkType;
            if (type is null)
            {
                throw new BimproxyException(ErrorCodes.RevitFailure, "Revit created no link type.", "Check the file in Revit, then retry.");
            }

            context.RecordCreated(type);
            typeRef = RevitElements.ToRef(type);
            RevitLinkInstance instance = PlaceRevitLink(context, document, type, prepared.Args.Placement);
            instanceRef = RevitElements.ToRef(instance);
        });

        return new ManageLinksResult(
            prepared.Args.Operation,
            typeRef,
            instanceRef,
            _text.Create(FileName(prepared.FullPath!), DataClass.FilePath, Aliases.File),
            "loaded",
            []);
    }

    private static RevitLinkInstance PlaceRevitLink(WriteContext<ManageLinksRequest> context, Document document, RevitLinkType type, string placement)
    {
        RevitLinkInstance instance;
        try
        {
            instance = RevitLinkInstance.Create(
                document,
                type.Id,
                placement == LinkPlacements.Shared ? ImportPlacement.Shared : ImportPlacement.Origin);
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw Refused(
                ex,
                "Revit refused to place the link.",
                "Shared placement needs the host and the linked model to share a coordinate system: use 'origin' or acquire coordinates first.");
        }

        context.RecordCreated(instance);
        if (placement == LinkPlacements.ProjectBasePoint)
        {
            AlignProjectBasePoints(context, document, instance);
        }

        return instance;
    }

    private static void AlignProjectBasePoints(WriteContext<ManageLinksRequest> context, Document host, RevitLinkInstance instance)
    {
        Document? linked = instance.GetLinkDocument();
        if (linked is null)
        {
            context.Warn("link_not_aligned", "The linked model could not be read, so it stays placed origin to origin.");
            return;
        }

        XYZ delta = BasePoint.GetProjectBasePoint(host).Position - BasePoint.GetProjectBasePoint(linked).Position;
        if (delta.GetLength() > 1e-9)
        {
            ElementTransformUtils.MoveElement(host, instance.Id, delta);
        }
    }

    private ManageLinksResult LinkCad(WriteContext<ManageLinksRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        ManageLinksPlan args = prepared.Args;
        bool link = args.Operation == ManageLinkOperations.LinkCad;
        bool dgn = string.Equals(CoordinationRules.ExtensionOf(prepared.FullPath!), CoordinationRules.DgnExtension, StringComparison.Ordinal);
        BaseImportOptions options = dgn ? new DGNImportOptions() : new DWGImportOptions();
        ConfigureImport(options, args);

        ElementRef? typeRef = null;
        ElementRef? instanceRef = null;
        context.Transaction(link ? "BIMproxy: link CAD file" : "BIMproxy: import CAD file", () =>
        {
            ElementId id;
            bool done;
            try
            {
                if (options is DGNImportOptions dgnOptions)
                {
                    done = link
                        ? document.Link(prepared.FullPath!, dgnOptions, prepared.View, out id)
                        : document.Import(prepared.FullPath!, dgnOptions, prepared.View, out id);
                }
                else
                {
                    var dwgOptions = (DWGImportOptions)options;
                    done = link
                        ? document.Link(prepared.FullPath!, dwgOptions, prepared.View, out id)
                        : document.Import(prepared.FullPath!, dwgOptions, prepared.View, out id);
                }
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(
                    ex,
                    "Revit refused this CAD file.",
                    "Check that it is a valid .dwg, .dxf or .dgn, that the view suits the options, and that 'thisViewOnly' is not used in a 3D view.");
            }

            if (!done || document.GetElement(id) is not Element instance)
            {
                throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not bring in the CAD file.", "Check the file in Revit, then retry.");
            }

            context.RecordCreated(instance);
            instanceRef = RevitElements.ToRef(instance);
            if (document.GetElement(instance.GetTypeId()) is { } cadType)
            {
                context.RecordCreated(cadType);
                typeRef = RevitElements.ToRef(cadType);
            }
        });

        return new ManageLinksResult(
            args.Operation,
            typeRef,
            instanceRef,
            _text.Create(FileName(prepared.FullPath!), DataClass.FilePath, Aliases.File),
            StatusOf(args.Operation),
            []);
    }

    private ManageLinksResult Reload(WriteContext<ManageLinksRequest> context, Prepared prepared, bool fromFile)
    {
        RevitLinkType type = prepared.RevitType!;
        LinkLoadResult result;
        string previousName = StripDirectory(type.Name);
        try
        {
            // Revit refuses both while a transaction phase is open, so this handler runs with no transaction group.
            result = fromFile
                ? type.LoadFrom(ModelPathUtils.ConvertUserVisiblePathToModelPath(prepared.FullPath!), (WorksetConfiguration?)null)
                : type.Reload();
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw Refused(
                ex,
                "Revit refused to reload the link.",
                "The link may be nested, come from a scenario, or sit on a closed workset.",
                fromFile ? PreviousFileDetails(previousName) : null);
        }

        // After a failed LoadFrom the link may already point at the new file: tell which file it came from.
        ThrowUnlessLoaded(result, fromFile ? PreviousFileDetails(previousName) : null);
        context.RecordModified(type);
        context.Warn("undo_list_cleared", "Revit cleared its undo list: earlier steps cannot be undone with Ctrl+Z.");
        return new ManageLinksResult(
            prepared.Args.Operation,
            RevitElements.ToRef(type),
            null,
            _text.Create(StripDirectory(type.Name), DataClass.FilePath, Aliases.File),
            "loaded",
            []);
    }

    private ManageLinksResult Unload(WriteContext<ManageLinksRequest> context, Prepared prepared)
    {
        RevitLinkType type = prepared.RevitType!;
        if (type.GetLinkedFileStatus() != LinkedFileStatus.Loaded)
        {
            context.Warn("already_unloaded", "The link is not loaded: nothing changed.");
        }
        else
        {
            try
            {
                // A null callback never prompts and discards unsaved shared coordinate changes of the link.
                type.Unload(null);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(
                    ex,
                    "Revit refused to unload the link.",
                    "The link may be nested or come from a scenario.");
            }

            context.RecordModified(type);
            context.Warn("undo_list_cleared", "Revit cleared its undo list: earlier steps cannot be undone with Ctrl+Z.");
        }

        return new ManageLinksResult(
            prepared.Args.Operation,
            RevitElements.ToRef(type),
            null,
            _text.Create(StripDirectory(type.Name), DataClass.FilePath, Aliases.File),
            "unloaded",
            []);
    }

    private static ManageLinksResult Remove(WriteContext<ManageLinksRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        context.Transaction("BIMproxy: remove link", () =>
        {
            try
            {
                _ = document.Delete(prepared.Target!.Id);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "Revit refused to remove the link.", "Unpin the element, or check that nothing prevents its deletion.");
            }
        });

        context.Warn("not_undoable", "A removed link is restored with Ctrl+Z in Revit, or by linking the file again.");
        return new ManageLinksResult(prepared.Args.Operation, null, null, null, "removed", prepared.Removed);
    }

    private static string StripDirectory(string name)
    {
        int separator = name.LastIndexOfAny(['\\', '/']);
        return separator < 0 || separator == name.Length - 1 ? name : name.Substring(separator + 1);
    }

    private Prepared Prepare(WriteContext<ManageLinksRequest> context)
    {
        Document document = context.Document.Document;
        ManageLinksPlan args = CoordinationRules.CheckManageLinks(context.Request);
        string? fullPath = null;
        if (args.Folder is not null)
        {
            var folders = new AllowedFolders(Services.Settings.Current.EffectiveFiles);
            fullPath = ResolveFile(folders, args, context.Egress);
            if (args.Operation == ManageLinkOperations.ImportImage)
            {
                CoordinationRules.CheckPageFor(args, fullPath);
            }

            if (!File.Exists(fullPath))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The file does not exist in this folder.",
                    "Check the folder alias and the path: list the files with the tool of the folder, or ask the user.");
            }
        }

        RevitLinkType? revitType = null;
        Element? target = null;
        int dependents = 0;
        var removed = new List<ElementRef>();
        switch (args.Operation)
        {
            case ManageLinkOperations.Reload:
            case ManageLinkOperations.ReloadFrom:
            case ManageLinkOperations.Unload:
                if (context.IsInBatch)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "reload, reload_from and unload cannot run inside execute_batch: Revit refuses them while a transaction is open.",
                        "Call manage_links on its own for this operation, outside execute_batch.");
                }

                revitType = RequireRevitType(document, args.LinkTypeId!.Value);
                if (args.Operation == ManageLinkOperations.ReloadFrom)
                {
                    EnsureReadableRevitFile(fullPath!);
                }
                else if (args.Operation == ManageLinkOperations.Unload)
                {
                    EnsureLinkNotModified(document, revitType);
                }

                break;

            case ManageLinkOperations.Remove:
                target = args.LinkTypeId is { } typeId ? RequireLinkType(document, typeId) : RequireLinkInstance(document, args.InstanceId!.Value);
                removed.Add(RevitElements.ToRef(target));
                if (target is ElementType)
                {
                    removed.AddRange(InstancesOf(document, target.Id).Select(RevitElements.ToRef));
                }

                var known = new HashSet<long>(removed.Select(r => r.Id));
                dependents = target.GetDependentElements(null).Count(id => !known.Contains(RevitElements.ToInt64(id)));
                break;
        }

        View? view = null;
        if (args.Operation is ManageLinkOperations.LinkCad or ManageLinkOperations.ImportCad or ManageLinkOperations.Import3d)
        {
            view = GuideView(document, args);
        }
        else if (args.Operation == ManageLinkOperations.ImportImage)
        {
            view = ImageView(document, args);
        }

        return new Prepared(args, fullPath, revitType, target, view, removed, dependents);
    }

    private static void EnsureReadableRevitFile(string fullPath)
    {
        try
        {
            // It reads the file header only.
            using BasicFileInfo info = BasicFileInfo.Extract(fullPath);
            if (info.IsSavedInLaterVersion)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The file was saved by a newer version of Revit than the one running: it cannot be loaded as a link.",
                    "Choose a file saved by this Revit version or an older one. Nothing was changed.");
            }
        }
        catch (Exception ex) when (RevitRefusal.Is(ex) || ex is IOException)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit cannot read this file: it is not a valid Revit model, or it is corrupted or locked.",
                "Check the file with the user. Nothing was changed.");
        }
    }

    private static void EnsureLinkNotModified(Document document, RevitLinkType type)
    {
        if (type.GetLinkedFileStatus() != LinkedFileStatus.Loaded)
        {
            return;
        }

        foreach (Element element in InstancesOf(document, type.Id))
        {
            if (element is RevitLinkInstance instance && instance.GetLinkDocument() is { IsModified: true })
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The linked model has unsaved changes (for example shared coordinates): unloading would discard them.",
                    "Ask the user to save the linked model in Revit first. Nothing was changed.");
            }
        }
    }

    private string ResolveFile(AllowedFolders folders, ManageLinksPlan args, EgressFilter egress)
    {
        string? relative = args.Path;
        if (relative is null)
        {
            // No path given: the folder itself must hold exactly one file of the right type.
            string root = folders.Resolve(args.Folder, null, requireWrite: args.Operation == ManageLinkOperations.LinkIfc, egress);
            IReadOnlyList<string> extensions = CoordinationRules.ExtensionsOf(args.Operation);
            var found = new List<string>();
            try
            {
                foreach (string file in Directory.EnumerateFiles(root))
                {
                    if (extensions.Contains(Path.GetExtension(file).ToLowerInvariant()) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                    {
                        found.Add(Path.GetFileName(file));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The folder cannot be read.", "Check the folder in the BIMproxy settings.", ex);
            }

            if (found.Count != 1)
            {
                found.Sort(StringComparer.Ordinal);
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    found.Count == 0 ? "The folder holds no file of the right type." : "The folder holds several files of the right type: give 'path'.",
                    "Pass 'path', the name of the file in the folder (see details.files for the candidates).",
                    new Dictionary<string, Contracts.Model.ModelText>(StringComparer.Ordinal)
                    {
                        ["files"] = _text.Create(string.Join(", ", found.Take(20)), DataClass.FilePath, Aliases.File),
                    });
            }

            relative = found[0];
        }

        return folders.Resolve(args.Folder, relative, requireWrite: args.Operation == ManageLinkOperations.LinkIfc, egress);
    }

    private static View? GuideView(Document document, ManageLinksPlan args)
    {
        View? view;
        if (args.ViewId is { } id)
        {
            view = document.GetElement(new ElementId(id)) as View
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not a view of this document.", "Use a view id returned by list_views.");
        }
        else
        {
            view = document.ActiveView as ViewPlan;
        }

        if (args.ThisViewOnly && (view is null || view is View3D))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'thisViewOnly' needs a plan or section view.",
                "Pass 'viewId' of a plan view, or open a plan view in Revit.");
        }

        return view;
    }

    private static RevitLinkType RequireRevitType(Document document, long id)
    {
        if (document.GetElement(new ElementId(id)) is not RevitLinkType type)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'linkTypeId' is not a Revit link type.", "Use the 'type' id of a Revit link from list_links.");
        }

        if (type.IsNestedLink)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This link is nested in another link.", "Reload or unload the top-level link instead.");
        }

        return type;
    }

    private static Element RequireLinkType(Document document, long id)
    {
        Element? element = document.GetElement(new ElementId(id));
        if (element is RevitLinkType || element is CADLinkType || element is ImageType || element is PointCloudType)
        {
            return element;
        }

        throw new BimproxyException(ErrorCodes.InvalidArguments, "'linkTypeId' is not a link, image or point cloud type.", "Use the 'type' id from list_links.");
    }

    private static Element RequireLinkInstance(Document document, long id)
    {
        Element? element = document.GetElement(new ElementId(id));
        if (element is RevitLinkInstance || element is ImportInstance || element is ImageInstance || element is PointCloudInstance)
        {
            return element;
        }

        throw new BimproxyException(ErrorCodes.InvalidArguments, "'instanceId' is not a link, CAD, image or point cloud instance.", "Use the 'instance' id from list_links.");
    }

    private static IEnumerable<Element> InstancesOf(Document document, ElementId typeId)
    {
        foreach (Type kind in new[] { typeof(RevitLinkInstance), typeof(ImportInstance), typeof(ImageInstance), typeof(PointCloudInstance) })
        {
            using var collector = new FilteredElementCollector(document);
            foreach (Element element in collector.OfClass(kind).WhereElementIsNotElementType())
            {
                if (element.GetTypeId() == typeId)
                {
                    yield return element;
                }
            }
        }
    }

    private sealed record Prepared(
        ManageLinksPlan Args,
        string? FullPath,
        RevitLinkType? RevitType,
        Element? Target,
        View? View,
        List<ElementRef> Removed,
        int DependentCount);
}
