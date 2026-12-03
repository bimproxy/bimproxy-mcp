// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Expert;

namespace BIMproxy.Revit.Expert;

/// <summary>
/// What expert mode shares across the calls of one Revit session: the secret that seals compiled scripts (the token of the IPC pipe, known
/// only to the add-in and to the MCP server that connected with it) and the dialog answers the AI registered for its next call.
/// </summary>
public sealed class ExpertSession
{
    private readonly object _gate = new();
    private string? _token;

    /// <summary>Gets the dialog answers the AI registered for its next call (<c>set_dialog_answers</c>).</summary>
    public DialogAnswerRegistry DialogAnswers { get; } = new();

    /// <summary>Sets the session token of the pipe (called when the pipe host starts).</summary>
    /// <param name="token">The token.</param>
    public void SetToken(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            throw new ArgumentException("A session token is required.", nameof(token));
        }

        lock (_gate)
        {
            _token = token;
        }
    }

    /// <summary>Gets the session token, or null before the pipe started.</summary>
    /// <returns>The token.</returns>
    public string? GetToken()
    {
        lock (_gate)
        {
            return _token;
        }
    }
}
