using Game;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using SharedLib.NpcFinder;

using SixLabors.ImageSharp;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using static Core.BlacklistSourceType;

namespace Core.Goals;

public sealed partial class NpcNameTargeting : IDisposable
{
    private const int MaxTargetCandidates = 6;
    private static readonly TimeSpan TargetScanBudget = TimeSpan.FromMilliseconds(650);

    private readonly ILogger<NpcNameTargeting> logger;
    private readonly IWowScreen screen;
    private readonly NpcNameFinder npcNameFinder;
    private readonly NpcNameTargetingLocations locations;
    private readonly IMouseInput input;
    private readonly IMouseOverReader mouseOverReader;
    private readonly PlayerReader? targetReader;
    private readonly MouseTargetingSettings mouseTargetingSettings;
    private readonly Wait wait;

    private readonly CursorClassifier classifier;
    private readonly Func<(bool Available, CursorSample Sample)> sampleTargetCursor;

    private readonly IBlacklist mouseOverBlacklist;

    private readonly IGameMenuWindowShown gmws;
    private int mouseTargetGuid;

    public int NpcCount => npcNameFinder.NpcCount;
    internal bool MouseTargetingEnabled => mouseTargetingSettings.Current.Enabled;

    internal bool TakeMouseTarget(int guid)
    {
        int acquiredGuid = Interlocked.Exchange(ref mouseTargetGuid, 0);
        return acquiredGuid != 0 && acquiredGuid == guid;
    }

    internal void ClearMouseTarget() => Interlocked.Exchange(ref mouseTargetGuid, 0);

    private readonly record struct MouseTarget(Point Point, int Id, int Guid, (int? Min, int? Max) Range);

    public NpcNameTargeting(ILogger<NpcNameTargeting> logger,
        IWowScreen screen,
        NpcNameFinder npcNameFinder,
        NpcNameTargetingLocations locations,
        IMouseInput input,
        IMouseOverReader mouseOverReader,
        [FromKeyedServices(MOUSE_OVER)] IBlacklist mouseOverBlacklist,
        Wait wait,
        IGameMenuWindowShown gmws,
        PlayerReader? targetReader = null,
        MouseTargetingSettings? mouseTargetingSettings = null)
    {
        this.logger = logger;
        this.screen = screen;
        this.npcNameFinder = npcNameFinder;
        this.locations = locations;
        this.input = input;
        this.mouseOverReader = mouseOverReader;
        this.targetReader = targetReader;
        this.mouseTargetingSettings = mouseTargetingSettings ?? new();
        this.mouseOverBlacklist = mouseOverBlacklist;
        this.wait = wait;

        this.gmws = gmws;

        classifier = new();
        sampleTargetCursor = () => (classifier.TrySample(out CursorSample sample), sample);
    }

    public void Dispose()
    {
        classifier.Dispose();
    }

    public void ChangeNpcType(NpcNames npcNames)
    {
        npcNameFinder.ChangeNpcType(npcNames);
        screen.Enabled = npcNames != NpcNames.None;
    }

    public void WaitForUpdate(CancellationToken token = default)
    {
        npcNameFinder.WaitForUpdate(token);
    }

    public bool FoundAny()
    {
        return npcNameFinder.NpcCount > 0;
    }

    public bool AcquireNonBlacklisted(CancellationToken token, Func<bool> stopSearch)
    {
        if (!MouseTargetingEnabled)
            return false;

        NpcPosition[] candidates = npcNameFinder.Npcs
            .OrderByDescending(npc => npc.Rect.Bottom)
            .Take(MaxTargetCandidates)
            .ToArray();
        int count = candidates.Length;
        Span<bool> found = stackalloc bool[MaxTargetCandidates];
        found.Clear();
        HashSet<int> seenGuids = [];
        Point origin = npcNameFinder.ToScreenCoordinates();
        screen.GetRectangle(out Rectangle screenRect);

        MouseTarget? best = null;
        int bestIndex = -1;
        long started = Stopwatch.GetTimestamp();
        foreach (Point offset in locations.Targeting)
        {
            for (int index = 0; index < count; index++)
            {
                if (Stopped())
                    return false;
                if (Stopwatch.GetElapsedTime(started) >= TargetScanBudget)
                    break;
                if (found[index])
                    continue;

                Point p = candidates[index].ClickPoint;
                p.Offset(offset);
                p.Offset(origin);
                if (ProbeTarget(p, index, count, screenRect, token) is not MouseTarget hovered ||
                    !seenGuids.Add(hovered.Guid))
                    continue;

                found[index] = true;
                if (!IsWithinMouseRange(hovered))
                    continue;

                if (best is null || PreferTarget(hovered.Range, best.Value.Range))
                {
                    best = hovered;
                    bestIndex = index;
                }
            }
        }

        if (best is not MouseTarget chosen || Stopped())
            return false;

        MouseTarget? confirmed = ProbeTarget(chosen.Point, bestIndex, count, screenRect, token);
        if (confirmed is not MouseTarget current || current.Guid != chosen.Guid ||
            !IsWithinMouseRange(current) || Stopped())
            return false;

        LogMouseTargetSelected(logger, chosen.Guid, current.Range.Min, current.Range.Max, seenGuids.Count);
        int? targetBefore = targetReader?.TargetGuid;
        // The goal can start as soon as the game reports this target.
        Interlocked.Exchange(ref mouseTargetGuid, chosen.Guid);
        // Left-click selects the unit without starting the interact run or auto attack.
        input.LeftClick(chosen.Point);
        wait.Update(token);
        if (targetReader != null && targetReader.TargetGuid != chosen.Guid)
            wait.Until(250, () => token.IsCancellationRequested || targetReader.TargetGuid == chosen.Guid);
        int? targetAfter = targetReader?.TargetGuid;
        LogMouseTargetInteraction(logger, chosen.Guid, targetBefore, targetAfter);
        if (targetAfter.HasValue && targetAfter != chosen.Guid)
        {
            Interlocked.CompareExchange(ref mouseTargetGuid, 0, chosen.Guid);
            return false;
        }
        if (token.IsCancellationRequested)
            return false;

        LogFoundTarget(logger, CursorType.Kill, chosen.Id, chosen.Point);
        return true;

        bool Stopped() => token.IsCancellationRequested || !MouseTargetingEnabled ||
            gmws.GameMenuWindowShown() || stopSearch();
    }

    private bool IsWithinMouseRange(MouseTarget target) =>
        target.Range.Max is int max && max >= 0 && max <= mouseTargetingSettings.Current.MaxRange &&
        (target.Range.Min is not int min || min <= max);

    private static bool PreferTarget((int? Min, int? Max) candidate, (int? Min, int? Max) current) =>
        candidate.Max is int candidateMax &&
        (current.Min is int currentMin ? candidateMax <= currentMin : current.Max is null);

    private MouseTarget? ProbeTarget(Point p, int index, int count, Rectangle screenRect, CancellationToken token)
    {
        if (!screenRect.Contains(p))
        {
            LogMouseTargetSkipped(logger, "OutsideWindow", index, count, p);
            return null;
        }

        if (!input.SetCursorPos(p))
        {
            LogMouseTargetSkipped(logger, "CursorMoveFailed", index, count, p);
            return null;
        }
        try
        {
            wait.Update(token);
        }
        catch (AddonFrameTimeoutException)
        {
            LogMouseTargetSkipped(logger, "AddonFrameTimeout", index, count, p);
            throw;
        }

        if (token.IsCancellationRequested)
            return null;

        (bool cursorAvailable, CursorSample sample) = sampleTargetCursor();
        int mouseOverId = mouseOverReader.MouseOverId;
        int mouseOverGuid = mouseOverReader.MouseOverGuid;
        // The cursor and addon can report the same move on different frames.
        if ((cursorAvailable && sample.Type == CursorType.Kill) != (mouseOverId != 0 && mouseOverGuid > 0) &&
            wait.Update(100))
        {
            if (token.IsCancellationRequested)
                return null;
            (cursorAvailable, sample) = sampleTargetCursor();
            mouseOverId = mouseOverReader.MouseOverId;
            mouseOverGuid = mouseOverReader.MouseOverGuid;
        }
        LogMouseTargetProbe(logger, index, count, p, cursorAvailable,
            sample.Type, sample.Hash, sample.Similarity, mouseOverId, mouseOverGuid);

        if (!cursorAvailable || sample.Type != CursorType.Kill || mouseOverId == 0 || mouseOverGuid <= 0)
            return null;

        if (mouseOverBlacklist.Is())
        {
            LogBlacklistRejected(logger, index, mouseOverId, p);
            return null;
        }

        var range = mouseOverReader.MouseOverRange;
        return mouseOverReader.MouseOverGuid == mouseOverGuid
            ? new MouseTarget(p, mouseOverId, mouseOverGuid, range)
            : null;
    }

    public bool FindBy(ReadOnlySpan<CursorType> cursors, CancellationToken token, bool rightClick = false,
        Func<bool>? canInteract = null, Func<bool>? stopSearch = null)
    {
        screen.GetRectangle(out Rectangle screenRect);
        Point origin = npcNameFinder.ToScreenCoordinates();
        bool corpses = npcNameFinder.nameType == NpcNames.Corpse;
        int probes = 0, unavailable = 0, matches = 0, rejected = 0;
        int hoveredGuid = 0;
        CursorSample hoveredSample = default;

        foreach (Point candidate in locations.SearchPoints(npcNameFinder.Npcs, corpses))
        {
            if (token.IsCancellationRequested || gmws.GameMenuWindowShown() || stopSearch?.Invoke() == true)
                break;

            Point p = candidate;
            p.Offset(origin);
            if (!screenRect.Contains(p)) continue;

            if (!input.SetCursorPos(p)) continue;
            // Classify the updated cursor. A validated click also needs fresh addon mouseover data.
            if (canInteract != null) wait.Update(token);
            else wait.Update(500);

            if (token.IsCancellationRequested || gmws.GameMenuWindowShown() || stopSearch?.Invoke() == true)
                break;

            probes++;
            if (!classifier.TrySample(out CursorSample sample))
            {
                unavailable++;
                continue;
            }

            if (corpses && mouseOverReader.MouseOverGuid is > 0 and var guid)
            {
                hoveredGuid = guid;
                hoveredSample = sample;
            }

            if (!cursors.Contains(sample.Type)) continue;
            matches++;
            if (canInteract?.Invoke() == false)
            {
                rejected++;
                continue;
            }

            if (rightClick)
            {
                if (!input.RightClick(p)) continue;
            }
            else input.InteractMouseOver(token);
            LogFoundTarget(logger, sample.Type, mouseOverReader.MouseOverId, p);
            return true;
        }

        if (corpses)
            LogCorpseScanMiss(logger, probes, unavailable, matches, rejected, hoveredGuid,
                hoveredSample.Type, hoveredSample.Hash, hoveredSample.Similarity);
        return false;
    }

    #region Logging

    [LoggerMessage(
        EventId = 0160,
        Level = LogLevel.Warning,
        Message = "NPC {index} rejected by mouseover blacklist {mouseOverId} | {point}")]
    static partial void LogBlacklistRejected(ILogger logger, int index, int mouseOverId, Point point);

    [LoggerMessage(
        EventId = 0161,
        Level = LogLevel.Information,
        Message = "NPC found: {cursorType} | {mouseOverId} | {point}")]
    static partial void LogFoundTarget(ILogger logger, CursorType cursorType, int mouseOverId, Point point);

    [LoggerMessage(
        EventId = 0162,
        Level = LogLevel.Debug,
        Message = "Corpse cursor probe summary: Probes={probes} CursorUnavailable={unavailable} CursorMatches={matches} MouseOverRejected={rejected} LastHoveredGuid={hoveredGuid} LastHoveredCursor={cursorType} LastHoveredHash={hash} LastHoveredSimilarity={similarity:F1}%")]
    static partial void LogCorpseScanMiss(ILogger logger, int probes, int unavailable, int matches,
        int rejected, int hoveredGuid, CursorType cursorType, ulong hash, double similarity);

    [LoggerMessage(
        EventId = 0163,
        Level = LogLevel.Debug,
        Message = "Mouse target probe: Index={index} Candidates={candidates} Point={point} CursorAvailable={cursorAvailable} Cursor={cursorType} Hash={hash} Similarity={similarity:F1}% MouseOverId={mouseOverId} MouseOverGuid={mouseOverGuid}")]
    static partial void LogMouseTargetProbe(ILogger logger, int index, int candidates, Point point,
        bool cursorAvailable, CursorType cursorType, ulong hash, double similarity,
        int mouseOverId, int mouseOverGuid);

    [LoggerMessage(
        EventId = 0164,
        Level = LogLevel.Debug,
        Message = "Mouse target interaction: MouseOverGuid={mouseOverGuid} TargetBefore={targetBefore} TargetAfter={targetAfter}")]
    static partial void LogMouseTargetInteraction(ILogger logger, int mouseOverGuid, int? targetBefore, int? targetAfter);

    [LoggerMessage(
        EventId = 0165,
        Level = LogLevel.Debug,
        Message = "Mouse target probe skipped: Reason={reason} Index={index} Candidates={candidates} Point={point}")]
    static partial void LogMouseTargetSkipped(ILogger logger, string reason, int index, int candidates, Point point);

    [LoggerMessage(
        EventId = 0166,
        Level = LogLevel.Debug,
        Message = "Mouse target selected: Guid={guid} MinRange={min} MaxRange={max} HoveredUnits={count}")]
    static partial void LogMouseTargetSelected(ILogger logger, int guid, int? min, int? max, int count);

    #endregion
}
