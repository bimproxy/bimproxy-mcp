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
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Revit.Documents;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Generates <c>BIMproxy-Test-Family.rfa</c> and opens or closes it next to a working copy (<c>familyDocument</c>).</summary>
internal static class FamilyTestModel
{
    public static FamilyDocumentResult Handle(UIApplication app, FamilyDocumentParams request)
    {
        switch (request.Action)
        {
            case "open":
                {
                    Document? active = app.ActiveUIDocument?.Document;
                    if (active is null)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "No active document is open.");
                    }

                    WorkingCopy.Ensure(active);
                    string projectPath = active.PathName;
                    string projectId = DocumentResolver.GetId(active);
                    string workDirectory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
                    string familyTemplate = FindTemplate(app.Application)
                        ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "No default family template (.rft) found in Revit's FamilyTemplatePath.");
                    string familyPath = Path.Combine(workDirectory, "BIMproxy-Test-Family.rfa");
                    Create(app.Application, familyTemplate, familyPath);
                    UIDocument uiFamily = app.OpenAndActivateDocument(familyPath);
                    return new FamilyDocumentResult(DocumentResolver.GetId(uiFamily.Document), familyPath, projectId, projectPath);
                }

            case "close":
                {
                    if (string.IsNullOrWhiteSpace(request.ProjectPath) || string.IsNullOrWhiteSpace(request.FamilyPath))
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'close' requires 'projectPath' and 'familyPath'.");
                    }

                    EnsureWorkPath(request.ProjectPath!);
                    EnsureWorkPath(request.FamilyPath!);
                    app.OpenAndActivateDocument(request.ProjectPath);

                    string fullFamilyPath = Path.GetFullPath(request.FamilyPath!);
                    foreach (Document doc in app.Application.Documents)
                    {
                        if (doc.IsFamilyDocument
                            && !doc.IsLinked
                            && !string.IsNullOrEmpty(doc.PathName)
                            && string.Equals(Path.GetFullPath(doc.PathName), fullFamilyPath, StringComparison.OrdinalIgnoreCase))
                        {
                            doc.Close(false);
                            break;
                        }
                    }

                    return new FamilyDocumentResult(null, request.FamilyPath!, null, request.ProjectPath!);
                }

            default:
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Unknown action; expected 'open' or 'close'.");
        }
    }

    private static void EnsureWorkPath(string path)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.Equals(Path.GetFileName(directory), ".work", StringComparison.OrdinalIgnoreCase))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "familyDocument refuses to operate outside tests/models/.work/.");
        }
    }

    public static string? FindTemplate(Application app)
    {
        var searchRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(app.FamilyTemplatePath) && Directory.Exists(app.FamilyTemplatePath))
        {
            searchRoots.Add(app.FamilyTemplatePath);
        }

        string programDataTemplates = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Autodesk",
            "RVT " + app.VersionNumber,
            "Family Templates");
        if (Directory.Exists(programDataTemplates)
            && !searchRoots.Any(r => string.Equals(Path.GetFullPath(r), Path.GetFullPath(programDataTemplates), StringComparison.OrdinalIgnoreCase)))
        {
            searchRoots.Add(programDataTemplates);
        }

        string[] avoidTokens = ["Wall", "Ceiling", "Roof", "Floor", "Face", "Line", "Pattern", "Adaptive", "2 Level", "Two Level", "Mur", "Plafond", "Toit", "Sol", "Face", "Ligne", "Motif", "Adaptatif"];
        foreach (string root in searchRoots)
        {
            string[] topFiles = Directory.GetFiles(root, "*.rft", SearchOption.TopDirectoryOnly);
            string? preferredTop = PickGenericFamilyTemplate(topFiles, avoidTokens);
            if (preferredTop is not null)
            {
                return preferredTop;
            }

            if (topFiles.Length > 0)
            {
                return topFiles[0];
            }

            string[] allFiles = Directory.GetFiles(root, "*.rft", SearchOption.AllDirectories);
            string? preferredAll = PickGenericFamilyTemplate(allFiles, avoidTokens);
            if (preferredAll is not null)
            {
                return preferredAll;
            }

            string? nonAnnotation = allFiles.FirstOrDefault(path =>
                !ContainsIgnoreCase(path, "Annotation")
                && !ContainsIgnoreCase(path, "Titleblock")
                && !ContainsIgnoreCase(path, "Cartouche"));
            if (nonAnnotation is not null)
            {
                return nonAnnotation;
            }

            if (allFiles.Length > 0)
            {
                return allFiles[0];
            }
        }

        return null;
    }

    private static string? PickGenericFamilyTemplate(string[] files, string[] avoidTokens)
    {
        return files
            .OrderBy(path => path.Length)
            .FirstOrDefault(path =>
            {
                string name = Path.GetFileNameWithoutExtension(path);
                bool isGeneric = ContainsIgnoreCase(name, "Generic Model")
                    || ContainsIgnoreCase(name, "Modèle générique");
                return isGeneric && !avoidTokens.Any(token => ContainsIgnoreCase(name, token));
            });
    }

    private static bool ContainsIgnoreCase(string text, string value) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, value, CompareOptions.OrdinalIgnoreCase) >= 0;

    public static string Create(Application app, string template, string path)
    {
        Document document = app.NewFamilyDocument(template);
        try
        {
            document.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
            return path;
        }
        finally
        {
            document.Close(false);
        }
    }
}

internal sealed record FamilyDocumentParams(string Action, string? ProjectPath, string? FamilyPath);

internal sealed record FamilyDocumentResult(string? FamilyDocumentId, string FamilyPath, string? ProjectDocumentId, string ProjectPath);
#endif
