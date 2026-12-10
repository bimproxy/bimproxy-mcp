// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Core.Presentation;

/// <summary>How the user is told about a failed call.</summary>
public enum ErrorKind
{
    /// <summary>The call failed for a real reason the user should know about: a clear sentence is shown.</summary>
    Failed,

    /// <summary>The AI sent a request BIMproxy could not use and will adjust it: nothing is shown on screen, History shows it in grey.</summary>
    AiAdjusted,

    /// <summary>A rule or a choice of the user stopped the call (access off, declined, circuit open, folder not allowed): no failure pill.</summary>
    Refused,

    /// <summary>Not an error and not a failure (the first half of the confirm handshake): no pill, no row anywhere.</summary>
    Handshake,

    /// <summary>Information, not a failure (an action that can no longer be undone from BIMproxy): no red dot, no failure pill; shown calmly in History.</summary>
    Informational,
}

/// <summary>Pure classification of error codes into what the user sees.</summary>
public static class ErrorPresentation
{
    private static readonly HashSet<string> AiAdjustedCodes = new(StringComparer.Ordinal)
    {
        // The AI sent bad arguments, a wrong name or an id it guessed: it reads the hint and retries.
        ErrorCodes.InvalidArguments,
        ErrorCodes.AmbiguousName,
        ErrorCodes.ToolNotFound,
        ErrorCodes.UnknownAlias,
        ErrorCodes.ReferenceNotFound,
        ErrorCodes.WrongDocumentKind,

        // The AI wrote a script that does not compile or that the checks refuse: it reads the lines and rewrites it.
        ErrorCodes.ScriptCompileFailed,
        ErrorCodes.ScriptRefused,

        // The AI worked from an out-of-date view of the model or asked for too much: it re-reads and retries.
        ErrorCodes.StaleModelVersion,
        ErrorCodes.ModelChangedDuringChain,
        ErrorCodes.ChainNoRows,
        ErrorCodes.ChangesUnavailable,
        ErrorCodes.IdempotencyConflict,
    };

    private static readonly HashSet<string> RefusedCodes = new(StringComparer.Ordinal)
    {
        ErrorCodes.AiAccessOff,
        ErrorCodes.ConfirmationDeclined,
        ErrorCodes.CircuitOpen,
        ErrorCodes.FolderNotAllowed,
        ErrorCodes.Cancelled,

        // Expert mode: the user's settings or the user's answer said no.
        ErrorCodes.ExpertModeOff,
        ErrorCodes.UserRefused,
        ErrorCodes.DialogAnswersOff,

        // A policy refusal: the privacy level withholds the value asked for.
        ErrorCodes.WithheldByPrivacy,
    };

    /// <summary>Classifies an error code.</summary>
    /// <param name="code">The error code of a failed call; null or unknown codes are real failures.</param>
    /// <returns>The kind of error.</returns>
    public static ErrorKind Classify(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return ErrorKind.Failed;
        }

        if (string.Equals(code, ErrorCodes.ConfirmationRequired, StringComparison.Ordinal))
        {
            // The AI sends the call again with confirm: nothing happened that the user needs to see.
            return ErrorKind.Handshake;
        }

        if (string.Equals(code, ErrorCodes.UndoConflict, StringComparison.Ordinal))
        {
            return ErrorKind.Informational;
        }

        if (AiAdjustedCodes.Contains(code!))
        {
            return ErrorKind.AiAdjusted;
        }

        return RefusedCodes.Contains(code!) ? ErrorKind.Refused : ErrorKind.Failed;
    }

    /// <summary>Gets a value indicating whether a failure with this code deserves a failure pill and the red ribbon dot.</summary>
    /// <param name="code">The error code.</param>
    /// <returns>True only for <see cref="ErrorKind.Failed"/>.</returns>
    public static bool IsRealFailure(string? code) => Classify(code) == ErrorKind.Failed;
}
