// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Core.Tests.Expert;

/// <summary>The list of saved modules in the Expert mode settings: rows, code on demand, delete, invalid files.</summary>
public sealed class ScriptModulesModelTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bimproxy-modules-ui-" + Guid.NewGuid().ToString("N"));

    public ScriptModulesModelTests()
    {
        _ = Directory.CreateDirectory(_folder);
        (BimproxySettings.Default with { Expert = new ExpertSettings(ExpertMode.AskEachTime) }).TrySave(SettingsPath).Should().BeTrue();
        Store = new ScriptModuleStore(SettingsPath, () => new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero));
    }

    private string SettingsPath => Path.Combine(_folder, "settings.json");

    private ScriptModuleStore Store { get; }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private ScriptModulesModel Model() => new(Store, key => "[" + key + "]");

    [Fact]
    public void An_empty_store_shows_an_empty_list()
    {
        ScriptModulesModel model = Model();

        model.Rows.Should().BeEmpty();
        model.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void A_row_shows_the_name_the_purpose_the_date_and_the_mode_and_hides_the_code()
    {
        _ = Store.Save("number-doors", "Numbers the doors of a level.", "write", "ctx.Log(1);");

        ScriptModuleRow row = Model().Rows.Should().ContainSingle().Subject;

        row.Name.Should().Be("number-doors");
        row.Purpose.Should().Be("Numbers the doors of a level.");
        row.HasPurpose.Should().BeTrue();
        row.Details.Should().Contain("[Settings_ModuleModeWrite]").And.Contain("2026");
        row.IsValid.Should().BeTrue();
        row.IsCodeShown.Should().BeFalse();
        row.Code.Should().BeNull();
        row.ShowCodeLabel.Should().Be("[Settings_ModuleShowCode]");
        row.DeleteLabel.Should().Be("[Settings_ModuleDelete]");
    }

    [Fact]
    public void A_read_module_says_so()
    {
        _ = Store.Save("count-walls", "Counts walls.", "read", "ctx.Log(1);");

        Model().Rows.Single().Details.Should().Contain("[Settings_ModuleModeRead]");
    }

    [Fact]
    public void Show_the_code_reads_it_from_the_store_and_a_second_click_hides_it()
    {
        _ = Store.Save("number-doors", "p", "write", "ctx.Log(1);");
        ScriptModuleRow row = Model().Rows.Single();

        row.ShowCodeCommand.Execute(null);

        row.IsCodeShown.Should().BeTrue();
        row.Code.Should().Be("ctx.Log(1);");
        row.ShowCodeLabel.Should().Be("[Settings_ModuleHideCode]");

        row.ShowCodeCommand.Execute(null);

        row.IsCodeShown.Should().BeFalse();
        row.Code.Should().BeNull();
    }

    [Fact]
    public void Delete_removes_the_file_and_the_row()
    {
        _ = Store.Save("number-doors", "p", "write", "ctx.Log(1);");
        _ = Store.Save("count-walls", "p", "read", "ctx.Log(2);");
        ScriptModulesModel model = Model();

        model.Rows.Single(r => r.Name == "number-doors").DeleteCommand.Execute(null);

        model.Rows.Select(r => r.Name).Should().Equal("count-walls");
        Store.Exists("number-doors").Should().BeFalse();
    }

    [Fact]
    public void A_file_edited_on_disk_is_shown_as_invalid_and_its_code_cannot_be_shown()
    {
        _ = Store.Save("number-doors", "p", "write", "ctx.Log(1);");
        string file = Path.Combine(_folder, ScriptModuleStore.FolderName, "number-doors.json");
        File.WriteAllText(file, File.ReadAllText(file).Replace("ctx.Log(1);", "ctx.Log(666);", StringComparison.Ordinal));
        ScriptModuleRow row = Model().Rows.Single();

        row.IsValid.Should().BeFalse();
        row.Details.Should().Be("[Settings_ModuleInvalid]");
        row.HasPurpose.Should().BeFalse();
        row.ShowCodeCommand.CanExecute(null).Should().BeFalse();
        row.ShowCodeCommand.Execute(null);
        row.Code.Should().BeNull("the code of a file that does not verify is never shown as if it were the module");
        row.DeleteCommand.Execute(null);
        Store.Exists("number-doors").Should().BeFalse("the user can delete it");
    }

    [Fact]
    public void A_file_that_became_invalid_after_the_list_was_read_does_not_show_its_code()
    {
        _ = Store.Save("number-doors", "p", "write", "ctx.Log(1);");
        ScriptModulesModel model = Model();
        string file = Path.Combine(_folder, ScriptModuleStore.FolderName, "number-doors.json");
        File.WriteAllText(file, File.ReadAllText(file).Replace("ctx.Log(1);", "ctx.Log(666);", StringComparison.Ordinal));

        model.Rows.Single().ShowCodeCommand.Execute(null);

        model.Rows.Single().IsValid.Should().BeFalse("the list was read again");
        model.Rows.Single().Code.Should().BeNull();
    }

    [Fact]
    public void Refresh_follows_the_store_and_keeps_the_code_that_was_open()
    {
        _ = Store.Save("number-doors", "p", "write", "ctx.Log(1);");
        ScriptModulesModel model = Model();
        model.Rows.Single().ShowCodeCommand.Execute(null);

        _ = Store.Save("count-walls", "p", "read", "ctx.Log(2);");
        model.Refresh();

        model.Rows.Select(r => r.Name).Should().Equal("count-walls", "number-doors");
        model.Rows.Single(r => r.Name == "number-doors").IsCodeShown.Should().BeTrue();
        model.Rows.Single(r => r.Name == "count-walls").IsCodeShown.Should().BeFalse();
    }

    [Fact]
    public void The_panel_model_has_no_way_to_store_a_module()
    {
        typeof(ScriptModulesModel).GetMethods().Select(m => m.Name).Should().NotContain("Save");
        typeof(ScriptModuleRow).GetMethods().Select(m => m.Name).Should().NotContain("Save");
    }
}
