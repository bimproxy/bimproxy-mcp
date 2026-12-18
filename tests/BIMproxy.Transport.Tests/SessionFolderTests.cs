// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using BIMproxy.Contracts;
using BIMproxy.Transport.Discovery;

namespace BIMproxy.Transport.Tests;

// The tests change process environment variables: they run alone, never beside a test that opens the default store.
[CollectionDefinition(nameof(SessionFolderTests), DisableParallelization = true)]
[Collection(nameof(SessionFolderTests))]
public sealed class SessionFolderTests : IDisposable
{
    private readonly string? _savedRoot = Environment.GetEnvironmentVariable(BimproxyPaths.DataRootVariable);
    private readonly string? _savedSessions = Environment.GetEnvironmentVariable(SessionStore.DirectoryOverrideVariable);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bimproxy-session-root-" + Guid.NewGuid().ToString("N"));

    public SessionFolderTests() => Environment.SetEnvironmentVariable(SessionStore.DirectoryOverrideVariable, null);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(BimproxyPaths.DataRootVariable, _savedRoot);
        Environment.SetEnvironmentVariable(SessionStore.DirectoryOverrideVariable, _savedSessions);
    }

    [Fact]
    public void The_sessions_folder_follows_the_data_folder()
    {
        // The add-in and the server of one setup read the same variable, so they look in the same folder.
        Environment.SetEnvironmentVariable(BimproxyPaths.DataRootVariable, _root);

        new SessionStore().Directory.Should().Be(Path.Combine(_root, "sessions"));
    }

    [Fact]
    public void The_sessions_variable_wins_over_the_data_folder()
    {
        string sessions = Path.Combine(_root, "elsewhere");
        Environment.SetEnvironmentVariable(BimproxyPaths.DataRootVariable, _root);
        Environment.SetEnvironmentVariable(SessionStore.DirectoryOverrideVariable, sessions);

        new SessionStore().Directory.Should().Be(sessions);
    }
}
