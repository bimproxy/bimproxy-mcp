// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Exports;

namespace BIMproxy.Core.Tests.Exports;

public sealed class SharedParametersArgumentsTests
{
    private static ExportRequest Request(Func<ExportRequest, ExportRequest>? change = null)
    {
        var request = new ExportRequest { Format = "shared-parameters", Folder = "exports" };
        return change is null ? request : change(request);
    }

    private static BimproxyException Refused(ExportRequest request)
    {
        Action act = () => ExportArguments.Validate(request);
        return act.Should().Throw<BimproxyException>().Which;
    }

    [Fact]
    public void Shared_parameters_is_a_known_format_written_as_a_txt_file()
    {
        ExportFormats.All.Should().Contain("shared-parameters");

        ValidatedExport v = ExportArguments.Validate(Request());

        v.Format.Should().Be("shared-parameters");
        ExportArguments.Extension("shared-parameters").Should().Be("txt");
    }

    [Fact]
    public void The_file_name_loses_its_txt_extension()
    {
        ValidatedExport v = ExportArguments.Validate(Request(r => r with { FileName = "model-shared.txt" }));

        v.FileName.Should().Be("model-shared");
    }

    [Fact]
    public void Views_and_sheets_are_refused()
    {
        Refused(Request(r => r with { ViewIds = [10] })).Code.Should().Be(ErrorCodes.InvalidArguments);
        Refused(Request(r => r with { SheetIds = [10] })).Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Arguments_of_other_formats_are_refused()
    {
        Refused(Request(r => r with { Parameters = ["Mark"] })).Code.Should().Be(ErrorCodes.InvalidArguments);
        Refused(Request(r => r with { Delimiter = "tab" })).Code.Should().Be(ErrorCodes.InvalidArguments);
        Refused(Request(r => r with { DataFormat = "json" })).Code.Should().Be(ErrorCodes.InvalidArguments);
        Refused(Request(r => r with { Scope = "model" })).Code.Should().Be(ErrorCodes.InvalidArguments);
        Refused(Request(r => r with { Combine = true })).Code.Should().Be(ErrorCodes.InvalidArguments);
        Refused(Request(r => r with { Categories = ["OST_Walls"] })).Code.Should().Be(ErrorCodes.InvalidArguments);
    }
}
