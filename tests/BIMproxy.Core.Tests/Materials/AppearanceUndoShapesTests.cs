// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Materials;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Materials;

public sealed class AppearanceUndoShapesTests
{
    [Fact]
    public void Texture_undo_without_a_previous_image_removes_the_connected_image()
    {
        UndoOperation op = AppearanceUndoShapes.Texture(5, "uid", null);

        op.Kind.Should().Be(UndoOperationKind.RestoreMaterial);
        op.ParameterKey.Should().Be("appearance.texture");
        op.IntValue.Should().Be(0);
        op.StringValue.Should().BeNull();
    }

    [Fact]
    public void Texture_undo_with_a_previous_image_restores_its_path()
    {
        UndoOperation op = AppearanceUndoShapes.Texture(5, "uid", "C:\\x\\a.png");

        op.IntValue.Should().Be(1);
        op.StringValue.Should().Be("C:\\x\\a.png");
    }

    [Fact]
    public void Texture_undo_with_an_empty_previous_path_still_restores_it()
    {
        AppearanceUndoShapes.Texture(5, "uid", string.Empty).IntValue.Should().Be(1);
    }

    [Fact]
    public void Colour_undo_keeps_the_exact_stored_doubles()
    {
        double[] rgba = [0.1234567890123, 0.5, 0.25, 1.0];

        UndoOperation op = AppearanceUndoShapes.Color(5, "uid", rgba);

        op.ParameterKey.Should().Be("appearance.color");
        op.PointA.Should().Equal(rgba);
    }

    [Fact]
    public void Bump_undo_is_a_texture_undo_under_its_own_key()
    {
        UndoOperation op = AppearanceUndoShapes.Bump(5, "uid", "a.png");

        op.ParameterKey.Should().Be("appearance.bump");
        op.IntValue.Should().Be(1);
        op.StringValue.Should().Be("a.png");
    }

    [Fact]
    public void Tint_undo_keeps_the_colour_and_the_switch()
    {
        double[] rgba = [0.2, 0.4, 0.6, 1.0];

        UndoOperation op = AppearanceUndoShapes.Tint(5, "uid", rgba, wasOn: true);

        op.ParameterKey.Should().Be("appearance.tint");
        op.IntValue.Should().Be(1);
        op.PointA.Should().Equal(rgba);
        AppearanceUndoShapes.Tint(5, "uid", rgba, wasOn: false).IntValue.Should().Be(0);
    }

    [Fact]
    public void Property_undo_carries_the_name_in_the_key()
    {
        AppearanceUndoShapes.Number(5, "uid", "generic_is_metal", 1).ParameterKey.Should().Be("appearance.prop:generic_is_metal");
        AppearanceUndoShapes.Number(5, "uid", "generic_is_metal", 1).DoubleValue.Should().Be(1);
        AppearanceUndoShapes.ColorProperty(5, "uid", "common_Tint_color", [0, 0, 0, 1]).PointA.Should().HaveCount(4);
    }
}
