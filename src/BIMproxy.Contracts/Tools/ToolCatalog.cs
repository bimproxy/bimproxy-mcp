// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Categories;
using BIMproxy.Contracts.Tools.Changes;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Contracts.Tools.Materials;
using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Contracts.Tools.Grids;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Contracts.Tools.Links;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Contracts.Tools.Schedules;
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Contracts.Tools.Phases;
using BIMproxy.Contracts.Tools.Qa;
using BIMproxy.Contracts.Tools.Selection;
using BIMproxy.Contracts.Tools.Sheets;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Contracts.Tools.Vision;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Contracts.Tools.Worksets;

namespace BIMproxy.Contracts.Tools;

/// <summary>
/// Catalog of every tool BIMproxy exposes. Adding a tool = adding its descriptor here (and its handler in the
/// host).
/// </summary>
public static class ToolCatalog
{
    /// <summary>Gets all tool descriptors, in documentation order.</summary>
    public static IReadOnlyList<ToolDescriptor> All { get; } =
    [
        ListRevitInstancesTool.Descriptor,
        ListDocumentsTool.Descriptor,
        GetDocumentInfoTool.Descriptor,
        GetModelOverviewTool.Descriptor,
        ListLevelsTool.Descriptor,
        ListGridsTool.Descriptor,
        ListPhasesTool.Descriptor,
        ListWorksetsTool.Descriptor,
        ListViewsTool.Descriptor,
        ListSheetsTool.Descriptor,
        DescribeCapabilitiesTool.Descriptor,
        GatewayTools.DescribeTool,
        GatewayTools.RunTool,
        GatewayTools.RunWriteTool,
        ReadChainTool.Descriptor,
        GetChangesSinceTool.Descriptor,
        ListCategoriesTool.Descriptor,
        ListFamiliesTool.Descriptor,
        ListTypesTool.Descriptor,
        ListLinksTool.Descriptor,
        GetElementTool.Descriptor,
        GetElementGeometryTool.Descriptor,
        GetParametersTool.Descriptor,
        QueryElementsTool.Descriptor,
        GetSelectionTool.Descriptor,
        SetSelectionTool.Descriptor,
        CaptureViewTool.Descriptor,
        CaptureElementsTool.Descriptor,
        CaptureSheetTool.Descriptor,
        CreateSectionTool.Descriptor,
        Create3DViewTool.Descriptor,
        DeleteElementsTool.Descriptor,
        SetParametersTool.Descriptor,
        UndoActionTool.Descriptor,
        CreateLevelTool.Descriptor,
        ModifyLevelTool.Descriptor,
        DeleteLevelTool.Descriptor,
        CreateGridTool.Descriptor,
        CreateWallTool.Descriptor,
        ModifyWallTool.Descriptor,
        PlaceHostedInstanceTool.Descriptor,
        CreateViewTool.Descriptor,
        RenameViewTool.Descriptor,
        DuplicateViewTool.Descriptor,
        ApplyViewTemplateTool.Descriptor,
        ExecuteBatchTool.Descriptor,
        MassOperationTools.RenameElements,
        MassOperationTools.Renumber,
        ModifyElementsTool.Descriptor,
        ExecuteCsharpTool.Descriptor,
        SetDialogAnswersTool.Descriptor,
        SheetWriteTools.CreateSheet,
        SheetWriteTools.PlaceViewOnSheet,
        ViewSetupTools.SetViewProperties,
        ViewSetupTools.ManageViewTemplates,
        ViewSetupTools.CreateViewSpecial,
        ViewSetupTools.ShowElements,
        SheetManagementTools.ManageSheets,
        SheetManagementTools.AnalyzeSheetLayout,
        SheetManagementTools.ManageViewSets,
        ScheduleTools.CreateSchedule,
        ScheduleTools.GetScheduleData,
        ScheduleDefinitionTools.GetDefinition,
        ScheduleDefinitionTools.Edit,
        ScheduleDefinitionTools.FindElements,
        AnnotationTools.TagElements,
        AnnotationTools.CreateTextNote,
        AnnotationTools.CreateDimension,
        AnnotationQualityTools.FindAnnotationGaps,
        AnnotationQualityTools.CleanAnnotations,
        DrawDetailTool.Descriptor,
        RevisionTools.ListRevisions,
        RevisionTools.ManageRevisions,
        LineStyleTools.ListLineStyles,
        LineStyleTools.ManageLineStyles,
        RevisionTools.ListKeynotes,
        QaCheckTool.Descriptor,
        GetProjectRulesTool.Descriptor,
        CheckNamingTool.Descriptor,
        HostTools.CreateFloor,
        HostTools.CreateCeiling,
        HostTools.CreateRoof,
        HostTools.CreateReferencePlane,
        RoomTools.CreateRoom,
        RoomTools.CreateRoomSeparator,
        StairsTools.CreateStairs,
        StructureTools.CreateColumn,
        StructureTools.CreateBeam,
        StructureTools.PlaceInstance,
        Structure2Tools.CreateFoundation,
        Structure2Tools.CreateRebar,
        Structure2Tools.ListRebar,
        Structure2Tools.ListStructuralLoads,
        Structure2Tools.StructuralLoads,
        Structure2Tools.AnalyzeConnections,
        Structure2Tools.CreateLineBased,
        Structure2Tools.CreateDirectShape,
        ViewGraphicsTools.ListViewFilters,
        ViewGraphicsTools.CreateViewFilter,
        ViewGraphicsTools.ApplyViewFilter,
        ViewGraphicsTools.OverrideGraphics,
        ViewGraphicsTools.SetViewRange,
        ViewGraphicsTools.SetCropRegion,
        ViewStateTools.GetViewSettings,
        MaterialTools.ListMaterials,
        MaterialTools.ManageMaterials,
        MaterialTools.AssignMaterial,
        MaterialTools.MaterialTakeoff,
        FamilyTools.ListFamilyFiles,
        FamilyTools.LoadFamily,
        FamilyTools.ManageTypes,
        FamilyTools.PurgeUnused,
        ExportTools.ListExportSettings,
        ExportTools.Export,
        ParameterDefinitionTools.List,
        ParameterDefinitionTools.ManageProject,
        SharedAndGlobalParameterTools.ManageShared,
        SharedAndGlobalParameterTools.ManageGlobal,
        ApplyParameterTableTool.Descriptor,
        AnalysisTools.FindClashes,
        AnalysisTools.FindElementsInVolume,
        AnalysisTools.Measure,
        AnalysisTools.ModelStatistics,
        AnalysisTools.AuditFamilies,
        RelationshipTools.GetRelationships,
        RelationshipTools.PreviewChangeImpact,
        RelationshipTools.FindDuplicates,
        SpatialTools.GetRoomBoundaries,
        SpatialTools.ComputeRoomFinishes,
        SpatialTools.CreateRoomsInClosedAreas,
        SpatialTools.ListAreas,
        SpatialTools.ManageAreas,
        SpatialTools.ListSpaces,
        SpatialTools.ManageSpaces,
        DocumentFileTools.SaveDocument,
        DocumentFileTools.Checkpoint,
        DocumentFileTools.OpenDocument,
        DocumentFileTools.ListRecentDocuments,
        SetProjectInfoTool.Descriptor,
        ManageSelectionsTool.Descriptor,
        ManageGroupsTool.Descriptor,
        MepCreationTools.CreateMepCurve,
        MepCreationTools.ConnectMep,
        MepCreationTools.PlaceMepFamily,
        MepCreationTools.SetSystemClassification,
        MepAnalysisTools.ListMepSystems,
        MepAnalysisTools.AnalyzeMepNetwork,
        MepAnalysisTools.FindMepIssues,
        MepAnalysisTools.GetConnectors,
        MepAnalysisTools.GetPanelSchedule,
        CoordinationTools.ManageLinks,
        CoordinationTools.GetCoordinates,
        CoordinationTools.SetCoordinates,
        CoordinationTools.AssignWorksets,
    ];
}
