// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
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
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>
/// Handler for <c>duplicate_view</c> (core, Write): duplicates an existing view using
/// <c>duplicate</c>, <c>withDetailing</c>, or <c>asDependent</c>, optionally renaming the copy.
/// </summary>
public sealed class DuplicateViewHandler : RevitWriteHandler<DuplicateViewRequest, DuplicateViewResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public DuplicateViewHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => DuplicateViewTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<DuplicateViewRequest> RequestTypeInfo => ContractsJsonContext.Default.DuplicateViewRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<DuplicateViewResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultDuplicateViewResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<DuplicateViewRequest> context)
    {
        Document document = context.Document.Document;
        View source = ViewWriteHelpers.ResolveView(document, context.Request.ViewId, allowTemplates: false);
        (string mode, ViewDuplicateOption option) = ParseMode(context.Request.Mode);

        // View.CanViewBeDuplicated: since Revit 2013.
        if (!source.CanViewBeDuplicated(option))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "View #{0} cannot be duplicated with mode '{1}'.", context.Request.ViewId, mode),
                "Check that the source view supports the requested duplication mode (some view types do not allow 'asDependent' or 'withDetailing'), or try mode 'duplicate'.");
        }

        if (context.Request.Name is not null)
        {
            string requestedName = ViewWriteHelpers.ValidateViewName(context.Request.Name);
            ViewWriteHelpers.EnsureUniqueViewName(document, source.ViewType, isTemplate: false, requestedName);
        }

        return new WritePlan(
            CreateCount: 1,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Duplicate view #{0} ({1}).", context.Request.ViewId, mode));
    }

    /// <inheritdoc />
    protected override DuplicateViewResult Apply(WriteContext<DuplicateViewRequest> context)
    {
        Document document = context.Document.Document;
        View source = ViewWriteHelpers.ResolveView(document, context.Request.ViewId, allowTemplates: false);
        (string mode, ViewDuplicateOption option) = ParseMode(context.Request.Mode);
        string? requestedName = context.Request.Name is not null
            ? ViewWriteHelpers.ValidateViewName(context.Request.Name)
            : null;

        View duplicated = context.Transaction("BIMproxy: duplicate view", () =>
        {
            ElementId newId;
            try
            {
                // View.Duplicate: since Revit 2013.
                newId = source.Duplicate(option);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "Revit refused to duplicate view #{0} with mode '{1}'.", context.Request.ViewId, mode),
                    "Try mode 'duplicate' or choose a different source view.",
                    ex);
            }

            if (newId is null || newId == ElementId.InvalidElementId || document.GetElement(newId) is not View copy)
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit did not return a valid duplicated view.",
                    "Inspect the source view in Revit and retry.");
            }

            if (requestedName is not null)
            {
                ViewWriteHelpers.SetViewName(copy, requestedName);
            }

            return copy;
        });

        context.RecordCreated(duplicated);
        context.RecordChange(
            duplicated.Id,
            "name",
            before: null,
            after: ParameterData.FromText(_text.Create(duplicated.Name, DataClass.FreeText)));

        return new DuplicateViewResult(
            RevitElements.ToRef(source),
            ViewWriteHelpers.ToViewInfo(duplicated, _text),
            mode);
    }

    private static (string Mode, ViewDuplicateOption Option) ParseMode(string? raw) => (raw ?? DuplicateViewModes.Duplicate) switch
    {
        DuplicateViewModes.Duplicate => (DuplicateViewModes.Duplicate, ViewDuplicateOption.Duplicate),
        DuplicateViewModes.WithDetailing => (DuplicateViewModes.WithDetailing, ViewDuplicateOption.WithDetailing),
        DuplicateViewModes.AsDependent => (DuplicateViewModes.AsDependent, ViewDuplicateOption.AsDependent),
        _ => throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "'mode' is not a supported view duplication mode.",
            "Pass one of: 'duplicate', 'withDetailing', or 'asDependent' (or omit 'mode' for 'duplicate').",
            ErrorDetails.Technical(("validValues", "duplicate, withDetailing, asDependent"))),
    };
}
