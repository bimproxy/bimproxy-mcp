// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Hosting;

namespace BIMproxy.Revit.Expert;

/// <summary>
/// Answers Revit dialogs during a BIMproxy call, only when the user chose to (<c>With my rules</c> or <c>As the AI decides</c>, ADR 0027 §3).
/// Without that choice every dialog keeps the safe behaviour: the call is rolled back and fails with <c>revit_dialog_open</c>.
/// Every automatic answer is written to the audit journal with the dialog text, anonymized.
/// </summary>
public sealed class DialogAnswerService
{
    /// <summary>Tool name of the audit entries written for an automatic answer.</summary>
    public const string AuditTool = "dialog_answer";

    // Dialog texts are kept in memory only in a Debug build (integration tests); a Release build never stores them. The field exists in both builds so the
    // members that read it stay instance members whatever the configuration.
    private static bool KeepRecentDialogs
    {
        get
        {
#if DEBUG
            return true;
#else
            return false;
#endif
        }
    }

    private readonly BimproxySettingsStore _settings;
    private readonly ExpertSession _session;
    private readonly IAuditJournal _journal;
    private readonly HostIdentity _identity;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _seen = new();

    /// <summary>Initializes a new instance.</summary>
    /// <param name="settings">Live settings.</param>
    /// <param name="session">Answers registered by the AI.</param>
    /// <param name="journal">Audit journal.</param>
    /// <param name="identity">Host identity (session id of the journal entries).</param>
    public DialogAnswerService(BimproxySettingsStore settings, ExpertSession session, IAuditJournal journal, HostIdentity identity)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
    }

    /// <summary>Starts the dialog scope of a call. The answers the AI registered are taken here: they are valid for this call only.</summary>
    /// <param name="callId">Correlation id of the call.</param>
    /// <param name="tool">Tool name.</param>
    /// <param name="egress">Egress filter of the call's project, or null when no document is known (the dialog text is then masked).</param>
    /// <returns>The scope, or null when no dialog can be answered during this call.</returns>
    public DialogCallScope? BeginCall(string callId, string tool, EgressFilter? egress)
    {
        ExpertSettings expert = _settings.Current.EffectiveExpert;
        IReadOnlyList<DialogRule> aiAnswers = _session.DialogAnswers.TakeForCall();
        if (expert.DialogAnswers == DialogAnswerMode.Never)
        {
            return null;
        }

        if (expert.DialogAnswers == DialogAnswerMode.WithMyRules && expert.DialogRules.Count == 0)
        {
            return null;
        }

        return new DialogCallScope(this, expert, aiAnswers, callId, tool, egress);
    }

    private static string ToJson(params (string Key, string Value)[] pairs)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            foreach ((string key, string value) in pairs)
            {
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Gets the last dialogs seen while a scope was active (id and first characters of the text), for the integration tests; empty in a Release build.</summary>
    public IReadOnlyList<string> RecentDialogs => [.. _seen];
    internal void Seen(string? dialogId, string? message, bool answered)
    {
        if (!KeepRecentDialogs)
        {
            return;
        }

        string text = message is null ? "(no text)" : message.Length > 160 ? message.Substring(0, 160) : message;
        _seen.Enqueue("id=[" + dialogId + "] text=[" + text.Replace('\n', ' ') + "] " + (answered ? "answered" : "NOT answered"));
        while (_seen.Count > 10 && _seen.TryDequeue(out _))
        {
        }
    }

    internal void Record(string callId, string tool, EgressFilter? egress, DialogAnswer answer, string dialogId, string? message)
    {
        string text = string.IsNullOrEmpty(message)
            ? string.Empty
            : egress is null ? "[MASKED:FreeText:" + message!.Length + "]" : egress.FilterTechnicalText(message!);
        string arguments = ToJson(
            ("callId", callId),
            ("tool", tool),
            ("dialogId", dialogId),
            ("button", answer.Button),
            ("source", answer.Source),
            ("pattern", answer.Pattern));
        string response = ToJson(("dialogText", text));

        _journal.Append(new AuditEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            SessionId = _identity.InstanceId,
            CallId = Guid.NewGuid().ToString("N"),
            Tool = AuditTool,
            ToolVersion = 1,
            Risk = "Dialog",
            Approval = string.Equals(answer.Source, DialogAnswerPolicy.AiAnswerSource, StringComparison.Ordinal) ? "auto-ai" : "auto-rule",
            ArgumentsJson = arguments,
            ResponseJson = response,
            IsError = false,
            AffectedElements = Array.Empty<ElementRef>(),
            DurationMs = 0,
            PrivacyLevel = _settings.Current.PrivacyLevel.ToString().ToLowerInvariant(),
        });
    }
}

/// <summary>The dialog answers that apply during one BIMproxy call.</summary>
public sealed class DialogCallScope
{
    private readonly DialogAnswerService _service;
    private readonly ExpertSettings _settings;
    private readonly IReadOnlyList<DialogRule> _aiAnswers;
    private readonly string _callId;
    private readonly string _tool;
    private readonly EgressFilter? _egress;

    internal DialogCallScope(
        DialogAnswerService service,
        ExpertSettings settings,
        IReadOnlyList<DialogRule> aiAnswers,
        string callId,
        string tool,
        EgressFilter? egress)
    {
        _service = service;
        _settings = settings;
        _aiAnswers = aiAnswers;
        _callId = callId;
        _tool = tool;
        _egress = egress;
    }

    /// <summary>Finds the answer for a dialog and records it in the journal.</summary>
    /// <param name="dialogId">Revit dialog id, may be empty.</param>
    /// <param name="message">Dialog message, may be null.</param>
    /// <param name="resultCode">The result code to give to Revit.</param>
    /// <returns>True when the dialog is answered.</returns>
    public bool TryAnswer(string? dialogId, string? message, out int resultCode)
    {
        DialogAnswer? answer = DialogAnswerPolicy.Decide(_settings, _aiAnswers, dialogId, message);
        resultCode = answer?.ResultCode ?? 0;
        _service.Seen(dialogId, message, answer is not null);
        if (answer is null)
        {
            return false;
        }

        _service.Record(_callId, _tool, _egress, answer, dialogId ?? string.Empty, message);
        return true;
    }
}
