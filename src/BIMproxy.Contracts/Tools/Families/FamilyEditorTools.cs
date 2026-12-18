// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Walls;

namespace BIMproxy.Contracts.Tools.Families;

/// <summary>Values of the <c>operation</c> argument of <c>edit_family</c>.</summary>
public static class FamilyEditOperations
{
    /// <summary>Lists the parameters, types, forms and reference planes of the family document.</summary>
    public const string List = "list";

    /// <summary>Opens a loaded family of the project for editing.</summary>
    public const string Open = "open";

    /// <summary>Creates a family document from a family template (.rft).</summary>
    public const string NewFamily = "new_family";

    /// <summary>Adds a family parameter.</summary>
    public const string AddParameter = "add_parameter";

    /// <summary>Changes the value, formula, name or scope of a family parameter.</summary>
    public const string SetParameter = "set_parameter";

    /// <summary>Removes a family parameter.</summary>
    public const string RemoveParameter = "remove_parameter";

    /// <summary>Adds a family type.</summary>
    public const string AddType = "add_type";

    /// <summary>Renames a family type.</summary>
    public const string RenameType = "rename_type";

    /// <summary>Deletes a family type.</summary>
    public const string DeleteType = "delete_type";

    /// <summary>Adds a solid or void form.</summary>
    public const string AddForm = "add_form";

    /// <summary>Adds a reference plane.</summary>
    public const string AddReferencePlane = "add_reference_plane";

    /// <summary>Adds a dimension between reference planes, optionally labelled.</summary>
    public const string AddDimension = "add_dimension";

    /// <summary>Associates a parameter of an element with a family parameter.</summary>
    public const string Associate = "associate";

    /// <summary>Locks a face of a form on a reference plane.</summary>
    public const string AddAlignment = "add_alignment";
}

/// <summary>Arguments of <c>edit_family</c>.</summary>
public sealed record EditFamilyRequest : WriteRequest
{
    /// <summary>Gets the operation.</summary>
    [Description("open, new_family: return a family documentId; the others target one.")]
    [AllowedStringValues(
        FamilyEditOperations.List,
        FamilyEditOperations.Open,
        FamilyEditOperations.NewFamily,
        FamilyEditOperations.AddParameter,
        FamilyEditOperations.SetParameter,
        FamilyEditOperations.RemoveParameter,
        FamilyEditOperations.AddType,
        FamilyEditOperations.RenameType,
        FamilyEditOperations.DeleteType,
        FamilyEditOperations.AddForm,
        FamilyEditOperations.AddReferencePlane,
        FamilyEditOperations.AddDimension,
        FamilyEditOperations.Associate,
        FamilyEditOperations.AddAlignment)]
    public required string Operation { get; init; }

    /// <summary>Gets the family to open.</summary>
    [Description("open: family id (list_families).")]
    public long? FamilyId { get; init; }

    /// <summary>Gets the alias of the folder of the family template.</summary>
    [Description("new_family: folder alias.")]
    public string? TemplateFolder { get; init; }

    /// <summary>Gets the path of the family template.</summary>
    [Description("new_family: .rft path below it.")]
    [ModelTextInput]
    public string? TemplatePath { get; init; }

    /// <summary>Gets the family parameter name.</summary>
    [Description("Family parameter (empty dissociates), dimension label or reference plane name.")]
    [ModelTextInput]
    public string? Name { get; init; }

    /// <summary>Gets the new name.</summary>
    [Description("set_parameter, rename_type: new name.")]
    [ModelTextInput]
    public string? NewName { get; init; }

    /// <summary>Gets the data type.</summary>
    [Description("add_parameter (default length).")]
    [AllowedStringValues("text", "multiline_text", "integer", "number", "length", "area", "volume", "angle", "yes_no", "url", "material")]
    public string? DataType { get; init; }

    /// <summary>Gets the group.</summary>
    [DescribeOnly]
    [Description("add_parameter: group (default dimensions or data).")]
    [AllowedStringValues("dimensions", "identity_data", "data", "general", "text", "constraints", "construction", "graphics", "materials", "visibility")]
    public string? Group { get; init; }

    /// <summary>Gets whether the parameter is an instance parameter.</summary>
    [Description("Instance parameter (default false).")]
    public bool? Instance { get; init; }

    /// <summary>Gets the formula.</summary>
    [Description("Formula, e.g. 'Width / 2'; empty removes it.")]
    [ModelTextInput]
    public string? Formula { get; init; }

    /// <summary>Gets the value.</summary>
    [Description("Value in 'typeName' (default current): m, m2, m3, degrees, true/false, id.")]
    [ModelTextInput]
    public JsonElement? Value { get; init; }

    /// <summary>Gets the family type name.</summary>
    [Description("Family type: of the value, or to add, rename, delete.")]
    [ModelTextInput]
    public string? TypeName { get; init; }

    /// <summary>Gets the kind of form.</summary>
    [Description("add_form.")]
    [AllowedStringValues("extrusion", "blend", "revolution", "sweep")]
    public string? Form { get; init; }

    /// <summary>Gets whether the form is a void.</summary>
    [Description("add_form: true for a void.")]
    public bool? Void { get; init; }

    /// <summary>Gets the work plane.</summary>
    [Description("Plane of [u, v]: xy (offset z, normal +z, default), xz (u x, v z, offset y, normal -y), yz (u y, v z, offset x, normal +x).")]
    [AllowedStringValues("xy", "xz", "yz")]
    public string? Plane { get; init; }

    /// <summary>Gets the offset of the plane.</summary>
    [Description("Metres (default 0).")]
    public double? Offset { get; init; }

    /// <summary>Gets the profile.</summary>
    [Description("add_form: closed profile [[u, v], ...] (m); for sweep in its own [x, y].")]
    public IReadOnlyList<IReadOnlyList<double>>? Outline { get; init; }

    /// <summary>Gets the arcs of the profile.</summary>
    [DescribeOnly]
    [Description("Arcs {segment, through [u, v]} of 'outline'; circle: 2 points, 2 arcs.")]
    public IReadOnlyList<WallArcInput>? Arcs { get; init; }

    /// <summary>Gets the holes of the profile.</summary>
    [DescribeOnly]
    [Description("extrusion, revolution, sweep: holes {outline, arcs}.")]
    public IReadOnlyList<OutlineHoleInput>? Holes { get; init; }

    /// <summary>Gets the top profile of a blend.</summary>
    [Description("blend: top profile [[u, v], ...], at 'end'.")]
    public IReadOnlyList<IReadOnlyList<double>>? TopOutline { get; init; }

    /// <summary>Gets the start.</summary>
    [Description("extrusion: start (m, default 0); revolution: start angle (degrees, default 0).")]
    public double? Start { get; init; }

    /// <summary>Gets the end.</summary>
    [Description("extrusion, blend: end along the normal (m); revolution: end angle (degrees, default 360).")]
    public double? End { get; init; }

    /// <summary>Gets the axis of a revolution.</summary>
    [Description("revolution: 2 points [u, v] of the axis.")]
    [ItemCount(2, 2)]
    public IReadOnlyList<IReadOnlyList<double>>? Axis { get; init; }

    /// <summary>Gets the path of a sweep or the line of a reference plane.</summary>
    [Description("sweep path [[u, v], ...]; reference plane: 2 points.")]
    public IReadOnlyList<IReadOnlyList<double>>? Path { get; init; }

    /// <summary>Gets the reference planes of a dimension.</summary>
    [Description("add_dimension: 2-20 parallel reference plane ids; add_alignment: the plane.")]
    [ItemCount(1, 20)]
    public IReadOnlyList<long>? ReferenceIds { get; init; }

    /// <summary>Gets the view of a dimension.</summary>
    [DescribeOnly]
    [Description("add_dimension, add_alignment: view id (default: one showing the planes as lines).")]
    public long? ViewId { get; init; }

    /// <summary>Gets the element of an association.</summary>
    [Description("associate, add_alignment: element id (a form).")]
    public long? ElementId { get; init; }

    /// <summary>Gets the element parameter of an association.</summary>
    [Description("associate: its parameter (EXTRUSION_END_PARAM, MATERIAL_ID_PARAM or display name).")]
    public string? Parameter { get; init; }
}

/// <summary>A family parameter.</summary>
/// <param name="Name">Parameter name (untrusted)</param>
/// <param name="Instance">True for an instance parameter</param>
/// <param name="DataType">Short data type name, or the raw spec id</param>
/// <param name="Group">Short group name, or the raw group id</param>
/// <param name="Formula">Formula, null when none (untrusted)</param>
/// <param name="Value">Value in the current type, m, m2, m3, degrees (untrusted)</param>
/// <param name="Shared">True for a shared parameter</param>
/// <param name="Reporting">True for a reporting parameter</param>
/// <param name="Associated">Number of element parameters associated with it</param>
[Description("A parameter of a family document.")]
public sealed record FamilyParameterInfo(ModelText Name, bool Instance, string DataType, string Group, ModelText? Formula, ModelText? Value, bool Shared, bool Reporting, int Associated);

/// <summary>A solid or void form of a family document.</summary>
/// <param name="Element">The form</param>
/// <param name="Kind">extrusion, blend, revolution, sweep or form</param>
/// <param name="Solid">False for a void</param>
[Description("A form of a family document.")]
public sealed record FamilyFormInfo(ElementRef Element, string Kind, bool Solid);

/// <summary>A reference plane of a family document.</summary>
/// <param name="Element">The reference plane</param>
/// <param name="Name">Name (untrusted), empty when unnamed</param>
[Description("A reference plane of a family document.")]
public sealed record FamilyPlaneInfo(ElementRef Element, ModelText Name);

/// <summary>Tool-specific payload of <c>edit_family</c>.</summary>
/// <param name="Operation">Operation done</param>
/// <param name="DocumentId">open, new_family: documentId of the family document (null on a dry run); else the family document</param>
/// <param name="Title">open, new_family: title of the family document (untrusted)</param>
/// <param name="Category">Category of the family (OST_...)</param>
/// <param name="Element">The element created (form, reference plane, dimension), or the element associated</param>
/// <param name="Parameters">list: every family parameter; parameter operations: the parameter after the change</param>
/// <param name="Types">Names of the family types (untrusted)</param>
/// <param name="CurrentType">Name of the current type (untrusted)</param>
/// <param name="Forms">list: the forms</param>
/// <param name="ReferencePlanes">list: the reference planes</param>
[Description("Result of edit_family.")]
public sealed record EditFamilyResult(
    string Operation,
    string? DocumentId,
    ModelText? Title,
    string? Category,
    ElementRef? Element,
    IReadOnlyList<FamilyParameterInfo> Parameters,
    IReadOnlyList<ModelText> Types,
    ModelText? CurrentType,
    IReadOnlyList<FamilyFormInfo>? Forms,
    IReadOnlyList<FamilyPlaneInfo>? ReferencePlanes);

/// <summary>Descriptor of <c>edit_family</c> (toolset <c>families</c>).</summary>
public static class EditFamilyTool
{
    /// <summary>MCP name of <c>edit_family</c>.</summary>
    public const string Name = "edit_family";

    /// <summary>Largest number of parameters, forms and planes listed.</summary>
    public const int MaxListed = 500;

    /// <summary>Gets the descriptor of <c>edit_family</c>.</summary>
    public static ToolDescriptor Descriptor { get; } = new(
        name: Name,
        version: 1,
        toolset: Toolsets.Families,
        risk: RiskLevel.Write,
        title: "Edit family",
        description:
            "Family editor on a family document: documentId from open_document (.rfa) or from 'open' (a family loaded in the project, 'familyId') or 'new_family' (a .rft template). " +
            "'list': category, parameters, types, forms, reference planes. Parameters: add, set (value per 'typeName', formula, newName, instance), remove. Types: add, rename, delete. " +
            "add_form: extrusion, blend, revolution or sweep, solid or void, from a profile in a plane. add_dimension between parallel reference planes, labelled by 'name'. add_alignment locks the face of a form that lies on a reference plane. associate: drive an element parameter by a family parameter. " +
            "Then save_document save_as (.rfa) or load_family 'familyDocumentId'. Undoable via undo_action. Write operation; pass dryRun: true first, 'modelVersion' and 'idempotencyKey'. " +
            DescriptionText.NamesAreData,
        requestType: typeof(EditFamilyRequest),
        resultType: typeof(WriteResult<EditFamilyResult>),
        modelFields: WriteModelFields.With(
            new ModelField("data.data.title", DataClass.FilePath),
            new ModelField("data.data.parameters[].name", DataClass.Technical),
            new ModelField("data.data.parameters[].formula", DataClass.Technical),
            new ModelField("data.data.parameters[].value", DataClass.FreeText),
            new ModelField("data.data.types[]", DataClass.Technical),
            new ModelField("data.data.currentType", DataClass.Technical),
            new ModelField("data.data.referencePlanes[].name", DataClass.Technical)),
        typicalResponseSize: "about 150 bytes per parameter",
        annotations: new ToolAnnotations(ReadOnly: false, Destructive: true, Idempotent: false, OpenWorld: false),
        documentKinds: DocumentKinds.Any);
}
