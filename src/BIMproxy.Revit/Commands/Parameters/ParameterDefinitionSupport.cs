// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Parameters;

/// <summary>A project parameter binding read from <c>Document.ParameterBindings</c>.</summary>
/// <param name="Definition">The parameter definition of the document.</param>
/// <param name="Binding">The binding to categories (instance or type).</param>
/// <param name="Element">The parameter element, when the document has one.</param>
internal sealed record ProjectBinding(InternalDefinition Definition, ElementBinding Binding, ParameterElement? Element)
{
    /// <summary>Gets a value indicating whether the parameter is an instance parameter.</summary>
    public bool IsInstance => Binding is InstanceBinding;

    /// <summary>Gets the GUID of a shared parameter, or null.</summary>
    public Guid? SharedGuid => (Element as SharedParameterElement)?.GuidValue;
}

/// <summary>
/// Shared helpers of the parameter definition tools: data type and group names, project bindings, shared parameter files,
/// global parameter values, and the undo of these changes (<see cref="UndoOperationKind.RestoreParameterDefinition"/>).
/// </summary>
internal static class ParameterDefinitionSupport
{
    /// <summary>Key of the undo operation that restores a project parameter binding.</summary>
    public const string BindingKey = "binding";

    /// <summary>Key of the undo operation that restores a global parameter value.</summary>
    public const string GlobalValueKey = "globalValue";

    /// <summary>Key of the undo operation that restores a global parameter formula.</summary>
    public const string GlobalFormulaKey = "globalFormula";

    /// <summary>Key of the undo operation that restores the association of a parameter with a global parameter.</summary>
    public const string AssociationKey = "association";

    /// <summary>Gets the spec id of a data type short name.</summary>
    /// <param name="name">Short name (validated by <c>ParameterDefinitionRules</c>).</param>
    /// <returns>The spec id.</returns>
    public static ForgeTypeId DataTypeId(string name) => name switch
    {
        "text" => SpecTypeId.String.Text,
        "multiline_text" => SpecTypeId.String.MultilineText,
        "integer" => SpecTypeId.Int.Integer,
        "number" => SpecTypeId.Number,
        "length" => SpecTypeId.Length,
        "area" => SpecTypeId.Area,
        "volume" => SpecTypeId.Volume,
        "angle" => SpecTypeId.Angle,
        "yes_no" => SpecTypeId.Boolean.YesNo,
        "url" => SpecTypeId.String.Url,
        "material" => SpecTypeId.Reference.Material,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown data type short name."),
    };

    /// <summary>Gets the short name of a data type, or its raw spec id when it has none.</summary>
    /// <param name="id">Spec id of a definition.</param>
    /// <returns>The short name or the raw id.</returns>
    public static string DataTypeName(ForgeTypeId? id)
    {
        if (id is null || id.Empty())
        {
            return string.Empty;
        }

        foreach (string name in ParameterVocabulary.DataTypes)
        {
            if (NameEquals(id, DataTypeId(name)))
            {
                return name;
            }
        }

        return id.TypeId;
    }

    /// <summary>Gets the group id of a group short name.</summary>
    /// <param name="name">Short name (validated by <c>ParameterDefinitionRules</c>).</param>
    /// <returns>The group id.</returns>
    public static ForgeTypeId GroupId(string name) => name switch
    {
        "identity_data" => GroupTypeId.IdentityData,
        "data" => GroupTypeId.Data,
        "general" => GroupTypeId.General,
        "text" => GroupTypeId.Text,
        "constraints" => GroupTypeId.Constraints,
        "construction" => GroupTypeId.Construction,
        "graphics" => GroupTypeId.Graphics,
        "materials" => GroupTypeId.Materials,
        "phasing" => GroupTypeId.Phasing,
        "structural" => GroupTypeId.Structural,
        "mechanical" => GroupTypeId.Mechanical,
        "electrical" => GroupTypeId.Electrical,
        "plumbing" => GroupTypeId.Plumbing,
        "fire_protection" => GroupTypeId.FireProtection,
        "visibility" => GroupTypeId.Visibility,
        "ifc" => GroupTypeId.Ifc,
        "pattern" => GroupTypeId.Pattern,
        "green_building" => GroupTypeId.GreenBuilding,
        "title" => GroupTypeId.Title,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown group short name."),
    };

    /// <summary>Gets the short name of a parameter group, or its raw id when it has none.</summary>
    /// <param name="id">Group id of a definition.</param>
    /// <returns>The short name or the raw id.</returns>
    public static string GroupName(ForgeTypeId? id)
    {
        if (id is null || id.Empty())
        {
            return string.Empty;
        }

        foreach (string name in ParameterVocabulary.Groups)
        {
            if (NameEquals(id, GroupId(name)))
            {
                return name;
            }
        }

        return id.TypeId;
    }

    /// <summary>Reads every project parameter binding of the document.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The bindings, in Revit's order.</returns>
    public static List<ProjectBinding> ReadBindings(Document document)
    {
        var bindings = new List<ProjectBinding>();
        DefinitionBindingMapIterator iterator = document.ParameterBindings.ForwardIterator();
        iterator.Reset();
        while (iterator.MoveNext())
        {
            if (iterator.Key is InternalDefinition definition && iterator.Current is ElementBinding binding)
            {
                bindings.Add(new ProjectBinding(definition, binding, document.GetElement(definition.Id) as ParameterElement));
            }
        }

        return bindings;
    }

    /// <summary>Finds an existing project parameter by element id, GUID or name; throws when it is not found or ambiguous.</summary>
    /// <param name="document">The document.</param>
    /// <param name="parameterId">Element id of the parameter, or null.</param>
    /// <param name="guid">GUID of a shared parameter, or null.</param>
    /// <param name="name">Name of the parameter, or null.</param>
    /// <returns>The binding.</returns>
    public static ProjectBinding FindBinding(Document document, long? parameterId, string? guid, string? name)
    {
        List<ProjectBinding> all = ReadBindings(document);
        IEnumerable<ProjectBinding> found;
        if (parameterId is > 0)
        {
            found = all.Where(b => b.Element is not null && RevitElements.ToInt64(b.Element.Id) == parameterId.Value);
        }
        else if (!string.IsNullOrWhiteSpace(guid))
        {
            Guid parsed = BIMproxy.Core.Parameters.ParameterDefinitionRules.ParseGuid(guid);
            found = all.Where(b => b.SharedGuid == parsed);
        }
        else if (!string.IsNullOrWhiteSpace(name))
        {
            string trimmed = name!.Trim();
            found = all.Where(b => string.Equals(b.Definition.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Say which project parameter: 'name', 'guid' or 'parameterId'.",
                "Call list_parameter_definitions to find it.");
        }

        List<ProjectBinding> matches = found.ToList();
        if (matches.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "No project parameter matches.",
                "Call list_parameter_definitions to see the project parameters (built-in parameters are not listed).");
        }

        if (matches.Count > 1)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Several project parameters have this name.",
                "Pass 'parameterId' or 'guid' from list_parameter_definitions.");
        }

        return matches[0];
    }

    /// <summary>Resolves category ids or names to categories of the document that accept bound parameters.</summary>
    /// <param name="document">The document.</param>
    /// <param name="catalog">Category catalog.</param>
    /// <param name="categories">Category identifiers (validated).</param>
    /// <returns>The categories.</returns>
    public static List<Category> ResolveCategories(Document document, CategoryCatalog catalog, IReadOnlyList<string> categories)
    {
        var result = new List<Category>(categories.Count);
        var seen = new HashSet<long>();
        foreach (string input in categories)
        {
            BuiltInCategory builtIn = catalog.ResolveOrThrow(input);

            // Category.GetCategory(Document, BuiltInCategory): since Revit 2016.
            Category? category = Category.GetCategory(document, builtIn);

            // Category.AllowsBoundParameters: since Revit 2009.
            if (category is null || !category.AllowsBoundParameters)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A parameter cannot be bound to the category '" + builtIn + "'.",
                    "Use a model, annotation or analytical category that has elements, such as OST_Walls or OST_Doors (see list_categories).");
            }

            if (seen.Add(RevitElements.ToInt64(category.Id)))
            {
                result.Add(category);
            }
        }

        return result;
    }

    /// <summary>Builds an instance or type binding to categories.</summary>
    /// <param name="document">The document.</param>
    /// <param name="instance">True for an instance binding.</param>
    /// <param name="categories">The categories.</param>
    /// <returns>The binding.</returns>
    public static ElementBinding MakeBinding(Document document, bool instance, IEnumerable<Category> categories)
    {
        // Application.Create.NewCategorySet / NewInstanceBinding / NewTypeBinding: since Revit 2009.
        CategorySet set = document.Application.Create.NewCategorySet();
        foreach (Category category in categories)
        {
            _ = set.Insert(category);
        }

        return instance ? document.Application.Create.NewInstanceBinding(set) : document.Application.Create.NewTypeBinding(set);
    }

    /// <summary>Binds a shared parameter definition to categories in its own transaction and records the created parameter.</summary>
    /// <typeparam name="TRequest">Write request type.</typeparam>
    /// <param name="context">Write context.</param>
    /// <param name="definition">The definition, from an open shared parameter file.</param>
    /// <param name="instance">True for an instance parameter.</param>
    /// <param name="categories">The categories.</param>
    /// <param name="group">Parameter group id.</param>
    /// <returns>The shared parameter element that now exists in the project.</returns>
    public static SharedParameterElement InsertBinding<TRequest>(
        WriteContext<TRequest> context,
        ExternalDefinition definition,
        bool instance,
        IReadOnlyList<Category> categories,
        ForgeTypeId group)
        where TRequest : BIMproxy.Contracts.Requests.WriteRequest
    {
        Document document = context.Document.Document;
        SharedParameterElement created = context.Transaction("BIMproxy: bind shared parameter", () =>
        {
            ElementBinding binding = MakeBinding(document, instance, categories);

            // BindingMap.Insert(Definition, Binding, ForgeTypeId): since Revit 2022.
            if (!document.ParameterBindings.Insert(definition, binding, group))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to bind this parameter.",
                    "Check that no other parameter with the same name or GUID exists in the project (list_parameter_definitions).");
            }

            // SharedParameterElement.Lookup(Document, Guid): since Revit 2016.
            return SharedParameterElement.Lookup(document, definition.GUID)
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "The parameter was bound but Revit did not report it.", "Call list_parameter_definitions to check.");
        });

        context.RecordCreated(created);
        return created;
    }

    /// <summary>Gets the categories of a binding.</summary>
    /// <param name="binding">The binding.</param>
    /// <returns>The categories, ordered by id.</returns>
    public static List<Category> CategoriesOf(ElementBinding binding) =>
        binding.Categories.Cast<Category>().OrderBy(c => RevitElements.ToInt64(c.Id)).ToList();

    /// <summary>Opens a shared parameter file for the time of a scope, restoring the user's shared parameter file afterwards.</summary>
    /// <param name="application">The Revit application.</param>
    /// <param name="fullPath">Full path of the file (inside an allowed folder).</param>
    /// <param name="create">True to create the file when it is missing.</param>
    /// <param name="created">True when the file was created by this call.</param>
    /// <returns>The scope.</returns>
    public static SharedFileScope OpenFile(Autodesk.Revit.ApplicationServices.Application application, string fullPath, bool create, out bool created)
    {
        created = false;
        if (!System.IO.File.Exists(fullPath))
        {
            if (!create)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The shared parameter file does not exist.",
                    "Check the 'path' (call manage_shared_parameters with operation 'create' to make a file).");
            }

            string? directory = System.IO.Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                _ = System.IO.Directory.CreateDirectory(directory);
            }

            System.IO.File.WriteAllText(fullPath, string.Empty);
            created = true;
        }
        else
        {
            RequireSharedFileHeader(fullPath);
        }

        try
        {
            return new SharedFileScope(application, fullPath);
        }
        catch when (created)
        {
            // The file was made by this call and nothing was written to it yet: do not leave an empty file behind.
            DeleteQuietly(fullPath);
            throw;
        }
    }

    /// <summary>Deletes a file; a file that cannot be deleted is left (it is only clutter).</summary>
    /// <param name="fullPath">Full path of the file.</param>
    public static void DeleteQuietly(string fullPath)
    {
        try
        {
            System.IO.File.Delete(fullPath);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // A locked or read-only leftover must not hide the real error.
            return;
        }
    }

    private static void RequireSharedFileHeader(string fullPath)
    {
        string start;
        try
        {
            using var reader = new System.IO.StreamReader(fullPath, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[512];
            int read = reader.Read(buffer, 0, buffer.Length);
            start = new string(buffer, 0, read);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The shared parameter file cannot be read.",
                "Check that the file is not locked by another program, then retry.",
                ex);
        }

        if (!BIMproxy.Core.Parameters.ParameterDefinitionRules.LooksLikeSharedParameterFile(start))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This '.txt' file is not a Revit shared parameter file.",
                "Pass a file made by Revit or by manage_shared_parameters (it starts with '# This is a Revit shared parameter file.'), or a new file name.");
        }
    }

    /// <summary>Lists the definitions of an open shared parameter file (all groups).</summary>
    /// <param name="file">The file.</param>
    /// <returns>The definitions with their group name.</returns>
    public static List<(string Group, ExternalDefinition Definition)> ReadDefinitions(DefinitionFile file)
    {
        var all = new List<(string, ExternalDefinition)>();
        foreach (DefinitionGroup group in file.Groups)
        {
            foreach (Definition definition in group.Definitions)
            {
                if (definition is ExternalDefinition external)
                {
                    all.Add((group.Name, external));
                }
            }
        }

        return all;
    }

    /// <summary>Finds a definition of a file by GUID or by name (optionally inside a group).</summary>
    /// <param name="file">The file.</param>
    /// <param name="guid">GUID, or null.</param>
    /// <param name="name">Name, or null.</param>
    /// <param name="fileGroup">Group name restricting the search by name, or null.</param>
    /// <returns>The definition, or null when there is none.</returns>
    public static ExternalDefinition? FindDefinition(DefinitionFile file, string? guid, string? name, string? fileGroup)
    {
        List<(string Group, ExternalDefinition Definition)> all = ReadDefinitions(file);
        if (!string.IsNullOrWhiteSpace(guid))
        {
            Guid parsed = BIMproxy.Core.Parameters.ParameterDefinitionRules.ParseGuid(guid);
            return all.Select(a => a.Definition).FirstOrDefault(d => d.GUID == parsed);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string trimmed = name!.Trim();
        return all
            .Where(a => string.IsNullOrWhiteSpace(fileGroup) || string.Equals(a.Group, fileGroup!.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Definition)
            .FirstOrDefault(d => string.Equals(d.Name, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Adds a definition (and its group when missing) to an open shared parameter file.</summary>
    /// <param name="file">The file.</param>
    /// <param name="fileGroup">Name of the group.</param>
    /// <param name="name">Name of the definition.</param>
    /// <param name="dataType">Short data type name.</param>
    /// <param name="guid">Explicit GUID, or null for a new one.</param>
    /// <returns>The new definition.</returns>
    public static ExternalDefinition CreateDefinition(DefinitionFile file, string fileGroup, string name, string dataType, Guid? guid)
    {
        DefinitionGroup? group = file.Groups.FirstOrDefault(g => string.Equals(g.Name, fileGroup, StringComparison.OrdinalIgnoreCase));
        group ??= file.Groups.Create(fileGroup);

        // ExternalDefinitionCreationOptions(string, ForgeTypeId): since Revit 2022.
        var options = new ExternalDefinitionCreationOptions(name, DataTypeId(dataType));
        if (guid is not null)
        {
            options.GUID = guid.Value;
        }

        try
        {
            return group.Definitions.Create(options) as ExternalDefinition
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not create the definition.", "Check that the shared parameter file is a valid, writable file.");
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused to create this definition.",
                "Check that the name is not already used in the shared parameter file and has no forbidden character.",
                ex);
        }
    }

    /// <summary>Gets the display text of a global parameter value, in metres, square metres, cubic metres or degrees.</summary>
    /// <param name="value">The value, or null.</param>
    /// <param name="dataType">Data type of the parameter.</param>
    /// <returns>The text, or null when there is no value.</returns>
    public static string? DisplayValue(ParameterValue? value, ForgeTypeId dataType)
    {
        switch (value)
        {
            case StringParameterValue text:
                return text.Value;
            case IntegerParameterValue whole:
                return DataTypeName(dataType) == "yes_no"
                    ? (whole.Value != 0 ? "true" : "false")
                    : whole.Value.ToString(CultureInfo.InvariantCulture);
            case DoubleParameterValue real:
                double shown = DataTypeName(dataType) switch
                {
                    "length" => UnitUtils.ConvertFromInternalUnits(real.Value, UnitTypeId.Meters),
                    "area" => UnitUtils.ConvertFromInternalUnits(real.Value, UnitTypeId.SquareMeters),
                    "volume" => UnitUtils.ConvertFromInternalUnits(real.Value, UnitTypeId.CubicMeters),
                    "angle" => UnitUtils.ConvertFromInternalUnits(real.Value, UnitTypeId.Degrees),
                    _ => real.Value,
                };
                return shown.ToString("0.######", CultureInfo.InvariantCulture);
            default:
                return null;
        }
    }

    /// <summary>Converts a JSON value to the Revit value of a global parameter of the given data type.</summary>
    /// <param name="value">The JSON value.</param>
    /// <param name="dataType">Data type of the parameter.</param>
    /// <returns>The Revit value, in internal units.</returns>
    public static ParameterValue ToParameterValue(JsonElement value, ForgeTypeId dataType)
    {
        string kind = DataTypeName(dataType);
        switch (kind)
        {
            case "text":
                if (value.ValueKind == JsonValueKind.String)
                {
                    return new StringParameterValue(value.GetString() ?? string.Empty);
                }

                break;
            case "integer":
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int whole))
                {
                    return new IntegerParameterValue(whole);
                }

                break;
            case "yes_no":
                if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    return new IntegerParameterValue(value.ValueKind == JsonValueKind.True ? 1 : 0);
                }

                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int flag) && flag is 0 or 1)
                {
                    return new IntegerParameterValue(flag);
                }

                break;
            case "number":
            case "length":
            case "area":
            case "volume":
            case "angle":
                if (value.ValueKind == JsonValueKind.Number)
                {
                    double number = value.GetDouble();
                    double internalValue = kind switch
                    {
                        "length" => UnitUtils.ConvertToInternalUnits(number, UnitTypeId.Meters),
                        "area" => UnitUtils.ConvertToInternalUnits(number, UnitTypeId.SquareMeters),
                        "volume" => UnitUtils.ConvertToInternalUnits(number, UnitTypeId.CubicMeters),
                        "angle" => UnitUtils.ConvertToInternalUnits(number, UnitTypeId.Degrees),
                        _ => number,
                    };
                    return new DoubleParameterValue(internalValue);
                }

                break;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "'value' does not fit the data type of the global parameter.",
            "Pass a string for text, an integer for integer, true or false for yes_no, and a number (m, m2, m3, degrees) for number, length, area, volume and angle.");
    }

    /// <summary>Builds the undo operation that restores a project parameter binding.</summary>
    /// <param name="binding">The binding before the change.</param>
    /// <returns>The operation.</returns>
    public static UndoOperation CaptureBinding(ProjectBinding binding)
    {
        ParameterElement element = binding.Element ?? throw new InvalidOperationException("A project parameter without an element cannot be restored.");
        string ids = string.Join(",", CategoriesOf(binding.Binding).Select(c => RevitElements.ToInt64(c.Id).ToString(CultureInfo.InvariantCulture)));
        string state = (binding.IsInstance ? "instance" : "type") + ";" + binding.Definition.GetGroupTypeId().TypeId + ";" + ids;
        return new UndoOperation(
            RevitElements.ToInt64(element.Id),
            element.UniqueId,
            UndoOperationKind.RestoreParameterDefinition,
            BindingKey,
            ValueKind: UndoValueKind.Text,
            StringValue: state);
    }

    /// <summary>Builds the undo operation that restores the value of a global parameter.</summary>
    /// <param name="parameter">The global parameter before the change.</param>
    /// <returns>The operation, or null when the value has no typed form to restore.</returns>
    public static UndoOperation? CaptureGlobalValue(GlobalParameter parameter)
    {
        long id = RevitElements.ToInt64(parameter.Id);
        return parameter.GetValue() switch
        {
            StringParameterValue text => new UndoOperation(id, parameter.UniqueId, UndoOperationKind.RestoreParameterDefinition, GlobalValueKey, ValueKind: UndoValueKind.Text, StringValue: text.Value ?? string.Empty),
            IntegerParameterValue whole => new UndoOperation(id, parameter.UniqueId, UndoOperationKind.RestoreParameterDefinition, GlobalValueKey, ValueKind: UndoValueKind.WholeNumber, IntValue: whole.Value),
            DoubleParameterValue real => new UndoOperation(id, parameter.UniqueId, UndoOperationKind.RestoreParameterDefinition, GlobalValueKey, ValueKind: UndoValueKind.RealNumber, DoubleValue: real.Value),
            _ => null,
        };
    }

    /// <summary>Builds the undo operation that restores the formula of a global parameter.</summary>
    /// <param name="parameter">The global parameter before the change.</param>
    /// <returns>The operation.</returns>
    public static UndoOperation CaptureGlobalFormula(GlobalParameter parameter) =>
        new(
            RevitElements.ToInt64(parameter.Id),
            parameter.UniqueId,
            UndoOperationKind.RestoreParameterDefinition,
            GlobalFormulaKey,
            ValueKind: UndoValueKind.Text,
            StringValue: parameter.GetFormula() ?? string.Empty);

    /// <summary>Builds the undo operation that restores the association of a parameter with a global parameter.</summary>
    /// <param name="owner">Element that owns the parameter.</param>
    /// <param name="parameterKey">Canonical key of the parameter.</param>
    /// <param name="previous">Global parameter the parameter is associated with before the change, or invalid.</param>
    /// <returns>The operation.</returns>
    public static UndoOperation CaptureAssociation(Element owner, string parameterKey, ElementId previous) =>
        new(
            RevitElements.ToInt64(owner.Id),
            owner.UniqueId,
            UndoOperationKind.RestoreParameterDefinition,
            AssociationKey,
            ValueKind: UndoValueKind.Text,
            StringValue: parameterKey,
            ElementIdValue: previous == ElementId.InvalidElementId ? -1L : RevitElements.ToInt64(previous));

    /// <summary>Applies one recorded parameter definition undo operation.</summary>
    /// <param name="document">The document.</param>
    /// <param name="element">The element of the operation.</param>
    /// <param name="op">The recorded operation.</param>
    /// <param name="resolver">Parameter resolver (for the association).</param>
    public static void Undo(Document document, Element element, UndoOperation op, ElementParameterResolver resolver)
    {
        switch (op.ParameterKey)
        {
            case BindingKey:
                UndoBinding(document, element, op);
                break;
            case GlobalValueKey:
                if (element is GlobalParameter valueTarget && string.IsNullOrEmpty(valueTarget.GetFormula()))
                {
                    ParameterValue? previous = op.ValueKind switch
                    {
                        UndoValueKind.Text => new StringParameterValue(op.StringValue ?? string.Empty),
                        UndoValueKind.WholeNumber when op.IntValue is { } whole => new IntegerParameterValue(whole),
                        UndoValueKind.RealNumber when op.DoubleValue is { } real => new DoubleParameterValue(real),
                        _ => null,
                    };
                    if (previous is not null)
                    {
                        valueTarget.SetValue(previous);
                    }
                }

                break;
            case GlobalFormulaKey:
                if (element is GlobalParameter formulaTarget)
                {
                    string formula = op.StringValue ?? string.Empty;
                    if (!string.Equals(formulaTarget.GetFormula() ?? string.Empty, formula, StringComparison.Ordinal))
                    {
                        formulaTarget.SetFormula(formula);
                    }
                }

                break;
            case AssociationKey:
                UndoAssociation(element, op, resolver);
                break;
        }
    }

    private static void UndoBinding(Document document, Element element, UndoOperation op)
    {
        if (element is not ParameterElement parameterElement || parameterElement.GetDefinition() is not InternalDefinition definition)
        {
            return;
        }

        string[] parts = (op.StringValue ?? string.Empty).Split(';');
        if (parts.Length != 3)
        {
            return;
        }

        var categories = new List<Category>();
        foreach (string part in parts[2].Split([','], StringSplitOptions.RemoveEmptyEntries))
        {
            if (long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value)
                && Category.GetCategory(document, new ElementId(value)) is { } category)
            {
                categories.Add(category);
            }
        }

        ElementBinding binding = MakeBinding(document, string.Equals(parts[0], "instance", StringComparison.Ordinal), categories);

        // BindingMap.ReInsert(Definition, Binding, ForgeTypeId): since Revit 2022.
        if (!document.ParameterBindings.ReInsert(definition, binding, new ForgeTypeId(parts[1])))
        {
            throw new BimproxyException(
                ErrorCodes.UndoConflict,
                "Revit refused to restore the previous binding of the parameter.",
                UndoConflictEvaluator.CtrlZHint);
        }
    }

    private static void UndoAssociation(Element element, UndoOperation op, ElementParameterResolver resolver)
    {
        if (string.IsNullOrEmpty(op.StringValue))
        {
            return;
        }

        List<ParameterSlot> slots = resolver.ResolveRequested(element, elementType: null, [op.StringValue!]);

        // Parameter.GetAssociatedGlobalParameter, AssociateWithGlobalParameter, DissociateFromGlobalParameter: since Revit 2016.
        Parameter parameter = slots[0].Parameter;
        ElementId current = parameter.GetAssociatedGlobalParameter();
        long wanted = op.ElementIdValue ?? -1L;
        if (wanted <= 0)
        {
            if (current != ElementId.InvalidElementId)
            {
                parameter.DissociateFromGlobalParameter();
            }

            return;
        }

        if (RevitElements.ToInt64(current) != wanted)
        {
            if (current != ElementId.InvalidElementId)
            {
                parameter.DissociateFromGlobalParameter();
            }

            parameter.AssociateWithGlobalParameter(new ElementId(wanted));
        }
    }

    private static bool NameEquals(ForgeTypeId left, ForgeTypeId right) =>
        string.Equals(StripVersion(left.TypeId), StripVersion(right.TypeId), StringComparison.Ordinal);

    private static string StripVersion(string typeId)
    {
        int dash = typeId.LastIndexOf('-');
        return dash > 0 ? typeId.Substring(0, dash) : typeId;
    }

    /// <summary>A shared parameter file opened for the time of a scope.</summary>
    public sealed class SharedFileScope : IDisposable
    {
        private readonly Autodesk.Revit.ApplicationServices.Application _application;
        private readonly string _previous;

        internal SharedFileScope(Autodesk.Revit.ApplicationServices.Application application, string fullPath)
        {
            _application = application;
            _previous = application.SharedParametersFilename ?? string.Empty;

            // Application.SharedParametersFilename and OpenSharedParameterFile: since Revit 2009.
            DefinitionFile? opened;
            try
            {
                application.SharedParametersFilename = fullPath;
                opened = application.OpenSharedParameterFile();
            }
            catch
            {
                // Whatever Revit throws, the user's own shared parameter file setting comes back before the error goes up.
                Restore();
                throw;
            }

            if (opened is null)
            {
                Restore();
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit could not open this file as a shared parameter file.",
                    "Pass a '.txt' file made by Revit or by manage_shared_parameters.");
            }

            File = opened;
        }

        /// <summary>Gets the open file.</summary>
        public DefinitionFile File { get; }

        /// <inheritdoc />
        public void Dispose() => Restore();

        private void Restore()
        {
            try
            {
                _application.SharedParametersFilename = _previous;
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException)
            {
                // Revit refuses an empty previous value (the user had no shared parameter file). Never leave the allowed
                // folder's file set: point to an empty placeholder in BIMproxy's own temp folder instead.
                string placeholder = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BIMproxy",
                    "tmp",
                    "no-shared-parameters.txt");
                _ = System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(placeholder)!);
                if (!System.IO.File.Exists(placeholder))
                {
                    System.IO.File.WriteAllText(placeholder, string.Empty);
                }

                _application.SharedParametersFilename = placeholder;
                LogLocal("Revit refused an empty shared parameter file name: pointed to an empty placeholder in BIMproxy's temp folder.");
            }
        }

        private static void LogLocal(string message) =>
            Diagnostics.FileLoggerProvider.LogToDefault(Microsoft.Extensions.Logging.LogLevel.Warning, "SharedFileScope", message);
    }
}
