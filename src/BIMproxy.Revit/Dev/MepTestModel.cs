// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Structure;

namespace BIMproxy.Revit.Dev;

/// <summary>
/// Generates <c>BIMproxy-Test-MEP.rvt</c>: one level <c>M L00</c> at 0 m, from a systems (or mechanical)
/// template when one is installed next to the default template, with air terminals and plumbing fixtures loaded from the Revit
/// libraries when they can be found. What could not be created is written to <c>BIMproxy-Test-MEP.notes.txt</c> next to the model.
/// Debug add-in only. No model name is hardcoded: templates and families are found by file name patterns and checked by category.
/// </summary>
internal static class MepTestModel
{
    /// <summary>Name of the only level of the model.</summary>
    public const string LevelName = "M L00";

    private const int MaxFamilyAttempts = 40;

    private static readonly string[] AirTerminalTokens = ["diffus", "grille", "soufflage", "aération", "aeration", "air terminal", "supply", "terminal"];
    private static readonly string[] PlumbingTokens = ["sanitair", "sanitary", "plumbing", "lavabo", "sink", "toilet", "wc", "basin"];

    /// <summary>Creates the model and its notes file.</summary>
    /// <param name="app">Revit application.</param>
    /// <param name="defaultTemplate">The default project template, used when no MEP template exists.</param>
    /// <param name="outputDirectory">Folder of the generated models.</param>
    /// <returns>The path of the model.</returns>
    public static string Create(Application app, string defaultTemplate, string outputDirectory)
    {
        var notes = new List<string>();
        string? mepTemplate = FindMepTemplate(defaultTemplate);
        string template = mepTemplate ?? defaultTemplate;
        notes.Add(mepTemplate is null
            ? "No systems or mechanical template found next to the default template: the default template was used (no MEP types)."
            : "Template: " + Path.GetFileName(mepTemplate));

        string path = Path.Combine(outputDirectory, "BIMproxy-Test-MEP.rvt");
        Document document = app.NewProjectDocument(template);
        try
        {
            using (var transaction = new Transaction(document, "BIMproxy: generate MEP test model"))
            {
                transaction.Start();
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

                _ = transaction.Commit();
            }

            document.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
        }
        finally
        {
            document.Close(false);
        }

        File.WriteAllLines(Path.Combine(outputDirectory, "BIMproxy-Test-MEP.notes.txt"), notes);
        return path;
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

    private static bool HasSymbols(Document document, BuiltInCategory category) =>
        new FilteredElementCollector(document).OfClass(typeof(FamilySymbol)).OfCategory(category).GetElementCount() > 0;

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
            // The template folder cannot be read: no MEP template is found, the generator falls back to the default template.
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

    private static bool LoadFamilies(Application app, Document document, BuiltInCategory category, string[] tokens, List<string> notes)
    {
        string? libraries = LibrariesRoot(app);
        if (libraries is null)
        {
            notes.Add("Revit libraries folder not found: " + category);
            return false;
        }

        List<string> candidates;
        try
        {
            candidates = Directory.EnumerateFiles(libraries, "*.rfa", SearchOption.AllDirectories)
                .Where(f => tokens.Any(t => Has(f, t)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(MaxFamilyAttempts)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add("Revit libraries could not be read (" + ex.GetType().Name + "): " + category);
            return false;
        }

        foreach (string file in candidates)
        {
            if (!document.LoadFamily(file, out Family family))
            {
                continue;
            }

            if (family.FamilyCategory?.BuiltInCategory == category)
            {
                notes.Add("Loaded " + category + " family: " + Path.GetFileName(file));
                return true;
            }

            _ = document.Delete(family.Id);
        }

        return false;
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
