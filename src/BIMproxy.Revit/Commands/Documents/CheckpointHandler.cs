// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Content;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>
/// Handler for <c>checkpoint</c> (toolset documents, risk Write): <c>create</c> copies the last SAVED file of the document into the
/// user's checkpoints folder, <c>list</c> lists them. The open document is never touched and nothing is overwritten: Revit has no
/// API to save a copy, so the file on disk is copied byte for byte (never for workshared or cloud models, whose copies are not
/// valid models). Restoring is not offered: the user opens the copy.
/// </summary>
public sealed class CheckpointHandler : RevitToolHandler<CheckpointRequest, WriteResult<CheckpointResult>>
{
    private const int MaxListed = 200;
    private const int CopyBufferBytes = 1024 * 1024;

    // Revit backup files: Name.0001.rvt.
    private static readonly Regex BackupFile = new(@"\.\d{4}\.rvt$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CheckpointHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => DocumentFileTools.Checkpoint;

    /// <inheritdoc />
    protected override JsonTypeInfo<CheckpointRequest> RequestTypeInfo => ContractsJsonContext.Default.CheckpointRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CheckpointResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCheckpointResult;

    /// <inheritdoc />
    protected override WriteResult<CheckpointResult> Execute(ToolCall<CheckpointRequest> toolCall)
    {
        CheckpointRequest request = toolCall.Request;
        Document document = toolCall.Document.Document;
        AllowedFolders folders = DocumentFileSupport.Folders(Services);
        return request.Operation switch
        {
            CheckpointOperations.List => List(toolCall, folders, document),
            CheckpointOperations.Create => Create(toolCall, folders, document),
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown operation.", "Use 'create' or 'list'."),
        };
    }

    private WriteResult<CheckpointResult> List(ToolCall<CheckpointRequest> toolCall, AllowedFolders folders, Document document)
    {
        CheckpointRequest request = toolCall.Request;
        string directory = folders.Resolve(request.Folder, request.Subfolder, requireWrite: false, toolCall.Egress);
        if (!Directory.Exists(directory))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The folder does not exist on disk.",
                "Check the folder in the BIMproxy settings, or the subfolder name.");
        }

        var infos = new List<(DateTime Utc, CheckpointInfo Info)>();
        foreach (string file in Directory.EnumerateFiles(directory, "*" + DocumentSessionRules.ProjectExtension))
        {
            if (!file.EndsWith(DocumentSessionRules.ProjectExtension, StringComparison.OrdinalIgnoreCase) || BackupFile.IsMatch(file))
            {
                continue;
            }

            FileInfo info = new(file);
            infos.Add((info.LastWriteTimeUtc, ToInfo(folders, file, info.LastWriteTimeUtc, info.Length, writtenByBimproxy: false)));
        }

        List<CheckpointInfo> sorted = infos.OrderByDescending(i => i.Utc).Take(MaxListed).Select(i => i.Info).ToList();
        return DocumentFileSupport.Result(
            new CheckpointResult(CheckpointOperations.List, FolderText(folders, request.Folder, toolCall.Egress), null, sorted, document.IsModified),
            false,
            "List checkpoints.");
    }

    private WriteResult<CheckpointResult> Create(ToolCall<CheckpointRequest> toolCall, AllowedFolders folders, Document document)
    {
        CheckpointRequest request = toolCall.Request;
        DocumentSessionRules.EnsureCanCheckpoint(new DocumentSaveFacts(
            document.IsModelInCloud,
            document.IsReadOnly,
            !string.IsNullOrEmpty(document.PathName),
            document.IsWorkshared,
            document.IsDetached));

        string source = document.PathName;
        if (!File.Exists(source))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The file of the document is not on disk (moved, deleted or unreachable).",
                "Ask the user to save the model first.");
        }

        string root = folders.Resolve(request.Folder, null, requireWrite: true, toolCall.Egress);
        string directory = folders.Resolve(request.Folder, request.Subfolder, requireWrite: true, toolCall.Egress);
        if (!Directory.Exists(root))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The folder does not exist on disk.",
                "Check the folder in the BIMproxy settings.");
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string target = Path.Combine(directory, DocumentSessionRules.CheckpointFileName(request.Name, now));
        if (File.Exists(target) || Directory.Exists(target) || DocumentFileSupport.SamePath(target, source))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A checkpoint of that name and time already exists: nothing was written.",
                "Wait a second and retry, or choose another 'name'.");
        }

        long sourceLength = new FileInfo(source).Length;
        if (document.IsModified)
        {
            toolCall.Warn("unsaved_changes_not_included", "The document has unsaved changes: the checkpoint holds the last saved state only.");
        }

        if (request.DryRun)
        {
            return DocumentFileSupport.Result(
                new CheckpointResult(CheckpointOperations.Create, FolderText(folders, request.Folder, toolCall.Egress), ToInfo(folders, target, now.UtcDateTime, sourceLength, writtenByBimproxy: true), [], document.IsModified),
                true,
                "Copy the last saved file into the checkpoints folder.");
        }

        _ = Directory.CreateDirectory(directory);
        CopyWithoutOverwrite(source, target, toolCall.CancellationToken);
        FileInfo created = new(target);
        return DocumentFileSupport.Result(
            new CheckpointResult(CheckpointOperations.Create, FolderText(folders, request.Folder, toolCall.Egress), ToInfo(folders, target, created.LastWriteTimeUtc, created.Length, writtenByBimproxy: true), [], document.IsModified),
            false,
            "Copy the last saved file into the checkpoints folder.");
    }

    // The echo is the real alias of the folder found, never the string of the request; the egress filter renders it.
    private BIMproxy.Contracts.Model.ModelText FolderText(AllowedFolders folders, string? alias, EgressFilter egress) =>
        _text.Create(folders.Find(alias, egress).Alias, DataClass.Technical);

    private static void CopyWithoutOverwrite(string source, string target, System.Threading.CancellationToken cancellationToken)
    {
        string staging = target + ".part";
        bool completed = false;
        try
        {
            // The source is opened with the widest sharing: Revit keeps its own handle on the file.
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, CopyBufferBytes))
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferBytes))
            {
                byte[] buffer = new byte[CopyBufferBytes];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                }

                output.Flush(true);
            }

            if (File.Exists(target))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A checkpoint of that name appeared meanwhile: nothing was replaced.", "Retry with another 'name'.");
            }

            File.Move(staging, target);
            completed = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "The checkpoint could not be written: " + DocumentFileSupport.HidePaths(ex.Message, source, target, staging),
                "Check that the folder is writable, the disk has room and the model file is readable, then ask the user.");
        }
        finally
        {
            if (!completed && File.Exists(staging))
            {
                File.Delete(staging);
            }
        }
    }

    private CheckpointInfo ToInfo(AllowedFolders folders, string fullPath, DateTime utc, long size, bool writtenByBimproxy)
    {
        string relative = folders.ToRelative(fullPath)?.RelativePath ?? Path.GetFileName(fullPath);

        // A file BIMproxy just named is technical; a file found on disk carries a name the user or someone else chose (data class FilePath).
        BIMproxy.Contracts.Model.ModelText Text(string raw) => writtenByBimproxy
            ? _text.Create(raw, DataClass.Technical)
            : _text.Create(raw, DataClass.FilePath, Aliases.File);
        return new CheckpointInfo(
            Text(Path.GetFileNameWithoutExtension(fullPath)),
            Text(relative),
            DocumentFileSupport.FormatUtc(utc),
            size);
    }
}
