using Game;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using SharedLib.NpcFinder;

using SixLabors.ImageSharp;

using System;
using System.Threading;

using static Core.BlacklistSourceType;

namespace Core.Goals;

public sealed partial class NpcNameTargeting : IDisposable
{
    private const int INTERACT_DELAY = 5;

    private readonly ILogger<NpcNameTargeting> logger;
    private readonly CancellationToken token;
    private readonly IWowScreen screen;
    private readonly NpcNameFinder npcNameFinder;
    private readonly NpcNameTargetingLocations locations;
    private readonly IMouseInput input;
    private readonly IMouseOverReader mouseOverReader;
    private readonly PlayerReader? targetReader;
    private readonly Wait wait;

    private readonly CursorClassifier classifier;

    private readonly IBlacklist mouseOverBlacklist;

    private readonly IGameMenuWindowShown gmws;

    private int index;
    private int npcCount = -1;

    public int NpcCount => npcNameFinder.NpcCount;

    private Point[] Targeting => locations.Targeting;

    public NpcNameTargeting(ILogger<NpcNameTargeting> logger,
        CancellationTokenSource cts, IWowScreen screen,
        NpcNameFinder npcNameFinder,
        NpcNameTargetingLocations locations,
        IMouseInput input,
        IMouseOverReader mouseOverReader,
        [FromKeyedServices(MOUSE_OVER)] IBlacklist mouseOverBlacklist,
        Wait wait,
        IGameMenuWindowShown gmws,
        PlayerReader? targetReader = null)
    {
        this.logger = logger;
        token = cts.Token;
        this.screen = screen;
        this.npcNameFinder = npcNameFinder;
        this.locations = locations;
        this.input = input;
        this.mouseOverReader = mouseOverReader;
        this.targetReader = targetReader;
        this.mouseOverBlacklist = mouseOverBlacklist;
        this.wait = wait;

        this.gmws = gmws;

        classifier = new();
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

    public void Reset()
    {
        npcCount = -1;
        index = 0;
    }

    public void WaitForUpdate(CancellationToken token = default)
    {
        npcNameFinder.WaitForUpdate(token);
    }

    public bool FoundAny()
    {
        return npcNameFinder.NpcCount > 0;
    }

    public bool AcquireNonBlacklisted(CancellationToken token)
    {
        if (npcCount != NpcCount)
        {
            npcCount = NpcCount;
            index = 0;
        }

        if (index > NpcCount - 1)
        {
            LogMouseTargetSkipped(logger, "CandidatesExhausted", index, NpcCount, default);
            return false;
        }

        ReadOnlySpan<NpcPosition> span = npcNameFinder.Npcs;
        ref readonly NpcPosition npc = ref span[index];

        screen.GetRectangle(out Rectangle screenRect);

        Point p = Targeting[Random.Shared.Next(Targeting.Length)];
        p.Offset(npc.ClickPoint);
        p.Offset(npcNameFinder.ToScreenCoordinates());

        if (!screenRect.Contains(p))
        {
            LogMouseTargetSkipped(logger, "OutsideWindow", index, NpcCount, p);
            return false;
        }

        bool cursorMoved = input.SetCursorPos(p);
        try
        {
            wait.Update(token);
        }
        catch (AddonFrameTimeoutException)
        {
            LogMouseTargetSkipped(logger, "AddonFrameTimeout", index, NpcCount, p);
            throw;
        }

        if (token.IsCancellationRequested)
            return false;

        bool cursorAvailable = classifier.TrySample(out CursorSample sample);
        int mouseOverId = mouseOverReader.MouseOverId;
        int mouseOverGuid = mouseOverReader.MouseOverGuid;
        LogMouseTargetProbe(logger, index, NpcCount, p, cursorMoved, cursorAvailable,
            sample.Type, sample.Hash, sample.Similarity, mouseOverId, mouseOverGuid);

        if (sample.Type is CursorType.Kill && mouseOverId != 0)
        {
            if (mouseOverBlacklist.Is())
            {
                LogBlacklistAdded(logger, index, mouseOverId, npc.Rect);
                index++;
                return false;
            }

            int? targetBefore = targetReader?.TargetGuid;
            input.InteractMouseOver(token);
            wait.Update(token);

            LogMouseTargetInteraction(logger, mouseOverGuid, targetBefore, targetReader?.TargetGuid);
            LogFoundTarget(logger, sample.Type, mouseOverReader.MouseOverId, p);

            return true;
        }

        return false;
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
        Message = "NPC {index} added to blacklist {mouseOverId} | {rect}")]
    static partial void LogBlacklistAdded(ILogger logger, int index, int mouseOverId, Rectangle rect);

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
        Message = "Mouse target probe: Index={index} Candidates={candidates} Point={point} CursorMoved={cursorMoved} CursorAvailable={cursorAvailable} Cursor={cursorType} Hash={hash} Similarity={similarity:F1}% MouseOverId={mouseOverId} MouseOverGuid={mouseOverGuid}")]
    static partial void LogMouseTargetProbe(ILogger logger, int index, int candidates, Point point,
        bool cursorMoved, bool cursorAvailable, CursorType cursorType, ulong hash, double similarity,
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

    #endregion
}
