// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Documents;

/// <summary>Classes of the place where a document file lives (never a path).</summary>
public static class DocumentPathClasses
{
    /// <summary>Never saved: no file yet.</summary>
    public const string Unsaved = "unsaved";

    /// <summary>A local drive.</summary>
    public const string Disk = "disk";

    /// <summary>A shared network folder (UNC).</summary>
    public const string Network = "network";

    /// <summary>Autodesk cloud storage.</summary>
    public const string Cloud = "cloud";
}

/// <summary>Role of a workshared document.</summary>
public static class DocumentWorksharingRoles
{
    /// <summary>The central model itself.</summary>
    public const string Central = "central";

    /// <summary>A local copy that synchronizes with a central model.</summary>
    public const string Local = "local";

    /// <summary>Detached from its central model.</summary>
    public const string Detached = "detached";
}

/// <summary>What the file tools know about a document before saving it.</summary>
/// <param name="IsCloud">Whether the model is stored in the cloud.</param>
/// <param name="IsReadOnly">Whether Revit reports the document as read-only.</param>
/// <param name="HasPath">Whether the document was saved to a file before.</param>
/// <param name="IsWorkshared">Whether worksharing is enabled.</param>
/// <param name="IsDetached">Whether the workshared document is detached from its central model.</param>
/// <param name="PathIsCentralModel">Whether the path of a detached document is the path of its central model.</param>
public sealed record DocumentSaveFacts(bool IsCloud, bool IsReadOnly, bool HasPath, bool IsWorkshared, bool IsDetached, bool PathIsCentralModel = false)
{
    /// <summary>Gets whether the document synchronizes with a central model (saving it is a team action).</summary>
    public bool SynchronizesWithCentral => IsWorkshared && !IsDetached;
}

/// <summary>What the file tools know about a file before opening it.</summary>
/// <param name="Extension">Extension of the file, with the dot.</param>
/// <param name="AlreadyOpen">Whether a document with this file is already open.</param>
/// <param name="IsSavedInLaterVersion">Whether the file was saved by a newer Revit than the running one.</param>
/// <param name="IsSavedInCurrentVersion">Whether the file was saved by the running Revit version.</param>
/// <param name="IsWorkshared">Whether the file is workshared.</param>
/// <param name="IsLocalCopy">Whether the file is a local copy of a central model (or is becoming a central model).</param>
/// <param name="DetachRequested">The caller's choice, null for the default.</param>
public sealed record OpenFileFacts(
    string Extension,
    bool AlreadyOpen,
    bool IsSavedInLaterVersion,
    bool IsSavedInCurrentVersion,
    bool IsWorkshared,
    bool IsLocalCopy,
    bool? DetachRequested);

/// <summary>How a file will be opened.</summary>
public sealed record OpenPlan(bool Detach, bool UpgradeInMemory);

/// <summary>What the file tools know about a document before closing it.</summary>
/// <param name="IsLinked">Whether the document is a link of another one.</param>
/// <param name="IsActive">Whether the document is the one shown in Revit.</param>
/// <param name="IsModified">Whether the document has unsaved changes.</param>
/// <param name="DiscardChanges">Whether the caller accepts to lose the unsaved changes.</param>
/// <param name="CanActivateAnother">Whether another open document can be shown first (it has a file).</param>
/// <param name="OtherDocumentCount">Number of other open documents.</param>
public sealed record CloseFacts(bool IsLinked, bool IsActive, bool IsModified, bool DiscardChanges, bool CanActivateAnother, int OtherDocumentCount);

/// <summary>Pure safety rules of the document file tools (save, checkpoint, open): what is refused, how files are named.</summary>
public static class DocumentSessionRules
{
    /// <summary>Extension of Revit project files.</summary>
    public const string ProjectExtension = ".rvt";

    private const int MaxNameLength = 100;
    private const int MaxCheckpointNameLength = 60;

    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>Gives the place class of a document file.</summary>
    public static string ClassifyPath(string? pathName, bool isCloud)
    {
        if (isCloud)
        {
            return DocumentPathClasses.Cloud;
        }

        if (string.IsNullOrWhiteSpace(pathName))
        {
            return DocumentPathClasses.Unsaved;
        }

        return pathName!.StartsWith("\\\\", StringComparison.Ordinal) ? DocumentPathClasses.Network : DocumentPathClasses.Disk;
    }

    /// <summary>Gives the worksharing role of a document.</summary>
    /// <param name="isWorkshared">Whether worksharing is enabled</param>
    /// <param name="isDetached">Whether the document is detached</param>
    /// <param name="isCentralFile">Whether the document is the central model itself</param>
    /// <returns>One of <see cref="DocumentWorksharingRoles"/>, or null when not workshared</returns>
    public static string? GetWorksharingRole(bool isWorkshared, bool isDetached, bool isCentralFile)
    {
        if (!isWorkshared)
        {
            return null;
        }

        if (isDetached)
        {
            return DocumentWorksharingRoles.Detached;
        }

        return isCentralFile ? DocumentWorksharingRoles.Central : DocumentWorksharingRoles.Local;
    }

    /// <summary>Checks that a document may be saved to its own file, or throws the refusal.</summary>
    public static void EnsureCanSave(DocumentSaveFacts facts)
    {
        if (facts is null)
        {
            throw new ArgumentNullException(nameof(facts));
        }

        EnsureNotCloudOrCentral(facts);
        if (facts.IsReadOnly)
        {
            throw new BimproxyException(
                ErrorCodes.DocumentReadOnly,
                "The document is read-only: it cannot be saved to its own file.",
                "Ask the user why it is read-only. 'save_as' under another name is possible if the user agrees.");
        }

        if (facts.IsDetached && (!facts.HasPath || facts.PathIsCentralModel))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The document is detached from its central model and has no file of its own: saving would write over the central model.",
                "Use mode 'save_as' with a folder alias and a new file name.");
        }

        if (!facts.HasPath)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The document was never saved: it has no file to save to.",
                "Use mode 'save_as' with a folder alias and a file name.");
        }
    }

    /// <summary>Checks that a document may be saved under a new name, or throws the refusal.</summary>
    public static void EnsureCanSaveAs(DocumentSaveFacts facts)
    {
        if (facts is null)
        {
            throw new ArgumentNullException(nameof(facts));
        }

        EnsureNotCloudOrCentral(facts);
    }

    /// <summary>Checks that worksharing may be enabled on a document, or throws the refusal.</summary>
    /// <param name="facts">What is known about the document</param>
    /// <param name="canEnable">Whether Revit says worksharing can be enabled on it</param>
    public static void EnsureCanEnableWorksharing(DocumentSaveFacts facts, bool canEnable)
    {
        if (facts is null)
        {
            throw new ArgumentNullException(nameof(facts));
        }

        if (facts.IsWorkshared)
        {
            throw Invalid("Worksharing is already enabled on this document.", "Nothing to do. Use list_worksets to see its worksets.");
        }

        if (facts.IsCloud)
        {
            throw Invalid(
                "This is a cloud model: enabling cloud worksharing needs the cloud API, which BIMproxy does not use.",
                "Ask the user to enable worksharing in Revit (Collaborate tab).");
        }

        if (facts.IsReadOnly)
        {
            throw new BimproxyException(
                ErrorCodes.DocumentReadOnly,
                "The document is read-only: worksharing cannot be enabled.",
                "Ask the user why it is read-only.");
        }

        if (!canEnable)
        {
            throw Invalid(
                "Revit does not allow worksharing on this document now (a family, a link, or a mode that blocks it).",
                "Ask the user to enable worksharing in Revit.");
        }
    }

    /// <summary>Checks that a document may be copied as a checkpoint, or throws the refusal.</summary>
    public static void EnsureCanCheckpoint(DocumentSaveFacts facts)
    {
        if (facts is null)
        {
            throw new ArgumentNullException(nameof(facts));
        }

        if (facts.IsCloud)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A cloud model has no local file to copy.",
                "Ask the user to download or save a copy of the model themselves.");
        }

        if (facts.IsWorkshared)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A copy of the file of a workshared model is not a valid model: BIMproxy does not make one.",
                "Ask the user to save a copy with Revit (Save As, then detach) or to rely on the central model's backups.");
        }

        if (!facts.HasPath)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The document was never saved: there is no file to copy.",
                "Ask the user to save the model first, or use save_document with mode 'save_as'.");
        }
    }

    /// <summary>Extension of Revit family files.</summary>
    public const string FamilyExtension = ".rfa";

    /// <summary>Extension of Revit project template files.</summary>
    public const string TemplateExtension = ".rte";

    /// <summary>Checks that a file extension is the one of a Revit project or family, or throws the refusal.</summary>
    public static void EnsureOpenableFileExtension(string? extension)
    {
        if (!string.Equals(extension, ProjectExtension, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(extension, FamilyExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Only Revit project files (.rvt) and family files (.rfa) can be opened.",
                "Pass the relative path of a .rvt or .rfa file below the folder alias. To start from a template use new_document.");
        }
    }

    /// <summary>Checks that a file extension is the one of a Revit project template, or throws the refusal.</summary>
    public static void EnsureTemplateFileExtension(string? extension)
    {
        if (!string.Equals(extension, TemplateExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Only Revit project templates (.rte) can start a new project.",
                "Pass the relative path of a .rte file below the folder alias, or omit it to use Revit's default template.");
        }
    }

    /// <summary>Decides how a document is closed, or throws the refusal.</summary>
    /// <param name="facts">What is known about the document</param>
    /// <returns>True when another document must be shown before the close</returns>
    public static bool PlanClose(CloseFacts facts)
    {
        if (facts is null)
        {
            throw new ArgumentNullException(nameof(facts));
        }

        if (facts.IsLinked)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A linked document is closed by unloading the link, not by closing it.",
                "Use manage_links to unload the link.");
        }

        if (facts.IsModified && !facts.DiscardChanges)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The document has unsaved changes: closing it would lose them.",
                "Save it first with save_document, or pass 'discardChanges': true after the user agreed to lose them.");
        }

        if (!facts.IsActive)
        {
            return false;
        }

        if (facts.OtherDocumentCount == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This is the only open document: Revit does not let add-ins close the document that is shown.",
                "Open another document first (open_document or new_document), or ask the user to close it.");
        }

        if (!facts.CanActivateAnother)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The document is shown and no other open document has a file to switch to: Revit does not let add-ins close it.",
                "Open a saved document first (open_document), or ask the user to close it.");
        }

        return true;
    }

    /// <summary>Gets whether <see cref="EnsureCanSave"/> would accept a document.</summary>
    public static bool CanSave(DocumentSaveFacts facts)
    {
        if (facts is null)
        {
            throw new ArgumentNullException(nameof(facts));
        }

        return !facts.IsCloud && !facts.SynchronizesWithCentral && !facts.IsReadOnly && facts.HasPath && !(facts.IsDetached && facts.PathIsCentralModel);
    }

    /// <summary>Decides how a file is opened, or throws the refusal.</summary>
    public static OpenPlan PlanOpen(OpenFileFacts facts)
    {
        if (facts is null)
        {
            throw new ArgumentNullException(nameof(facts));
        }

        EnsureOpenableFileExtension(facts.Extension);
        if (facts.AlreadyOpen)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This file is already open in Revit.",
                "Use list_documents to find it and pass its documentId.");
        }

        if (facts.IsSavedInLaterVersion)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The file was saved by a newer version of Revit than the one running: it cannot be opened.",
                "Ask the user to open it with the newer Revit, or to export it for this version.");
        }

        bool detach = false;
        if (facts.IsWorkshared && !string.Equals(facts.Extension, FamilyExtension, StringComparison.OrdinalIgnoreCase))
        {
            if (facts.IsLocalCopy)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "This file is a local copy of a central model: opening it would attach to the central model.",
                    "BIMproxy never attaches to a central model. Ask the user to open it in Revit, or open the central file detached.");
            }

            if (facts.DetachRequested == false)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A workshared file is never opened attached to its central model by BIMproxy.",
                    "Omit 'detachFromCentral' (default true) to open it detached, or ask the user to open it in Revit.");
            }

            detach = true;
        }

        return new OpenPlan(detach, UpgradeInMemory: !facts.IsSavedInCurrentVersion);
    }

    /// <summary>Validates a model file name and gives it with the <c>.rvt</c> extension.</summary>
    public static string NormalizeModelFileName(string? fileName) => NormalizeFileName(fileName, ProjectExtension);

    /// <summary>Validates a family file name and gives it with the <c>.rfa</c> extension.</summary>
    public static string NormalizeFamilyFileName(string? fileName) => NormalizeFileName(fileName, FamilyExtension);

    private static string NormalizeFileName(string? fileName, string ownExtension)
    {
        string name = (fileName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            throw Invalid("A file name is required.", "Pass 'fileName', for example 'Block-A-2026-11-30'.");
        }

        if (name.EndsWith(ownExtension, StringComparison.OrdinalIgnoreCase))
        {
            name = name.Substring(0, name.Length - ownExtension.Length);
        }

        if (name.Length == 0 || name.Length > MaxNameLength)
        {
            throw Invalid("The file name must have 1 to " + MaxNameLength.ToString(CultureInfo.InvariantCulture) + " characters.", "Choose a shorter file name.");
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0)
        {
            throw Invalid("The file name contains characters that file names cannot have, or a folder separator.", "Pass a plain file name; use 'subfolder' for folders.");
        }

        if (name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal))
        {
            throw Invalid("A file name cannot start or end with a dot, or end with a space.", "Choose another file name.");
        }

        string stem = name.Split('.')[0].Trim();
        if (ReservedNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            throw Invalid("This file name is reserved by Windows.", "Choose another file name.");
        }

        string extension = Path.GetExtension(name);
        if (string.Equals(extension, ProjectExtension, StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, FamilyExtension, StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, TemplateExtension, StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".rft", StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid("The file name has the extension of another kind of Revit file.", "Use a plain name, or '" + ownExtension + "'.");
        }

        return name + ownExtension;
    }

    /// <summary>Builds the file name of a checkpoint: the sanitized name, the UTC time and <c>.rvt</c>.</summary>
    /// <param name="name">Name given by the caller; null or empty gives <c>checkpoint</c></param>
    /// <param name="utcNow">Current UTC time</param>
    /// <returns>The file name with extension</returns>
    public static string CheckpointFileName(string? name, DateTimeOffset utcNow)
    {
        var builder = new StringBuilder();
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (char c in (name ?? string.Empty).Trim())
        {
            bool bad = Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' || c == ' ';
            char mapped = bad ? '-' : c;
            if (mapped == '-' && builder.Length > 0 && builder[builder.Length - 1] == '-')
            {
                continue;
            }

            _ = builder.Append(mapped);
        }

        string stem = builder.ToString().Trim('-', '.', ' ');
        if (stem.Length > MaxCheckpointNameLength)
        {
            stem = stem.Substring(0, MaxCheckpointNameLength).TrimEnd('-', '.', ' ');
        }

        if (stem.Length == 0 || ReservedNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            stem = "checkpoint";
        }

        return stem + "-" + utcNow.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ProjectExtension;
    }

    private static void EnsureNotCloudOrCentral(DocumentSaveFacts facts)
    {
        if (facts.IsCloud)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A cloud model is saved by synchronizing with the cloud: save_document does not do it.",
                "Use central_model 'synchronize' (the user must allow it), or ask the user to save the model in Revit.");
        }

        if (facts.SynchronizesWithCentral)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This workshared model synchronizes with a central model: saving it is a team action that save_document does not do.",
                "Use central_model 'synchronize' (the user must allow it and approve each call), or ask the user to synchronize in Revit.");
        }
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
