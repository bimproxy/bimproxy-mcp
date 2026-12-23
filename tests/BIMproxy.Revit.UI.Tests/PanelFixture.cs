// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Access;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Updates;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Revit.UI.Tests;

/// <summary>Builds a <see cref="PanelViewModel"/> on in-memory stores, with settings kept in a throw-away folder.</summary>
internal static class PanelFixture
{
    /// <summary>Creates the view model; must run on the STA thread. <paramref name="stateFolder"/> receives the (temporary) settings files;
    /// <paramref name="approvalMode"/> turns approval in Revit on with its three kinds of change, which unfolds the Approval group;
    /// <paramref name="language"/> is the language saved in <c>ui.json</c> beforehand (null: no file, so English); <paramref name="scope"/> is the
    /// scope of the deletion card; <paramref name="feed"/> is the activity feed the test publishes to; <paramref name="central"/> and <paramref name="updates"/> turn the worksharing and the update notice switches on.</summary>
    public static PanelViewModel Create(
        string stateFolder,
        PrivacyLevel hostLevel,
        bool approvalMode = false,
        string? language = null,
        ApprovalDestructiveScope scope = ApprovalDestructiveScope.NeedsHuman,
        bool central = false,
        bool updates = false,
        ActivityFeed? feed = null)
    {
        _ = Directory.CreateDirectory(stateFolder);
        if (language is not null)
        {
            _ = (UiPreferences.Default with { Language = language }).TrySave(Path.Combine(stateFolder, "ui.json"));
        }

        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        feed ??= new ActivityFeed();
        var host = new BimproxyHostInfo("2027", "0.4.0", hostLevel, true, IntPtr.Zero);
        var vm = new PanelViewModel(feed, new AiAccessGate(), new InMemoryAuditJournal(), host, dispatcher, null, Path.Combine(stateFolder, "ui.json"));

        _ = FilesSettings.TryCreate(
            new[] { new AllowedFolder("Exports", @"D:\Projets\Exports", true), new AllowedFolder("Familles", @"D:\Bibliotheque\Familles", false) },
            out FilesSettings? files,
            out _);
        var store = new BimproxySettingsStore(BimproxySettings.Default with { Files = files, DefaultFolderOffered = true, ApprovalMode = new ApprovalModeSettings(approvalMode, true, true, true, scope), CentralActionsEnabled = central }, Path.Combine(stateFolder, "settings.json"));
        vm.AttachSettings(store);
        vm.AttachUndo(new InMemoryUndoStore(), new NoUndo());
        vm.AttachCircuitBreaker(new CircuitBreakerMonitor(), new NoRearm());
        vm.AttachApprovals(new ApprovalStateMachine(), new NoResponder());
        _ = ReleaseVersion.TryParseInstalled("0.4.0", out ReleaseVersion? installed);
        var notice = new UpdateNoticeStore(installed!, false, Path.Combine(stateFolder, "update.json"));
        if (updates)
        {
            _ = notice.SetNotify(true);
        }

        vm.AttachUpdates(notice, new NoChecker());
        return vm;
    }

    private sealed class NoUndo : IUndoActionRunner
    {
        public Task<UndoUiOutcome> UndoAsync(string callId, CancellationToken cancellationToken) => Task.FromResult(default(UndoUiOutcome)!);

        public Task<UndoUiOutcome> UndoPendingAsync(string documentId, CancellationToken cancellationToken) => Task.FromResult(default(UndoUiOutcome)!);
    }

    private sealed class NoRearm : ICircuitBreakerRearmer
    {
        public Task<bool> RearmAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class NoResponder : IApprovalResponder
    {
        public Task<bool> DecideAsync(string approvalId, bool approved, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class NoChecker : IUpdateChecker
    {
        public Task<UpdateCheckOutcome> CheckNowAsync(CancellationToken cancellationToken) => Task.FromResult(default(UpdateCheckOutcome)!);
    }
}
