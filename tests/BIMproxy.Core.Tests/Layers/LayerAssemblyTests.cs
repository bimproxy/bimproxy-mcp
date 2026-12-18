// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Layers;

namespace BIMproxy.Core.Tests.Layers;

public sealed class LayerAssemblyTests
{
    // Metres are written as feet times ten so the conversions stay exact and readable.
    private static readonly Func<double, double> ToFeet = m => m * 10;

    // finish1 | [substrate | structure] | finish2, structure gives the structural material, no variable layer.
    private static LayerAssembly Wall() => new(
        [
            Layer("finish1", 0.2, 11),
            Layer("substrate", 0.1, 12),
            Layer("structure", 2.0, 13),
            Layer("finish2", 0.1, 14),
        ],
        ExteriorShell: 1,
        InteriorShell: 1,
        VariableLayer: -1,
        StructuralLayer: 2,
        EndCap: 0,
        OpeningWrapping: 0);

    [Fact]
    public void Set_changes_thickness_function_and_material_of_one_layer()
    {
        LayerAssembly edited = Wall().Edit([new LayerEdit { Action = "set", Index = 1, Thickness = 0.05, Function = "insulation", MaterialId = 99 }], null, ToFeet);

        edited.Layers[1].Should().Be(new AssemblyLayer("insulation", 0.5, 99, -1, -1, true, null));
        edited.Layers[2].Should().Be(Wall().Layers[2]);
    }

    [Fact]
    public void Set_keeps_a_custom_priority_unless_the_function_changes()
    {
        LayerAssembly assembly = Wall() with { Layers = [Layer("finish1", 0.2, 11) with { Priority = 4 }, Layer("structure", 2.0, 13) with { Priority = 1 }] };

        LayerAssembly edited = assembly.Edit(
            [
                new LayerEdit { Action = "set", Index = 0, Thickness = 0.03 },
                new LayerEdit { Action = "set", Index = 1, Function = "substrate" },
            ],
            null,
            ToFeet);

        edited.Layers[0].Priority.Should().Be(4);
        edited.Layers[1].Priority.Should().BeNull("Revit gives the default priority of the new function");
    }

    [Fact]
    public void Insert_in_the_exterior_shell_grows_the_shell_and_shifts_the_indices()
    {
        LayerAssembly edited = Wall().Edit([new LayerEdit { Action = "insert", Index = 0, Thickness = 0.1, Function = "insulation" }], null, ToFeet);

        edited.Layers.Should().HaveCount(5);
        edited.Layers[0].Should().Be(new AssemblyLayer("insulation", 1.0, -1, -1, -1, true, null));
        edited.ExteriorShell.Should().Be(2);
        edited.InteriorShell.Should().Be(1);
        edited.StructuralLayer.Should().Be(3);
    }

    [Fact]
    public void A_layer_inserted_next_to_the_core_stays_outside_it_and_one_inside_joins_it()
    {
        LayerAssembly beforeCore = Wall().Edit([new LayerEdit { Action = "insert", Index = 1, Thickness = 0.1, Function = "insulation" }], null, ToFeet);
        LayerAssembly afterCore = Wall().Edit([new LayerEdit { Action = "insert", Index = 3, Thickness = 0.1, Function = "insulation" }], null, ToFeet);
        LayerAssembly insideCore = Wall().Edit([new LayerEdit { Action = "insert", Index = 2, Thickness = 0.1, Function = "structure" }], null, ToFeet);

        (beforeCore.ExteriorShell, beforeCore.InteriorShell, beforeCore.CoreFirst, beforeCore.CoreLast).Should().Be((2, 1, 2, 3));
        (afterCore.ExteriorShell, afterCore.InteriorShell, afterCore.CoreFirst, afterCore.CoreLast).Should().Be((1, 2, 1, 2));
        (insideCore.ExteriorShell, insideCore.InteriorShell, insideCore.CoreFirst, insideCore.CoreLast).Should().Be((1, 1, 1, 3));
    }

    [Fact]
    public void Insert_at_the_layer_count_appends_to_the_interior_shell()
    {
        LayerAssembly edited = Wall().Edit([new LayerEdit { Action = "insert", Index = 4, Thickness = 0.01, Function = "finish2", MaterialId = 7 }], null, ToFeet);

        edited.Layers[4].MaterialId.Should().Be(7);
        edited.InteriorShell.Should().Be(2);
        edited.ExteriorShell.Should().Be(1);
    }

    [Fact]
    public void Insert_needs_a_thickness_and_a_function()
    {
        Action act = () => Wall().Edit([new LayerEdit { Action = "insert", Index = 0, Function = "finish1" }], null, ToFeet);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Remove_shrinks_the_shell_and_clears_the_structural_layer_it_named()
    {
        LayerAssembly shell = Wall().Edit([new LayerEdit { Action = "remove", Index = 3 }], null, ToFeet);
        LayerAssembly structural = Wall().Edit([new LayerEdit { Action = "remove", Index = 2 }], null, ToFeet);

        shell.InteriorShell.Should().Be(0);
        shell.StructuralLayer.Should().Be(2);
        structural.StructuralLayer.Should().Be(-1);
        (structural.CoreFirst, structural.CoreLast).Should().Be((1, 1));
    }

    [Fact]
    public void Indices_count_after_the_previous_edits()
    {
        LayerAssembly edited = Wall().Edit(
            [
                new LayerEdit { Action = "remove", Index = 0 },
                new LayerEdit { Action = "set", Index = 0, MaterialId = -1 },
            ],
            null,
            ToFeet);

        edited.Layers[0].Function.Should().Be("substrate");
        edited.Layers[0].MaterialId.Should().Be(-1);
        edited.ExteriorShell.Should().Be(0);
    }

    [Fact]
    public void The_variable_layer_follows_inserts_and_removals()
    {
        LayerAssembly floor = Wall() with { VariableLayer = 2 };

        floor.Edit([new LayerEdit { Action = "insert", Index = 1, Thickness = 0.1, Function = "substrate" }], null, ToFeet).VariableLayer.Should().Be(3);
        floor.Edit([new LayerEdit { Action = "remove", Index = 0 }], null, ToFeet).VariableLayer.Should().Be(1);
        floor.Edit([new LayerEdit { Action = "remove", Index = 2 }], null, ToFeet).VariableLayer.Should().Be(-1);
    }

    [Fact]
    public void Core_layers_move_the_core_boundaries_after_the_edits()
    {
        LayerAssembly edited = Wall().Edit([new LayerEdit { Action = "insert", Index = 0, Thickness = 0.1, Function = "insulation" }], [2, 4], ToFeet);

        (edited.ExteriorShell, edited.InteriorShell).Should().Be((2, 0));
        edited.IsCore(1).Should().BeFalse();
        edited.IsCore(4).Should().BeTrue();
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(2, 1)]
    [InlineData(0, 4)]
    public void Invalid_core_layers_are_refused(int first, int last)
    {
        Action act = () => Wall().Edit(null, [first, last], ToFeet);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Theory]
    [InlineData("set", 4)]
    [InlineData("remove", -1)]
    [InlineData("insert", 5)]
    public void Out_of_range_indices_are_refused(string action, int index)
    {
        Action act = () => Wall().Edit([new LayerEdit { Action = action, Index = index, Thickness = 0.1, Function = "finish1" }], null, ToFeet);

        act.Should().Throw<BimproxyException>().WithMessage("*out of range*");
    }

    [Fact]
    public void Read_only_functions_negative_thickness_and_bad_material_ids_are_refused()
    {
        Action deck = () => Wall().Edit([new LayerEdit { Action = "set", Index = 0, Function = "structural_deck" }], null, ToFeet);
        Action negative = () => Wall().Edit([new LayerEdit { Action = "set", Index = 0, Thickness = -0.1 }], null, ToFeet);
        Action material = () => Wall().Edit([new LayerEdit { Action = "set", Index = 0, MaterialId = 0 }], null, ToFeet);

        deck.Should().Throw<BimproxyException>();
        negative.Should().Throw<BimproxyException>();
        material.Should().Throw<BimproxyException>();
    }

    [Fact]
    public void A_structural_deck_layer_takes_a_profile_and_an_embedding()
    {
        LayerAssembly edited = Wall().Edit(
            [
                new LayerEdit { Action = "set", Index = 2, Function = "structural_deck", DeckProfileId = 55, DeckEmbedding = "merge_with_layer_above" },
                new LayerEdit { Action = "insert", Index = 4, Thickness = 0.1, Function = "structural_deck", DeckProfileId = 56 },
            ],
            null,
            ToFeet);

        edited.Layers[2].Should().Be(Layer("structural_deck", 2.0, 13) with { DeckProfileId = 55, DeckEmbedding = DeckEmbeddings.MergeWithLayerAbove });
        edited.Layers[4].DeckEmbedding.Should().Be(DeckEmbeddings.Standalone);
    }

    [Fact]
    public void Leaving_the_deck_function_drops_the_profile_and_deck_values_elsewhere_are_refused()
    {
        LayerAssembly deck = Wall().Edit([new LayerEdit { Action = "set", Index = 2, Function = "structural_deck", DeckProfileId = 55 }], null, ToFeet);

        LayerAssembly back = deck.Edit([new LayerEdit { Action = "set", Index = 2, Function = "structure" }], null, ToFeet);

        back.Layers[2].DeckProfileId.Should().Be(-1);
        back.Layers[2].DeckEmbedding.Should().Be(DeckEmbeddings.None);
        FluentActions.Invoking(() => Wall().Edit([new LayerEdit { Action = "set", Index = 0, DeckProfileId = 5 }], null, ToFeet)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => deck.Edit([new LayerEdit { Action = "set", Index = 2, DeckEmbedding = "floating" }], null, ToFeet)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void A_set_without_values_an_empty_call_and_removing_the_last_layer_are_refused()
    {
        LayerAssembly single = Wall() with { Layers = [Layer("structure", 2.0, 13)], ExteriorShell = 0, InteriorShell = 0, StructuralLayer = 0 };

        FluentActions.Invoking(() => Wall().Edit([new LayerEdit { Action = "set", Index = 0 }], null, ToFeet)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => Wall().Edit([], null, ToFeet)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => single.Edit([new LayerEdit { Action = "remove", Index = 0 }], null, ToFeet)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Encode_and_decode_keep_every_value_exactly()
    {
        LayerAssembly assembly = Wall() with
        {
            Layers =
            [
                Layer("finish1", 0.065616797900262469, 11) with { Wraps = false, Priority = 5 },
                Layer("structural_deck", 0.5, 13) with { DeckProfileId = 4242, DeckEmbedding = 1 },
                Layer("membrane", 0, -1),
                Layer("finish2", 0.1, 14),
            ],
            VariableLayer = 1,
            EndCap = 2,
            OpeningWrapping = 3,
        };

        LayerAssembly decoded = LayerAssembly.Decode(assembly.Encode());

        decoded.Layers.Should().Equal(assembly.Layers);
        decoded.Should().BeEquivalentTo(assembly);
    }

    [Fact]
    public void A_corrupt_record_is_not_decoded()
    {
        FluentActions.Invoking(() => LayerAssembly.Decode("1;1;-1\n")).Should().Throw<FormatException>();
        FluentActions.Invoking(() => LayerAssembly.Decode("1;1;-1;2;0;0\nfinish1|0.1|11\n")).Should().Throw<FormatException>();
    }

    [Fact]
    public void Describe_marks_the_core_in_brackets()
    {
        Wall().Describe(f => f / 10).Should().Be("finish1 0.02 | [substrate 0.01] | [structure 0.2] | finish2 0.01");
    }

    private static AssemblyLayer Layer(string function, double width, long material) => new(function, width, material, -1, -1, true, null);
}
