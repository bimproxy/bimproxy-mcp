// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Reports;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI;

public sealed partial class PanelViewModel
{
    private ReportsPageModel? _reportsModel;
    private ICommand? _reportLinkCommand;
    private ReportRowItem? _selectedReportItem;
    private IReadOnlyList<ReportRow>? _shownReportRows;
    private bool _syncingReportSelection;

    /// <summary>Gets the reports, newest first.</summary>
    public ObservableCollection<ReportRowItem> ReportItems { get; } = [];

    /// <summary>Gets the Reports nav label.</summary>
    public string NavReports => UiStrings.Get("Nav_Reports");

    /// <summary>Gets the Reports page title.</summary>
    public string ReportsTitle => UiStrings.Get("Reports_Title");

    /// <summary>Gets the text shown when there is no report.</summary>
    public string ReportsEmptyText => UiStrings.Get("Reports_Empty");

    /// <summary>Gets the prompt shown when no report is open.</summary>
    public string ReportsSelectPrompt => UiStrings.Get("Reports_SelectPrompt");

    /// <summary>Gets a value indicating whether there is at least one report.</summary>
    public bool HasReportItems => ReportItems.Count > 0;

    /// <summary>Gets or sets whether the Reports page is selected.</summary>
    public bool IsReportsPage
    {
        get => SelectedPage == ExpandedPage.Reports;
        set
        {
            if (value)
            {
                SelectedPage = ExpandedPage.Reports;
            }
        }
    }

    /// <summary>Gets or sets the open report.</summary>
    public ReportRowItem? SelectedReportItem
    {
        get => _selectedReportItem;
        set
        {
            if (ReferenceEquals(_selectedReportItem, value))
            {
                return;
            }

            _selectedReportItem = value;
            OnPropertyChanged();
            if (!_syncingReportSelection && _reportsModel is not null)
            {
                _ = _reportsModel.SelectAsync(value?.Id);
            }
        }
    }

    /// <summary>Gets the body of the open report.</summary>
    public ReportDocument? ReportBody => _reportsModel?.Detail?.Document;

    /// <summary>Gets the ids of the linked elements that no longer exist.</summary>
    public IReadOnlyCollection<long>? ReportMissingIds => _reportsModel?.Detail?.MissingIds;

    /// <summary>Gets what the last click on a link could not do, or a hint that the model is not open; empty when there is nothing to say.</summary>
    public string ReportNoticeText
    {
        get
        {
            ReportsPageModel? model = _reportsModel;
            if (model?.Detail is not { } detail)
            {
                return string.Empty;
            }

            return model.Notice switch
            {
                ReportPageNotice.DocumentNotActive => UiStrings.Get("Reports_Notice_DocumentNotActive"),
                ReportPageNotice.ElementsMissing => UiStrings.Get("Reports_Notice_ElementsMissing"),
                ReportPageNotice.NotShown => UiStrings.Get("Reports_Notice_NotShown"),
                _ => !detail.DocumentOpen && ReportMarkdown.ElementIds(detail.Document).Count > 0
                    ? UiStrings.Get("Reports_Notice_ModelNotOpen")
                    : string.Empty,
            };
        }
    }

    /// <summary>Gets a value indicating whether <see cref="ReportNoticeText"/> has something to say.</summary>
    public bool HasReportNotice => ReportNoticeText.Length > 0;

    /// <summary>Gets the command a link of a report runs; its parameter is the list of element ids.</summary>
    public ICommand ReportLinkCommand =>
        _reportLinkCommand ??= new RelayCommand(param =>
        {
            if (param is IReadOnlyList<long> ids && _reportsModel is { } model)
            {
                _ = model.ShowAsync(ids);
            }
        });

    /// <summary>Connects the reports of the AI, the link bridge to Revit and the alias tables that restore the real names on screen.</summary>
    public void AttachReports(IReportStore store, IReportLinkRunner runner, IAliasTableProvider aliasTables)
    {
        _reportsModel?.Dispose();
        _reportsModel = new ReportsPageModel(store, runner, aliasTables);
        _reportsModel.Changed += OnReportsChanged;
        ApplyReports();
    }

    private void DisposeReports()
    {
        if (_reportsModel is not null)
        {
            _reportsModel.Changed -= OnReportsChanged;
            _reportsModel.Dispose();
        }
    }

    private void OnReportsChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvokeSafe(() =>
        {
            if (!_disposed)
            {
                ApplyReports();
            }
        });

    private void ApplyReports()
    {
        ReportsPageModel? model = _reportsModel;
        if (model is null)
        {
            return;
        }

        _syncingReportSelection = true;
        try
        {
            // The list is rebuilt only when the reports changed, not when an element check finishes.
            if (!ReferenceEquals(_shownReportRows, model.Rows))
            {
                _shownReportRows = model.Rows;
                DateTimeOffset now = DateTimeOffset.Now;
                ReportItems.Clear();
                foreach (ReportRow row in model.Rows)
                {
                    ReportItems.Add(ReportRowItem.From(row, now));
                }

                OnPropertyChanged(nameof(HasReportItems));
            }

            string? openId = model.Detail?.Row.Id;
            ReportRowItem? open = ReportItems.FirstOrDefault(item => string.Equals(item.Id, openId, StringComparison.Ordinal));
            if (!ReferenceEquals(_selectedReportItem, open))
            {
                _selectedReportItem = open;
                OnPropertyChanged(nameof(SelectedReportItem));
            }
        }
        finally
        {
            _syncingReportSelection = false;
        }

        OnPropertyChanged(nameof(ReportBody));
        OnPropertyChanged(nameof(ReportMissingIds));
        OnPropertyChanged(nameof(ReportNoticeText));
        OnPropertyChanged(nameof(HasReportNotice));
    }
}
