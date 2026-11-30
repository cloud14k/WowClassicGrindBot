using SharedLib.Extensions;
using SharedLib.NpcFinder;

using SixLabors.ImageSharp;

using System;
using System.Collections.Generic;

namespace Core.Goals;

public sealed class NpcNameTargetingLocations
{
    public Point[] Targeting { get; init; }
    public Point[] FindBy { get; init; }

    public NpcNameTargetingLocations(NpcNameFinder npcNameFinder)
    {
        float w = npcNameFinder.ScaleToRefWidth;
        float h = npcNameFinder.ScaleToRefHeight;

        Targeting =
        [
            new Point(0, -2),
            new Point(-13, 8).Scale(w, h),
            new Point(13, 8).Scale(w, h),
        ];

        FindBy =
        [
            new Point(0, 0),
            new Point(0, 15).Scale(w, h),

            new Point(0, 50).Scale(w, h),
            new Point(-15, 50).Scale(w, h),
            new Point(15, 50).Scale(w, h),

            new Point(0, 100).Scale(w, h),
            new Point(-15, 100).Scale(w, h),
            new Point(15, 100).Scale(w, h),

            new Point(0, 150).Scale(w, h),
            new Point(-15, 150).Scale(w, h),
            new Point(15, 150).Scale(w, h),

            new Point(0,   200).Scale(w, h),
            new Point(-15, 200).Scale(w, h),
            new Point(15, 200).Scale(w, h),
        ];
    }

    public IEnumerable<Point> SearchPoints(ArraySegment<NpcPosition> names, bool corpses)
    {
        HashSet<Point> seen = [];
        foreach (NpcPosition npc in names)
        {
            if (seen.Add(npc.ClickPoint)) yield return npc.ClickPoint;
            Point belowName = npc.Rect.BottomCentre();
            if (corpses && seen.Add(belowName)) yield return belowName;
        }

        // Try each near offset across all corpses before probing farther down.
        if (corpses)
        {
            foreach (Point offset in FindBy)
            foreach (NpcPosition npc in names)
            foreach (Point p in SearchOffset(npc, offset, seen))
                yield return p;
        }
        else
        {
            foreach (NpcPosition npc in names)
            foreach (Point offset in FindBy)
            foreach (Point p in SearchOffset(npc, offset, seen))
                yield return p;
        }
    }

    private static IEnumerable<Point> SearchOffset(NpcPosition npc, Point offset, HashSet<Point> seen)
    {
        Point p = npc.ClickPoint;
        p.Offset(offset);
        if (seen.Add(p)) yield return p;

        // The name width and the configured Y offset are already in screen pixels.
        if (offset.X != 0) yield break;
        int halfWidth = npc.Rect.Width / 2;
        Point left = new(p.X - halfWidth, p.Y);
        Point right = new(p.X + halfWidth, p.Y);
        if (seen.Add(left)) yield return left;
        if (seen.Add(right)) yield return right;
    }
}
