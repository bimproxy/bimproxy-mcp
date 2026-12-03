// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

public sealed partial class PanelViewModel
{
    private IUndoStore? _undoStore;
    private IUndoActionRunner? _undoRunner;
    private ICommand? _undoHistoryItemCommand;
    private bool _isUndoingSelectedHistory;
    private string? _lastUndoErrorText;

    /// <summary>Gets the localized label for the History detail "Undo" button.</summary>
    public string HistoryUndoButtonLabel => UiStrings.Get("History_UndoButton");

    /// <summary>Gets the command invoked by the History detail "Undo" button.</summary>
    public ICommand UndoHistoryItemCommand =>
        _undoHistoryItemCommand ??= new RelayCommand(() => _ = UndoSelectedHistoryItemAsync(), () => SelectedHistoryCanUndo);

    /// <summary>Gets a value indicating whether the selected History call can currently be undone.</summary>
    public bool SelectedHistoryCanUndo
    {
        get
        {
            if (_isUndoingSelectedHistory || _selectedHistoryItem is null || _undoRunner is null || _undoStore is null)
            {
                return false;
            }

            UndoRecord? record = _undoStore.TryGet(_selectedHistoryItem.CallId);
            return record is { CanUndo: true };
        }
    }

    /// <summary>Gets a value indicating whether the selected History call has already been undone.</summary>
    public bool SelectedHistoryIsUndone =>
        _selectedHistoryItem is not null && IsHistoryCallUndone(_selectedHistoryItem.CallId);

    /// <summary>Gets the status text shown next to the History detail badge ("Undone", "Undoing...", or error).</summary>
    public string SelectedHistoryUndoStatusText
    {
        get
        {
            if (_isUndoingSelectedHistory)
            {
                return UiStrings.Get("History_Undoing");
            }

            if (SelectedHistoryIsUndone)
            {
                return UiStrings.Get("History_Undone");
            }

            return _lastUndoErrorText ?? string.Empty;
        }
    }

    /// <summary>Gets a value indicating whether an undo status message should be shown for the selected History entry.</summary>
    public bool HasSelectedHistoryUndoStatus => !string.IsNullOrEmpty(SelectedHistoryUndoStatusText);

    /// <summary>Attaches the undo record store and UI undo runner to enable the History "Undo" button.</summary>
    /// <param name="undoStore">Persistent or in-memory undo record store.</param>
    /// <param name="undoRunner">Runner that dispatches undo calls to Revit.</param>
    public void AttachUndo(IUndoStore undoStore, IUndoActionRunner undoRunner)
    {
        if (_undoStore is not null)
        {
            _undoStore.Undone -= OnUndoStoreRecordUndone;
        }

        _undoStore = undoStore ?? throw new ArgumentNullException(nameof(undoStore));
        _undoRunner = undoRunner ?? throw new ArgumentNullException(nameof(undoRunner));
        _undoStore.Undone += OnUndoStoreRecordUndone;
        NotifyHistoryUndoState();
        RebuildHistoryItems();
    }

    private bool IsHistoryCallUndone(string callId) =>
        _undoStore?.TryGet(callId) is { IsUndone: true };

    private void NotifyHistoryUndoState()
    {
        _lastUndoErrorText = null;
        OnPropertyChanged(nameof(SelectedHistoryCanUndo));
        OnPropertyChanged(nameof(SelectedHistoryIsUndone));
        OnPropertyChanged(nameof(SelectedHistoryUndoStatusText));
        OnPropertyChanged(nameof(HasSelectedHistoryUndoStatus));
        (_undoHistoryItemCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void DisposeUndo()
    {
        if (_undoStore is not null)
        {
            _undoStore.Undone -= OnUndoStoreRecordUndone;
        }
    }

    private void OnUndoStoreRecordUndone(object? sender, string callId) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (_disposed)
            {
                return;
            }

            RebuildHistoryItems();
            NotifyHistoryUndoState();
        });

    // Runs the undo and logs a failure (technical text stays in the log, never on screen).
    private async Task<UndoUiOutcome> RunUndoAsync(string callId)
    {
        UndoUiOutcome outcome;
        try
        {
            outcome = await _undoRunner!.UndoAsync(callId, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // UI boundary: report unexpected undo failures cleanly to the user without crashing WPF.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            outcome = new UndoUiOutcome(false, "internal_error", ex.Message);
        }

        if (!outcome.Succeeded)
        {
            System.Diagnostics.Trace.TraceWarning(
                "BIMproxy: undo of call " + callId + " failed (" + (outcome.ErrorCode ?? "unknown") + "): " + (outcome.Message ?? string.Empty));
        }

        return outcome;
    }

    private async Task UndoSelectedHistoryItemAsync()
    {
        if (_disposed || _isUndoingSelectedHistory || _undoRunner is null || _selectedHistoryItem is null)
        {
            return;
        }

        string callId = _selectedHistoryItem.CallId;
        _isUndoingSelectedHistory = true;
        _lastUndoErrorText = null;
        OnPropertyChanged(nameof(SelectedHistoryCanUndo));
        OnPropertyChanged(nameof(SelectedHistoryUndoStatusText));
        OnPropertyChanged(nameof(HasSelectedHistoryUndoStatus));
        (_undoHistoryItemCommand as RelayCommand)?.RaiseCanExecuteChanged();

        UndoUiOutcome outcome = await RunUndoAsync(callId).ConfigureAwait(false);

        await _dispatcher.InvokeAsyncSafe(() =>
        {
            if (_disposed)
            {
                return;
            }

            _isUndoingSelectedHistory = false;
            if (outcome.Succeeded)
            {
                _lastUndoErrorText = null;
                ShowToast(UiStrings.Get("History_UndoSucceeded"));
                RebuildHistoryItems();
                _ = RefreshHistoryAsync();
            }
            else
            {
                // Any failed undo is said in BIMproxy's own neutral, localised words; the technical text is only logged.
                _lastUndoErrorText = UiStrings.Get("History_UndoFailed");
                ShowToast(_lastUndoErrorText);
            }

            OnPropertyChanged(nameof(SelectedHistoryCanUndo));
            OnPropertyChanged(nameof(SelectedHistoryIsUndone));
            OnPropertyChanged(nameof(SelectedHistoryUndoStatusText));
            OnPropertyChanged(nameof(HasSelectedHistoryUndoStatus));
            (_undoHistoryItemCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }).ConfigureAwait(true);
    }
}
