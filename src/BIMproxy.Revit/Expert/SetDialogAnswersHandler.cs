// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Expert;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Expert;

/// <summary>
/// <c>set_dialog_answers</c> (toolset <c>expert</c>, ADR 0027 §3): registers the answers the AI wants for the dialogs of its NEXT call that changes the
/// model. Refused unless the user chose "As the AI decides" in the BIMproxy settings; the answers are discarded after that call.
/// </summary>
public sealed class SetDialogAnswersHandler : RevitToolHandler<SetDialogAnswersRequest, SetDialogAnswersResult>
{
    private readonly ExpertSession _session;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="session">Expert session (holds the registered answers).</param>
    public SetDialogAnswersHandler(ToolHandlerServices services, ExpertSession session)
        : base(services)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SetDialogAnswersTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<SetDialogAnswersRequest> RequestTypeInfo => ContractsJsonContext.Default.SetDialogAnswersRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<SetDialogAnswersResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseSetDialogAnswersResult;

    /// <inheritdoc />
    protected override SetDialogAnswersResult Execute(ToolCall<SetDialogAnswersRequest> toolCall)
    {
        ExpertSettings expert = Services.Settings.Current.EffectiveExpert;
        if (expert.DialogAnswers != DialogAnswerMode.AsTheAiDecides)
        {
            throw new BimproxyException(
                ErrorCodes.DialogAnswersOff,
                "The user did not allow the AI to answer Revit dialogs, so nothing was registered.",
                "Ask the user to choose 'As the AI decides' for Revit dialogs in the BIMproxy panel (Settings, Expert mode). You cannot change this setting. Without it, a dialog makes the call fail with revit_dialog_open and the user answers it in Revit.");
        }

        IReadOnlyList<DialogAnswerRule> answers = toolCall.Request.Answers;
        if (answers.Count < 1 || answers.Count > SetDialogAnswersTool.MaxAnswers)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Give between 1 and " + SetDialogAnswersTool.MaxAnswers.ToString(CultureInfo.InvariantCulture) + " answers.",
                "Each answer names the dialog (its Revit dialog id or a part of its message) and the button to press.");
        }

        var rules = new List<DialogRule>(answers.Count);
        foreach (DialogAnswerRule answer in answers)
        {
            var rule = new DialogRule(answer.Match?.Trim() ?? string.Empty, answer.Button?.Trim() ?? string.Empty);
            if (!ExpertSettings.IsValidRule(rule))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An answer is invalid: 'match' must be 1 to " + ExpertSettings.MaxPatternLength.ToString(CultureInfo.InvariantCulture) + " characters and 'button' one of: " + string.Join(", ", DialogButtons.Names) + ".",
                    "Fix the answer and call again.");
            }

            rules.Add(rule);
        }

        _session.DialogAnswers.Register(rules.Select(r => new DialogRule(r.Pattern, r.Button.ToLowerInvariant())).ToArray());
        return new SetDialogAnswersResult(rules.Count, "next_call");
    }
}
