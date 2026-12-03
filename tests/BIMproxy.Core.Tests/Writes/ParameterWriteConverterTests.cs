// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class ParameterWriteConverterTests
{
    [Fact]
    public void ValidateRequestEntries_rejects_empty_and_over_limit_and_invalid_entries()
    {
        Action empty = () => ParameterWriteConverter.ValidateRequestEntries(Array.Empty<ParameterChangeInput>());
        empty.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        var tooMany = new ParameterChangeInput[SetParametersTool.MaxChanges + 1];
        JsonElement text = ParseJson("\"ok\"");
        for (int i = 0; i < tooMany.Length; i++)
        {
            tooMany[i] = new ParameterChangeInput { Id = i + 1, Parameter = "Comments", Value = text };
        }

        Action overLimit = () => ParameterWriteConverter.ValidateRequestEntries(tooMany);
        overLimit.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action badId = () => ParameterWriteConverter.ValidateRequestEntries(
            [new ParameterChangeInput { Id = 0, Parameter = "Comments", Value = text }]);
        badId.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action emptyParam = () => ParameterWriteConverter.ValidateRequestEntries(
            [new ParameterChangeInput { Id = 10, Parameter = "   ", Value = text }]);
        emptyParam.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action undefinedValue = () => ParameterWriteConverter.ValidateRequestEntries(
            [new ParameterChangeInput { Id = 10, Parameter = "Comments", Value = default }]);
        undefinedValue.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action whitespaceUnit = () => ParameterWriteConverter.ValidateRequestEntries(
            [new ParameterChangeInput { Id = 10, Parameter = "WALL_USER_HEIGHT_PARAM", Value = ParseJson("3.2"), Unit = "  " }]);
        whitespaceUnit.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Convert_string_parameter_accepts_strings_and_rejects_other_types()
    {
        var target = new ParameterTargetDescriptor(42, "ALL_MODEL_INSTANCE_COMMENTS", ParameterStorageKind.Text, IsReadOnly: false);

        ConvertedParameterValue hello = ParameterWriteConverter.Convert(target, ParseJson("\"hello\""));
        hello.StorageKind.Should().Be(ParameterStorageKind.Text);
        hello.StringValue.Should().Be("hello");

        ConvertedParameterValue empty = ParameterWriteConverter.Convert(target, ParseJson("\"\""));
        empty.StringValue.Should().BeEmpty();

        foreach (string invalid in new[] { "123", "3.5", "true", "null", "{}", "[]" })
        {
            Action act = () => ParameterWriteConverter.Convert(target, ParseJson(invalid));
            BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
            ex.Code.Should().Be(ErrorCodes.InvalidArguments);
            ex.Hint.Should().Contain("string");
            ex.Details!["expectedType"].Value.Should().Be("string");
        }
    }

    [Fact]
    public void Convert_integer_parameter_accepts_int32_and_rejects_booleans_and_floats()
    {
        var target = new ParameterTargetDescriptor(42, "WALL_KEY_REF_PARAM", ParameterStorageKind.WholeNumber, IsReadOnly: false);

        ConvertedParameterValue positive = ParameterWriteConverter.Convert(target, ParseJson("3"));
        positive.StorageKind.Should().Be(ParameterStorageKind.WholeNumber);
        positive.IntValue.Should().Be(3);

        ConvertedParameterValue negative = ParameterWriteConverter.Convert(target, ParseJson("-2"));
        negative.IntValue.Should().Be(-2);

        foreach (string invalid in new[] { "true", "false", "3.5", "\"3\"", "9999999999999", "null" })
        {
            Action act = () => ParameterWriteConverter.Convert(target, ParseJson(invalid));
            BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
            ex.Code.Should().Be(ErrorCodes.InvalidArguments);
            ex.Hint.Should().Contain("integer");
            ex.Details!["expectedType"].Value.Should().Be("integer");
        }
    }

    [Fact]
    public void Convert_boolean_yes_no_parameter_maps_true_false_and_rejects_invalid_values()
    {
        var target = new ParameterTargetDescriptor(42, "WALL_ATTR_ROOM_BOUNDING", ParameterStorageKind.WholeNumber, IsReadOnly: false, IsBoolean: true);

        ParameterWriteConverter.Convert(target, ParseJson("true")).IntValue.Should().Be(1);
        ParameterWriteConverter.Convert(target, ParseJson("false")).IntValue.Should().Be(0);
        ParameterWriteConverter.Convert(target, ParseJson("1")).IntValue.Should().Be(1);
        ParameterWriteConverter.Convert(target, ParseJson("0")).IntValue.Should().Be(0);

        foreach (string invalid in new[] { "2", "-1", "0.5", "\"true\"", "null", "{}" })
        {
            Action act = () => ParameterWriteConverter.Convert(target, ParseJson(invalid));
            BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
            ex.Code.Should().Be(ErrorCodes.InvalidArguments);
            ex.Hint.Should().Contain("boolean");
            ex.Details!["expectedType"].Value.Should().Be("boolean");
        }
    }

    [Theory]
    [InlineData(ParameterSpecKind.Length, ParameterWriteConverter.DefaultLengthUnitId, "metres", "3.048", 10.0)]
    [InlineData(ParameterSpecKind.Length, ParameterWriteConverter.DefaultLengthUnitId, "metres", "3", 3.0 / 0.3048)]
    [InlineData(ParameterSpecKind.Area, ParameterWriteConverter.DefaultAreaUnitId, "square metres", "0.09290304", 1.0)]
    [InlineData(ParameterSpecKind.Volume, ParameterWriteConverter.DefaultVolumeUnitId, "cubic metres", "0.028316846592", 1.0)]
    [InlineData(ParameterSpecKind.Angle, ParameterWriteConverter.DefaultAngleUnitId, "degrees", "180", Math.PI)]
    [InlineData(ParameterSpecKind.Angle, ParameterWriteConverter.DefaultAngleUnitId, "degrees", "90", Math.PI / 2.0)]
    [InlineData(ParameterSpecKind.None, null, null, "4.25", 4.25)]
    public void Convert_double_parameter_converts_si_units_to_revit_internal_units(
        ParameterSpecKind specKind,
        string? expectedUnitId,
        string? expectedUnitLabel,
        string jsonValue,
        double expectedInternal)
    {
        var target = new ParameterTargetDescriptor(
            42,
            "TEST_DOUBLE",
            ParameterStorageKind.RealNumber,
            IsReadOnly: false,
            IsBoolean: false,
            SpecKind: specKind,
            ExpectedUnitId: expectedUnitId,
            ExpectedUnitLabel: expectedUnitLabel);

        ConvertedParameterValue result = ParameterWriteConverter.Convert(target, ParseJson(jsonValue));

        result.StorageKind.Should().Be(ParameterStorageKind.RealNumber);
        result.DoubleValue.Should().BeApproximately(expectedInternal, 1e-9);
    }

    [Fact]
    public void Convert_double_parameter_uses_custom_unit_adapter_and_reports_expected_unit_on_wrong_type()
    {
        var target = new ParameterTargetDescriptor(
            42,
            "WALL_USER_HEIGHT_PARAM",
            ParameterStorageKind.RealNumber,
            IsReadOnly: false,
            SpecKind: ParameterSpecKind.Length,
            ExpectedUnitId: ParameterWriteConverter.DefaultLengthUnitId,
            ExpectedUnitLabel: "metres");

        // Explicit adapter simulating Revit UnitUtils.ConvertToInternalUnits for millimetres.
        ConvertedParameterValue mm = ParameterWriteConverter.Convert(
            target,
            ParseJson("3048"),
            explicitUnit: "autodesk.unit.unit:millimeters-1.0.1",
            convertDoubleToInternal: v => v / 304.8);
        mm.DoubleValue.Should().BeApproximately(10.0, 1e-9);

        // Wrong type reports expected type AND expected unit in hint and details.
        Action wrongType = () => ParameterWriteConverter.Convert(target, ParseJson("\"3.5\""));
        BimproxyException ex = wrongType.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Hint.Should().Contain("metres").And.Contain(ParameterWriteConverter.DefaultLengthUnitId).And.Contain("number");
        ex.Details!["expectedType"].Value.Should().Be("double");
        ex.Details!["expectedUnit"].Value.Should().Be(ParameterWriteConverter.DefaultLengthUnitId);

        // Overflow after unit conversion is refused cleanly.
        Action overflow = () => ParameterWriteConverter.Convert(target, ParseJson("1e308"));
        overflow.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Convert_element_id_parameter_accepts_int64_minus_one_null_and_element_ref_object()
    {
        var target = new ParameterTargetDescriptor(42, "WALL_HEIGHT_TYPE", ParameterStorageKind.ElementId, IsReadOnly: false);

        ParameterWriteConverter.Convert(target, ParseJson("123456")).ElementIdValue.Should().Be(123456L);
        ParameterWriteConverter.Convert(target, ParseJson("-1")).ElementIdValue.Should().Be(-1L);
        ParameterWriteConverter.Convert(target, ParseJson("null")).ElementIdValue.Should().Be(-1L);
        ParameterWriteConverter.Convert(target, ParseJson("{\"id\":789}")).ElementIdValue.Should().Be(789L);
        ParameterWriteConverter.Convert(target, ParseJson("{\"id\":789,\"uniqueId\":\"u-1\"}")).ElementIdValue.Should().Be(789L);

        foreach (string invalid in new[] { "0", "-5", "1.5", "\"123\"", "true", "{}", "{\"id\":123,\"extra\":1}", "[]" })
        {
            Action act = () => ParameterWriteConverter.Convert(target, ParseJson(invalid));
            BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
            ex.Code.Should().Be(ErrorCodes.InvalidArguments);
            ex.Details!["expectedType"].Value.Should().Be("elementId");
        }
    }

    [Fact]
    public void Convert_refuses_read_only_none_storage_and_unit_on_non_measurable_parameters()
    {
        var readOnly = new ParameterTargetDescriptor(42, "HOST_AREA_COMPUTED", ParameterStorageKind.RealNumber, IsReadOnly: true);
        BimproxyException roEx = ((Action)(() => ParameterWriteConverter.Convert(readOnly, ParseJson("10.0"))))
            .Should().Throw<BimproxyException>().Which;
        roEx.Code.Should().Be(ErrorCodes.InvalidArguments);
        roEx.Details!["isReadOnly"].Value.Should().Be("true");

        var noneTarget = new ParameterTargetDescriptor(42, "UNKNOWN_PARAM", ParameterStorageKind.None, IsReadOnly: false);
        ((Action)(() => ParameterWriteConverter.Convert(noneTarget, ParseJson("1"))))
            .Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        var textTarget = new ParameterTargetDescriptor(42, "ALL_MODEL_INSTANCE_COMMENTS", ParameterStorageKind.Text, IsReadOnly: false);
        ((Action)(() => ParameterWriteConverter.Convert(textTarget, ParseJson("\"ok\""), explicitUnit: ParameterWriteConverter.DefaultLengthUnitId)))
            .Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        var unitlessDouble = new ParameterTargetDescriptor(42, "RATIO", ParameterStorageKind.RealNumber, IsReadOnly: false, SpecKind: ParameterSpecKind.None);
        ((Action)(() => ParameterWriteConverter.Convert(unitlessDouble, ParseJson("0.5"), explicitUnit: ParameterWriteConverter.DefaultLengthUnitId)))
            .Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void BuildPlanSummary_reflects_instance_and_type_counts()
    {
        ParameterWriteConverter.BuildPlanSummary(2, 2, 0, 0)
            .Should().Be("Set 2 parameter(s) on 2 element(s).");
        ParameterWriteConverter.BuildPlanSummary(1, 0, 1, 14)
            .Should().Be("Set 1 type parameter(s) on 1 type(s) (affecting 14 instance(s)).");
        ParameterWriteConverter.BuildPlanSummary(3, 2, 1, 14)
            .Should().Be("Set 3 parameter(s) on 2 element(s) and 1 type(s) (affecting 14 type instance(s)).");
    }

    [Fact]
    public void Alias_rehydration_rewrites_string_values_leaves_scalars_untouched_and_egress_never_leaks_canary()
    {
        var table = new AliasTable();
        string projectAlias = table.GetOrAdd("Canary Tower", Aliases.Project);
        var egress = new EgressFilter(PrivacyLevel.Protected, table);

        var request = new SetParametersRequest
        {
            IdempotencyKey = "REQ_999",
            Changes =
            [
                new ParameterChangeInput { Id = 101, Parameter = "ALL_MODEL_INSTANCE_COMMENTS", Value = ParseJson($"\"{projectAlias} - fire rating EI 60\"") },
                new ParameterChangeInput { Id = 101, Parameter = "WALL_USER_HEIGHT_PARAM", Value = ParseJson("3.5") },
                new ParameterChangeInput { Id = 101, Parameter = "WALL_ATTR_ROOM_BOUNDING", Value = ParseJson("true") },
                new ParameterChangeInput { Id = 101, Parameter = "WALL_HEIGHT_TYPE", Value = ParseJson("null") },
                new ParameterChangeInput { Id = 101, Parameter = "ALL_MODEL_MARK", Value = ParseJson("\"\\\\PROJECT_1 literal\"") },
            ],
        };

        SetParametersRequest rehydrated = AliasRehydrator.Rehydrate(
            request,
            ContractsJsonContext.Default.SetParametersRequest,
            egress);

        rehydrated.IdempotencyKey.Should().Be("REQ_999");
        rehydrated.Changes[0].Value.GetString().Should().Be("Canary Tower - fire rating EI 60");
        rehydrated.Changes[1].Value.GetDouble().Should().Be(3.5);
        rehydrated.Changes[2].Value.GetBoolean().Should().BeTrue();
        rehydrated.Changes[3].Value.ValueKind.Should().Be(JsonValueKind.Null);
        rehydrated.Changes[4].Value.GetString().Should().Be("PROJECT_1 literal");

        // Unknown alias in string value is rejected with unknown_alias.
        var badRequest = new SetParametersRequest
        {
            Changes =
            [
                new ParameterChangeInput { Id = 101, Parameter = "ALL_MODEL_INSTANCE_COMMENTS", Value = ParseJson("\"PROJECT_999\"") },
            ],
        };
        Action badAct = () => AliasRehydrator.Rehydrate(badRequest, ContractsJsonContext.Default.SetParametersRequest, egress);
        badAct.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.UnknownAlias);

        // Response envelope carrying the real text in ValueChange is anonymized by EgressFilter.
        var envelope = new ToolResponse<WriteResult<SetParametersResult>>(
            new WriteResult<SetParametersResult>(
                new SetParametersResult(1, 1, 0, 1, 0),
                DryRun: false,
                Summary: "Set 1 parameter(s) on 1 element(s).",
                Created: [],
                Modified: [new ElementRef(101, "uid-101")],
                Deleted: [],
                Changes:
                [
                    new ValueChange(
                        101,
                        "ALL_MODEL_INSTANCE_COMMENTS",
                        ParameterData.FromText(new ModelText(string.Empty, false, DataClass.FreeText)),
                        ParameterData.FromText(new ModelText("Canary Tower - fire rating EI 60", false, DataClass.FreeText))),
                ],
                TotalChanges: 1,
                Undo: UndoAvailability.ForCall("call-1")),
            new DocumentRef("doc-1", new ModelText("Canary Tower.rvt", false, DataClass.FilePath), true),
            "2",
            UnitsInfo.MetresProject,
            SetParametersTool.Descriptor.UntrustedFields,
            []);

        ToolCallResult response = egress.Success(envelope, ContractsJsonContext.Default.ToolResponseWriteResultSetParametersResult);
        response.Content[0].Text.Should().NotContain("Canary Tower");
        response.Content[0].Text.Should().Contain($"{projectAlias} - fire rating EI 60");
    }

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
