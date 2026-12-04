// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tools;

/// <summary>
/// Handles the confirmation round-trip when Revit returns <c>confirmation_required</c> (docs/adr/0020-write-pipeline.md §4).
/// When the MCP client supports elicitation, prompts the user through <c>McpServer.ElicitAsync</c> with a short
/// technical summary and replays the call with <c>confirm: true</c> on accept (or returns <c>confirmation_declined</c>);
/// otherwise forwards <c>confirmation_required</c> unchanged to the AI.
/// </summary>
internal sealed class ConfirmationFlow
{
    private readonly EgressFilter _egress;

    public ConfirmationFlow(EgressFilter egress)
    {
        _egress = egress ?? throw new ArgumentNullException(nameof(egress));
    }

    public async Task<ToolCallResult> HandleIfRequiredAsync(
        ToolCallResult initialResult,
        JsonElement originalArguments,
        string callId,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicitAsync,
        Func<JsonElement, CancellationToken, Task<ToolCallResult>> replayWithConfirmedArgumentsAsync,
        CancellationToken cancellationToken,
        Func<ConfirmationPromptInfo, string, CancellationToken, Task<ApprovalWaitOutcome>>? requestRevitApprovalAsync = null)
    {
        if (!initialResult.IsError)
        {
            return initialResult;
        }

        if (!TryExtractConfirmationDetails(initialResult, out ConfirmationPromptInfo? promptInfo))
        {
            return initialResult;
        }

        // Optional "Approve in Revit" mode: waits server-side on the BIMproxy window in Revit
        // with a 2-minute timeout before entering the Revit queue for execution.
        if (string.Equals(promptInfo!.ApprovalTarget, ApprovalProtocol.RevitApprovalTarget, StringComparison.Ordinal)
            && requestRevitApprovalAsync is not null)
        {
            ApprovalWaitOutcome outcome = await requestRevitApprovalAsync(promptInfo, callId, cancellationToken).ConfigureAwait(false);
            if (outcome == ApprovalWaitOutcome.Approved)
            {
                JsonElement approvedArguments = WithConfirmTrue(originalArguments);
                return await replayWithConfirmedArgumentsAsync(approvedArguments, cancellationToken).ConfigureAwait(false);
            }

            if (outcome == ApprovalWaitOutcome.TimedOut)
            {
                return _egress.Error(new ToolError(
                    ErrorCodes.ConfirmationDeclined,
                    "Approval in the BIMproxy window timed out after 2 minutes; nothing was changed in Revit.",
                    "Ask the user whether they want to retry this modification.",
                    ErrorDetails.Technical(("reason", "timeout")),
                    callId));
            }

            if (outcome == ApprovalWaitOutcome.Unavailable)
            {
                // The approval card could not be delivered: nobody refused anything.
                return _egress.Error(new ToolError(
                    ErrorCodes.RevitBusy,
                    "The approval request could not be shown in Revit; nothing was changed in Revit.",
                    "Ask the user to open the BIMproxy window in Revit (the ribbon button) so that the approval can be displayed, then retry the same call.",
                    ErrorDetails.Technical(("reason", "approval_unavailable")),
                    callId));
            }

            return _egress.Error(new ToolError(
                ErrorCodes.ConfirmationDeclined,
                "The user refused the modification in the BIMproxy window; nothing was changed in Revit.",
                "Do not retry this write unless the user explicitly asks you to proceed.",
                null,
                callId));
        }

        if (elicitAsync is null)
        {
            return initialResult;
        }

        bool french = IsFrench(CultureInfo.CurrentUICulture);
        string safeMessage = _egress.FilterTechnicalText(BuildPromptMessage(promptInfo, CultureInfo.CurrentUICulture));
        var request = new ElicitRequestParams
        {
            Message = safeMessage,
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>(StringComparer.Ordinal)
                {
                    ["approve"] = new ElicitRequestParams.BooleanSchema
                    {
                        Title = french ? "Approuver" : "Approve",
                        Description = french ? "Approuver cette modification de la maquette Revit." : "Approve this Revit modification.",
                        Default = false,
                    },
                },
                Required = ["approve"],
            },
        };

        ElicitResult response = await elicitAsync(request, cancellationToken).ConfigureAwait(false);
        if (!IsApproved(response))
        {
            return _egress.Error(new ToolError(
                ErrorCodes.ConfirmationDeclined,
                "The user declined or cancelled the confirmation prompt; nothing was changed in Revit.",
                "Do not retry this write unless the user explicitly asks you to proceed.",
                null,
                callId));
        }

        JsonElement confirmedArguments = WithConfirmTrue(originalArguments);
        return await replayWithConfirmedArgumentsAsync(confirmedArguments, cancellationToken).ConfigureAwait(false);
    }

    internal static bool TryExtractConfirmationDetails(ToolCallResult result, out ConfirmationPromptInfo? info)
    {
        info = null;
        if (!result.IsError || result.Content.Count == 0 || string.IsNullOrWhiteSpace(result.Content[0].Text))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(result.Content[0].Text!);
            if (!doc.RootElement.TryGetProperty("error", out JsonElement error)
                || !error.TryGetProperty("code", out JsonElement codeElement)
                || !string.Equals(codeElement.GetString(), ErrorCodes.ConfirmationRequired, StringComparison.Ordinal))
            {
                return false;
            }

            string summary = "Confirm Revit modification.";
            string createCount = "0";
            string modifyCount = "0";
            string deleteCount = "0";
            bool reversible = false;
            string? reason = null;
            string? approvalTarget = null;
            string? effectiveRisk = null;
            string? tool = null;

            if (error.TryGetProperty("details", out JsonElement details) && details.ValueKind == JsonValueKind.Object)
            {
                if (details.TryGetProperty("summary", out JsonElement s) && s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString()))
                {
                    summary = s.GetString()!;
                }

                if (details.TryGetProperty("createCount", out JsonElement c) && c.ValueKind == JsonValueKind.String)
                {
                    createCount = c.GetString() ?? "0";
                }

                if (details.TryGetProperty("modifyCount", out JsonElement m) && m.ValueKind == JsonValueKind.String)
                {
                    modifyCount = m.GetString() ?? "0";
                }

                if (details.TryGetProperty("deleteCount", out JsonElement d) && d.ValueKind == JsonValueKind.String)
                {
                    deleteCount = d.GetString() ?? "0";
                }

                if (details.TryGetProperty("reversible", out JsonElement r) && r.ValueKind == JsonValueKind.String)
                {
                    reversible = string.Equals(r.GetString(), "true", StringComparison.OrdinalIgnoreCase);
                }

                if (details.TryGetProperty("reason", out JsonElement rsn) && rsn.ValueKind == JsonValueKind.String)
                {
                    reason = rsn.GetString();
                }

                if (details.TryGetProperty("approvalTarget", out JsonElement target) && target.ValueKind == JsonValueKind.String)
                {
                    approvalTarget = target.GetString();
                }

                if (details.TryGetProperty("effectiveRisk", out JsonElement risk) && risk.ValueKind == JsonValueKind.String)
                {
                    effectiveRisk = risk.GetString();
                }

                if (details.TryGetProperty("tool", out JsonElement t) && t.ValueKind == JsonValueKind.String)
                {
                    tool = t.GetString();
                }
            }

            info = new ConfirmationPromptInfo(summary, createCount, modifyCount, deleteCount, reversible, reason, approvalTarget, effectiveRisk, tool);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Builds the confirmation the MCP client shows to the user, in the language of Windows (French or English). The summary
    /// and the reason come from the tool in English: the French text says the same with the counts only.
    /// </summary>
    /// <param name="info">The confirmation details.</param>
    /// <param name="culture">The user's interface culture; English when null or not French.</param>
    /// <returns>The message.</returns>
    internal static string BuildPromptMessage(ConfirmationPromptInfo info, CultureInfo? culture = null)
    {
        if (IsFrench(culture))
        {
            string reversibleFr = info.Reversible
                ? "Annulable (bouton « Annuler cette action » ou Ctrl+Z dans Revit)."
                : "Pas annulable automatiquement : Ctrl+Z dans Revit remet les éléments supprimés.";
            return $"BIMproxy demande votre accord avant de modifier la maquette Revit. Impact : {info.CreateCount} création(s), "
                + $"{info.ModifyCount} modification(s), {info.DeleteCount} suppression(s). {reversibleFr}";
        }

        string reversibility = info.Reversible
            ? "Reversible (undo available)."
            : "Not automatically reversible (use Ctrl+Z in Revit to restore deletions).";
        return string.IsNullOrWhiteSpace(info.Reason)
            ? $"{info.Summary} Impact: create {info.CreateCount}, modify {info.ModifyCount}, delete {info.DeleteCount}. {reversibility}"
            : $"{info.Summary} {info.Reason} Impact: create {info.CreateCount}, modify {info.ModifyCount}, delete {info.DeleteCount}. {reversibility}";
    }

    private static bool IsFrench(CultureInfo? culture) =>
        string.Equals(culture?.TwoLetterISOLanguageName, "fr", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Removes a <c>confirm</c> supplied by the AI, so that only the user (elicitation accepted) can add it back.
    /// Covers the top-level <c>confirm</c> and, for <c>execute_batch</c>, the <c>confirm</c> inside each operation's arguments
    /// (a <c>run_write_tool</c> call is unwrapped before this is called, so its inner arguments are the top level).
    /// </summary>
    /// <param name="toolName">Name of the called (inner) tool.</param>
    /// <param name="arguments">Arguments as sent by the AI.</param>
    /// <returns>The arguments without any AI-supplied confirmation.</returns>
    internal static JsonElement StripAiConfirm(string toolName, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return arguments;
        }

        bool isBatch = string.Equals(toolName, Contracts.Tools.Meta.ExecuteBatchTool.Name, StringComparison.Ordinal);
        if (!HasAiConfirm(arguments, isBatch))
        {
            return arguments;
        }

        return JsonObjects.Build(writer =>
        {
            foreach (JsonProperty property in arguments.EnumerateObject())
            {
                if (string.Equals(property.Name, "confirm", StringComparison.Ordinal))
                {
                    continue;
                }

                if (isBatch && string.Equals(property.Name, "operations", StringComparison.Ordinal) && property.Value.ValueKind == JsonValueKind.Array)
                {
                    writer.WriteStartArray("operations");
                    foreach (JsonElement operation in property.Value.EnumerateArray())
                    {
                        WriteOperationWithoutConfirm(writer, operation);
                    }

                    writer.WriteEndArray();
                    continue;
                }

                property.WriteTo(writer);
            }
        });
    }

    internal static JsonElement WithConfirmTrue(JsonElement originalArguments) =>
        JsonObjects.Build(writer =>
        {
            if (originalArguments.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in originalArguments.EnumerateObject())
                {
                    if (!string.Equals(property.Name, "confirm", StringComparison.Ordinal))
                    {
                        property.WriteTo(writer);
                    }
                }
            }

            writer.WriteBoolean("confirm", true);
        });

    private static bool HasAiConfirm(JsonElement arguments, bool isBatch)
    {
        if (arguments.TryGetProperty("confirm", out _))
        {
            return true;
        }

        if (!isBatch || !arguments.TryGetProperty("operations", out JsonElement operations) || operations.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement operation in operations.EnumerateArray())
        {
            if (operation.ValueKind == JsonValueKind.Object
                && operation.TryGetProperty("arguments", out JsonElement inner)
                && inner.ValueKind == JsonValueKind.Object
                && inner.TryGetProperty("confirm", out _))
            {
                return true;
            }
        }

        return false;
    }

    private static void WriteOperationWithoutConfirm(Utf8JsonWriter writer, JsonElement operation)
    {
        if (operation.ValueKind != JsonValueKind.Object)
        {
            operation.WriteTo(writer);
            return;
        }

        writer.WriteStartObject();
        foreach (JsonProperty property in operation.EnumerateObject())
        {
            if (string.Equals(property.Name, "arguments", StringComparison.Ordinal) && property.Value.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject("arguments");
                foreach (JsonProperty argument in property.Value.EnumerateObject())
                {
                    if (!string.Equals(argument.Name, "confirm", StringComparison.Ordinal))
                    {
                        argument.WriteTo(writer);
                    }
                }

                writer.WriteEndObject();
            }
            else
            {
                property.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static bool IsApproved(ElicitResult result)
    {
        if (result is null || !result.IsAccepted || result.Content is null)
        {
            return false;
        }

        return result.Content.TryGetValue("approve", out JsonElement value)
            && value.ValueKind == JsonValueKind.True;
    }
}

internal sealed record ConfirmationPromptInfo(
    string Summary,
    string CreateCount,
    string ModifyCount,
    string DeleteCount,
    bool Reversible,
    string? Reason,
    string? ApprovalTarget = null,
    string? EffectiveRisk = null,
    string? Tool = null);
