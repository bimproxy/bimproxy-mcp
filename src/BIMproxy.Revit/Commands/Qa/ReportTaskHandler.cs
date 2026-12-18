// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Qa;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Reports;
using BIMproxy.Revit.Privacy;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Qa;

/// <summary>
/// <c>report_task</c> (qa, View risk): keeps the report of a task for the panel. It opens no transaction, so the model
/// version and the undo list do not change. The text is stored as received; nothing of it goes back to the AI.
/// </summary>
public sealed class ReportTaskHandler : RevitToolHandler<ReportTaskRequest, ReportTaskResult>
{
    private const int MaxUnresolvedReturned = 100;

    private readonly IReportStore _reports;

    /// <summary>Initializes a new instance.</summary>
    public ReportTaskHandler(ToolHandlerServices services, IReportStore reports)
        : base(services)
    {
        _reports = reports ?? throw new ArgumentNullException(nameof(reports));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ReportTaskTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ReportTaskRequest> RequestTypeInfo => ContractsJsonContext.Default.ReportTaskRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ReportTaskResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseReportTaskResult;

    /// <inheritdoc />
    protected override ReportTaskResult Execute(ToolCall<ReportTaskRequest> toolCall)
    {
        ReportTaskRequest request = toolCall.Request;
        string taskId = (request.TaskId ?? string.Empty).Trim();
        if (taskId.Length is 0 or > ReportLimits.MaxTaskIdLength)
        {
            throw Invalid("'taskId' must hold 1 to " + ReportLimits.MaxTaskIdLength + " characters.");
        }

        string title = OneLine(request.Title);
        if (title.Length is 0 or > ReportLimits.MaxTitleLength)
        {
            throw Invalid("'title' must hold 1 to " + ReportLimits.MaxTitleLength + " characters.");
        }

        string summary = OneLine(request.Summary);
        if (summary.Length is 0 or > ReportLimits.MaxSummaryLength)
        {
            throw Invalid("'summary' must be one line of 1 to " + ReportLimits.MaxSummaryLength + " characters.");
        }

        if (!ReportOutcomes.TryParse(request.Outcome, out ReportOutcome outcome))
        {
            throw Invalid("'outcome' must be one of: " + string.Join(", ", ReportOutcomes.Names) + ".");
        }

        string body = request.Body ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(body) > ReportLimits.MaxBodyBytes)
        {
            throw Invalid("'body' is longer than " + ReportLimits.MaxBodyBytes / 1024 + " KB.");
        }

        Document document = toolCall.Document.Document;
        List<long> unresolved = ReportMarkdown.ElementIds(ReportMarkdown.Parse(body))
            .Where(id => document.GetElement(new ElementId(id)) is null)
            .ToList();

        TaskReport report = _reports.Put(SensitiveValueHarvester.ProjectKeyOf(document), taskId, title, outcome, summary, body);
        return new ReportTaskResult(report.Id, unresolved.Take(MaxUnresolvedReturned).ToList(), unresolved.Count);
    }

    private static string OneLine(string? text) =>
        string.Join(" ", (text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).Where(line => line.Length > 0));

    private static BimproxyException Invalid(string message) =>
        new(ErrorCodes.InvalidArguments, message, "Fix the argument and call report_task again.");
}
