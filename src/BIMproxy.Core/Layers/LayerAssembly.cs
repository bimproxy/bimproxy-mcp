// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Layers;

/// <summary>Layer functions as the contract names them.</summary>
public static class LayerFunctions
{
    /// <summary>Structure [1].</summary>
    public const string Structure = "structure";

    /// <summary>Substrate [2].</summary>
    public const string Substrate = "substrate";

    /// <summary>Thermal or air layer [3].</summary>
    public const string Insulation = "insulation";

    /// <summary>Finish 1 [4].</summary>
    public const string Finish1 = "finish1";

    /// <summary>Finish 2 [5].</summary>
    public const string Finish2 = "finish2";

    /// <summary>Membrane layer, of zero thickness.</summary>
    public const string Membrane = "membrane";

    /// <summary>Structural deck [1]: it needs a deck profile.</summary>
    public const string StructuralDeck = "structural_deck";

    /// <summary>No function, read only.</summary>
    public const string None = "none";
}

/// <summary>Deck embeddings as the assembly stores them: Revit's values are mapped by name, never cast.</summary>
public static class DeckEmbeddings
{
    /// <summary>No embedding: the layer is not a structural deck.</summary>
    public const int None = -1;

    /// <summary>Standalone deck.</summary>
    public const int Standalone = 0;

    /// <summary>Deck bound to the layer above.</summary>
    public const int MergeWithLayerAbove = 1;

    /// <summary>Gets the contract name of an embedding, or null for none.</summary>
    public static string? NameOf(int embedding) => embedding switch
    {
        Standalone => "standalone",
        MergeWithLayerAbove => "merge_with_layer_above",
        _ => null,
    };

    /// <summary>Gets the embedding of a contract name, or <see cref="None"/> when it is not one.</summary>
    public static int Parse(string? name) => name switch
    {
        "standalone" => Standalone,
        "merge_with_layer_above" => MergeWithLayerAbove,
        _ => None,
    };
}

/// <summary>
/// One layer of a compound structure: width in internal feet, ids -1 for none, the deck values as Revit stores them,
/// whether a shell layer wraps, and the priority when the Revit version exposes it.
/// </summary>
public sealed record AssemblyLayer(string Function, double Width, long MaterialId, long DeckProfileId, int DeckEmbedding, bool Wraps, int? Priority);

/// <summary>
/// The layers of a wall, floor, roof or ceiling type, with the number of shell layers on each side of the core, the
/// variable and structural layer indices (-1 for none) and the wrapping conditions as Revit stores them. Edited without
/// Revit, and written to the undo record to restore the type exactly.
/// </summary>
public sealed record LayerAssembly(
    IReadOnlyList<AssemblyLayer> Layers,
    int ExteriorShell,
    int InteriorShell,
    int VariableLayer,
    int StructuralLayer,
    int EndCap,
    int OpeningWrapping)
{
    /// <summary>Most layer edits per call.</summary>
    public const int MaxEdits = 50;

    private static readonly string[] Settable =
        [LayerFunctions.Structure, LayerFunctions.Substrate, LayerFunctions.Insulation, LayerFunctions.Finish1, LayerFunctions.Finish2, LayerFunctions.Membrane, LayerFunctions.StructuralDeck];

    /// <summary>Gets the index of the first core layer.</summary>
    public int CoreFirst => ExteriorShell;

    /// <summary>Gets the index of the last core layer (below <see cref="CoreFirst"/> when the core is empty).</summary>
    public int CoreLast => Layers.Count - 1 - InteriorShell;

    /// <summary>Gets a value indicating whether the layer at <paramref name="index"/> is in the core.</summary>
    public bool IsCore(int index) => index >= CoreFirst && index <= CoreLast;

    /// <summary>
    /// Applies the edits in order, then moves the core boundaries to <paramref name="coreLayers"/> when given. A layer
    /// inserted next to the core stays outside it ('coreLayers' moves it in); the shell counts and the variable and structural indices follow the
    /// layers they name.
    /// </summary>
    /// <param name="edits">Edits, indices counted after the previous edits</param>
    /// <param name="coreLayers">First and last core layer index after the edits, or null to keep the core</param>
    /// <param name="toFeet">Converts metres to internal feet</param>
    /// <returns>The edited assembly</returns>
    public LayerAssembly Edit(IReadOnlyList<LayerEdit>? edits, IReadOnlyList<int>? coreLayers, Func<double, double> toFeet)
    {
        if (toFeet is null)
        {
            throw new ArgumentNullException(nameof(toFeet));
        }

        if ((edits is null || edits.Count == 0) && coreLayers is null)
        {
            throw Invalid("set_layers needs 'layers' or 'coreLayers'.", "Pass the layer edits, or the new first and last core layer.");
        }

        if (edits is { Count: > MaxEdits })
        {
            throw Invalid("At most 50 layer edits per call.", "Split the edits into several calls.");
        }

        var layers = Layers.ToList();
        int exterior = ExteriorShell;
        int interior = InteriorShell;
        int variable = VariableLayer;
        int structural = StructuralLayer;
        foreach (LayerEdit edit in edits ?? [])
        {
            int count = layers.Count;
            switch (edit.Action)
            {
                case "set":
                    {
                        RequireIndex(edit.Index, count - 1);
                        if (edit.Thickness is null && edit.Function is null && edit.MaterialId is null && edit.DeckProfileId is null && edit.DeckEmbedding is null)
                        {
                            throw Invalid("A 'set' edit changes nothing.", "Give 'thickness', 'function', 'materialId', 'deckProfileId' or 'deckEmbedding'.");
                        }

                        AssemblyLayer layer = layers[edit.Index];
                        string function = edit.Function is null ? layer.Function : RequireFunction(edit.Function);
                        (long profile, int embedding) = Deck(edit, function, layer);
                        layers[edit.Index] = layer with
                        {
                            Function = function,
                            Width = edit.Thickness is { } thickness ? toFeet(RequireThickness(thickness)) : layer.Width,
                            MaterialId = edit.MaterialId is { } material ? RequireMaterial(material) : layer.MaterialId,
                            DeckProfileId = profile,
                            DeckEmbedding = embedding,

                            // A custom priority may not suit the new function: Revit gives the default one again.
                            Priority = function == layer.Function ? layer.Priority : null,
                        };
                        break;
                    }

                case "insert":
                    {
                        RequireIndex(edit.Index, count);
                        if (edit.Thickness is not { } thickness || edit.Function is null)
                        {
                            throw Invalid("An 'insert' edit needs 'thickness' and 'function'.", "Give the thickness in metres and the function of the new layer.");
                        }

                        string inserted = RequireFunction(edit.Function);
                        (long insertedProfile, int insertedEmbedding) = Deck(edit, inserted, null);
                        layers.Insert(edit.Index, new AssemblyLayer(inserted, toFeet(RequireThickness(thickness)), RequireMaterial(edit.MaterialId ?? -1), insertedProfile, insertedEmbedding, true, null));
                        if (edit.Index <= exterior)
                        {
                            exterior++;
                        }
                        else if (edit.Index >= count - interior)
                        {
                            interior++;
                        }

                        variable = variable >= edit.Index ? variable + 1 : variable;
                        structural = structural >= edit.Index ? structural + 1 : structural;
                        break;
                    }

                case "remove":
                    {
                        RequireIndex(edit.Index, count - 1);
                        if (count == 1)
                        {
                            throw Invalid("The last layer of a type cannot be removed.", "Keep at least one layer, or change it with 'set'.");
                        }

                        layers.RemoveAt(edit.Index);
                        if (edit.Index < exterior)
                        {
                            exterior--;
                        }
                        else if (edit.Index >= count - interior)
                        {
                            interior--;
                        }

                        variable = Shifted(variable, edit.Index);
                        structural = Shifted(structural, edit.Index);
                        break;
                    }

                default:
                    throw Invalid("Unknown layer action.", "Use 'set', 'insert' or 'remove'.");
            }
        }

        if (coreLayers is not null)
        {
            if (coreLayers.Count != 2 || coreLayers[0] < 0 || coreLayers[0] > coreLayers[1] || coreLayers[1] >= layers.Count)
            {
                throw Invalid(
                    string.Format(CultureInfo.InvariantCulture, "'coreLayers' must be two indices, first <= last, below the layer count ({0}).", layers.Count),
                    "Give the first and last core layer index, counted after the edits.");
            }

            exterior = coreLayers[0];
            interior = layers.Count - 1 - coreLayers[1];
        }

        return this with
        {
            Layers = layers,
            ExteriorShell = exterior,
            InteriorShell = interior,
            VariableLayer = variable,
            StructuralLayer = structural,
        };
    }

    /// <summary>Describes the layers in one short line, the core in brackets: <c>finish1 0.02 | [structure 0.2]</c>.</summary>
    /// <param name="toMetres">Converts internal feet to rounded metres</param>
    /// <returns>The description</returns>
    public string Describe(Func<double, double> toMetres)
    {
        if (toMetres is null)
        {
            throw new ArgumentNullException(nameof(toMetres));
        }

        var text = new StringBuilder();
        for (int i = 0; i < Layers.Count; i++)
        {
            if (i > 0)
            {
                _ = text.Append(" | ");
            }

            string layer = Layers[i].Function + " " + toMetres(Layers[i].Width).ToString("0.####", CultureInfo.InvariantCulture);
            _ = text.Append(IsCore(i) ? "[" + layer + "]" : layer);
        }

        return text.ToString();
    }

    /// <summary>Writes the assembly, the structure on the first line and one layer per line after it.</summary>
    public string Encode()
    {
        var text = new StringBuilder();
        _ = text.Append(Join(ExteriorShell, InteriorShell, VariableLayer, StructuralLayer, EndCap, OpeningWrapping)).Append('\n');
        foreach (AssemblyLayer layer in Layers)
        {
            _ = text.Append(layer.Function).Append('|')
                .Append(layer.Width.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                .Append(Join(layer.MaterialId, layer.DeckProfileId, layer.DeckEmbedding, layer.Wraps ? 1 : 0)).Append('|')
                .Append(layer.Priority is { } priority ? priority.ToString(CultureInfo.InvariantCulture) : string.Empty).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Reads an assembly written by <see cref="Encode"/>.</summary>
    public static LayerAssembly Decode(string text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        string[] lines = text.Split(['\n'], StringSplitOptions.RemoveEmptyEntries);
        long[] head = lines.Length > 0 ? Numbers(lines[0]) : [];
        if (head.Length != 6)
        {
            throw new FormatException("Invalid layer assembly header.");
        }

        var layers = new List<AssemblyLayer>(lines.Length - 1);
        foreach (string line in lines.Skip(1))
        {
            string[] f = line.Split('|');
            long[] values = f.Length == 4 ? Numbers(f[2]) : [];
            if (values.Length != 4)
            {
                throw new FormatException("Invalid layer assembly record: " + line);
            }

            layers.Add(new AssemblyLayer(
                f[0],
                double.Parse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture),
                values[0],
                values[1],
                (int)values[2],
                values[3] != 0,
                f[3].Length == 0 ? null : int.Parse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture)));
        }

        return new LayerAssembly(layers, (int)head[0], (int)head[1], (int)head[2], (int)head[3], (int)head[4], (int)head[5]);
    }

    private static int Shifted(int index, int removed) => index == removed ? -1 : (index > removed ? index - 1 : index);

    private static string Join(params long[] values) => string.Join(";", values.Select(v => v.ToString(CultureInfo.InvariantCulture)));

    private static long[] Numbers(string text) =>
        text.Split(';').Select(v => long.Parse(v, NumberStyles.Integer, CultureInfo.InvariantCulture)).ToArray();

    private static void RequireIndex(int index, int max)
    {
        if (index < 0 || index > max)
        {
            throw Invalid(
                string.Format(CultureInfo.InvariantCulture, "Layer index {0} is out of range (0 to {1}).", index, max),
                "Count layers from 0 at the exterior of a wall or the top of a floor, roof or ceiling, after the previous edits.");
        }
    }

    private static string RequireFunction(string function)
    {
        if (!Settable.Contains(function, StringComparer.Ordinal))
        {
            throw Invalid("Unknown or read-only layer function.", "Use structure, substrate, insulation, finish1, finish2, membrane or structural_deck.");
        }

        return function;
    }

    // The deck profile and embedding of a layer after an edit: both belong to structural deck layers only.
    private static (long Profile, int Embedding) Deck(LayerEdit edit, string function, AssemblyLayer? current)
    {
        bool deck = function == LayerFunctions.StructuralDeck;
        if (!deck)
        {
            if (edit.DeckProfileId is not null || edit.DeckEmbedding is not null)
            {
                throw Invalid("A deck profile or embedding belongs to a 'structural_deck' layer.", "Set 'function' to structural_deck, or leave the deck values out.");
            }

            return (-1, DeckEmbeddings.None);
        }

        long profile = edit.DeckProfileId ?? (current is { } layer && layer.DeckProfileId > 0 ? layer.DeckProfileId : -1);
        if (profile <= 0)
        {
            throw Invalid("A 'structural_deck' layer needs a 'deckProfileId'.", "Pass the id of a deck profile family symbol.");
        }

        if (edit.DeckEmbedding is not null && DeckEmbeddings.Parse(edit.DeckEmbedding) == DeckEmbeddings.None)
        {
            throw Invalid("Unknown deck embedding.", "Use 'standalone' or 'merge_with_layer_above'.");
        }

        int embedding = edit.DeckEmbedding is not null
            ? DeckEmbeddings.Parse(edit.DeckEmbedding)
            : current is { } existing && existing.DeckEmbedding != DeckEmbeddings.None ? existing.DeckEmbedding : DeckEmbeddings.Standalone;
        return (profile, embedding);
    }

    private static double RequireThickness(double thickness)
    {
        if (double.IsNaN(thickness) || double.IsInfinity(thickness) || thickness < 0 || thickness > 10)
        {
            throw Invalid("A layer thickness must be between 0 and 10 metres.", "Give the thickness in metres, for example 0.1 for 100 mm.");
        }

        return thickness;
    }

    private static long RequireMaterial(long materialId)
    {
        if (materialId == 0 || materialId < -1)
        {
            throw Invalid("'materialId' must be a material id or -1 for none.", "Use an id from list_materials.");
        }

        return materialId;
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
