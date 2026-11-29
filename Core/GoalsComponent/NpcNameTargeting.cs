using Game;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using SharedLib.Extensions;
using SharedLib.NpcFinder;

using SixLabors.ImageSharp;

using System;
using System.Collections.Generic;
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
        IGameMenuWindowShown gmws)
    {
        this.logger = logger;
        token = cts.Token;
        this.screen = screen;
        this.npcNameFinder = npcNameFinder;
        this.locations = locations;
        this.input = input;
        this.mouseOverReader = mouseOverReader;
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
            return false;

        ReadOnlySpan<NpcPosition> span = npcNameFinder.Npcs;
        ref readonly NpcPosition npc = ref span[index];

        screen.GetRectangle(out Rectangle screenRect);

        Point p = Targeting[Random.Shared.Next(Targeting.Length)];
        p.Offset(npc.ClickPoint);
        p.Offset(npcNameFinder.ToScreenCoordinates());

        if (!screenRect.Contains(p))
        {
            return false;
        }

        input.SetCursorPos(p);
        wait.Update(token);

        if (token.IsCancellationRequested)
            return false;

        classifier.Classify(out CursorType cls, out _);

        if (cls is CursorType.Kill && mouseOverReader.MouseOverId != 0)
        {
            if (mouseOverBlacklist.Is())
            {
                LogBlacklistAdded(logger, index,
                    mouseOverReader.MouseOverId, npc.Rect);
                index++;
                return false;
            }

            input.InteractMouseOver(token);
            wait.Update(token);

            LogFoundTarget(logger, cls, mouseOverReader.MouseOverId, p);

            return true;
        }

        return false;
    }

    public bool FindBy(ReadOnlySpan<CursorType> cursors, CancellationToken token, bool rightClick = false,
        Func<bool>? canInteract = null, Func<bool>? stopSearch = null)
    {
        screen.GetRectangle(out Rectangle screenRect);
        Point origin = npcNameFinder.ToScreenCoordinates();

        foreach (Point candidate in locations.SearchPoints(npcNameFinder.Npcs, npcNameFinder.nameType == NpcNames.Corpse))
        {
            if (token.IsCancellationRequested || gmws.GameMenuWindowShown() || stopSearch?.Invoke() == true)
                return false;

            Point p = candidate;
            p.Offset(origin);
            if (!screenRect.Contains(p)) continue;

            if (!input.SetCursorPos(p)) continue;
            // Classify the updated cursor. A validated click also needs fresh addon mouseover data.
            if (canInteract != null) wait.Update(token);
            else wait.Update(500);

            if (token.IsCancellationRequested || gmws.GameMenuWindowShown() || stopSearch?.Invoke() == true)
                return false;

            classifier.Classify(out CursorType cls, out _);
            if (cursors.BinarySearch(cls, Comparer<CursorType>.Default) < 0 || canInteract?.Invoke() == false)
                continue;

            if (rightClick)
            {
                if (!input.RightClick(p)) continue;
            }
            else input.InteractMouseOver(token);
            LogFoundTarget(logger, cls, mouseOverReader.MouseOverId, p);
            return true;
        }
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

    #endregion
}
