// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Server.Diagnostics;

namespace BIMproxy.Server.Tests;

public sealed class StartupDiagnosticsTests
{
    [Theory]
    [InlineData(@"C:\Users\a\AppData\Local\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Local\BIMproxy\server\", true)]
    [InlineData(@"c:\users\a\appdata\local\packages\claude_x\localcache\local\bimproxy\server", true)]
    [InlineData(@"C:\Users\a\AppData\Local\BIMproxy\server\", false)]
    [InlineData(@"C:\Packages\LocalCache\server\", false)]
    public void A_server_folder_under_a_package_local_cache_is_a_private_copy(string path, bool expected)
    {
        StartupDiagnostics.IsPackagedPrivateCopy(path).Should().Be(expected);
    }
}
