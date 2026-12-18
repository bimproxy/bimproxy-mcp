// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>Handler for <c>manage_energy_settings</c> (documents, Write): reads and changes the energy settings of the project.</summary>
public sealed class ManageEnergySettingsHandler : RevitWriteHandler<ManageEnergySettingsRequest, ManageEnergySettingsResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageEnergySettingsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ManageEnergySettingsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageEnergySettingsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageEnergySettingsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageEnergySettingsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageEnergySettingsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageEnergySettingsRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        if (prepared.Operation == EnergySettingsOperations.List)
        {
            return new WritePlan(0, 0, 0, DeletedElementKinds.None, "List the energy settings.");
        }

        return new WritePlan(
            0,
            prepared.Changes.Count > 0 ? 1 : 0,
            0,
            DeletedElementKinds.None,
            prepared.Changes.Count > 0 ? "Change the energy settings of the project." : "The energy settings already have these values.");
    }

    /// <inheritdoc />
    protected override ManageEnergySettingsResult Apply(WriteContext<ManageEnergySettingsRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        EnergyDataSettings settings = prepared.Element;
        if (prepared.Changes.Count > 0)
        {
            context.EnsureEditable(settings);
            try
            {
                context.Transaction("BIMproxy: change energy settings", () =>
                {
                    foreach (Change change in prepared.Changes)
                    {
                        context.RecordUndoOperation(new UndoOperation(
                            RevitElements.ToInt64(settings.Id),
                            settings.UniqueId,
                            UndoOperationKind.RestoreEnergySettings,
                            ParameterKey: change.Setting.Name,
                            StringValue: change.Before));
                        change.Setting.Write(document, settings, change.After);
                        context.RecordChange(settings.Id, "energy." + change.Setting.Name, Text(change.Before), Text(change.After));
                    }

                    context.RecordModified(settings);
                });
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw Refused(ex);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw Refused(ex);
            }
        }

        IEnumerable<EnergySetting> shown = prepared.Operation == EnergySettingsOperations.Set
            ? prepared.Changes.Select(static c => c.Setting).Concat(prepared.Unchanged)
            : prepared.Listed;
        bool detail = prepared.Operation == EnergySettingsOperations.List && prepared.Listed.Count == 1;
        return new ManageEnergySettingsResult(
            prepared.Operation,
            [.. shown.Select(s => new EnergySettingInfo(s.Name, s.Type, s.Read(document, settings), s.Unit, detail ? s.Choices(document) : null))],
            [.. prepared.Changes.Select(static c => c.Setting.Name)]);
    }

    private static BimproxyException Refused(Exception ex) =>
        new(
            ErrorCodes.InvalidArguments,
            "Revit refused an energy setting: " + RevitMessage.Of(ex),
            "Check the value against the range of the setting (percentages from 0 to 0.95, lengths of 0 or more); some settings only apply to one analysis type.",
            ex);

    private ParameterData Text(string value) => ParameterData.FromText(_text.Create(value, DataClass.Technical));

    private static Prepared Prepare(Document document, ManageEnergySettingsRequest request)
    {
        EnergyDataSettings element = EnergySettingsSupport.Of(document)
            ?? throw new BimproxyException(ErrorCodes.WrongDocumentKind, "The document has no energy settings.", "Use a project document, not a family.");
        string operation = request.Operation ?? EnergySettingsOperations.List;
        if (operation == EnergySettingsOperations.List)
        {
            IReadOnlyList<EnergySetting> listed = EnergySettingsSupport.All;
            if (!string.IsNullOrWhiteSpace(request.Name))
            {
                listed = [Require(request.Name!)];
            }

            return new Prepared(operation, element, listed, [], []);
        }

        if (operation != EnergySettingsOperations.Set)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown operation.", "Use 'list' or 'set'.");
        }

        if (request.Values is not { Count: > 0 } values)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'values' is required to set energy settings.", "Pass 1 to 30 settings with their values (see the list).");
        }

        var changes = new List<Change>();
        var unchanged = new List<EnergySetting>();
        foreach (EnergySettingEdit edit in values)
        {
            EnergySetting setting = Require(edit.Name);
            if (changes.Any(c => c.Setting == setting) || unchanged.Contains(setting))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A setting is given twice.", "Give each setting once.");
            }

            string after = setting.Canonical(document, edit.Value);
            string before = setting.Read(document, element);
            if (string.Equals(before, after, StringComparison.Ordinal) || (setting.Type == "number" && NumbersEqual(before, after)))
            {
                unchanged.Add(setting);
            }
            else
            {
                changes.Add(new Change(setting, before, after));
            }
        }

        return new Prepared(operation, element, [], changes, unchanged);
    }

    private static bool NumbersEqual(string a, string b) =>
        double.TryParse(a, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double x)
        && double.TryParse(b, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double y)
        && Math.Abs(x - y) < 1e-6;

    private static EnergySetting Require(string name) =>
        EnergySettingsSupport.Find(name)
        ?? throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Unknown energy setting '" + name + "'.",
            "Use a setting name from the list.",
            ErrorDetails.Technical(("validValues", string.Join(", ", EnergySettingsSupport.Names))));

    private sealed record Change(EnergySetting Setting, string Before, string After);

    private sealed record Prepared(
        string Operation,
        EnergyDataSettings Element,
        IReadOnlyList<EnergySetting> Listed,
        List<Change> Changes,
        List<EnergySetting> Unchanged);
}
