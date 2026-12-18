// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.IFC;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Core.Coordination;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Coordination;

/// <summary>The file kinds of <c>manage_links</c> beyond Revit and CAD: IFC, 3D files, images and point clouds.</summary>
public sealed partial class ManageLinksHandler
{
    private static void ConfigureImport(BaseImportOptions options, ManageLinksPlan args)
    {
        options.Placement = ToImportPlacement(args.Placement);
        options.Unit = ToImportUnit(args.Units);
        options.ThisViewOnly = args.ThisViewOnly;
        options.OrientToView = false;
    }

    private static View ImageView(Document document, ManageLinksPlan args)
    {
        View? view = args.ViewId is { } id
            ? document.GetElement(new ElementId(id)) as View
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not a view of this document.", "Use a view id returned by list_views.")
            : document.ActiveView;
        if (view is null || !ImageInstance.IsValidView(view))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "An image cannot be placed in this view.",
                "Pass 'viewId' of a plan, section, elevation, drafting view or sheet (not a schedule or a 3D view).");
        }

        return view;
    }

    private ManageLinksResult Import3d(WriteContext<ManageLinksRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        ManageLinksPlan args = prepared.Args;
        string extension = CoordinationRules.ExtensionOf(prepared.FullPath!);
        ElementRef? typeRef = null;
        ElementRef? instanceRef = null;
        context.Transaction("BIMproxy: import 3D file", () =>
        {
            ElementId id;
            try
            {
                switch (extension)
                {
                    case ".sat":
                        var sat = new SATImportOptions();
                        ConfigureImport(sat, args);
                        id = document.Import(prepared.FullPath!, sat, prepared.View);
                        break;
                    case ".skp":
                        var skp = new SKPImportOptions();
                        ConfigureImport(skp, args);
                        id = document.Import(prepared.FullPath!, skp, prepared.View);
                        break;
                    default:
                        var rhino = new ImportOptions3DM();
                        ConfigureImport(rhino, args);
                        id = document.Import(prepared.FullPath!, rhino, prepared.View);
                        break;
                }
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(
                    ex,
                    "Revit refused this 3D file.",
                    "Check that it is a valid file of its type, that the view suits the options, and that 'thisViewOnly' is not used in a 3D view. SKP needs the Revit material library.");
            }

            if (document.GetElement(id) is not Element instance)
            {
                throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not bring in the 3D file.", "Check the file in Revit, then retry.");
            }

            context.RecordCreated(instance);
            instanceRef = RevitElements.ToRef(instance);
            if (document.GetElement(instance.GetTypeId()) is { } importType)
            {
                context.RecordCreated(importType);
                typeRef = RevitElements.ToRef(importType);
            }
        });

        return new ManageLinksResult(args.Operation, typeRef, instanceRef, FileResultName(prepared), "imported", []);
    }

    private ManageLinksResult ImportImage(WriteContext<ManageLinksRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        ManageLinksPlan args = prepared.Args;
        ElementRef? typeRef = null;
        ElementRef? instanceRef = null;
        context.Transaction("BIMproxy: place image", () =>
        {
            try
            {
                var options = new ImageTypeOptions(prepared.FullPath!, false, args.Linked ? ImageTypeSource.Link : ImageTypeSource.Import)
                {
                    PageNumber = args.Page,
                };
                ImageType type = ImageType.Create(document, options);
                context.RecordCreated(type);
                typeRef = RevitElements.ToRef(type);

                ImagePlacementOptions placement = ImagePlacement(args);
                ImageInstance instance = ImageInstance.Create(document, prepared.View!, type.Id, placement);
                context.RecordCreated(instance);
                instanceRef = RevitElements.ToRef(instance);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(
                    ex,
                    "Revit refused this image.",
                    "Check that it is a valid, unencrypted image or PDF, that the page exists, and that the position is within 16 km of the origin.");
            }
        });

        return new ManageLinksResult(args.Operation, typeRef, instanceRef, FileResultName(prepared), "imported", []);
    }

    private static ImagePlacementOptions ImagePlacement(ManageLinksPlan args)
    {
        if (args.Position is not { } position)
        {
            return new ImagePlacementOptions();
        }

        var centre = new XYZ(
            CoordinationSupport.Feet(position[0]),
            CoordinationSupport.Feet(position[1]),
            position.Count > 2 ? CoordinationSupport.Feet(position[2]) : 0);
        return new ImagePlacementOptions(centre, BoxPlacement.Center);
    }

    private ManageLinksResult LinkPointCloud(WriteContext<ManageLinksRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        string engine = CoordinationRules.ExtensionOf(prepared.FullPath!).TrimStart('.');
        ElementRef? typeRef = null;
        ElementRef? instanceRef = null;
        context.Transaction("BIMproxy: link point cloud", () =>
        {
            try
            {
                PointCloudType type = PointCloudType.Create(document, engine, prepared.FullPath!);
                context.RecordCreated(type);
                typeRef = RevitElements.ToRef(type);
                PointCloudInstance instance = PointCloudInstance.Create(document, type.Id, Transform.Identity);
                context.RecordCreated(instance);
                instanceRef = RevitElements.ToRef(instance);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(
                    ex,
                    "Revit refused this point cloud.",
                    "Check that the file is a valid .rcs or .rcp and that Revit's point cloud (ReCap) support is installed.");
            }
        });

        return new ManageLinksResult(prepared.Args.Operation, typeRef, instanceRef, FileResultName(prepared), "linked", []);
    }

    private ManageLinksResult LinkIfc(WriteContext<ManageLinksRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        string ifcPath = prepared.FullPath!;
        string cache = ifcPath + ".RVT";
        if (File.Exists(cache))
        {
            context.Warn("ifc_cache_reused", "A '.ifc.rvt' cache already sat next to the IFC and was used as it is: delete it to convert the IFC again.");
        }
        else
        {
            WriteIfcCache(document, ifcPath, cache);
        }

        ElementRef? typeRef = null;
        ElementRef? instanceRef = null;
        context.Transaction("BIMproxy: link IFC", () =>
        {
            LinkLoadResult load;
            try
            {
                load = RevitLinkType.CreateFromIFC(document, ifcPath, cache, false, new RevitLinkOptions(false));
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "Revit refused to link this IFC.", "It may already be linked (see list_links), or the model is a cloud model.");
            }

            ThrowUnlessLoaded(load);
            RevitLinkType type = document.GetElement(load.ElementId) as RevitLinkType
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit created no link type.", "Check the file in Revit, then retry.");
            context.RecordCreated(type);
            typeRef = RevitElements.ToRef(type);
            RevitLinkInstance instance = PlaceRevitLink(context, document, type, prepared.Args.Placement);
            instanceRef = RevitElements.ToRef(instance);
        });

        return new ManageLinksResult(prepared.Args.Operation, typeRef, instanceRef, FileResultName(prepared), "loaded", []);
    }

    private static void WriteIfcCache(Document host, string ifcPath, string cache)
    {
        Document? converted = null;
        try
        {
            converted = host.Application.OpenIFCDocument(
                ifcPath,
                new IFCImportOptions { Action = IFCImportAction.Open, Intent = IFCImportIntent.Reference });
            converted.SaveAs(cache, new SaveAsOptions { OverwriteExistingFile = false });
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw Refused(
                ex,
                "Revit could not convert this IFC.",
                "Check that the file is a valid IFC and that Revit has its document templates. Nothing was linked.");
        }
        finally
        {
            if (converted is not null)
            {
                _ = converted.Close(false);
            }
        }
    }

    private Contracts.Model.ModelText FileResultName(Prepared prepared) => _text.Create(FileName(prepared.FullPath!), DataClass.FilePath, Aliases.File);
}
