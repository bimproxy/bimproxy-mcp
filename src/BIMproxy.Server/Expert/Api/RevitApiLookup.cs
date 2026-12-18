// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Server.Expert.Api;

/// <summary>
/// Finds the Revit API of the running Revit and keeps one <see cref="RevitApiIndex"/> per Revit year for the life of the server.
/// </summary>
internal sealed class RevitApiLookup
{
    private readonly Func<CancellationToken, Task<SessionInfo>> _session;
    private readonly Func<SessionInfo, int, ScriptReferenceSet?> _referencesFor;
    private readonly ConcurrentDictionary<int, Lazy<Task<RevitApiIndex>>> _byYear = new();

    /// <summary>Initializes a new instance.</summary>
    /// <param name="session">Gets the session of the Revit the server talks to</param>
    /// <param name="referencesFor">Gets the assemblies of that Revit session and year, or null when they cannot be found</param>
    public RevitApiLookup(Func<CancellationToken, Task<SessionInfo>> session, Func<SessionInfo, int, ScriptReferenceSet?> referencesFor)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _referencesFor = referencesFor ?? throw new ArgumentNullException(nameof(referencesFor));
    }

    /// <summary>Gets the index for the year of the running Revit, building it the first time.</summary>
    /// <returns>The index</returns>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task<RevitApiIndex> GetAsync(CancellationToken cancellationToken)
    {
        SessionInfo session = await _session(cancellationToken).ConfigureAwait(false);
        int year = int.TryParse(session.HostVersion, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        Lazy<Task<RevitApiIndex>> entry = _byYear.GetOrAdd(year, _ => new Lazy<Task<RevitApiIndex>>(() => Task.Run(() => Build(session, year), CancellationToken.None)));
        try
        {
            return await entry.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (BimproxyException)
        {
            // A failure is not kept: Revit may have been started again with its installation in place.
            _ = _byYear.TryRemove(new System.Collections.Generic.KeyValuePair<int, Lazy<Task<RevitApiIndex>>>(year, entry));
            throw;
        }
    }

    private RevitApiIndex Build(SessionInfo session, int year)
    {
        ScriptReferenceSet references = _referencesFor(session, year)
            ?? throw new BimproxyException(
                ErrorCodes.RevitUnavailable,
                "BIMproxy could not find the Revit installation to read the API from.",
                "Check that Revit is still running, then retry. If it keeps failing, ask the user to restart Revit.");
        return RevitApiIndex.Create(references, year);
    }
}
