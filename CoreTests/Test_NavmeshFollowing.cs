using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PPather;
using PPather.Navmesh;
using SharedLib;

namespace CoreTests;

// Offline integration regression over the user's installed, certified cache.
// No screen capture, game input, geometry extraction, or tile baking.
internal static class Test_NavmeshFollowing
{
    public static void Run(ILogger logger, ILoggerFactory loggerFactory, string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("navmesh-follow <route-fixture.json>");
        Fixture fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(args[0]))
            ?? throw new InvalidDataException("The route fixture is empty.");
        DataConfig data = new()
        {
            Root = Path.GetFullPath(fixture.DataRoot), Exp = "forever",
            ClientProduct = fixture.Product, ClientBuild = fixture.Build,
        };
        WorldMapAreaDB maps = new(data);
        using PPatherService service = new(loggerFactory.CreateLogger<PPatherService>(), data, maps, Options.Create(new NavmeshBakeOptions()),
            Options.Create(new NavmeshQueryOptions { ForeverCacheBuildOverrides = new() { [fixture.Continent] = fixture.Build } }));
        NavmeshPathfinder mesh = service.GetQueryNavmeshForMap(fixture.MapId)
            ?? throw new InvalidDataException(service.DescribeMissingQueryNavmesh(fixture.MapId));
        Vector3 Point(float[] xyz) => xyz.Length == 3 && xyz.All(float.IsFinite)
            ? new(xyz[0], xyz[1], xyz[2]) : throw new InvalidDataException("A route endpoint needs finite world XYZ.");
        NavmeshPathQueryResult result = mesh.FindPathWithResult(Point(fixture.From), Point(fixture.To), false);
        if (result.Path is null || result.Diagnostic is not null || result.Stats.EndGapYd > 0.5f ||
            MathF.Abs(result.Path.GetLast.Z - fixture.ExpectedDestinationZ) > 1f)
            throw new InvalidOperationException($"The recorded route did not reach its intended surface: {result.Diagnostic?.Reason}.");
        if (fixture.ExpectCorridorFallback && !result.Stats.CorridorFallback)
            throw new InvalidOperationException("The recorded route no longer exercises the corridor fallback.");
        if (ForeverRegionRuntimeRegression.CountBlockedSegments(mesh, result.Path.locations) != 0)
            throw new InvalidOperationException("The generated route contains a segment outside its connected surface.");
        if (SplineSim.SplineSim.RunPath(logger, result.Path.locations.ToArray()) +
            SplineSim.SplineSim.RunOnMesh(logger, result.Path.locations.ToArray(), mesh) != 0)
            throw new InvalidOperationException("The recorded route is not trackable under the simulated feedback and mesh constraints.");
        if (fixture.OffMeshStart is { } offMeshStart)
        {
            NavmeshPathQueryResult rejected = mesh.FindPathWithResult(Point(offMeshStart), new(-410.63013f, 1155.6799f, 0), false);
            if (rejected.Path is not null || rejected.Diagnostic?.Reason != NavmeshPathFailureReason.NoWalkableSurface)
                throw new InvalidOperationException("The displaced Desolace start must not become an unsafe connector across missing surface.");
        }
        Console.WriteLine($"Navmesh following: PASS; {result.Path.locations.Count} points; corridor fallback={result.Stats.CorridorFallback}; smoothing={result.Stats.SmoothMs:F1}ms.");
    }

    private sealed record Fixture(string DataRoot, string Product, int Build, string Continent, int MapId,
        float[] From, float[] To, float ExpectedDestinationZ, bool ExpectCorridorFallback, float[]? OffMeshStart = null);
}
