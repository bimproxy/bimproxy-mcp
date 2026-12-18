// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Dev;

/// <summary>
/// Generates <c>BIMproxy-Test-MEP.rvt</c>: one level <c>M L00</c> at 0 m; three closed bays (x 0 to 12 m, y 20 to 26 m) with an MEP
/// space each; a space-based zone type (Revit 2026 and later); an electrical panel on a distribution system and two lighting fixtures
/// or electrical fixtures in the bays. What could be made is written to the notes and the facts files.
/// </summary>
internal static class MepTestModel
{
    /// <summary>Name of the only level of the model.</summary>
    public const string LevelName = "M L00";

    private const int MaxFamilyAttempts = 40;

    private static readonly string[] AirTerminalTokens = ["diffus", "grille", "soufflage", "aération", "aeration", "air terminal", "supply", "terminal"];
    private static readonly string[] PlumbingTokens = ["sanitair", "sanitary", "plumbing", "lavabo", "sink", "toilet", "wc", "basin"];
    private static readonly string[] PanelTokens = ["triphas", "three phase", "3 phase", "panelboard", "panneau", "tableau", "switchboard", "armoire"];
    private static readonly string[] LightingTokens = ["luminaire", "light", "eclairage", "éclairage", "plafonnier", "downlight"];
    private static readonly string[] ReceptacleTokens = ["receptacle", "prise", "outlet", "socket"];

    // The bays of the spaces: south-west corner, size of one bay and number of bays, in metres.
    private const double BayX = 0;
    private const double BayY = 20;
    private const double BayWidth = 4;
    private const double BayDepth = 6;
    private const int BayCount = 3;

    /// <summary>Creates the model and its notes file.</summary>
    public static string Create(Application app, string defaultTemplate, string outputDirectory)
    {
        var notes = new List<string>();
        string? mepTemplate = FindMepTemplate(defaultTemplate);
        string template = mepTemplate ?? defaultTemplate;
        notes.Add(mepTemplate is null
            ? "No systems or mechanical template found next to the default template: the default template was used (no MEP types)."
            : "Template: " + Path.GetFileName(mepTemplate));

        string path = Path.Combine(outputDirectory, "BIMproxy-Test-MEP.rvt");
        var facts = new MepFacts();
        Document document = app.NewProjectDocument(template);
        try
        {
            // Read outside any transaction: opening a family to read its part type is not allowed while the project is being changed.
            PanelChoice panelChoice = MatchPanelVoltage(app, document, FindPanelboard(app, document, notes), notes);
            (FamilyInstance? Panel, FamilyInstance? Device) electrical = (null, null);
            bool generated = Run(document, "BIMproxy: generate MEP test model", notes, () =>
            {
                Level level = ConfigureLevel(document);
                Report(document, notes);
                if (HasSymbols(document, BuiltInCategory.OST_DuctTerminal) || LoadFamilies(app, document, BuiltInCategory.OST_DuctTerminal, AirTerminalTokens, notes))
                {
                    Place(document, level, BuiltInCategory.OST_DuctTerminal, [(2.0, 2.0), (4.0, 2.0)], 2.7, notes);
                }
                else
                {
                    notes.Add("No air terminal family could be loaded: tests that place air terminals skip.");
                }

                if (HasSymbols(document, BuiltInCategory.OST_PlumbingFixtures) || LoadFamilies(app, document, BuiltInCategory.OST_PlumbingFixtures, PlumbingTokens, notes))
                {
                    Place(document, level, BuiltInCategory.OST_PlumbingFixtures, [(2.0, 6.0), (4.0, 6.0)], 0.0, notes);
                }
                else
                {
                    notes.Add("No plumbing fixture family could be loaded: tests that place plumbing fixtures skip.");
                }

                (List<Wall> walls, int spaces) = CreateBays(document, level, notes);
                facts.Spaces = spaces;
                facts.ZoneType = ZoneCompatibility.ZoneTypes(document).Count > 0 || ZoneCompatibility.EnsureZoneType(document, "BIMproxy zone");
                notes.Add(ZoneCompatibility.HasZoneTypes ? "Space-based zone type: " + (facts.ZoneType ? "present" : "missing") : "Zones have no type before Revit 2026.");
                electrical = CreateElectrical(app, document, level, walls, panelChoice, facts, notes);
                facts.WireTypes = new FilteredElementCollector(document).OfClass(typeof(WireType)).GetElementCount();
                notes.Add("wire type: " + facts.WireTypes.ToString(CultureInfo.InvariantCulture));
            });

            if (!generated)
            {
                facts = new MepFacts();
            }

            if (generated && electrical.Panel is { IsValidObject: true } panel)
            {
                facts.DistributionSystem = AssignDistributionSystem(document, panel, electrical.Device, notes);
            }

            document.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
        }
        finally
        {
            document.Close(false);
        }

        File.WriteAllLines(Path.Combine(outputDirectory, "BIMproxy-Test-MEP.notes.txt"), notes);
        WriteFacts(Path.Combine(outputDirectory, "BIMproxy-Test-MEP.facts.json"), facts);
        return path;
    }

    /// <summary>Walls around <see cref="BayCount"/> bays and one MEP space in each.</summary>
    private static (List<Wall> Walls, int Spaces) CreateBays(Document document, Level level, List<string> notes)
    {
        WallType? type = new FilteredElementCollector(document).OfClass(typeof(WallType)).Cast<WallType>()
            .Where(t => t.Kind == WallKind.Basic)
            .OrderBy(t => RevitElements.ToInt64(t.Id))
            .FirstOrDefault();
        if (type is null)
        {
            notes.Add("No basic wall type: no bays and no spaces (zone tests fail on this model).");
            return ([], 0);
        }

        double height = Feet(3);
        var walls = new List<Wall>();
        void Add(double x0, double y0, double x1, double y1) =>
            walls.Add(Wall.Create(document, Line.CreateBound(Point(x0, y0, 0), Point(x1, y1, 0)), type.Id, level.Id, height, 0, false, false));

        double right = BayX + (BayWidth * BayCount);
        Add(BayX, BayY, right, BayY);
        Add(right, BayY, right, BayY + BayDepth);
        Add(right, BayY + BayDepth, BayX, BayY + BayDepth);
        Add(BayX, BayY + BayDepth, BayX, BayY);
        for (int i = 1; i < BayCount; i++)
        {
            double x = BayX + (BayWidth * i);
            Add(x, BayY, x, BayY + BayDepth);
        }

        document.Regenerate();
        int spaces = 0;
        for (int i = 0; i < BayCount; i++)
        {
            Space space = document.Create.NewSpace(level, new UV(Feet(BayX + (BayWidth * (i + 0.5))), Feet(BayY + (BayDepth / 2))));
            space.Name = "Bay " + (i + 1).ToString(CultureInfo.InvariantCulture);
            spaces++;
        }

        notes.Add("Spaces: " + spaces.ToString(CultureInfo.InvariantCulture) + " in closed bays (x 0 to 12 m, y 20 to 26 m).");
        return (walls, spaces);
    }

    /// <summary>
    /// Runs one transaction of the generator. Errors roll it back and warnings are dismissed without a dialog, so an unattended run
    /// never stops on a modal message; Revit's messages go to the notes.
    /// </summary>
    private static bool Run(Document document, string name, List<string> notes, Action body)
    {
        var failures = new List<string>();
        using var transaction = new Transaction(document, name);
        _ = transaction.Start();
        transaction.SetFailureHandlingOptions(transaction.GetFailureHandlingOptions()
            .SetFailuresPreprocessor(new LoggingRollBack(failures))
            .SetClearAfterRollback(true));
        body();
        TransactionStatus status = transaction.Commit();
        if (status != TransactionStatus.Committed)
        {
            notes.Add("'" + name + "' was rolled back (" + status + "): " + (failures.Count == 0 ? "no message" : string.Join(" | ", failures)));
            return false;
        }

        foreach (string warning in failures)
        {
            notes.Add("Warning dismissed in '" + name + "': " + warning);
        }

        return true;
    }

    /// <summary>A panel and two powered fixtures, from the template or the Revit libraries.</summary>
    private static (FamilyInstance? Panel, FamilyInstance? Device) CreateElectrical(Application app, Document document, Level level, List<Wall> walls, PanelChoice panelChoice, MepFacts facts, List<string> notes)
    {
        // The panel against the south wall of the last bay, the fixtures in the first two bays.
        Wall? south = walls.FirstOrDefault();
        FamilyInstance? panel = PlacePanel(document, level, south, panelChoice, notes);
        if (panel is null)
        {
            notes.Add("No panelboard could be placed: circuit and panel schedule tests fail on this model.");
            return (null, null);
        }

        facts.Panels = 1;
        BuiltInCategory deviceCategory = BuiltInCategory.OST_LightingFixtures;
        if (!HasSymbols(document, deviceCategory, Placeable) && !LoadFamilies(app, document, deviceCategory, LightingTokens, notes, Placeable))
        {
            deviceCategory = BuiltInCategory.OST_ElectricalFixtures;
            if (!HasSymbols(document, deviceCategory, Placeable) && !LoadFamilies(app, document, deviceCategory, ReceptacleTokens, notes, Placeable))
            {
                notes.Add("No lighting or electrical fixture family could be loaded: circuit tests fail on this model.");
                return (panel, null);
            }
        }

        var devices = new List<FamilyInstance>();
        FamilySymbol? device = Symbols(document, deviceCategory).FirstOrDefault();
        for (int i = 0; device is not null && i < 2; i++)
        {
            if (PlaceSymbol(document, level, device, south, BayX + (BayWidth * (i + 0.5)), BayY + 0.5, 1.2) is { } placed)
            {
                devices.Add(placed);
            }
        }

        facts.Devices = devices.Count;
        facts.DeviceCategory = deviceCategory.ToString();
        notes.Add("Electrical: 1 panel, " + facts.Devices.ToString(CultureInfo.InvariantCulture) + " " + deviceCategory + ".");
        return (panel, devices.FirstOrDefault());
    }

    private static bool Placeable(Family family) =>
        family.FamilyPlacementType is FamilyPlacementType.OneLevelBased or FamilyPlacementType.WorkPlaneBased;

    private static List<FamilySymbol> Symbols(Document document, BuiltInCategory category) =>
        new FilteredElementCollector(document).OfClass(typeof(FamilySymbol)).OfCategory(category).Cast<FamilySymbol>()
            .Where(s => Placeable(s.Family))
            .OrderBy(s => s.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBased ? 0 : 1)
            .ThenBy(s => RevitElements.ToInt64(s.Id))
            .ToList();

    private static bool HasDistributionSystem(FamilyInstance instance) =>
        instance.get_Parameter(BuiltInParameter.RBS_FAMILY_CONTENT_DISTRIBUTION_SYSTEM) is { IsReadOnly: false };

    private static bool IsPanelboard(Family family) =>
        family.FamilyCategory?.BuiltInCategory == BuiltInCategory.OST_ElectricalEquipment
        && Placeable(family)
        && family.get_Parameter(BuiltInParameter.FAMILY_CONTENT_PART_TYPE)?.AsInteger() == (int)PartType.PanelBoard;

    /// <summary>Gets the pole count of the electrical connector of a family document (1 when it has none or does not say).</summary>
    private static int FamilyPoles(Document family)
    {
        foreach (ConnectorElement connector in new FilteredElementCollector(family).OfClass(typeof(ConnectorElement)).Cast<ConnectorElement>())
        {
            if (connector.Domain == Domain.DomainElectrical && connector.get_Parameter(BuiltInParameter.RBS_ELEC_NUMBER_OF_POLES) is { } poles)
            {
                return Math.Max(1, poles.AsInteger());
            }
        }

        return 1;
    }

    /// <summary>
    /// Finds a family whose part type is a panelboard (a transformer, a switch or other equipment takes no distribution system of
    /// this kind), three-phase first: the families of the Revit libraries, then the electrical equipment of the template. Each is
    /// opened to read its part type and poles, so this runs outside any transaction.
    /// </summary>
    private static PanelChoice FindPanelboard(Application app, Document document, List<string> notes)
    {
        PanelChoice? singlePhase = null;
        foreach (string file in LibraryFiles(app, PanelTokens, notes))
        {
            Document family;
            try
            {
                family = app.OpenDocumentFile(file);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                notes.Add("Family not opened (" + Path.GetFileName(file) + "): " + ex.Message);
                continue;
            }

            try
            {
                if (family.IsFamilyDocument && family.OwnerFamily is { } owner && IsPanelboard(owner))
                {
                    int poles = FamilyPoles(family);
                    notes.Add("Panelboard family: " + Path.GetFileName(file) + ", " + poles.ToString(CultureInfo.InvariantCulture) + " pole(s).");
                    if (poles >= 3)
                    {
                        return new PanelChoice(file, null, poles);
                    }

                    singlePhase ??= new PanelChoice(file, null, poles);
                }
            }
            finally
            {
                _ = family.Close(false);
            }
        }

        foreach (Family family in new FilteredElementCollector(document).OfClass(typeof(Family)).Cast<Family>()
            .Where(f => f.FamilyCategory?.BuiltInCategory == BuiltInCategory.OST_ElectricalEquipment && f.IsEditable)
            .OrderBy(f => RevitElements.ToInt64(f.Id)))
        {
            Document edited = document.EditFamily(family);
            try
            {
                if (edited.OwnerFamily is { } owner && IsPanelboard(owner))
                {
                    int poles = FamilyPoles(edited);
                    notes.Add("Panelboard family of the template: " + family.Name + ", " + poles.ToString(CultureInfo.InvariantCulture) + " pole(s).");
                    if (poles >= 3)
                    {
                        return new PanelChoice(null, family.Id, poles);
                    }

                    singlePhase ??= new PanelChoice(null, family.Id, poles);
                }
                else
                {
                    notes.Add("Not a panelboard (part type): " + family.Name);
                }
            }
            finally
            {
                _ = edited.Close(false);
            }
        }

        if (singlePhase is null)
        {
            notes.Add("No panelboard family in the Revit libraries or the template.");
        }
        else
        {
            notes.Add("No three-phase panelboard: the single-phase one is used.");
        }

        return singlePhase ?? new PanelChoice(null, null, 1);
    }

    /// <summary>Places the panelboard found by <see cref="FindPanelboard"/> against the south wall of the last bay.</summary>
    private static FamilyInstance? PlacePanel(Document document, Level level, Wall? wall, PanelChoice choice, List<string> notes)
    {
        ElementId? familyId = choice.TemplateFamily;
        if (choice.File is { } file)
        {
            if (!document.LoadFamily(file, out Family loaded))
            {
                notes.Add("The panelboard family could not be loaded: " + Path.GetFileName(file));
                return null;
            }

            familyId = loaded.Id;
        }

        if (familyId is null || document.GetElement(familyId) is not Family family)
        {
            return null;
        }

        FamilySymbol? symbol = family.GetFamilySymbolIds().Select(document.GetElement).OfType<FamilySymbol>().OrderBy(t => RevitElements.ToInt64(t.Id)).FirstOrDefault();
        FamilyInstance? placed = symbol is null ? null : PlaceSymbol(document, level, symbol, wall, BayX + (BayWidth * (BayCount - 0.5)), BayY + 0.5, 1.0);
        if (placed is null)
        {
            notes.Add("The panelboard could not be placed: " + family.Name);
            return null;
        }

        document.Regenerate();
        if (!HasDistributionSystem(placed))
        {
            notes.Add("The panelboard " + family.Name + " has no editable distribution system parameter.");
        }

        notes.Add("Panel: " + family.Name + " / " + symbol!.Name);
        return placed;
    }

    /// <summary>Places one instance of a type: on the level, or on the side face of the wall for a face-based family.</summary>
    private static FamilyInstance? PlaceSymbol(Document document, Level level, FamilySymbol symbol, Wall? wall, double x, double y, double z)
    {
        if (!symbol.IsActive)
        {
            symbol.Activate();
            document.Regenerate();
        }

        XYZ at = Point(x, y, z);
        if (symbol.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBased)
        {
            return document.Create.NewFamilyInstance(at, symbol, level, StructuralType.NonStructural);
        }

        if (wall is null)
        {
            return null;
        }

        Reference face = HostObjectUtils.GetSideFaces(wall, ShellLayerType.Interior)[0];
        XYZ onFace = (wall.GetGeometryObjectFromReference(face) as Face)?.Project(at)?.XYZPoint ?? at;
        return document.Create.NewFamilyInstance(face, onFace, XYZ.BasisX, symbol);
    }

    /// <summary>Reads the voltage in volts and the pole count of the first electrical connector of a panel or a fixture.</summary>
    private static (double? Volts, int Poles) ConnectorVoltage(FamilyInstance device)
    {
        if (device.MEPModel?.ConnectorManager?.Connectors is not { } connectors)
        {
            return (null, 1);
        }

        foreach (Connector connector in connectors)
        {
            if (connector.Domain != Domain.DomainElectrical || connector.GetMEPConnectorInfo() is not MEPFamilyConnectorInfo info)
            {
                continue;
            }

            double? volts = info.GetConnectorParameterValue(new ElementId(BuiltInParameter.RBS_ELEC_VOLTAGE)) is DoubleParameterValue v ? Volts(v.Value) : null;
            int poles = info.GetConnectorParameterValue(new ElementId(BuiltInParameter.RBS_ELEC_NUMBER_OF_POLES)) is IntegerParameterValue p ? p.Value : 1;
            return (volts, poles);
        }

        return (null, 1);
    }

    // Connector parameters are in internal units; voltage types are in volts.
    private static double Volts(double internalValue) => UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.Volts);

    private static bool Covers(VoltageType? type, double volts) =>
        type is not null && volts >= type.MinValue - 1e-6 && volts <= type.MaxValue + 1e-6;

    private static string VoltsText(double volts) => volts.ToString("0", CultureInfo.InvariantCulture);

    private static string Describe(VoltageType? type) =>
        type is null ? "none" : type.Name + " (" + VoltsText(type.ActualValue) + " V, " + VoltsText(type.MinValue) + " to " + VoltsText(type.MaxValue) + ")";

    private static List<DistributionSysType> ThreePhaseWye(Document document)
    {
        var systems = new List<DistributionSysType>();
        foreach (DistributionSysType system in ElectricalSetting.GetElectricalSettings(document).DistributionSysTypes)
        {
            if (system.ElectricalPhase == ElectricalPhase.ThreePhase && system.ElectricalPhaseConfiguration == ElectricalPhaseConfiguration.Wye && system.NumWires == 4)
            {
                systems.Add(system);
            }
        }

        return systems.OrderBy(t => RevitElements.ToInt64(t.Id)).ToList();
    }

    /// <summary>
    /// Revit lists for a three-pole panel only the three-phase systems whose line-to-line range holds the connector voltage. Panel
    /// families that state their line-to-ground voltage (230 V on a 230/400 V panel) fit none: their connector is set to the
    /// line-to-line voltage of the wye system whose line-to-ground range holds it, and the family is loaded again. Runs outside any
    /// transaction of the project.
    /// </summary>
    private static PanelChoice MatchPanelVoltage(Application app, Document document, PanelChoice choice, List<string> notes)
    {
        if (choice.Poles < 3 || (choice.File is null && choice.TemplateFamily is null))
        {
            return choice;
        }

        List<DistributionSysType> systems = ThreePhaseWye(document);
        Document family = choice.File is { } file ? app.OpenDocumentFile(file) : document.EditFamily((Family)document.GetElement(choice.TemplateFamily!));
        try
        {
            Parameter? voltage = new FilteredElementCollector(family).OfClass(typeof(ConnectorElement)).Cast<ConnectorElement>()
                .FirstOrDefault(c => c.Domain == Domain.DomainElectrical)?.get_Parameter(BuiltInParameter.RBS_ELEC_VOLTAGE);
            if (voltage is null)
            {
                notes.Add("Panel family: no electrical connector voltage to read.");
                return choice;
            }

            double volts = Volts(voltage.AsDouble());
            if (systems.Any(t => Covers(t.VoltageLineToLine, volts)))
            {
                notes.Add("Panel connector " + VoltsText(volts) + " V is in the line-to-line range of a wye system: family kept.");
                return choice;
            }

            if (systems.FirstOrDefault(t => Covers(t.VoltageLineToGround, volts) && t.VoltageLineToLine is not null) is not { } system)
            {
                notes.Add("Panel connector " + VoltsText(volts) + " V fits no three-phase wye system of the model: family kept.");
                return choice;
            }

            double lineToLine = UnitUtils.ConvertToInternalUnits(system.VoltageLineToLine!.ActualValue, UnitTypeId.Volts);
            using (var transaction = new Transaction(family, "BIMproxy: panel connector voltage"))
            {
                _ = transaction.Start();
                FamilyManager manager = family.FamilyManager;
                if (manager.GetAssociatedFamilyParameter(voltage) is { } parameter)
                {
                    if (!string.IsNullOrEmpty(parameter.Formula))
                    {
                        manager.SetFormula(parameter, null);
                    }

                    foreach (FamilyType type in manager.Types)
                    {
                        manager.CurrentType = type;
                        manager.Set(parameter, lineToLine);
                    }
                }
                else
                {
                    _ = voltage.Set(lineToLine);
                }

                if (transaction.Commit() != TransactionStatus.Committed)
                {
                    notes.Add("Panel connector voltage not changed: the family transaction was rolled back.");
                    return choice;
                }
            }

            Family loaded = family.LoadFamily(document, new OverwriteFamily());
            notes.Add("Panel connector set from " + VoltsText(volts) + " V (line to ground of " + system.Name + ") to " + VoltsText(system.VoltageLineToLine.ActualValue)
                + " V line to line; family loaded again: " + loaded.Name);
            return new PanelChoice(null, loaded.Id, choice.Poles);
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            notes.Add("Panel connector voltage not changed: " + ex.Message);
            return choice;
        }
        finally
        {
            _ = family.Close(false);
        }
    }

    /// <summary>
    /// Gives the panel a distribution system Revit accepts: a three-pole connector needs a three-phase wye four-wire system whose
    /// line-to-line range holds the connector voltage and whose line-to-ground range holds the fixtures; a single-pole connector a
    /// single-phase two-wire system whose line-to-ground range holds both. Systems of the template come first, then one made for the
    /// panel; each is tried in a transaction of its own, so one Revit refuses is rolled back alone. All systems and tries go to the notes.
    /// </summary>
    private static bool AssignDistributionSystem(Document document, FamilyInstance panel, FamilyInstance? device, List<string> notes)
    {
        if (!HasDistributionSystem(panel))
        {
            notes.Add("No distribution system set: the panel has no editable distribution system parameter.");
            return false;
        }

        (double? panelVolts, int panelPoles) = ConnectorVoltage(panel);
        (double? deviceVolts, int devicePoles) = device is null ? (null, 1) : ConnectorVoltage(device);
        notes.Add("Panel connector: " + (panelVolts is { } pv ? VoltsText(pv) + " V" : "voltage not read") + ", " + panelPoles.ToString(CultureInfo.InvariantCulture) + " pole(s); fixture: "
            + (deviceVolts is { } dv ? VoltsText(dv) + " V" : "voltage not read") + ", " + devicePoles.ToString(CultureInfo.InvariantCulture) + " pole(s).");

        ElectricalSetting settings = ElectricalSetting.GetElectricalSettings(document);
        var systems = new List<DistributionSysType>();
        foreach (DistributionSysType system in settings.DistributionSysTypes)
        {
            systems.Add(system);
            notes.Add("Distribution system of the model: " + system.Name + ", " + system.ElectricalPhase + ", " + system.ElectricalPhaseConfiguration + ", "
                + system.NumWires.ToString(CultureInfo.InvariantCulture) + " wires, L-L " + Describe(system.VoltageLineToLine) + ", L-G " + Describe(system.VoltageLineToGround));
        }

        bool three = panelPoles >= 3;
        double load = deviceVolts ?? 230;
        double panelV = panelVolts ?? (three ? 400 : load);
        List<DistributionSysType> candidates = systems
            .Where(t => three
                ? t.ElectricalPhase == ElectricalPhase.ThreePhase && t.ElectricalPhaseConfiguration == ElectricalPhaseConfiguration.Wye && t.NumWires == 4
                    && Covers(t.VoltageLineToLine, panelV) && Covers(t.VoltageLineToGround, load)
                : t.ElectricalPhase == ElectricalPhase.SinglePhase && t.NumWires == 2 && Covers(t.VoltageLineToGround, panelV) && Covers(t.VoltageLineToGround, load))
            .OrderBy(t => RevitElements.ToInt64(t.Id))
            .ToList();
        notes.Add("Matching systems of the template: " + (candidates.Count == 0 ? "none" : string.Join(", ", candidates.Select(t => t.Name))));

        foreach (DistributionSysType candidate in candidates)
        {
            if (TrySystem(document, panel, "BIMproxy: panel distribution system " + candidate.Name, notes, () => candidate.Id))
            {
                notes.Add("Panel distribution system: " + candidate.Name + " (template)");
                return true;
            }
        }

        string name = three ? "BIMproxy " + VoltsText(load) + "/" + VoltsText(panelV) + " V wye" : "BIMproxy " + VoltsText(panelV) + " V single phase";
        if (TrySystem(document, panel, "BIMproxy: panel distribution system made", notes, () => three
            ? settings.AddDistributionSysType(name, ElectricalPhase.ThreePhase, ElectricalPhaseConfiguration.Wye, 4, Voltage(settings, panelV), Voltage(settings, load)).Id
            : settings.AddDistributionSysType(name, ElectricalPhase.SinglePhase, ElectricalPhaseConfiguration.Undefined, 2, null, Voltage(settings, panelV)).Id))
        {
            notes.Add("Panel distribution system: " + name + " (made)");
            return true;
        }

        notes.Add("No distribution system set: Revit refused every system tried.");
        return false;
    }

    /// <summary>Sets one distribution system on the panel in a transaction of its own; true when it committed and the panel keeps it.</summary>
    private static bool TrySystem(Document document, FamilyInstance panel, string name, List<string> notes, Func<ElementId> system)
    {
        ElementId? id = null;
        bool committed;
        try
        {
            committed = Run(document, name, notes, () =>
            {
                id = system();
                if (!panel.get_Parameter(BuiltInParameter.RBS_FAMILY_CONTENT_DISTRIBUTION_SYSTEM).Set(id))
                {
                    notes.Add("'" + name + "': the parameter refused the value.");
                }
            });
        }
        catch (Exception ex) when (RevitRefusal.Is(ex) || ex is Autodesk.Revit.Exceptions.ArgumentNullException)
        {
            notes.Add("'" + name + "' failed: " + ex.Message);
            return false;
        }

        return committed && id is not null && panel.get_Parameter(BuiltInParameter.RBS_FAMILY_CONTENT_DISTRIBUTION_SYSTEM).AsElementId() == id;
    }

    private static VoltageType Voltage(ElectricalSetting settings, double volts)
    {
        foreach (VoltageType existing in settings.VoltageTypes)
        {
            if (Math.Abs(existing.ActualValue - volts) < 0.5)
            {
                return existing;
            }
        }

        return settings.AddVoltageType("BIMproxy " + VoltsText(volts) + " V", volts, volts * 0.9, volts * 1.1);
    }

    /// <summary>Loads a family again over the one of the project, its type values included.</summary>
    private sealed class OverwriteFamily : IFamilyLoadOptions
    {
        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = true;
            return true;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
        {
            source = FamilySource.Family;
            overwriteParameterValues = true;
            return true;
        }
    }

    private static double Feet(double metres) => UnitUtils.ConvertToInternalUnits(metres, UnitTypeId.Meters);

    private static XYZ Point(double x, double y, double z) => new(Feet(x), Feet(y), Feet(z));

    private static void WriteFacts(string path, MepFacts facts)
    {
        using var stream = File.Create(path);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("model", "BIMproxy-Test-MEP.rvt");
        writer.WriteString("level", LevelName);
        writer.WriteNumber("spaces", facts.Spaces);
        writer.WriteBoolean("zoneType", facts.ZoneType);
        writer.WriteNumber("panels", facts.Panels);
        writer.WriteNumber("devices", facts.Devices);
        writer.WriteString("deviceCategory", facts.DeviceCategory);
        writer.WriteBoolean("distributionSystem", facts.DistributionSystem);
        writer.WriteNumber("wireTypes", facts.WireTypes);
        writer.WriteEndObject();
    }

    /// <summary>Rolls a transaction back on an error and dismisses warnings, keeping Revit's messages.</summary>
    private sealed class LoggingRollBack(List<string> messages) : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            bool error = false;
            foreach (FailureMessageAccessor message in failuresAccessor.GetFailureMessages())
            {
                messages.Add(message.GetDescriptionText());
                if (message.GetSeverity() == FailureSeverity.Warning)
                {
                    failuresAccessor.DeleteWarning(message);
                }
                else
                {
                    error = true;
                }
            }

            return error ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }

    /// <summary>The panelboard to place: a library file, or a family of the template.</summary>
    private sealed record PanelChoice(string? File, ElementId? TemplateFamily, int Poles);

    private sealed class MepFacts
    {
        public int Spaces { get; set; }

        public bool ZoneType { get; set; }

        public int Panels { get; set; }

        public int Devices { get; set; }

        public string DeviceCategory { get; set; } = string.Empty;

        public bool DistributionSystem { get; set; }

        public int WireTypes { get; set; }
    }

    private static Level ConfigureLevel(Document document)
    {
        List<Level> existing = new FilteredElementCollector(document).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.ProjectElevation).ToList();
        Level level = existing.Count > 0 ? existing[0] : Level.Create(document, 0);
        level.Elevation = 0;
        level.Name = LevelName;
        for (int i = 1; i < existing.Count; i++)
        {
            _ = document.Delete(existing[i].Id);
        }

        ViewFamilyType? floorPlanType = new FilteredElementCollector(document).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
            .FirstOrDefault(t => t.ViewFamily == ViewFamily.FloorPlan);
        bool hasPlan = new FilteredElementCollector(document).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
            .Any(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel?.Id == level.Id);
        if (floorPlanType is not null && !hasPlan)
        {
            _ = ViewPlan.Create(document, floorPlanType.Id, level.Id);
        }

        return level;
    }

    private static void Report(Document document, List<string> notes)
    {
        (string, Type)[] types =
        [
            ("duct type", typeof(DuctType)),
            ("pipe type", typeof(PipeType)),
            ("cable tray type", typeof(CableTrayType)),
            ("conduit type", typeof(ConduitType)),
            ("mechanical system type", typeof(MechanicalSystemType)),
            ("piping system type", typeof(PipingSystemType)),
        ];
        foreach ((string name, Type type) in types)
        {
            int count = new FilteredElementCollector(document).OfClass(type).GetElementCount();
            notes.Add(name + ": " + count + (count == 0 ? " (missing: the related tests skip)" : string.Empty));
        }
    }

    private static bool HasSymbols(Document document, BuiltInCategory category, Func<Family, bool>? accept = null) =>
        new FilteredElementCollector(document).OfClass(typeof(FamilySymbol)).OfCategory(category).Cast<FamilySymbol>()
            .Any(s => accept is null || accept(s.Family));

    private static string? FindMepTemplate(string defaultTemplate)
    {
        if (string.IsNullOrEmpty(defaultTemplate) || !File.Exists(defaultTemplate))
        {
            return null;
        }

        string root = TemplatesRoot(defaultTemplate);
        string stem = Path.GetFileNameWithoutExtension(defaultTemplate);
        string code = stem.Length >= 3 ? stem.Substring(stem.Length - 3) : stem;
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*.rte", SearchOption.AllDirectories).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The template folder cannot be read: no MEP template is found.
            return null;
        }

        foreach (string prefix in new[] { "Systems-Default", "Mechanical-Default", "Plumbing-Default" })
        {
            List<string> matches = files.Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            string? best = matches.FirstOrDefault(f => Has(Path.GetFileNameWithoutExtension(f), code))
                           ?? matches.FirstOrDefault(f => Has(Path.GetFileNameWithoutExtension(f), "Metric"))
                           ?? matches.FirstOrDefault();
            if (best is not null)
            {
                return best;
            }
        }

        return null;
    }

    private static bool Has(string text, string token) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, token, CompareOptions.OrdinalIgnoreCase) >= 0;

    private static string TemplatesRoot(string defaultTemplate)
    {
        DirectoryInfo? directory = new FileInfo(defaultTemplate).Directory;
        for (DirectoryInfo? current = directory; current is not null; current = current.Parent)
        {
            if (string.Equals(current.Name, "Templates", StringComparison.OrdinalIgnoreCase))
            {
                return current.FullName;
            }
        }

        return directory?.FullName ?? Path.GetDirectoryName(defaultTemplate)!;
    }

    private static bool LoadFamilies(Application app, Document document, BuiltInCategory category, string[] tokens, List<string> notes, Func<Family, bool>? accept = null)
    {
        List<string> candidates = LibraryFiles(app, tokens, notes);
        foreach (string file in candidates)
        {
            if (!document.LoadFamily(file, out Family family))
            {
                continue;
            }

            if (family.FamilyCategory?.BuiltInCategory == category && (accept is null || accept(family)))
            {
                notes.Add("Loaded " + category + " family: " + Path.GetFileName(file));
                return true;
            }

            _ = document.Delete(family.Id);
        }

        return false;
    }

    /// <summary>Family files of the Revit libraries whose path holds a token, the earlier tokens first.</summary>
    private static List<string> LibraryFiles(Application app, string[] tokens, List<string> notes)
    {
        string? libraries = LibrariesRoot(app);
        if (libraries is null)
        {
            notes.Add("Revit libraries folder not found (" + tokens[0] + ").");
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(libraries, "*.rfa", SearchOption.AllDirectories)
                .Select(f => (File: f, Rank: Array.FindIndex(tokens, t => Has(f, t))))
                .Where(c => c.Rank >= 0)
                .OrderBy(c => c.Rank)
                .ThenBy(c => c.File, StringComparer.OrdinalIgnoreCase)
                .Take(MaxFamilyAttempts)
                .Select(c => c.File)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add("Revit libraries could not be read (" + ex.GetType().Name + ").");
            return [];
        }
    }

    private static string? LibrariesRoot(Application app)
    {
        string? templates = string.IsNullOrWhiteSpace(app.DefaultProjectTemplate) ? null : TemplatesRoot(app.DefaultProjectTemplate);
        DirectoryInfo? parent = templates is null ? null : Directory.GetParent(templates);
        string? libraries = parent is null ? null : Path.Combine(parent.FullName, "Libraries");
        return libraries is not null && Directory.Exists(libraries) ? libraries : null;
    }

    private static void Place(Document document, Level level, BuiltInCategory category, (double X, double Y)[] points, double elevationMetres, List<string> notes)
    {
        FamilySymbol? symbol = new FilteredElementCollector(document).OfClass(typeof(FamilySymbol)).OfCategory(category).Cast<FamilySymbol>()
            .FirstOrDefault(s => s.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBased);
        if (symbol is null)
        {
            notes.Add(category + ": no level-based family type: nothing placed (tests place one themselves or skip).");
            return;
        }

        if (!symbol.IsActive)
        {
            symbol.Activate();
            document.Regenerate();
        }

        foreach ((double x, double y) in points)
        {
            var at = new XYZ(
                UnitUtils.ConvertToInternalUnits(x, UnitTypeId.Meters),
                UnitUtils.ConvertToInternalUnits(y, UnitTypeId.Meters),
                level.Elevation + UnitUtils.ConvertToInternalUnits(elevationMetres, UnitTypeId.Meters));
            _ = document.Create.NewFamilyInstance(at, symbol, level, StructuralType.NonStructural);
        }

        notes.Add(category + ": " + points.Length + " instance(s) placed.");
    }
}
#endif
