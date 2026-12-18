// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Windows.Threading;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using BIMproxy.Audit.Sqlite;
using BIMproxy.Core;
using BIMproxy.Core.Access;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Content;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Idempotency;
using BIMproxy.Core.LiveView;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Reports;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Updates;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Annotation;
using BIMproxy.Revit.Commands.Architecture;
using BIMproxy.Revit.Commands.Categories;
using BIMproxy.Revit.Commands.Changes;
using BIMproxy.Revit.Commands.Documents;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Commands.Grids;
using BIMproxy.Revit.Commands.Levels;
using BIMproxy.Revit.Commands.Mass;
using BIMproxy.Revit.Commands.Links;
using BIMproxy.Revit.Commands.Meta;
using BIMproxy.Revit.Commands.Phases;
using BIMproxy.Revit.Commands.Qa;
using BIMproxy.Revit.Commands.Schedules;
using BIMproxy.Revit.Commands.Selection;
using BIMproxy.Revit.Commands.Sheets;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Commands.Worksets;
using BIMproxy.Revit.Diagnostics;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Expert;
using BIMproxy.Revit.Hosting;
using BIMproxy.Revit.LiveView;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Privacy;
using BIMproxy.Revit.Query;
using BIMproxy.Revit.Reports;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.UI;
using BIMproxy.Revit.UI.Compatibility;
using BIMproxy.Revit.UI.Overlay;
using BIMproxy.Revit.UI.Resources;
using BIMproxy.Revit.UI.Ribbon;
using BIMproxy.Revit.UI.Themes;
using BIMproxy.Revit.UI.ViewModels;
using BIMproxy.Revit.UI.Views;
using BIMproxy.Revit.Updates;
using BIMproxy.Transport.Discovery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Revit;

/// <summary>The BIMproxy add-in, loaded by <c>BIMproxy.Revit.Loader</c>.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Revit owns the add-in lifetime: resources are released in OnShutdown.")]
public sealed partial class BimproxyApplication : IExternalApplication
{
    private ServiceProvider? _services;
    private string? _settingsWarning;
    private RevitStateMonitor? _stateMonitor;
    private RevitExecutor? _queue;
    private ModelVersionTracker? _versions;
    private ThemeManager? _themeManager;
    private LiveViewController? _liveView;
    private ExpandedWindowController? _expandedWindow;
    private RibbonBadgeController? _ribbonBadge;
    private OverlayController? _overlay;
    private OverlayAnchorReader? _anchorReader;
    private Action<Exception>? _uiFaultedHandler;

    /// <inheritdoc />
    public Result OnStartup(UIControlledApplication application)
    {
        if (application is null)
        {
            throw new ArgumentNullException(nameof(application));
        }

        try
        {
            return StartCore(application);
        }
        catch
        {
            // A partial start must not leave subscriptions, windows, an ExternalEvent or the services behind.
            ReleaseResources(application);
            throw;
        }
    }

    private Result StartCore(UIControlledApplication application)
    {
        // Copy the data of the former product folder before anything reads settings, audit or privacy files.
        LegacyMigrationResult migration = LegacyDataMigration.Run();
        ControlledApplication revit = application.ControlledApplication;
        BimproxyLimits limits = BimproxyLimits.Default;
        var identity = new HostIdentity(revit.VersionNumber);
        Dispatcher uiDispatcher = Dispatcher.CurrentDispatcher;

        // Must be created in a Revit API context: ExternalEvent.Create and Revit event subscriptions.
        _stateMonitor = new RevitStateMonitor(application);
        _queue = new RevitExecutor(limits, _stateMonitor);
        _versions = new ModelVersionTracker(revit, identity.InstanceId);
        var activity = new ActivityFeed();
        var accessGate = new AiAccessGate();
        _themeManager = new ThemeManager(uiDispatcher, new RevitThemeBridge(application));

        var services = new ServiceCollection();
        services.AddLogging(logging => logging
            .AddProvider(new FileLoggerProvider(FileLoggerProvider.DefaultDirectory))
            .SetMinimumLevel(LogLevel.Information));
        services.AddSingleton(identity);
        services.AddSingleton(limits);
        services.AddSingleton(_stateMonitor);
        services.AddSingleton<RevitStateGuard>();
        services.AddSingleton<IRevitExecutor>(_queue);
        services.AddSingleton(_versions);
        services.AddSingleton<IActivityFeed>(activity);
        services.AddSingleton<ActiveCallCanceller>();
        services.AddSingleton<ICallCanceller>(sp => sp.GetRequiredService<ActiveCallCanceller>());
        services.AddSingleton<IAiAccessGate>(accessGate);
        services.AddSingleton(uiDispatcher);
        services.AddSingleton(_themeManager);
        services.AddSingleton<IAuditJournal>(sp => CreateAuditJournal(sp.GetRequiredService<ILogger<BimproxyApplication>>()));
        services.AddSingleton<IIdempotencyStore>(sp =>
            sp.GetRequiredService<IAuditJournal>() as IIdempotencyStore ?? new InMemoryIdempotencyStore());
        services.AddSingleton<IUndoStore>(sp =>
            sp.GetRequiredService<IAuditJournal>() as IUndoStore ?? new InMemoryUndoStore());
        BimproxySettings settings = BimproxySettings.Load(BimproxySettings.DefaultPath, out _settingsWarning);
        var settingsStore = new BimproxySettingsStore(settings, BimproxySettings.DefaultPath);
        SensitiveDictionaryResult dictionary = SensitiveDictionary.Load(SensitiveDictionary.DefaultUserPath);
        services.AddSingleton(settings);
        services.AddSingleton(settingsStore);
        services.AddSingleton<IAliasTableProvider>(sp => new DpapiAliasTableProvider(
            DpapiAliasTableProvider.DefaultDirectory,
            sp.GetRequiredService<ILogger<DpapiAliasTableProvider>>()));
        services.AddSingleton<IEgressFilterFactory>(sp => new EgressFilterFactory(settings.PrivacyLevel, sp.GetRequiredService<IAliasTableProvider>()));
        services.AddSingleton<ActiveProjectTracker>();
        services.AddSingleton<ApprovalStateMachine>();
        services.AddSingleton<OneShotRevealStore>();
        services.AddSingleton<AwaitingApprovalCalls>();
        services.AddSingleton<McpSessionTracker>();
        services.AddSingleton(sp => new SensitiveValueHarvester(
            revit,
            sp.GetRequiredService<IAliasTableProvider>(),
            sp.GetRequiredService<ActiveProjectTracker>(),
            sp.GetRequiredService<ILogger<SensitiveValueHarvester>>(),
            dictionary.Terms));
        services.AddSingleton<ModelTextFactory>();
        services.AddSingleton<Paginator>();
        services.AddSingleton<SessionStore>(_ => new SessionStore());
        services.AddSingleton<DocumentResolver>();
        services.AddSingleton<CategoryCatalog>();
        services.AddSingleton<ParameterCatalog>();
        services.AddSingleton<ParameterReader>();
        services.AddSingleton<ElementParameterResolver>();
        services.AddSingleton<BIMproxy.Core.Rules.IFirmRulesLocator, BIMproxy.Core.Rules.NoFirmRulesLocator>();
        services.AddSingleton<BIMproxy.Revit.Rules.ProjectRulesProvider>();
        services.AddSingleton<ElementQueryExecutor>();
        services.AddSingleton<LiveViewController>();
        services.AddSingleton<ILiveViewHighlighter>(sp => sp.GetRequiredService<LiveViewController>());
        services.AddSingleton<WriteSafetyState>();
        services.AddSingleton<BIMproxy.Revit.Verification.WriteCheckService>();
        services.AddSingleton<ToolHandlerServices>();
        services.AddSingleton<IRevitToolHandler, ListDocumentsHandler>();
        services.AddSingleton<IRevitToolHandler, GetDocumentInfoHandler>();
        services.AddSingleton<IRevitToolHandler, GetModelOverviewHandler>();
        services.AddSingleton<IRevitToolHandler, ListLevelsHandler>();
        services.AddSingleton<IRevitToolHandler, ListGridsHandler>();
        services.AddSingleton<IRevitToolHandler, ListPhasesHandler>();
        AddWriteHandler<ManagePhaseFiltersHandler>(services);
        services.AddSingleton<IRevitToolHandler, ListWorksetsHandler>();
        services.AddSingleton<IRevitToolHandler, ListViewsHandler>();
        AddWriteHandler<CreateViewHandler>(services);
        AddWriteHandler<RenameViewHandler>(services);
        AddWriteHandler<CreateSheetHandler>(services);
        AddWriteHandler<PlaceViewOnSheetHandler>(services);
        AddWriteHandler<SetViewPropertiesHandler>(services);
        AddWriteHandler<ManageViewTemplatesHandler>(services);
        AddWriteHandler<CreateViewSpecialHandler>(services);
        services.AddSingleton<IRevitToolHandler, ShowElementsHandler>();
        AddWriteHandler<ManageSheetsHandler>(services);
        services.AddSingleton<IRevitToolHandler, AnalyzeSheetLayoutHandler>();
        AddWriteHandler<ManageViewSetsHandler>(services);
        AddWriteHandler<CreateScheduleHandler>(services);
        AddWriteHandler<EditScheduleHandler>(services);
        services.AddSingleton<IRevitToolHandler, GetScheduleDefinitionHandler>();
        services.AddSingleton<IRevitToolHandler, FindScheduleElementsHandler>();
        AddWriteHandler<RenameElementsHandler>(services);
        AddWriteHandler<RenumberHandler>(services);
        AddWriteHandler<ModifyElementsHandler>(services);
        AddWriteHandler<CreateFloorHandler>(services);
        AddWriteHandler<CreateCeilingHandler>(services);
        AddWriteHandler<CreateRoofHandler>(services);
        AddWriteHandler<CreateReferencePlaneHandler>(services);
        AddWriteHandler<CreateOpeningHandler>(services);
        AddWriteHandler<CreateRailingHandler>(services);
        AddWriteHandler<EditSlabShapeHandler>(services);
        AddWriteHandler<ManagePartsHandler>(services);
        AddWriteHandler<CreateFromMassHandler>(services);
        AddWriteHandler<ModifyGridHandler>(services);
        AddWriteHandler<ManageToposolidHandler>(services);
        AddWriteHandler<CreateHostedSweepHandler>(services);
        AddWriteHandler<EditSketchHandler>(services);
        AddWriteHandler<CreateRoomHandler>(services);
        AddWriteHandler<CreateRoomSeparatorHandler>(services);
        AddWriteHandler<CreateStairsHandler>(services);
        AddWriteHandler<CreateColumnHandler>(services);
        AddWriteHandler<CreateBeamHandler>(services);
        AddWriteHandler<PlaceInstanceHandler>(services);
        AddWriteHandler<CreateFoundationHandler>(services);
        AddWriteHandler<CreateRebarHandler>(services);
        AddWriteHandler<CreateReinforcementHandler>(services);
        AddWriteHandler<CreateFramingSystemHandler>(services);
        AddWriteHandler<CreateStructuralJointHandler>(services);
        services.AddSingleton<IRevitToolHandler, ListRebarHandler>();
        services.AddSingleton<IRevitToolHandler, ListStructuralLoadsHandler>();
        AddWriteHandler<StructuralLoadsHandler>(services);
        services.AddSingleton<IRevitToolHandler, AnalyzeStructuralConnectionsHandler>();
        AddWriteHandler<CreateLineBasedHandler>(services);
        AddWriteHandler<CreateDirectShapeHandler>(services);
        AddWriteHandler<TagElementsHandler>(services);
        AddWriteHandler<CreateTextNoteHandler>(services);
        AddWriteHandler<CreateDimensionHandler>(services);
        AddWriteHandler<CleanAnnotationsHandler>(services);
        AddWriteHandler<DrawDetailHandler>(services);
        AddWriteHandler<ManageRevisionsHandler>(services);
        AddWriteHandler<ManageLineStylesHandler>(services);
        services.AddSingleton<IRevitToolHandler, ListLineStylesHandler>();
        AddWriteHandler<ManageFillPatternsHandler>(services);
        services.AddSingleton<IRevitToolHandler, ListFillPatternsHandler>();
        services.AddSingleton<IRevitToolHandler, FindAnnotationGapsHandler>();
        services.AddSingleton<IRevitToolHandler, ListRevisionsHandler>();
        services.AddSingleton<IRevitToolHandler, ListKeynotesHandler>();
        AddWriteHandler<ReloadKeynotesHandler>(services);
        AddWriteHandler<DuplicateViewHandler>(services);
        AddWriteHandler<ApplyViewTemplateHandler>(services);
        AddWriteHandler<CreateViewFilterHandler>(services);
        AddWriteHandler<ApplyViewFilterHandler>(services);
        AddWriteHandler<OverrideGraphicsHandler>(services);
        AddWriteHandler<SetViewRangeHandler>(services);
        AddWriteHandler<SetCropRegionHandler>(services);
        AddWriteHandler<PlaceLegendComponentHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Materials.ListMaterialsHandler>();
        AddWriteHandler<Commands.Materials.ManageMaterialsHandler>(services);
        AddWriteHandler<Commands.Materials.AssignMaterialHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Materials.MaterialTakeoffHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Families.ListFamilyFilesHandler>();
        AddWriteHandler<Commands.Families.LoadFamilyHandler>(services);
        AddWriteHandler<Commands.Families.EditFamilyHandler>(services);
        AddWriteHandler<Commands.Families.ManageTypesHandler>(services);
        AddWriteHandler<Commands.Families.PurgeUnusedHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Exports.ListExportSettingsHandler>();
        AddWriteHandler<Commands.Exports.ManageExportSetupsHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Exports.ExportHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Parameters.ListParameterDefinitionsHandler>();
        AddWriteHandler<Commands.Parameters.ManageProjectParametersHandler>(services);
        AddWriteHandler<Commands.Parameters.ManageSharedParametersHandler>(services);
        AddWriteHandler<Commands.Parameters.ApplyParameterTableHandler>(services);
        AddWriteHandler<Commands.Parameters.ManageGlobalParametersHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Analysis.FindClashesHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Analysis.FindElementsInVolumeHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Analysis.MeasureHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Analysis.ModelStatisticsHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Analysis.AuditFamiliesHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Analysis.GetRelationshipsHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Analysis.PreviewChangeImpactHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Analysis.FindDuplicatesHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Architecture.GetRoomBoundariesHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Architecture.ComputeRoomFinishesHandler>();
        AddWriteHandler<Commands.Architecture.CreateRoomsInClosedAreasHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Architecture.ListAreasHandler>();
        AddWriteHandler<Commands.Architecture.ManageAreasHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Architecture.ListColorFillSchemesHandler>();
        AddWriteHandler<Commands.Architecture.ManageColorFillHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Architecture.ListSpacesHandler>();
        AddWriteHandler<Commands.Architecture.ManageSpacesHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Documents.SaveDocumentHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Documents.CheckpointHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Documents.OpenDocumentHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Documents.NewDocumentHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Documents.CloseDocumentHandler>();
        AddWriteHandler<Commands.Documents.ManageUnitsHandler>(services);
        AddWriteHandler<Commands.Documents.ManageEnergySettingsHandler>(services);
        AddWriteHandler<Commands.Exports.ManagePrintingHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Documents.ListRecentDocumentsHandler>();
        AddWriteHandler<Commands.Documents.SetProjectInfoHandler>(services);
        AddWriteHandler<Commands.Selection.ManageSelectionsHandler>(services);
        AddWriteHandler<Commands.Elements.ManageGroupsHandler>(services);
        AddWriteHandler<Commands.Mep.CreateMepCurveHandler>(services);
        AddWriteHandler<Commands.Mep.ConnectMepHandler>(services);
        AddWriteHandler<Commands.Mep.PlaceMepFamilyHandler>(services);
        AddWriteHandler<Commands.Mep.SetSystemClassificationHandler>(services);
        AddWriteHandler<Commands.Mep.ModifyMepHandler>(services);
        AddWriteHandler<Commands.Mep.ManageElectricalHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Mep.ListMepSystemsHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Mep.AnalyzeMepNetworkHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Mep.FindMepIssuesHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Mep.GetConnectorsHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Mep.GetPanelScheduleHandler>();
        AddWriteHandler<Commands.Coordination.ManageLinksHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Coordination.GetCoordinatesHandler>();
        AddWriteHandler<Commands.Coordination.SetCoordinatesHandler>(services);
        AddWriteHandler<Commands.Coordination.AssignWorksetsHandler>(services);
        AddWriteHandler<Commands.Worksets.ManageWorksetsHandler>(services);
        services.AddSingleton<IRevitToolHandler, Commands.Coordination.CentralModelHandler>();
        services.AddSingleton<IRevitToolHandler, ListViewFiltersHandler>();
        services.AddSingleton<IRevitToolHandler, ListSheetsHandler>();
        services.AddSingleton<IRevitToolHandler, GetScheduleDataHandler>();
        services.AddSingleton<IRevitToolHandler, QaCheckHandler>();
        services.AddSingleton<IRevitToolHandler, CheckNamingHandler>();
        services.AddSingleton<IReportStore>(_ => new ReportStore(ReportStore.DefaultDirectory, AuditJournalOptions.DefaultRetentionDays));
        services.AddSingleton<IReportLinkRunner, ReportLinkRunner>();
        services.AddSingleton<IRevitToolHandler, ReportTaskHandler>();
        services.AddSingleton<IRevitToolHandler, GetViewSettingsHandler>();
        services.AddSingleton<IRevitToolHandler, GetProjectRulesHandler>();
        services.AddSingleton<IRevitToolHandler, GetChangesSinceHandler>();
        services.AddSingleton<IRevitToolHandler, ListCategoriesHandler>();
        services.AddSingleton<IRevitToolHandler, ListLinksHandler>();
        services.AddSingleton<IRevitToolHandler, GetElementHandler>();
        services.AddSingleton<IRevitToolHandler, GetElementGeometryHandler>();
        services.AddSingleton<IRevitToolHandler, GetSketchHandler>();
        services.AddSingleton<IRevitToolHandler, GetParametersHandler>();
        services.AddSingleton<IRevitToolHandler, QueryElementsHandler>();
        services.AddSingleton<IRevitToolHandler, GetSelectionHandler>();
        services.AddSingleton<IRevitToolHandler, SetSelectionHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Families.ListFamiliesHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Families.ListTypesHandler>();
        services.AddSingleton<Vision.OcrClient>();
        services.AddSingleton<Vision.ViewCapturer>();
        services.AddSingleton<IRevitToolHandler, Commands.Vision.CaptureViewHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Vision.CaptureElementsHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Vision.CaptureSheetHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Vision.CreateSectionHandler>();
        services.AddSingleton<IRevitToolHandler, Commands.Vision.Create3DViewHandler>();
        AddWriteHandler<DeleteElementsHandler>(services);
        AddWriteHandler<SetParametersHandler>(services);
        AddWriteHandler<CreateLevelHandler>(services);
        AddWriteHandler<ModifyLevelHandler>(services);
        AddWriteHandler<DeleteLevelHandler>(services);
        AddWriteHandler<CreateGridHandler>(services);
        services.AddSingleton<PendingChanges>();
        services.AddSingleton<IPendingChanges>(sp => sp.GetRequiredService<PendingChanges>());
        services.AddSingleton(sp => new PendingChangesRecorder(
            sp.GetRequiredService<PendingChanges>(),
            sp.GetRequiredService<ModelVersionTracker>(),
            sp.GetRequiredService<IUndoStore>(),
            revit));
        services.AddSingleton<UndoApplier>();
        AddWriteHandler<UndoActionHandler>(services);
        AddWriteHandler<CreateWallHandler>(services);
        AddWriteHandler<ModifyWallHandler>(services);
        AddWriteHandler<ManageCurtainWallHandler>(services);
        services.AddSingleton<IRevitToolHandler, GetCurtainGridHandler>();
        AddWriteHandler<Commands.Families.PlaceHostedInstanceHandler>(services);

        // Expert mode (ADR 0027): off until the user turns it on in the panel.
        services.AddSingleton<ExpertSession>();
        services.AddSingleton<DialogAnswerService>();
        services.AddSingleton<ExpertSettingsAuditor>();
        services.AddSingleton<PrivacyLevelAuditor>();
        services.AddSingleton(_ => new ScriptModuleStore(BimproxySettings.DefaultPath));
        AddWriteHandler<ExecuteCsharpHandler>(services);
        services.AddSingleton<IRevitToolHandler, ManageScriptModulesHandler>();
        services.AddSingleton<IRevitToolHandler, SetDialogAnswersHandler>();
        services.AddSingleton<BatchRunner>();
        services.AddSingleton<IRevitToolHandler, ExecuteBatchHandler>();
        services.AddSingleton<ToolDispatcher>();
        services.AddSingleton<IUndoActionRunner, UndoActionRunner>();
        services.AddSingleton<IPendingPillSource>(sp => new PendingPillSource(
            sp.GetRequiredService<IPendingChanges>(),
            sp.GetRequiredService<IUndoActionRunner>()));
        services.AddSingleton<CircuitBreakerMonitor>();
        services.AddSingleton<IpcRequestHandler>();
        services.AddSingleton<AddinHost>();
        services.AddSingleton<ICircuitBreakerRearmer, AddinCircuitBreakerRearmer>();
        services.AddSingleton<AddinApprovalResponder>();
        services.AddSingleton<IApprovalResponder>(sp => sp.GetRequiredService<AddinApprovalResponder>());
        services.AddSingleton<IRevealController, AddinRevealController>();
        // Update notice (ADR 0029): off unless the user turned it on; an administrator policy can keep it off.
        services.AddSingleton(_ => new UpdateNoticeStore(UpdatePolicy.InstalledVersion(), UpdatePolicy.IsTurnedOffByAdministrator()));
        services.AddSingleton<UpdateCheckService>();
        services.AddSingleton<IUpdateChecker>(sp => sp.GetRequiredService<UpdateCheckService>());
        services.AddSingleton(sp =>
        {
            IAuditJournal journal = sp.GetRequiredService<IAuditJournal>();
            var hostInfo = new BimproxyHostInfo(
                identity.RevitVersion,
                identity.BimproxyVersion,
                settings.PrivacyLevel,
                journal is SqliteAuditJournal,
                RevitThemeBridge.GetMainWindowHandle(application));
            return new PanelViewModel(activity, accessGate, journal, hostInfo, uiDispatcher, _themeManager);
        });
        // Created in the Revit API context of OnStartup (the anchor reader owns an ExternalEvent).
        services.AddSingleton<OverlayAnchorReader>();
        services.AddSingleton(sp => new OverlayController(
            sp.GetRequiredService<PanelViewModel>(),
            activity,
            _themeManager,
            uiDispatcher,
            sp.GetRequiredService<OverlayAnchorReader>(),
            RevitThemeBridge.GetMainWindowHandle(application)));
#if DEBUG
        services.AddSingleton<Dev.ReportsDevMethod>();
        services.AddSingleton<IDevRequestHandler, Dev.DevRequestHandler>();
        services.AddSingleton<IRevitToolHandler, Dev.DevWriteProbeHandler>();
#endif
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        // The harvester and live-view server subscribe to Revit APIs: create/register them now.
        _ = _services.GetRequiredService<SensitiveValueHarvester>();
        _liveView = _services.GetRequiredService<LiveViewController>();
        _liveView.Register();
        ILogger<BimproxyApplication> startupLogger = _services.GetRequiredService<ILogger<BimproxyApplication>>();

        // Catches of the egress tripwire (a field without data class) reach the local log: field path and alias.
        EgressFilter.UseTripwireLogger(_services.GetRequiredService<ILogger<EgressFilter>>());
        if (migration.Status == LegacyMigrationStatus.Failed)
        {
            LogMigrationFailed(startupLogger, string.Join(", ", migration.Problems));
        }

        if (_settingsWarning is not null)
        {
            LogSettingsWarning(startupLogger, _settingsWarning);
        }

        // Counts only: dictionary lines may be sensitive.
        LogDictionary(startupLogger, dictionary.Terms.Count, dictionary.Problems.Count);

        // The audit journal records every change of the expert settings.
        _ = _services.GetRequiredService<ExpertSettingsAuditor>();
        _ = _services.GetRequiredService<PrivacyLevelAuditor>();
        BimproxySettingsStore expertSettingsStore = _services.GetRequiredService<BimproxySettingsStore>();
        if (expertSettingsStore.Current.EffectiveExpert.Mode == ExpertMode.TrustUntilRevitCloses)
        {
            _ = expertSettingsStore.UpdateExpert(expertSettingsStore.Current.EffectiveExpert.WithMode(ExpertMode.AskEachTime));
        }

        PanelViewModel viewModel = _services.GetRequiredService<PanelViewModel>();
        viewModel.AttachAliasTables(_services.GetRequiredService<IAliasTableProvider>());
        viewModel.AttachSettings(_services.GetRequiredService<BimproxySettingsStore>());
        viewModel.AttachModules(_services.GetRequiredService<ScriptModuleStore>());
        viewModel.AttachUndo(
            _services.GetRequiredService<IUndoStore>(),
            _services.GetRequiredService<IUndoActionRunner>());
        viewModel.AttachCircuitBreaker(
            _services.GetRequiredService<CircuitBreakerMonitor>(),
            _services.GetRequiredService<ICircuitBreakerRearmer>());
        viewModel.AttachLiveView(_liveView);
        viewModel.AttachReports(
            _services.GetRequiredService<IReportStore>(),
            _services.GetRequiredService<IReportLinkRunner>(),
            _services.GetRequiredService<IAliasTableProvider>());
        viewModel.AttachCanceller(_services.GetRequiredService<ICallCanceller>());
        viewModel.AttachApprovals(
            _services.GetRequiredService<ApprovalStateMachine>(),
            _services.GetRequiredService<IApprovalResponder>());
        viewModel.AttachReveal(_services.GetRequiredService<IRevealController>());
        viewModel.AttachUpdates(_services.GetRequiredService<UpdateNoticeStore>(), _services.GetRequiredService<IUpdateChecker>());
        _services.GetRequiredService<UpdateCheckService>().Start();
        _expandedWindow = new ExpandedWindowController(viewModel, _themeManager, uiDispatcher);
        application.RegisterDockablePane(PaneIds.Main, "BIMproxy", new BimproxyPaneProvider(viewModel, _themeManager));
        PushButton? ribbonButton = CreateRibbon(application);
        if (ribbonButton is not null)
        {
            _ribbonBadge = new RibbonBadgeController(ribbonButton, viewModel, _themeManager, uiDispatcher);
        }

        // The ribbon button (a command of the loader) toggles the menu through the application domain data.
        _anchorReader = _services.GetRequiredService<OverlayAnchorReader>();
        _overlay = _services.GetRequiredService<OverlayController>();
        _overlay.AttachPending(_services.GetRequiredService<IPendingPillSource>());
        _overlay.Start();
        AppDomain.CurrentDomain.SetData(OverlayController.ToggleMenuKey, (Action)_overlay.ToggleMenu);
        application.ViewActivated += OnViewActivated;
        application.ApplicationClosing += OnApplicationClosing;
        ILogger<BimproxyApplication> uiLogger = startupLogger;
        _uiFaultedHandler = ex => LogUiFaulted(uiLogger, ex.GetType().Name);
        UiDispatch.Faulted += _uiFaultedHandler;

        revit.ApplicationInitialized += OnApplicationInitialized;
        return Result.Succeeded;
    }

    /// <inheritdoc />
    public Result OnShutdown(UIControlledApplication application)
    {
        if (application is null)
        {
            throw new ArgumentNullException(nameof(application));
        }
        ReleaseResources(application);
        return Result.Succeeded;
    }

    // Shutdown order: flag first (no UI dispatch, no new connection), IPC host stopped.
    private void ReleaseResources(UIControlledApplication application)
    {
        BeginShutdown();
        application.ControlledApplication.ApplicationInitialized -= OnApplicationInitialized;
        application.ViewActivated -= OnViewActivated;
        application.ApplicationClosing -= OnApplicationClosing;
        if (_uiFaultedHandler is not null)
        {
            UiDispatch.Faulted -= _uiFaultedHandler;
            _uiFaultedHandler = null;
        }

        AppDomain.CurrentDomain.SetData(OverlayController.ToggleMenuKey, null);
        _overlay?.Dispose();
        _anchorReader?.Dispose();
        _liveView?.Unregister();
        _ribbonBadge?.Dispose();
        _expandedWindow?.Dispose();
        _themeManager?.Dispose();
        _services?.Dispose();
        _versions?.Dispose();
        _queue?.Dispose();
        _stateMonitor?.Dispose();
    }

    private void OnApplicationInitialized(object? sender, ApplicationInitializedEventArgs e)
    {
        if (!ShutdownState.IsShuttingDown)
        {
            _services!.GetRequiredService<AddinHost>().Start();
        }
    }

    // Revit is about to close: stop serving IPC before the main frame and the dockable panes are destroyed.
    private void OnApplicationClosing(object? sender, Autodesk.Revit.UI.Events.ApplicationClosingEventArgs e) => BeginShutdown();

    private void BeginShutdown()
    {
        _ = ShutdownState.Begin();
        _services?.GetService<AddinHost>()?.Stop();
    }

    [LoggerMessage(EventId = 1006, Level = LogLevel.Warning, Message = "A UI update failed and was ignored ({ExceptionType})")]
    private static partial void LogUiFaulted(ILogger logger, string exceptionType);

    // The active view changed: the top-right anchor must be read again.
    private void OnViewActivated(object? sender, Autodesk.Revit.UI.Events.ViewActivatedEventArgs e) => _overlay?.RefreshAnchor();

    private static PushButton? CreateRibbon(UIControlledApplication application)
    {
        string folder = Path.GetDirectoryName(typeof(BimproxyApplication).Assembly.Location)!;
        // A tab of its own next to Architecture, Modify...
        const string TabName = "BIMproxy";
        try
        {
            application.CreateRibbonTab(TabName);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // Already created in this session: reuse it.
        }

        RibbonPanel panel = application.CreateRibbonPanel(TabName, UiStrings.Get("Ribbon_PanelName"));
        var button = new PushButtonData(
            "BIMproxy.ShowPane",
            "BIMproxy",
            Path.Combine(folder, "BIMproxy.Revit.Loader.dll"),
            "BIMproxy.Revit.Loader.ShowPaneCommand")
        {
            ToolTip = UiStrings.Get("Ribbon_ButtonTooltip"),
        };
        return panel.AddItem(button) as PushButton;
    }

    private static void AddWriteHandler<THandler>(IServiceCollection services)
        where THandler : class, IRevitToolHandler, IBatchWriteStep
    {
        services.AddSingleton<THandler>();
        services.AddSingleton<IRevitToolHandler>(sp => sp.GetRequiredService<THandler>());
        services.AddSingleton<IBatchWriteStep>(sp => sp.GetRequiredService<THandler>());
    }

    private static IAuditJournal CreateAuditJournal(ILogger logger)
    {
        try
        {
            var journal = new SqliteAuditJournal(SqliteAuditJournal.DefaultPath);
            if (journal.SetAsideCorruptFile is { } setAside)
            {
                LogAuditJournalSetAside(logger, setAside);
            }

            if (journal.FolderAclProblem is { } aclProblem)
            {
                LogAuditFolderAclProblem(logger, aclProblem);
            }

            // The retention purge and the chain verification run in the background: report once they are done.
            _ = journal.MaintenanceTask?.ContinueWith(
                _ => ReportAuditMaintenance(logger, journal),
                System.Threading.CancellationToken.None,
                System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
                System.Threading.Tasks.TaskScheduler.Default);

            return journal;
        }
        catch (AuditJournalUnavailableException ex)
        {
            LogAuditJournalFallback(logger, ex.GetType().Name);
            return new InMemoryAuditJournal();
        }
    }

    private static void ReportAuditMaintenance(ILogger logger, SqliteAuditJournal journal)
    {
        switch (journal.ChainStatus)
        {
            case AuditChainStatus.Broken:
                LogAuditChainBroken(logger, journal.ChainBrokenAtSequence ?? 0);
                break;
            case AuditChainStatus.Unreadable:
                LogAuditChainUnreadable(logger);
                break;
        }
    }

    [LoggerMessage(EventId = 1009, Level = LogLevel.Warning, Message = "Audit journal: the hash chain could not be read (the journal is locked or damaged); its integrity is unknown.")]
    private static partial void LogAuditChainUnreadable(ILogger logger);

    [LoggerMessage(EventId = 1008, Level = LogLevel.Warning, Message = "Audit journal: the hash chain is broken at sequence {Sequence}; a record was modified, removed or reordered.")]
    private static partial void LogAuditChainBroken(ILogger logger, long sequence);

    [LoggerMessage(EventId = 1007, Level = LogLevel.Warning, Message = "Audit folder not restricted to the current user: {Problem}")]
    private static partial void LogAuditFolderAclProblem(ILogger logger, string problem);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Warning, Message = "Migration of the former data folder failed ({Problems}); it will be retried at the next start.")]
    private static partial void LogMigrationFailed(ILogger logger, string problems);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Warning, Message = "Audit journal was damaged: kept as {Path}; a fresh journal was started.")]
    private static partial void LogAuditJournalSetAside(ILogger logger, string path);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Information, Message = "Sensitive dictionary: {TermCount} terms, {ProblemCount} problems.")]
    private static partial void LogDictionary(ILogger logger, int termCount, int problemCount);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Warning, Message = "Settings: {Warning}")]
    private static partial void LogSettingsWarning(ILogger logger, string warning);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Warning, Message = "Persistent audit journal unavailable ({Reason}); falling back to in-memory journal.")]
    private static partial void LogAuditJournalFallback(ILogger logger, string reason);
}
