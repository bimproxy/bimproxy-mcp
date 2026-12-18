// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Exports;

namespace BIMproxy.Core.Tests.Exports;

public sealed class ExportNamingTests
{
    [Theory]
    [InlineData("Plan A-101", "Plan A-101")]
    [InlineData("a/b\\c:d*e?f\"g<h>i|j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("  spaced   out  ", "spaced out")]
    [InlineData("...dots...", "dots")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("", "fallback")]
    [InlineData("   ", "fallback")]
    [InlineData(null, "fallback")]
    public void Sanitize_makes_a_safe_file_name(string? input, string expected)
    {
        ExportNaming.Sanitize(input, "fallback").Should().Be(expected);
    }

    [Fact]
    public void Sanitize_limits_the_length_and_never_returns_an_empty_name()
    {
        ExportNaming.Sanitize(new string('x', 500), "f").Length.Should().Be(ExportNaming.MaxLength);
        ExportNaming.Sanitize("...", "...").Should().Be("export");
    }

    [Fact]
    public void StripExtension_removes_only_the_extension_of_the_format()
    {
        ExportNaming.StripExtension("plan.PDF", ".pdf").Should().Be("plan");
        ExportNaming.StripExtension("plan.dwg", ".pdf").Should().Be("plan.dwg");
        ExportNaming.StripExtension(".pdf", ".pdf").Should().Be(".pdf");
        ExportNaming.StripExtension(null, ".pdf").Should().BeNull();
    }
}

public sealed class CsvWriterTests
{
    [Fact]
    public void Cells_with_delimiter_quote_or_line_break_are_quoted()
    {
        var csv = new CsvWriter();
        csv.AddTextRow(["a,b", "say \"hi\"", "two\nlines", "plain", null]);

        csv.ToString().Should().Be("\"a,b\",\"say \"\"hi\"\"\",\"two\nlines\",plain,\r\n");
    }

    [Fact]
    public void Tab_delimited_rows_quote_tabs_not_commas()
    {
        var csv = new CsvWriter('\t');
        csv.AddTextRow(["a,b", "x\ty"]);

        csv.ToString().Should().Be("a,b\t\"x\ty\"\r\n");
    }

    [Theory]
    [InlineData("=SUM(A1:A2)", "'=SUM(A1:A2)")]
    [InlineData("+1", "'+1")]
    [InlineData("-1", "'-1")]
    [InlineData("@cmd", "'@cmd")]
    [InlineData("Level 1", "Level 1")]
    public void Text_that_a_spreadsheet_would_run_as_a_formula_is_neutralized(string text, string expected)
    {
        new CsvWriter().Escape(text, neutralizeFormulas: true).Should().Be(expected);
    }

    [Fact]
    public void Numbers_are_written_as_they_are()
    {
        var csv = new CsvWriter();
        csv.AddMixedRow(["R-1", "-12.5"], [true, false]);

        csv.ToString().Should().Be("R-1,-12.5\r\n");
    }

    [Fact]
    public void Mixed_rows_need_one_flag_per_cell()
    {
        var csv = new CsvWriter();
        Action act = () => csv.AddMixedRow(["a", "b"], [true]);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void An_unusual_delimiter_is_refused()
    {
        Action act = () => _ = new CsvWriter('|');

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}

public sealed class ExportArgumentsTests
{
    private static ExportRequest Request(string format, Func<ExportRequest, ExportRequest>? change = null)
    {
        var request = new ExportRequest { Format = format, Folder = "exports" };
        return change is null ? request : change(request);
    }

    private static BimproxyException Refused(ExportRequest request)
    {
        Action act = () => ExportArguments.Validate(request);
        return act.Should().Throw<BimproxyException>().Which;
    }

    [Fact]
    public void A_pdf_of_sheets_is_valid_and_the_name_is_sanitized()
    {
        ValidatedExport v = ExportArguments.Validate(Request("PDF", r => r with { SheetIds = [10, 11, 10], FileName = " A/B.pdf ", Combine = true }));

        v.Format.Should().Be("pdf");
        v.SheetIds.Should().Equal(10, 11);
        v.FileName.Should().Be("A_B");
        v.Combine.Should().BeTrue();
        v.Overwrite.Should().BeFalse();
    }

    [Fact]
    public void Defaults_are_png_at_150_dpi_with_a_comma()
    {
        ValidatedExport v = ExportArguments.Validate(Request("image", r => r with { ViewIds = [5] }));

        v.ImageDpi.Should().Be(150);
        v.ImageFormat.Should().Be("png");
        v.Tab.Should().BeFalse();
    }

    [Fact]
    public void Confirm_means_overwrite()
    {
        ExportArguments.Validate(Request("room_data_csv", r => r with { Confirm = true })).Overwrite.Should().BeTrue();
    }

    [Theory]
    [InlineData("pdf")]
    [InlineData("dwg")]
    [InlineData("dxf")]
    [InlineData("dgn")]
    [InlineData("dwf")]
    [InlineData("fbx")]
    [InlineData("image")]
    [InlineData("schedule_csv")]
    public void View_formats_need_views(string format)
    {
        BimproxyException error = Refused(Request(format));

        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Message.Should().Contain("views");
    }

    [Fact]
    public void An_unknown_format_is_refused_with_the_list()
    {
        BimproxyException error = Refused(Request("rvt"));

        error.Hint.Should().Contain("pdf").And.Contain("room_data_csv");
    }

    [Theory]
    [InlineData("dwg", "ifcVersion")]
    [InlineData("pdf", "setupName")]
    [InlineData("ifc", "combine")]
    [InlineData("pdf", "scope")]
    [InlineData("ifc", "imageFormat")]
    [InlineData("pdf", "delimiter")]
    public void An_option_of_another_format_is_refused(string format, string option)
    {
        ExportRequest request = Request(format, r => r with { ViewIds = [1] });
        request = option switch
        {
            "ifcVersion" => request with { IfcVersion = "IFC4" },
            "setupName" => request with { SetupName = "Setup" },
            "combine" => request with { Combine = true },
            "scope" => request with { Scope = "model" },
            "imageFormat" => request with { ImageFormat = "png" },
            _ => request with { Delimiter = "tab" },
        };
        if (format == "ifc")
        {
            request = request with { ViewIds = null };
        }

        BimproxyException error = Refused(request);

        error.Message.Should().Contain("does not apply");
    }

    [Fact]
    public void Ifc_with_scope_view_needs_exactly_one_view_and_model_scope_takes_none()
    {
        Refused(Request("ifc", r => r with { Scope = "view" })).Message.Should().Contain("exactly one");
        Refused(Request("nwc", r => r with { Scope = "view", ViewIds = [1, 2] })).Message.Should().Contain("exactly one");
        Refused(Request("ifc", r => r with { ViewIds = [1] })).Message.Should().Contain("only used with scope 'view'");

        ExportArguments.Validate(Request("ifc", r => r with { Scope = "view", ViewIds = [7], IfcVersion = "IFC4" })).ViewScope.Should().BeTrue();
        ExportArguments.Validate(Request("nwc")).ViewScope.Should().BeFalse();
    }

    [Fact]
    public void Room_data_and_gbxml_take_no_views()
    {
        Refused(Request("room_data_csv", r => r with { ViewIds = [1] })).Message.Should().Contain("takes no views");
        Refused(Request("gbxml", r => r with { ViewIds = [1] })).Message.Should().Contain("takes no views");
        Refused(Request("ifc", r => r with { SheetIds = [1] })).Message.Should().Contain("does not take sheets");
    }

    [Theory]
    [InlineData(100)]
    [InlineData(0)]
    public void Resolution_must_be_one_of_the_offered_values(int dpi)
    {
        Refused(Request("image", r => r with { ViewIds = [1], ImageResolutionDpi = dpi })).Message.Should().Contain("72, 150, 300 or 600");
    }

    [Fact]
    public void Image_format_and_delimiter_values_are_checked()
    {
        Refused(Request("image", r => r with { ViewIds = [1], ImageFormat = "gif" })).Message.Should().Contain("png");
        Refused(Request("schedule_csv", r => r with { ViewIds = [1], Delimiter = "semicolon" })).Message.Should().Contain("comma");
        Refused(Request("ifc", r => r with { Scope = "everything" })).Message.Should().Contain("scope");
    }

    [Fact]
    public void Too_many_views_or_invalid_ids_are_refused()
    {
        BimproxyException many = Refused(Request("pdf", r => r with { ViewIds = Enumerable.Range(1, 201).Select(i => (long)i).ToList() }));
        many.Code.Should().Be(ErrorCodes.LimitExceeded);

        Refused(Request("pdf", r => r with { ViewIds = [0] })).Message.Should().Contain("invalid id");
    }

    [Fact]
    public void Extensions_follow_the_format()
    {
        ExportArguments.Extension("gbxml").Should().Be("xml");
        ExportArguments.Extension("room_data_csv").Should().Be("csv");
        ExportArguments.Extension("ifc").Should().Be("ifc");
    }
}

public sealed class ExportPublisherTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bimproxy-export-tests-" + Guid.NewGuid().ToString("N"));

    public ExportPublisherTests()
    {
        _ = Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Files_are_moved_to_the_target_and_the_staging_folder_goes_away()
    {
        string target = Path.Combine(_root, "out", "sub");
        string staging = ExportPublisher.CreateStaging(target);
        File.WriteAllText(Path.Combine(staging, "a.pdf"), "12345");

        IReadOnlyList<PublishedFile> files = ExportPublisher.Publish(staging, target, overwrite: false, out bool overwrote);
        ExportPublisher.DeleteStaging(staging);

        overwrote.Should().BeFalse();
        files.Should().ContainSingle().Which.SizeBytes.Should().Be(5);
        File.Exists(Path.Combine(target, "a.pdf")).Should().BeTrue();
        Directory.Exists(staging).Should().BeFalse();
        Directory.GetFileSystemEntries(target).Should().ContainSingle();
    }

    [Fact]
    public void A_junction_below_the_target_is_refused_before_any_move()
    {
        string target = Path.Combine(_root, "out");
        string outside = Path.Combine(_root, "elsewhere");
        _ = Directory.CreateDirectory(target);
        _ = Directory.CreateDirectory(outside);
        string staging = ExportPublisher.CreateStaging(target);
        _ = Directory.CreateDirectory(Path.Combine(staging, "sub"));
        File.WriteAllText(Path.Combine(staging, "sub", "a.pdf"), "x");
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + Path.Combine(target, "sub") + "\" \"" + outside + "\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        using (System.Diagnostics.Process process = System.Diagnostics.Process.Start(start)!)
        {
            process.WaitForExit();
        }

        try
        {
            Directory.Exists(Path.Combine(target, "sub")).Should().BeTrue("the junction must have been created");

            Action act = () => ExportPublisher.Publish(staging, target, overwrite: false, out _);

            act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.FolderNotAllowed);
            Directory.GetFileSystemEntries(outside).Should().BeEmpty();
        }
        finally
        {
            // The junction is removed by itself: a recursive delete of its parent fails on it.
            ExportPublisher.DeleteStaging(staging);
            if (Directory.Exists(Path.Combine(target, "sub")))
            {
                Directory.Delete(Path.Combine(target, "sub"));
            }
        }
    }

    [Fact]
    public void An_existing_file_is_refused_without_confirm_and_nothing_is_written()
    {
        string target = Path.Combine(_root, "out");
        _ = Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.pdf"), "old");
        string staging = ExportPublisher.CreateStaging(target);
        File.WriteAllText(Path.Combine(staging, "keep.pdf"), "new");
        File.WriteAllText(Path.Combine(staging, "other.pdf"), "other");

        Action act = () => ExportPublisher.Publish(staging, target, overwrite: false, out _);

        BimproxyException error = act.Should().Throw<BimproxyException>().Which;
        error.Code.Should().Be(ErrorCodes.ConfirmationRequired);
        error.Details.Should().ContainKey("existing1");
        File.ReadAllText(Path.Combine(target, "keep.pdf")).Should().Be("old");
        File.Exists(Path.Combine(target, "other.pdf")).Should().BeFalse("a refused call writes nothing");
    }

    [Fact]
    public void Confirm_replaces_the_existing_file()
    {
        string target = Path.Combine(_root, "out");
        _ = Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.pdf"), "old");
        string staging = ExportPublisher.CreateStaging(target);
        File.WriteAllText(Path.Combine(staging, "keep.pdf"), "newer");

        ExportPublisher.Publish(staging, target, overwrite: true, out bool overwrote);

        overwrote.Should().BeTrue();
        File.ReadAllText(Path.Combine(target, "keep.pdf")).Should().Be("newer");
    }

    [Fact]
    public void A_failed_overwrite_puts_every_previous_file_back_and_leaves_no_temporary_file()
    {
        string target = Path.Combine(_root, "out");
        _ = Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.pdf"), "old-a");
        File.WriteAllText(Path.Combine(target, "b.pdf"), "old-b");
        string staging = ExportPublisher.CreateStaging(target);
        File.WriteAllText(Path.Combine(staging, "a.pdf"), "new-a");
        File.WriteAllText(Path.Combine(staging, "b.pdf"), "new-b");

        // b.pdf is open in another program: it cannot be moved aside, after a.pdf already was.
        using (new FileStream(Path.Combine(target, "b.pdf"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Action act = () => ExportPublisher.Publish(staging, target, overwrite: true, out _);

            BimproxyException error = act.Should().Throw<BimproxyException>().Which;
            error.Code.Should().Be(ErrorCodes.RevitFailure);
            error.Message.Should().NotContain(_root);
            error.Hint.Should().NotContain(_root);
            error.InnerException.Should().NotBeNull();
        }

        File.ReadAllText(Path.Combine(target, "a.pdf")).Should().Be("old-a");
        File.ReadAllText(Path.Combine(target, "b.pdf")).Should().Be("old-b");
        Directory.GetFiles(target, "*", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).Should().BeEquivalentTo("a.pdf", "b.pdf");
    }

    [Fact]
    public void A_successful_overwrite_leaves_no_temporary_file()
    {
        string target = Path.Combine(_root, "out");
        _ = Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.pdf"), "old");
        string staging = ExportPublisher.CreateStaging(target);
        File.WriteAllText(Path.Combine(staging, "a.pdf"), "new");

        _ = ExportPublisher.Publish(staging, target, overwrite: true, out _);
        ExportPublisher.DeleteStaging(staging);

        Directory.GetFileSystemEntries(target).Should().ContainSingle().Which.Should().EndWith("a.pdf");
        File.ReadAllText(Path.Combine(target, "a.pdf")).Should().Be("new");
    }

    [Fact]
    public void A_target_folder_that_cannot_be_created_is_a_fixed_error_without_the_path()
    {
        string blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "a file where a folder is wanted");

        Action act = () => ExportPublisher.CreateStaging(Path.Combine(blocker, "sub"));

        BimproxyException error = act.Should().Throw<BimproxyException>().Which;
        error.Code.Should().Be(ErrorCodes.RevitFailure);
        error.Message.Should().NotContain(_root);
    }

    [Fact]
    public void FindExisting_lists_only_the_names_that_exist()
    {
        File.WriteAllText(Path.Combine(_root, "taken.ifc"), "x");

        ExportPublisher.FindExisting(_root, ["free.ifc", "taken.ifc"]).Should().Equal("taken.ifc");
    }

    [Fact]
    public void EnsureFree_refuses_before_any_export_work()
    {
        File.WriteAllText(Path.Combine(_root, "taken.ifc"), "x");

        Action refused = () => ExportPublisher.EnsureFree(_root, ["free.ifc", "taken.ifc"], overwrite: false);
        refused.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.ConfirmationRequired);

        ExportPublisher.EnsureFree(_root, ["taken.ifc"], overwrite: true);
        ExportPublisher.EnsureFree(_root, ["free.ifc"], overwrite: false);
    }

    [Fact]
    public void An_export_that_wrote_nothing_is_a_revit_failure()
    {
        string staging = ExportPublisher.CreateStaging(_root);

        Action act = () => ExportPublisher.Publish(staging, _root, overwrite: false, out _);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.RevitFailure);
    }

    [Fact]
    public void Only_staging_folders_are_deleted()
    {
        string other = Path.Combine(_root, "precious");
        _ = Directory.CreateDirectory(other);

        ExportPublisher.DeleteStaging(other);

        Directory.Exists(other).Should().BeTrue();
    }
}
