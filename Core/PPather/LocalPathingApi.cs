using Microsoft.Extensions.Logging;

using PPather;
using PPather.Data;
using PPather.Graph;

using SharedLib;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading.Tasks;

#pragma warning disable 162

namespace Core;

public sealed class LocalPathingApi : IPPather
{
    public bool PathsAreSmoothed => service.Engine == PathingEngine.Navmesh;

    private const bool debug = false;

    private const SearchStrategy searchStrategy = SearchStrategy.A_Star_With_Model_Avoidance;

    private readonly ILogger<LocalPathingApi> logger;

    private readonly PPatherService service;

    /// <summary>
    /// Serializes local callers while converting endpoints and executing a query.
    /// </summary>
    private readonly System.Threading.Lock searchLock = new();

    private DateTime lastSave;

    public LocalPathingApi(ILogger<LocalPathingApi> logger,
        PPatherService service)
    {
        this.logger = logger;
        this.service = service;
    }

    public ValueTask DrawLines(List<LineArgs> lineArgs)
    {
        return ValueTask.CompletedTask;
    }

    public ValueTask DrawSphere(SphereArgs args)
    {
        return ValueTask.CompletedTask;
    }

    public Vector3[] FindMapRoute(int uiMap, Vector3 mapFrom, Vector3 mapTo)
    {
        long timestamp = Stopwatch.GetTimestamp();

        Path path;
        float searchFromMapId;

        // Capture the map from our endpoint, not the singleton's latest search:
        // an independent API caller may complete another query before we return.
        lock (searchLock)
        {
            Vector4 from = service.ToWorld(uiMap, mapFrom.X, mapFrom.Y, mapFrom.Z);
            Vector4 to = service.ToWorld(uiMap, mapTo.X, mapTo.Y, mapTo.Z);
            if (PathsAreSmoothed)
            {
                from.Z = mapFrom.Z;
                to.Z = mapTo.Z;
            }
            path = service.DoSearchAtLocations(from, to, searchStrategy,
                destinationHeightInferred: mapTo.Z == 0);
            searchFromMapId = from.W;
        }

        if (path == null)
        {
            if (debug)
                logger.LogWarning("Failed to find a path from {MapFrom} to {MapTo} took {ElapsedMs} ms.", mapFrom, mapTo, Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds);

            return Array.Empty<Vector3>();
        }

        if (debug && logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Finding route from {MapFrom} map {UiMap} to {MapTo} took {ElapsedMs} ms.", mapFrom, uiMap, mapTo, Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds);

        if ((DateTime.UtcNow - lastSave).TotalMinutes >= 1)
        {
            service.Save();
            lastSave = DateTime.UtcNow;
        }

        for (int i = 0; i < path.locations.Count; i++)
        {
            path.locations[i] = service.ToLocal(path.locations[i], (int)searchFromMapId, uiMap);
        }
        return path.locations.ToArray();
    }

    public Vector3[] FindWorldRoute(int uiMap, bool startIndoors, Vector3 worldFrom, Vector3 worldTo) =>
        FindWorldRouteCore(uiMap, startIndoors, worldFrom, worldTo, allowInferredStartRecovery: false);

    public Vector3[] FindPlayerRoute(int uiMap, bool startIndoors, Vector3 worldFrom, Vector3 worldTo) =>
        FindWorldRouteCore(uiMap, startIndoors, worldFrom, worldTo, allowInferredStartRecovery: true);

    private Vector3[] FindWorldRouteCore(int uiMap, bool startIndoors, Vector3 worldFrom, Vector3 worldTo,
        bool allowInferredStartRecovery)
    {
        long timestamp = Stopwatch.GetTimestamp();

        Path path;

        // Execute atomically and carry indoor/unknown-height hints through to
        // the resolver rather than promoting a sampled height to an explicit Z.
        lock (searchLock)
        {
            Vector4 from = service.ToWorldZ(uiMap, worldFrom.X, worldFrom.Y, worldFrom.Z, startIndoors);
            Vector4 to = service.ToWorldZ(uiMap, worldTo.X, worldTo.Y, worldTo.Z);
            if (PathsAreSmoothed)
            {
                from.Z = worldFrom.Z;
                to.Z = worldTo.Z;
            }
            path = service.DoSearchAtLocations(from, to, searchStrategy,
                startIndoors: startIndoors, overrideStartIndoors: true,
                destinationHeightInferred: worldTo.Z == 0,
                allowInferredStartRecovery: allowInferredStartRecovery);
        }

        if (path == null)
        {
            if (debug)
                logger.LogWarning("Failed to find a path from {WorldFrom} to {WorldTo} took {ElapsedMs} ms.", worldFrom, worldTo, Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds);

            return Array.Empty<Vector3>();
        }

        if (debug && logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Finding route from {WorldFrom} map {UiMap} to {WorldTo} took {ElapsedMs} ms.", worldFrom, uiMap, worldTo, Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds);

        if ((DateTime.UtcNow - lastSave).TotalMinutes >= 1)
        {
            service.Save();
            lastSave = DateTime.UtcNow;
        }

        return path.locations.ToArray();
    }
}
