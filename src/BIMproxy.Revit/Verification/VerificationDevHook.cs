// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Content;
using BIMproxy.Core.Verification;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Verification;

/// <summary>
/// Debug-only test hook of the verification probes, reached through <c>bimproxy/dev/verification</c>.
/// <c>probe</c> runs <see cref="VerificationProbes"/> on the ids of a real write and times it; <c>unplacedRoom</c> makes a room without location; <c>checkMode</c> switches the write check on, off or to fail;
/// <c>observeGroup</c> answers the
/// questions of ADR 0031 "Not verified in Revit" inside a real transaction group. Never in a Release build.
/// </summary>
internal static class VerificationDevHook
{
    /// <summary>Runs one action on Revit's main thread (the caller is a RevitExecutor work item).</summary>
    /// <param name="app">Revit application.</param>
    /// <param name="parameters">Parameters: <c>action</c> and its arguments.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="lastWrite">The last write of the session (its captured failures).</param>
    /// <returns>The result as JSON.</returns>
    public static JsonElement Handle(UIApplication app, JsonElement parameters, ModelTextFactory text, LastWriteReport? lastWrite)
    {
        string action = parameters.TryGetProperty("action", out JsonElement a) ? a.GetString() ?? string.Empty : string.Empty;
        if (action == "checkMode")
        {
            return CheckMode(parameters);
        }

        Document document = app.ActiveUIDocument?.Document ?? throw new InvalidOperationException("No active document is open.");
        return action switch
        {
            "probe" => Probe(document, parameters, text, lastWrite),
            "observeGroup" => ObserveGroup(document, parameters, text),
            "unplacedRoom" => UnplacedRoom(document),
            _ => throw new InvalidOperationException("Unknown verification action: use probe, observeGroup, unplacedRoom or checkMode."),
        };
    }

    // Switches the write check of every write to on, off (timing without it) or fail (a probe that throws). Returns the previous mode.
    private static JsonElement CheckMode(JsonElement p)
    {
        WriteCheckTestMode previous = WriteCheckService.TestMode;
        string mode = p.TryGetProperty("mode", out JsonElement m) ? m.GetString() ?? string.Empty : string.Empty;
        WriteCheckService.TestMode = mode switch
        {
            "on" => WriteCheckTestMode.On,
            "off" => WriteCheckTestMode.Off,
            "fail" => WriteCheckTestMode.Fail,
            _ => throw new InvalidOperationException("Unknown check mode: use on, off or fail."),
        };
        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("previous", previous.ToString().ToLowerInvariant());
            w.WriteEndObject();
        });
    }

    private static JsonElement Probe(Document document, JsonElement p, ModelTextFactory text, LastWriteReport? lastWrite)
    {
        List<long> created = Ids(p, "createdIds");
        List<long> modified = Ids(p, "modifiedIds");
        int sampleSize = Int(p, "sampleSize") ?? ProbeLimits.SampleSize;
        int budgetMs = Int(p, "timeBudgetMs") ?? ProbeLimits.TimeBudgetMilliseconds;
        int repeat = Math.Max(1, Int(p, "repeat") ?? 1);
        bool useFailures = p.TryGetProperty("useLastWriteFailures", out JsonElement f) && f.ValueKind == JsonValueKind.True;
        IReadOnlyList<LastWriteFailure> failures = useFailures && lastWrite is not null ? lastWrite.Failures : [];

        var snapshot = new WriteChangeSnapshot(Refs(document, created), Refs(document, modified), [], [], 0);
        var probes = new VerificationProbes(text);
        var elapsed = new List<double>();
        VerificationFacts? facts = null;
        for (int i = 0; i < repeat; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            facts = probes.Read(document, snapshot, failures, ProbeDeadline.StartNew(TimeSpan.FromMilliseconds(budgetMs)), sampleSize);
            stopwatch.Stop();
            elapsed.Add(stopwatch.Elapsed.TotalMilliseconds);
        }

        return Write(w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("elapsedMs");
            w.WriteStartArray();
            foreach (double ms in elapsed)
            {
                w.WriteNumberValue(Math.Round(ms, 2));
            }

            w.WriteEndArray();
            w.WritePropertyName("facts");
            WriteFacts(w, facts!);
            WriteProblems(w, probes.LastProblems);
            w.WritePropertyName("phases");
            w.WriteStartArray();
            foreach (string phase in probes.LastPhases)
            {
                w.WriteStringValue(phase);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    /// <summary>
    /// Builds, inside one transaction group, a closed rectangle of four walls (first transaction) and a room in it (second
    /// transaction), then reads the joins and the room area while the group is still open, again after a third transaction
    /// that only regenerates, and (assimilate) after the group. The created elements are deleted at the end.
    /// </summary>
    private static JsonElement ObserveGroup(Document document, JsonElement p, ModelTextFactory text)
    {
        var level = document.GetElement(new ElementId(Int64(p, "levelId"))) as Level ?? throw new InvalidOperationException("levelId is not a level.");
        bool assimilate = p.TryGetProperty("finish", out JsonElement finish) && finish.GetString() == "assimilate";
        double x = Double(p, "x");
        double y = Double(p, "y");
        Transform toInternal = AnalysisSupport.ProjectToInternal(document);
        double z = level.Elevation;
        XYZ P(double px, double py)
        {
            XYZ q = AnalysisSupport.ToInternal(toInternal, (px, py, 0));
            return new XYZ(q.X, q.Y, z);
        }

        XYZ[] corners = [P(x, y), P(x + 6, y), P(x + 6, y + 4), P(x, y + 4)];
        var walls = new List<ElementId>();
        ElementId roomId = ElementId.InvalidElementId;
        var readings = new List<(string Stage, Reading Value)>();
        var probes = new VerificationProbes(text);
        VerificationFacts? groupFacts = null;
        using (var group = new TransactionGroup(document, "BIMproxy dev verification observation"))
        {
            _ = group.Start();
            Run(document, "BIMproxy dev walls", () =>
            {
                ElementId typeId = document.GetDefaultElementTypeId(ElementTypeGroup.WallType);
                for (int i = 0; i < 4; i++)
                {
                    Wall wall = Wall.Create(document, Line.CreateBound(corners[i], corners[(i + 1) % 4]), typeId, level.Id, AnalysisSupport.Feet(3.0), 0, false, false);
                    walls.Add(wall.Id);
                }
            });
            Run(document, "BIMproxy dev room", () =>
            {
                XYZ centre = (corners[0] + corners[2]) / 2;
                roomId = document.Create.NewRoom(level, new UV(centre.X, centre.Y)).Id;
            });

            readings.Add(("inGroupAfterCommit", Read(document, walls, roomId)));
            var created = walls.Append(roomId).Select(id => new ElementRef(RevitElements.ToInt64(id), string.Empty)).ToList();
            groupFacts = probes.Read(document, new WriteChangeSnapshot(created, [], [], [], 0), [], ProbeDeadline.StartNew(TimeSpan.FromSeconds(10)));
            Run(document, "BIMproxy dev regenerate", document.Regenerate);
            readings.Add(("inGroupAfterRegenerate", Read(document, walls, roomId)));
            if (assimilate)
            {
                _ = group.Assimilate();
            }
            else
            {
                _ = group.RollBack();
            }
        }

        if (assimilate)
        {
            readings.Add(("afterAssimilate", Read(document, walls, roomId)));
            Run(document, "BIMproxy dev cleanup", () => document.Delete(walls.Append(roomId).ToList()));
        }

        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("finish", assimilate ? "assimilate" : "rollBack");
            w.WritePropertyName("readings");
            w.WriteStartArray();
            foreach ((string stage, Reading r) in readings)
            {
                w.WriteStartObject();
                w.WriteString("stage", stage);
                w.WriteNumber("joinedEnds", r.JoinedEnds);
                w.WriteNumber("roomAreaSquareMetres", Math.Round(r.RoomArea, 4));
                w.WriteBoolean("roomPlaced", r.RoomPlaced);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WritePropertyName("probeFactsInGroup");
            WriteFacts(w, groupFacts!);
            WriteProblems(w, probes.LastProblems);
            w.WriteEndObject();
        });
    }

    /// <summary>Creates a room without location in the last phase (no BIMproxy write tool creates one); the test deletes it.</summary>
    private static JsonElement UnplacedRoom(Document document)
    {
        ElementId id = ElementId.InvalidElementId;

        // Document.Phases, Creation.Document.NewRoom(Phase): a room that is not placed.
        Run(document, "BIMproxy dev unplaced room", () => id = document.Create.NewRoom(document.Phases.Cast<Phase>().Last()).Id);
        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("id", RevitElements.ToInt64(id));
            w.WriteEndObject();
        });
    }

    private static Reading Read(Document document, List<ElementId> walls, ElementId roomId)
    {
        int joined = 0;
        foreach (ElementId id in walls)
        {
            if (document.GetElement(id) is Wall { Location: LocationCurve location } wall)
            {
                for (int end = 0; end < 2; end++)
                {
                    using ElementArray atJoin = location.get_ElementsAtJoin(end);
                    joined += atJoin.Cast<Element>().Any(e => e is not null && e.Id != wall.Id) ? 1 : 0;
                }
            }
        }

        var room = document.GetElement(roomId) as Room;
        double metresPerFoot = AnalysisSupport.Feet(1.0) > 0 ? 1 / AnalysisSupport.Feet(1.0) : 0;
        return new Reading(joined, room is null ? 0 : room.Area * metresPerFoot * metresPerFoot, room?.Location is not null);
    }

    private static void Run(Document document, string name, Action body)
    {
        using var transaction = new Transaction(document, name);
        _ = transaction.Start();
        FailureHandlingOptions options = transaction.GetFailureHandlingOptions();
        options.SetFailuresPreprocessor(new DeleteWarnings());
        transaction.SetFailureHandlingOptions(options);
        body();
        _ = transaction.Commit();
    }

    private static List<ElementRef> Refs(Document document, List<long> ids) =>
        ids.Select(id => new ElementRef(id, document.GetElement(new ElementId(id))?.UniqueId ?? string.Empty)).ToList();

    private static List<long> Ids(JsonElement p, string name) =>
        p.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(e => e.GetInt64()).ToList() : [];

    private static int? Int(JsonElement p, string name) =>
        p.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static long Int64(JsonElement p, string name) =>
        p.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private static double Double(JsonElement p, string name) =>
        p.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static JsonElement Write(Action<Utf8JsonWriter> body)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            body(writer);
        }

        using JsonDocument doc = JsonDocument.Parse(stream.ToArray());
        return doc.RootElement.Clone();
    }

    // Warning texts are model text: the hook returns only that a text is there, never the text.
    private static void WriteFacts(Utf8JsonWriter w, VerificationFacts facts)
    {
        w.WriteStartObject();
        w.WriteNumber("examinedCount", facts.ExaminedCount);
        WriteWalls(w, "touchedWalls", facts.TouchedWalls);
        WriteWalls(w, "neighbourWalls", facts.NeighbourWalls);
        WriteList(w, "grids", facts.Grids, (g) =>
        {
            w.WriteNumber("id", g.Id);
            w.WriteNumber("dirX", g.DirX);
            w.WriteNumber("dirY", g.DirY);
        });
        WriteList(w, "touchedRooms", facts.TouchedRooms, (r) =>
        {
            w.WriteNumber("id", r.Id);
            w.WriteBoolean("isPlaced", r.IsPlaced);
            w.WriteNumber("area", r.Area);
        });
        WriteList(w, "touchedHosted", facts.TouchedHosted, (h) =>
        {
            w.WriteNumber("id", h.Id);
            w.WriteBoolean("hasHost", h.HasHost);
        });
        WriteList(w, "touchedLevelBased", facts.TouchedLevelBased, (l) =>
        {
            w.WriteNumber("id", l.Id);
            w.WriteBoolean("hasLevel", l.HasLevel);
        });
        WriteCandidates(w, "touchedDuplicateCandidates", facts.TouchedDuplicateCandidates);
        WriteCandidates(w, "neighbourDuplicateCandidates", facts.NeighbourDuplicateCandidates);
        IReadOnlyList<IReadOnlyList<long>> groups = RelationshipRules.FindDuplicateGroups(
            facts.TouchedDuplicateCandidates.Concat(facts.NeighbourDuplicateCandidates).GroupBy(c => c.Id).Select(g => g.First()).OrderBy(c => c.Id).ToList(),
            BIMproxy.Contracts.Tools.Analysis.RelationshipLimits.DefaultDuplicateToleranceMetres,
            RelationshipRules.DefaultMaxComparisons,
            System.Threading.CancellationToken.None,
            out _);
        w.WritePropertyName("duplicateGroups");
        w.WriteStartArray();
        foreach (IReadOnlyList<long> group in groups)
        {
            w.WriteStartArray();
            foreach (long id in group)
            {
                w.WriteNumberValue(id);
            }

            w.WriteEndArray();
        }

        w.WriteEndArray();
        WriteList(w, "warnings", facts.Warnings, (x) =>
        {
            w.WriteString("severity", x.Severity);
            w.WritePropertyName("elementIds");
            w.WriteStartArray();
            foreach (long id in x.ElementIds)
            {
                w.WriteNumberValue(id);
            }

            w.WriteEndArray();
            w.WriteBoolean("hasText", x.Text.Value.Length > 0);
            w.WriteString("textClass", x.Text.Class.ToString());
        });
        WriteList(w, "samples", facts.Samples, (s) =>
        {
            w.WriteString("reason", s.Reason);
            w.WriteString("code", s.Code);
            w.WriteNumber("examined", s.Examined);
            w.WriteNumber("total", s.Total);
        });
        w.WriteEndObject();
    }

    private static void WriteProblems(Utf8JsonWriter w, IReadOnlyList<string> problems)
    {
        w.WritePropertyName("problems");
        w.WriteStartArray();
        foreach (string problem in problems)
        {
            w.WriteStringValue(problem);
        }

        w.WriteEndArray();
    }

    private static void WriteWalls(Utf8JsonWriter w, string name, IReadOnlyList<WallFact> walls) =>
        WriteList(w, name, walls, (x) =>
        {
            w.WriteNumber("id", x.Id);
            w.WriteNumber("typeId", x.TypeId);
            w.WriteNumber("levelId", x.LevelId);
            w.WriteNumber("startX", x.StartX);
            w.WriteNumber("startY", x.StartY);
            w.WriteNumber("endX", x.EndX);
            w.WriteNumber("endY", x.EndY);
            w.WriteNumber("baseElevation", x.BaseElevation);
            w.WriteNumber("topElevation", x.TopElevation);
            w.WriteNumber("thickness", x.Thickness);
            w.WriteBoolean("isStraight", x.IsStraight);
            w.WriteBoolean("joinedAtStart", x.JoinedAtStart);
            w.WriteBoolean("joinedAtEnd", x.JoinedAtEnd);
        });

    private static void WriteCandidates(Utf8JsonWriter w, string name, IReadOnlyList<DuplicateCandidate> candidates) =>
        WriteList(w, name, candidates, (c) =>
        {
            w.WriteNumber("id", c.Id);
            w.WriteNumber("categoryId", c.CategoryId);
            w.WriteNumber("typeId", c.TypeId);
            w.WriteBoolean("isCurve", c.IsCurve);
            w.WriteNumber("x1", c.X1);
            w.WriteNumber("y1", c.Y1);
            w.WriteNumber("z1", c.Z1);
        });

    private static void WriteList<T>(Utf8JsonWriter w, string name, IReadOnlyList<T> items, Action<T> body)
    {
        w.WritePropertyName(name);
        w.WriteStartArray();
        foreach (T item in items)
        {
            w.WriteStartObject();
            body(item);
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }

    private readonly record struct Reading(int JoinedEnds, double RoomArea, bool RoomPlaced);

    private sealed class DeleteWarnings : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            failuresAccessor.DeleteAllWarnings();
            return FailureProcessingResult.Continue;
        }
    }
}
#endif
