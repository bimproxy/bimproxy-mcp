// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Core.Expert;

namespace BIMproxy.Revit.Expert;

/// <summary>What expert mode shares across the calls of one Revit session.</summary>
public sealed class ExpertSession
{
    private readonly object _gate = new();
    private readonly HashSet<string> _trustedDocuments = new(StringComparer.Ordinal);
    private string? _token;
    private bool _trustAnchored;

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

    /// <summary>
    /// Tells whether "trust until Revit closes" holds for a document (ADR 0037 section 3). Trust belongs to a document: the first
    /// time it is asked, the document the user is looking at is the one trust was given for, and a script on any other document
    /// asks again until the user approves it.
    /// </summary>
    /// <param name="documentKey">Id and open generation of the document the script runs on</param>
    /// <param name="activeDocumentKey">Gets the key of the document the user is looking at, or null</param>
    public bool IsTrusted(string documentKey, Func<string?> activeDocumentKey)
    {
        if (documentKey is null)
        {
            throw new ArgumentNullException(nameof(documentKey));
        }

        if (activeDocumentKey is null)
        {
            throw new ArgumentNullException(nameof(activeDocumentKey));
        }

        lock (_gate)
        {
            if (!_trustAnchored)
            {
                _trustAnchored = true;
                if (activeDocumentKey() is { } anchor)
                {
                    _ = _trustedDocuments.Add(anchor);
                }
            }

            return _trustedDocuments.Contains(documentKey);
        }
    }

    /// <summary>Gives trust to a document the user approved a script on.</summary>
    public void Trust(string documentKey)
    {
        if (documentKey is null)
        {
            throw new ArgumentNullException(nameof(documentKey));
        }

        lock (_gate)
        {
            _ = _trustedDocuments.Add(documentKey);
        }
    }

    /// <summary>Forgets every trusted document: the user left "trust until Revit closes".</summary>
    public void ResetTrust()
    {
        lock (_gate)
        {
            _trustedDocuments.Clear();
            _trustAnchored = false;
        }
    }
}
