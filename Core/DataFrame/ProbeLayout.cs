using System;
using System.Collections.Generic;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.PixelFormats;

namespace Core;

/// <summary>Pixel coordinates of the bars calibrated during addon setup.</summary>
public readonly record struct ProbeLayout(Rectangle Health, Rectangle Power, Rectangle Target, Rectangle Pet = default)
{
    private readonly record struct MarkerRow(int Y, int Left, int Right);

    public static bool TryLocate(Image<Bgra32> image, out ProbeLayout layout)
    {
        layout = default;
        List<MarkerRow> rows = [];
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<Bgra32> pixels = image.DangerousGetPixelRowMemory(y).Span;
            int leftEnd = -1, rightStart = -1, leftRuns = 0, rightRuns = 0;
            bool leftActive = false, rightActive = false;
            for (int x = 0; x < pixels.Length; x++)
            {
                Bgra32 p = pixels[x];
                bool left = p.R > 180 && p.G < 60 && p.B > 130;
                bool right = p.R < 60 && p.G > 180 && p.B > 150;
                if (left && !leftActive) leftRuns++;
                if (right && !rightActive) { rightRuns++; rightStart = x; }
                if (left) leftEnd = x;
                leftActive = left;
                rightActive = right;
            }
            if (leftRuns == 1 && rightRuns == 1 && leftEnd >= 0 &&
                rightStart - leftEnd >= 40 && rightStart - leftEnd < 1000)
                rows.Add(new(y, leftEnd + 1, rightStart));
        }

        List<MarkerRow> groups = [];
        for (int i = 0; i < rows.Count;)
        {
            int j = i + 1;
            while (j < rows.Count && rows[j].Y == rows[j - 1].Y + 1 &&
                   rows[j].Left == rows[i].Left && rows[j].Right == rows[i].Right) j++;
            if (j - i >= 2) groups.Add(rows[(i + j - 1) / 2]);
            i = j;
        }
        if (groups.Count is not (3 or 4)) return false;
        MarkerRow a = groups[0], b = groups[1], c = groups[2];
        if (a.Left != b.Left || b.Left != c.Left || a.Right != b.Right || b.Right != c.Right ||
            b.Y - a.Y < 10 || c.Y - b.Y < 10 || Math.Abs((b.Y - a.Y) - (c.Y - b.Y)) > 3) return false;
        MarkerRow? d = groups.Count == 4 ? groups[3] : null;
        if (d is { } pet && (pet.Left != a.Left || pet.Right != a.Right || pet.Y - c.Y < 10 || Math.Abs((pet.Y - c.Y) - (c.Y - b.Y)) > 3)) return false;
        layout = new(new(a.Left, a.Y, a.Right - a.Left, 1),
                     new(b.Left, b.Y, b.Right - b.Left, 1),
                     new(c.Left, c.Y, c.Right - c.Left, 1),
                     d is { } petRow ? new(petRow.Left, petRow.Y, petRow.Right - petRow.Left, 1) : default);
        return true;
    }
}
