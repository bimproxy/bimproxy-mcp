// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Expert;
using BIMproxy.Revit.LiveView;
using BIMproxy.Revit.Privacy;
using BIMproxy.Revit.Verification;

namespace BIMproxy.Revit.Tools;

/// <summary>Outcome of a handler: the exact MCP result and the document it concerned.</summary>
public sealed record ToolOutcome(
    ToolCallResult Result,
    DocumentRef? Document,
    string PrivacyLevel,
    string? ProjectKey = null,
    IReadOnlyList<ElementRef>? AffectedElements = null,
    string? Approval = null);

/// <summary>A tool implementation running on Revit's main thread. One handler per tool, small and focused.</summary>
public interface IRevitToolHandler
{
    /// <summary>Gets the descriptor of the tool.</summary>
    ToolDescriptor Descriptor { get; }

    /// <summary>Executes the tool. Called by the dispatcher, on Revit's main thread only.</summary>
    ToolOutcome Execute(
        UIApplication app,
        JsonElement arguments,
        string callId,
        CancellationToken cancellationToken,
        Action<int, int>? reportProgress = null,
        string? mcpSessionId = null);
}

/// <summary>Services every handler needs, grouped to keep constructors short.</summary>
public sealed record ToolHandlerServices(
    DocumentResolver Documents,
    ModelVersionTracker Versions,
    IEgressFilterFactory Egress,
    RevitStateGuard StateGuard,
    SensitiveValueHarvester Harvester,
    BimproxySettingsStore Settings,
    IUndoStore UndoStore,
    LiveViewController? LiveView = null,
    ApprovalStateMachine? Approvals = null,
    OneShotRevealStore? Reveals = null,
    WriteSafetyState? Safety = null,
    DialogAnswerService? Dialogs = null,
    WriteCheckService? Checks = null,
    PendingChangesRecorder? Pending = null);

/// <summary>
/// Base class of document tools: strict argument parsing, document resolution, envelope building. Derived classes only
/// implement <c>Execute(ToolCall)</c>.
/// </summary>
public abstract class RevitToolHandler<TRequest, TData> : IRevitToolHandler
    where TRequest : DocumentRequest
{
    private readonly ToolHandlerServices _services;

    /// <summary>Initializes a new instance.</summary>
    protected RevitToolHandler(ToolHandlerServices services)
    {
        _services = services;
    }

    /// <inheritdoc />
    public abstract ToolDescriptor Descriptor { get; }

    /// <summary>Gets the source-generated metadata of the arguments.</summary>
    protected abstract JsonTypeInfo<TRequest> RequestTypeInfo { get; }

    /// <summary>Gets the source-generated metadata of the response envelope.</summary>
    protected abstract JsonTypeInfo<ToolResponse<TData>> ResponseTypeInfo { get; }

    /// <summary>Gets the shared handler services.</summary>
    protected ToolHandlerServices Services => _services;

    /// <summary>Gets the units of the numeric values of the response; null when none.</summary>
    protected virtual UnitsInfo? Units => null;

    /// <inheritdoc />
    public ToolOutcome Execute(
        UIApplication app,
        JsonElement arguments,
        string callId,
        CancellationToken cancellationToken,
        Action<int, int>? reportProgress = null,
        string? mcpSessionId = null)
    {
        TRequest request = Parse(arguments);
        ResolvedDocument document = _services.Documents.Resolve(app, request.DocumentId);
        cancellationToken.ThrowIfCancellationRequested();
        _services.StateGuard.EnsureReady(document, Descriptor);

        // Sensitive values are known before the first read of this document, so they never reach the AI.
        _services.Harvester.EnsureHarvested(document);

        var warnings = new List<ToolWarning>();
        string projectKey = SensitiveValueHarvester.ProjectKeyOf(document.Document);
        EgressFilter egress = _services.Egress.ForProject(projectKey);
        var toolCall = new ToolCall<TRequest>(app, document, request, warnings, egress, Descriptor.Name, callId, cancellationToken, reportProgress)
        {
            Own = mcpSessionId is not null && _services.Safety is { } safety
                ? new OwnElementView(safety.Own, mcpSessionId, document.Id, _services.Versions.GetOpenGeneration(document))
                : null,
        };
        TData data = WriteAuthorizationStamp.Apply(Execute(toolCall), toolCall.ApprovalDecision);
        document = ResolveAfterExecute(app, document);
        if (toolCall.HasLiveViewHighlight)
        {
            _services.LiveView?.HighlightElements(app, document, toolCall.LiveViewElements ?? Array.Empty<ElementRef>());
        }

        var response = new ToolResponse<TData>(
            data,
            document.Reference,
            _services.Versions.GetToken(document).ToString(),
            Units,
            Descriptor.UntrustedFields,
            warnings);
        IReadOnlyCollection<string> revealed = _services.Reveals?.ConsumeForNextResponse(mcpSessionId, projectKey)
            ?? Array.Empty<string>();
        EgressFilter responseEgress = egress.WithRevealedAliases(revealed);
        ToolCallResult result = toolCall.Image is { } image
            ? responseEgress.SuccessWithImage(response, ResponseTypeInfo, image.Bytes, image.MimeType)
            : responseEgress.Success(response, ResponseTypeInfo);
        return new ToolOutcome(result, document.Reference, responseEgress.LevelName, projectKey, toolCall.LiveViewElements, toolCall.ApprovalDecision);
    }

    /// <summary>
    /// Gets the document the response envelope describes once <see cref="Execute(ToolCall{TRequest})"/> returned.
    /// </summary>
    protected virtual ResolvedDocument ResolveAfterExecute(UIApplication app, ResolvedDocument document) => document;

    /// <summary>Executes the tool logic on the resolved document.</summary>
    protected abstract TData Execute(ToolCall<TRequest> toolCall);

    /// <summary>Parses raw JSON arguments using <see cref="RequestTypeInfo"/>.</summary>
    protected TRequest Parse(JsonElement arguments)
    {
        return ArgumentErrors.Read(arguments, RequestTypeInfo, Descriptor.Name)
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "Arguments must be a JSON object.");
    }
}

/// <summary>One execution of a document tool, passed to the handler logic.</summary>
public sealed class ToolCall<TRequest>
{
    private readonly List<ToolWarning> _warnings;
    private readonly Action<int, int>? _reportProgress;

    internal ToolCall(
        UIApplication application,
        ResolvedDocument document,
        TRequest request,
        List<ToolWarning> warnings,
        EgressFilter egress,
        string toolName,
        string callId,
        CancellationToken cancellationToken,
        Action<int, int>? reportProgress = null)
    {
        Application = application;
        Document = document;
        Request = request;
        _warnings = warnings;
        _reportProgress = reportProgress;
        CancellationToken = cancellationToken;
        Egress = egress;
        ToolName = toolName;
        CallId = callId;
    }

    internal UIApplication Application { get; }

    internal List<ToolWarning> Warnings => _warnings;

    /// <summary>Gets the elements this call's MCP session created in the document; null when the session is unknown.</summary>
    internal OwnElementView? Own { get; init; }

    /// <summary>Gets the exit point of this call's project: privacy level and sensitive text detection for images.</summary>
    public EgressFilter Egress { get; }

    /// <summary>Gets the MCP name of the tool being executed.</summary>
    public string ToolName { get; }

    /// <summary>Gets the correlation id of this call.</summary>
    public string CallId { get; }

    /// <summary>Gets the image attached to the result, if any.</summary>
    public ToolImage? Image { get; private set; }

    internal bool HasLiveViewHighlight { get; private set; }

    internal IReadOnlyList<ElementRef>? LiveViewElements { get; private set; }

    internal string? ApprovalDecision { get; private set; }

    internal void SetApprovalDecision(string decision) => ApprovalDecision = decision;

    /// <summary>Records the elements to highlight in Revit's live view and store in the audit entry.</summary>
    public void RecordLiveViewHighlight(IReadOnlyList<ElementRef> elements)
    {
        LiveViewElements = elements ?? Array.Empty<ElementRef>();
        HasLiveViewHighlight = true;
    }

    /// <summary>Attaches an image to the result: it is sent after the JSON envelope (vision tools only).</summary>
    public void AttachImage(ToolImage image) => Image = image ?? throw new System.ArgumentNullException(nameof(image));

    /// <summary>Gets the resolved document.</summary>
    public ResolvedDocument Document { get; }

    /// <summary>Gets the validated arguments.</summary>
    public TRequest Request { get; }

    /// <summary>Gets the cancellation token, to observe between batches.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Adds a non-blocking warning to the response. The message is written by BIMproxy; it is filtered like every Revit-derived
    /// technical text (a Revit message or a name that slipped into it never reaches the AI).
    /// </summary>
    public void Warn(string code, string message) => _warnings.Add(new ToolWarning(code, Egress.FilterTechnicalText(message)));

    /// <summary>Adds a warning whose message the caller already filtered (for example as free text)</summary>
    internal void WarnPrefiltered(string code, string filteredMessage) => _warnings.Add(new ToolWarning(code, filteredMessage));

    internal void WarnPrefiltered(ToolWarning warning) => _warnings.Add(warning);

    internal void ReportProgress(int done, int total) => _reportProgress?.Invoke(done, total);
}

/// <summary>An encoded image attached to a tool result.</summary>
public sealed record ToolImage(byte[] Bytes, string MimeType);
