// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Commands.Annotation;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>Handler for <c>place_legend_component</c> (views, Write): a family type drawn in a legend.</summary>
public sealed class PlaceLegendComponentHandler : RevitWriteHandler<PlaceLegendComponentRequest, PlaceLegendComponentResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public PlaceLegendComponentHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => LegendComponentTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<PlaceLegendComponentRequest> RequestTypeInfo => ContractsJsonContext.Default.PlaceLegendComponentRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<PlaceLegendComponentResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultPlaceLegendComponentResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<PlaceLegendComponentRequest> context)
    {
        _ = Prepare(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Place 1 legend component.");
    }

    /// <inheritdoc />
    protected override PlaceLegendComponentResult Apply(WriteContext<PlaceLegendComponentRequest> context)
    {
        Document document = context.Document.Document;
        PlaceLegendComponentRequest request = context.Request;
        (View view, FamilySymbol symbol, Element template) = Prepare(document, request);
        XYZ target = AnnotationSupport.ToViewPoint(document, view, request.Point.X, request.Point.Y);

        Element component = context.Transaction("BIMproxy: place legend component", () =>
        {
            StructureSupport.Activate(symbol);
            ICollection<ElementId> copies;
            try
            {
                copies = template.OwnerViewId == view.Id
                    ? ElementTransformUtils.CopyElement(document, template.Id, XYZ.Zero)
                    : ElementTransformUtils.CopyElements((View)document.GetElement(template.OwnerViewId), [template.Id], view, Transform.Identity, new CopyPasteOptions());
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not copy a legend component into this legend. " + RevitMessage.Of(ex), "Place one in this legend in Revit, then retry.", ex);
            }

            Element created = copies.Select(document.GetElement).FirstOrDefault(e => e is not null)
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit made no legend component.", "Retry, or place it in Revit.");
            Parameter? type = created.get_Parameter(BuiltInParameter.LEGEND_COMPONENT);
            if (type is null || type.IsReadOnly || !type.Set(symbol.Id))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused this type in a legend component.", "Pick a type of a model family such as furniture, doors or equipment.");
            }

            document.Regenerate();
            if (created.get_BoundingBox(view) is { } box)
            {
                XYZ centre = (box.Min + box.Max) / 2;
                XYZ delta = target - centre;
                // The view plane is the only free direction: keep the component on it.
                delta -= view.ViewDirection * delta.DotProduct(view.ViewDirection);
                if (delta.GetLength() > 1e-9)
                {
                    ElementTransformUtils.MoveElement(document, created.Id, delta);
                }
            }

            return created;
        });

        context.RecordCreated(component);
        return new PlaceLegendComponentResult(
            RevitElements.ToRef(component),
            RevitElements.ToRef(symbol),
            _text.Create(symbol.Name, DataClass.Technical),
            RevitElements.ToRef(view));
    }

    private static (View View, FamilySymbol Symbol, Element Template) Prepare(Document document, PlaceLegendComponentRequest request)
    {
        if (request.ViewId <= 0 || document.GetElement(new ElementId(request.ViewId)) is not View { ViewType: ViewType.Legend, IsTemplate: false } view)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not a legend view.", "Call list_views with viewType 'Legend', or make one with duplicate_view.");
        }

        if (request.TypeId <= 0 || document.GetElement(new ElementId(request.TypeId)) is not FamilySymbol { Category: { CategoryType: CategoryType.Model } } symbol)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a family type of a model category.", "Call list_types for furniture, doors, windows or equipment types.");
        }

        using var collector = new FilteredElementCollector(document);
        List<Element> components = [.. collector.OfCategory(BuiltInCategory.OST_LegendComponents).WhereElementIsNotElementType()];
        Element template = components.FirstOrDefault(c => c.OwnerViewId == view.Id)
            ?? components.FirstOrDefault(c => document.GetElement(c.OwnerViewId) is View { ViewType: ViewType.Legend })
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The model has no legend component to copy: Revit's API cannot create the first one.",
                "In Revit, place one component in any legend (View > Legend > Legend Component), then retry.");
        return (view, symbol, template);
    }
}
