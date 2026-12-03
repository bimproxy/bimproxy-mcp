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
}
