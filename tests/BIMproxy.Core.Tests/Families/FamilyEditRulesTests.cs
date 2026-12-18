// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Families;

namespace BIMproxy.Core.Tests.Families;

public sealed class FamilyEditRulesTests
{
    [Theory]
    [InlineData("xy", 1, 2, 3, 1, 2, 3)]
    [InlineData("xz", 1, 2, 3, 1, 3, 2)]
    [InlineData("yz", 1, 2, 3, 3, 1, 2)]
    public void Plane_points_map_to_family_coordinates(string plane, double u, double v, double offset, double x, double y, double z)
    {
        FamilyPlanes.ToModel(plane, offset, u, v).Should().Be(new FamilyVector(x, y, z));
    }

    [Theory]
    [InlineData("xy")]
    [InlineData("xz")]
    [InlineData("yz")]
    public void The_normal_is_u_cross_v(string plane)
    {
        FamilyVector u = FamilyPlanes.UAxis(plane);
        FamilyVector v = FamilyPlanes.VAxis(plane);
        var cross = new FamilyVector((u.Y * v.Z) - (u.Z * v.Y), (u.Z * v.X) - (u.X * v.Z), (u.X * v.Y) - (u.Y * v.X));

        FamilyPlanes.Normal(plane).Should().Be(cross);
    }

    [Fact]
    public void An_omitted_plane_is_horizontal_and_an_unknown_one_is_refused()
    {
        FamilyPlanes.Normalize(null).Should().Be(FamilyPlanes.Xy);
        Action act = () => FamilyPlanes.Normalize("front");
        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void An_undo_step_survives_encoding()
    {
        var step = new FamilyUndoStep(FamilyUndoActions.Value, "Width", "Type \"A\"", null, FamilyValueKinds.Real, FamilyUndoStep.Format(0.5), Instance: true);

        FamilyUndoStep.Decode(step.Encode()).Should().Be(step);
    }

    [Fact]
    public void A_removed_parameter_survives_encoding_with_its_values_and_links()
    {
        var step = new FamilyUndoStep(
            FamilyUndoActions.RestoreParameter,
            "Depth",
            Instance: false,
            Formula: "Width / 2",
            Spec: "autodesk.spec.aec:length-2.0.0",
            Group: "autodesk.parameter.group:geometry-1.0.0",
            Values: [new FamilyStoredValue("Type A", FamilyValueKinds.Real, "1.5"), new FamilyStoredValue("Type B", FamilyValueKinds.None, null)],
            Links: [new FamilyStoredLink("abc-1", "EXTRUSION_END_PARAM"), new FamilyStoredLink("abc-2", null)]);

        FamilyUndoStep? decoded = FamilyUndoStep.Decode(step.Encode());

        decoded.Should().BeEquivalentTo(step);
        decoded!.Encode().Should().Be(step.Encode());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"p\":\"x\"}")]
    [InlineData("[1]")]
    public void Text_that_is_not_an_undo_step_reads_as_null(string? text)
    {
        FamilyUndoStep.Decode(text).Should().BeNull();
    }
}
