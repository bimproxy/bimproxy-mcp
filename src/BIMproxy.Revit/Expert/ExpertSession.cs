// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Expert;

namespace BIMproxy.Revit.Expert;

/// <summary>What expert mode shares across the calls of one Revit session.</summary>
public sealed class ExpertSession
{
    private readonly object _gate = new();
    private string? _token;

    /// <summary>Gets the dialog answers the AI registered for its next call (<c>set_dialog_answers</c>).</summary>
    public DialogAnswerRegistry DialogAnswers { get; } = new();

    /// <summary>Sets the session token of the pipe (called when the pipe host starts).</summary>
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
    public string? GetToken()
    {
        lock (_gate)
        {
            return _token;
        }
    }
}
