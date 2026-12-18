// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Probes how Revit edits the sketch of a footprint roof (<c>roofSketchProbe</c>).</summary>
internal static class RoofSketchProbe
{
    // Revit's answer to the two ways of editing the sketch of a footprint roof: the sketch edit scope, and moving the model
    // curves of its profile by hand (the west edge goes 1.2 m further west, the neighbours follow). Nothing is kept.
    public static RoofSketchProbeResult Run(UIApplication app, RoofSketchProbeParams request)
    {
        Document document = app.ActiveUIDocument?.Document
            ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "No active document is open.");
        FootPrintRoof roof = new FilteredElementCollector(document).OfClass(typeof(FootPrintRoof)).Cast<FootPrintRoof>()
            .FirstOrDefault(r => string.IsNullOrEmpty(request.Mark)
                || string.Equals(r.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString(), request.Mark, StringComparison.Ordinal))
            ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "No footprint roof with that mark.");

        Sketch sketch = BIMproxy.Revit.Geometry.SketchReader.SketchOf(document, roof)
            ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The roof has no sketch.");
        bool supported;
        using (var scope = new SketchEditScope(document, "BIMproxy sketch probe"))
        {
            supported = scope.IsSketchEditingSupported(sketch.Id);
        }

        double west = double.MaxValue;
        var curves = new List<ModelCurve>();
        foreach (ModelCurve curve in roof.GetProfiles().get_Item(0))
        {
            curves.Add(curve);
            west = Math.Min(west, Math.Min(curve.GeometryCurve.GetEndPoint(0).X, curve.GeometryCurve.GetEndPoint(1).X));
        }

        double shift = UnitUtils.ConvertToInternalUnits(request.ShiftMetres, UnitTypeId.Meters);
        int moved = 0;
        string status;
        using (var transaction = new Transaction(document, "BIMproxy roof curve probe"))
        {
            _ = transaction.Start();
            FailureHandlingOptions options = transaction.GetFailureHandlingOptions()
                .SetFailuresPreprocessor(new RollBackOnErrorPreprocessor())
                .SetClearAfterRollback(true);
            transaction.SetFailureHandlingOptions(options);
            foreach (ModelCurve curve in curves)
            {
                Curve geometry = curve.GeometryCurve;
                XYZ start = geometry.GetEndPoint(0);
                XYZ end = geometry.GetEndPoint(1);
                XYZ newStart = Math.Abs(start.X - west) < 1e-6 ? new XYZ(start.X - shift, start.Y, start.Z) : start;
                XYZ newEnd = Math.Abs(end.X - west) < 1e-6 ? new XYZ(end.X - shift, end.Y, end.Z) : end;
                if (!newStart.IsAlmostEqualTo(start) || !newEnd.IsAlmostEqualTo(end))
                {
                    curve.SetGeometryCurve(Line.CreateBound(newStart, newEnd), true);
                    moved++;
                }
            }

            status = transaction.Commit().ToString();
        }

        double area = UnitUtils.ConvertFromInternalUnits(roof.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED).AsDouble(), UnitTypeId.SquareMeters);
        return new RoofSketchProbeResult(RevitElements.ToInt64(roof.Id), supported, moved, status, document.GetElement(roof.Id) is not null, area);
    }

    private sealed class RollBackOnErrorPreprocessor : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            foreach (FailureMessageAccessor message in failuresAccessor.GetFailureMessages())
            {
                if (message.GetSeverity() == FailureSeverity.Error)
                {
                    return FailureProcessingResult.ProceedWithRollBack;
                }
            }

            return FailureProcessingResult.Continue;
        }
    }
}

internal sealed record RoofSketchProbeParams(string? Mark, double ShiftMetres);

internal sealed record RoofSketchProbeResult(long RoofId, bool SketchEditSupported, int CurvesMoved, string DirectEditStatus, bool RoofStillExists, double AreaSquareMetres);
#endif
