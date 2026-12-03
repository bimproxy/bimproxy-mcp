// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BIMproxy.Revit.Vision;

/// <summary>The final image sent to the AI.</summary>
/// <param name="Bytes">Encoded bytes.</param>
/// <param name="Format">"png" or "jpeg".</param>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
public sealed record EncodedImage(byte[] Bytes, string Format, int Width, int Height)
{
    /// <summary>Gets the MIME type.</summary>
    public string MimeType => Format == "png" ? "image/png" : "image/jpeg";
}

/// <summary>
/// Scales the exported image to the budget, covers sensitive areas with opaque boxes, and encodes it
/// (PNG, JPEG above 1.5 MB). Re-rendering also drops any metadata of the exported file (docs/adr/0019-vision.md).
/// </summary>
public static class CaptureImageEncoder
{
    /// <summary>Largest side of an image sent to the AI.</summary>
    public const int MaxSide = 2048;

    /// <summary>Size above which the image is re-encoded as JPEG.</summary>
    public const int PngBudgetBytes = 1536 * 1024;

    private const double RedactionPadding = 4;

    /// <summary>Encodes the image.</summary>
    /// <param name="path">Exported image file.</param>
    /// <param name="maxWidth">Requested width.</param>
    /// <param name="redactions">Areas to cover, in pixels of the exported image.</param>
    /// <returns>The encoded image.</returns>
    public static EncodedImage Encode(string path, int maxWidth, IReadOnlyList<Rect> redactions)
    {
        if (redactions is null)
        {
            throw new ArgumentNullException(nameof(redactions));
        }

        BitmapFrame source;
        using (FileStream stream = File.OpenRead(path))
        {
            source = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        }

        int sourceWidth = source.PixelWidth;
        int sourceHeight = source.PixelHeight;
        double scale = Math.Min(1.0, Math.Min((double)maxWidth / sourceWidth, (double)MaxSide / sourceHeight));
        int width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        int height = Math.Max(1, (int)Math.Round(sourceHeight * scale));

        var visual = new DrawingVisual();
        using (DrawingContext context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            context.DrawImage(source, new Rect(0, 0, width, height));
            foreach (Rect area in redactions)
            {
                var scaled = new Rect(area.X * scale, area.Y * scale, area.Width * scale, area.Height * scale);
                scaled.Inflate(RedactionPadding, RedactionPadding);
                context.DrawRectangle(Brushes.Black, null, scaled);
            }
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();

        byte[] png = Save(new PngBitmapEncoder(), bitmap);
        if (png.Length <= PngBudgetBytes)
        {
            return new EncodedImage(png, "png", width, height);
        }

        return new EncodedImage(Save(new JpegBitmapEncoder { QualityLevel = 85 }, bitmap), "jpeg", width, height);
    }

    private static byte[] Save(BitmapEncoder encoder, BitmapSource bitmap)
    {
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        return buffer.ToArray();
    }
}
