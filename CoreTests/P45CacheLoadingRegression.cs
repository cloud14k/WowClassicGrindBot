using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

using DotRecast.Core;
using DotRecast.Detour.Io;
using PPather.Navmesh;

namespace CoreTests;

internal static partial class P45GeometryRegression
{
    public static void RunCacheLoading(string[] args)
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("WOW_TEST_OUTPUT_ROOT")
            ?? Path.Combine(Environment.CurrentDirectory, "tmp"), $"navmesh-loading-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        RunOnDemandCacheRegression(root);
        RunExplicitRegionRegression(root);
        Console.WriteLine("On-demand navmesh index/load regressions passed.");

        // Optional read-only measurement against installed caches, also useful
        // on slower deployment machines. Does not rewrite any cache assets.
        foreach (string cache in args.Where(Directory.Exists))
        {
            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(cache, "manifest.json")));
            JsonElement record = manifest.RootElement;
            string product = record.GetProperty("client_product").GetString()!;
            int build = record.GetProperty("client_build").GetInt32();
            string settings = record.GetProperty("settings_hash").GetString()!;
            int mapId = record.GetProperty("map_id").GetInt32();
            string continent = record.GetProperty("continent").GetString()!;
            long started = Stopwatch.GetTimestamp();
            ForeverNavmeshRuntimeCoverage index = ForeverNavmeshCacheManifest.ReadCoverageIndexForRuntime(
                cache, product, build, settings, mapId, continent);
            double indexMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            started = Stopwatch.GetTimestamp();
            ForeverNavmeshRuntimeCoverage full = ForeverNavmeshCacheManifest.ReadCoverageForRuntime(
                cache, product, build, settings, mapId, continent);
            double fullMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (!index.ExpectedTiles.ToHashSet().SetEquals(full.ExpectedTiles) ||
                !index.BakedTiles.ToHashSet().SetEquals(full.BakedTiles) ||
                !index.EmptyTiles.ToHashSet().SetEquals(full.EmptyTiles))
                throw new InvalidOperationException("Indexed and fully verified cache coverage differ.");
            Console.WriteLine($"{Path.GetFullPath(cache)}: index={indexMs:F0} ms; full={fullMs:F0} ms; baked={index.BakedTiles.Count}; empty={index.EmptyTiles.Count}");
        }
    }

    private static void RunOnDemandCacheRegression(string root)
    {
        string cache = Path.Combine(root, "on-demand-cache");
        WriteCache(cache, "wow_cn_beta", 70094, 0, "on-demand-test", "continent", true, true, "Azeroth");
        string tilePath = Path.Combine(cache, "tile_1_2.dnm");
        byte[] originalTile = File.ReadAllBytes(tilePath);
        ForeverNavmeshRuntimeCoverage ReadIndex() => ForeverNavmeshCacheManifest.ReadCoverageIndexForRuntime(
            cache, "wow_cn_beta", 70094, "on-demand-test", 0, "Azeroth");
        ForeverNavmeshRuntimeCoverage index;
        using (FileStream lockedTile = new(tilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            index = ReadIndex(); // Index preparation must not open any DNM.

        void AssertTileState(ForeverNavmeshRuntimeCoverage coverage, NavmeshRuntimeTileStatus expected)
        {
            using NavmeshPathfinder nav = CreateDiagnosticPathfinder(cache, coverage);
            if (nav.Tiles.ResidentTileCount != 0)
                throw new InvalidOperationException("Index preparation eagerly loaded DNM tiles.");
            Vector3 point = TileWorldPoint(1, 2);
            nav.Tiles.EnsureTilesForSegment(point, point);
            if (nav.Tiles.GetTileStatus(1, 2) != expected ||
                expected != NavmeshRuntimeTileStatus.Loaded && nav.Tiles.ResidentTileCount != 0)
                throw new InvalidOperationException($"On-demand tile admission returned {nav.Tiles.GetTileStatus(1, 2)} instead of {expected}.");
        }
        AssertTileState(index, NavmeshRuntimeTileStatus.Loaded);
        File.WriteAllBytes(tilePath, [.. originalTile, 0x01]);
        AssertTileState(ReadIndex(), NavmeshRuntimeTileStatus.MissingOrInvalidNavmeshTile);
        ExpectFailure(() => ForeverNavmeshCacheManifest.ValidateForRuntime(cache,
            "wow_cn_beta", 70094, "on-demand-test", 0, "Azeroth"),
            "Full verification stopped checking corrupt DNM tiles.");
        File.Delete(tilePath);
        AssertTileState(ReadIndex(), NavmeshRuntimeTileStatus.MissingOrInvalidNavmeshTile);

        // A matching hash must still fail if the serialized coordinate header is wrong.
        using (BinaryWriter writer = new(File.Create(tilePath)))
            new DtMeshDataWriter().Write(writer, CreateGroundTileData(3, 4), RcByteOrder.LITTLE_ENDIAN, false);
        string manifestPath = Path.Combine(cache, "manifest.json");
        string originalManifest = File.ReadAllText(manifestPath);
        JsonObject changed = JsonNode.Parse(originalManifest)!.AsObject();
        changed["tiles"]![0]!["sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(tilePath)));
        File.WriteAllText(manifestPath, changed.ToJsonString());
        AssertTileState(ReadIndex(), NavmeshRuntimeTileStatus.MissingOrInvalidNavmeshTile);
        File.WriteAllText(manifestPath, originalManifest);
        File.WriteAllBytes(tilePath, originalTile);
        ExpectFailure(() => ForeverNavmeshCacheManifest.ReadCoverageIndexForRuntime(cache,
            "wow_cn_beta", 70095, "on-demand-test", 0, "Azeroth"), "Index accepted a mismatched build.");
        string proof = ReadCoverageProofPath(cache);
        File.AppendAllText(proof, " ");
        ExpectFailure(() => ReadIndex(), "Index accepted corrupt WDT coverage evidence.");
    }
}
