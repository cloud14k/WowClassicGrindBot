using Core.GOAP;

using Game;

using Microsoft.Extensions.Logging;

using SharedLib;
using SharedLib.Extensions;
using SharedLib.NpcFinder;

using System;
using System.Linq;
using System.Numerics;
using System.Threading;

#pragma warning disable 162

namespace Core.Goals;

public sealed class FollowRouteGoal : GoapGoal, IGoapEventListener, IRouteProvider, IEditedRouteReceiver, IDisposable
{
    public const float DEFAULT_COST = 20f;
    public const float COST_OFFSET = 0.1f;

    private readonly float cost;
    public override float Cost => cost;
    public override bool CanRun() => pathSettings.CanRun() &&
        (mapRoute.Length > 0 || pathSettings.Generate != null) && !bits.Combat();

    private const bool debug = false;

    private readonly ILogger<FollowRouteGoal> logger;
    private readonly ConfigurableInput input;
    private readonly Wait wait;
    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly ClassConfiguration classConfig;
    private readonly IMountHandler mountHandler;
    private readonly Navigation navigation;
    private readonly ThreatFinder threatFinder;

    private readonly IBlacklist targetBlacklist;
    private readonly TargetFinder targetFinder;
    private readonly NpcNames npcNameToFind;

    private const int MIN_TIME_TO_START_CYCLE_PROFESSION = 5000;
    private const int CYCLE_PROFESSION_PERIOD = 8000;

    private readonly ManualResetEventSlim sideActivityManualReset;
    private Thread? sideActivityThread;
    private CancellationTokenSource sideActivityCts;
    private Exception? sideActivityFailure;

    private readonly PathSettings pathSettings;
    private readonly bool pathOnly;
    private readonly RouteGenerator routeGenerator;
    private readonly WorldMapAreaDB worldMapAreaDB;

    private Vector3[] mapRoute
    {
        get => pathSettings.Path;
        set => pathSettings.Path = value;
    }

    private DateTime onEnterTime;
    private bool refillByOther;
    private long targetHandoffStartedAt;
    private int consecutivePathFailures;

    #region IRouteProvider

    public DateTime LastActive => navigation.LastActive;

    public Vector3[] MapRoute() => pathSettings.WorldCoords
        ? pathSettings.OriginalMapPath
        : mapRoute;

    public Vector3[] PathingRoute()
    {
        return navigation.TotalRoute;
    }

    public bool HasNext()
    {
        return navigation.HasNext();
    }

    public Vector3 NextMapPoint()
    {
        return navigation.NextMapPoint();
    }

    #endregion

    public FollowRouteGoal(
        float cost,
        PathSettings pathSettings,
        ILogger<FollowRouteGoal> logger,
        ConfigurableInput input, Wait wait, PlayerReader playerReader,
        AddonBits bits,
        ClassConfiguration classConfig,
        Navigation navigation,
        ThreatFinder threatFinder,
        IMountHandler mountHandler, TargetFinder targetFinder,
        IBlacklist targetBlacklist,
        RouteGenerator routeGenerator,
        WorldMapAreaDB worldMapAreaDB,
        bool pathOnly = false)
    : base("Follow " + pathSettings.DisplayName)
    {
        this.cost = cost;
        this.routeGenerator = routeGenerator;
        this.worldMapAreaDB = worldMapAreaDB;

        this.logger = logger;
        this.input = input;
        this.wait = wait;
        this.classConfig = classConfig;
        this.playerReader = playerReader;
        this.bits = bits;
        this.threatFinder = threatFinder;
        this.pathSettings = pathSettings;
        this.pathOnly = pathOnly;
        this.mountHandler = mountHandler;
        this.targetFinder = targetFinder;
        this.targetBlacklist = targetBlacklist;

        npcNameToFind = classConfig.TargetNeutral
            ? NpcNames.Enemy | NpcNames.Neutral
            : NpcNames.Enemy;

        if (pathSettings.Requirements.Count > 0)
        {
            Keys = [
             new KeyAction() {
                RequirementsRuntime = pathSettings.RequirementsRuntime,
                Name = "Follow " + pathSettings.DisplayName
            }];
        }

        pathSettings.Finished = () => !navigation.HasWaypoint();

        this.navigation = navigation;
        navigation.RouteFile = pathSettings.FileName;
        navigation.OnPathCalculated += Navigation_OnPathCalculated;
        navigation.OnDestinationReached += Navigation_OnDestinationReached;
        navigation.OnWayPointReached += Navigation_OnWayPointReached;
        navigation.OnNoPathFound += Navigation_OnNoPathFound;

        if (classConfig.GatheringMode)
        {
            AddPrecondition(GoapKey.dangercombat, false);
            navigation.OnAnyPointReached += Navigation_OnWayPointReached;
        }
        else
        {
            AddPrecondition(GoapKey.damagedone, false);
            AddPrecondition(GoapKey.damagetaken, false);

            AddPrecondition(GoapKey.producedcorpse, false);
            AddPrecondition(GoapKey.consumecorpse, false);
        }

        sideActivityCts = new();
        sideActivityManualReset = new(false);

        StartSideActivityThread();
    }

    private void StartSideActivityThread()
    {
        if (classConfig.GatheringMode)
        {
            if (classConfig.GatherFindKeyConfig.Length <= 1)
                return;

            sideActivityThread = new(() => RunSideActivity(Thread_AttendedGather)) { IsBackground = true };
        }
        else
        {
            if (pathOnly)
                return;

            sideActivityThread = new(() => RunSideActivity(Thread_LookingForTarget)) { IsBackground = true };
        }

        sideActivityThread.Start();
    }

    private void JoinSideActivityThread()
    {
        if (sideActivityThread != null && Thread.CurrentThread != sideActivityThread)
            sideActivityThread.Join();

        sideActivityThread = null;
    }

    private void RestartSideActivityThread()
    {
        JoinSideActivityThread();
        sideActivityCts.Dispose();
        sideActivityCts = new();
        StartSideActivityThread();
    }

    public void Dispose()
    {
        sideActivityCts.Cancel();
        sideActivityManualReset.Set();
        // The worker uses the process-wide input. Do not let it outlive this
        // profile and race the next session's movement or target selection.
        JoinSideActivityThread();

        navigation.Dispose();
        sideActivityCts.Dispose();
        sideActivityManualReset.Dispose();
    }

    private void Abort()
    {
        sideActivityCts.Cancel();
        sideActivityManualReset.Set();
        JoinSideActivityThread();
        sideActivityManualReset.Reset();

        if (!targetBlacklist.Is())
            navigation.StopMovement();

        navigation.Stop();

        sideActivityManualReset.Reset();
        targetFinder.Reset();
    }

    private void Resume(bool resetPathFailures = false)
    {
        SendGoapEvent(FollowRouteChanged.Instance);

        EnsureGenerated();
        if (mapRoute.Length == 0)
        {
            navigation.SetWayPoints([]);
            return;
        }

        if (sideActivityCts.IsCancellationRequested)
        {
            RestartSideActivityThread();
        }
        sideActivityManualReset.Set();

        if (!navigation.HasWaypoint() || refillByOther)
        {
            refillByOther = false;
            RefillWaypoints(true);
        }
        else
        {
            navigation.Resume(resetPathFailures);
        }

        if (!pathOnly && playerReader.Class != UnitClass.Druid)
            MountIfPossible();

        onEnterTime = DateTime.UtcNow;
    }

    public void OnGoapEvent(GoapEventArgs e)
    {
        if (e.GetType() == typeof(PauseEvent))
        {
            navigation.Pause();
            sideActivityManualReset.Reset();
        }
        else if (e.GetType() == typeof(AbortEvent))
        {
            Abort();
        }
        else if (e.GetType() == typeof(ResumeEvent))
        {
            consecutivePathFailures = 0;
            Resume(resetPathFailures: true);
        }
        else if (e.GetType() == typeof(FollowRouteChanged))
        {
            refillByOther = true;
        }
    }

    public override void OnEnter() => Resume();

    public override void OnExit() => Abort();

    public override void Update()
    {
        if (Volatile.Read(ref sideActivityFailure) is Exception failure)
            throw new InvalidOperationException("Route side activity failed.", failure);

        if (bits.Target() && bits.Target_Dead())
        {
            Log("Has target but its dead.");
            input.PressClearTarget();
            wait.Update();

            if (bits.Target())
            {
                SendGoapEvent(ScreenCaptureEvent.Default);
                LogWarning("Unable to clear target! Check Bindpad settings!");
            }
        }

        if (bits.Drowning())
        {
            input.PressJumpAscend();
        }

        if (bits.Combat() && !classConfig.GatheringMode) { return; }

        if (!sideActivityCts.IsCancellationRequested)
        {
            CancellationToken navigationToken = sideActivityCts.Token;
            try
            {
                navigation.Update(navigationToken);
            }
            catch (OperationCanceledException) when (navigationToken.IsCancellationRequested)
            {
                // Target search cancels route movement from another thread. A timed
                // turn can observe that cancellation before this GOAP tick ends.
            }
        }
        else
        {
            if (!bits.Target() || Environment.TickCount64 - Interlocked.Read(ref targetHandoffStartedAt) >= 750)
            {
                // GOAP selected this route again, so the target was never
                // accepted by a combat goal. Do not suspend navigation forever.
                if (bits.Target())
                {
                    LogWarning("Target handoff timed out; clearing target and resuming route");
                    input.PressClearTarget();
                    wait.Update();
                }
                RestartSideActivityThread();
                sideActivityManualReset.Set();
            }
        }

        if (!pathOnly)
            RandomJump();

        wait.Update();
    }

    private void Thread_LookingForTarget()
    {
        sideActivityManualReset.Wait();

        while (!sideActivityCts.IsCancellationRequested)
        {
            if (pathSettings.CanRunSideActivity() &&
                targetFinder.Search(npcNameToFind, bits.Target_NotDead, sideActivityCts.Token))
            {
                if (bits.Target() && (targetBlacklist.Is() ||
                    (!bits.Target_Hostile() && !classConfig.TargetNeutral)))
                {
                    Log("Blacklisted target found, clearing target");
                    targetFinder.DeferSearchAfterRejectedTarget();
                    input.PressClearTarget();
                    wait.Update(sideActivityCts.Token);
                    continue; // Don't fall through - loop again to find a valid target
                }

                if (bits.Target())
                {
                    Log("Found target!");
                    Interlocked.Exchange(ref targetHandoffStartedAt, Environment.TickCount64);
                    sideActivityCts.Cancel();
                    sideActivityManualReset.Reset();
                }
            }

            wait.Update(sideActivityCts.Token);
            if (sideActivityCts.IsCancellationRequested)
                break;
            sideActivityManualReset.Wait();
        }

        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("LookingForTarget Thread stopped!");
    }

    private void RunSideActivity(Action activity)
    {
        try
        {
            while (!sideActivityCts.IsCancellationRequested)
            {
                try { activity(); return; }
                catch (AddonFrameTimeoutException)
                {
                    sideActivityManualReset.Wait(sideActivityCts.Token);
                }
            }
        }
        catch (OperationCanceledException) when (sideActivityCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Volatile.Write(ref sideActivityFailure, ex);
            logger.LogError(ex, "Route side activity worker failed");
        }
    }

    private void Thread_AttendedGather()
    {
        sideActivityManualReset.Wait();

        while (!sideActivityCts.IsCancellationRequested)
        {
            if ((DateTime.UtcNow - onEnterTime).TotalMilliseconds > MIN_TIME_TO_START_CYCLE_PROFESSION)
            {
                AlternateGatherTypes();
            }
            sideActivityCts.Token.WaitHandle.WaitOne(CYCLE_PROFESSION_PERIOD);
            if (sideActivityCts.IsCancellationRequested)
                break;
            sideActivityManualReset.Wait();
        }

        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("AttendedGather Thread stopped!");
    }

    private void AlternateGatherTypes()
    {
        var oldestKey = classConfig.GatherFindKeyConfig.MaxBy(x => x.SinceLastClickMs);
        if (!playerReader.IsCasting() &&
            oldestKey?.SinceLastClickMs > CYCLE_PROFESSION_PERIOD)
        {
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("[{Key}] {Name} pressed for {Duration}ms", oldestKey.Key, oldestKey.Name, InputDuration.DefaultPress);
            input.PressRandom(oldestKey);
            oldestKey.SetClicked();
        }
    }

    private void MountIfPossible()
    {
        if (pathOnly)
            return;

        float totalDistance = VectorExt.TotalDistance<Vector3>(navigation.TotalRoute, VectorExt.WorldDistanceXY);

        if (classConfig.UseMount && mountHandler.CanMount() &&
            (MountHandler.ShouldMount(totalDistance) ||
            (navigation.TotalRoute.Length > 0 &&
            mountHandler.ShouldMount(navigation.TotalRoute[^1]))
            ))
        {
            Log("Mount up");
            mountHandler.MountUp();
            navigation.ResetStuckParameters();
        }
    }

    #region Refill rules

    private void Navigation_OnPathCalculated()
    {
        MountIfPossible();
    }

    private void Navigation_OnNoPathFound()
    {
        if (++consecutivePathFailures >= 3)
            throw new NavigationBlockedException($"Route '{pathSettings.FileName}' has three consecutive failed waypoint queries.");

        navigation.SkipCurrentWaypoint();
        if (!navigation.HasWaypoint())
            RefillWaypoints(false, skipClosest: true);
    }

    private void Navigation_OnDestinationReached()
    {
        if (debug)
            LogDebug("Navigation_OnDestinationReached");

        RefillWaypoints(false);
        MountIfPossible();
    }

    private void Navigation_OnWayPointReached()
    {
        consecutivePathFailures = 0;
        MountIfPossible();
    }

    /// <summary>
    /// Builds a generated route the first time this goal actually runs, rather than at
    /// session start.
    ///
    /// <para>Every path in the profile gets a goal, including ones whose requirements can
    /// never pass in this session - a Human character still carries the Draenei entries.
    /// Generating all of them up front cost ~1.8s of startup flooding navmesh connectivity
    /// and pathing legs for routes that would never be walked.</para>
    /// </summary>
    private void EnsureGenerated()
    {
        if (pathSettings.Generate == null || pathSettings.GenerateContext != null)
            return;

        RouteGenerator.Context? context =
            routeGenerator.TryBuildContext(pathSettings.Generate);

        if (context == null)
        {
            // Leaves Generated false, so CanRun() drops this goal and GOAP falls through
            // to the next path instead of walking an empty route.
            pathSettings.SetWorldPath([], pathSettings.UIMapId, worldMapAreaDB);
            return;
        }

        pathSettings.GenerateContext = context;

        int seed = RouteSeed.For(
            pathSettings.Generate.Seed ?? classConfig.ResolvedSeed, pathSettings.Id, lap: 0);

        pathSettings.SetWorldPath(
            routeGenerator.Sample(context, pathSettings.Generate, seed),
            context.Target.UIMapId, worldMapAreaDB, routeGenerator.LastRouteIsDense);

        ApplyWaypointDensity();
    }

    /// <summary>
    /// A densified route is hundreds of points a few yards apart, so Navigation's
    /// average-spacing heuristic works as designed. Only a route whose legs could not be
    /// pathed stays sparse and needs every hop forced through the pathfinder.
    /// </summary>
    private void ApplyWaypointDensity()
    {
        navigation.SparseWaypoints =
            pathSettings.Generate != null && !pathSettings.RouteIsDense;
    }

    public void RefillWaypoints(bool onlyClosest, bool skipClosest = false)
    {
        if (mapRoute.Length == 0)
        {
            navigation.SetWayPoints([]);
            return;
        }
        Log($"{nameof(RefillWaypoints)} - findClosest:{onlyClosest} - ThereAndBack:{pathSettings.PathThereAndBack}");

        // A Wander route is not walked twice. Re-sampling costs a cached component lookup
        // per stop - no pathfinding - so the lap boundary is the natural place to do it,
        // and the bot never retraces the line it just walked.
        if (!onlyClosest &&
            pathSettings.Generate is { Mode: RouteGenMode.Wander } gen &&
            pathSettings.GenerateContext is { } context)
        {
            pathSettings.Lap++;

            int seed = RouteSeed.For(
                gen.Seed ?? classConfig.ResolvedSeed, pathSettings.Id, pathSettings.Lap);

            Vector3[] fresh = routeGenerator.Sample(context, gen, seed);
            if (fresh.Length > 0)
            {
                pathSettings.SetWorldPath(fresh, context.Target.UIMapId, worldMapAreaDB,
                    routeGenerator.LastRouteIsDense);
                ApplyWaypointDensity();
                Log($"{nameof(RefillWaypoints)} - regenerated {fresh.Length} waypoints for lap {pathSettings.Lap}");
            }
        }

        Span<Vector3> path = stackalloc Vector3[mapRoute.Length];
        mapRoute.CopyTo(path);

        Vector3 playerPos;
        if (pathSettings.WorldCoords)
        {
            playerPos = playerReader.WorldPos;

            float distanceToFirst = playerPos.WorldDistanceXYTo(path[0]);
            float distanceToLast = playerPos.WorldDistanceXYTo(path[^1]);

            if (distanceToLast < distanceToFirst)
                path.Reverse();

            int closestIndex = 0;
            Vector3 closestPoint = Vector3.Zero;
            float distance = float.MaxValue;

            for (int i = 0; i < path.Length; i++)
            {
                float d = playerPos.WorldDistanceXYTo(path[i]);
                if (d < distance)
                {
                    distance = d;
                    closestIndex = i;
                    closestPoint = path[i];
                }
            }

            if (onlyClosest)
            {
                if (debug)
                    LogDebug($"{nameof(RefillWaypoints)}: Closest wayPoint: {closestPoint}");

                navigation.SetWorldWayPoints(stackalloc Vector3[1] { closestPoint });
                return;
            }

            if (skipClosest)
            {
                int nextIndex = Math.Min(closestIndex + 1, path.Length);
                navigation.SetWorldWayPoints(path[nextIndex..]);
                return;
            }

            if (closestPoint == path[0] || closestPoint == path[^1])
            {
                if (pathSettings.PathThereAndBack)
                    navigation.SetWorldWayPoints(path);
                else
                {
                    path.Reverse();
                    navigation.SetWorldWayPoints(path);
                }
            }
            else
            {
                Span<Vector3> points = path[closestIndex..];
                Log($"{nameof(RefillWaypoints)} - Set destination from closest to nearest endpoint - with {points.Length} waypoints");
                navigation.SetWorldWayPoints(points);
            }
        }
        else
        {
            playerPos = playerReader.MapPos;

            float mapDistanceToFirst = playerPos.MapDistanceXYTo(path[0]);
            float mapDistanceToLast = playerPos.MapDistanceXYTo(path[^1]);

            if (mapDistanceToLast < mapDistanceToFirst)
                path.Reverse();

            int closestIndex = 0;
            Vector3 mapClosestPoint = Vector3.Zero;
            float distance = float.MaxValue;

            for (int i = 0; i < path.Length; i++)
            {
                float d = playerPos.MapDistanceXYTo(path[i]);
                if (d < distance)
                {
                    distance = d;
                    closestIndex = i;
                    mapClosestPoint = path[i];
                }
            }

            if (onlyClosest)
            {
                if (debug)
                    LogDebug($"{nameof(RefillWaypoints)}: Closest wayPoint: {mapClosestPoint}");

                navigation.SetMapWayPoints(stackalloc Vector3[1] { mapClosestPoint });
                return;
            }

            if (skipClosest)
            {
                int nextIndex = Math.Min(closestIndex + 1, path.Length);
                navigation.SetMapWayPoints(path[nextIndex..]);
                return;
            }

            if (mapClosestPoint == path[0] || mapClosestPoint == path[^1])
            {
                if (pathSettings.PathThereAndBack)
                    navigation.SetMapWayPoints(path);
                else
                {
                    path.Reverse();
                    navigation.SetMapWayPoints(path);
                }
            }
            else
            {
                Span<Vector3> points = path[closestIndex..];
                Log($"{nameof(RefillWaypoints)} - Set destination from closest to nearest endpoint - with {points.Length} waypoints");
                navigation.SetMapWayPoints(points);
            }
        }
    }

    #endregion

    public void ReceivePath(Vector3[] oldMap, Vector3[] newMap)
    {
        // TODO: Cheap way to avoid override all FollowRouteGoal
        // to the same path
        if (mapRoute.SequenceEqual(oldMap))
        {
            this.mapRoute = newMap;
        }
    }

    private void RandomJump()
    {
        if (bits.Grounded() &&
            (DateTime.UtcNow - onEnterTime).TotalSeconds > 5 &&
            classConfig.Jump.SinceLastClickMs > Random.Shared.Next(10_000, 25_000))
        {
            Log("Random jump");
            input.PressJump();
        }
    }

    private void LogDebug(string text)
    {
        logger.LogDebug(text);
    }

    private void LogWarning(string text)
    {
        logger.LogWarning(text);
    }

    private void Log(string text)
    {
        logger.LogInformation(text);
    }
}
