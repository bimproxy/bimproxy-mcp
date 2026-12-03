// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Vision;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;
using Microsoft.Extensions.Logging;
using Rect = System.Windows.Rect;

namespace BIMproxy.Revit.Vision;

/// <summary>The view a capture exports, prepared inside the rolled-back transaction group.</summary>
/// <param name="View">View or sheet to export.</param>
/// <param name="Description">Description returned to the AI.</param>
/// <param name="Direction">View direction of a 3D capture.</param>
/// <param name="SectionBox">Section box or section volume, in project coordinates.</param>
/// <param name="AlsoMask">Other views to mask (the views placed on a sheet).</param>
public sealed record PreparedView(View View, CapturedView Description, string? Direction = null, BoundingBox3D? SectionBox = null, IReadOnlyList<View>? AlsoMask = null);

/// <summary>
/// Runs a capture end to end (docs/adr/0019-vision.md): rolled-back transaction group, masking, export, local OCR
/// check, redaction, encoding. Main thread only.
/// </summary>
public sealed partial class ViewCapturer
{
    /// <summary>Default image width.</summary>
    public const int DefaultWidth = 1024;

    private const int MinWidth = 256;
    private const int MaxVisibleCategories = 20;

    private static readonly HashSet<BuiltInCategory> CountedAnnotationCategories =
    [
        BuiltInCategory.OST_Levels,
        BuiltInCategory.OST_Grids,
        BuiltInCategory.OST_Viewports,
    ];

    private static int _swept;

    private readonly OcrClient _ocr;
    private readonly ModelTextFactory _text;
    private readonly ILogger<ViewCapturer> _logger;
    private readonly ModelVersionTracker _versions;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="ocr">Local OCR client.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="versions">Model version tracker (captures leave no trace in the change history).</param>
    /// <param name="logger">Logger.</param>
    public ViewCapturer(OcrClient ocr, ModelTextFactory text, ModelVersionTracker versions, ILogger<ViewCapturer> logger)
    {
        _ocr = ocr;
        _text = text;
        _versions = versions;
        _logger = logger;
        SweepStaleFolders();
    }

    /// <summary>Validates the requested image width.</summary>
    /// <param name="width">Requested width, or null.</param>
    /// <returns>The width to use.</returns>
    public static int ValidateWidth(int? width)
    {
        int value = width ?? DefaultWidth;
        if (value < MinWidth || value > CaptureImageEncoder.MaxSide)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'width' must be between 256 and 2048 pixels.", "Retry with a width between 256 and 2048, or omit it (default 1024).");
        }

        return value;
    }

    /// <summary>Captures the view prepared by <paramref name="prepare"/> and attaches the image to the call.</summary>
    /// <typeparam name="TRequest">Arguments type.</typeparam>
    /// <param name="call">The tool call.</param>
    /// <param name="width">Validated image width.</param>
    /// <param name="prepare">Creates or selects the view, inside an open transaction of the rolled-back group.</param>
    /// <returns>The result data.</returns>
    public CaptureResult Capture<TRequest>(ToolCall<TRequest> call, int width, Func<Document, PreparedView> prepare)
    {
        Document document = call.Document.Document;
        if (document.IsLinked)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A linked model cannot be captured directly.", "Capture a view of the host model instead (omit 'documentId' or pass the host document id).");
        }

        bool protect = call.Egress.Level != PrivacyLevel.Open;
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMproxy", "tmp", "capture-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(folder);
        try
        {
            var masked = new SortedSet<string>(StringComparer.Ordinal);
            PreparedView prepared;
            IReadOnlyList<VisibleCategory> visible;
            string file;

            // The group is always rolled back: a scope that is never committed keeps its changes out of the history.
            using (_versions.BeginWriteScope(call.Document.Id))
            using (var group = new TransactionGroup(document, "BIMproxy: " + call.ToolName))
            {
                if (group.Start() != TransactionStatus.Started)
                {
                    throw new BimproxyException(ErrorCodes.ViewNotCapturable, "Revit refused to start the temporary transaction group of the capture.", "Check that the document is editable and no command is active in Revit, then retry once.");
                }

                try
                {
                    using (var transaction = new Transaction(document, "BIMproxy: prepare " + call.ToolName))
                    {
                        if (transaction.Start() != TransactionStatus.Started)
                        {
                            throw new BimproxyException(ErrorCodes.ViewNotCapturable, "Revit refused to prepare the view for the capture.", "Check that the view can be edited (not owned by another user in a workshared model), then retry once.");
                        }

                        Quiet(transaction);
                        prepared = prepare(document);
                        if (protect)
                        {
                            ViewMasker.Mask(document, prepared.View, masked);
                            foreach (View other in prepared.AlsoMask ?? [])
                            {
                                ViewMasker.Mask(document, other, masked);
                            }
                        }

                        if (transaction.Commit() != TransactionStatus.Committed)
                        {
                            throw new BimproxyException(ErrorCodes.ViewNotCapturable, "Revit refused to prepare the view for the capture.", "Check that the view can be edited (not owned by another user in a workshared model), then retry once.");
                        }
                    }

                    if (protect)
                    {
                        HideTextCarriers(document, prepared, masked);
                    }

                    call.CancellationToken.ThrowIfCancellationRequested();
                    visible = CountVisible(document, prepared.View);
                    file = Export(document, prepared.View, width, folder);
                }
                finally
                {
                    if (group.GetStatus() == TransactionStatus.Started)
                    {
                        _ = group.RollBack();
                    }
                }
            }

            OcrCheck ocr = new(OcrStatuses.Skipped, 0);
            var redactions = new List<Rect>();
            if (protect)
            {
                OcrReadResult read = _ocr.Read(file) ?? throw new BimproxyException(
                    ErrorCodes.CaptureBlocked,
                    "The image could not be checked for sensitive text on this computer, so it was not sent.",
                    "The local Windows OCR is unavailable. Tell the user; do not retry. Use the other read tools meanwhile.");

                // Fail-closed: skipped readings (small or vertical text) mean the check cannot be trusted. A complete
                // reading that finds no text is a clean pass (a view of bare geometry has none).
                if (read.Partial)
                {
                    throw new BimproxyException(
                        ErrorCodes.CaptureBlocked,
                        "The image could not be checked completely for sensitive text on this computer, so it was not sent.",
                        "The local OCR did not finish all its readings in time. Retry once with a smaller width, or use the other read tools; do not retry in a loop.");
                }

                IReadOnlyList<OcrLine> lines = read.Lines;
                IReadOnlyList<int> sensitive = call.Egress.FindSensitiveLines(lines.Select(l => l.Text).ToList());
                redactions.AddRange(sensitive.Select(i => new Rect(lines[i].X, lines[i].Y, lines[i].Width, lines[i].Height)));
                ocr = new OcrCheck(sensitive.Count == 0 ? OcrStatuses.Passed : OcrStatuses.Redacted, sensitive.Count);
            }

            EncodedImage image = CaptureImageEncoder.Encode(file, width, redactions);
            call.AttachImage(new ToolImage(image.Bytes, image.MimeType));
            return new CaptureResult(
                prepared.Description,
                prepared.Direction,
                prepared.SectionBox,
                new ImageFacts(image.Format, image.Width, image.Height, image.Bytes.Length),
                masked.ToList(),
                ocr,
                visible);
        }
        finally
        {
            DeleteFolder(folder);
        }
    }

    // Text drawn inside families is geometry. Opening a family needs a document with no open transaction: the prepare
    // transaction is committed (the group stays open), the families are checked, then a second transaction hides them.
    private static void HideTextCarriers(Document document, PreparedView prepared, SortedSet<string> masked)
    {
        List<View> views = [prepared.View, .. prepared.AlsoMask ?? []];
        IReadOnlyCollection<ElementId> carriers = FamilyTextScanner.FindInstancesCarryingText(document, views);
        if (carriers.Count == 0)
        {
            return;
        }

        using var transaction = new Transaction(document, "BIMproxy: hide text carriers " + prepared.View.Id);
        if (transaction.Start() != TransactionStatus.Started)
        {
            throw new BimproxyException(ErrorCodes.ViewNotCapturable, "Revit refused to prepare the view for the capture.", "Check that the view can be edited (not owned by another user in a workshared model), then retry once.");
        }

        Quiet(transaction);
        foreach (View view in views)
        {
            ViewMasker.HideTextCarriers(document, view, carriers, masked);
        }

        if (transaction.Commit() != TransactionStatus.Committed)
        {
            throw new BimproxyException(ErrorCodes.ViewNotCapturable, "Revit refused to prepare the view for the capture.", "Check that the view can be edited (not owned by another user in a workshared model), then retry once.");
        }
    }

    /// <summary>Sets a transaction to drop Revit warnings silently (errors still roll it back).</summary>
    /// <param name="transaction">The started transaction.</param>
    public static void Quiet(Transaction transaction)
    {
        FailureHandlingOptions options = transaction.GetFailureHandlingOptions()
            .SetFailuresPreprocessor(new WarningSwallower())
            .SetClearAfterRollback(true);
        transaction.SetFailureHandlingOptions(options);
    }

    private static string Export(Document document, View view, int width, string folder)
    {
        var options = new ImageExportOptions
        {
            ZoomType = ZoomFitType.FitToPage,
            FitDirection = FitDirectionType.Horizontal,
            PixelSize = width,
            ExportRange = ExportRange.SetOfViews,
            FilePath = Path.Combine(folder, "capture"),
            HLRandWFViewsFileType = ImageFileType.PNG,
            ShadowViewsFileType = ImageFileType.PNG,
            ImageResolution = ImageResolution.DPI_150,
            ShouldCreateWebSite = false,
        };
        options.SetViewsAndSheets([view.Id]);
        try
        {
            document.ExportImage(options);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            throw new BimproxyException(ErrorCodes.ViewNotCapturable, "Revit cannot export this view as an image.", "Choose a graphical view (plan, section, elevation, 3D) with list_views.");
        }

        string[] files = Directory.GetFiles(folder);
        if (files.Length == 0)
        {
            throw new BimproxyException(ErrorCodes.ViewNotCapturable, "Revit produced no image for this view.", "Choose another view with list_views, or check that the view shows elements.");
        }

        return files[0];
    }

    private List<VisibleCategory> CountVisible(Document document, View view) =>
        new FilteredElementCollector(document, view.Id)
            .WhereElementIsNotElementType()
            .Where(e => e is not View && e.Category is { } c && (c.CategoryType == CategoryType.Model || CountedAnnotationCategories.Contains(c.BuiltInCategory)))
            .GroupBy(e => e.Category.Id)
            .Select(g => (Category: g.First().Category, Count: g.Count()))
            .OrderByDescending(c => c.Count)
            .ThenBy(c => c.Category.BuiltInCategory.ToString(), StringComparer.Ordinal)
            .Take(MaxVisibleCategories)
            .Select(c => new VisibleCategory(CategoryCatalog.ToRef(c.Category, _text), c.Count))
            .ToList();

    // A capture folder left behind by a crash or a locked file: removed once per process, when older than an hour.
    private void SweepStaleFolders()
    {
        if (System.Threading.Interlocked.Exchange(ref _swept, 1) != 0)
        {
            return;
        }

        try
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMproxy", "tmp");
            if (!Directory.Exists(root))
            {
                return;
            }

            DateTime limit = DateTime.UtcNow.AddHours(-1);
            foreach (string folder in Directory.GetDirectories(root, "capture-*"))
            {
                if (Directory.GetLastWriteTimeUtc(folder) < limit)
                {
                    DeleteFolder(folder);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogCleanupFailed(_logger, ex.GetType().Name);
        }
    }

    private void DeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogCleanupFailed(_logger, ex.GetType().Name);
        }
    }

    [LoggerMessage(EventId = 1102, Level = LogLevel.Warning, Message = "Temporary capture folder could not be deleted: {Reason}")]
    private static partial void LogCleanupFailed(ILogger logger, string reason);

    private sealed class WarningSwallower : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            failuresAccessor.DeleteAllWarnings();
            return FailureProcessingResult.Continue;
        }
    }
}
