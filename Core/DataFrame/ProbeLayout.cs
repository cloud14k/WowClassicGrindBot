using System;
using System.Collections.Generic;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.PixelFormats;

namespace Core;

/// <summary>Pixel coordinates of the bars calibrated during addon setup.</summary>
public readonly record struct ProbeLayout(Rectangle Health, Rectangle Power, Rectangle Target, Rectangle Pet = default)
{
    internal const int RowTolerance = 3;
    private const int MinBarWidth = 39;
    private const int MaxBarWidth = 998;

    public static bool TryLocate(Image<Bgra32> image, out ProbeLayout layout) =>
        TryLocate(image, new(0, 0, image.Width, image.Height), null, false, out layout);

    internal static bool TryRelocate(Image<Bgra32> image, ProbeLayout? previous, out ProbeLayout layout)
    {
        if (previous is { } old)
        {
            int margin = Math.Max(24, (old.Power.Y - old.Health.Y) * 2);
            Rectangle nearby = new(old.Health.Left - margin, old.Health.Y - margin,
                old.Health.Width + 2 * margin, old.Power.Y - old.Health.Y + 3 * margin);
            if (TryLocate(image, nearby, old, true, out layout))
                return true;
        }

        return TryLocate(image, new(0, 0, image.Width, image.Height), previous, true, out layout);
    }

    private static bool TryLocate(Image<Bgra32> image, Rectangle region, ProbeLayout? previous,
        bool requirePlayerReadings, out ProbeLayout layout)
    {
        layout = default;
        var bands = FindMarkerBands(image, region);
        int bestSupport = -1;
        bool ambiguous = false;
        foreach (List<Rectangle> rectangles in bands.Values)
        {
            rectangles.RemoveAll(static band => band.Height < 2);
            for (int i = 1; i < rectangles.Count; i++)
            {
                Rectangle health = CenterRow(rectangles[i - 1]);
                Rectangle power = CenterRow(rectangles[i]);
                int spacing = power.Y - health.Y;
                if (spacing < 10)
                    continue;

                Rectangle target = FindRow(rectangles, i + 1, power.Y + spacing, RowTolerance);
                if (!requirePlayerReadings && target == default)
                    continue;
                Rectangle pet = FindRow(rectangles, i + 1, power.Y + 2 * spacing, 2 * RowTolerance);
                int support = (target == default ? 0 : 1) + (pet == default ? 0 : 1);
                if (support == 0 && (previous is not { } old ||
                    Math.Abs(old.Power.Y - old.Health.Y - spacing) > RowTolerance ||
                    Math.Abs(old.Health.Width - health.Width) > RowTolerance))
                    continue;

                bool playerReadable =
                    ProbeBarReader.TryRead(image, health, ProbeBarReader.BarColor.Health, out _) &&
                    ProbeBarReader.TryRead(image, power, ProbeBarReader.BarColor.Power, out _);
                if (requirePlayerReadings && !playerReadable)
                    continue;

                // During frame setup the bars may not be ready yet. Prefer a
                // readable pair when more than one set of markers is present.
                if (playerReadable) support += 3;
                if (support < bestSupport)
                    continue;
                if (support == bestSupport)
                {
                    ambiguous = true;
                    continue;
                }

                bestSupport = support;
                ambiguous = false;
                layout = new(health, power, target, pet);
            }
        }

        if (bestSupport >= 0 && !ambiguous) return true;
        layout = default;
        return false;
    }

    private static Dictionary<(int Left, int Right), List<Rectangle>> FindMarkerBands(
        Image<Bgra32> image, Rectangle region)
    {
        Dictionary<(int Left, int Right), List<Rectangle>> bands = [];
        List<int> leftEdges = [];
        int left = Math.Max(0, region.Left);
        int right = Math.Min(image.Width, region.Right);
        int bottom = Math.Min(image.Height, region.Bottom);
        for (int y = Math.Max(0, region.Top); y < bottom; y++)
        {
            leftEdges.Clear();
            ReadOnlySpan<Bgra32> row = image.DangerousGetPixelRowMemory(y).Span;
            for (int x = left; x < right;)
            {
                int start = x++;
                if (IsLeftMarker(row[start]))
                {
                    while (x < right && IsLeftMarker(row[x])) x++;
                    if (x - start >= 2) leftEdges.Add(x);
                }
                else if (IsRightMarker(row[start]))
                {
                    while (x < right && IsRightMarker(row[x])) x++;
                    if (x - start < 2) continue;

                    foreach (int innerLeft in leftEdges)
                    {
                        int width = start - innerLeft;
                        if (width is < MinBarWidth or > MaxBarWidth)
                            continue;

                        var key = (innerLeft, start);
                        if (!bands.TryGetValue(key, out List<Rectangle>? rectangles))
                            bands.Add(key, rectangles = []);
                        if (rectangles.Count > 0 && rectangles[^1].Bottom == y)
                        {
                            Rectangle previous = rectangles[^1];
                            rectangles[^1] = new(innerLeft, previous.Y, width, previous.Height + 1);
                        }
                        else
                        {
                            rectangles.Add(new(innerLeft, y, width, 1));
                        }
                    }
                }
            }
        }

        return bands;
    }

    private static Rectangle FindRow(List<Rectangle> bands, int start, int expectedY, int tolerance)
    {
        for (int i = start; i < bands.Count; i++)
        {
            Rectangle row = CenterRow(bands[i]);
            if (row.Y > expectedY + tolerance) break;
            if (row.Y >= expectedY - tolerance) return row;
        }

        return default;
    }

    private static Rectangle CenterRow(Rectangle band) =>
        new(band.X, band.Y + (band.Height - 1) / 2, band.Width, 1);

    internal static bool IsLeftMarker(Bgra32 pixel) => pixel.R > 180 && pixel.G < 60 && pixel.B > 130;
    internal static bool IsRightMarker(Bgra32 pixel) => pixel.R < 60 && pixel.G > 180 && pixel.B > 150;
}
