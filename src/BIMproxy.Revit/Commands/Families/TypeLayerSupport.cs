// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Layers;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Families;

/// <summary>Reads and writes the layers of wall, floor, roof and ceiling types as a <see cref="LayerAssembly"/>.</summary>
internal static class TypeLayerSupport
{
    /// <summary>Reads the sweeps and reveals of a wall structure, sweeps first.</summary>
    public static List<AssemblySweep> ReadSweeps(CompoundStructure structure)
    {
        var sweeps = new List<AssemblySweep>();
        foreach (WallSweepType kind in new[] { WallSweepType.Sweep, WallSweepType.Reveal })
        {
            bool reveal = kind == WallSweepType.Reveal;
            foreach (WallSweepInfo info in structure.GetWallSweepsInfo(kind))
            {
                sweeps.Add(new AssemblySweep(
                    reveal,
                    info.WallSide == WallSide.Exterior,
                    RevitElements.ToInt64(info.ProfileId),
                    reveal ? -1 : RevitElements.ToInt64(info.MaterialId),
                    info.Distance,
                    info.DistanceMeasuredFrom == DistanceMeasuredFrom.Top,
                    info.WallOffset,
                    info.IsProfileFlipped,
                    info.CutsWall,
                    info.IsCutByInserts,
                    info.DefaultSetback,
                    info.WallSweepOrientation == WallSweepOrientation.Horizontal));
            }
        }

        return sweeps;
    }

    /// <summary>Replaces the sweeps and reveals of a wall type; Revit's own errors reach the caller as they are.</summary>
    public static void WriteSweeps(HostObjAttributes type, IReadOnlyList<AssemblySweep> sweeps)
    {
        CompoundStructure structure = type.GetCompoundStructure();
        AddSweeps(structure, sweeps);
        type.SetCompoundStructure(structure);
    }

    private static void AddSweeps(CompoundStructure structure, IReadOnlyList<AssemblySweep> sweeps)
    {
        structure.ClearWallSweeps(WallSweepType.Sweep);
        structure.ClearWallSweeps(WallSweepType.Reveal);
        int ids = 0;
        foreach (AssemblySweep sweep in sweeps)
        {
            var info = new WallSweepInfo(true, sweep.Reveal ? WallSweepType.Reveal : WallSweepType.Sweep)
            {
                Id = ids++,
                WallSide = sweep.Exterior ? WallSide.Exterior : WallSide.Interior,
                Distance = sweep.Distance,
                DistanceMeasuredFrom = sweep.FromTop ? DistanceMeasuredFrom.Top : DistanceMeasuredFrom.Base,
                WallOffset = sweep.Offset,
                IsProfileFlipped = sweep.Flipped,
                CutsWall = sweep.CutsWall,
                IsCutByInserts = sweep.CutByInserts,
                DefaultSetback = sweep.Setback,
                WallSweepOrientation = sweep.Horizontal ? WallSweepOrientation.Horizontal : WallSweepOrientation.Perpendicular,
            };
            if (sweep.ProfileId > 0)
            {
                info.ProfileId = new ElementId(sweep.ProfileId);
            }

            if (!sweep.Reveal && sweep.MaterialId > 0)
            {
                info.MaterialId = new ElementId(sweep.MaterialId);
            }

            structure.AddWallSweep(info);
        }
    }

    /// <summary>Gets a value indicating whether set_layers can rewrite the structure without losing anything.</summary>
    public static bool IsEditable(CompoundStructure structure) =>
        // IsVerticallyCompound is true even for a plain basic wall; one region per layer is what set_layers needs.
        structure.IsVerticallyHomogeneous();

    /// <summary>Reads the layers of a structure.</summary>
    public static LayerAssembly Read(CompoundStructure structure)
    {
        IList<CompoundStructureLayer> layers = structure.GetLayers();
        var read = new List<AssemblyLayer>(layers.Count);
        for (int i = 0; i < layers.Count; i++)
        {
            CompoundStructureLayer layer = layers[i];
            read.Add(new AssemblyLayer(
                FunctionName(layer.Function),
                layer.Width,
                RevitElements.ToInt64(layer.MaterialId),
                RevitElements.ToInt64(layer.DeckProfileId),
                EmbeddingOf(layer.DeckEmbeddingType),
                layer.LayerCapFlag,
                LayerPriorityCompatibility.Get(structure, i)));
        }

        return new LayerAssembly(
            read,
            structure.GetNumberOfShellLayers(ShellLayerType.Exterior),
            structure.GetNumberOfShellLayers(ShellLayerType.Interior),
            structure.VariableLayerIndex,
            structure.StructuralMaterialIndex,
            (int)structure.EndCap,
            (int)structure.OpeningWrapping);
    }

    /// <summary>
    /// Writes <paramref name="assembly"/> to the type after Revit's own check (<c>CompoundStructure.IsValid</c>); a structure
    /// Revit finds invalid is never set. Returns false when the structural layer could not be kept.
    /// </summary>
    public static bool Write(Document document, HostObjAttributes type, LayerAssembly assembly, string errorCode)
    {
        CompoundStructure structure = type.GetCompoundStructure();

        // SetLayers resets the structure: the sweeps and reveals are read first and put back after it.
        List<AssemblySweep> sweeps = type is WallType ? ReadSweeps(structure) : [];
        structure.SetLayers(assembly.Layers.Select(ToLayer).ToList());
        if (sweeps.Count > 0)
        {
            AddSweeps(structure, sweeps);
        }

        structure.SetNumberOfShellLayers(ShellLayerType.Exterior, assembly.ExteriorShell);
        structure.SetNumberOfShellLayers(ShellLayerType.Interior, assembly.InteriorShell);
        for (int i = 0; i < assembly.Layers.Count; i++)
        {
            if (!assembly.IsCore(i) && structure.ParticipatesInWrapping(i) != assembly.Layers[i].Wraps)
            {
                structure.SetParticipatesInWrapping(i, assembly.Layers[i].Wraps);
            }

            if (assembly.Layers[i].Priority is { } priority)
            {
                LayerPriorityCompatibility.Set(structure, i, priority);
            }
        }

        if (assembly.VariableLayer >= 0)
        {
            structure.VariableLayerIndex = assembly.VariableLayer;
        }

        bool structuralKept = true;
        if (assembly.StructuralLayer >= 0)
        {
            structuralKept = structure.CanLayerBeStructuralMaterial(assembly.StructuralLayer);
            if (structuralKept)
            {
                structure.StructuralMaterialIndex = assembly.StructuralLayer;
            }
        }

        if ((int)structure.EndCap != assembly.EndCap)
        {
            structure.EndCap = (EndCapCondition)assembly.EndCap;
        }

        if ((int)structure.OpeningWrapping != assembly.OpeningWrapping)
        {
            structure.OpeningWrapping = (OpeningWrappingCondition)assembly.OpeningWrapping;
        }

        Commit(document, type, structure, errorCode);
        return structuralKept;
    }

    /// <summary>Sets the structure on the type after Revit's own check; an invalid one is never set.</summary>
    public static void Commit(Document document, HostObjAttributes type, CompoundStructure structure, string errorCode)
    {
        if (!structure.IsValid(document, out IDictionary<int, CompoundStructureError> errors, out IDictionary<int, int> _))
        {
            string reasons = string.Join(
                "; ",
                errors.OrderBy(e => e.Key).Select(e => (e.Key < 0 ? "structure" : "layer " + e.Key.ToString(CultureInfo.InvariantCulture)) + ": " + e.Value));
            throw new BimproxyException(
                errorCode,
                "Revit refused the layers (" + reasons + ").",
                errorCode == ErrorCodes.UndoConflict
                    ? UndoConflictEvaluator.CtrlZHint
                    : "Membranes have no thickness, other layers at least the minimum; the core needs a layer and membranes stay next to it. Change the edits and retry.");
        }

        type.SetCompoundStructure(structure);
    }

    /// <summary>Describes the layers of a type for the AI.</summary>
    public static TypeLayers ToInfo(Document document, HostObjAttributes type, CompoundStructure structure, ModelTextFactory text)
    {
        LayerAssembly assembly = Read(structure);
        var layers = new List<TypeLayer>(assembly.Layers.Count);
        for (int i = 0; i < assembly.Layers.Count; i++)
        {
            AssemblyLayer layer = assembly.Layers[i];
            Material? material = layer.MaterialId > 0 ? document.GetElement(new ElementId(layer.MaterialId)) as Material : null;
            layers.Add(new TypeLayer(
                layer.Function,
                RevitUnits.ToRoundedMetres(layer.Width),
                material is null ? null : layer.MaterialId,
                material is null ? null : text.Create(material.Name, DataClass.Technical),
                assembly.IsCore(i) ? null : layer.Wraps,
                layer.DeckProfileId > 0 ? layer.DeckProfileId : null,
                DeckEmbeddings.NameOf(layer.DeckEmbedding)));
        }

        bool wall = type is WallType;
        bool regions = wall && TypeRegionSupport.HasRegions(structure);
        return new TypeLayers(
            layers,
            RevitUnits.ToRoundedMetres(structure.GetWidth()),
            assembly.CoreLast >= assembly.CoreFirst ? [assembly.CoreFirst, assembly.CoreLast] : [],
            assembly.VariableLayer >= 0 ? assembly.VariableLayer : null,
            assembly.StructuralLayer >= 0 ? assembly.StructuralLayer : null,
            wall ? EndCapName(structure.EndCap) : null,
            wall ? WrappingName(structure.OpeningWrapping) : null,
            IsEditable(structure),
            wall ? ReadSweeps(structure).Select(s => ToInfo(s)).ToList() : null,
            structure.IsVerticallyCompound ? Math.Max(0, structure.GetRegionIds().Count - structure.LayerCount) : 0,
            regions ? TypeRegionSupport.ReadRegions(structure) : null,
            regions ? TypeRegionSupport.ReadSegments(structure) : null,
            regions ? RevitUnits.ToRoundedMetres(structure.SampleHeight) : null);
    }

    private static TypeSweep ToInfo(AssemblySweep s) =>
        new(
            s.Reveal ? "reveal" : "sweep",
            s.Exterior ? "exterior" : "interior",
            s.ProfileId > 0 ? s.ProfileId : null,
            s.MaterialId > 0 ? s.MaterialId : null,
            RevitUnits.ToRoundedMetres(s.Distance),
            s.FromTop,
            RevitUnits.ToRoundedMetres(s.Offset),
            s.Flipped,
            s.CutsWall,
            s.CutByInserts,
            RevitUnits.ToRoundedMetres(s.Setback),
            s.Horizontal);

    /// <summary>Applies one inverse operation of kind <see cref="UndoOperationKind.RestoreLayers"/>.</summary>
    public static void Undo(Document document, Element element, UndoOperation op)
    {
        if (element is not HostObjAttributes type || op.StringValue is null || type.GetCompoundStructure() is null)
        {
            return;
        }

        try
        {
            if (SweepSet.IsEncoded(op.StringValue))
            {
                WriteSweeps(type, SweepSet.Decode(op.StringValue));
                return;
            }

            if (RegionSet.IsEncoded(op.StringValue))
            {
                CompoundStructure structure = type.GetCompoundStructure();
                TypeRegionSupport.Restore(structure, RegionSet.Decode(op.StringValue));
                Commit(document, type, structure, ErrorCodes.UndoConflict);
                return;
            }

            _ = Write(document, type, LayerAssembly.Decode(op.StringValue), ErrorCodes.UndoConflict);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Conflict(ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw Conflict(ex);
        }
    }

    private static BimproxyException Conflict(Exception ex) =>
        new(ErrorCodes.UndoConflict, "Revit refused to restore the previous layers of the type: " + RevitMessage.Of(ex), UndoConflictEvaluator.CtrlZHint, ex);

    private static CompoundStructureLayer ToLayer(AssemblyLayer layer)
    {
        MaterialFunctionAssignment function = ToFunction(layer.Function);
        var result = new CompoundStructureLayer(layer.Width, function, layer.MaterialId > 0 ? new ElementId(layer.MaterialId) : ElementId.InvalidElementId);
        if (function == MaterialFunctionAssignment.StructuralDeck)
        {
            result.DeckProfileId = layer.DeckProfileId > 0 ? new ElementId(layer.DeckProfileId) : ElementId.InvalidElementId;
            result.DeckEmbeddingType = ToEmbedding(layer.DeckEmbedding);
        }

        return result;
    }

    private static int EmbeddingOf(StructDeckEmbeddingType embedding) => embedding switch
    {
        StructDeckEmbeddingType.Standalone => DeckEmbeddings.Standalone,
        StructDeckEmbeddingType.MergeWithLayerAbove => DeckEmbeddings.MergeWithLayerAbove,
        _ => DeckEmbeddings.None,
    };

    private static StructDeckEmbeddingType ToEmbedding(int embedding) => embedding switch
    {
        DeckEmbeddings.Standalone => StructDeckEmbeddingType.Standalone,
        DeckEmbeddings.MergeWithLayerAbove => StructDeckEmbeddingType.MergeWithLayerAbove,
        _ => StructDeckEmbeddingType.Invalid,
    };

    private static string FunctionName(MaterialFunctionAssignment function) => function switch
    {
        MaterialFunctionAssignment.Structure => LayerFunctions.Structure,
        MaterialFunctionAssignment.Substrate => LayerFunctions.Substrate,
        MaterialFunctionAssignment.Insulation => LayerFunctions.Insulation,
        MaterialFunctionAssignment.Finish1 => LayerFunctions.Finish1,
        MaterialFunctionAssignment.Finish2 => LayerFunctions.Finish2,
        MaterialFunctionAssignment.Membrane => LayerFunctions.Membrane,
        MaterialFunctionAssignment.StructuralDeck => LayerFunctions.StructuralDeck,
        _ => LayerFunctions.None,
    };

    private static MaterialFunctionAssignment ToFunction(string function) => function switch
    {
        LayerFunctions.Structure => MaterialFunctionAssignment.Structure,
        LayerFunctions.Substrate => MaterialFunctionAssignment.Substrate,
        LayerFunctions.Insulation => MaterialFunctionAssignment.Insulation,
        LayerFunctions.Finish1 => MaterialFunctionAssignment.Finish1,
        LayerFunctions.Finish2 => MaterialFunctionAssignment.Finish2,
        LayerFunctions.Membrane => MaterialFunctionAssignment.Membrane,
        LayerFunctions.StructuralDeck => MaterialFunctionAssignment.StructuralDeck,
        _ => MaterialFunctionAssignment.None,
    };

    private static string EndCapName(EndCapCondition condition) => condition switch
    {
        EndCapCondition.Exterior => "exterior",
        EndCapCondition.Interior => "interior",
        EndCapCondition.NoEndCap => "no_end_cap",
        _ => "none",
    };

    private static string WrappingName(OpeningWrappingCondition condition) => condition switch
    {
        OpeningWrappingCondition.Exterior => "exterior",
        OpeningWrappingCondition.Interior => "interior",
        OpeningWrappingCondition.ExteriorAndInterior => "both",
        _ => "none",
    };
}
