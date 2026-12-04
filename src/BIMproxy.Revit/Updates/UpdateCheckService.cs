// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Core.Updates;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Revit.Updates;

/// <summary>
/// The only network code of BIMproxy (ADR 0029; a repository rule test keeps it so). When, and only when, the user turned the
/// update notice on, it asks the public GitHub API for the number of the latest release: once a day, on a background thread,
/// one GET to one fixed address, no cookie, no redirect followed, nothing about the user, the computer or the model sent.
/// It never downloads or runs anything: the user opens the release page in the browser if they want to.
/// </summary>
public sealed partial class UpdateCheckService : IUpdateChecker, IDisposable
{
    /// <summary>Wait after Revit starts before the first check, so that it never competes with loading Revit.</summary>
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(60);

    /// <summary>How often the background loop looks whether a check is due (a Revit session can last days).</summary>
    private static readonly TimeSpan DueLookInterval = TimeSpan.FromHours(1);

    private readonly UpdateNoticeStore _store;
    private readonly ILogger<UpdateCheckService> _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly HttpClient _client;
    private int _started;
    private int _disposed;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="store">The update notice state.</param>
    /// <param name="logger">The add-in log (status codes and exception types only).</param>
    public UpdateCheckService(UpdateNoticeStore store, ILogger<UpdateCheckService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var handler = new HttpClientHandler
        {
            // One fixed host: a redirect would lead elsewhere, so it is never followed.
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false,

            // The system proxy of the company, with the Windows sign-in it expects (never sent to GitHub itself).
            UseProxy = true,
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = UpdateEndpoint.Timeout,
            MaxResponseContentBufferSize = UpdateEndpoint.MaxResponseBytes,
        };
    }

    /// <summary>Starts the background loop (first look one minute after Revit starts, then every hour). Idempotent.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        CancellationToken token = _stop.Token;
        _ = Task.Run(() => RunAsync(token), token);
    }

    /// <inheritdoc />
    public async Task<UpdateCheckOutcome> CheckNowAsync(CancellationToken cancellationToken)
    {
        if (!_store.IsOn)
        {
            return UpdateCheckOutcome.Off;
        }

        if (Volatile.Read(ref _disposed) == 1)
        {
            return UpdateCheckOutcome.Unavailable;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        await _oneAtATime.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            return await AskAsync(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _ = _oneAtATime.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Idempotent: the container disposes this instance once per registration (the class and <see cref="IUpdateChecker"/>),
    /// and a second call must not throw while Revit closes.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _stop.Cancel();
        _client.Dispose();
        _stop.Dispose();
        _oneAtATime.Dispose();
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(FirstCheckDelay, token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                if (_store.IsDue)
                {
                    _ = await CheckNowAsync(token).ConfigureAwait(false);
                }

                await Task.Delay(DueLookInterval, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Revit is closing.
        }
        catch (ObjectDisposedException)
        {
            // Revit is closing: the service was disposed while the loop waited.
        }
    }

    private async Task<UpdateCheckOutcome> AskAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(UpdateEndpoint.LatestReleaseApi));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue(UpdateEndpoint.UserAgent, null));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

        // An unchanged answer is an empty 304: send the tag only when the version it stands for is known.
        UpdateNoticeState state = _store.Current;
        if (state.ETag is not null && state.Latest is not null)
        {
            _ = request.Headers.TryAddWithoutValidation("If-None-Match", state.ETag);
        }

        try
        {
            using HttpResponseMessage response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!string.Equals(response.RequestMessage?.RequestUri?.Host, UpdateEndpoint.ApiHost, StringComparison.OrdinalIgnoreCase))
            {
                LogRefused(_logger, "host");
                return UpdateCheckOutcome.Unavailable;
            }

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                _ = _store.RecordUnchanged();
                return Outcome();
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                LogUnavailable(_logger, (int)response.StatusCode);
                return UpdateCheckOutcome.Unavailable;
            }

            string? body = await ReadBoundedAsync(response.Content, token).ConfigureAwait(false);
            if (body is null || !UpdateEndpoint.TryReadLatest(body, out ReleaseVersion? latest))
            {
                LogRefused(_logger, "answer");
                return UpdateCheckOutcome.Unavailable;
            }

            string? etag = response.Headers.ETag?.ToString();
            _ = _store.RecordAnswer(latest!, etag);
            UpdateCheckOutcome outcome = Outcome();
            LogChecked(_logger, latest!, outcome);
            return outcome;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            LogTimedOut(_logger);
            return UpdateCheckOutcome.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or WebException or InvalidOperationException)
        {
            LogFailed(_logger, ex);
            return UpdateCheckOutcome.Unavailable;
        }
    }

    private UpdateCheckOutcome Outcome() =>
        _store.Available is null ? UpdateCheckOutcome.UpToDate : UpdateCheckOutcome.NewerAvailable;

    // Reads at most MaxResponseBytes; a longer answer is refused rather than cut.
    private static async Task<string?> ReadBoundedAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength is long declared && declared > UpdateEndpoint.MaxResponseBytes)
        {
            return null;
        }

#if NETFRAMEWORK
        using Stream stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
#else
        using Stream stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
#endif
        var buffer = new byte[UpdateEndpoint.MaxResponseBytes + 1];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer, total, buffer.Length - total, token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total > UpdateEndpoint.MaxResponseBytes ? null : Encoding.UTF8.GetString(buffer, 0, total);
    }

    [LoggerMessage(EventId = 2901, Level = LogLevel.Information, Message = "Update check: latest release {Latest} ({Outcome}).")]
    private static partial void LogChecked(ILogger logger, ReleaseVersion latest, UpdateCheckOutcome outcome);

    [LoggerMessage(EventId = 2902, Level = LogLevel.Information, Message = "Update check: no answer (HTTP {StatusCode}); the next check tries again.")]
    private static partial void LogUnavailable(ILogger logger, int statusCode);

    // The file logger writes the exception type only, never its message (repository rule).
    [LoggerMessage(EventId = 2903, Level = LogLevel.Information, Message = "Update check: not reachable; the next check tries again.")]
    private static partial void LogFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2905, Level = LogLevel.Information, Message = "Update check: no answer in time; the next check tries again.")]
    private static partial void LogTimedOut(ILogger logger);

    [LoggerMessage(EventId = 2904, Level = LogLevel.Warning, Message = "Update check: the {Part} was not as expected and was ignored.")]
    private static partial void LogRefused(ILogger logger, string part);
}
