// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Expert;

namespace BIMproxy.Core.Tests.Expert;

/// <summary>The Revit dialogs BIMproxy answers itself, whatever the dialog settings.</summary>
public sealed class KnownDialogsTests
{
    [Fact]
    public void Renaming_a_plan_view_answers_no_so_the_level_keeps_its_name()
    {
        KnownDialogAnswer? answer = KnownDialogs.Find("TaskDialog_Confirm_Plan_View_Rename");

        answer.Should().NotBeNull();
        answer!.Button.Should().Be("no");
        answer.ResultCode.Should().Be(7);
        answer.WarningCode.Should().Be("level_name_kept");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("taskdialog_confirm_plan_view_rename")]
    [InlineData("TaskDialog_Confirm_Plan_View_Rename_Other")]
    [InlineData("Dialog_Revit_DocWarnDialog")]
    public void Any_other_dialog_has_no_built_in_answer(string? dialogId)
    {
        KnownDialogs.Find(dialogId).Should().BeNull();
    }
}
