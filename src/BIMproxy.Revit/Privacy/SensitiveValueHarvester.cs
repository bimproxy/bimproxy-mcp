// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Vision;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Revit.Privacy;

/// <summary>
/// Registers, as sensitive values of the project's alias table, everything that identifies the client, the project and the
/// people: the Project Information values, the Revit user name, the Windows user and machine names and the user profile path,
/// the people fields of sheets (drawn, checked, designed, approved by) and revisions (issued by, issued to), the worksharing
/// owners and central path, and the file names of Revit links, CAD links and images.
/// Runs on the Revit main thread, once per document per session, and again for the touched elements only after a change.
/// Never logs values.
/// </summary>
public sealed partial class SensitiveValueHarvester : IDisposable
{
    // Template placeholders (English and French Autodesk templates): not sensitive, and frequent in parameter names.
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Project Name", "Project Number", "Owner", "Enter address here", "Project Status", "Issue Date", "Author",
        "Building Name", "Client Name", "Project Address", "Organization Name", "Organization Description",
        "Nom du projet", "Numéro du projet", "Propriétaire", "Entrer l'adresse ici", "Saisir l'adresse ici", "Etat du projet",
        "État du projet", "Date d'émission", "Auteur", "Nom du bâtiment", "Nom du client", "Adresse du projet",
        "Nom de l'organisation", "Description de l'organisation",
    };

    private static readonly BuiltInParameter[] SheetPeopleFields =
    [
        BuiltInParameter.SHEET_DRAWN_BY,
        BuiltInParameter.SHEET_CHECKED_BY,
        BuiltInParameter.SHEET_DESIGNED_BY,
        BuiltInParameter.SHEET_APPROVED_BY,
    ];

    // The classes whose changes matter: what is harvested, plus families and their types (the family text cache).
    private static readonly ElementMulticlassFilter ChangeFilter = new(
    [
        typeof(ProjectInfo), typeof(ViewSheet), typeof(Revision), typeof(RevitLinkType), typeof(CADLinkType), typeof(ImageType),
        typeof(Family), typeof(FamilySymbol),
    ]);

    private static readonly Type[] FileClasses = [typeof(RevitLinkType), typeof(CADLinkType), typeof(ImageType)];

    private readonly ControlledApplication _application;
    private readonly IAliasTableProvider _tables;
    private readonly ActiveProjectTracker _active;
    private readonly ILogger<SensitiveValueHarvester> _logger;
    private readonly IReadOnlyList<SensitiveTerm> _dictionary;
    private readonly object _gate = new();
    private readonly HashSet<string> _harvested = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="SensitiveValueHarvester"/> class. Must be created in a Revit API context.</summary>
    /// <param name="application">Revit application (for <c>DocumentChanged</c>).</param>
    /// <param name="tables">Per-project alias tables.</param>
    /// <param name="active">Tracker of the last project used.</param>
    /// <param name="logger">Logger (never receives values).</param>
    /// <param name="dictionary">User (and enterprise) dictionary terms, registered in every project table.</param>
    public SensitiveValueHarvester(ControlledApplication application, IAliasTableProvider tables, ActiveProjectTracker active, ILogger<SensitiveValueHarvester> logger, IReadOnlyList<SensitiveTerm> dictionary)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _tables = tables ?? throw new ArgumentNullException(nameof(tables));
        _active = active ?? throw new ArgumentNullException(nameof(active));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dictionary = dictionary ?? throw new ArgumentNullException(nameof(dictionary));
        _application.DocumentChanged += OnDocumentChanged;
        _application.DocumentClosing += OnDocumentClosing;
    }

    /// <summary>Gets the project key of a document: its creation GUID, shared by copies of the model.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The key (32 hexadecimal digits).</returns>
    public static string ProjectKeyOf(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return document.CreationGUID.ToString("N");
    }

    /// <summary>Registers the sensitive values of the document once per session (main thread).</summary>
    /// <param name="resolved">The resolved document of the call.</param>
    public void EnsureHarvested(ResolvedDocument resolved)
    {
        if (resolved is null)
        {
            throw new ArgumentNullException(nameof(resolved));
        }

        string key = ProjectKeyOf(resolved.Document);
        _active.Set(key);
        lock (_gate)
        {
            if (_harvested.Contains(resolved.Id))
            {
                return;
            }
        }

        // Marked only after a complete harvest: a failure is tried again by the next call.
        if (Harvest(resolved.Document, key))
        {
            lock (_gate)
            {
                _ = _harvested.Add(resolved.Id);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _application.DocumentChanged -= OnDocumentChanged;
        _application.DocumentClosing -= OnDocumentClosing;
    }

    private bool Harvest(Document document, string key)
    {
        var clock = Stopwatch.StartNew();
        bool complete = true;
        AliasTable table = _tables.GetTable(key);
        int before = table.Count;

        complete &= Try(() => HarvestProjectInformation(table, document));

        Add(table, document.Application.Username, Aliases.Person);
        Add(table, Environment.UserName, Aliases.Person);
        Add(table, Environment.MachineName, Aliases.Text);
        Add(table, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Aliases.Path);

        foreach (SensitiveTerm term in _dictionary)
        {
            Add(table, term.Value, term.Category);
        }

        // People and files written elsewhere in the model: one pass per element class, never a scan of every element.
        complete &= Try(() =>
        {
            using var elementCollector1 = new FilteredElementCollector(document);
            foreach (Element sheet in elementCollector1.OfClass(typeof(ViewSheet)))
            {
                complete &= TryHarvest(table, sheet);
            }
        });

        // Revisions are a project concept: Revision.GetAllRevisionIds throws ArgumentException for a family document,
        // which would leave the harvest incomplete and retried on every call.
        complete &= document.IsFamilyDocument || Try(() =>
        {
            foreach (ElementId revisionId in Revision.GetAllRevisionIds(document))
            {
                if (document.GetElement(revisionId) is { } revision)
                {
                    complete &= TryHarvest(table, revision);
                }
            }
        });

        foreach (Type fileClass in FileClasses)
        {
            complete &= Try(() =>
            {
                using var elementCollector2 = new FilteredElementCollector(document);
                foreach (Element type in elementCollector2.OfClass(fileClass))
                {
                    complete &= TryHarvest(table, type);
                }
            });
        }

        complete &= Try(() => HarvestWorksharing(table, document));

        LogHarvested(_logger, key, table.Count - before, clock.ElapsedMilliseconds);
        return complete;
    }

    // One bad element (a broken link, an unreadable parameter) must not stop the rest: the failure is logged by type only.
    private bool TryHarvest(AliasTable table, Element element) => Try(() => HarvestElement(table, element));

    private bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
#pragma warning disable CA1031 // Isolated on purpose: the other values are still harvested; the exception type is logged.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogHarvestFailed(_logger, ex.GetType().Name);
            return false;
        }
    }

    private static void HarvestProjectInformation(AliasTable table, Document document)
    {
        ProjectInfo? info = document.ProjectInformation;
        if (info is null)
        {
            return;
        }

        Add(table, info.ClientName, Aliases.Client);
        Add(table, info.Name, Aliases.Project);
        Add(table, info.Number, Aliases.Project);
        AddAddress(table, info.Address);
        Add(table, info.BuildingName, Aliases.Location);
        Add(table, info.Author, Aliases.Person);
        Add(table, info.OrganizationName, Aliases.Company);
        Add(table, info.OrganizationDescription, Aliases.Text);
        Add(table, info.IssueDate, Aliases.Text);
        Add(table, info.Status, Aliases.Text);

        // Every other text parameter of Project Information (shared and project parameters).
        foreach (Parameter parameter in info.Parameters)
        {
            if (parameter.StorageType == StorageType.String && parameter.HasValue)
            {
                Add(table, parameter.AsString(), Aliases.Text);
            }
        }
    }

    // Registers what one element reveals: the people of a sheet title block, the parties of a revision, the file of a link.
    private static void HarvestElement(AliasTable table, Element element)
    {
        switch (element)
        {
            case ViewSheet sheet:
                foreach (BuiltInParameter field in SheetPeopleFields)
                {
                    Add(table, sheet.get_Parameter(field)?.AsString(), Aliases.Person);
                }

                break;
            case Revision revision:
                AddParty(table, revision.IssuedBy);
                AddParty(table, revision.IssuedTo);
                break;
            case RevitLinkType or CADLinkType:
                Add(table, element.Name, Aliases.File);
                AddFileName(table, FileNameOfLink(element));
                break;
            case ImageType image:
                Add(table, element.Name, Aliases.File);
                AddFileName(table, image.Path);
                break;
        }
    }

    private static string? FileNameOfLink(Element linkType)
    {
        Document document = linkType.Document;
        if (!ExternalFileUtils.IsExternalFileReference(document, linkType.Id))
        {
            return null;
        }

        ExternalFileReference reference = ExternalFileUtils.GetExternalFileReference(document, linkType.Id);
        return ModelPathUtils.ConvertModelPathToUserVisiblePath(reference.GetAbsolutePath());
    }

    // The file name without its folder, with and without the extension (texts often show only one of them).
    private static void AddFileName(AliasTable table, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string name = path!.Replace('/', '\\');
        int slash = name.LastIndexOf('\\');
        if (slash >= 0)
        {
            name = name.Substring(slash + 1);
        }

        Add(table, name, Aliases.File);

        // The name without its extension is also a sensitive value, unless it is short or an ordinary word ("Plan", "Site").
        string stem = Path.GetFileNameWithoutExtension(name);
        if (Path.GetExtension(name).Length > 0 && stem.Length >= 4 && !PartyNameClassifier.IsBuildingWord(stem))
        {
            Add(table, stem, Aliases.File);
        }
    }

    private static void AddParty(AliasTable table, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            Add(table, value, PartyNameClassifier.CategoryOf(value!.Trim()));
        }
    }

    // Worksharing: the workset owners are people, the central model path (and its user folder) identifies the project.
    private static void HarvestWorksharing(AliasTable table, Document document)
    {
        if (!document.IsWorkshared)
        {
            return;
        }

        foreach (Workset workset in new FilteredWorksetCollector(document).OfKind(WorksetKind.UserWorkset))
        {
            Add(table, workset.Owner, Aliases.Person);
        }

        ModelPath? central = document.GetWorksharingCentralModelPath();
        if (central is null)
        {
            return;
        }

        string path = ModelPathUtils.ConvertModelPathToUserVisiblePath(central);
        Add(table, path, Aliases.Path);
        Add(table, UserFolderOf(path), Aliases.Person);
    }

    // The segment after a "Users" folder of a local or network path (C:\Users\name\..., \\server\Users\name\...), or null.
    internal static string? UserFolderOf(string path)
    {
        string[] segments = path.Replace('/', '\\').Split(['\\'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 1 < segments.Length; i++)
        {
            if (string.Equals(segments[i], "Users", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(segments[i + 1], "Public", StringComparison.OrdinalIgnoreCase))
            {
                return segments[i + 1];
            }
        }

        return null;
    }

    private static void Add(AliasTable table, string? value, string category)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        string trimmed = value!.Trim();
        if (Placeholders.Contains(trimmed))
        {
            return;
        }

        _ = table.GetOrAdd(trimmed, category);
    }

    // The whole address, and each of its lines (addresses are often written on several lines).
    private static void AddAddress(AliasTable table, string? address)
    {
        Add(table, address, Aliases.Address);
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        foreach (string line in address!.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            Add(table, line, Aliases.Address);
        }
    }

    private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        Document document = e.GetDocument();
        if (document.IsLinked)
        {
            return;
        }

        // Main thread, inside Revit's event: harvest the touched elements only (new values; the table never forgets).
        // Only the classes we look at are listed by Revit.
        AliasTable? table = null;
        foreach (ElementId id in e.GetAddedElementIds(ChangeFilter).Concat(e.GetModifiedElementIds(ChangeFilter)))
        {
            if (document.GetElement(id) is not { } element)
            {
                continue;
            }

            switch (element)
            {
                case ProjectInfo:
                    table ??= _tables.GetTable(ProjectKeyOf(document));
                    _ = Try(() => HarvestProjectInformation(table, document));
                    break;
                case Family family:
                    FamilyTextCache.Invalidate(document.CreationGUID, RevitElements.ToInt64(family.Id));
                    break;
                case FamilySymbol symbol:
                    if (symbol.Family is { } owner)
                    {
                        FamilyTextCache.Invalidate(document.CreationGUID, RevitElements.ToInt64(owner.Id));
                    }

                    break;
                default:
                    table ??= _tables.GetTable(ProjectKeyOf(document));
                    _ = TryHarvest(table, element);
                    break;
            }
        }
    }

    private void OnDocumentClosing(object? sender, DocumentClosingEventArgs e)
    {
        FamilyTextCache.Evict(e.Document.CreationGUID);
        string id = DocumentResolver.GetId(e.Document);
        lock (_gate)
        {
            _ = _harvested.Remove(id);
        }
    }

    [LoggerMessage(EventId = 2202, Level = LogLevel.Warning, Message = "A sensitive value could not be harvested: {ExceptionType}.")]
    private static partial void LogHarvestFailed(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 2201, Level = LogLevel.Information, Message = "Sensitive values harvested for project {ProjectKey}: {NewCount} new in {ElapsedMs} ms.")]
    private static partial void LogHarvested(ILogger logger, string projectKey, int newCount, long elapsedMs);
}

/// <summary>Remembers the project of the last call, for errors that occur without a resolved document.</summary>
public sealed class ActiveProjectTracker
{
    private string? _key;
    private long _generation;

    /// <summary>Gets the last project key, or null.</summary>
    public string? Current => System.Threading.Volatile.Read(ref _key);

    /// <summary>Gets a counter that changes every time a call resolves a document (see <see cref="Set"/>).</summary>
    public long Generation => System.Threading.Interlocked.Read(ref _generation);

    /// <summary>Sets the current project key.</summary>
    /// <param name="key">The key.</param>
    public void Set(string key)
    {
        System.Threading.Volatile.Write(ref _key, key);
        _ = System.Threading.Interlocked.Increment(ref _generation);
    }
}
