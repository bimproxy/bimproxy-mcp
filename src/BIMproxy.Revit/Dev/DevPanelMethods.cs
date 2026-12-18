// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using BIMproxy.Contracts;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.LiveView;
using BIMproxy.Revit.UI;
using BIMproxy.Revit.UI.Diagnostics;
using BIMproxy.Revit.UI.Overlay;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Drives and captures the panel, the overlay, the circuit breaker and the live view (<c>capturePanel</c>, <c>overlay</c>, <c>circuitBreaker</c>, <c>liveView</c>).</summary>
internal sealed class DevPanelMethods
{
    private readonly PanelViewModel _panelViewModel;
    private readonly Dispatcher _uiDispatcher;
    private readonly OverlayController _overlay;
    private readonly LiveViewController _liveView;
    private readonly BimproxySettingsStore _settingsStore;
    private readonly IRevitExecutor _queue;

    public DevPanelMethods(
        PanelViewModel panelViewModel,
        Dispatcher uiDispatcher,
        OverlayController overlay,
        LiveViewController liveView,
        BimproxySettingsStore settingsStore,
        IRevitExecutor queue)
    {
        _panelViewModel = panelViewModel;
        _uiDispatcher = uiDispatcher;
        _overlay = overlay;
        _liveView = liveView;
        _settingsStore = settingsStore;
        _queue = queue;
    }

    public CapturePanelResult HandleCapturePanel(CapturePanelParams request)
    {
        string outputDirectory = string.IsNullOrWhiteSpace(request.OutputDirectory)
            ? BimproxyPaths.Combine("dev", "captures")
            : request.OutputDirectory!;
        if (!Path.IsPathRooted(outputDirectory))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "outputDirectory must be an absolute path.");
        }

        try
        {
            IReadOnlyList<CapturedPanelImage> images = PanelCaptureService.Capture(
                _panelViewModel,
                _uiDispatcher,
                request.Theme ?? "light",
                request.View ?? "compact",
                outputDirectory,
                request.Language);
            return new CapturePanelResult(images
                .Select(i => new CapturedPanelFile(i.View, i.Theme, i.Language, i.Scale, i.Path, i.PixelWidth, i.PixelHeight))
                .ToList());
        }
        catch (ArgumentException ex)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, ex.Message);
        }
    }

    public DevOverlayResult HandleOverlay(DevOverlayParams request)
    {
        OverlayState state = _uiDispatcher.Invoke(() =>
        {
            if (string.Equals(request.Action, "toggleMenu", StringComparison.OrdinalIgnoreCase))
            {
                // Same path as the ribbon button: the action the loader command finds in the application domain data.
                if (AppDomain.CurrentDomain.GetData(OverlayController.ToggleMenuKey) is Action toggle)
                {
                    toggle();
                }
            }
            else if (string.Equals(request.Action, "closeMenu", StringComparison.OrdinalIgnoreCase) && _overlay.IsMenuOpen)
            {
                _overlay.ToggleMenu();
            }

            return _overlay.GetState();
        });
        return new DevOverlayResult(state.MenuOpen, state.PillVisible, state.PillKind, state.PillLabel, state.ApprovalCards);
    }

    public async Task<DevCircuitBreakerResult> HandleCircuitBreakerAsync(DevCircuitBreakerParams request, CancellationToken cancellationToken)
    {
        bool rearmed = false;
        if (string.Equals(request.Action, "rearm", StringComparison.OrdinalIgnoreCase))
        {
            rearmed = await _panelViewModel.RearmCircuitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(request.Action)
            && !string.Equals(request.Action, "status", StringComparison.OrdinalIgnoreCase))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Unknown action; expected 'status' or 'rearm'.");
        }

        BIMproxy.Core.Execution.CircuitBreakerTrip? active = _panelViewModel.ActiveCircuitTrip;
        return new DevCircuitBreakerResult(
            active is not null,
            active?.Tool,
            active?.ReasonCode,
            active?.ObservedCount ?? 0,
            rearmed);
    }

    public async Task<LiveViewDevResult> HandleLiveViewAsync(LiveViewParams request, CancellationToken cancellationToken)
    {
        string action = string.IsNullOrWhiteSpace(request.Action) ? "status" : request.Action!;
        switch (action)
        {
            case "status":
                break;

            case "setEnabled":
                if (request.Enabled is not { } enabled)
                {
                    throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'setEnabled' requires 'enabled'.");
                }

                _ = _settingsStore.UpdateLiveViewEnabled(enabled);
                break;

            case "highlightHistory":
                if (string.IsNullOrWhiteSpace(request.CallId))
                {
                    throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'highlightHistory' requires 'callId'.");
                }

                _ = await _panelViewModel.HighlightHistoryCallAsync(request.CallId!).ConfigureAwait(false);
                break;

            case "clear":
                _ = await _queue.InvokeAsync(
                    (app, _) =>
                    {
                        _liveView.Clear(app);
                        return 0;
                    },
                    cancellationToken).ConfigureAwait(false);
                break;

            default:
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Unknown action; expected 'status', 'setEnabled', 'highlightHistory' or 'clear'.");
        }

        LiveViewStatus status = _liveView.GetStatus();
        return new LiveViewDevResult(
            status.Registered,
            status.Enabled,
            status.Active,
            status.ElementCount,
            status.BoxCount,
            status.DocumentId,
            status.UniqueIds,
            status.Generation);
    }
}

internal sealed record CapturePanelParams(string? Theme, string? View, string? OutputDirectory, string? Language = null);

internal sealed record CapturedPanelFile(string View, string Theme, string Language, int Scale, string Path, int PixelWidth, int PixelHeight);

internal sealed record CapturePanelResult(IReadOnlyList<CapturedPanelFile> Images);

internal sealed record DevOverlayParams(string? Action);

internal sealed record DevOverlayResult(bool MenuOpen, bool PillVisible, string PillKind, string PillLabel, int ApprovalCards);

internal sealed record DevCircuitBreakerParams(string? Action = null);

internal sealed record DevCircuitBreakerResult(bool IsOpen, string? Tool, string? Reason, int ObservedCount, bool Rearmed);

internal sealed record LiveViewParams(string? Action = null, bool? Enabled = null, string? CallId = null);

internal sealed record LiveViewDevResult(
    bool Registered,
    bool Enabled,
    bool Active,
    int ElementCount,
    int BoxCount,
    string? DocumentId,
    IReadOnlyList<string> UniqueIds,
    long Generation);
#endif
