// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Privacy;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>Shared helpers of the document file tools (save, checkpoint, open): allowed folders, confirmation, results.</summary>
internal static class DocumentFileSupport
{
    /// <summary>Gets the allowed folders of the current settings.</summary>
    /// <param name="services">Handler services.</param>
    /// <returns>The resolver.</returns>
    public static AllowedFolders Folders(ToolHandlerServices services) => new(services.Settings.Current.EffectiveFiles);

    /// <summary>Builds the standard write envelope of a tool that changes files, never the model: no element change, no undo.</summary>
    /// <typeparam name="TData">Tool data.</typeparam>
    /// <param name="data">Tool data.</param>
    /// <param name="dryRun">Whether the call was a dry run.</param>
    /// <param name="summary">One-line summary written by BIMproxy (no model text).</param>
    /// <returns>The write result.</returns>
    public static WriteResult<TData> Result<TData>(TData data, bool dryRun, string summary) =>
        new(
            data,
            dryRun,
            summary,
            [],
            [],
            [],
            [],
            0,
            UndoAvailability.Unavailable(dryRun ? UndoUnavailableReasons.DryRun : "file_operation"));

    /// <summary>
    /// Applies the confirmation policy of a file operation exactly like the write pipeline (ADR 0020): such an operation always
    /// needs confirmation, or the user's approval in the Revit window when that mode is on. Throws <c>confirmation_required</c>.
    /// </summary>
    /// <param name="services">Handler services.</param>
    /// <param name="descriptor">Descriptor of the tool.</param>
    /// <param name="callId">Call id.</param>
    /// <param name="confirm">The caller's <c>confirm</c> argument.</param>
    /// <param name="summary">One-line summary of what will happen (no model text).</param>
    /// <returns>The approval decision to record in the audit journal.</returns>
    public static string RequireConfirmation(ToolHandlerServices services, ToolDescriptor descriptor, string callId, bool confirm, string summary)
    {
        bool approvedInRevit = services.Approvals?.TryConsumeGrant(callId, descriptor.Name) == true;
        var impact = new WriteImpact(0, 1, 0, SensitiveDeletedKinds.None, summary, AlwaysConfirm: true);
        PolicyDecision decision = WritePolicy.Decide(
            descriptor.Risk,
            impact,
            services.Settings.Current.EffectiveThresholds,
            confirm,
            scriptEnabled: false,
            approvalMode: services.Settings.Current.EffectiveApprovalMode,
            approvedInRevit: approvedInRevit);

        if (decision.Action == PolicyAction.Refuse)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                decision.Reason ?? "This operation is refused by policy.",
                "Enable the required capability in BIMproxy settings before retrying.");
        }

        if (decision.Action == PolicyAction.Confirm)
        {
            var details = new List<(string Key, string Value)>
            {
                ("summary", summary),
                ("createCount", "0"),
                ("modifyCount", "1"),
                ("deleteCount", "0"),
                ("reversible", "false"),
                ("effectiveRisk", "write"),
                ("reason", decision.Reason ?? string.Empty),
                ("tool", descriptor.Name),
            };
            if (decision.RequiresRevitApproval)
            {
                details.Add(("approvalTarget", ApprovalProtocol.RevitApprovalTarget));
            }

            throw new BimproxyException(
                ErrorCodes.ConfirmationRequired,
                decision.Reason ?? "This operation requires user confirmation before applying.",
                decision.RequiresRevitApproval
                    ? "Waiting for the user to approve or refuse this change in the BIMproxy window in Revit."
                    : "Ask the user to confirm this change in the conversation, then retry with confirm: true and the same idempotencyKey.",
                ErrorDetails.Technical(details.ToArray()));
        }

        return approvedInRevit ? "approved-revit" : "confirmed";
    }

    /// <summary>Gets whether two file paths designate the same file (case-insensitive, normalized).</summary>
    /// <param name="a">First path.</param>
    /// <param name="b">Second path.</param>
    /// <returns>True when equal.</returns>
    public static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Gets whether a project document is open on this file.</summary>
    /// <param name="app">Revit application.</param>
    /// <param name="fullPath">Full path of the file.</param>
    /// <param name="except">A document to leave out, or null.</param>
    /// <returns>True when open.</returns>
    public static bool IsFileOpen(UIApplication app, string fullPath, Document? except = null)
    {
        foreach (Document open in app.Application.Documents)
        {
            if (except is not null && open.Equals(except))
            {
                continue;
            }

            if (SamePath(open.PathName, fullPath))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Gets the UTC time of a file as ISO 8601 text.</summary>
    /// <param name="utc">The time.</param>
    /// <returns>The text.</returns>
    public static string FormatUtc(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Removes a full path from the text of a Revit or disk error, so that no path reaches the AI.</summary>
    /// <param name="message">Message of the exception.</param>
    /// <param name="paths">Full paths to hide.</param>
    /// <returns>The message without those paths.</returns>
    public static string HidePaths(string message, params string?[] paths)
    {
        string result = message ?? string.Empty;
        foreach (string? path in paths)
        {
            if (!string.IsNullOrEmpty(path))
            {
                result = Regex.Replace(result, Regex.Escape(path), "<file>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
        }

        // Any other local path (the message may carry paths the caller did not pass, such as the user profile) is masked too.
        result = EgressFilter.MaskLocalPaths(result);
        return result.Length > 300 ? result.Substring(0, 300) : result;
    }
}

/// <summary>One call of a session tool: everything a handler needs that has no target document.</summary>
/// <typeparam name="TRequest">Arguments type.</typeparam>
internal sealed class SessionCall<TRequest>
{
    public SessionCall(UIApplication app, TRequest request, List<ToolWarning> warnings, string callId, EgressFilter egress, CancellationToken cancellationToken)
    {
        Egress = egress;
        Application = app;
        Request = request;
        Warnings = warnings;
        CallId = callId;
        CancellationToken = cancellationToken;
    }

    public UIApplication Application { get; }

    /// <summary>Gets the exit point of the project that was active when the call started.</summary>
    public EgressFilter Egress { get; }

    public TRequest Request { get; }

    public string CallId { get; }

    public CancellationToken CancellationToken { get; }

    public string? ApprovalDecision { get; set; }

    private List<ToolWarning> Warnings { get; }

    public void Warn(string code, string message) => Warnings.Add(new ToolWarning(code, message));
}

/// <summary>
/// Base class of tools that target no single document (open a file, list recent documents): they work when no document is
/// open. Same envelope and egress as <see cref="RevitToolHandler{TRequest, TData}"/>; the envelope document is the active one
/// after the call (the new one for <c>open_document</c>).
/// </summary>
/// <typeparam name="TRequest">Arguments type.</typeparam>
/// <typeparam name="TData">Data type of the response.</typeparam>
public abstract class SessionToolHandler<TRequest, TData> : IRevitToolHandler
{
    private readonly ToolHandlerServices _services;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared services.</param>
    protected SessionToolHandler(ToolHandlerServices services)
    {
        _services = services;
    }

    /// <inheritdoc />
    public abstract ToolDescriptor Descriptor { get; }

    /// <summary>Gets the shared handler services.</summary>
    protected ToolHandlerServices Services => _services;

    /// <summary>Gets the source-generated metadata of the arguments.</summary>
    protected abstract JsonTypeInfo<TRequest> RequestTypeInfo { get; }

    /// <summary>Gets the source-generated metadata of the response envelope.</summary>
    protected abstract JsonTypeInfo<ToolResponse<TData>> ResponseTypeInfo { get; }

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
        cancellationToken.ThrowIfCancellationRequested();

        // The tool targets no document, but the active one must not be synchronizing or in an edit mode while the session changes.
        // A read-only active document does not matter: the tool never writes to it (opening another file is allowed).
        if (app.ActiveUIDocument?.Document is not null)
        {
            _services.StateGuard.EnsureReady(_services.Documents.Resolve(app, null), Descriptor, ignoreReadOnly: true);
        }

        // The alias table the AI saw before this call: a folder alias it sends back is recognized in that form.
        string? priorProjectKey = null;
        if (app.ActiveUIDocument?.Document is not null)
        {
            ResolvedDocument prior = _services.Documents.Resolve(app, null);
            _services.Harvester.EnsureHarvested(prior);
            priorProjectKey = SensitiveValueHarvester.ProjectKeyOf(prior.Document);
        }

        var warnings = new List<ToolWarning>();
        var call = new SessionCall<TRequest>(app, request, warnings, callId, _services.Egress.ForProject(priorProjectKey), cancellationToken);
        TData data = Execute(call);

        // The envelope and the alias table are those of the active document once the call is over.
        ResolvedDocument? resolved = app.ActiveUIDocument?.Document is null ? null : _services.Documents.Resolve(app, null);
        string? projectKey = null;
        if (resolved is not null)
        {
            _services.Harvester.EnsureHarvested(resolved);
            projectKey = SensitiveValueHarvester.ProjectKeyOf(resolved.Document);
        }

        EgressFilter egress = _services.Egress.ForProject(projectKey);
        IReadOnlyCollection<string> revealed = _services.Reveals?.ConsumeForNextResponse(mcpSessionId, projectKey)
            ?? Array.Empty<string>();
        EgressFilter responseEgress = egress.WithRevealedAliases(revealed);
        var response = new ToolResponse<TData>(
            data,
            resolved?.Reference,
            resolved is null ? null : _services.Versions.GetToken(resolved).ToString(),
            Units: null,
            Descriptor.UntrustedFields,
            warnings);
        return new ToolOutcome(responseEgress.Success(response, ResponseTypeInfo), resolved?.Reference, responseEgress.LevelName, projectKey, Approval: call.ApprovalDecision);
    }

    /// <summary>Executes the tool logic.</summary>
    /// <param name="call">The call.</param>
    /// <returns>The data of the response.</returns>
    internal abstract TData Execute(SessionCall<TRequest> call);

    private TRequest Parse(JsonElement arguments)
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
