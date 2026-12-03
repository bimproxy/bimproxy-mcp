// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Analysis;

/// <summary>Handler for <c>audit_families</c> (analysis, Read): loaded families, instances, unused types, flags.</summary>
public sealed class AuditFamiliesHandler : RevitToolHandler<AuditFamiliesRequest, AuditFamiliesResult>
{
    private const int DefaultManyTypes = 20;
    private const int UnusedTypesListed = 10;
    private const int CancellationStep = 500;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public AuditFamiliesHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => AnalysisTools.AuditFamilies;

    /// <inheritdoc />
    protected override JsonTypeInfo<AuditFamiliesRequest> RequestTypeInfo => ContractsJsonContext.Default.AuditFamiliesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<AuditFamiliesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseAuditFamiliesResult;

    /// <inheritdoc />
    protected override AuditFamiliesResult Execute(ToolCall<AuditFamiliesRequest> toolCall)
    {
        Document document = toolCall.Document.Document;
        AuditFamiliesRequest request = toolCall.Request;
        int top = AnalysisRules.ValidateTop(request.Top);
        int manyTypes = request.ManyTypesThreshold ?? DefaultManyTypes;
        if (manyTypes < 1)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'manyTypesThreshold' must be at least 1.", "Use a positive number of types.");
        }

        var instancesByType = new Dictionary<long, int>();
        var nestedByFamily = new Dictionary<long, int>();

        // A type is used when any element that is not a type has it as its type: family instances, but also tags, symbols
        // of annotation families and other elements typed by a family symbol. Types referenced only by a type parameter
        // are not detected.
        var usedTypes = new HashSet<long>();
        int visited = 0;
        using (var collector = new FilteredElementCollector(document))
        {
            foreach (Element element in collector.WhereElementIsNotElementType())
            {
                if (visited++ % CancellationStep == 0)
                {
                    toolCall.CancellationToken.ThrowIfCancellationRequested();
                }

                ElementId elementTypeId = element.GetTypeId();
                if (elementTypeId == ElementId.InvalidElementId)
                {
                    continue;
                }

                long typeId = RevitElements.ToInt64(elementTypeId);
                _ = usedTypes.Add(typeId);
                if (element is not FamilyInstance instance)
                {
                    continue;
                }

                instancesByType[typeId] = instancesByType.TryGetValue(typeId, out int count) ? count + 1 : 1;
                if (instance.SuperComponent is not null && instance.Symbol?.Family is { } family)
                {
                    long familyId = RevitElements.ToInt64(family.Id);
                    nestedByFamily[familyId] = nestedByFamily.TryGetValue(familyId, out int nested) ? nested + 1 : 1;
                }
            }
        }

        var rows = new List<Row>();
        using (var collector = new FilteredElementCollector(document))
        {
            foreach (Family family in collector.OfClass(typeof(Family)).Cast<Family>())
            {
                // Family.GetFamilySymbolIds and Family.IsInPlace: since Revit 2010.
                List<long> typeIds = family.GetFamilySymbolIds().Select(RevitElements.ToInt64).OrderBy(id => id).ToList();
                List<long> unused = typeIds.Where(id => !usedTypes.Contains(id)).ToList();
                long familyId = RevitElements.ToInt64(family.Id);
                rows.Add(new Row(
                    family,
                    typeIds.Count,
                    typeIds.Sum(id => instancesByType.TryGetValue(id, out int n) ? n : 0),
                    unused,
                    nestedByFamily.TryGetValue(familyId, out int nestedCount) ? nestedCount : 0));
            }
        }

        IReadOnlyList<Row> ordered = AnalysisRules.OrderFamilies(rows, request.Sort, r => r.Family.Name, r => r.TypeCount, r => r.InstanceCount, r => r.Unused.Count);
        List<FamilyAudit> items = ordered.Take(top).Select(r => new FamilyAudit(
            RevitElements.ToRef(r.Family),
            _text.Create(r.Family.Name, DataClass.Technical),
            r.Family.FamilyCategory is { } category ? _text.Create(category.Name, DataClass.Technical) : null,
            r.TypeCount,
            r.InstanceCount,
            r.Unused.Count,
            r.Unused.Take(UnusedTypesListed).ToList(),
            r.Family.IsInPlace,
            r.Family.get_Parameter(BuiltInParameter.FAMILY_SHARED)?.AsInteger() == 1,
            r.Nested,
            r.TypeCount > manyTypes)).ToList();

        return new AuditFamiliesResult(
            rows.Count,
            rows.Sum(r => r.TypeCount),
            rows.Sum(r => r.Unused.Count),
            rows.Count(r => r.Family.IsInPlace),
            rows.Count(r => r.TypeCount > manyTypes),
            items);
    }

    private sealed record Row(Family Family, int TypeCount, int InstanceCount, List<long> Unused, int Nested);
}
