// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI.Overlay;

/// <summary>One approval card of the stack under the pill.</summary>
public sealed class OverlayApprovalItem : INotifyPropertyChanged
{
    private bool _isCodeVisible;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="refuseLabel">Secondary button label</param>
    /// <param name="refuseCommand">Command of the secondary button</param>
    /// <param name="approvalId">Approval identifier</param>
    /// <param name="title">Card title</param>
    /// <param name="summary">One-line summary</param>
    /// <param name="requestedBy">Line "Requested by ..."</param>
    /// <param name="approveLabel">Primary button label</param>
    /// <param name="approveCommand">Command of the primary button</param>
    public OverlayApprovalItem(
        string approvalId,
        string title,
        string summary,
        string requestedBy,
        string approveLabel,
        string refuseLabel,
        ICommand approveCommand,
        ICommand refuseCommand)
    {
        ApprovalId = approvalId;
        Title = title;
        Summary = summary;
        RequestedBy = requestedBy;
        ApproveLabel = approveLabel;
        RefuseLabel = refuseLabel;
        ApproveCommand = approveCommand;
        RefuseCommand = refuseCommand;
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the approval identifier.</summary>
    public string ApprovalId { get; }

    /// <summary>Gets the full code of a script waiting for approval (expert mode), or null for any other request.</summary>
    public string? Code { get; init; }

    /// <summary>Gets a value indicating whether the card has code the user can read.</summary>
    public bool HasCode => Code is not null;

    /// <summary>Gets the label of the link that shows or hides the code.</summary>
    public string ToggleCodeLabel => _isCodeVisible ? HideCodeLabel : ShowCodeLabel;

    /// <summary>Gets the label of the link when the code is hidden.</summary>
    public string ShowCodeLabel { get; init; } = string.Empty;

    /// <summary>Gets the label of the link when the code is shown.</summary>
    public string HideCodeLabel { get; init; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the code is shown under the summary.</summary>
    public bool IsCodeVisible
    {
        get => _isCodeVisible;
        set
        {
            if (_isCodeVisible != value)
            {
                _isCodeVisible = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCodeVisible)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToggleCodeLabel)));
            }
        }
    }

    /// <summary>Gets the command that shows or hides the code.</summary>
    public ICommand ToggleCodeCommand => _toggleCode ??= new RelayCommand(() => IsCodeVisible = !IsCodeVisible);

    private ICommand? _toggleCode;

    /// <summary>Gets the card title.</summary>
    public string Title { get; }

    /// <summary>Gets the one-line summary.</summary>
    public string Summary { get; }

    /// <summary>Gets the "Requested by" line.</summary>
    public string RequestedBy { get; }

    /// <summary>Gets the primary button label.</summary>
    public string ApproveLabel { get; }

    /// <summary>Gets the secondary button label.</summary>
    public string RefuseLabel { get; }

    /// <summary>Gets the primary button command.</summary>
    public ICommand ApproveCommand { get; }

    /// <summary>Gets the secondary button command.</summary>
    public ICommand RefuseCommand { get; }
}

/// <summary>What the pill window shows: the pill and the approval stack under it.</summary>
public sealed class OverlayViewModel : INotifyPropertyChanged
{
    private bool _hasPill;
    private OverlayPillKind _pillKind;
    private string _pillLabel = string.Empty;
    private string _pillIconKey = "Icon.Check";
    private UiTone _pillTone = UiTone.Ok;
    private string _pillActionLabel = string.Empty;
    private ICommand? _pillActionCommand;
    private string _keepLabel = string.Empty;
    private ICommand? _keepCommand;
    private string _keepTip = string.Empty;
    private string _undoAllLabel = string.Empty;
    private ICommand? _undoAllCommand;
    private string _undoAllTip = string.Empty;
    private ICommand? _countCommand;
    private string _countTip = string.Empty;
    private string _moreText = string.Empty;
    private bool _isReducedMotion;
    private double _pillProgress = -1.0;

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the approval cards (at most three).</summary>
    public ObservableCollection<OverlayApprovalItem> Approvals { get; } = [];

    /// <summary>Gets or sets a value indicating whether the pill is shown.</summary>
    public bool HasPill
    {
        get => _hasPill;
        set => Set(ref _hasPill, value);
    }

    /// <summary>Gets or sets the pill kind.</summary>
    public OverlayPillKind PillKind
    {
        get => _pillKind;
        set
        {
            if (Set(ref _pillKind, value))
            {
                OnPropertyChanged(nameof(IsWorking));
            }
        }
    }

    /// <summary>Gets a value indicating whether the pill shows the progress line (working).</summary>
    public bool IsWorking => _pillKind == OverlayPillKind.Working;

    /// <summary>
    /// Gets or sets the progress of the pill line, 0..1, or a negative value when unknown (indeterminate line).
    /// </summary>
    public double PillProgress
    {
        get => _pillProgress;
        set => Set(ref _pillProgress, value);
    }

    /// <summary>Gets or sets the pill label.</summary>
    public string PillLabel
    {
        get => _pillLabel;
        set => Set(ref _pillLabel, value);
    }

    /// <summary>Gets or sets the icon key of the pill (check, warning).</summary>
    public string PillIconKey
    {
        get => _pillIconKey;
        set => Set(ref _pillIconKey, value);
    }

    /// <summary>Gets or sets the tone of the pill icon.</summary>
    public UiTone PillTone
    {
        get => _pillTone;
        set => Set(ref _pillTone, value);
    }

    /// <summary>Gets or sets the label of the link of a failure (See details), empty when there is none.</summary>
    public string PillActionLabel
    {
        get => _pillActionLabel;
        set
        {
            if (Set(ref _pillActionLabel, value))
            {
                OnPropertyChanged(nameof(HasPillAction));
            }
        }
    }

    /// <summary>Gets a value indicating whether the pill has an action button.</summary>
    public bool HasPillAction => _pillActionLabel.Length > 0;

    /// <summary>Gets or sets the command of the pill action.</summary>
    public ICommand? PillActionCommand
    {
        get => _pillActionCommand;
        set => Set(ref _pillActionCommand, value);
    }

    /// <summary>Gets or sets the label of the Keep button, empty when the pill has none.</summary>
    public string KeepLabel
    {
        get => _keepLabel;
        set
        {
            if (Set(ref _keepLabel, value))
            {
                OnPropertyChanged(nameof(HasKeep));
            }
        }
    }

    /// <summary>Gets a value indicating whether the pill has a Keep button.</summary>
    public bool HasKeep => _keepLabel.Length > 0;

    /// <summary>Gets or sets the command of the Keep button.</summary>
    public ICommand? KeepCommand
    {
        get => _keepCommand;
        set => Set(ref _keepCommand, value);
    }

    /// <summary>Gets or sets the tooltip of the Keep button.</summary>
    public string KeepTip
    {
        get => _keepTip;
        set => Set(ref _keepTip, value);
    }

    /// <summary>Gets or sets the label of the Undo all button, empty when the pill has none.</summary>
    public string UndoAllLabel
    {
        get => _undoAllLabel;
        set
        {
            if (Set(ref _undoAllLabel, value))
            {
                OnPropertyChanged(nameof(HasUndoAll));
            }
        }
    }

    /// <summary>Gets a value indicating whether the pill has an Undo all button.</summary>
    public bool HasUndoAll => _undoAllLabel.Length > 0;

    /// <summary>Gets or sets the command of the Undo all button.</summary>
    public ICommand? UndoAllCommand
    {
        get => _undoAllCommand;
        set => Set(ref _undoAllCommand, value);
    }

    /// <summary>Gets or sets the tooltip of the Undo all button.</summary>
    public string UndoAllTip
    {
        get => _undoAllTip;
        set => Set(ref _undoAllTip, value);
    }

    /// <summary>
    /// Gets or sets the command that shows the changed elements in the view; null when the count is plain text.
    /// </summary>
    public ICommand? CountCommand
    {
        get => _countCommand;
        set
        {
            if (Set(ref _countCommand, value))
            {
                OnPropertyChanged(nameof(IsCountLink));
            }
        }
    }

    /// <summary>Gets a value indicating whether the sentence of the pill is a link (the live view is on).</summary>
    public bool IsCountLink => _countCommand is not null;

    /// <summary>Gets or sets the tooltip of the sentence of the pill, empty when there is none.</summary>
    public string CountTip
    {
        get => _countTip;
        set
        {
            if (Set(ref _countTip, value))
            {
                OnPropertyChanged(nameof(HasCountTip));
            }
        }
    }

    /// <summary>Gets a value indicating whether the sentence has a tooltip.</summary>
    public bool HasCountTip => _countTip.Length > 0;

    /// <summary>Gets or sets the "+N" text under the approval cards, empty when all cards are visible.</summary>
    public string MoreText
    {
        get => _moreText;
        set
        {
            if (Set(ref _moreText, value))
            {
                OnPropertyChanged(nameof(HasMore));
            }
        }
    }

    /// <summary>Gets a value indicating whether the "+N" text is shown.</summary>
    public bool HasMore => _moreText.Length > 0;

    /// <summary>Gets or sets a value indicating whether Windows animations are off (the progress line stays still).</summary>
    public bool IsReducedMotion
    {
        get => _isReducedMotion;
        set => Set(ref _isReducedMotion, value);
    }

    /// <summary>Gets a value indicating whether anything is shown.</summary>
    public bool HasContent => HasPill || Approvals.Count > 0;

    /// <summary>Raises the change notification of <see cref="HasContent"/>.</summary>
    public void NotifyContentChanged() => OnPropertyChanged(nameof(HasContent));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        if (name is nameof(HasPill))
        {
            OnPropertyChanged(nameof(HasContent));
        }

        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
