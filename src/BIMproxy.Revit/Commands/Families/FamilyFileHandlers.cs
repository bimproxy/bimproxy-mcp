// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Families;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Families;

/// <summary>Shared helpers of the family file tools: allowed folders, family files, loaded families.</summary>
internal static class FamilyFileSupport
{
    /// <summary>File extension of a family file.</summary>
    public const string Extension = ".rfa";

    private const int MaxFiles = 20_000;
    private const int MaxDepth = 8;

    // Revit backup files: Name.0001.rfa.
    private static readonly Regex BackupFile = new(@"\.\d{4}\.rfa$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Gets the path of the type catalog of a family file: the .txt of the same name.</summary>
    public static string CatalogPath(string familyPath) => System.IO.Path.ChangeExtension(familyPath, TypeCatalog.Extension);

    /// <summary>Gets the allowed folders of the current settings.</summary>
    public static AllowedFolders Folders(ToolHandlerServices services) => new(services.Settings.Current.EffectiveFiles);

    /// <summary>Gets the names of the families loaded in a document (case-insensitive set).</summary>
    public static HashSet<string> LoadedFamilyNames(Document document)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var elementCollector1 = new FilteredElementCollector(document);
        foreach (Element family in elementCollector1.OfClass(typeof(Family)))
        {
            _ = names.Add(family.Name);
        }

        return names;
    }

    /// <summary>Lists the family files below a folder, skipping backups and link folders.</summary>
    public static List<string> EnumerateFamilyFiles(string root, out bool truncated)
    {
        truncated = false;
        var files = new List<string>();
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((root, 0));
        while (pending.Count > 0 && !truncated)
        {
            (string current, int depth) = pending.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(current, "*" + Extension))
                {
                    if (!file.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
                        || BackupFile.IsMatch(file)
                        || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    files.Add(file);
                    if (files.Count >= MaxFiles)
                    {
                        truncated = true;
                        break;
                    }
                }

                if (depth >= MaxDepth)
                {
                    continue;
                }

                foreach (string directory in Directory.EnumerateDirectories(current))
                {
                    // A link or junction could lead out of the allowed folder.
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                    {
                        pending.Push((directory, depth + 1));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be read is skipped; the others are still listed.
                continue;
            }
        }

        return files;
    }
}

/// <summary>Handler for <c>list_family_files</c>.</summary>
public sealed class ListFamilyFilesHandler : RevitToolHandler<ListFamilyFilesRequest, Page<FamilyFileInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ListFamilyFilesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => FamilyTools.ListFamilyFiles;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListFamilyFilesRequest> RequestTypeInfo => ContractsJsonContext.Default.ListFamilyFilesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<FamilyFileInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageFamilyFileInfo;

    /// <inheritdoc />
    protected override Page<FamilyFileInfo> Execute(ToolCall<ListFamilyFilesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        AllowedFolders folders = FamilyFileSupport.Folders(Services);
        string root = folders.Resolve(toolCall.Request.Folder, toolCall.Request.Subfolder, requireWrite: false, toolCall.Egress);
        if (!Directory.Exists(root))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The folder does not exist on disk.",
                "Check the folder in the BIMproxy settings, or the subfolder name.");
        }

        List<string> files = FamilyFileSupport.EnumerateFamilyFiles(root, out bool truncated);
        if (truncated)
        {
            toolCall.Warn("file_limit", "The folder holds more family files than the limit: the list is cut. Use 'subfolder' or 'nameContains'.");
        }

        string? filter = string.IsNullOrWhiteSpace(toolCall.Request.NameContains) ? null : toolCall.Request.NameContains!.Trim();
        HashSet<string> loaded = FamilyFileSupport.LoadedFamilyNames(toolCall.Document.Document);
        var entries = new List<(AllowedPath Path, string Name, long Size, bool Catalog)>(files.Count);
        foreach (string file in files)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(file);
            // Matched on the file name as the AI sees it (aliases): a piece of a hidden value matches nothing.
            if (!TextOracleGuard.VisibleContains(toolCall.Egress, name, filter))
            {
                continue;
            }

            if (folders.ToRelative(file) is not { } relative)
            {
                continue;
            }

            entries.Add((relative, name, new FileInfo(file).Length, File.Exists(FamilyFileSupport.CatalogPath(file))));
        }

        entries.Sort((a, b) => string.CompareOrdinal(a.Path.RelativePath, b.Path.RelativePath));
        return Paginator.Paginate(entries, window, e => new FamilyFileInfo(
            _text.Create(e.Path.Alias, DataClass.Technical),
            _text.Create(e.Path.RelativePath, DataClass.Technical),
            _text.Create(e.Name, DataClass.Technical),
            e.Size,
            loaded.Contains(e.Name),
            e.Catalog));
    }
}

/// <summary>
/// Handler for <c>load_family</c> (families, Write): loads a .rfa from an allowed folder (all its types or some of them) or an
/// open family document.
/// </summary>
public sealed class LoadFamilyHandler : RevitWriteHandler<LoadFamilyRequest, LoadFamilyResult>
{
    private readonly ModelTextFactory _text;
    private bool _overwritten;

    /// <summary>Initializes a new instance.</summary>
    public LoadFamilyHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => FamilyTools.LoadFamily;

    /// <inheritdoc />
    protected override JsonTypeInfo<LoadFamilyRequest> RequestTypeInfo => ContractsJsonContext.Default.LoadFamilyRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<LoadFamilyResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultLoadFamilyResult;

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecord => !_overwritten;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<LoadFamilyRequest> context)
    {
        Prepared prepared = Prepare(context);
        int created = prepared.Existing is null ? 1 : 0;
        if (prepared.Types is { } types)
        {
            created += types.Count - prepared.ReplacedTypes;
        }

        string summary = prepared.Source is not null
            ? (prepared.Existing is null ? "Load an open family document." : "Reload a family from an open family document.")
            : prepared.Types is not null
                ? "Load types of a family file."
                : prepared.Existing is null ? "Load a family file." : "Replace a loaded family by its file.";
        return new WritePlan(
            CreateCount: created,
            ModifyCount: prepared.Replaces ? 1 : 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary,
            AlwaysConfirm: prepared.Replaces);
    }

    /// <inheritdoc />
    protected override LoadFamilyResult Apply(WriteContext<LoadFamilyRequest> context)
    {
        _overwritten = false;
        Document document = context.Document.Document;
        Prepared prepared = Prepare(context);
        if (context.IsDryRun)
        {
            IReadOnlyList<string>? available = prepared.Source is null ? AvailableTypes(document, prepared) : null;
            return new LoadFamilyResult(
                prepared.Existing is null ? null : RevitElements.ToRef(prepared.Existing),
                _text.Create(prepared.Name, DataClass.Technical),
                prepared.Replaces,
                [],
                available?.Select(t => _text.Create(t, DataClass.Technical)).ToList());
        }

        Family family = prepared.Types is not null ? LoadTypes(context, prepared) : LoadWhole(context, prepared);

        // A transaction that commits keeps the call's group (LoadFamily made its own).
        context.Transaction("BIMproxy: load family", () => { });

        _overwritten = prepared.Replaces;
        if (prepared.Existing is null)
        {
            context.RecordCreated(family);
        }
        else
        {
            context.RecordModified(family);
        }

        bool closed = false;
        if (prepared.Source is { } source && context.Request.CloseSource == true)
        {
            closed = source.Close(false);
        }

        var types = new List<LoadedFamilyType>();
        foreach (ElementId id in family.GetFamilySymbolIds())
        {
            if (document.GetElement(id) is FamilySymbol symbol)
            {
                types.Add(new LoadedFamilyType(RevitElements.ToRef(symbol), _text.Create(symbol.Name, DataClass.Technical)));
            }
        }

        return new LoadFamilyResult(RevitElements.ToRef(family), _text.Create(prepared.Name, DataClass.Technical), _overwritten, types, SourceClosed: closed);
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<LoadFamilyRequest> context, WriteChangeSnapshot changes)
    {
        if (context.IsDryRun)
        {
            return UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun);
        }

        return _overwritten
            ? UndoAvailability.Unavailable("a replaced family is restored with Ctrl+Z in Revit")
            : base.BuildUndoHook(context, changes);
    }

    private static Family LoadWhole(WriteContext<LoadFamilyRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        var options = new LoadOptions(context.Request.OverwriteParameterValues == true);

        // The path overload Document.LoadFamily(string, ...) returns false without a reason inside the call's TransactionGroup,
        // whereas this one works and reports Revit's exception text.
        Family? family = null;
        string? revitReason = null;
        Exception? revitException = null;
        try
        {
            if (prepared.Source is { } source)
            {
                family = source.LoadFamily(document, options);
            }
            else
            {
                Document familyDocument = document.Application.OpenDocumentFile(prepared.FullPath);
                try
                {
                    family = familyDocument.IsFamilyDocument ? familyDocument.LoadFamily(document, options) : null;
                    revitReason = familyDocument.IsFamilyDocument ? null : "the file is not a family document.";
                }
                finally
                {
                    _ = familyDocument.Close(false);
                }
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            // RevitMessage masks the local paths Revit's message can hold.
            family = null;
            revitReason = RevitMessage.Of(ex);
            revitException = ex;
        }

        if (family is not null)
        {
            return family;
        }

        if (prepared.Existing is null || revitReason is not null)
        {
            string message = revitReason is null ? "Revit could not load this family." : "Revit could not load this family: " + revitReason;
            string hint = prepared.Source is null
                ? "Check that the file is a valid family (.rfa) saved by a Revit version that can be opened here."
                : "Check that the family can be loaded into this document (category, kind of family).";
            throw revitException is null
                ? new BimproxyException(ErrorCodes.RevitFailure, message, hint)
                : new BimproxyException(ErrorCodes.RevitFailure, message, hint, revitException);
        }

        context.Warn("family_unchanged", "The family is identical to the one already loaded: nothing changed.");
        return prepared.Existing;
    }

    private static Family LoadTypes(WriteContext<LoadFamilyRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        IReadOnlyList<string> available = AvailableTypes(document, prepared);
        string[] missing = prepared.Types!.Where(t => !available.Contains(t, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (missing.Length > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Some 'types' are neither in the type catalog nor in the family file.",
                "Use names listed in availableTypes (dry run).",
                ErrorDetails.Technical(("missing", string.Join(", ", missing)), ("availableTypes", string.Join(", ", available.Take(50)))));
        }

        var options = new LoadOptions(context.Request.OverwriteParameterValues == true);
        Family? family = prepared.Existing;
        foreach (string type in prepared.Types!)
        {
            FamilySymbol? symbol = null;
            bool loaded = context.Transaction("BIMproxy: load family type", () => document.LoadFamilySymbol(prepared.FullPath, type, options, out symbol));
            if (!loaded && !prepared.ExistingTypes.Contains(type))
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit could not load a type of this family.",
                    "Check the type catalog with the user, or load the whole family without 'types'.",
                    ErrorDetails.Technical(("type", type)));
            }

            family ??= symbol?.Family;
        }

        family ??= FindFamily(document, prepared.Name);
        return family ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit loaded no type of this family.", "Load the whole family without 'types'.");
    }

    // The types of the catalog next to the file, or the types stored in the file.
    private static IReadOnlyList<string> AvailableTypes(Document document, Prepared prepared)
    {
        if (prepared.CatalogTypes is { } catalog)
        {
            return catalog;
        }

        try
        {
            Document familyDocument = document.Application.OpenDocumentFile(prepared.FullPath);
            try
            {
                var names = new List<string>();
                if (familyDocument.IsFamilyDocument)
                {
                    foreach (FamilyType type in familyDocument.FamilyManager.Types)
                    {
                        if (!string.IsNullOrWhiteSpace(type.Name))
                        {
                            names.Add(type.Name);
                        }
                    }
                }

                return names;
            }
            finally
            {
                _ = familyDocument.Close(false);
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not open this family file to read its types: " + RevitMessage.Of(ex),
                "Check that the file is a valid family (.rfa) saved by a Revit version that can be opened here.",
                ex);
        }
    }

    private Prepared Prepare(WriteContext<LoadFamilyRequest> context)
    {
        LoadFamilyRequest request = context.Request;
        if (request.OverwriteParameterValues == true && request.Overwrite != true)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'overwriteParameterValues' only applies with 'overwrite': true.",
                "Remove 'overwriteParameterValues', or pass 'overwrite': true to replace the family.");
        }

        Prepared prepared = string.IsNullOrWhiteSpace(request.FamilyDocumentId)
            ? PrepareFile(context)
            : PrepareSource(context);
        if (prepared.Replaces && request.Overwrite != true)
        {
            string hint = prepared.Existing is not null && prepared.Types is null
                ? string.Format(CultureInfo.InvariantCulture, "Pass 'overwrite': true (with confirm) to replace it, or use the loaded family (element {0}).", RevitElements.ToInt64(prepared.Existing.Id))
                : "Pass 'overwrite': true (with confirm) to replace the loaded types, or leave them out of 'types'.";
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                prepared.Types is null ? "A family with this name is already loaded." : "Some of these types are already loaded.",
                hint);
        }

        return prepared;
    }

    private Prepared PrepareFile(WriteContext<LoadFamilyRequest> context)
    {
        LoadFamilyRequest request = context.Request;
        if (string.IsNullOrWhiteSpace(request.Folder) || string.IsNullOrWhiteSpace(request.Path))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Say what to load: 'folder' and 'path' of a family file, or 'familyDocumentId'.",
                "Use a 'path' returned by list_family_files, or the documentId of an open family document.");
        }

        if (request.CloseSource == true)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'closeSource' only applies with 'familyDocumentId'.", "Remove 'closeSource'.");
        }

        string full = FamilyFileSupport.Folders(Services).ResolveFile(request.Folder, request.Path, context.Egress);
        if (!full.EndsWith(FamilyFileSupport.Extension, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The path does not point to an existing family file (.rfa) in this folder.",
                "Use a 'path' returned by list_family_files.");
        }

        string name = System.IO.Path.GetFileNameWithoutExtension(full);
        Family? existing = FindFamily(context.Document.Document, name);
        string catalogPath = FamilyFileSupport.CatalogPath(full);
        IReadOnlyList<string>? catalog = File.Exists(catalogPath) ? TypeCatalog.ReadTypeNames(TypeCatalog.Decode(File.ReadAllBytes(catalogPath))) : null;
        if (request.Types is null)
        {
            return new Prepared(full, name, existing, null, Types: null, catalog, ExistingTypes: EmptyNames, ReplacedTypes: 0, Replaces: existing is not null);
        }

        List<string> types = request.Types.Select(t => (t ?? string.Empty).Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (types.Count == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'types' holds no type name.", "Pass type names, or omit 'types' to load the whole family.");
        }

        if (catalog is not null)
        {
            string[] unknown = types.Where(t => !catalog.Contains(t, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (unknown.Length > 0)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Some 'types' are not in the type catalog of this family.",
                    "Use names of the catalog (dry run: availableTypes).",
                    ErrorDetails.Technical(("missing", string.Join(", ", unknown)), ("availableTypes", string.Join(", ", catalog.Take(50)))));
            }
        }

        var loadedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existing is not null)
        {
            foreach (ElementId id in existing.GetFamilySymbolIds())
            {
                if (context.Document.Document.GetElement(id) is FamilySymbol symbol)
                {
                    _ = loadedTypes.Add(symbol.Name);
                }
            }
        }

        int replaced = types.Count(loadedTypes.Contains);
        return new Prepared(full, name, existing, null, types, catalog, loadedTypes, replaced, Replaces: replaced > 0);
    }

    private static Prepared PrepareSource(WriteContext<LoadFamilyRequest> context)
    {
        LoadFamilyRequest request = context.Request;
        if (!string.IsNullOrWhiteSpace(request.Folder) || !string.IsNullOrWhiteSpace(request.Path) || request.Types is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'familyDocumentId' replaces 'folder', 'path' and 'types'.",
                "Pass either an open family document, or a family file.");
        }

        Document target = context.Document.Document;
        Document? source = null;
        foreach (Document open in target.Application.Documents)
        {
            if (!open.IsLinked && string.Equals(DocumentResolver.GetId(open), request.FamilyDocumentId, StringComparison.Ordinal))
            {
                source = open;
                break;
            }
        }

        if (source is null || !source.IsFamilyDocument)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                source is null ? "No open document has this 'familyDocumentId'." : "'familyDocumentId' is not a family document.",
                "Pass the documentId of an open family document (list_documents, open_document, edit_family 'open').");
        }

        if (source.Equals(target))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A family document cannot be loaded into itself.", "Target the project (or family) to load it into with 'documentId'.");
        }

        if (request.CloseSource == true)
        {
            // A copy opened from the project (edit_family 'open') has no file of its own: its changes are in the load.
            if (source.IsModified && !string.IsNullOrEmpty(source.PathName) && File.Exists(source.PathName))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The family document has unsaved changes and a file: closing it would lose them.",
                    "Save it first with save_document, or omit 'closeSource'.");
            }

            if (context.Call.Application.ActiveUIDocument?.Document is { } active && active.Equals(source))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The family document is the one shown in Revit: add-ins cannot close it.", "Omit 'closeSource' and use close_document.");
            }
        }

        string title = source.Title ?? string.Empty;
        string name = title.EndsWith(FamilyFileSupport.Extension, StringComparison.OrdinalIgnoreCase) ? title.Substring(0, title.Length - FamilyFileSupport.Extension.Length) : title;
        Family? existing = FindFamily(target, name);
        return new Prepared(string.Empty, name, existing, source, Types: null, CatalogTypes: null, EmptyNames, ReplacedTypes: 0, Replaces: existing is not null);
    }

    private static Family? FindFamily(Document document, string name)
    {
        using var collector = new FilteredElementCollector(document);
        return collector
            .OfClass(typeof(Family))
            .Cast<Family>()
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly HashSet<string> EmptyNames = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Prepared(
        string FullPath,
        string Name,
        Family? Existing,
        Document? Source,
        IReadOnlyList<string>? Types,
        IReadOnlyList<string>? CatalogTypes,
        HashSet<string> ExistingTypes,
        int ReplacedTypes,
        bool Replaces);

    private sealed class LoadOptions : IFamilyLoadOptions
    {
        private readonly bool _overwriteParameterValues;

        public LoadOptions(bool overwriteParameterValues)
        {
            _overwriteParameterValues = overwriteParameterValues;
        }

        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = _overwriteParameterValues;
            return true;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
        {
            source = FamilySource.Family;
            overwriteParameterValues = _overwriteParameterValues;
            return true;
        }
    }
}
