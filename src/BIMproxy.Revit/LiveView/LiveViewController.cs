// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExternalService;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Errors;
using BIMproxy.Core.LiveView;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.UI.Themes;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Revit.LiveView;

/// <summary>
/// Manages registration, settings, auto-clear timer (4 s), and Revit view refreshes for the
/// DirectContext3D live-view highlight server (docs/adr/0021-live-view.md).
/// Never modifies any document and never alters the user's selection.
/// </summary>
public sealed partial class LiveViewController : ILiveViewHighlighter, IDisposable
{
    // Accent colors from docs/ui-design.md §2 (Bn.Accent: Light #0067C0, Dark #4CC2FF).
    private static readonly (byte R, byte G, byte B) LightAccent = (0x00, 0x67, 0xC0);
    private static readonly (byte R, byte G, byte B) DarkAccent = (0x4C, 0xC2, 0xFF);

    private readonly LiveViewServer _server = new();
    private readonly BimproxySettingsStore _settings;
    private readonly IRevitExecutor _executor;
    private readonly ThemeManager? _themeManager;
    private readonly ILogger<LiveViewController> _logger;
    private readonly object _timerGate = new();

    private Timer? _clearTimer;
    private long _generation;
    private bool _registered;
    private bool _disposed;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="settings">Live settings store (monitors <see cref="BimproxySettings.LiveViewEnabled"/>).</param>
    /// <param name="executor">Revit main-thread execution queue (for async view refresh on expiry and history clicks).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="themeManager">Optional theme manager (selects light/dark accent color).</param>
    public LiveViewController(
        BimproxySettingsStore settings,
        IRevitExecutor executor,
        ILogger<LiveViewController> logger,
        ThemeManager? themeManager = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _themeManager = themeManager;

        _ = _server.SetEnabled(_settings.Current.LiveViewEnabled);
        _settings.Changed += OnSettingsChanged;
    }

    /// <summary>Gets a value indicating whether the DirectContext3D server is registered with Revit.</summary>
    public bool IsRegistered => _registered;

    /// <summary>
    /// Registers the <see cref="LiveViewServer"/> with Revit's DirectContext3D external service.
    /// Must be called on Revit's main thread during add-in startup.
    /// </summary>
    public void Register()
    {
        if (_disposed || _registered)
        {
            return;
        }

        // ExternalServiceRegistry.GetService / MultiServerService: since Revit 2013.
        // BuiltInExternalServices.DirectContext3DService: since Revit 2017.
        if (ExternalServiceRegistry.GetService(ExternalServices.BuiltInExternalServices.DirectContext3DService) is not MultiServerService service)
        {
            LogServiceUnavailable(_logger);
            return;
        }

        Guid serverId = _server.GetServerId();
        if (!service.IsRegisteredServerId(serverId))
        {
            service.AddServer(_server);
        }

        IList<Guid> activeIds = service.GetActiveServerIds();
        if (!activeIds.Contains(serverId))
        {
            var updated = new List<Guid>(activeIds) { serverId };
            service.SetActiveServers(updated);
        }

        _registered = true;
    }

    /// <summary>
    /// Unregisters the <see cref="LiveViewServer"/> from Revit's DirectContext3D external service.
    /// Must be called on Revit's main thread during add-in shutdown.
    /// </summary>
    public void Unregister()
    {
        if (!_registered)
        {
            return;
        }

        CancelTimer();
        _ = _server.Clear();

        try
        {
            if (ExternalServiceRegistry.GetService(ExternalServices.BuiltInExternalServices.DirectContext3DService) is MultiServerService service)
            {
                Guid serverId = _server.GetServerId();
                IList<Guid> activeIds = service.GetActiveServerIds();
                if (activeIds.Contains(serverId))
                {
                    var updated = new List<Guid>(activeIds);
                    _ = updated.Remove(serverId);
                    service.SetActiveServers(updated);
                }

                if (service.IsRegisteredServerId(serverId))
                {
                    service.RemoveServer(serverId);
                }
            }
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Revit may already be tearing down external services during shutdown.
        }
        finally
        {
            _registered = false;
        }
    }

    /// <summary>
    /// Highlights <paramref name="elements"/> in <paramref name="document"/> for 4 seconds, replacing any
    /// previous highlight. Must be called on Revit's main thread inside a Revit API context.
    /// </summary>
    /// <param name="app">Revit UI application.</param>
    /// <param name="document">Target resolved document.</param>
    /// <param name="elements">Candidate element references (capped at 200).</param>
    public void HighlightElements(UIApplication app, ResolvedDocument document, IReadOnlyList<ElementRef> elements)
    {
        if (app is null)
        {
            throw new ArgumentNullException(nameof(app));
        }

        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (_disposed || !_settings.Current.LiveViewEnabled)
        {
            return;
        }

        if (elements is null || elements.Count == 0)
        {
            Clear(app);
            return;
        }

        Document doc = document.Document;
        var resolved = new List<Element>(Math.Min(elements.Count, LiveViewSelector.MaxHighlightedElements));
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < elements.Count && resolved.Count < LiveViewSelector.MaxHighlightedElements; i++)
        {
            ElementRef item = elements[i];
            Element? element = ResolveElement(doc, item.UniqueId, item.Id);
            if (element is null || !element.IsValidObject)
            {
                continue;
            }

            string uid = element.UniqueId;
            if (!string.IsNullOrEmpty(uid) && seen.Add(uid))
            {
                resolved.Add(element);
            }
        }

        _ = ApplyHighlightOnMainThread(app, doc, document.Id, resolved);
    }

    /// <summary>
    /// Immediately clears any active highlight and refreshes views when <paramref name="app"/> is provided.
    /// </summary>
    /// <param name="app">Optional Revit UI application (when already on Revit's main thread).</param>
    public void Clear(UIApplication? app = null)
    {
        CancelTimer();
        bool cleared = _server.Clear();
        if (!cleared)
        {
            return;
        }

        if (app is not null)
        {
            RefreshViews(app);
        }
        else
        {
            ScheduleViewRefresh();
        }
    }

    /// <inheritdoc />
    public async Task<int> HighlightHistoryAsync(string? documentId, IReadOnlyList<string> uniqueIds, CancellationToken cancellationToken)
    {
        if (_disposed || !_settings.Current.LiveViewEnabled)
        {
            return 0;
        }

        IReadOnlyList<string> filtered = LiveViewSelector.SelectUniqueIds(uniqueIds);
        if (filtered.Count == 0)
        {
            return 0;
        }

        try
        {
            return await _executor.InvokeAsync(
                (app, _) => HighlightUniqueIdsOnMainThread(app, documentId, filtered),
                cancellationToken).ConfigureAwait(false);
        }
        catch (BimproxyException)
        {
            // Revit is busy or in edit mode: history highlight is best-effort and must not surface an error.
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
    }

    /// <summary>Returns a diagnostic snapshot of the live-view server state.</summary>
    /// <returns>The live-view status.</returns>
    public LiveViewStatus GetStatus() => _server.GetStatus(_registered);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        CancelTimer();
        _server.Dispose();
    }

    private int HighlightUniqueIdsOnMainThread(UIApplication app, string? documentId, IReadOnlyList<string> uniqueIds)
    {
        if (_disposed || !_settings.Current.LiveViewEnabled)
        {
            return 0;
        }

        Document? doc = FindDocument(app, documentId);
        if (doc is null || !doc.IsValidObject)
        {
            return 0;
        }

        var resolved = new List<Element>(uniqueIds.Count);
        for (int i = 0; i < uniqueIds.Count && resolved.Count < LiveViewSelector.MaxHighlightedElements; i++)
        {
            Element? element = doc.GetElement(uniqueIds[i]);
            if (element is not null && element.IsValidObject)
            {
                resolved.Add(element);
            }
        }

        if (resolved.Count == 0)
        {
            Clear(app);
            return 0;
        }

        string resolvedDocId = DocumentResolver.GetId(doc);
        return ApplyHighlightOnMainThread(app, doc, resolvedDocId, resolved);
    }

    private int ApplyHighlightOnMainThread(
        UIApplication app,
        Document doc,
        string documentId,
        List<Element> elements)
    {
        if (elements.Count == 0)
        {
            Clear(app);
            return 0;
        }

        View? activeView = app.ActiveUIDocument is { } uiDoc && uiDoc.Document.Equals(doc)
            ? uiDoc.ActiveGraphicalView ?? uiDoc.ActiveView
            : null;

        if (!LiveViewGeometry.TryBuildBoxes(elements, activeView, out List<HighlightBox> boxes, out List<string> highlightedUniqueIds, out XYZ outlineMin, out XYZ outlineMax))
        {
            // Elements had no drawable bounding box (e.g., non-graphical elements): keep server inactive.
            Clear(app);
            return 0;
        }

        (byte r, byte g, byte b) = GetAccentColor();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long generation = Interlocked.Increment(ref _generation);
        var snapshot = new LiveViewSnapshot(
            Generation: generation,
            DocumentId: documentId,
            DocumentCreationGuid: doc.CreationGUID,
            UniqueIds: highlightedUniqueIds,
            Boxes: boxes,
            OutlineMin: outlineMin,
            OutlineMax: outlineMax,
            AccentR: r,
            AccentG: g,
            AccentB: b,
            ActivatedAtUtc: now,
            ExpiresAtUtc: now + LiveViewSelector.HighlightDuration);

        _server.SetSnapshot(snapshot);
        RefreshViews(app);
        ArmClearTimer(generation);
        return boxes.Count;
    }

    private void ArmClearTimer(long generation)
    {
        lock (_timerGate)
        {
            if (_disposed)
            {
                return;
            }

            _clearTimer?.Dispose();
            _clearTimer = new Timer(
                static state =>
                {
                    var (controller, gen) = ((LiveViewController, long))state!;
                    controller.OnClearTimerElapsed(gen);
                },
                (this, generation),
                LiveViewSelector.HighlightDuration,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void CancelTimer()
    {
        lock (_timerGate)
        {
            _clearTimer?.Dispose();
            _clearTimer = null;
        }
    }

    private void OnClearTimerElapsed(long generation)
    {
        if (_disposed)
        {
            return;
        }

        if (_server.ClearIfGeneration(generation))
        {
            ScheduleViewRefresh();
        }
    }

    private void OnSettingsChanged(object? sender, BimproxySettings updated)
    {
        if (_disposed)
        {
            return;
        }

        bool cleared = _server.SetEnabled(updated.LiveViewEnabled);
        if (!updated.LiveViewEnabled)
        {
            CancelTimer();
            if (cleared)
            {
                ScheduleViewRefresh();
            }
        }
    }

    private void ScheduleViewRefresh()
    {
        if (_disposed)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                _ = await _executor.InvokeAsync(
                    (app, _) =>
                    {
                        RefreshViews(app);
                        return 0;
                    },
                    cts.Token).ConfigureAwait(false);
            }
            catch (BimproxyException)
            {
                // Revit is busy or shutting down: the server is already cleared, so the next repaint draws nothing.
            }
            catch (OperationCanceledException)
            {
                // Best-effort refresh timed out; next user interaction will redraw cleanly.
            }
#pragma warning disable CA1031 // Background timer boundary: never allow unhandled exceptions to crash Revit.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogRefreshFailed(_logger, ex);
            }
        });
    }

    private static void RefreshViews(UIApplication app)
    {
        UIDocument? uiDoc = app.ActiveUIDocument;
        if (uiDoc is null)
        {
            return;
        }

        try
        {
            // UIDocument.UpdateAllOpenViews: since Revit 2018; documented for IDirectContext3DServer redraws.
            uiDoc.UpdateAllOpenViews();
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Fallback to RefreshActiveView (since Revit 2011) if UpdateAllOpenViews cannot run in the current UI state.
            try
            {
                uiDoc.RefreshActiveView();
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                // View cannot be refreshed right now (e.g., modal dialog or closing view).
            }
        }
    }

    private (byte R, byte G, byte B) GetAccentColor() =>
        _themeManager?.CurrentTheme == BimproxyTheme.Dark ? DarkAccent : LightAccent;

    private static Element? ResolveElement(Document doc, string? uniqueId, long elementId)
    {
        if (!string.IsNullOrEmpty(uniqueId))
        {
            Element? byUid = doc.GetElement(uniqueId);
            if (byUid is not null)
            {
                return byUid;
            }
        }

        return elementId > 0 ? doc.GetElement(new ElementId(elementId)) : null;
    }

    private static Document? FindDocument(UIApplication app, string? documentId)
    {
        Document? active = app.ActiveUIDocument?.Document;
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return active;
        }

        if (active is not null && !active.IsLinked && string.Equals(DocumentResolver.GetId(active), documentId, StringComparison.Ordinal))
        {
            return active;
        }

        foreach (Document doc in app.Application.Documents)
        {
            if (!doc.IsLinked && string.Equals(DocumentResolver.GetId(doc), documentId, StringComparison.Ordinal))
            {
                return doc;
            }
        }

        return null;
    }

    [LoggerMessage(EventId = 4801, Level = LogLevel.Warning, Message = "DirectContext3D ExternalService is unavailable; live view highlighting is inactive.")]
    private static partial void LogServiceUnavailable(ILogger logger);

    [LoggerMessage(EventId = 4802, Level = LogLevel.Warning, Message = "A deferred live-view refresh failed and was skipped.")]
    private static partial void LogRefreshFailed(ILogger logger, Exception exception);
}
