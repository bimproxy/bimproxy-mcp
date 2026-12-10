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
/// <param name="Result">The result returned to the AI.</param>
/// <param name="PrivacyLevel">Privacy level of the result (for the audit journal).</param>
/// <param name="Document">The document, when one was resolved.</param>
/// <param name="ProjectKey">Project whose alias table filtered the result (local History display only).</param>
/// <param name="AffectedElements">Elements created, modified, or highlighted by the call (stored in the audit journal for History live-view replay).</param>
/// <param name="Approval">Approval decision recorded in the audit journal (e.g. <c>direct</c>, <c>confirmed</c>, <c>approved-revit</c>).</param>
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
    /// <param name="app">Revit application.</param>
    /// <param name="arguments">Raw JSON arguments.</param>
    /// <param name="callId">Correlation id of this call.</param>
    /// <param name="cancellationToken">Cancellation token, to observe between batches.</param>
    /// <param name="reportProgress">Optional callback reporting <c>(done, total)</c> progress between chunks.</param>
    /// <param name="mcpSessionId">Optional active MCP session identifier for one-shot alias reveals.</param>
    /// <returns>The outcome.</returns>
    ToolOutcome Execute(
        UIApplication app,
        JsonElement arguments,
        string callId,
        CancellationToken cancellationToken,
        Action<int, int>? reportProgress = null,
        string? mcpSessionId = null);
}

/// <summary>Services every handler needs, grouped to keep constructors short.</summary>
/// <param name="Documents">Document resolver.</param>
/// <param name="Versions">Model version tracker.</param>
/// <param name="Egress">Gives the single exit point towards the AI for the call's project.</param>
/// <param name="StateGuard">Revit and document state guard.</param>
/// <param name="Harvester">Registers the project's sensitive values before anything is read.</param>
/// <param name="Settings">Live settings store (privacy, write safety thresholds, and approval mode).</param>
/// <param name="UndoStore">Persistent per-call undo record store.</param>
/// <param name="LiveView">Live-view DirectContext3D highlight controller.</param>
/// <param name="Approvals">Optional Revit-window approval state machine.</param>
/// <param name="Reveals">Optional one-shot alias reveal store.</param>
/// <param name="Safety">Optional state of the write pipeline that spans calls (plans the user confirmed, cumulative thresholds).</param>
/// <param name="Dialogs">Optional answers to Revit dialogs, active only when the user chose so in the settings (expert mode, ADR 0027).</param>
/// <param name="Checks">Computes the check of every write (ADR 0031); null only where no write runs (tests).</param>
/// <param name="Pending">Feeds the set of the AI's writes that the user has not kept yet (ADR 0032); null where none is kept (tests).</param>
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
/// Base class of document tools: strict argument parsing, document resolution, envelope building.
/// Derived classes only implement <c>Execute(ToolCall)</c>.
/// The reference implementation is <c>Commands/Levels/ListLevelsHandler</c>.
/// </summary>
/// <typeparam name="TRequest">Arguments type.</typeparam>
/// <typeparam name="TData">Data type of the response.</typeparam>
public abstract class RevitToolHandler<TRequest, TData> : IRevitToolHandler
    where TRequest : DocumentRequest
{
    private readonly ToolHandlerServices _services;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared services.</param>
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
        var toolCall = new ToolCall<TRequest>(app, document, request, warnings, egress, Descriptor.Name, callId, cancellationToken, reportProgress);
        TData data = Execute(toolCall);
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
    /// Gets the document the response envelope describes once <see cref="Execute(ToolCall{TRequest})"/> returned. The default is the
    /// document the call started with; a tool that changes the identity of its document (save as) returns the re-resolved one.
    /// </summary>
    /// <param name="app">Revit application.</param>
    /// <param name="document">Document resolved before the call.</param>
    /// <returns>The document of the envelope.</returns>
    protected virtual ResolvedDocument ResolveAfterExecute(UIApplication app, ResolvedDocument document) => document;

    /// <summary>Executes the tool logic on the resolved document.</summary>
    /// <param name="toolCall">The call: document, validated arguments, warnings collector, cancellation token.</param>
    /// <returns>The data of the response.</returns>
    protected abstract TData Execute(ToolCall<TRequest> toolCall);

    /// <summary>Parses raw JSON arguments using <see cref="RequestTypeInfo"/>.</summary>
    /// <param name="arguments">Raw JSON arguments.</param>
    /// <returns>The validated request instance.</returns>
    protected TRequest Parse(JsonElement arguments)
    {
        try
        {
            return arguments.Deserialize(RequestTypeInfo)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "Arguments must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw ArgumentErrors.Describe(ex, arguments, RequestTypeInfo, Descriptor.Name);
        }
    }
}

/// <summary>One execution of a document tool, passed to the handler logic.</summary>
/// <typeparam name="TRequest">Arguments type.</typeparam>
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

    /// <summary>
    /// Records the elements to highlight in Revit's live view and store in the audit entry
    /// (writes and eligible read tools per docs/adr/0021-live-view.md).
    /// </summary>
    /// <param name="elements">Ordered, deduplicated element references (capped at 200).</param>
    public void RecordLiveViewHighlight(IReadOnlyList<ElementRef> elements)
    {
        LiveViewElements = elements ?? Array.Empty<ElementRef>();
        HasLiveViewHighlight = true;
    }

    /// <summary>Attaches an image to the result: it is sent after the JSON envelope (vision tools only).</summary>
    /// <param name="image">The masked and checked image.</param>
    public void AttachImage(ToolImage image) => Image = image ?? throw new System.ArgumentNullException(nameof(image));

    /// <summary>Gets the resolved document.</summary>
    public ResolvedDocument Document { get; }

    /// <summary>Gets the validated arguments.</summary>
    public TRequest Request { get; }

    /// <summary>Gets the cancellation token, to observe between batches.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>Adds a non-blocking warning to the response. The message is written by BIMproxy; it is filtered like every Revit-derived technical text (a Revit message or a name that slipped into it never reaches the AI).</summary>
    /// <param name="code">Stable machine-readable code (snake_case).</param>
    /// <param name="message">Message for the AI.</param>
    public void Warn(string code, string message) => _warnings.Add(new ToolWarning(code, Egress.FilterTechnicalText(message)));

    /// <summary>Adds a warning whose message the caller already filtered (for example as free text): it is not filtered a second time.</summary>
    /// <param name="code">Stable machine-readable code (snake_case).</param>
    /// <param name="filteredMessage">Message already filtered through the egress filter.</param>
    internal void WarnPrefiltered(string code, string filteredMessage) => _warnings.Add(new ToolWarning(code, filteredMessage));

    internal void ReportProgress(int done, int total) => _reportProgress?.Invoke(done, total);
}

/// <summary>An encoded image attached to a tool result.</summary>
/// <param name="Bytes">Encoded bytes.</param>
/// <param name="MimeType">MIME type.</param>
public sealed record ToolImage(byte[] Bytes, string MimeType);
