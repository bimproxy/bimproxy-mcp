// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace BIMproxy.Ocr;

/// <summary>
/// Reads the text of one image with every offline Windows OCR engine installed (docs/adr/0019-vision.md). The image is
/// read at its own scale, upscaled (small text), and rotated by 90 and 270 degrees (vertical text in plans); the boxes of
/// every reading are reported in the pixels of the original image.
/// Usage: <c>BIMproxy.Ocr.exe &lt;image path&gt;</c>. Writes one JSON object on stdout:
/// <c>{"available":true,"partial":false,"skippedReadings":0,"lines":[{"text":"...","x":0,"y":0,"width":0,"height":0}]}</c> (pixels of the image).
/// <c>partial</c> is true when readings (upscaled, rotated) were skipped because the time budget was spent: the result
/// is then incomplete and the caller must not treat it as a clean check (fail-closed).
/// Exit code 0 when the image was read, 2 when no OCR engine is available, 1 on any other failure.
/// </summary>
internal static class Program
{
    private static readonly TimeSpan MinimumBudget = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan MaximumBudget = TimeSpan.FromSeconds(12);

    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 1 || !File.Exists(args[0]))
        {
            await Console.Error.WriteLineAsync("Usage: BIMproxy.Ocr.exe <image path>").ConfigureAwait(false);
            return 1;
        }

        try
        {
            List<OcrEngine> engines = CreateEngines();
            if (engines.Count == 0)
            {
                Write(available: false, partial: false, skippedReadings: 0, []);
                return 2;
            }

            var lines = new List<LineBox>();
            StorageFile file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(args[0]));
            var clock = Stopwatch.StartNew();
            bool first = true;
            int skipped = 0;
            List<Reading> readings = await PlanReadingsAsync(file, OcrEngine.MaxImageDimension).ConfigureAwait(false);
            TimeSpan budget = BudgetFor(readings[0].Width, readings[0].Height);
            foreach (Reading reading in readings)
            {
                // The first reading is mandatory (a failure refuses the capture); the others are skipped once the time
                // budget is spent, and the result is then reported as partial (never as a clean pass).
                if (!first && clock.Elapsed > budget)
                {
                    skipped++;
                    continue;
                }

                first = false;
                using SoftwareBitmap bitmap = await LoadAsync(file, reading).ConfigureAwait(false);
                foreach (OcrEngine engine in engines)
                {
                    OcrResult result = await engine.RecognizeAsync(bitmap);
                    lines.AddRange(result.Lines.Select(l => ToOriginal(ToBox(l), reading)));
                }
            }

            Write(available: true, partial: skipped > 0, skipped, lines);
            return 0;
        }
#pragma warning disable CA1031 // A helper process: any failure is reported on stderr and by the exit code, the caller fails closed.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await Console.Error.WriteLineAsync(ex.GetType().Name + ": " + ex.Message).ConfigureAwait(false);
            return 1;
        }
    }

    // The time budget grows with the image (about one second per megapixel), between 6 and 12 seconds; the caller allows 30.
    private static TimeSpan BudgetFor(double width, double height)
    {
        TimeSpan scaled = MinimumBudget + TimeSpan.FromSeconds(width * height / 1_000_000d);
        return scaled > MaximumBudget ? MaximumBudget : scaled;
    }

    private static List<OcrEngine> CreateEngines()
    {
        // One engine per installed recognizer language (a Latin-script engine also reads the other Latin languages).
        var engines = new List<OcrEngine>();
        foreach (Language language in OcrEngine.AvailableRecognizerLanguages)
        {
            if (OcrEngine.TryCreateFromLanguage(language) is { } engine)
            {
                engines.Add(engine);
            }
        }

        return engines;
    }

    // The readings of one image: own scale, 90 and 270 degrees, then 2x upscale (limited by the engine's maximum size).
    private static async Task<List<Reading>> PlanReadingsAsync(StorageFile file, uint maxDimension)
    {
        using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
        uint width = decoder.PixelWidth;
        uint height = decoder.PixelHeight;
        uint longest = Math.Max(width, height);

        // An image larger than the engine accepts is read downscaled (the engine throws above its maximum size).
        if (longest > maxDimension)
        {
            return [new Reading((double)maxDimension / longest, BitmapRotation.None, width, height)];
        }

        // Vertical text (the rotated readings) comes before the upscale: it is the larger risk when the budget runs out.
        var readings = new List<Reading>
        {
            new(1.0, BitmapRotation.None, width, height),
            new(1.0, BitmapRotation.Clockwise90Degrees, width, height),
            new(1.0, BitmapRotation.Clockwise270Degrees, width, height),
        };
        double scale = Math.Min(2.0, (double)maxDimension / longest);
        if (scale >= 1.2)
        {
            readings.Add(new Reading(scale, BitmapRotation.None, width, height));
        }

        return readings;
    }

    private static async Task<SoftwareBitmap> LoadAsync(StorageFile file, Reading reading)
    {
        using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
        var transform = new BitmapTransform { Rotation = reading.Rotation, InterpolationMode = BitmapInterpolationMode.Fant };
        if (reading.Scale != 1.0)
        {
            transform.ScaledWidth = (uint)Math.Round(reading.Width * reading.Scale);
            transform.ScaledHeight = (uint)Math.Round(reading.Height * reading.Scale);
        }

        return await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
    }

    // Maps a box read in a scaled or rotated image back to the pixels of the original image.
    private static LineBox ToOriginal(LineBox box, Reading reading)
    {
        switch (reading.Rotation)
        {
            case BitmapRotation.Clockwise90Degrees:
                // (x', y') = (H - y, x): x = y', y = H - x' - w'.
                return new LineBox(box.Text, box.Y, reading.Height - box.X - box.Width, box.Height, box.Width);
            case BitmapRotation.Clockwise270Degrees:
                // (x', y') = (y, W - x): x = W - y' - h', y = x'.
                return new LineBox(box.Text, reading.Width - box.Y - box.Height, box.X, box.Height, box.Width);
            default:
                return new LineBox(box.Text, box.X / reading.Scale, box.Y / reading.Scale, box.Width / reading.Scale, box.Height / reading.Scale);
        }
    }

    private static LineBox ToBox(OcrLine line)
    {
        double left = line.Words.Min(w => w.BoundingRect.X);
        double top = line.Words.Min(w => w.BoundingRect.Y);
        double right = line.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
        double bottom = line.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);
        return new LineBox(line.Text, left, top, right - left, bottom - top);
    }

    private static void Write(bool available, bool partial, int skippedReadings, List<LineBox> lines)
    {
        var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteBoolean("available", available);
            json.WriteBoolean("partial", partial);
            json.WriteNumber("skippedReadings", skippedReadings);
            json.WriteStartArray("lines");
            foreach (LineBox line in lines)
            {
                json.WriteStartObject();
                json.WriteString("text", line.Text);
                json.WriteNumber("x", Math.Round(line.X, 1));
                json.WriteNumber("y", Math.Round(line.Y, 1));
                json.WriteNumber("width", Math.Round(line.Width, 1));
                json.WriteNumber("height", Math.Round(line.Height, 1));
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        using Stream stdout = Console.OpenStandardOutput();
        stdout.Write(buffer.ToArray());
        stdout.Flush();
    }

    private sealed record Reading(double Scale, BitmapRotation Rotation, uint Width, uint Height);

    private sealed record LineBox(string Text, double X, double Y, double Width, double Height);
}
