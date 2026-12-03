// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>
/// Handler for <c>set_project_info</c> (toolset documents, Write): sets Project Information values through their built-in
/// parameters, with the same undo capture as <c>set_parameters</c> (<see cref="WriteContext{TRequest}.RecordUndoParameter"/>).
/// Values are project identity, person and location data: they come back classified, never as clear text under Protected.
/// </summary>
public sealed class SetProjectInfoHandler : RevitWriteHandler<SetProjectInfoRequest, SetProjectInfoResult>
{
    private const int MaxValueLength = 1000;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public SetProjectInfoHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SetProjectInfoTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<SetProjectInfoRequest> RequestTypeInfo => ContractsJsonContext.Default.SetProjectInfoRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<SetProjectInfoResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultSetProjectInfoResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<SetProjectInfoRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: 0,
            ModifyCount: prepared.Changing.Count > 0 ? 1 : 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: prepared.Changing.Count > 0 ? "Set project information fields." : "Project information already holds these values.");
    }

    /// <inheritdoc />
    protected override SetProjectInfoResult Apply(WriteContext<SetProjectInfoRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        if (prepared.Changing.Count > 0)
        {
            context.Transaction("BIMproxy: set project information", () =>
            {
                foreach (Field field in prepared.Changing)
                {
                    Parameter parameter = prepared.Info.get_Parameter(field.BuiltIn)!;
                    string before = parameter.AsString() ?? string.Empty;
                    context.RecordUndoParameter(prepared.Info, parameter, field.BuiltIn.ToString(), isTypeParameter: false);
                    if (!parameter.Set(field.Value))
                    {
                        throw new BimproxyException(
                            ErrorCodes.RevitFailure,
                            "Revit refused to set a project information field.",
                            "Check that the value suits the field, then retry.");
                    }

                    context.RecordChange(
                        prepared.Info.Id,
                        field.BuiltIn.ToString(),
                        ParameterData.FromText(_text.Create(before, field.Class, field.AliasCategory)),
                        ParameterData.FromText(_text.Create(field.Value, field.Class, field.AliasCategory)));
                }
            });
            context.RecordModified(prepared.Info);
        }

        return new SetProjectInfoResult(
            prepared.Changing.ConvertAll(f => f.Name),
            prepared.Unchanged);
    }

    private static Prepared Prepare(Document document, SetProjectInfoRequest request)
    {
        ProjectInfo info = document.ProjectInformation
            ?? throw new BimproxyException(ErrorCodes.WrongDocumentKind, "The document has no project information.", "Use a project document.");

        var wanted = new List<Field>
        {
            new("name", BuiltInParameter.PROJECT_NAME, request.Name, DataClass.ProjectIdentity, Aliases.Project),
            new("number", BuiltInParameter.PROJECT_NUMBER, request.Number, DataClass.ProjectIdentity, Aliases.Project),
            new("clientName", BuiltInParameter.CLIENT_NAME, request.ClientName, DataClass.ProjectIdentity, Aliases.Client),
            new("address", BuiltInParameter.PROJECT_ADDRESS, request.Address, DataClass.Location, Aliases.Address),
            new("status", BuiltInParameter.PROJECT_STATUS, request.Status, DataClass.ProjectIdentity, Aliases.Project),
            new("issueDate", BuiltInParameter.PROJECT_ISSUE_DATE, request.IssueDate, DataClass.ProjectIdentity, Aliases.Project),
            new("author", BuiltInParameter.PROJECT_AUTHOR, request.Author, DataClass.Person, Aliases.Person),
            new("buildingName", BuiltInParameter.PROJECT_BUILDING_NAME, request.BuildingName, DataClass.ProjectIdentity, Aliases.Project),
            new("organizationName", BuiltInParameter.PROJECT_ORGANIZATION_NAME, request.OrganizationName, DataClass.ProjectIdentity, Aliases.Company),
            new("organizationDescription", BuiltInParameter.PROJECT_ORGANIZATION_DESCRIPTION, request.OrganizationDescription, DataClass.ProjectIdentity, Aliases.Company),
        };

        var changing = new List<Field>();
        var unchanged = new List<string>();
        foreach (Field field in wanted)
        {
            if (field.RequestedValue is null)
            {
                continue;
            }

            if (field.RequestedValue.Length > MaxValueLength)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A value is longer than " + MaxValueLength.ToString(System.Globalization.CultureInfo.InvariantCulture) + " characters.",
                    "Shorten the value.");
            }

            Parameter? parameter = info.get_Parameter(field.BuiltIn);
            if (parameter is null || parameter.StorageType != StorageType.String || parameter.IsReadOnly)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The project information field '" + field.Name + "' is not available or is read-only in this document.",
                    "Leave this field out.");
            }

            if (string.Equals(parameter.AsString() ?? string.Empty, field.RequestedValue, StringComparison.Ordinal))
            {
                unchanged.Add(field.Name);
            }
            else
            {
                changing.Add(field);
            }
        }

        if (changing.Count == 0 && unchanged.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "No field to set.",
                "Pass at least one of: name, number, clientName, address, status, issueDate, author, buildingName, organizationName, organizationDescription.");
        }

        return new Prepared(info, changing, unchanged);
    }

    private sealed record Field(string Name, BuiltInParameter BuiltIn, string? RequestedValue, DataClass Class, string AliasCategory)
    {
        public string Value => RequestedValue ?? string.Empty;
    }

    private sealed record Prepared(ProjectInfo Info, List<Field> Changing, List<string> Unchanged);
}
