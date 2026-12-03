// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.Vision;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>Handler for <c>manage_view_templates</c> (views, Write): create from a view, duplicate, rename and delete view templates.</summary>
public sealed class ManageViewTemplatesHandler : RevitWriteHandler<ManageViewTemplatesRequest, ManageViewTemplatesResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public ManageViewTemplatesHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewSetupTools.ManageViewTemplates;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageViewTemplatesRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageViewTemplatesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageViewTemplatesResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageViewTemplatesResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageViewTemplatesRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return prepared.Operation switch
        {
            ViewTemplateOperations.CreateFromView => new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create a view template from a view."),
            ViewTemplateOperations.Duplicate => new WritePlan(1, 0, 0, DeletedElementKinds.None, "Duplicate a view template."),
            ViewTemplateOperations.Rename => new WritePlan(0, 1, 0, DeletedElementKinds.None, "Rename a view template."),
            _ => new WritePlan(
                0,
                prepared.Users.Count,
                1,
                prepared.Users.Count > 0 ? DeletedElementKinds.View : DeletedElementKinds.None,
                string.Format(CultureInfo.InvariantCulture, "Delete a view template used by {0} view(s).", prepared.Users.Count)),
        };
    }

    /// <inheritdoc />
    protected override ManageViewTemplatesResult Apply(WriteContext<ManageViewTemplatesRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);

        if (prepared.Operation == ViewTemplateOperations.Delete)
        {
            View doomed = prepared.Template!;
            context.Transaction("BIMproxy: delete view template", () =>
            {
                try
                {
                    _ = document.Delete(doomed.Id);
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused to delete this view template.",
                        "A template cannot be deleted while Revit needs it (for example as a default). Rename it instead.",
                        ex);
                }
            });
            return new ManageViewTemplatesResult(prepared.Operation, null, null, prepared.Users.Count);
        }

        if (prepared.Operation == ViewTemplateOperations.Rename)
        {
            View template = prepared.Template!;
            string before = template.Name;
            context.Transaction("BIMproxy: rename view template", () =>
            {
                context.RecordUndoElementName(template);
                ViewWriteHelpers.SetViewName(template, prepared.Name!);
            });
            context.RecordModified(template);
            context.RecordChange(
                template.Id,
                "name",
                ParameterData.FromText(_text.Create(before, DataClass.FreeText)),
                ParameterData.FromText(_text.Create(template.Name, DataClass.FreeText)));
            return Result(prepared.Operation, template, prepared.Users.Count);
        }

        View created = context.Transaction("BIMproxy: " + prepared.Operation.Replace('_', ' ') + " view template", () =>
        {
            View result = prepared.Operation == ViewTemplateOperations.CreateFromView ? CreateFromView(prepared.Source!) : Duplicate(document, prepared.Template!);
            if (prepared.Name is not null)
            {
                ViewWriteHelpers.SetViewName(result, prepared.Name);
            }

            return result;
        });
        context.RecordCreated(created);
        context.RecordChange(created.Id, "name", null, ParameterData.FromText(_text.Create(created.Name, DataClass.FreeText)));
        return Result(prepared.Operation, created, 0);
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageViewTemplatesRequest> context, WriteChangeSnapshot changes) =>
        context.Request.Operation == ViewTemplateOperations.Delete && !context.IsDryRun
            ? UndoAvailability.Unavailable(UndoUnavailableReasons.ContainsDeletions)
            : base.BuildUndoHook(context, changes);

    private static View CreateFromView(View source)
    {
        try
        {
            // View.CreateViewTemplate: since Revit 2020.
            return source.CreateViewTemplate();
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit cannot make a view template from this view.",
                "Use a plan, section, elevation, 3D or drafting view.",
                ex);
        }
    }

    private static View Duplicate(Document document, View template)
    {
        try
        {
            // View.Duplicate: since Revit 2013. Revit 2027 refuses it for view templates, so a template is copied with
            // View.CreateViewTemplate (since Revit 2020) when Revit accepts it as a source.
            if (template.CanViewBeDuplicated(ViewDuplicateOption.Duplicate))
            {
                return document.GetElement(template.Duplicate(ViewDuplicateOption.Duplicate)) as View
                    ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not return the duplicated template.", "Retry, or duplicate it in Revit.");
            }

            // View.IsViewValidForTemplateCreation: since Revit 2020.
            if (template.IsViewValidForTemplateCreation())
            {
                return template.CreateViewTemplate();
            }

            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit does not allow copying this view template.", "Create a template from a view that uses it instead (manage_view_templates create_from_view).");
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused to duplicate this view template.", "Choose another template.", ex);
        }
    }

    private ManageViewTemplatesResult Result(string operation, View template, int users) =>
        new(operation, RevitElements.ToRef(template), _text.Create(template.Name, DataClass.Technical), users);

    private static Prepared Prepare(Document document, ManageViewTemplatesRequest request)
    {
        string operation = request.Operation;
        string? name = request.Name is null ? null : ViewWriteHelpers.ValidateViewName(request.Name);
        switch (operation)
        {
            case ViewTemplateOperations.CreateFromView:
                {
                    if (request.ViewId is not { } viewId || name is null)
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "create_from_view needs 'viewId' and 'name'.", "Pass the view to copy the settings from and the name of the template.");
                    }

                    View source = ViewWriteHelpers.ResolveView(document, viewId, allowTemplates: false);
                    ViewWriteHelpers.EnsureUniqueViewName(document, source.ViewType, isTemplate: true, name);
                    return new Prepared(operation, source, null, name, []);
                }

            case ViewTemplateOperations.Duplicate:
            case ViewTemplateOperations.Rename:
            case ViewTemplateOperations.Delete:
                {
                    if (request.TemplateId is not { } templateId)
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "'templateId' is required.", "Call list_views with includeTemplates and templatesOnly to find template ids.");
                    }

                    View template = ViewWriteHelpers.ResolveViewTemplate(document, templateId);
                    if (operation == ViewTemplateOperations.Rename && name is null)
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "rename needs 'name'.", "Pass the new name of the template.");
                    }

                    if (name is not null && operation != ViewTemplateOperations.Delete)
                    {
                        ViewWriteHelpers.EnsureUniqueViewName(document, template.ViewType, isTemplate: true, name, operation == ViewTemplateOperations.Rename ? template.Id : null);
                    }

                    List<long> users = operation == ViewTemplateOperations.Delete ? UsersOf(document, template) : [];
                    return new Prepared(operation, null, template, name, users);
                }

            default:
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'operation' is not supported.",
                    "Use create_from_view, duplicate, rename or delete.");
        }
    }

    private static List<long> UsersOf(Document document, View template)
    {
        using var collector = new FilteredElementCollector(document);
        return collector
            .OfClass(typeof(View))
            .Cast<View>()
            .Where(v => !v.IsTemplate && v.ViewTemplateId == template.Id)
            .Select(v => RevitElements.ToInt64(v.Id))
            .ToList();
    }

    private sealed record Prepared(string Operation, View? Source, View? Template, string? Name, List<long> Users);
}

/// <summary>Handler for <c>create_view_special</c> (views, Write): callouts and perspective cameras.</summary>
public sealed class CreateViewSpecialHandler : RevitWriteHandler<CreateViewSpecialRequest, CreateViewSpecialResult>
{
    private const double MinCalloutSizeMetres = 0.1;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateViewSpecialHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewSetupTools.CreateViewSpecial;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateViewSpecialRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateViewSpecialRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateViewSpecialResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateViewSpecialResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateViewSpecialRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create a " + prepared.Kind + " view.");
    }

    /// <inheritdoc />
    protected override CreateViewSpecialResult Apply(WriteContext<CreateViewSpecialRequest> context)
    {
        Document document = context.Document.Document;
        CreateViewSpecialRequest request = context.Request;
        Prepared prepared = Prepare(document, request);

        View created = context.Transaction("BIMproxy: create " + prepared.Kind + " view", () =>
        {
            View view;
            try
            {
                view = prepared.Kind == SpecialViewKinds.Callout
                    // ViewSection.CreateCallout: since Revit 2013.
                    ? ViewSection.CreateCallout(document, prepared.Parent!.Id, prepared.TypeId, prepared.Point1!, prepared.Point2!)
                    // View3D.CreatePerspective: since Revit 2013.
                    : View3D.CreatePerspective(document, prepared.TypeId);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused to create this view.", "Check the parent view and the points.", ex);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused to create this view.", "Check the parent view and the points.", ex);
            }

            if (prepared.Orientation is not null)
            {
                ((View3D)view).SetOrientation(prepared.Orientation);
            }

            if (prepared.Name is not null)
            {
                ViewWriteHelpers.SetViewName(view, prepared.Name);
            }

            VisionViews.ShowLatestPhase(document, view);
            if (request.Scale is { } scale)
            {
                view.Scale = scale;
            }

            return view;
        });

        context.RecordCreated(created);
        context.RecordChange(created.Id, "name", null, ParameterData.FromText(_text.Create(created.Name, DataClass.FreeText)));
        return new CreateViewSpecialResult(
            ViewWriteHelpers.ToViewInfo(created, _text),
            prepared.Parent is null ? null : RevitElements.ToRef(prepared.Parent));
    }

    private static Prepared Prepare(Document document, CreateViewSpecialRequest request)
    {
        string? name = request.Name is null ? null : ViewWriteHelpers.ValidateViewName(request.Name);
        ViewWriteHelpers.ValidateOptionalScale(request.Scale);
        if (request.Kind == SpecialViewKinds.Camera)
        {
            ViewOrientation3D orientation = ViewSetupSupport.LookAt(
                ViewSetupSupport.ToInternalPoint(document, request.Eye, "eye"),
                ViewSetupSupport.ToInternalPoint(document, request.Target, "target"));
            if (name is not null)
            {
                ViewWriteHelpers.EnsureUniqueViewName(document, ViewType.ThreeD, isTemplate: false, name);
            }

            return new Prepared(request.Kind, null, VisionGeometry.ViewFamilyTypeOf(document, ViewFamily.ThreeDimensional), null, null, orientation, name);
        }

        if (request.Kind != SpecialViewKinds.Callout)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'kind' is not supported.", "Use 'callout' or 'camera'.");
        }

        if (request.ParentViewId is not { } parentId || request.Min is not { } min || request.Max is not { } max)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A callout needs 'parentViewId', 'min' and 'max'.", "Pass the plan and the two corners of the rectangle in metres.");
        }

        if (ViewWriteHelpers.ResolveView(document, parentId, allowTemplates: false) is not ViewPlan parent)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A callout can only be drawn in a plan.", "Pass a floor, ceiling or structural plan from list_views.");
        }

        if (max.X - min.X < MinCalloutSizeMetres || max.Y - min.Y < MinCalloutSizeMetres)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'max' must be at least 0.1 m above and to the right of 'min'.", "Pass the lower-left corner in 'min' and the upper-right one in 'max'.");
        }

        double elevation = parent.GenLevel?.Elevation ?? 0;
        ViewFamily family = parent.ViewType switch
        {
            ViewType.CeilingPlan => ViewFamily.CeilingPlan,
            ViewType.EngineeringPlan => ViewFamily.StructuralPlan,
            _ => ViewFamily.FloorPlan,
        };
        ElementId typeId = VisionGeometry.ViewFamilyTypeOf(document, family);
        if (name is not null)
        {
            // The callout takes the view type of its family.
            ViewWriteHelpers.EnsureUniqueViewName(document, parent.ViewType, isTemplate: false, name);
        }

        return new Prepared(
            request.Kind,
            parent,
            typeId,
            StructureSupport.ToInternal(document, min.X, min.Y, elevation),
            StructureSupport.ToInternal(document, max.X, max.Y, elevation),
            null,
            name);
    }

    private sealed record Prepared(string Kind, ViewPlan? Parent, ElementId TypeId, XYZ? Point1, XYZ? Point2, ViewOrientation3D? Orientation, string? Name);
}
