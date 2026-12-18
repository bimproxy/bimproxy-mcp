// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Tests.Documents;

public sealed class OpenWorksetSelectionTests
{
    private static readonly WorksetChoice[] Available = [new(3, "Shell"), new(4, "Interiors"), new(5, "Site")];

    [Fact]
    public void Names_resolve_to_ids_without_case_or_duplicates()
    {
        OpenWorksetSelection.Resolve([" shell ", "SITE", "Shell"], Available).Should().Equal(3, 5);
    }

    [Fact]
    public void An_unknown_name_is_refused_with_the_names_of_the_file()
    {
        Action act = () => OpenWorksetSelection.Resolve(["Shell", "Roof"], Available);

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Details!["unknown"].Value.Should().Be("Roof");
        ex.Details["available"].Value.Should().Contain("Interiors");
    }

    [Fact]
    public void The_arguments_are_checked_before_the_file_is_read()
    {
        OpenWorksetSelection.CheckArguments(null, null, workshared: false);
        OpenWorksetSelection.CheckArguments(["Shell"], false, workshared: true);
        new Action(() => OpenWorksetSelection.CheckArguments(["Shell"], true, true)).Should().Throw<BimproxyException>().Which.Message.Should().Contain("contradict");
        new Action(() => OpenWorksetSelection.CheckArguments(["Shell"], null, false)).Should().Throw<BimproxyException>().Which.Message.Should().Contain("not workshared");
        new Action(() => OpenWorksetSelection.CheckArguments([" "], null, true)).Should().Throw<BimproxyException>();
        new Action(() => OpenWorksetSelection.CheckArguments([], null, true)).Should().Throw<BimproxyException>();
    }
}
