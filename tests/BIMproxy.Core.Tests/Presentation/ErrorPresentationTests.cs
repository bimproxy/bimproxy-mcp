// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class ErrorPresentationTests
{
    // The decision for every error code of the contract.
    private static readonly Dictionary<string, ErrorKind> Expected = new(StringComparer.Ordinal)
    {
        [ErrorCodes.InvalidArguments] = ErrorKind.AiAdjusted,
        [ErrorCodes.AmbiguousName] = ErrorKind.AiAdjusted,
        [ErrorCodes.ToolNotFound] = ErrorKind.AiAdjusted,
        [ErrorCodes.UnknownAlias] = ErrorKind.AiAdjusted,
        [ErrorCodes.ReferenceNotFound] = ErrorKind.AiAdjusted,
        [ErrorCodes.WrongDocumentKind] = ErrorKind.AiAdjusted,
        [ErrorCodes.StaleModelVersion] = ErrorKind.AiAdjusted,
        [ErrorCodes.ModelChangedDuringChain] = ErrorKind.AiAdjusted,
        [ErrorCodes.ChainNoRows] = ErrorKind.AiAdjusted,
        [ErrorCodes.ChangesUnavailable] = ErrorKind.AiAdjusted,
        [ErrorCodes.IdempotencyConflict] = ErrorKind.AiAdjusted,
        [ErrorCodes.ScriptCompileFailed] = ErrorKind.AiAdjusted,
        [ErrorCodes.ScriptRefused] = ErrorKind.AiAdjusted,
        [ErrorCodes.ConfirmationRequired] = ErrorKind.Handshake,
        [ErrorCodes.AiAccessOff] = ErrorKind.Refused,
        [ErrorCodes.ConfirmationDeclined] = ErrorKind.Refused,
        [ErrorCodes.CircuitOpen] = ErrorKind.Refused,
        [ErrorCodes.FolderNotAllowed] = ErrorKind.Refused,
        [ErrorCodes.Cancelled] = ErrorKind.Refused,
        [ErrorCodes.ExpertModeOff] = ErrorKind.Refused,
        [ErrorCodes.UserRefused] = ErrorKind.Refused,
        [ErrorCodes.DialogAnswersOff] = ErrorKind.Refused,
        [ErrorCodes.ScriptFailed] = ErrorKind.Failed,
        [ErrorCodes.ScriptTimeout] = ErrorKind.Failed,
        [ErrorCodes.ElementOwnedByOther] = ErrorKind.Failed,
        [ErrorCodes.DocumentNotFound] = ErrorKind.Failed,
        [ErrorCodes.LimitExceeded] = ErrorKind.Failed,
        [ErrorCodes.ViewNotCapturable] = ErrorKind.Failed,
        [ErrorCodes.RevitUnavailable] = ErrorKind.Failed,
        [ErrorCodes.RevitInstanceAmbiguous] = ErrorKind.Failed,
        [ErrorCodes.RevitBusy] = ErrorKind.Failed,
        [ErrorCodes.RevitDialogOpen] = ErrorKind.Failed,
        [ErrorCodes.RevitEditMode] = ErrorKind.Failed,
        [ErrorCodes.DocumentReadOnly] = ErrorKind.Failed,
        [ErrorCodes.DocumentSynchronizing] = ErrorKind.Failed,
        [ErrorCodes.NoDocument] = ErrorKind.Failed,
        [ErrorCodes.Timeout] = ErrorKind.Failed,
        [ErrorCodes.InternalError] = ErrorKind.Failed,
        [ErrorCodes.CaptureBlocked] = ErrorKind.Failed,
        [ErrorCodes.WithheldByPrivacy] = ErrorKind.Refused,
        [ErrorCodes.RevitFailure] = ErrorKind.Failed,
        [ErrorCodes.UndoConflict] = ErrorKind.Informational,
    };

    public static TheoryData<string, ErrorKind> Table()
    {
        var data = new TheoryData<string, ErrorKind>();
        foreach (KeyValuePair<string, ErrorKind> pair in Expected)
        {
            data.Add(pair.Key, pair.Value);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Table))]
    public void Each_error_code_is_classified_as_decided(string code, ErrorKind expected)
    {
        ErrorPresentation.Classify(code).Should().Be(expected);
        ErrorPresentation.IsRealFailure(code).Should().Be(expected == ErrorKind.Failed);
    }

    [Fact]
    public void Every_error_code_of_the_contract_has_a_decision()
    {
        string[] all = typeof(ErrorCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToArray();

        all.Should().NotBeEmpty();
        all.Except(Expected.Keys).Should().BeEmpty("a new error code must be classified (AI adjusted, refused or failed) on purpose");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("some_future_code")]
    public void Unknown_codes_are_real_failures(string? code)
    {
        ErrorPresentation.Classify(code).Should().Be(ErrorKind.Failed);
    }
}
