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
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Sheets;
using BIMproxy.Core.Content;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;
using ContractParameterValue = BIMproxy.Contracts.Model.ParameterValue;

namespace BIMproxy.Revit.Commands.Sheets;

/// <summary>Handler for <c>list_sheets</c>.</summary>
public sealed class ListSheetsHandler : RevitToolHandler<ListSheetsRequest, Page<SheetListItem>>
{
    private const int TitleBlockPageSize = 20;

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly ParameterReader _reader;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="reader">Typed parameter value reader.</param>
    public ListSheetsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, ParameterReader reader)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
        _reader = reader;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ListSheetsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListSheetsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListSheetsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<SheetListItem>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageSheetListItem;

    /// <inheritdoc />
    protected override Page<SheetListItem> Execute(ToolCall<ListSheetsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        if (toolCall.Request.IncludeTitleBlock && toolCall.Request.Limit is null)
        {
            // A title block read is about 40 times larger per sheet: a smaller default page (the maximum is unchanged).
            window = new PageWindow(window.Offset, TitleBlockPageSize);
        }

        Document doc = toolCall.Document.Document;

        List<ViewSheet> sheets = ViewReader.ReadSheets(doc)
            .OrderBy(sheet => sheet.SheetNumber, StringComparer.Ordinal)
            .ThenBy(sheet => RevitElements.ToInt64(sheet.Id))
            .ToList();

        bool includeTitleBlock = toolCall.Request.IncludeTitleBlock;
        return Paginator.Paginate(sheets, window, sheet =>
        {
            SheetInfo info = SheetWriteHelpers.ToSheetInfo(sheet, _text);
            TitleBlockInfo? titleBlock = null;
            if (includeTitleBlock)
            {
                toolCall.CancellationToken.ThrowIfCancellationRequested();
                titleBlock = ReadTitleBlock(doc, sheet);
            }

            return new SheetListItem(info.Element, info.Number, info.Name, info.IsPlaceholder, info.PlacedViewCount, titleBlock);
        });
    }

    private TitleBlockInfo ReadTitleBlock(Document doc, ViewSheet sheet)
    {
        FamilyInstance? titleBlock = SheetWriteHelpers.FindTitleBlock(doc, sheet);
        if (titleBlock is null)
        {
            return new TitleBlockInfo(null, null, [], ReadParameters(doc, sheet));
        }

        string typeName = doc.GetElement(titleBlock.GetTypeId()) is ElementType type
            ? type.FamilyName + " : " + type.Name
            : titleBlock.Name;
        return new TitleBlockInfo(
            RevitElements.ToRef(titleBlock),
            _text.Create(typeName, DataClass.Technical),
            ReadParameters(doc, titleBlock),
            ReadParameters(doc, sheet));
    }

    private List<ContractParameterValue> ReadParameters(Document doc, Element element)
    {
        // Instance parameters only; a parameter without a value is left out to keep the response small.
        var values = new List<ContractParameterValue>();
        foreach (ParameterSlot slot in ElementParameterResolver.CollectAll(element, null))
        {
            ContractParameterValue value = _reader.Read(doc, slot.Parameter, slot.IsInstance);
            if (value.Value is not null)
            {
                values.Add(value);
            }
        }

        return values;
    }
}
