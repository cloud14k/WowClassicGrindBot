#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;

using DotRecast.Core;
using DotRecast.Detour;

using Microsoft.Extensions.Logging;

using PPather.Graph;

using SharedLib;

using WowTriangles;

namespace PPather.Navmesh;

/// <summary>
/// In-process navmesh pathfinding engine for one continent:
/// ensure tiles -> resolve endpoints -> FindPath -> FindStraightPath ->
/// centripetal Catmull-Rom smoothing -> closest-point-on-poly re-validation.
/// Output shape mirrors the RemoteV3 server (SMOOTH_CATMULLROM|VALIDATE_CPOP)
/// that the WASD follower is already tuned for.
/// </summary>
public sealed class NavmeshPathfinder : IDisposable
{
    public const int MaxPolyPath = 4096;
    public const int MaxStraightPath = 512;
    /// <summary>Partial-result continuation budget (stitching from the furthest reached poly).</summary>
    public const int MaxContinuations = 8;

    /// <summary>
    /// Upper sanity cap, in tiles, on the configured corridor max-tiles
    /// (<see cref="SharedLib.NavmeshQueryOptions.CorridorMaxTiles"/>). Past this
    /// the load cost outweighs any route a wider band could still reveal.
    /// </summary>
    public const int MaxCorridorTileRadiusCap = 16;

    /// <summary>Widen-and-retry escalation factor: each stall doubles the band half-width.</summary>
    private const int CorridorWidenFactor = 2;

    /// <summary>A second pass clears the other edge at convex boundary corners.</summary>
    private const int EdgeMarginMaxIterations = 2;
    private const int CorridorRelaxPasses = 8;
    private const float PathTargetReachedToleranceYards = 0.5f;
    /// <summary>Minimum useful push progress in yards; below this a candidate is treated as blocked.</summary>
    private const float SnapEpsilon = 0.05f;
    private const float MarginEpsilon = 1e-3f;
    /// <summary>Minimum edge-push gain, as a fraction of the margin, for a push to be kept.</summary>
    private const float MinEdgePushGainFraction = 0.1f;
    /// <summary>Below this squared length a (should-be unit) wall normal is treated as degenerate.</summary>
    private const float MinValidNormalLengthSq = 0.5f;
    /// <summary>Reject a pushed candidate whose snap landed on a different floor.</summary>
    private const float MaxSnapVerticalDrift = 2f;

    /// <summary>
    /// How far the caller may have moved horizontally for the previously
    /// resolved surface to still describe the floor it is standing on. Beyond
    /// this the position change is a teleport (hearthstone, flight path, death)
    /// rather than walking, and the remembered height means nothing.
    /// </summary>
    public const float ContinuityRadiusYd = 80f;

    /// <summary>
    /// Column surfaces probed for a reachable one after a stalled search. A
    /// probe is a single poly-path query over already-loaded tiles, so the
    /// budget mainly bounds how many stacked floors a column may hide.
    /// </summary>
    public const int MaxRetargetCandidates = 8;

    /// <summary>
    /// Share of the straight-line distance a stalled attempt must have closed
    /// before its start position is taken as correct. Measured at Stormwind: a
    /// search seeded on the canal floor instead of the level above wandered
    /// 560yd and closed 5.6% of a 2692yd route before giving up.
    /// </summary>
    public const float MinHeadwayFraction = 0.15f;

    /// <summary>
    /// How long a widened band and a recorded stall stay valid. The follower
    /// re-requests every few seconds while it walks, and those requests hit the
    /// same tiles and the same geometry; re-deriving both from scratch each
    /// time cost 2.7-4.0s per request in a Wetlands run.
    /// </summary>
    public static readonly TimeSpan StallMemory = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How far the caller may move before a recorded stall stops describing
    /// their situation. Walking this far can open a route the previous position
    /// could not reach.
    /// </summary>
    public const float StallMemoRadiusYd = 150f;

    private static readonly Vector3 ValidateExtents = new(2f, 4f, 2f);

    /// <summary>
    /// Search box for <see cref="TrySampleWalkable"/>'s anchor. Deliberately short in y:
    /// the anchor carries a trustworthy height, and a tall box would let the probe climb to
    /// a roof or canopy poly - the exact failure the sampler exists to avoid.
    /// </summary>
    private static readonly Vector3 SampleAnchorExtents = new(4f, 8f, 4f);

    private readonly ILogger logger;
    private readonly NavmeshTileCache tiles;
    private readonly DtNavMeshQuery query;
    private readonly WowQueryFilter filter;
    private readonly NavmeshEndpointResolver resolver;
    private readonly ForeverNavmeshRuntimeCoverage? runtimeCoverage;
    // DotRecast query objects, filter state, continuity hints and corridor
    // retry memory are mutable. Serialize every public query against this one
    // pathfinder even though the underlying DtNavMesh supports read locks.
    private readonly object queryGate = new();
    private NavmeshPathQueryResult? lastQueryResult;
    private float jitterYards;
    private int? jitterSeed;
    private float edgeMarginYards;

    // Query knobs, resolved once from NavmeshQueryOptions in the constructor.
    private readonly int corridorTileRadius;
    private readonly int maxCorridorTileRadius;
    private readonly bool corridorWidenEnabled;
    private readonly bool skipWidenOnShortRoutes;
    private readonly float pathSpacingYd;

    // Surface the last query resolved the caller onto, and where that was.
    // A walking caller stays on it, which settles "which floor" for positions
    // that arrive without a usable height.
    private Vector3? lastResolvedFrom;

    private readonly List<(long PolyRef, Vector3 RcPos)> retargetCandidates = [];

    // Band half-width the last query settled on, and the destination it was
    // settled for. The follower re-requests the same destination as it walks,
    // and a widen it already paid for left those tiles resident - but an
    // unrelated route should not inherit the wider band and load tiles it has
    // no use for.
    private int stickyCorridorRadius;
    private long stickyEndRef;
    private Vector3 stickyFrom;
    private long stickyStamp;

    // Last search that ran out of room, so an identical repeat can answer from
    // what was already learned instead of re-walking the whole escalation.
    private long stalledEndRef;
    private Vector3 stalledFrom;
    private long stalledStamp;

    public NavmeshStats LastStats;

    /// <summary>Typed diagnostic for the most recent path query, or null when no failure was recorded.</summary>
    public NavmeshPathDiagnostic? LastDiagnostic { get; private set; }

    /// <summary>Atomic snapshot for the last completed path query on this instance.</summary>
    public NavmeshPathQueryResult? LastQueryResult => Volatile.Read(ref lastQueryResult);

    public NavmeshTileCache Tiles => tiles;

    /// <summary>
    /// Authored road / danger zones applied while searching. Assigning takes
    /// effect on the next query - no rebake, the navmesh itself is unchanged.
    /// </summary>
    public CostZones Zones
    {
        get
        {
            lock (queryGate)
                return filter.Zones;
        }
        set
        {
            lock (queryGate)
                filter.Zones = value;
        }
    }

    /// <summary>
    /// Radius in yards that interior waypoints may be displaced by, to keep
    /// repeated trips from retracing an identical line. 0 disables it.
    /// </summary>
    public float JitterYards
    {
        get { lock (queryGate) return jitterYards; }
        set { lock (queryGate) jitterYards = value; }
    }

    /// <summary>
    /// Seed for the displacement. Null draws a fresh non-deterministic seed per
    /// query; a value makes the same route reproduce the same path, which is
    /// what repeatable measurement needs.
    /// </summary>
    public int? JitterSeed
    {
        get { lock (queryGate) return jitterSeed; }
        set { lock (queryGate) jitterSeed = value; }
    }

    /// <summary>
    /// Query-time edge margin in yards: interior funnel corners closer than
    /// this to a boundary wall are pushed inward. One-sided by construction -
    /// a push is only kept when it strictly improves the point's own wall
    /// clearance, so corridors are at most centered and tight doorways are
    /// left unchanged. Query-time only: no rebake, not part of the settings
    /// hash. Seeded from <see cref="SharedLib.NavmeshQueryOptions.EdgeMargin"/>;
    /// 0 disables. Settable per-query for a one-off override.
    /// </summary>
    public float EdgeMarginYards
    {
        get { lock (queryGate) return edgeMarginYards; }
        set { lock (queryGate) edgeMarginYards = value; }
    }

    public struct NavmeshStats
    {
        public double EnsureMs;
        public double ResolveMs;
        public double FindMs;
        public double SmoothMs;
        public int TilesBaked;
        public int PolyPathLength;
        public int PointCount;
        public int PushedPoints;
        /// <summary>Continuation legs the corridor stitcher ran (1 = no stitching needed).</summary>
        public int Legs;
        /// <summary>Yards between the last path point and the resolved destination.</summary>
        public float EndGapYd;
        /// <summary>Yards the resolver moved the requested destination to put it on the mesh.</summary>
        public float ResolveShiftYd;
        /// <summary>The live player's stale start height was replaced by the surface at their XY.</summary>
        public bool StartHeightRecovered;
        /// <summary>Corridor band half-width in tiles the final attempt used.</summary>
        public int CorridorRadius;
        /// <summary>Times the band was widened after a stalled search.</summary>
        public int Widenings;
        /// <summary>Tiles stitched into the mesh when the query finished.</summary>
        public int ResidentTiles;
        /// <summary>The destination was re-aimed at a reachable surface in the same column.</summary>
        public bool Retargeted;
        /// <summary>Height between the requested destination surface and the one used.</summary>
        public float RetargetDropYd;
        /// <summary>The escalation was skipped because this destination stalled moments ago.</summary>
        public bool StallMemoHit;
        /// <summary>The smoothed path was replaced with a connected polygon corridor.</summary>
        public bool CorridorFallback;
    }

    // world == null makes a disk-only pathfinder: it answers over already-baked
    // tiles (path/height queries) but never bakes, so it needs no game files.
    public NavmeshPathfinder(ILogger logger, ChunkedTriangleCollection? world, string cacheDir,
        NavmeshBakeOptions bake, NavmeshQueryOptions queryOptions, float? minWorldZ = null,
        ForeverNavmeshRuntimeCoverage? runtimeCoverage = null,
        int maxResidentTiles = NavmeshTileCache.MaxResidentTiles)
    {
        this.logger = logger;
        this.runtimeCoverage = runtimeCoverage;

        corridorTileRadius = Math.Clamp(queryOptions.CorridorTiles, 1, MaxCorridorTileRadiusCap);
        maxCorridorTileRadius = Math.Clamp(queryOptions.CorridorMaxTiles, 1, MaxCorridorTileRadiusCap);
        corridorWidenEnabled = queryOptions.CorridorWiden;
        skipWidenOnShortRoutes = queryOptions.SkipWidenShortRoutes;
        pathSpacingYd = queryOptions.PathSpacing;
        EdgeMarginYards = queryOptions.EdgeMargin;
        stickyCorridorRadius = corridorTileRadius;

        tiles = new NavmeshTileCache(logger, world, cacheDir, bake, corridorTileRadius, minWorldZ,
            runtimeCoverage, maxResidentTiles);
        query = new DtNavMeshQuery(tiles.NavMesh);
        filter = new WowQueryFilter();
        resolver = new NavmeshEndpointResolver(query, filter);
    }

    public void Dispose()
    {
        lock (queryGate)
            tiles.Dispose();
    }

    /// <summary>
    /// Walkable-surface height at a world (x, y), independent of any z guess:
    /// probes the nearest poly with a tall vertical search box so a z-less query
    /// still snaps to the surface. Loads the covering tile from disk if baked but
    /// never bakes (so it needs no game files); returns false when no navmesh
    /// covers the point.
    /// </summary>
    public bool TryGetHeight(float worldX, float worldY, out float z)
    {
        lock (queryGate)
            return TryGetHeightCore(worldX, worldY, out z);
    }

    /// <summary>Resolves the player's missing height using the same floor rules as route starts.</summary>
    public bool TryResolvePlayerPosition(Vector3 hint, bool indoors, out Vector3 position, out long polyRef)
    {
        lock (queryGate)
        {
            tiles.EnsureTilesForSegment(hint, hint);
            tiles.Lock.EnterReadLock();
            try
            {
                filter.BeginQuery();
                return resolver.TryResolve(hint, indoors, out polyRef, out position, ContinuityHint(hint)) &&
                    WithinEndpointExtents(hint, position, NavmeshEndpointResolver.VerticalExtentFar);
            }
            finally { tiles.Lock.ExitReadLock(); }
        }
    }

    private bool TryGetHeightCore(float worldX, float worldY, out float z)
    {
        z = 0f;
        Vector3 wow = new(worldX, worldY, 0f);

        // Always request the endpoint ring. The tile containing the point can
        // be a certified empty tile while a nearby walkable tile is still
        // within the query extents; EnsureTilesForSegment handles that case by
        // requesting edge-adjacent tiles and does not bake absent disk tiles.
        tiles.EnsureTilesForSegment(wow, wow);

        // Horizontal box tight to the point; vertical box tall enough to span
        // any WoW column so a z=0 query still lands on the surface.
        Vector3 extents = new(8f, 4096f, 8f);
        Vector3 rc = NavmeshCoords.ToRc(wow);

        tiles.Lock.EnterReadLock();
        try
        {
            filter.BeginQuery();
            DtStatus status = query.FindNearestPoly(rc, extents, filter,
                out long refs, out Vector3 nearest, out _);
            if (!status.Succeeded() || refs == 0)
            {
                return false;
            }

            if (!query.ClosestPointOnPoly(refs, rc, out Vector3 closest, out _).Succeeded())
            {
                closest = nearest;
            }

            z = NavmeshCoords.ToWow(closest).Z;
            return true;
        }
        finally
        {
            tiles.Lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Snaps a caller-chosen point onto the nearest walkable polygon, returning both the
    /// on-mesh position and the poly it landed on.
    ///
    /// <para><b>Why not <c>FindRandomPointWithinCircle</c>.</b> Letting Detour pick the
    /// point is the obvious approach and it was the first one here, but it is <i>not
    /// reproducible across processes</i>: the search walks polygons whose refs encode tile
    /// slot indices, and slot assignment depends on the order tiles happened to become
    /// resident. Two runs with the same seed produced different routes. Snapping a point the
    /// caller derived from its own seeded RNG keeps the whole decision on the caller's side,
    /// where the seed actually controls it, while still ending up on the mesh by
    /// construction rather than by a test applied afterwards.</para>
    ///
    /// <para>On-mesh is <b>not</b> the same as reachable - a rooftop, a ledge and a tree
    /// canopy are all walkable polys, merely disconnected from the floor the caller means.
    /// Callers must still check connectivity (and their own height band) against
    /// <paramref name="polyRef"/>.</para>
    /// </summary>
    public bool TrySnapWalkable(Vector3 wowPointHint, out Vector3 wowPoint, out long polyRef)
    {
        lock (queryGate)
            return TrySnapWalkableCore(wowPointHint, out wowPoint, out polyRef);
    }

    private bool TrySnapWalkableCore(Vector3 wowPointHint, out Vector3 wowPoint, out long polyRef)
    {
        wowPoint = wowPointHint;
        polyRef = 0;

        // Do not reject an empty point tile before asking the cache to load its
        // endpoint ring. The nearest walkable polygon may live in an adjacent
        // tile, especially at coastlines and tile seams.
        tiles.EnsureTilesForSegment(wowPointHint, wowPointHint);

        Vector3 rc = NavmeshCoords.ToRc(wowPointHint);

        tiles.Lock.EnterReadLock();
        try
        {
            filter.BeginQuery();

            // Tight box on purpose. The caller supplies a hint whose height it trusts (it is
            // offset from a real spawn position), and a tall box is exactly what lets a probe
            // climb onto a roof or canopy above the floor that was meant.
            DtStatus status = query.FindNearestPoly(rc, SampleAnchorExtents, filter,
                out long refs, out Vector3 nearest, out _);

            if (!status.Succeeded() || refs == 0)
            {
                return false;
            }

            if (!query.ClosestPointOnPoly(refs, rc, out Vector3 closest, out _).Succeeded())
            {
                closest = nearest;
            }

            wowPoint = NavmeshCoords.ToWow(closest);
            polyRef = refs;
            return true;
        }
        finally
        {
            tiles.Lock.ExitReadLock();
        }
    }

    public Path? FindPath(Vector3 wowFrom, Vector3 wowTo, bool? startIndoors) =>
        FindPathWithResult(wowFrom, wowTo, startIndoors).Path;

    /// <summary>
    /// Executes one complete path query while holding the pathfinder's query
    /// gate and returns the path with the diagnostic and statistics captured
    /// before another query can mutate shared Detour state.
    /// </summary>
    public NavmeshPathQueryResult FindPathWithResult(Vector3 wowFrom, Vector3 wowTo,
        bool? startIndoors, NavmeshPathQueryOptions? options = null)
    {
        lock (queryGate)
        {
            NavmeshPathQueryOptions resolvedOptions = options ??
                new NavmeshPathQueryOptions(jitterYards, jitterSeed, edgeMarginYards);
            Path? path = FindPathCore(wowFrom, wowTo, startIndoors, resolvedOptions);
            NavmeshPathQueryResult result = new(Guid.NewGuid(), wowFrom, wowTo,
                path, LastDiagnostic, LastStats);
            Volatile.Write(ref lastQueryResult, result);
            return result;
        }
    }

    private Path? FindPathCore(Vector3 wowFrom, Vector3 wowTo, bool? startIndoors,
        NavmeshPathQueryOptions options)
    {
        LastStats = default;
        LastDiagnostic = null;
        filter.BeginQuery();
        NavmeshTileCoordinate startTile = TileFor(wowFrom);
        NavmeshTileCoordinate endTile = TileFor(wowTo);
        if (runtimeCoverage is not null)
        {
            if (!runtimeCoverage.ContainsExpectedTile(startTile.X, startTile.Z))
                return Fail(NavmeshPathFailureReason.OutsideCertifiedCoverage, startTile, endTile, startTile);
            if (!runtimeCoverage.ContainsExpectedTile(endTile.X, endTile.Z))
                return Fail(NavmeshPathFailureReason.OutsideCertifiedCoverage, startTile, endTile, endTile);
            // A point just across a tile seam may snap within the permitted
            // endpoint extents to an adjacent walkable tile. Empty is a final
            // failure classification only after that endpoint ring is queried.
        }

        int bakedBefore = tiles.TilesBakedThisSession;

        long t0 = Stopwatch.GetTimestamp();
        tiles.EnsureTilesForSegment(wowFrom, wowTo);
        LastStats.EnsureMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        LastStats.TilesBaked = tiles.TilesBakedThisSession - bakedBefore;

        tiles.Lock.EnterReadLock();
        try
        {
            long t1 = Stopwatch.GetTimestamp();
            bool destinationHeightUnknown = wowTo.Z == 0 || options.DestinationHeightInferred;
            Vector3 destinationHint = destinationHeightUnknown ? new(wowTo.X, wowTo.Y, 0) : wowTo;

            bool startResolved = resolver.TryResolve(wowFrom, startIndoors, out long startRef, out Vector3 resolvedFrom,
                ContinuityHint(wowFrom));
            if (runtimeCoverage is not null)
            {
                startResolved &= WithinEndpointExtents(wowFrom, resolvedFrom, NavmeshEndpointResolver.VerticalExtentFar);
                if (!startResolved && options.AllowInferredStartRecovery && startIndoors == false && wowFrom.Z != 0 &&
                    tiles.GetTileStatus(startTile.X, startTile.Z) == NavmeshRuntimeTileStatus.Loaded &&
                    resolver.TryResolveUniqueSurface(wowFrom, out startRef, out resolvedFrom))
                {
                    startResolved = true;
                    LastStats.StartHeightRecovered = true;
                }
            }

            if (!startResolved ||
                !resolver.TryResolve(destinationHint, null, out long endRef, out Vector3 resolvedTo, resolvedFrom.Z))
            {
                LastStats.ResolveMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
                return Fail(ClassifyEndpointFailure(startTile, endTile), startTile, endTile,
                    FindAffectedEndpoint(startTile, endTile));
            }

            LastStats.ResolveMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    "Navmesh resolve: from ({FromX},{FromY},{FromZ}) -> ({RFromX},{RFromY},{RFromZ}) | " +
                    "to ({ToX},{ToY},{ToZ}) -> ({RToX},{RToY},{RToZ})",
                    wowFrom.X, wowFrom.Y, wowFrom.Z, resolvedFrom.X, resolvedFrom.Y, resolvedFrom.Z,
                    wowTo.X, wowTo.Y, wowTo.Z, resolvedTo.X, resolvedTo.Y, resolvedTo.Z);
            }

            Vector3 rcStart = NavmeshCoords.ToRc(resolvedFrom);
            Vector3 rcEnd = NavmeshCoords.ToRc(resolvedTo);

            long t2 = Stopwatch.GetTimestamp();
            List<long> pointRefs = [];
            List<Vector3>? rcPoints = FindRcPath(startRef, endRef, ref rcStart, ref rcEnd, pointRefs,
                destinationHeightUnknown);
            LastStats.FindMs = Stopwatch.GetElapsedTime(t2).TotalMilliseconds;

            // A retarget moves an endpoint onto a surface that is actually
            // connected, so the arrival check has to measure against it - and
            // a corrected start can become continuity memory once validated.
            resolvedTo = NavmeshCoords.ToWow(rcEnd);

            if (rcPoints == null || rcPoints.Count == 0)
            {
                return Fail(NavmeshPathFailureReason.PathUnreachable, startTile, endTile, null);
            }

            // Reject wide endpoint substitutions outside the original near
            // extents. Explicit destination heights remain strict; a height
            // inferred from the mesh and the live player start may use the
            // resolver's bounded far snap. Only an unknown destination may
            // select another reachable floor in a certified Forever cache.
            if (runtimeCoverage is not null)
            {
                Vector3 snappedFrom = NavmeshCoords.ToWow(rcStart);
                Vector3 startHint = LastStats.StartHeightRecovered ? new(wowFrom.X, wowFrom.Y, 0) : wowFrom;
                bool startWithinExtents = WithinEndpointExtents(startHint, snappedFrom,
                    NavmeshEndpointResolver.VerticalExtentFar);
                bool endWithinExtents = WithinEndpointExtents(destinationHint, resolvedTo, EndpointHeightSnapToleranceYd);
                if (!startWithinExtents || !endWithinExtents)
                {
                    logger.LogWarning(
                        "Navmesh rejected resolved endpoints: start ({FromX},{FromY},{FromZ}) -> ({ResolvedFromX},{ResolvedFromY},{ResolvedFromZ}), " +
                        "destination ({ToX},{ToY},{ToZ}) -> ({ResolvedToX},{ResolvedToY},{ResolvedToZ}), inferred height={InferredHeight}.",
                        wowFrom.X, wowFrom.Y, wowFrom.Z, snappedFrom.X, snappedFrom.Y, snappedFrom.Z,
                        wowTo.X, wowTo.Y, wowTo.Z, resolvedTo.X, resolvedTo.Y, resolvedTo.Z, options.DestinationHeightInferred);
                    return Fail(NavmeshPathFailureReason.NoWalkableSurface, startTile, endTile, null);
                }
            }

            long pathStartRef = pointRefs[0] != 0 ? pointRefs[0] : startRef;

            if (options.JitterYards > 0f)
            {
                ApplyJitter(rcPoints, pointRefs, options.JitterYards, options.JitterSeed);
            }

            // After jitter so a random displacement can never undo the safety
            // margin; before smoothing so the spline curves through the pushed
            // corners.
            if (options.EdgeMarginYards > 0f)
            {
                ApplyEdgeMargin(rcPoints, pointRefs, options.EdgeMarginYards);
            }

            long t3 = Stopwatch.GetTimestamp();
            List<Vector3> smoothed = CatmullRom.Smooth(rcPoints, pathSpacingYd);
            ValidateOnMesh(smoothed, options.EdgeMarginYards);
            if (runtimeCoverage is not null)
            {
                // A point-by-point nearest-poly projection can cut a corner or
                // jump below a bridge. Follow connected surfaces from the
                // resolved start instead. If the spline leaves the corridor,
                // follow the existing Detour polygon corridor instead.
                if (!TryFollowConnectedSurface(smoothed, pathStartRef, out List<Vector3> connected))
                {
                    LastStats.CorridorFallback = true;
                    if (!TryFollowDetourCorridor(pathStartRef, rcStart, rcEnd, out connected, out List<long> corridorRefs))
                        return Fail(NavmeshPathFailureReason.PathUnreachable, startTile, endTile, null);
                    // The corridor replaces the entire spline, including all
                    // previously inset corners. Restore clearance on this path
                    // too; a reachable funnel hugging a wall is not a trackable
                    // keyboard route. Validate both adjacent legs for each push.
                    ApplyConnectedEdgeMargin(connected, corridorRefs, options.EdgeMarginYards);
                    RelaxConnectedCorridor(connected, corridorRefs, options.EdgeMarginYards);
                }
                smoothed = connected;
            }
            LastStats.SmoothMs = Stopwatch.GetElapsedTime(t3).TotalMilliseconds;
            LastStats.PointCount = smoothed.Count;

            List<Vector3> wowPoints = new(smoothed.Count);
            for (int i = 0; i < smoothed.Count; i++)
            {
                wowPoints.Add(NavmeshCoords.ToWow(smoothed[i]));
            }

            // Measured against the resolved destination, not the raw request:
            // callers routinely pass z=0 or a map-coordinate height, and the
            // resolver moves the target onto the mesh before the search starts.
            // Comparing with the request would report that relocation as a
            // truncated path.
            LastStats.EndGapYd = Vector3.Distance(wowPoints[^1], resolvedTo);
            LastStats.ResolveShiftYd = Vector3.Distance(wowTo, resolvedTo);
            LastStats.ResidentTiles = tiles.ResidentTileCount;

            if (LastStats.EndGapYd > PathTargetReachedToleranceYards)
            {
                RecordFailure(NavmeshPathFailureReason.PathUnreachable, startTile, endTile, null);
            }
            else
            {
                // A failed diagnostic/API query on another floor is not an
                // observation of where the live player has been walking.
                lastResolvedFrom = NavmeshCoords.ToWow(rcStart);
                if (LastStats.StartHeightRecovered)
                    logger.LogInformation("Recovered live player start height at ({X},{Y}): {PreviousZ:F2} -> {SurfaceZ:F2}.",
                        wowFrom.X, wowFrom.Y, wowFrom.Z, lastResolvedFrom.Value.Z);
            }
            return new Path(wowPoints);
        }
        finally
        {
            tiles.Lock.ExitReadLock();
        }
    }

    private static bool WithinEndpointExtents(Vector3 requested, Vector3 resolved, float maxVerticalSnapYd) =>
        MathF.Abs(requested.X - resolved.X) <= NavmeshEndpointResolver.HorizontalExtent &&
        MathF.Abs(requested.Y - resolved.Y) <= NavmeshEndpointResolver.HorizontalExtent &&
        (requested.Z == 0 || MathF.Abs(requested.Z - resolved.Z) <= maxVerticalSnapYd);

    // A route destination carries the route author/server's intended height.
    // Preserve a tight bound so a Forever query cannot silently switch floors.
    private const float EndpointHeightSnapToleranceYd = NavmeshEndpointResolver.VerticalExtentNear + 0.25f;

    // Called only inside queryGate and tiles.Lock's read section. Every sample
    // is projected onto a surface reached from its predecessor, never onto a
    // globally nearest polygon on another floor. DNM/bake settings are unchanged.
    private bool TryFollowConnectedSurface(List<Vector3> points, long startRef, out List<Vector3> result)
    {
        result = [points[0]];
        Vector3 current = points[0];
        long currentRef = startRef;
        Span<long> visited = stackalloc long[512];
        float spacing = pathSpacingYd > 0 ? MathF.Min(pathSpacingYd, 2.5f) : 2.5f;
        for (int i = 1; i < points.Count; i++)
        {
            Vector3 delta = points[i] - points[i - 1];
            int steps = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z) / spacing));
            for (int j = 1; j <= steps; j++)
            {
                Vector3 target = Vector3.Lerp(points[i - 1], points[i], (float)j / steps);
                DtStatus moved = query.MoveAlongSurface(currentRef, current, target, filter,
                    out Vector3 next, visited, out int count, visited.Length);
                if (!moved.Succeeded() || moved.Has(DtStatus.DT_BUFFER_TOO_SMALL) || count == 0 ||
                    MathF.Abs(next.X - target.X) > 0.02f || MathF.Abs(next.Z - target.Z) > 0.02f)
                {
                    logger.LogDebug("Forever surface step clamped: from {From}, target {Target}, result {Next}, visited {Count}.",
                        NavmeshCoords.ToWow(current), NavmeshCoords.ToWow(target), NavmeshCoords.ToWow(next), count);
                    return false;
                }
                long nextRef = visited[count - 1];
                if (!query.GetPolyHeight(nextRef, next, out float height).Succeeded())
                {
                    if (!query.ClosestPointOnPoly(nextRef, next, out Vector3 onPoly, out _).Succeeded() ||
                        MathF.Abs(next.X - onPoly.X) > 0.004f || MathF.Abs(next.Z - onPoly.Z) > 0.004f)
                    {
                        logger.LogDebug("Forever surface height failed at {Point}.", NavmeshCoords.ToWow(next));
                        return false;
                    }
                    next = onPoly;
                    height = onPoly.Y;
                }
                next.Y = height;
                if (!VisitedPolygonsCoverSegment(current, next, visited[..count]))
                    return false;
                result.Add(next);
                current = next;
                currentRef = nextRef;
            }
        }
        return true;
    }

    private bool VisitedPolygonsCoverSegment(Vector3 from, Vector3 to, ReadOnlySpan<long> visited)
    {
        // At world coordinates up to 17k, float ULP is at most 0.001953125 yd.
        // A 0.01yd edge expansion bridges sub-centimeter gaps between adjacent
        // portal polygons while remaining far below one navmesh cell (0.267yd).
        // Clip in double precision against only the portal-connected polygons
        // visited by MoveAlongSurface. Their interval union must cover the
        // whole straight segment: sliding around a wall cannot pass this check.
        const double tolerance = 0.01;
        Span<(double Start, double End)> intervals = stackalloc (double, double)[512];
        int count = 0;
        foreach (long polyRef in visited)
        {
            if (!tiles.NavMesh.GetTileAndPolyByRef(polyRef, out DtMeshTile tile, out DtPoly poly).Succeeded())
                return false;
            float[] verts = tile.data.verts;
            double area = 0;
            int first = poly.verts[0] * 3;
            for (int i = 1; i + 1 < poly.vertCount; i++)
            {
                int b = poly.verts[i] * 3, c = poly.verts[i + 1] * 3;
                area += ((double)verts[b] - verts[first]) * ((double)verts[c + 2] - verts[first + 2]) -
                    ((double)verts[b + 2] - verts[first + 2]) * ((double)verts[c] - verts[first]);
            }
            if (area == 0) continue;
            double sign = Math.Sign(area), lower = 0, upper = 1;
            for (int i = 0; i < poly.vertCount && lower <= upper; i++)
            {
                int a = poly.verts[i] * 3, b = poly.verts[(i + 1) % poly.vertCount] * 3;
                double ex = (double)verts[b] - verts[a], ez = (double)verts[b + 2] - verts[a + 2];
                double n = sign * (ex * ((double)from.Z - verts[a + 2]) - ez * ((double)from.X - verts[a]));
                double d = sign * (ex * ((double)to.Z - from.Z) - ez * ((double)to.X - from.X));
                double threshold = -tolerance * Math.Sqrt(ex * ex + ez * ez);
                if (Math.Abs(d) < 1e-15)
                {
                    if (n < threshold) { lower = 1; upper = 0; }
                }
                else if (d > 0) lower = Math.Max(lower, (threshold - n) / d);
                else upper = Math.Min(upper, (threshold - n) / d);
            }
            if (lower <= upper) intervals[count++] = (lower, upper);
        }
        intervals[..count].Sort();
        double covered = 0;
        foreach ((double start, double end) in intervals[..count])
        {
            if (start > covered + 1e-9) return false;
            covered = Math.Max(covered, end);
            if (covered >= 1) return true;
        }
        return false;
    }

    private bool TryFollowDetourCorridor(long startRef, Vector3 start, Vector3 end,
        out List<Vector3> points, out List<long> pointRefs)
        => TryFollowDetourCorridor(startRef, start, end, false, out points, out pointRefs) ||
           TryFollowDetourCorridor(startRef, start, end, true, out points, out pointRefs);

    private bool TryFollowDetourCorridor(long startRef, Vector3 start, Vector3 end, bool exactPortals,
        out List<Vector3> points, out List<long> pointRefs)
    {
        points = [start];
        pointRefs = [startRef];
        Span<long> corridor = stackalloc long[MaxPolyPath];
        Span<long> visited = stackalloc long[512];
        if (!query.FindNearestPoly(end, new Vector3(0.1f, 0.5f, 0.1f), filter, out long endRef, out _, out _).Succeeded() ||
            endRef == 0 || !query.FindPath(startRef, endRef, start, end, filter, corridor, out int count, corridor.Length).Succeeded() ||
            count == 0 || corridor[count - 1] != endRef)
            return false;
        Vector3 current = start;
        int stalled = 0;
        // Use DotRecast's existing corridor helpers. Recompute the steer point
        // after every move, including tile-border corners and stair portals;
        // a fixed list of old funnel intersections can stop on the exited side.
        const float step = 0.5f;
        for (int iteration = 0; iteration < MaxPolyPath * 16 && count > 0; iteration++)
        {
            if (DtPathUtils.InRange(current, end, 0.01f, NavmeshEndpointResolver.VerticalExtentNear))
            {
                return Vector3.Distance(current, end) <= PathTargetReachedToleranceYards;
            }
            Vector3 steer;
            int flags;
            bool hasSteer;
            if (exactPortals)
                hasSteer = TryGetCorridorSteerTarget(current, end, corridor[..count], out steer, out flags);
            else
            {
                hasSteer = DtPathUtils.GetSteerTarget(query, current, end, 0.01f, corridor, count,
                    out var standardSteer, out flags, out _);
                steer = standardSteer;
            }
            if (!hasSteer ||
                (flags & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) != 0)
            {
                logger.LogDebug("Corridor steer failed: {Current} -> {End}, flags {Flags}, count {Count}, iteration {Iteration}", current, end, flags, count, iteration);
                return false;
            }
            Vector3 delta = (Vector3)steer - current;
            float distance = delta.Length();
            if (distance == 0) return false;
            // A steer point can be a narrow portal corner less than one step
            // away. Overshooting it cuts across the wall before the next
            // corridor update and makes a connected route appear unreachable.
            bool last = (flags & DtStraightPathFlags.DT_STRAIGHTPATH_END) != 0;
            float travel = exactPortals
                ? last ? MathF.Min(step, distance) : MathF.Min(step, MathF.Max(0, distance - 0.005f))
                : last && distance < step ? distance : step;
            Vector3 desired = current + delta * (travel / distance);
            DtStatus moved = query.MoveAlongSurface(corridor[0], current, desired, filter, out Vector3 next,
                visited, out int visitedCount, visited.Length);
            if (!moved.Succeeded() || moved.Has(DtStatus.DT_BUFFER_TOO_SMALL) || visitedCount == 0 ||
                !VisitedPolygonsCoverSegment(current, next, visited[..visitedCount]))
            {
                logger.LogDebug("Corridor movement failed: {From} -> {Next}, desired {Desired}, visited {Visited}, iteration {Iteration}", current, next, desired, visitedCount, iteration);
                return false;
            }
            count = DtPathUtils.MergeCorridorStartMoved(corridor, count, corridor.Length, visited, visitedCount);
            count = DtPathUtils.FixupShortcuts(corridor, count, query);
            if (!query.ClosestPointOnPoly(corridor[0], next, out Vector3 surface, out _).Succeeded() ||
                MathF.Abs(next.X - surface.X) > 0.004f || MathF.Abs(next.Z - surface.Z) > 0.004f ||
                !VisitedPolygonsCoverSegment(current, surface, visited[..visitedCount]))
            {
                logger.LogDebug("Corridor projection failed: {From} -> {Next} -> {Surface}, visited {Visited}, iteration {Iteration}", current, next, surface, visitedCount, iteration);
                return false;
            }
            if (Vector3.DistanceSquared(current, surface) < 1e-8f)
            {
                if (++stalled >= 8)
                {
                    logger.LogDebug("Corridor stalled: {Current} -> {Steer}, desired {Desired}, count {Count}, iteration {Iteration}", current, steer, desired, count, iteration);
                    return false;
                }
            }
            else stalled = 0;
            current = surface;
            points.Add(current);
            pointRefs.Add(corridor[0]);
        }
        logger.LogDebug("Corridor iterations exhausted at {Current}, count {Count}", current, count);
        return false;
    }

    private bool TryGetCorridorSteerTarget(Vector3 current, Vector3 end, Span<long> corridor,
        out Vector3 steer, out int flags)
    {
        steer = default;
        flags = 0;
        Span<DtStraightPath> corners = stackalloc DtStraightPath[3];
        if (!query.FindStraightPath(current, end, corridor, corridor.Length, corners,
                out int count, corners.Length, 0).Succeeded())
            return false;
        for (int i = 0; i < count; i++)
        {
            Vector3 candidate = corners[i].pos;
            int next = corridor.IndexOf(corners[i].refs);
            if (next > 0)
                candidate = ClampToActualPortal(corridor[next - 1], corridor[next], candidate);
            int portalCount = next > 0 ? next : corridor.Length - 1;
            for (int portal = 1; portal <= portalCount; portal++)
            {
                Vector3 clamped = ClampToActualPortal(corridor[portal - 1], corridor[portal], candidate, current);
                if (clamped == candidate) continue;
                candidate = clamped;
                break;
            }
            if ((corners[i].flags & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) == 0 &&
                DtPathUtils.InRange(candidate, current, 0.01f, 1000f))
                continue;
            candidate.Y = current.Y;
            steer = candidate;
            flags = corners[i].flags;
            return true;
        }
        return false;
    }

    // Detour compresses external portal limits to bytes. On a long tile edge
    // the decoded interval can extend beyond the neighbour's actual polygon
    // (0.26yd in the recorded Desolace route). Funnel corners must be inside
    // the overlap of BOTH polygon edges, not just that quantized interval.
    private Vector3 ClampToActualPortal(long fromRef, long toRef, Vector3 corner, Vector3? origin = null)
    {
        if (!tiles.NavMesh.GetTileAndPolyByRef(fromRef, out DtMeshTile fromTile, out DtPoly from).Succeeded() ||
            !tiles.NavMesh.GetTileAndPolyByRef(toRef, out DtMeshTile toTile, out DtPoly to).Succeeded())
            return corner;
        for (int k = from.firstLink; k != DtDetour.DT_NULL_LINK; k = fromTile.links[k].next)
        {
            DtLink link = fromTile.links[k];
            if (link.refs != toRef || link.side == 0xff) continue;
            Vector3 a = Vertex(fromTile, from.verts[link.edge]);
            Vector3 b = Vertex(fromTile, from.verts[(link.edge + 1) % from.vertCount]);
            Vector3 edge = b - a;
            float lengthSq = edge.X * edge.X + edge.Z * edge.Z;
            if (lengthSq == 0) continue;
            for (int j = to.firstLink; j != DtDetour.DT_NULL_LINK; j = toTile.links[j].next)
            {
                DtLink back = toTile.links[j];
                if (back.refs != fromRef) continue;
                Vector3 c = Vertex(toTile, to.verts[back.edge]);
                Vector3 d = Vertex(toTile, to.verts[(back.edge + 1) % to.vertCount]);
                float Project(Vector3 v) => ((v.X - a.X) * edge.X + (v.Z - a.Z) * edge.Z) / lengthSq;
                float tc = Project(c), td = Project(d);
                float low = MathF.Max(0, MathF.Min(tc, td));
                float high = MathF.Min(1, MathF.Max(tc, td));
                if (low > high) continue;
                if (origin is Vector3 start)
                {
                    Vector3 direction = corner - start;
                    float denominator = direction.X * edge.Z - direction.Z * edge.X;
                    if (MathF.Abs(denominator) < 1e-8f) return corner;
                    float distance = ((a.X - start.X) * edge.Z - (a.Z - start.Z) * edge.X) / denominator;
                    if (distance < 0 || distance > 1) return corner;
                    float crossing = Project(start + direction * distance);
                    if (crossing >= low && crossing <= high) return corner;
                    float inset = MathF.Min(0.75f / MathF.Sqrt(lengthSq), (high - low) * 0.5f);
                    return Vector3.Lerp(a, b, Math.Clamp(crossing, low + inset, high - inset));
                }
                float cornerInset = MathF.Min(0.75f / MathF.Sqrt(lengthSq), (high - low) * 0.5f);
                float t = Math.Clamp(Project(corner), low + cornerInset, high - cornerInset);
                return Vector3.Lerp(a, b, t);
            }
        }
        return corner;

        static Vector3 Vertex(DtMeshTile tile, int index) =>
            new(tile.data.verts[index * 3], tile.data.verts[index * 3 + 1], tile.data.verts[index * 3 + 2]);
    }

    private void ApplyConnectedEdgeMargin(List<Vector3> points, List<long> pointRefs, float margin)
    {
        if (margin <= 0) return;
        for (int pass = 0; pass < EdgeMarginMaxIterations; pass++)
        for (int i = 1; i + 1 < points.Count; i++)
        {
            if (!TryPushFromEdge(pointRefs[i], points[i], margin, out Vector3 pushed, out long pushedRef))
                continue;
            if (!TryFollowConnectedSurface([points[i - 1], pushed, points[i + 1]], pointRefs[i - 1], out _))
                continue;
            points[i] = pushed;
            pointRefs[i] = pushedRef;
            LastStats.PushedPoints++;
        }
    }

    private void RelaxConnectedCorridor(List<Vector3> points, List<long> pointRefs, float margin)
    {
        // Independent wall pushes can introduce sub-yard zigzags. A keyboard
        // follower brakes for those wiggles even on otherwise gentle terrain.
        // Relax locally, accepting only connected chords and preserving wall
        // clearance; a global spline would cut the same corner again.
        Span<long> visited = stackalloc long[32];
        for (int pass = 0; pass < CorridorRelaxPasses; pass++)
        for (int j = 1; j + 1 < points.Count; j++)
        {
            int i = pass % 2 == 0 ? j : points.Count - 1 - j;
            Vector3 target = (points[i - 1] + 2 * points[i] + points[i + 1]) * 0.25f;
            if (Distance2D(target, points[i]) < 0.002f) continue;
            DtStatus moved = query.MoveAlongSurface(pointRefs[i], points[i], target, filter,
                out Vector3 candidate, visited, out int count, visited.Length);
            if (!moved.Succeeded() || moved.Has(DtStatus.DT_BUFFER_TOO_SMALL) || count == 0 ||
                MathF.Abs(candidate.X - target.X) > 0.004f || MathF.Abs(candidate.Z - target.Z) > 0.004f)
                continue;
            long candidateRef = visited[count - 1];
            if (!query.GetPolyHeight(candidateRef, candidate, out float height).Succeeded()) continue;
            candidate.Y = height;
            if (margin > 0 &&
                (!query.FindDistanceToWall(pointRefs[i], points[i], margin, filter, out float previousClearance, out _, out _).Succeeded() ||
                 !query.FindDistanceToWall(candidateRef, candidate, margin, filter, out float clearance, out _, out _).Succeeded() ||
                 clearance + 0.001f < previousClearance))
                continue;
            if (!TryFollowConnectedSurface([points[i - 1], candidate, points[i + 1]], pointRefs[i - 1], out _))
                continue;
            points[i] = candidate;
            pointRefs[i] = candidateRef;
        }
    }

    private Path? Fail(NavmeshPathFailureReason reason, NavmeshTileCoordinate start,
        NavmeshTileCoordinate end, NavmeshTileCoordinate? affected)
    {
        RecordFailure(reason, start, end, affected);
        return null;
    }

    private void RecordFailure(NavmeshPathFailureReason reason, NavmeshTileCoordinate start,
        NavmeshTileCoordinate end, NavmeshTileCoordinate? affected)
    {
        LastDiagnostic = new NavmeshPathDiagnostic(reason, start, end, affected);
        logger.LogWarning("Navmesh path query failed: {Reason}; start tile ({StartX},{StartZ}), end tile ({EndX},{EndZ}), affected tile ({AffectedX},{AffectedZ}).",
            reason, start.X, start.Z, end.X, end.Z,
            affected?.X, affected?.Z);
    }

    private NavmeshPathFailureReason ClassifyEndpointFailure(NavmeshTileCoordinate start,
        NavmeshTileCoordinate end)
    {
        NavmeshRuntimeTileStatus startStatus = tiles.GetTileStatus(start.X, start.Z);
        NavmeshRuntimeTileStatus endStatus = tiles.GetTileStatus(end.X, end.Z);
        if (startStatus == NavmeshRuntimeTileStatus.MissingOrInvalidNavmeshTile ||
            endStatus == NavmeshRuntimeTileStatus.MissingOrInvalidNavmeshTile)
            return NavmeshPathFailureReason.MissingOrInvalidNavmeshTile;
        if (startStatus == NavmeshRuntimeTileStatus.VerifiedEmptyNavmeshTile ||
            endStatus == NavmeshRuntimeTileStatus.VerifiedEmptyNavmeshTile)
            return NavmeshPathFailureReason.VerifiedEmptyNavmeshTile;
        if (startStatus == NavmeshRuntimeTileStatus.OutsideCertifiedCoverage ||
            endStatus == NavmeshRuntimeTileStatus.OutsideCertifiedCoverage)
            return NavmeshPathFailureReason.OutsideCertifiedCoverage;
        if (startStatus == NavmeshRuntimeTileStatus.DynamicBakeFailed ||
            endStatus == NavmeshRuntimeTileStatus.DynamicBakeFailed)
            return NavmeshPathFailureReason.DynamicBakeFailed;
        return NavmeshPathFailureReason.NoWalkableSurface;
    }

    private NavmeshTileCoordinate? FindAffectedEndpoint(NavmeshTileCoordinate start,
        NavmeshTileCoordinate end)
    {
        if (tiles.GetTileStatus(start.X, start.Z) == NavmeshRuntimeTileStatus.MissingOrInvalidNavmeshTile)
            return start;
        if (tiles.GetTileStatus(end.X, end.Z) == NavmeshRuntimeTileStatus.MissingOrInvalidNavmeshTile)
            return end;
        if (tiles.GetTileStatus(start.X, start.Z) == NavmeshRuntimeTileStatus.VerifiedEmptyNavmeshTile)
            return start;
        if (tiles.GetTileStatus(end.X, end.Z) == NavmeshRuntimeTileStatus.VerifiedEmptyNavmeshTile)
            return end;
        if (tiles.GetTileStatus(start.X, start.Z) == NavmeshRuntimeTileStatus.OutsideCertifiedCoverage)
            return start;
        if (tiles.GetTileStatus(end.X, end.Z) == NavmeshRuntimeTileStatus.OutsideCertifiedCoverage)
            return end;
        if (tiles.GetTileStatus(start.X, start.Z) == NavmeshRuntimeTileStatus.DynamicBakeFailed)
            return start;
        if (tiles.GetTileStatus(end.X, end.Z) == NavmeshRuntimeTileStatus.DynamicBakeFailed)
            return end;
        return null;
    }

    private static NavmeshTileCoordinate TileFor(Vector3 wow)
    {
        NavmeshCoords.GetTileIndex(wow.X, wow.Y, out int x, out int z);
        return new NavmeshTileCoordinate(x, z);
    }

    /// <summary>
    /// Height to draw a column pick towards: the surface the caller was last
    /// resolved onto, provided they could have walked from there. Null when the
    /// request carries its own height, or after a jump too large to be walking.
    /// </summary>
    private float? ContinuityHint(Vector3 wowFrom)
    {
        if (wowFrom.Z != 0f || !lastResolvedFrom.HasValue)
        {
            return null;
        }

        Vector3 last = lastResolvedFrom.Value;
        float dx = wowFrom.X - last.X;
        float dy = wowFrom.Y - last.Y;

        return (dx * dx) + (dy * dy) <= ContinuityRadiusYd * ContinuityRadiusYd
            ? last.Z
            : null;
    }

    private List<Vector3>? FindRcPath(long startRef, long endRef, ref Vector3 rcStart, ref Vector3 rcEnd,
        List<long> pointRefs, bool destinationHeightUnknown)
    {
        long[] polyBuffer = ArrayPool<long>.Shared.Rent(MaxPolyPath);
        DtStraightPath[] straightBuffer = ArrayPool<DtStraightPath>.Shared.Rent(MaxStraightPath);
        long budgetStart = Stopwatch.GetTimestamp();
        try
        {
            List<Vector3> points = [];

            int corridorRadius = StickyRadius(endRef, rcStart);
            LastStats.CorridorRadius = corridorRadius;
            bool retargeted = false;

            // A repeat of a search that just ran out of room: the tiles and the
            // geometry have not changed, so escalating again would spend
            // seconds re-deriving the same frontier.
            bool memoHit = StallRemembered(endRef, rcStart);

            // Widen-and-restart loop. A* over a partially loaded mesh can settle
            // on the poly closest to the goal inside the loaded band and have
            // nowhere better to go - typical where the real route must first
            // lead away from the target (city canal loops, canyon switchbacks).
            // Continuing from that frontier re-searches the same band and lands
            // on the same poly, so the only way out is a wider band.
            while (true)
            {
                bool stalled = FindRcPathLegs(startRef, endRef, rcStart, rcEnd,
                    points, pointRefs, polyBuffer, straightBuffer, budgetStart);

                if (!stalled)
                {
                    RememberRadius(corridorRadius, endRef, rcStart);
                    ForgetStall();
                    break;
                }

                // A destination that arrived without a trustworthy height can
                // sit on a roof or ledge stacked over the floor the caller
                // meant, and no amount of loaded tiles connects to it. Re-aim
                // at the nearest surface in the same column the start can
                // actually reach, before spending anything on a wider band.
                if ((runtimeCoverage is null || destinationHeightUnknown) && !retargeted &&
                    TryRetargetReachable(startRef, rcStart, ref rcEnd, ref endRef,
                        polyBuffer, straightBuffer))
                {
                    retargeted = true;
                    points.Clear();
                    pointRefs.Clear();
                    continue;
                }

                // The caller's own end of the guess is the wrong surface: either
                // nothing was reachable at all, or the stall gave up while
                // barely closer to the destination than the start was. A poly
                // network on the wrong floor produces exactly that - it happily
                // wanders hundreds of yards, just never towards the goal.
                if (runtimeCoverage is null && !retargeted && MadeNoHeadway(points, rcStart, rcEnd) &&
                    TryRetargetStart(endRef, rcEnd, ref rcStart, ref startRef, polyBuffer))
                {
                    retargeted = true;
                    points.Clear();
                    pointRefs.Clear();
                    continue;
                }

                // A strict-height failure and an unknown-height query can
                // initially resolve to the same roof. Probe the unknown
                // destination's reachable floors before reusing that failure.
                if (memoHit)
                {
                    LastStats.StallMemoHit = true;
                    break;
                }

                if (!corridorWidenEnabled || corridorRadius >= maxCorridorTileRadius)
                {
                    RememberStall(endRef, rcStart);
                    break;
                }

                // The band spans this far to either side of the straight line.
                // A route shorter than that is already fully enclosed by loaded
                // tiles, so a stall there is geometry, not residency.
                float bandHalfWidthYd = corridorRadius * NavmeshSettings.TileWorldSize;
                if (skipWidenOnShortRoutes &&
                    Vector3.Distance(rcStart, rcEnd) < bandHalfWidthYd)
                {
                    if (logger.IsEnabled(LogLevel.Debug))
                    {
                        logger.LogDebug(
                            "Navmesh: stalled inside a {Band}yd band on a {Len}yd route - not widening",
                            bandHalfWidthYd, Vector3.Distance(rcStart, rcEnd));
                    }
                    RememberStall(endRef, rcStart);
                    break;
                }


                corridorRadius = Math.Min(maxCorridorTileRadius, corridorRadius * CorridorWidenFactor);
                LastStats.CorridorRadius = corridorRadius;
                LastStats.Widenings++;

                TimeSpan remaining = NavmeshTileCache.CorridorWaitBudget
                    - Stopwatch.GetElapsedTime(budgetStart);

                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                tiles.Lock.ExitReadLock();
                try
                {
                    tiles.EnsureTilesForSegment(
                        NavmeshCoords.ToWow(rcStart), NavmeshCoords.ToWow(rcEnd),
                        remaining, corridorRadius);
                }
                finally
                {
                    tiles.Lock.EnterReadLock();
                }

                // Loading the wider band can evict the tiles the endpoints were
                // resolved against, leaving those refs pointing at freed polys.
                if (!query.IsValidPolyRef(startRef, filter) || !query.IsValidPolyRef(endRef, filter))
                {
                    break;
                }

                // The wider band can offer a better route from the very first
                // poly, so the stub found so far is discarded rather than
                // stitched onto - keeping the detour would bake the dead end
                // into the path.
                points.Clear();
                pointRefs.Clear();
            }

            return points.Count > 0 ? points : null;
        }
        finally
        {
            ArrayPool<long>.Shared.Return(polyBuffer);
            ArrayPool<DtStraightPath>.Shared.Return(straightBuffer);
        }
    }

    /// <summary>
    /// Re-aims a destination the search could not reach at another surface in
    /// the same column, nearest the start's own height first, and keeps the
    /// first one a full poly path connects to.
    ///
    /// The client exposes no height, so a destination derived from map
    /// coordinates is a guess: at Kharanos the guess lands on the cliff 66yd
    /// above the inn, which no route reaches. Which of the stacked surfaces the
    /// caller meant is not recoverable from geometry - the walkable one is the
    /// only answer that can be verified.
    /// </summary>
    /// <summary>
    /// Band half-width to open with. A widen that paid off leaves its tiles
    /// resident, so repeating it costs an ensure that finds everything already
    /// present - far cheaper than rediscovering the same stall from the default.
    /// </summary>
    private int StickyRadius(long endRef, Vector3 rcStart)
    {
        if (stickyStamp != 0 && stickyEndRef == endRef &&
            Stopwatch.GetElapsedTime(stickyStamp) < StallMemory &&
            Distance2D(stickyFrom, rcStart) < StallMemoRadiusYd)
        {
            return Math.Max(corridorTileRadius, stickyCorridorRadius);
        }

        return corridorTileRadius;
    }

    private void RememberRadius(int radius, long endRef, Vector3 rcStart)
    {
        stickyCorridorRadius = radius;
        stickyEndRef = endRef;
        stickyFrom = rcStart;
        stickyStamp = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Whether this destination already defeated a full escalation from about
    /// here, recently enough that nothing can have changed. Walking far enough
    /// invalidates it - the route that was out of reach may now be open.
    /// </summary>
    private bool StallRemembered(long endRef, Vector3 rcStart)
    {
        if (stalledStamp == 0 || stalledEndRef != endRef ||
            Stopwatch.GetElapsedTime(stalledStamp) >= StallMemory)
        {
            return false;
        }

        return Distance2D(stalledFrom, rcStart) < StallMemoRadiusYd;
    }

    private void RememberStall(long endRef, Vector3 rcStart)
    {
        stalledEndRef = endRef;
        stalledFrom = rcStart;
        stalledStamp = Stopwatch.GetTimestamp();
    }

    private void ForgetStall()
    {
        stalledStamp = 0;
    }

    /// <summary>
    /// Whether a stalled attempt got meaningfully closer to the destination.
    /// Distance is measured horizontally: a wrong-floor start is often directly
    /// under or over the right one, and counting that height as progress is
    /// exactly the mistake to avoid.
    /// </summary>
    private static bool MadeNoHeadway(List<Vector3> points, Vector3 rcStart, Vector3 rcEnd)
    {
        if (points.Count == 0)
        {
            return true;
        }

        float startGap = Distance2D(rcStart, rcEnd);
        float reachedGap = Distance2D(points[^1], rcEnd);

        return startGap - reachedGap < startGap * MinHeadwayFraction;
    }

    private static float Distance2D(in Vector3 a, in Vector3 b)
    {
        float dx = a.X - b.X;
        float dz = a.Z - b.Z;
        return MathF.Sqrt((dx * dx) + (dz * dz));
    }

    /// <summary>
    /// Mirror of <see cref="TryRetargetReachable"/> for the other end: the
    /// caller's own height is a guess too - the client exposes none - so a
    /// start that reaches nothing at all may simply be sitting on the wrong
    /// surface of its column. Only used when the search produced no path,
    /// where the alternative is returning nothing.
    /// </summary>
    private bool TryRetargetStart(long endRef, Vector3 rcEnd, ref Vector3 rcStart, ref long startRef,
        long[] polyBuffer)
    {
        // Ranked by closeness to the destination's height, not to the start's
        // own: the start height is the guess that just failed, and its column
        // neighbours are the rest of the same wrong structure. The other
        // endpoint is the only independent evidence about which floor was
        // meant - the mirror of what the destination retarget does.
        int found = resolver.CollectColumn(rcStart, rcEnd.Y, retargetCandidates);
        if (found <= 1)
        {
            return false;
        }

        Span<long> polys = polyBuffer.AsSpan(0, MaxPolyPath);
        int probes = 0;

        foreach ((long candidateRef, Vector3 candidatePos) in retargetCandidates)
        {
            if (candidateRef == startRef || candidateRef == 0)
            {
                continue;
            }

            if (++probes > MaxRetargetCandidates)
            {
                break;
            }

            DtStatus status = query.FindPath(candidateRef, endRef, candidatePos, rcEnd,
                filter, polys, out int polyCount, MaxPolyPath);

            if (!status.Succeeded() || polyCount == 0 ||
                status.IsPartial() || polys[polyCount - 1] != endRef)
            {
                continue;
            }

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    "Navmesh retarget: start moved {Drop}yd to a surface the destination connects to",
                    candidatePos.Y - rcStart.Y);
            }

            LastStats.RetargetDropYd = MathF.Abs(candidatePos.Y - rcStart.Y);
            LastStats.Retargeted = true;
            rcStart = candidatePos;
            startRef = candidateRef;
            return true;
        }

        return false;
    }

    private bool TryRetargetReachable(long startRef, Vector3 rcStart, ref Vector3 rcEnd, ref long endRef,
        long[] polyBuffer, DtStraightPath[] straightBuffer)
    {
        int found = resolver.CollectColumn(rcEnd, rcStart.Y, retargetCandidates);
        if (found <= 1)
        {
            return false;
        }

        Span<long> polys = polyBuffer.AsSpan(0, MaxPolyPath);
        int probes = 0;

        foreach ((long candidateRef, Vector3 candidatePos) in retargetCandidates)
        {
            if (candidateRef == endRef || candidateRef == 0)
            {
                continue;
            }

            if (++probes > MaxRetargetCandidates)
            {
                break;
            }

            DtStatus status = query.FindPath(startRef, candidateRef, rcStart, candidatePos,
                filter, polys, out int polyCount, MaxPolyPath);

            if (!status.Succeeded() || polyCount == 0 ||
                status.IsPartial() || polys[polyCount - 1] != candidateRef)
            {
                continue;
            }

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    "Navmesh retarget: destination moved {Drop}yd to a reachable surface at ({X},{Y},{Z})",
                    candidatePos.Y - rcEnd.Y, candidatePos.X, candidatePos.Y, candidatePos.Z);
            }

            LastStats.RetargetDropYd = MathF.Abs(candidatePos.Y - rcEnd.Y);
            LastStats.Retargeted = true;
            rcEnd = candidatePos;
            endRef = candidateRef;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Runs the corridor stitcher over the currently loaded tiles. Returns true
    /// when the search stalled - it reached a frontier poly it cannot improve on
    /// - which is the caller's cue to widen the loaded band and try again.
    /// </summary>
    private bool FindRcPathLegs(long startRef, long endRef, Vector3 rcStart, Vector3 rcEnd,
        List<Vector3> points, List<long> pointRefs,
        long[] polyBuffer, DtStraightPath[] straightBuffer, long budgetStart)
    {
        long curStartRef = startRef;
        Vector3 curStart = rcStart;

        for (int leg = 0; leg < MaxContinuations; leg++)
        {
            // The initial corridor ensure follows the straight from->to
            // line; the real poly route can curve off it. Each leg re-
            // ensures tiles along the remaining segment from the current
            // frontier, spending whatever is left of the corridor budget.
            if (leg > 0)
            {
                TimeSpan remaining = NavmeshTileCache.CorridorWaitBudget
                    - Stopwatch.GetElapsedTime(budgetStart);

                tiles.Lock.ExitReadLock();
                try
                {
                    tiles.EnsureTilesForSegment(
                        NavmeshCoords.ToWow(curStart), NavmeshCoords.ToWow(rcEnd), remaining,
                        LastStats.CorridorRadius);
                }
                finally
                {
                    tiles.Lock.EnterReadLock();
                }
            }

            Span<long> polys = polyBuffer.AsSpan(0, MaxPolyPath);

            DtStatus status = query.FindPath(curStartRef, endRef, curStart, rcEnd,
                filter, polys, out int polyCount, MaxPolyPath);

            LastStats.Legs = leg + 1;

            if (!status.Succeeded() || polyCount == 0)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(
                        "Navmesh leg {Leg}: FindPath failed - status partial={Partial} outOfNodes={OutOfNodes} polys={PolyCount}",
                        leg, status.IsPartial(), status.Has(DtStatus.DT_OUT_OF_NODES), polyCount);
                }

                return true; // nothing reachable here - a wider band may connect
            }

            LastStats.PolyPathLength += polyCount;

            // A partial poly path ends short of endRef - clamp the straight
            // path target onto the furthest reached poly, stitch, continue.
            Vector3 legEnd = rcEnd;
            bool partial = status.IsPartial() || polys[polyCount - 1] != endRef;
            if (partial &&
                query.ClosestPointOnPoly(polys[polyCount - 1], rcEnd, out Vector3 clamped, out _).Succeeded())
            {
                legEnd = clamped;
            }

            long furthest = polys[polyCount - 1];

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    "Navmesh leg {Leg}: polys={PolyCount} partial={Partial} outOfNodes={OutOfNodes} " +
                    "furthest={Furthest} legEnd=({X},{Y},{Z}) radius={Radius} resident={Resident}",
                    leg, polyCount, partial, status.Has(DtStatus.DT_OUT_OF_NODES), furthest,
                    legEnd.X, legEnd.Y, legEnd.Z, LastStats.CorridorRadius, tiles.ResidentTileCount);
            }

            // Frontier the search cannot improve on: every reachable poly in the
            // loaded band is further from the goal than the one it started this
            // leg on. Stitching again would re-derive the same answer.
            if (partial && furthest == curStartRef)
            {
                return true;
            }

            DtStatus spStatus = query.FindStraightPath(curStart, legEnd,
                polys.Slice(0, polyCount), polyCount,
                straightBuffer.AsSpan(0, MaxStraightPath), out int straightCount, MaxStraightPath, 0);

            if (!spStatus.Succeeded() || straightCount == 0)
            {
                return points.Count == 0;
            }

            int skip = points.Count > 0 ? 1 : 0; // dedupe stitch joint
            for (int i = skip; i < straightCount; i++)
            {
                points.Add(straightBuffer[i].pos);
                pointRefs.Add(straightBuffer[i].refs);
            }

            if (!partial)
            {
                return false; // reached the destination poly
            }

            curStartRef = furthest;
            curStart = legEnd;
        }

        // Continuation budget spent while still short of the destination.
        return true;
    }

    /// <summary>
    /// Displaces each interior waypoint to a random walkable point within
    /// <paramref name="radius"/> of it, so repeated trips over the same route
    /// do not retrace an identical line.
    ///
    /// Detour picks the replacement itself, weighted by polygon area and passed
    /// through the same query filter, so a jittered point is always still on
    /// walkable mesh - unlike a blind offset, which could land inside geometry.
    /// The Within variant is required: FindRandomPointAroundCircle only uses the
    /// radius to limit which polygons are visited and then samples anywhere in
    /// the chosen polygon - on large merged outdoor polys a "0.5yd" jitter could
    /// throw a waypoint tens of yards, turning the route into a zig-zag spiral.
    /// Endpoints are left alone: they come from the resolver and the caller
    /// expects to arrive at them.
    ///
    /// Runs before the Catmull-Rom pass, so the spline curves through the
    /// displaced points and the result reads as wander rather than zig-zag.
    /// </summary>
    private void ApplyJitter(List<Vector3> rcPoints, List<long> pointRefs, float radius, int? seed)
    {
        IRcRand rand = new RcRand(seed.HasValue ? new Random(seed.Value) : new Random());

        int count = Math.Min(rcPoints.Count, pointRefs.Count);

        for (int i = 1; i < count - 1; i++)
        {
            if (pointRefs[i] == 0)
            {
                continue;
            }

            DtStatus status = query.FindRandomPointWithinCircle(pointRefs[i], rcPoints[i],
                radius, filter, rand, out long randomRef, out Vector3 randomPt);

            if (status.Succeeded() && randomRef != 0)
            {
                rcPoints[i] = randomPt;
                pointRefs[i] = randomRef;
            }
        }
    }

    /// <summary>
    /// CPOP validation: re-projects smoothed interior points onto the mesh so
    /// the spline cannot cut through walls or float off the surface. Endpoints
    /// are excluded - they come straight from the resolver (already on-poly)
    /// and re-projection can drift them past the consumer's arrival radius.
    ///
    /// A point the snap displaced horizontally was off-mesh - a spline bow
    /// that cut a corner - and the snap parks it exactly on the boundary
    /// edge, recreating the cliff hug the corner push removed. Those points
    /// (and only those; on-mesh points get pure vertical detail-height
    /// correction) get the margin re-applied.
    /// </summary>
    private void ValidateOnMesh(List<Vector3> rcPoints, float margin)
    {
        for (int i = 1; i < rcPoints.Count - 1; i++)
        {
            DtStatus status = query.FindNearestPoly(rcPoints[i], ValidateExtents, filter,
                out long refs, out Vector3 nearest, out _);

            if (!status.Succeeded() || refs == 0)
            {
                continue;
            }

            float dx = nearest.X - rcPoints[i].X;
            float dz = nearest.Z - rcPoints[i].Z;
            rcPoints[i] = nearest;

            if (margin > 0f && (dx * dx) + (dz * dz) > SnapEpsilon * SnapEpsilon &&
                TryPushFromEdge(refs, nearest, margin, out Vector3 pushed, out _))
            {
                rcPoints[i] = pushed;
                LastStats.PushedPoints++;
            }
        }
    }

    /// <summary>
    /// Pushes interior funnel corners away from boundary walls. The funnel
    /// algorithm lands corners exactly on (eroded) boundary polygon vertices,
    /// so on a cliff lip the path runs along the drop - a small deviation from
    /// the spline sends the follower over the edge. Endpoints never move
    /// (arrival semantics, resolver-owned). Up to two passes per corner: at a
    /// convex boundary corner the first push clears one edge, the second
    /// clears the other, converging toward the diagonal.
    /// </summary>
    private void ApplyEdgeMargin(List<Vector3> rcPoints, List<long> pointRefs, float margin)
    {
        int count = Math.Min(rcPoints.Count, pointRefs.Count);

        for (int i = 1; i < count - 1; i++)
        {
            if (pointRefs[i] == 0)
            {
                continue;
            }

            Vector3 p = rcPoints[i];
            long r = pointRefs[i];
            bool moved = false;

            for (int iter = 0; iter < EdgeMarginMaxIterations; iter++)
            {
                if (!TryPushFromEdge(r, p, margin, out Vector3 pushed, out long pushedRef))
                {
                    break;
                }

                p = pushed;
                r = pushedRef;
                moved = true;
            }

            if (moved)
            {
                rcPoints[i] = p;
                pointRefs[i] = r;
                LastStats.PushedPoints++;
            }
        }
    }

    /// <summary>
    /// Pushes a point inward when a boundary wall sits closer than
    /// <paramref name="margin"/> - but only when doing so genuinely improves
    /// its clearance. One-sided by construction: a cliff edge (wall on one
    /// side) gets the full margin, a corridor is at most centered between its
    /// walls, and a tight doorway whose point is already near the centerline
    /// is left unchanged - the push must beat the current clearance by a
    /// minimum gain or it is discarded.
    /// </summary>
    private bool TryPushFromEdge(long startRef, in Vector3 point, float margin,
        out Vector3 pushed, out long pushedRef)
    {
        pushed = point;
        pushedRef = startRef;

        // No wall within the radius reports hitDist == maxRadius, so one
        // branch covers both "clear" and "nothing found".
        DtStatus status = query.FindDistanceToWall(startRef, point, margin, filter,
            out float d0, out _, out Vector3 normal);

        if (!status.Succeeded() || d0 >= margin - MarginEpsilon)
        {
            return false;
        }

        // Degenerate zero-length wall edge normalizes to NaN.
        if (!float.IsFinite(normal.X) || !float.IsFinite(normal.Z) ||
            normal.LengthSquared() < MinValidNormalLengthSq)
        {
            return false;
        }

        float minGain = MathF.Max(SnapEpsilon, MinEdgePushGainFraction * margin);

        // Full push along the wall normal. The normal's sign follows polygon
        // winding; when the first direction makes no on-mesh progress (snap
        // clamps the candidate straight back), retry the opposite direction
        // so the pass is winding-proof.
        Vector3 s1 = default;
        long ref1 = 0;
        float pushEff = 0f;

        for (int attempt = 0; ; attempt++)
        {
            Vector3 candidate = point + (normal * (margin - d0));

            if (TrySnap(candidate, out ref1, out s1))
            {
                pushEff = ((s1.X - point.X) * normal.X) + ((s1.Z - point.Z) * normal.Z);
                if (pushEff >= SnapEpsilon)
                {
                    break;
                }
            }

            if (attempt == 1)
            {
                return false; // both directions blocked outright
            }

            normal = -normal;
        }

        status = query.FindDistanceToWall(ref1, s1, margin, filter,
            out float d1, out _, out _);

        if (!status.Succeeded())
        {
            return false;
        }

        if (d1 >= margin - MarginEpsilon)
        {
            // One-sided case (cliff edge): the push fully cleared the wall.
            pushed = s1;
            pushedRef = ref1;
            return true;
        }

        // The candidate is still wall-constrained: a second wall lies along
        // the push axis. point sits d0 from wall A; s1 sits (d0 + pushEff)
        // from A and d1 from the nearest wall B, so the axis corridor width
        // is ~ d0 + pushEff + d1 and its center is (pushEff + d1 - d0) / 2
        // beyond the original point.
        Vector3 best = point;
        long bestRef = startRef;
        float bestClear = d0;

        if (d1 > bestClear)
        {
            best = s1;
            bestRef = ref1;
            bestClear = d1;
        }

        float pushMid = (pushEff + d1 - d0) * 0.5f;
        if (pushMid > SnapEpsilon &&
            TrySnap(point + (normal * pushMid), out long ref2, out Vector3 s2) &&
            query.FindDistanceToWall(ref2, s2, margin, filter,
                out float d2, out _, out _).Succeeded() &&
            d2 > bestClear)
        {
            best = s2;
            bestRef = ref2;
            bestClear = d2;
        }

        if (bestClear > d0 + minGain)
        {
            // Corridor: at most centered between the two walls.
            pushed = best;
            pushedRef = bestRef;
            return true;
        }

        return false; // tight doorway / already centered: leave unchanged
    }

    /// <summary>
    /// Re-seats a pushed candidate on the mesh. The vertical guard rejects a
    /// snap that landed on a different floor near multi-level geometry.
    /// </summary>
    private bool TrySnap(in Vector3 candidate, out long snappedRef, out Vector3 snapped)
    {
        DtStatus status = query.FindNearestPoly(candidate, ValidateExtents, filter,
            out snappedRef, out snapped, out _);

        return status.Succeeded() && snappedRef != 0 &&
            MathF.Abs(snapped.Y - candidate.Y) <= MaxSnapVerticalDrift;
    }
}
