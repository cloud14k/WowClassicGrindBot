#nullable enable
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using DotRecast.Core;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using DotRecast.Recast;
using ForeverGeometryTool;
using PPather.Navmesh;
using SharedLib;

namespace ForeverGeometryTool;

public sealed record ForeverGeometryBatchRequest(
    int MapId,
    int AdtMinX,
    int AdtMinY,
    int AdtMaxX,
    int AdtMaxY,
    string InputDirectory,
    string OutputDirectory,
    string DnmOutputDirectory,
    string Continent,
    IReadOnlyCollection<(int X, int Z)>? TargetTiles = null,
    float AgentRadius = 0.5f,
    float AgentMaxClimb = 1.6f,
    float WalkableSlope = 48f,
    float PaddingYards = TileGeometryExtractor.PaddingYd,
    float? MinWorldZ = null,
    bool Resume = false,
    IReadOnlyCollection<AdtCoordinate>? AdtList = null,
    int Workers = 1);

public sealed record ForeverGeometryBatchResult(string StateFile, int SourceCount, int TileCount,
    int ReusedSourceCount, int ReusedTileCount, int FailedTaskCount, long ElapsedMilliseconds,
    long PeakSampledWorkingSetBytes, long OutputFileCount, long DiskBytes, DnmSetVerification Verification);

public sealed record ForeverGeometryPublicationResult(string StateFile, string ManifestFile,
    string WdtTileListSha256, int SourceCount, int TileCount);

/// <summary>
/// Resumable explicit-range processor for pre-extracted rawgeo inputs. It never
/// opens a CASC client, never discovers WDT contents, and always emits a
/// selected-scope non-publishable manifest. Geometry is aggregated and baked
/// one target Detour tile at a time from only that tile's contributing ADTs.
/// </summary>
public static class ForeverGeometryBatchRunner
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> LastStateSaveUtc = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> StateSaveLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan StateCheckpointInterval = TimeSpan.FromSeconds(15);

    public const string StateFormat = "wow-forever-geometry-batch-v1";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static ForeverGeometryBatchResult Run(ForeverGeometryBatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);
        string inputRoot = Path.GetFullPath(request.InputDirectory);
        string outputRoot = Path.GetFullPath(request.OutputDirectory);
        string dnmRoot = Path.GetFullPath(request.DnmOutputDirectory);
        EnsureDisjointDirectories(inputRoot, outputRoot, dnmRoot);
        string statePath = Path.Combine(outputRoot, "batch-state.json");
        AdtCoordinate[] expectedAdts = EnumerateAdts(request);
        string signature = ComputeRequestSignature(request, inputRoot, dnmRoot, expectedAdts);
        Stopwatch totalTimer = Stopwatch.StartNew();
        Directory.CreateDirectory(outputRoot);
        Directory.CreateDirectory(dnmRoot);

        BatchState state;
        if (File.Exists(statePath))
        {
            if (!request.Resume)
            {
                throw new IOException($"Batch state already exists; pass --resume to continue it: {statePath}");
            }

            state = JsonSerializer.Deserialize<BatchState>(File.ReadAllText(statePath), JsonOptions)
                ?? throw new InvalidDataException($"Batch state is empty or malformed: {statePath}");
            if (state.Format != StateFormat)
            {
                throw new InvalidDataException($"Unsupported batch state format in {statePath}.");
            }

            if (!string.Equals(state.RequestSignature, signature, StringComparison.Ordinal))
            {
                RemoveOwnedOutputs(state, outputRoot, dnmRoot);
                state = CreateState(request, inputRoot, outputRoot, dnmRoot, signature, expectedAdts);
                EnsureOnlyOwnedDnmFiles(state, dnmRoot);
            }
            else
            {
                EnsureOnlyOwnedDnmFiles(state, dnmRoot);
            }
        }
        else
        {
            if (Directory.EnumerateFileSystemEntries(outputRoot).Any() || Directory.EnumerateFileSystemEntries(dnmRoot).Any())
            {
                throw new IOException("A new batch requires empty state/output and DNM directories. Use --resume only with a matching batch-state.json.");
            }

            state = CreateState(request, inputRoot, outputRoot, dnmRoot, signature, expectedAdts);
        }

        state.Status = "running";
        state.UpdatedUtc = DateTimeOffset.UtcNow;
        SaveState(statePath, state);

        int reusedSources = 0;
        long peakWorkingSet = ReadWorkingSet();
        foreach (AdtCoordinate adt in expectedAdts)
        {
            BatchSourceTask task = state.SourceTasks.Single(item => item.AdtX == adt.X && item.AdtY == adt.Y);
            string inputPath;
            string sha;
            try
            {
                inputPath = ResolveInputPath(inputRoot, request.MapId, adt);
                sha = HashFile(inputPath);
            }
            catch (Exception ex)
            {
                task.Status = "failed";
                task.FailureReason = ex.Message;
                task.UpdatedUtc = DateTimeOffset.UtcNow;
                SaveState(statePath, state);
                continue;
            }
            if (task.Status == "succeeded" && task.InputSha256 == sha &&
                string.Equals(task.InputPath, inputPath, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(task.ClientProduct) && task.ClientBuild > 0 && task.Counts is not null &&
                task.IndependentlyExpectedTiles.Length > 0)
            {
                task.Status = "succeeded";
                reusedSources++;
                continue;
            }

            task.Status = task.AttemptCount > 0 ? "retry" : "pending";
            task.AttemptCount++;
            task.InputPath = inputPath;
            task.InputSha256 = sha;
            task.ConfigHash = "";
            task.FailureReason = null;
            task.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveState(statePath, state);
            task.Status = "running";
            SaveState(statePath, state);
            Stopwatch timer = Stopwatch.StartNew();
            try
            {
                RawGeometryTileExportResult exportResult = RawGeometryTileExporter.ExportWithIndependentCoverage(inputPath,
                    new GeometryExportRequest(request.MapId, adt.X, adt.Y, request.AgentRadius,
                        request.AgentMaxClimb, request.PaddingYards, request.MinWorldZ));
                IReadOnlyList<ForeverGeometryTile> exported = exportResult.Tiles;
                ForeverGeometryTile first = exported[0];
                if (state.ClientProduct is not null &&
                    (!state.ClientProduct.Equals(first.ClientProduct, StringComparison.OrdinalIgnoreCase) || state.ClientBuild != first.ClientBuild))
                {
                    throw new InvalidDataException(
                        $"Mixed CASC identities in the batch: expected {state.ClientProduct} Build {state.ClientBuild}, received {first.ClientProduct} Build {first.ClientBuild} at ADT ({adt.X},{adt.Y}).");
                }

                ForeverNavmeshBakeProfile profile = ForeverNavmeshBakeProfile.Create(request.Continent,
                    first.ClientProduct, first.ClientBuild, CreateOptions(request), request.PaddingYards);
                state.ClientProduct = first.ClientProduct;
                state.ClientBuild = first.ClientBuild;
                state.SettingsHash = profile.SettingsHash;
                task.ClientProduct = first.ClientProduct;
                task.ClientBuild = first.ClientBuild;
                task.ConfigHash = profile.SettingsHash;
                task.Counts = first.SourceCounts;
                task.ContributingTiles = exported.Select(static tile => new[] { tile.DtTileX, tile.DtTileZ })
                    .Distinct(IntPairComparer.Instance)
                    .OrderBy(static pair => pair[0]).ThenBy(static pair => pair[1]).ToArray();
                task.IndependentlyExpectedTiles = exportResult.IndependentlyExpectedTiles
                    .OrderBy(static tile => tile.X).ThenBy(static tile => tile.Z)
                    .Select(static tile => new[] { tile.X, tile.Z }).ToArray();
                task.OutputFiles = [];
                task.Status = "succeeded";
            }
            catch (Exception ex)
            {
                task.Status = "failed";
                task.FailureReason = ex.Message;
            }
            finally
            {
                timer.Stop();
                task.ElapsedMilliseconds = timer.ElapsedMilliseconds;
                task.PeakSampledWorkingSetBytes = ReadWorkingSet();
                peakWorkingSet = Math.Max(peakWorkingSet, task.PeakSampledWorkingSetBytes);
                task.UpdatedUtc = DateTimeOffset.UtcNow;
                state.UpdatedUtc = DateTimeOffset.UtcNow;
                SaveState(statePath, state);
            }
        }

        peakWorkingSet = Math.Max(peakWorkingSet, ReadWorkingSet());
        if (state.SourceTasks.Any(static task => task.Status != "succeeded"))
        {
            const string failure = "One or more source ADT tasks failed; see batch-state.json.";
            foreach (BatchTileTask tile in state.TileTasks)
            {
                if (tile.Status == "succeeded" || tile.Status == "empty")
                {
                    tile.Status = "failed";
                    tile.EmptyNavmeshVerified = false;
                    tile.FailureReason = "A requested source ADT failed or changed; prior tile result is no longer complete for this batch.";
                    tile.UpdatedUtc = DateTimeOffset.UtcNow;
                }
            }
            RecordFailedBatch(statePath, state, outputRoot, dnmRoot, totalTimer, peakWorkingSet, failure);
            throw new InvalidDataException(failure);
        }

        try
        {
            state.ExpectedTiles = ValidateRecordedSourceCoverage(state, request);
        }
        catch (Exception ex)
        {
            RecordFailedBatch(statePath, state, outputRoot, dnmRoot, totalTimer, peakWorkingSet,
                $"Independent source geometry coverage validation failed: {ex.Message}");
            throw;
        }

        ForeverNavmeshBakeProfile resolvedProfile = ForeverNavmeshBakeProfile.Create(request.Continent,
            state.ClientProduct!, state.ClientBuild, CreateOptions(request), request.PaddingYards);
        if (!string.Equals(state.SettingsHash, resolvedProfile.SettingsHash, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Resolved source identity/settings differ from the batch's recorded profile.");
        }

        HashSet<(int X, int Z)> availableTiles = state.ExpectedTiles
            .Select(static pair => (pair[0], pair[1])).ToHashSet();
        (int X, int Z)[] targetTiles = (request.TargetTiles is { Count: > 0 }
                ? request.TargetTiles
                : availableTiles)
            .Distinct().OrderBy(static item => item.X).ThenBy(static item => item.Z).ToArray();
        if (targetTiles.Length == 0 || targetTiles.Any(tile => !NavmeshCoords.IsValidTile(tile.X, tile.Z)))
        {
            throw new InvalidDataException("Batch target tiles are empty or outside the Detour tile grid.");
        }

        state.TargetTiles = targetTiles.Select(static tile => new[] { tile.X, tile.Z }).ToArray();
        ReconcileTileTasks(state, targetTiles, outputRoot, dnmRoot);
        SaveState(statePath, state);
        int reusedTiles = 0;

        System.Threading.Tasks.Parallel.ForEach(targetTiles,
            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = request.Workers },
            tileCoordinate =>
        {
            int tileX = tileCoordinate.X;
            int tileZ = tileCoordinate.Z;
            BatchTileTask task = state.TileTasks.Single(item => item.TileX == tileX && item.TileZ == tileZ);
            BatchSourceTask[] contributors = state.SourceTasks
                .Where(item => item.ContributingTiles.Any(pair => pair[0] == tileX && pair[1] == tileZ))
                .OrderBy(static item => item.AdtY).ThenBy(static item => item.AdtX).ToArray();
            if (contributors.Length == 0)
            {
                task.Status = "failed";
                task.FailureReason = $"No selected source ADT contributes geometry to tile ({tileX},{tileZ}).";
                SaveState(statePath, state);
                return;
            }

            GeometrySourceRecord[] contributorRecords = contributors.Select(ToSourceRecord).ToArray();
            string contributorHash = ForeverGeometryAggregator.ComputeSourceSetHash(contributorRecords);
            string dnmPath = Path.Combine(dnmRoot, $"tile_{tileX}_{tileZ}.dnm");
            string geometryPath = Path.Combine(outputRoot, "tiles", $"tile_{tileX}_{tileZ}.geometry.json");
            bool geometryMatches = File.Exists(geometryPath) && task.GeometrySha256 == HashFile(geometryPath);
            bool canReuse = task.Status == "succeeded" && task.SourceSetHash == contributorHash &&
                task.ConfigHash == resolvedProfile.SettingsHash && File.Exists(dnmPath) && geometryMatches &&
                task.DnmSha256 == HashFile(dnmPath);
            bool canReuseEmpty = task.Status == "empty" && task.EmptyNavmeshVerified &&
                task.SourceSetHash == contributorHash && task.ConfigHash == resolvedProfile.SettingsHash &&
                !File.Exists(dnmPath) && geometryMatches;
            task.SourceSetHash = contributorHash;
            task.ConfigHash = resolvedProfile.SettingsHash;
            task.ClientProduct = resolvedProfile.ClientProduct;
            task.ClientBuild = resolvedProfile.ClientBuild;
            task.SourceAdts = contributors.Select(static source => new[] { source.AdtX, source.AdtY }).ToArray();
            task.SourceSha256s = contributors.Select(static source => source.InputSha256).ToArray();
            if (canReuse)
            {
                try
                {
                    DnmSetVerification oneTile = ForeverGeometryBakeVerifier.VerifyDnmFiles(dnmRoot,
                        [(tileX, tileZ)], requireExactFileSet: false);
                    task.DnmReadbackSucceeded = oneTile.TileCount > 0;
                    task.HeightQuerySucceeded = oneTile.HeightQuerySucceeded;
                    task.ConnectedPathSucceeded = oneTile.ConnectedPathSucceeded;
                    if (task.DnmReadbackSucceeded && task.HeightQuerySucceeded && task.ConnectedPathSucceeded)
                    {
                        System.Threading.Interlocked.Increment(ref reusedTiles);
                        return;
                    }
                }
                catch
                {
                    // A previously successful task is retried if current output validation fails.
                }
            }

            if (canReuseEmpty)
            {
                ForeverGeometryTile savedGeometry = ReadTileGeometry(geometryPath);
                ValidateTileGeometryIdentity(savedGeometry, request.MapId, tileX, tileZ,
                    resolvedProfile.ClientProduct, resolvedProfile.ClientBuild, contributors);
                NavmeshTileBakeResult priorEmptyResult = NavmeshTileBuilder.BakeWithResult(
                    savedGeometry.ToTileGeometry(), tileX, tileZ, CreateOptions(request));
                if (priorEmptyResult.Disposition == NavmeshTileBakeDisposition.NoWalkablePolygons &&
                    priorEmptyResult.PolygonCount == 0 && priorEmptyResult.MeshData is null)
                {
                    System.Threading.Interlocked.Increment(ref reusedTiles);
                    return;
                }
            }

            task.Status = task.AttemptCount > 0 ? "retry" : "pending";
            task.AttemptCount++;
            task.FailureReason = null;
            task.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveState(statePath, state);
            task.Status = "running";
            SaveState(statePath, state);
            Stopwatch timer = Stopwatch.StartNew();
            try
            {
                GeometryInputFile[] inputs = contributors.Select(static source =>
                    new GeometryInputFile(source.InputPath, source.AdtX, source.AdtY)).ToArray();
                AdtCoordinate[] adts = contributors.Select(static source => new AdtCoordinate(source.AdtX, source.AdtY)).ToArray();
                GeometryAggregate aggregate = ForeverGeometryAggregator.Export(new GeometryAggregateRequest(
                    request.MapId, inputs, adts, request.AgentRadius, request.AgentMaxClimb,
                    request.PaddingYards, request.WalkableSlope, request.MinWorldZ, request.Continent));
                ForeverGeometryTile tile = aggregate.Tiles.SingleOrDefault(item => item.DtTileX == tileX && item.DtTileZ == tileZ)
                    ?? throw new InvalidDataException($"Tile-wise aggregation produced no geometry for ({tileX},{tileZ}).");
                ValidateTileGeometryIdentity(tile, request.MapId, tileX, tileZ,
                    resolvedProfile.ClientProduct, resolvedProfile.ClientBuild, contributors);

                Directory.CreateDirectory(Path.GetDirectoryName(geometryPath)!);
                using (FileStream geometryStream = File.Create(geometryPath))
                {
                    JsonSerializer.Serialize(geometryStream, tile, JsonOptions);
                }

                task.GeometryOutputPath = geometryPath;
                task.GeometrySha256 = HashFile(geometryPath);
                task.TerrainTriangles = tile.TileCounts.TerrainTriangles;
                task.CollisionTriangles = tile.TileCounts.CollisionTriangles;
                task.LiquidTriangles = tile.TileCounts.LiquidTriangles;
                NavmeshTileBakeResult bakeResult = NavmeshTileBuilder.BakeWithResult(
                    tile.ToTileGeometry(), tileX, tileZ, CreateOptions(request));
                if (bakeResult.Disposition == NavmeshTileBakeDisposition.NoWalkablePolygons)
                {
                    if (bakeResult.PolygonCount != 0 || bakeResult.MeshData is not null)
                    {
                        throw new InvalidDataException($"The empty navmesh result for ({tileX},{tileZ}) contains mesh data or polygons.");
                    }
                    if (File.Exists(dnmPath)) File.Delete(dnmPath);
                    task.DnmOutputPath = "";
                    task.DnmSha256 = "";
                    task.DnmReadbackSucceeded = false;
                    task.EmptyNavmeshVerified = true;
                    task.Status = "empty";
                }
                else
                {
                    DtMeshData data = bakeResult.MeshData
                        ?? throw new InvalidDataException($"NavmeshTileBuilder returned a success result without mesh data for ({tileX},{tileZ}).");
                    if (bakeResult.PolygonCount <= 0)
                        throw new InvalidDataException($"NavmeshTileBuilder returned a success result with no polygons for ({tileX},{tileZ}).");
                    WriteDnmAtomically(dnmPath, data);
                    task.DnmOutputPath = dnmPath;
                    task.DnmSha256 = HashFile(dnmPath);
                    task.DnmReadbackSucceeded = true;
                    task.EmptyNavmeshVerified = false;
                    task.Status = "succeeded";
                }
            }
            catch (Exception ex)
            {
                task.Status = "failed";
                task.FailureReason = ex.Message;
            }
            finally
            {
                timer.Stop();
                task.ElapsedMilliseconds = timer.ElapsedMilliseconds;
                task.PeakSampledWorkingSetBytes = ReadWorkingSet();
                peakWorkingSet = Math.Max(peakWorkingSet, task.PeakSampledWorkingSetBytes);
                task.UpdatedUtc = DateTimeOffset.UtcNow;
                state.UpdatedUtc = DateTimeOffset.UtcNow;
                SaveState(statePath, state);
            }
        });

        if (state.TileTasks.Any(static task => task.Status is not ("succeeded" or "empty")))
        {
            const string failure = "One or more target tile tasks failed; see batch-state.json.";
            RecordFailedBatch(statePath, state, outputRoot, dnmRoot, totalTimer, peakWorkingSet, failure);
            throw new InvalidDataException(failure);
        }

        (int X, int Z)[] bakedTiles = state.TileTasks.Where(static task => task.Status == "succeeded")
            .Select(static task => (task.TileX, task.TileZ)).OrderBy(static tile => tile.TileX)
            .ThenBy(static tile => tile.TileZ).ToArray();
        DnmSetVerification verification = VerifyBatchDnmSet(dnmRoot, bakedTiles);
        foreach (BatchTileTask task in state.TileTasks)
        {
            if (task.Status == "succeeded")
            {
                task.DnmReadbackSucceeded = true;
                task.HeightQuerySucceeded = verification.HeightQuerySucceeded;
                task.ConnectedPathSucceeded = verification.ConnectedPathSucceeded;
                task.CrossTileLinkCount = verification.CrossTileLinkCount;
                task.EmptyNavmeshVerified = false;
            }
        }

        foreach (BatchSourceTask source in state.SourceTasks)
        {
            source.OutputFiles = state.TileTasks
                .Where(tile => tile.SourceAdts.Any(pair => pair[0] == source.AdtX && pair[1] == source.AdtY))
                .SelectMany(static tile => new[] { tile.GeometryOutputPath, tile.DnmOutputPath })
                .Where(static path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        WriteSelectedManifest(dnmRoot, state, resolvedProfile, verification);
        ForeverNavmeshCacheManifest.ValidateSelectedPackForTest(dnmRoot, resolvedProfile.ClientProduct,
            resolvedProfile.ClientBuild, resolvedProfile.SettingsHash, request.MapId);

        state.Status = "succeeded";
        state.FailureReason = null;
        state.Verification = verification;
        state.ElapsedMilliseconds = totalTimer.ElapsedMilliseconds;
        state.PeakSampledWorkingSetBytes = peakWorkingSet;
        state.OutputFileCount = Directory.EnumerateFiles(outputRoot, "*", SearchOption.AllDirectories).LongCount() +
                                Directory.EnumerateFiles(dnmRoot, "*", SearchOption.AllDirectories).LongCount();
        state.DiskBytes = SumFileBytes(outputRoot) + SumFileBytes(dnmRoot);
        state.FailedTaskCount = state.SourceTasks.Count(static task => task.Status == "failed") +
                                state.TileTasks.Count(static task => task.Status == "failed");
        state.UpdatedUtc = DateTimeOffset.UtcNow;
        SaveState(statePath, state);
        return new ForeverGeometryBatchResult(statePath, state.SourceTasks.Count, state.TileTasks.Count,
            reusedSources, reusedTiles, state.FailedTaskCount, state.ElapsedMilliseconds,
            state.PeakSampledWorkingSetBytes, state.OutputFileCount, state.DiskBytes, verification);
    }

    /// <summary>
    /// Reads a normalized ADT coordinate list. It accepts either one X,Y pair
    /// per line or the `tile MapID X Y` records emitted by mapextractor
    /// --list-tiles. Full client identity is independently checked at seal time.
    /// </summary>
    public static AdtCoordinate[] ReadAdtList(string path, int mapId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (mapId < 0) throw new ArgumentOutOfRangeException(nameof(mapId));
        string[] lines = File.ReadAllLines(path);
        bool extractorLog = lines.Any(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Equals("tile", StringComparison.OrdinalIgnoreCase) == true);
        HashSet<AdtCoordinate> seen = [];
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            AdtCoordinate adt;
            if (extractorLog)
            {
                string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0 || !fields[0].Equals("tile", StringComparison.OrdinalIgnoreCase)) continue;
                if (fields.Length != 4 || !int.TryParse(fields[1], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int listedMap) || listedMap != mapId ||
                    !int.TryParse(fields[2], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int x) ||
                    !int.TryParse(fields[3], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int y))
                {
                    throw new InvalidDataException($"ADT list has a malformed or wrong-MapID tile record: {line}");
                }
                adt = new AdtCoordinate(x, y);
            }
            else
            {
                string[] fields = line.Contains(',')
                    ? line.Split(',', StringSplitOptions.TrimEntries)
                    : line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 2 ||
                    !int.TryParse(fields[0], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int x) ||
                    !int.TryParse(fields[1], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int y))
                {
                    throw new InvalidDataException($"ADT list line must be X,Y or X Y: {line}");
                }
                adt = new AdtCoordinate(x, y);
            }

            if (adt.X is < 0 or >= 64 || adt.Y is < 0 or >= 64 || !seen.Add(adt))
            {
                throw new InvalidDataException($"ADT list contains an out-of-range or duplicate coordinate ({adt.X},{adt.Y}).");
            }
        }

        if (seen.Count == 0) throw new InvalidDataException($"ADT list contains no coordinates: {path}");
        return seen.OrderBy(static adt => adt.Y).ThenBy(static adt => adt.X).ToArray();
    }

    /// <summary>Read-only independent validation entry for `batch-verify`.</summary>
    public static (int TileX, int TileZ, float SimplificationError, string DnmSha256) RepairContourFailure(
        string stateFile, int tileX, int tileZ)
    {
        string statePath = Path.GetFullPath(stateFile);
        BatchState state = JsonSerializer.Deserialize<BatchState>(File.ReadAllText(statePath), JsonOptions)
            ?? throw new InvalidDataException($"Batch state is empty or malformed: {statePath}");
        BatchTileTask task = state.TileTasks.SingleOrDefault(item => item.TileX == tileX && item.TileZ == tileZ)
            ?? throw new InvalidDataException($"Tile ({tileX},{tileZ}) is not part of the saved batch.");
        if (task.Status != "failed" || task.FailureReason is null ||
            !task.FailureReason.Contains("rcBuildContours: Bad outline", StringComparison.Ordinal) ||
            state.SourceTasks.Any(static source => source.Status != "succeeded") ||
            state.TileTasks.Any(item => item != task && item.Status is not ("succeeded" or "empty")))
        {
            throw new InvalidDataException("Contour repair only accepts one rcBuildContours Bad outline failure after all source ADTs and other tiles passed.");
        }

        string geometryPath = Path.GetFullPath(task.GeometryOutputPath);
        if (!File.Exists(geometryPath) || HashFile(geometryPath) != task.GeometrySha256 ||
            task.ConfigHash != state.SettingsHash)
        {
            throw new InvalidDataException("Failed tile geometry is missing, stale, or has a different settings identity.");
        }

        ForeverGeometryTile geometry = ReadTileGeometry(geometryPath);
        BatchSourceTask[] contributors = task.SourceAdts.Select(pair => state.SourceTasks.Single(source =>
            source.AdtX == pair[0] && source.AdtY == pair[1])).ToArray();
        ValidateTileGeometryIdentity(geometry, state.MapId, tileX, tileZ,
            state.ClientProduct!, state.ClientBuild, contributors);

        NavmeshBakeOptions options = new()
        {
            AgentRadius = state.AgentRadius,
            AgentMaxClimb = state.AgentMaxClimb,
            WalkableSlope = state.WalkableSlope,
            MinWorldZ = state.MinWorldZ.HasValue
                ? new Dictionary<string, float?> { [state.Continent] = state.MinWorldZ.Value }
                : [],
        };
        Exception? lastError = null;
        (float SimplificationError, RcPartition Partition, int ContourFlags)[] fallbacks =
        [
            (1.8f, RcPartition.WATERSHED, 0),
            (1.8f, RcPartition.MONOTONE, 0),
            (1.2f, RcPartition.MONOTONE, 0),
            (1.8f, RcPartition.LAYERS, 0),
        ];
        foreach (bool includeCollision in new[] { true, false })
        {
            foreach ((float simplificationError, RcPartition partition, int contourFlags) in fallbacks)
            {
                try
                {
                    RcConfig config = NavmeshTileBuilder.CreateConfig(NavmeshSettings.CellSize,
                        partition, buildMeshDetail: true, bake: options,
                        maxSimplificationError: simplificationError);
                    NavmeshTileBakeResult result = NavmeshTileBuilder.BakeWithResult(
                        geometry.ToTileGeometry(includeCollision), tileX, tileZ, new RcContext(), config, options, contourFlags);
                    if (!result.HasNavmesh || result.PolygonCount <= 0)
                    {
                        throw new InvalidDataException($"Conservative contour fallback {simplificationError:R} produced no walkable polygons.");
                    }

                    string dnmRoot = Path.GetFullPath(state.DnmOutputDirectory);
                    string dnmPath = Path.Combine(dnmRoot, $"tile_{tileX}_{tileZ}.dnm");
                    WriteDnmAtomically(dnmPath, result.MeshData!);
                    DnmSetVerification verification = ForeverGeometryBakeVerifier.VerifyDnmFiles(dnmRoot,
                        [(tileX, tileZ)], requireExactFileSet: false);
                    if (verification.TileCount != 1 || !verification.HeightQuerySucceeded ||
                        !verification.ConnectedPathSucceeded)
                    {
                        File.Delete(dnmPath);
                        throw new InvalidDataException($"Conservative contour fallback {simplificationError:R} failed DNM read-back, height, or path verification.");
                    }

                    task.Status = "succeeded";
                    task.AttemptCount++;
                    task.DnmOutputPath = dnmPath;
                    task.DnmSha256 = HashFile(dnmPath);
                    task.DnmReadbackSucceeded = true;
                    task.HeightQuerySucceeded = verification.HeightQuerySucceeded;
                    task.ConnectedPathSucceeded = verification.ConnectedPathSucceeded;
                    task.EmptyNavmeshVerified = false;
                    task.ContourSimplificationErrorOverride = simplificationError;
                    task.PartitionOverride = partition.ToString();
                    task.ContourFlagsOverride = contourFlags;
                    task.CollisionExcludedFromBake = !includeCollision;
                    task.FailureReason = null;
                    task.UpdatedUtc = DateTimeOffset.UtcNow;
                    state.Status = "running";
                    state.FailureReason = null;
                    state.FailedTaskCount = 0;
                    SaveState(statePath, state);
                    return (tileX, tileZ, simplificationError, task.DnmSha256);
                }
                catch (Exception ex) when (ex is InvalidDataException || ex.Message.Contains("rcBuildContours", StringComparison.Ordinal))
                {
                    lastError = ex;
                }
            }
        }

        throw new InvalidDataException($"Contour repair failed for tile ({tileX},{tileZ}) with collision included and excluded: {lastError?.Message}", lastError);
    }

    /// <summary>Read-only independent validation entry for `batch-verify`.</summary>
    public static ForeverGeometryBatchResult VerifyState(string stateFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateFile);
        string statePath = Path.GetFullPath(stateFile);
        BatchState state = JsonSerializer.Deserialize<BatchState>(File.ReadAllText(statePath), JsonOptions)
            ?? throw new InvalidDataException($"Batch state is empty or malformed: {statePath}");
        if (state.Format != StateFormat || state.Status != "succeeded" ||
            state.SourceTasks.Count == 0 || state.TileTasks.Count == 0)
        {
            throw new InvalidDataException($"Batch state is incomplete or unsupported: {statePath}");
        }

        NavmeshBakeOptions options = new()
        {
            AgentRadius = state.AgentRadius,
            AgentMaxClimb = state.AgentMaxClimb,
            WalkableSlope = state.WalkableSlope,
            MinWorldZ = state.MinWorldZ.HasValue
                ? new Dictionary<string, float?> { [state.Continent] = state.MinWorldZ.Value }
                : [],
        };
        ForeverNavmeshBakeProfile profile = ForeverNavmeshBakeProfile.Create(state.Continent,
            state.ClientProduct!, state.ClientBuild, options, state.PaddingYards);
        if (!string.Equals(profile.SettingsHash, state.SettingsHash, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Batch settings hash does not match the recorded profile.");
        }

        ValidateStateAdtSelection(state);
        ForeverGeometryBatchRequest validationRequest = new(state.MapId, state.AdtMinX, state.AdtMinY,
            state.AdtMaxX, state.AdtMaxY, state.InputDirectory, state.OutputDirectory,
            state.DnmOutputDirectory, state.Continent,
            state.TargetTiles.Select(static pair => (pair[0], pair[1])).ToArray(),
            state.AgentRadius, state.AgentMaxClimb, state.WalkableSlope, state.PaddingYards,
            state.MinWorldZ, Resume: true,
            AdtList: state.AdtSelectionMode == "explicit_list"
                ? state.RequestedAdts.Select(static pair => new AdtCoordinate(pair[0], pair[1])).ToArray()
                : null);
        int[][] recalculatedExpectedTiles = ValidateSourceCoverage(state, validationRequest);
        if (!PairArraySetEquals(recalculatedExpectedTiles, state.ExpectedTiles, tileCoordinates: true))
        {
            throw new InvalidDataException("Recorded expected tile coverage differs from the independent raw-geometry calculation.");
        }

        foreach (BatchSourceTask task in state.SourceTasks)
        {
            if (task.Status != "succeeded" || !File.Exists(task.InputPath) ||
                HashFile(task.InputPath) != task.InputSha256 ||
                task.ConfigHash != profile.SettingsHash)
            {
                throw new InvalidDataException($"Source task for ADT ({task.AdtX},{task.AdtY}) is stale or incomplete.");
            }
        }

        string dnmRoot = Path.GetFullPath(state.DnmOutputDirectory);
        foreach (BatchTileTask task in state.TileTasks)
        {
            string dnmPath = Path.Combine(dnmRoot, $"tile_{task.TileX}_{task.TileZ}.dnm");
            bool geometryValid = task.ConfigHash == profile.SettingsHash &&
                File.Exists(task.GeometryOutputPath) && HashFile(task.GeometryOutputPath) == task.GeometrySha256;
            bool bakedTaskValid = task.Status == "succeeded" && !task.EmptyNavmeshVerified &&
                task.DnmReadbackSucceeded && File.Exists(dnmPath) && task.DnmOutputPath == dnmPath &&
                HashFile(dnmPath) == task.DnmSha256;
            bool emptyTaskValid = task.Status == "empty" && task.EmptyNavmeshVerified &&
                !File.Exists(dnmPath) && string.IsNullOrEmpty(task.DnmOutputPath) &&
                string.IsNullOrEmpty(task.DnmSha256);
            if ((!bakedTaskValid && !emptyTaskValid) || !geometryValid)
            {
                throw new InvalidDataException($"Tile task ({task.TileX},{task.TileZ}) is stale or incomplete.");
            }

            BatchSourceTask[] contributors = task.SourceAdts.Select(pair => state.SourceTasks.Single(source =>
                source.AdtX == pair[0] && source.AdtY == pair[1])).ToArray();
            if (!string.Equals(task.ClientProduct, profile.ClientProduct, StringComparison.OrdinalIgnoreCase) ||
                task.ClientBuild != profile.ClientBuild ||
                !task.SourceSha256s.SequenceEqual(contributors.Select(static source => source.InputSha256), StringComparer.Ordinal))
            {
                throw new InvalidDataException($"Tile task ({task.TileX},{task.TileZ}) has stale client/source identity metadata.");
            }
            string sourceSetHash = ForeverGeometryAggregator.ComputeSourceSetHash(contributors.Select(ToSourceRecord));
            if (!string.Equals(sourceSetHash, task.SourceSetHash, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Tile task ({task.TileX},{task.TileZ}) has a stale contributor set.");
            }

            ForeverGeometryTile geometry = ReadTileGeometry(task.GeometryOutputPath);
            ValidateTileGeometryIdentity(geometry, state.MapId, task.TileX, task.TileZ,
                profile.ClientProduct, profile.ClientBuild, contributors);
            if (task.TerrainTriangles != geometry.TileCounts.TerrainTriangles ||
                task.CollisionTriangles != geometry.TileCounts.CollisionTriangles ||
                task.LiquidTriangles != geometry.TileCounts.LiquidTriangles)
            {
                throw new InvalidDataException($"Tile task ({task.TileX},{task.TileZ}) geometry counts do not match its cached tile geometry.");
            }
            if (emptyTaskValid)
            {
                NavmeshTileBakeResult emptyResult = NavmeshTileBuilder.BakeWithResult(
                    geometry.ToTileGeometry(), task.TileX, task.TileZ, options);
                if (emptyResult.Disposition != NavmeshTileBakeDisposition.NoWalkablePolygons ||
                    emptyResult.PolygonCount != 0 || emptyResult.MeshData is not null)
                {
                    throw new InvalidDataException($"Empty tile task ({task.TileX},{task.TileZ}) no longer reproduces a completed zero-polygon DotRecast result.");
                }
            }
        }

        int[][] targetTilePairs = state.TargetTiles;
        if (targetTilePairs.Length == 0 || HasDuplicatePairs(targetTilePairs) ||
            state.TileTasks.Count != targetTilePairs.Length || HasDuplicatePairs(state.TileTasks.Select(static tile => new[] { tile.TileX, tile.TileZ }).ToArray()) ||
            !PairArraySetEquals(targetTilePairs,
                state.TileTasks.Select(static tile => new[] { tile.TileX, tile.TileZ }).ToArray(), tileCoordinates: true))
        {
            throw new InvalidDataException("Batch tile task set is incomplete, duplicated, or differs from its recorded target set.");
        }

        (int X, int Z)[] tiles = state.TargetTiles.Select(static pair => (pair[0], pair[1])).ToArray();
        (int X, int Z)[] bakedTiles = state.TileTasks.Where(static task => task.Status == "succeeded")
            .Select(static task => (task.TileX, task.TileZ)).ToArray();
        DnmSetVerification verification = VerifyBatchDnmSet(dnmRoot, bakedTiles);
        string manifestPath = Path.Combine(dnmRoot, "manifest.json");
        using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestPath)))
        {
            string scope = manifest.RootElement.TryGetProperty("scope", out JsonElement scopeValue) &&
                           scopeValue.ValueKind == JsonValueKind.String
                ? scopeValue.GetString() ?? ""
                : "";
            if (string.Equals(scope, "explicit_adt_and_tile_set", StringComparison.Ordinal))
            {
                ForeverNavmeshCacheManifest.ValidateSelectedPackForTest(dnmRoot, profile.ClientProduct,
                    profile.ClientBuild, profile.SettingsHash, state.MapId);
            }
            else if (string.Equals(scope, "continent", StringComparison.Ordinal))
            {
                (int X, int Y)[] sourceAdts = state.SourceTasks
                    .Select(static source => (source.AdtX, source.AdtY)).ToArray();
                ForeverNavmeshCacheManifest.ValidateForPublication(dnmRoot, profile.ClientProduct,
                    profile.ClientBuild, profile.SettingsHash, state.MapId, state.Continent, sourceAdts, tiles);
                ForeverNavmeshCacheManifest.ValidateForRuntime(dnmRoot, profile.ClientProduct,
                    profile.ClientBuild, profile.SettingsHash, state.MapId, state.Continent);
            }
            else
            {
                throw new InvalidDataException($"Batch manifest has an unsupported scope '{scope}': {manifestPath}");
            }
        }
        return new ForeverGeometryBatchResult(statePath, state.SourceTasks.Count, state.TileTasks.Count,
            0, 0, 0, state.ElapsedMilliseconds, state.PeakSampledWorkingSetBytes,
            state.OutputFileCount, state.DiskBytes, verification);
    }

    private static int[][] ValidateSourceCoverage(BatchState state, ForeverGeometryBatchRequest request)
    {
        AdtCoordinate[] requested = EnumerateAdts(request);
        ValidateStateAdtSelection(state);
        if (requested.Length != state.SourceTasks.Count || HasDuplicatePairs(state.SourceTasks
                .Select(static task => new[] { task.AdtX, task.AdtY }).ToArray()) ||
            !PairArraySetEquals(requested.Select(static adt => new[] { adt.X, adt.Y }).ToArray(),
                state.SourceTasks.Select(static task => new[] { task.AdtX, task.AdtY }).ToArray(), tileCoordinates: false))
        {
            throw new InvalidDataException("Requested ADTs and source tasks are incomplete, duplicated, or inconsistent.");
        }

        HashSet<(int X, int Z)> expectedTiles = [];
        foreach (AdtCoordinate adt in requested)
        {
            BatchSourceTask source = state.SourceTasks.Single(task => task.AdtX == adt.X && task.AdtY == adt.Y);
            string path = ResolveInputPath(Path.GetFullPath(state.InputDirectory), state.MapId, adt);
            if (source.Status != "succeeded" || !string.Equals(Path.GetFullPath(source.InputPath), path, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(path))
            {
                throw new InvalidDataException($"Source ADT ({adt.X},{adt.Y}) is failed, missing, relocated, or has changed since extraction.");
            }

            RawGeometryTileExportResult result = RawGeometryTileExporter.ExportWithIndependentCoverage(path,
                new GeometryExportRequest(state.MapId, adt.X, adt.Y, request.AgentRadius,
                    request.AgentMaxClimb, request.PaddingYards, request.MinWorldZ));
            ForeverGeometryTile first = result.Tiles[0];
            if (!string.Equals(first.SourceSha256, source.InputSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(first.ClientProduct, state.ClientProduct, StringComparison.OrdinalIgnoreCase) ||
                first.ClientBuild != state.ClientBuild ||
                !string.Equals(source.ClientProduct, first.ClientProduct, StringComparison.OrdinalIgnoreCase) ||
                source.ClientBuild != first.ClientBuild || !CountsEqual(source.Counts, first.SourceCounts) ||
                !string.Equals(source.ConfigHash, state.SettingsHash, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Source ADT ({adt.X},{adt.Y}) identity or geometry metadata does not match the batch.");
            }

            int[][] calculated = result.IndependentlyExpectedTiles
                .OrderBy(static tile => tile.X).ThenBy(static tile => tile.Z)
                .Select(static tile => new[] { tile.X, tile.Z }).ToArray();
            int[][] exported = result.Tiles.Select(static tile => new[] { tile.DtTileX, tile.DtTileZ })
                .Distinct(IntPairComparer.Instance).OrderBy(static pair => pair[0]).ThenBy(static pair => pair[1]).ToArray();
            if (!PairArraySetEquals(calculated, exported, tileCoordinates: true) ||
                !PairArraySetEquals(calculated, source.IndependentlyExpectedTiles, tileCoordinates: true) ||
                !PairArraySetEquals(calculated, source.ContributingTiles, tileCoordinates: true))
            {
                throw new InvalidDataException($"Source ADT ({adt.X},{adt.Y}) recorded contribution tiles differ from independent triangle-bound coverage.");
            }

            foreach (int[] tile in calculated) expectedTiles.Add((tile[0], tile[1]));
        }

        return expectedTiles.OrderBy(static tile => tile.X).ThenBy(static tile => tile.Z)
            .Select(static tile => new[] { tile.X, tile.Z }).ToArray();
    }

    private static int[][] ValidateRecordedSourceCoverage(BatchState state, ForeverGeometryBatchRequest request)
    {
        AdtCoordinate[] requested = EnumerateAdts(request);
        ValidateStateAdtSelection(state);
        if (requested.Length != state.SourceTasks.Count || HasDuplicatePairs(state.SourceTasks
                .Select(static task => new[] { task.AdtX, task.AdtY }).ToArray()) ||
            !PairArraySetEquals(requested.Select(static adt => new[] { adt.X, adt.Y }).ToArray(),
                state.SourceTasks.Select(static task => new[] { task.AdtX, task.AdtY }).ToArray(), tileCoordinates: false))
        {
            throw new InvalidDataException("Requested ADTs and source tasks are incomplete, duplicated, or inconsistent.");
        }

        HashSet<(int X, int Z)> expectedTiles = [];
        foreach (BatchSourceTask source in state.SourceTasks)
        {
            int[][] actual = source.ContributingTiles;
            int[][] independentlyExpected = source.IndependentlyExpectedTiles;
            if (source.Status != "succeeded" || source.ClientBuild != state.ClientBuild ||
                !string.Equals(source.ClientProduct, state.ClientProduct, StringComparison.OrdinalIgnoreCase) ||
                source.ConfigHash != state.SettingsHash ||
                !PairArraySetEquals(actual, independentlyExpected, tileCoordinates: true))
            {
                throw new InvalidDataException($"Source ADT ({source.AdtX},{source.AdtY}) has no matching independent tile coverage record.");
            }

            foreach (int[] pair in independentlyExpected) expectedTiles.Add((pair[0], pair[1]));
        }
        if (expectedTiles.Count == 0)
        {
            throw new InvalidDataException("Independent geometry coverage did not identify any expected Detour tiles.");
        }
        return expectedTiles.OrderBy(static tile => tile.X).ThenBy(static tile => tile.Z)
            .Select(static tile => new[] { tile.X, tile.Z }).ToArray();
    }

    private static void ValidateStateAdtSelection(BatchState state)
    {
        if (state.AdtSelectionMode is not ("rectangle" or "explicit_list") ||
            state.RequestedAdts.Length is < 1 or > 4096 || HasDuplicatePairs(state.RequestedAdts) ||
            state.RequestedAdts.Any(static pair => pair is not { Length: 2 } || pair[0] is < 0 or >= 64 || pair[1] is < 0 or >= 64))
        {
            throw new InvalidDataException("Batch state has a missing, duplicated, or invalid requested ADT set.");
        }

        if (state.AdtSelectionMode == "rectangle")
        {
            if (state.AdtMinX < 0 || state.AdtMinY < 0 || state.AdtMaxX >= 64 || state.AdtMaxY >= 64 ||
                state.AdtMinX > state.AdtMaxX || state.AdtMinY > state.AdtMaxY)
            {
                throw new InvalidDataException("Batch state has an invalid rectangle ADT selection.");
            }
            int[][] rectangle = (from y in Enumerable.Range(state.AdtMinY, state.AdtMaxY - state.AdtMinY + 1)
                                 from x in Enumerable.Range(state.AdtMinX, state.AdtMaxX - state.AdtMinX + 1)
                                 select new[] { x, y }).ToArray();
            if (!PairArraySetEquals(rectangle, state.RequestedAdts, tileCoordinates: false))
            {
                throw new InvalidDataException("Batch state requested ADT set differs from its rectangle selection.");
            }
        }
    }

    private static bool CountsEqual(GeometryCounts? left, GeometryCounts right) => left is not null &&
        left.TerrainTriangles == right.TerrainTriangles && left.CollisionTriangles == right.CollisionTriangles &&
        left.WmoCollisionTriangles == right.WmoCollisionTriangles && left.M2CollisionTriangles == right.M2CollisionTriangles &&
        left.LiquidTriangles == right.LiquidTriangles && left.WaterTriangles == right.WaterTriangles &&
        left.MagmaSlimeTriangles == right.MagmaSlimeTriangles;

    private static bool HasDuplicatePairs(int[][] pairs) => pairs.Any(static pair => pair is not { Length: 2 }) ||
        pairs.Where(static pair => pair is { Length: 2 }).Select(static pair => (pair[0], pair[1])).Distinct().Count() != pairs.Length;

    private static bool PairArraySetEquals(int[][] expected, int[][] actual, bool tileCoordinates)
    {
        if (expected.Any(static pair => pair is not { Length: 2 }) ||
            actual.Any(static pair => pair is not { Length: 2 }) ||
            HasDuplicatePairs(expected) || HasDuplicatePairs(actual) || expected.Length != actual.Length)
        {
            return false;
        }
        if (tileCoordinates && (expected.Any(static pair => !NavmeshCoords.IsValidTile(pair[0], pair[1])) ||
                                actual.Any(static pair => !NavmeshCoords.IsValidTile(pair[0], pair[1]))))
        {
            return false;
        }
        return expected.Select(static pair => (pair[0], pair[1])).ToHashSet()
            .SetEquals(actual.Select(static pair => (pair[0], pair[1])));
    }

    /// <summary>
    /// Turns a selected batch into a continent manifest only after this process
    /// runs the pinned mapextractor against the matching Forever CASC client and
    /// verifies the complete WDT listing result.
    /// </summary>
    public static ForeverGeometryPublicationResult SealForPublication(string stateFile,
        string clientRoot, string mapExtractorDirectory, string locale = "zhCN") =>
        SealForPublicationCore(stateFile, clientRoot, mapExtractorDirectory, locale, null, null);

    internal static ForeverGeometryPublicationResult SealForPublicationForTest(string stateFile,
        string clientRoot, string mapExtractorDirectory, string locale,
        WdtEnumeratorProcessFactory processFactory, TimeSpan? timeout = null,
        Action<string>? afterManifestWriteForTest = null) =>
        SealForPublicationCore(stateFile, clientRoot, mapExtractorDirectory, locale,
            processFactory ?? throw new ArgumentNullException(nameof(processFactory)), timeout,
            afterManifestWriteForTest);

    private static ForeverGeometryPublicationResult SealForPublicationCore(string stateFile,
        string clientRoot, string mapExtractorDirectory, string locale,
        WdtEnumeratorProcessFactory? processFactory, TimeSpan? timeout,
        Action<string>? afterManifestWriteForTest = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(mapExtractorDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(locale);

        _ = VerifyState(stateFile);
        string statePath = Path.GetFullPath(stateFile);
        BatchState state = JsonSerializer.Deserialize<BatchState>(File.ReadAllText(statePath), JsonOptions)
            ?? throw new InvalidDataException($"Batch state is empty or malformed: {statePath}");
        if (state.AdtSelectionMode != "explicit_list")
        {
            throw new InvalidDataException("Publication requires an explicit --adt-list request; rectangle selections are test/compatibility batches only.");
        }
        (string Product, int Build) client = ReadForeverClientIdentity(clientRoot);
        if (!string.Equals(client.Product, state.ClientProduct, StringComparison.OrdinalIgnoreCase) ||
            client.Build != state.ClientBuild)
        {
            throw new InvalidDataException(
                $"WDT coverage client identity {client.Product} Build {client.Build} does not match batch " +
                $"{state.ClientProduct} Build {state.ClientBuild}.");
        }

        ForeverWdtEnumerationResult wdtEnumeration = ForeverWdtTileEnumerator.Enumerate(
            clientRoot, mapExtractorDirectory, client.Product, client.Build, state.MapId, locale,
            state.DnmOutputDirectory, processFactory, timeout);
        HashSet<(int X, int Y)> wdtAdts = wdtEnumeration.Adts;
        (int X, int Y)[] requestedAdts = state.RequestedAdts
            .Select(static pair => (pair[0], pair[1])).ToArray();
        HashSet<(int X, int Y)> requestedSet = requestedAdts.ToHashSet();
        (int X, int Y)[] processedAdts = state.SourceTasks
            .Where(static source => source.Status == "succeeded" && !string.IsNullOrWhiteSpace(source.InputSha256) &&
                                    source.ClientBuild > 0 && !string.IsNullOrWhiteSpace(source.ClientProduct))
            .Select(static source => (source.AdtX, source.AdtY)).ToArray();
        HashSet<(int X, int Y)> processedSet = processedAdts.ToHashSet();
        if (requestedSet.Count != requestedAdts.Length || processedSet.Count != processedAdts.Length ||
            processedAdts.Length != state.SourceTasks.Count || requestedSet.Count != state.SourceTasks.Count ||
            !requestedSet.SetEquals(wdtAdts) || !requestedSet.SetEquals(processedSet))
        {
            (int X, int Y)[] requestedButUnprocessed = requestedSet.Except(processedSet).ToArray();
            (int X, int Y)[] processedButUnrequested = processedSet.Except(requestedSet).ToArray();
            (int X, int Y)[] wdtOnly = wdtAdts.Except(requestedSet).ToArray();
            (int X, int Y)[] requestedMissingFromWdt = requestedSet.Except(wdtAdts).ToArray();
            throw new InvalidDataException(
                $"Publication refused: Requested ADTs={requestedSet.Count}, successfully processed ADTs={processedSet.Count}, " +
                $"WDT ADTs={wdtAdts.Count}; all three unique sets must match exactly. " +
                $"Requested-but-unprocessed={FormatAdtCoordinates(requestedButUnprocessed)}, " +
                $"processed-but-unrequested={FormatAdtCoordinates(processedButUnrequested)}, " +
                $"WDT-only={FormatAdtCoordinates(wdtOnly)}, requested-but-absent-from-WDT={FormatAdtCoordinates(requestedMissingFromWdt)}.");
        }

        HashSet<(int X, int Z)> independentlyExpectedTiles = state.ExpectedTiles
            .Select(static pair => (pair[0], pair[1])).ToHashSet();
        HashSet<(int X, int Z)> contributedTiles = state.SourceTasks
            .SelectMany(static source => source.IndependentlyExpectedTiles)
            .Select(static pair => (pair[0], pair[1])).ToHashSet();
        HashSet<(int X, int Z)> requestedTiles = state.TargetTiles
            .Select(static pair => (pair[0], pair[1])).ToHashSet();
        HashSet<(int X, int Z)> completedTiles = state.TileTasks
            .Select(static tile => (tile.TileX, tile.TileZ)).ToHashSet();
        if (independentlyExpectedTiles.Count == 0 || contributedTiles.Count != state.ExpectedTiles.Length ||
            !independentlyExpectedTiles.SetEquals(contributedTiles) ||
            requestedTiles.Count != state.TargetTiles.Length ||
            completedTiles.Count != state.TileTasks.Count || !contributedTiles.SetEquals(requestedTiles) ||
            !requestedTiles.SetEquals(completedTiles) || state.TileTasks.Any(static tile =>
                tile.Status == "succeeded"
                    ? !tile.DnmReadbackSucceeded || !tile.HeightQuerySucceeded || !tile.ConnectedPathSucceeded ||
                      tile.EmptyNavmeshVerified
                    : tile.Status != "empty" || !tile.EmptyNavmeshVerified ||
                      tile.DnmReadbackSucceeded || !string.IsNullOrEmpty(tile.DnmOutputPath) ||
                      !string.IsNullOrEmpty(tile.DnmSha256)))
        {
            throw new InvalidDataException(
                "Publication refused: every geometry-contributing target tile must have one successful, read-back, height- and path-verified task.");
        }

        (int X, int Z)[] bakedTiles = state.TileTasks.Where(static tile => tile.Status == "succeeded")
            .Select(static tile => (tile.TileX, tile.TileZ)).ToArray();
        DnmSetVerification verification = VerifyBatchDnmSet(Path.GetFullPath(state.DnmOutputDirectory), bakedTiles);
        if (verification.TileCount != bakedTiles.Length || bakedTiles.Length > 0 &&
            (!verification.HeightQuerySucceeded ||
            !verification.ConnectedPathSucceeded)
           )
        {
            throw new InvalidDataException("Publication refused: the exact DNM set failed independent read-back or query verification.");
        }

        string dnmRoot = Path.GetFullPath(state.DnmOutputDirectory);
        string manifestPath = Path.Combine(dnmRoot, "manifest.json");
        byte[] originalManifest = File.ReadAllBytes(manifestPath);
        JsonObject manifest = JsonNode.Parse(originalManifest)?.AsObject()
            ?? throw new InvalidDataException($"Selected batch manifest is malformed: {manifestPath}");
        (int X, int Y)[] orderedAdts = wdtAdts.OrderBy(static item => item.Y).ThenBy(static item => item.X).ToArray();
        (int X, int Z)[] orderedTiles = requestedTiles.OrderBy(static item => item.X).ThenBy(static item => item.Z).ToArray();
        (string evidenceRelativePath, string evidenceSha256) = WriteWdtCoverageEvidence(
            dnmRoot, wdtEnumeration, orderedAdts);
        manifest["scope"] = "continent";
        manifest["complete_for_continent"] = true;
        manifest["publishable_as_continent_cache"] = true;
        manifest["coverage_provenance"] = "wdt_tile_list";
        manifest["coverage"] = new JsonObject
        {
            ["wdt_tile_list_file"] = evidenceRelativePath,
            ["wdt_tile_list_sha256"] = evidenceSha256,
            ["wdt_client_product"] = client.Product,
            ["wdt_client_build"] = client.Build,
            ["wdt_map_id"] = state.MapId,
            ["expected_source_adts_xy"] = ToJsonPairs(orderedAdts.Select(static item => (item.X, item.Y))),
            ["processed_source_adts_xy"] = ToJsonPairs(processedSet.OrderBy(static item => item.Y).ThenBy(static item => item.X)
                .Select(static item => (item.X, item.Y))),
            ["expected_tile_indices"] = ToJsonPairs(orderedTiles),
            ["completed_tile_indices"] = ToJsonPairs(orderedTiles),
        };

        WriteTextAtomically(manifestPath, manifest.ToJsonString(JsonOptions));
        try
        {
            afterManifestWriteForTest?.Invoke(manifestPath);
            ForeverNavmeshCacheManifest.ValidateForPublication(dnmRoot, client.Product, client.Build,
                state.SettingsHash!, state.MapId, state.Continent, orderedAdts, orderedTiles);
            ForeverNavmeshCacheManifest.ValidateForRuntime(dnmRoot, client.Product, client.Build,
                state.SettingsHash!, state.MapId, state.Continent);
        }
        catch
        {
            WriteBytesAtomically(manifestPath, originalManifest);
            throw;
        }

        return new ForeverGeometryPublicationResult(statePath, manifestPath, evidenceSha256,
            orderedAdts.Length, orderedTiles.Length);
    }

    private static (string RelativePath, string Sha256) WriteWdtCoverageEvidence(string cacheDirectory,
        ForeverWdtEnumerationResult enumeration, IReadOnlyList<(int X, int Y)> adts)
    {
        (string nativePath, string nativeSha) = WriteContentAddressedEvidence(cacheDirectory,
            "wdt-native-", ".tilelist", enumeration.NativeTileList);
        (string stdoutPath, string stdoutSha) = WriteContentAddressedEvidence(cacheDirectory,
            "wdt-stdout-", ".txt", Encoding.UTF8.GetBytes(enumeration.Stdout));
        (string stderrPath, string stderrSha) = WriteContentAddressedEvidence(cacheDirectory,
            "wdt-stderr-", ".txt", Encoding.UTF8.GetBytes(enumeration.Stderr));
        var proof = new
        {
            format = ForeverNavmeshCacheManifest.WdtCoverageEvidenceFormat,
            client_product = enumeration.Product,
            client_build = enumeration.Build,
            map_id = enumeration.MapId,
            source = "mapextractor --list-tiles process",
            tool_source_repository = ForeverWdtTileEnumerator.SourceRepository,
            tool_source_commit = ForeverWdtTileEnumerator.SourceCommit,
            tool_patch_sha256 = ForeverWdtTileEnumerator.ExpectedPatchSha256,
            mapextractor_sha256 = enumeration.ExecutableSha256,
            locale = enumeration.Locale,
            publication_cache_root = enumeration.CacheRoot,
            client_root = enumeration.ClientRoot,
            casc_data_root = enumeration.DataRoot,
            mapextractor_path = enumeration.ExecutablePath,
            arguments = enumeration.Arguments,
            process_exit_code = 0,
            process_timed_out = false,
            wdt_slots_visited = ForeverWdtTileEnumerator.ExpectedWdtSlots,
            adt_count = adts.Count,
            native_tile_list_file = nativePath,
            native_tile_list_sha256 = nativeSha,
            stdout_file = stdoutPath,
            stdout_sha256 = stdoutSha,
            stderr_file = stderrPath,
            stderr_sha256 = stderrSha,
            adt_xy = adts.Select(static adt => new[] { adt.X, adt.Y }).ToArray(),
        };
        byte[] proofBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(proof, JsonOptions));
        string proofSha = Convert.ToHexString(SHA256.HashData(proofBytes)).ToLowerInvariant();
        string relativePath = $"coverage/wdt-proof-{proofSha}.json";
        WriteImmutableEvidence(cacheDirectory, relativePath, proofBytes, proofSha);
        return (relativePath, proofSha);
    }

    private static string FormatAdtCoordinates(IEnumerable<(int X, int Y)> coordinates)
    {
        (int X, int Y)[] sorted = coordinates.OrderBy(static pair => pair.Y)
            .ThenBy(static pair => pair.X).ToArray();
        string shown = string.Join(",", sorted.Take(12).Select(static pair => $"({pair.X},{pair.Y})"));
        return sorted.Length > 12 ? $"[{shown},… +{sorted.Length - 12}]" : $"[{shown}]";
    }

    private static (string Product, int Build) ReadForeverClientIdentity(string clientRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRoot);
        string buildInfoPath = Path.Combine(Path.GetFullPath(clientRoot), ".build.info");
        if (!File.Exists(buildInfoPath))
        {
            throw new FileNotFoundException("The Forever client .build.info file is required to seal a batch.", buildInfoPath);
        }

        string[] lines = File.ReadAllLines(buildInfoPath);
        if (lines.Length < 2) throw new InvalidDataException("The Forever client .build.info has no active product row.");
        string[] headers = lines[0].Split('|').Select(static header => header.Split('!')[0]).ToArray();
        int activeIndex = Array.IndexOf(headers, "Active");
        int versionIndex = Array.IndexOf(headers, "Version");
        int productIndex = Array.IndexOf(headers, "Product");
        if (activeIndex < 0 || versionIndex < 0 || productIndex < 0)
        {
            throw new InvalidDataException("The Forever client .build.info is missing Active, Version, or Product.");
        }

        string[][] activeRows = lines.Skip(1).Where(static line => !string.IsNullOrWhiteSpace(line))
            .Select(static line => line.Split('|'))
            .Where(fields => fields.Length > Math.Max(activeIndex, Math.Max(versionIndex, productIndex)) &&
                             fields[activeIndex] == "1" &&
                             StartupClientVersion.IsForeverProduct(fields[productIndex]))
            .ToArray();
        if (activeRows.Length != 1)
        {
            throw new InvalidDataException($"The Forever client .build.info has {activeRows.Length} active Forever product rows; exactly one is required.");
        }

        string product = activeRows[0][productIndex];
        string version = activeRows[0][versionIndex];
        string[] parts = version.Split('.');
        if (!StartupClientVersion.IsForeverProduct(product) ||
            parts.Length < 2 || !int.TryParse(parts[^1], out int build) || build <= 0)
        {
            throw new InvalidDataException(
                $"Batch sealing requires a recognized Forever product and a valid Build in .build.info; found '{product}' Version '{version}'.");
        }

        return (product, build);
    }

    private static JsonArray ToJsonPairs(IEnumerable<(int X, int Y)> pairs)
    {
        JsonArray result = [];
        foreach ((int x, int y) in pairs) result.Add(new JsonArray(x, y));
        return result;
    }

    private static (string RelativePath, string Sha256) WriteContentAddressedEvidence(
        string cacheDirectory, string prefix, string suffix, byte[] bytes)
    {
        string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string relativePath = $"coverage/{prefix}{sha256}{suffix}";
        WriteImmutableEvidence(cacheDirectory, relativePath, bytes, sha256);
        return (relativePath, sha256);
    }

    private static void WriteImmutableEvidence(string cacheDirectory, string relativePath,
        byte[] bytes, string expectedSha256)
    {
        string cacheRoot = Path.GetFullPath(cacheDirectory);
        if (Path.IsPathRooted(relativePath) || relativePath.Contains('\\'))
        {
            throw new InvalidDataException($"WDT evidence path is not a canonical relative path: {relativePath}");
        }
        string fullPath = Path.GetFullPath(Path.Combine(cacheRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsSameOrChild(fullPath, cacheRoot))
        {
            throw new InvalidDataException($"WDT evidence path escapes the cache directory: {relativePath}");
        }

        string directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException($"WDT evidence directory is a reparse point: {directory}");
        }
        if (File.Exists(fullPath))
        {
            if (HashFile(fullPath).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)) return;
            throw new InvalidDataException($"Content-addressed WDT evidence path already contains different data: {fullPath}");
        }

        string temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            try
            {
                File.Move(temporary, fullPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(fullPath) &&
                                     HashFile(fullPath).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(temporary);
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void WriteTextAtomically(string path, string value) =>
        WriteBytesAtomically(path, Encoding.UTF8.GetBytes(value));

    private static void WriteBytesAtomically(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static BatchState CreateState(ForeverGeometryBatchRequest request, string inputRoot,
        string outputRoot, string dnmRoot, string signature, IReadOnlyList<AdtCoordinate> adts) => new()
    {
        Format = StateFormat,
        RequestSignature = signature,
        Status = "pending",
        MapId = request.MapId,
        AdtMinX = request.AdtMinX,
        AdtMinY = request.AdtMinY,
        AdtMaxX = request.AdtMaxX,
        AdtMaxY = request.AdtMaxY,
        AdtSelectionMode = request.AdtList is null ? "rectangle" : "explicit_list",
        RequestedAdts = adts.Select(static adt => new[] { adt.X, adt.Y }).ToArray(),
        InputDirectory = inputRoot,
        OutputDirectory = outputRoot,
        DnmOutputDirectory = dnmRoot,
        Continent = request.Continent,
        AgentRadius = request.AgentRadius,
        AgentMaxClimb = request.AgentMaxClimb,
        WalkableSlope = request.WalkableSlope,
        PaddingYards = request.PaddingYards,
        MinWorldZ = request.MinWorldZ,
        SourceTasks = adts.Select(adt => new BatchSourceTask { AdtX = adt.X, AdtY = adt.Y }).ToList(),
        TileTasks = [],
        TargetTiles = [],
        UpdatedUtc = DateTimeOffset.UtcNow,
    };

    private static void ValidateRequest(ForeverGeometryBatchRequest request)
    {
        if (request.MapId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Batch MapID must be non-negative.");
        }

        if (request.AdtList is null &&
            (request.AdtMinX < 0 || request.AdtMinY < 0 || request.AdtMaxX >= 64 || request.AdtMaxY >= 64 ||
             request.AdtMinX > request.AdtMaxX || request.AdtMinY > request.AdtMaxY ||
             (long)(request.AdtMaxX - request.AdtMinX + 1) * (request.AdtMaxY - request.AdtMinY + 1) > 4096))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Batch ADT range must be an explicit rectangle inside the 0..63 grid.");
        }

        if (request.AdtList is { } adtList &&
            (adtList.Count is < 1 or > 4096 || adtList.Any(static adt => adt.X is < 0 or >= 64 || adt.Y is < 0 or >= 64) ||
             adtList.Distinct().Count() != adtList.Count))
        {
            throw new ArgumentException("Explicit ADT list must contain 1..4096 unique coordinates in the 0..63 grid.", nameof(request));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(request.InputDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OutputDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DnmOutputDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Continent);
        if (request.Workers is < 1 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Batch workers must be between 1 and 16.");
        }
        if (!float.IsFinite(request.AgentRadius) || request.AgentRadius < 0 ||
            !float.IsFinite(request.AgentMaxClimb) || request.AgentMaxClimb < 0 ||
            !float.IsFinite(request.PaddingYards) || request.PaddingYards < 0 ||
            !float.IsFinite(request.WalkableSlope) || request.WalkableSlope is < 0 or > 90 ||
            request.MinWorldZ.HasValue && !float.IsFinite(request.MinWorldZ.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Batch bake settings must be finite and within supported ranges.");
        }

        if (request.PaddingYards != TileGeometryExtractor.PaddingYd)
        {
            throw new InvalidOperationException(
                $"Forever runtime supports only fixed padding {TileGeometryExtractor.PaddingYd}; custom --padding-yards values are rejected.");
        }

        if (request.TargetTiles is { Count: > 0 } && request.TargetTiles.Distinct().Count() != request.TargetTiles.Count)
        {
            throw new ArgumentException("Explicit target Detour tiles must be unique.", nameof(request));
        }
    }

    private static AdtCoordinate[] EnumerateAdts(ForeverGeometryBatchRequest request) =>
        request.AdtList is not null
            ? request.AdtList.OrderBy(static adt => adt.Y).ThenBy(static adt => adt.X).ToArray()
            : (from y in Enumerable.Range(request.AdtMinY, request.AdtMaxY - request.AdtMinY + 1)
               from x in Enumerable.Range(request.AdtMinX, request.AdtMaxX - request.AdtMinX + 1)
               select new AdtCoordinate(x, y)).ToArray();

    private static string ResolveInputPath(string root, int mapId, AdtCoordinate adt)
    {
        string fileName = $"map{mapId:D4}_adt{adt.X:D2}_{adt.Y:D2}.rawgeo.json";
        string folder = $"adt{adt.X:D2}_{adt.Y:D2}";
        string[] candidates =
        [
            Path.Combine(root, fileName),
            Path.Combine(root, folder, "raw-geometry", fileName),
            Path.Combine(root, folder, fileName),
            Path.Combine(root, "raw-geometry", fileName),
        ];
        string? match = candidates.FirstOrDefault(File.Exists);
        return match is not null
            ? Path.GetFullPath(match)
            : throw new FileNotFoundException($"Missing explicitly requested rawgeo for MapID {mapId} ADT ({adt.X},{adt.Y}) under {root}.");
    }

    private static void ReconcileTileTasks(BatchState state, IReadOnlyCollection<(int X, int Z)> targetTiles,
        string outputRoot, string dnmRoot)
    {
        HashSet<(int X, int Z)> expected = targetTiles.ToHashSet();
        foreach (BatchTileTask stale in state.TileTasks.Where(item => !expected.Contains((item.TileX, item.TileZ))))
        {
            stale.Status = "failed";
            stale.FailureReason = "Tile no longer belongs to the explicit target set.";
            stale.SourceSetHash = "";
            DeleteOwnedFile(stale.GeometryOutputPath, Path.Combine(outputRoot, "tiles"));
            DeleteOwnedFile(stale.DnmOutputPath, dnmRoot);
        }

        state.TileTasks = state.TileTasks.Where(item => expected.Contains((item.TileX, item.TileZ))).ToList();
        foreach ((int x, int z) in targetTiles)
        {
            if (!state.TileTasks.Any(item => item.TileX == x && item.TileZ == z))
            {
                state.TileTasks.Add(new BatchTileTask { TileX = x, TileZ = z });
            }
        }
    }

    private static void WriteSelectedManifest(string dnmRoot, BatchState state,
        ForeverNavmeshBakeProfile profile, DnmSetVerification verification)
    {
        BakedTileRecord[] records = verification.Tiles.Select(record =>
        {
            BatchTileTask task = state.TileTasks.Single(item => item.TileX == record.DtTileX && item.TileZ == record.DtTileZ);
            return record with
            {
                TerrainTriangles = task.TerrainTriangles,
                CollisionTriangles = task.CollisionTriangles,
                LiquidTriangles = task.LiquidTriangles,
            };
        }).ToArray();
        GeometrySourceRecord[] sources = state.SourceTasks.OrderBy(static task => task.AdtY)
            .ThenBy(static task => task.AdtX).Select(ToSourceRecord).ToArray();
        JsonArray emptyTiles = [];
        foreach (BatchTileTask task in state.TileTasks.Where(static task => task.Status == "empty")
                     .OrderBy(static task => task.TileX).ThenBy(static task => task.TileZ))
        {
            if (!task.EmptyNavmeshVerified || string.IsNullOrWhiteSpace(task.GeometrySha256) ||
                !File.Exists(task.GeometryOutputPath) || HashFile(task.GeometryOutputPath) != task.GeometrySha256 ||
                !IsSha256(task.SourceSetHash) || task.SourceAdts.Length == 0 ||
                task.SourceAdts.Length != task.SourceSha256s.Length || task.SourceSha256s.Any(hash => !IsSha256(hash)) ||
                task.TerrainTriangles + task.CollisionTriangles + task.LiquidTriangles <= 0)
            {
                throw new InvalidDataException($"Empty tile task ({task.TileX},{task.TileZ}) has no verified geometry/source evidence.");
            }

            JsonObject payload = new()
            {
                ["format"] = ForeverNavmeshCacheManifest.EmptyNavmeshEvidenceFormat,
                ["result"] = "completed_no_walkable_polygons",
                ["client_product"] = profile.ClientProduct,
                ["client_build"] = profile.ClientBuild,
                ["map_id"] = state.MapId,
                ["dt_tile_x"] = task.TileX,
                ["dt_tile_z"] = task.TileZ,
                ["settings_hash"] = profile.SettingsHash,
                ["dotrecast_version"] = profile.DotRecastVersion,
                ["geometry_export_version"] = profile.GeometryExportVersion,
                ["raw_geometry_format"] = profile.RawGeometryFormat,
                ["polygon_count"] = 0,
                ["geometry_sha256"] = task.GeometrySha256,
                ["source_set_sha256"] = task.SourceSetHash,
                ["source_adts_xy"] = JsonSerializer.SerializeToNode(task.SourceAdts, JsonOptions),
                ["source_sha256s"] = JsonSerializer.SerializeToNode(task.SourceSha256s, JsonOptions),
                ["terrain_triangles"] = task.TerrainTriangles,
                ["collision_triangles"] = task.CollisionTriangles,
                ["liquid_triangles"] = task.LiquidTriangles,
            };
            byte[] payloadBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            string evidenceSha = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
            string evidenceFile = $"{ForeverNavmeshCacheManifest.EmptyNavmeshEvidencePathPrefix}" +
                                  $"{task.TileX}-{task.TileZ}-{evidenceSha}.json";
            WriteImmutableEvidence(dnmRoot, evidenceFile, payloadBytes, evidenceSha);
            emptyTiles.Add(new JsonObject
            {
                ["evidence_file"] = evidenceFile,
                ["evidence_sha256"] = evidenceSha,
                ["evidence"] = payload.DeepClone(),
            });
        }

        int[][] completedTilePairs = state.TileTasks.OrderBy(static task => task.TileX)
            .ThenBy(static task => task.TileZ)
            .Select(static task => new[] { task.TileX, task.TileZ }).ToArray();
        var manifest = new
        {
            format = ForeverNavmeshCacheManifest.Format,
            client_product = profile.ClientProduct,
            client_build = profile.ClientBuild,
            data_set_id = profile.DataSetIdentity,
            settings_hash = profile.SettingsHash,
            map_id = state.MapId,
            continent = profile.Continent,
            scope = "explicit_adt_and_tile_set",
            complete_for_requested_sources_and_tiles = true,
            complete_for_continent = false,
            publishable_as_continent_cache = false,
            source_adts = sources,
            coverage_provenance = "explicit_request_set",
            batch_state_file = Path.Combine(state.OutputDirectory, "batch-state.json"),
            bake_settings = new
            {
                agent_radius = profile.AgentRadius,
                agent_max_climb = profile.AgentMaxClimb,
                walkable_slope = profile.WalkableSlope,
                min_world_z = profile.MinWorldZ,
                cell_size = NavmeshSettings.CellSize,
                cell_height = NavmeshSettings.CellHeight,
                tile_world_size = NavmeshSettings.TileWorldSize,
                verts_per_poly = NavmeshSettings.VertsPerPoly,
                format_version = NavmeshSettings.FormatVersion,
                dot_recast_version = profile.DotRecastVersion,
                padding_yards = profile.PaddingYards,
                geometry_export_version = profile.GeometryExportVersion,
                raw_geometry_format = profile.RawGeometryFormat,
            },
            query_verification = new
            {
                add_tile_count = verification.AddTileCount,
                cross_tile_link_count = verification.CrossTileLinkCount,
                height_query_succeeded = verification.HeightQuerySucceeded,
                path_succeeded = verification.ConnectedPathSucceeded,
                path_polygon_count = verification.PathPolyCount,
            },
            coverage = new
            {
                expected_tile_indices = completedTilePairs,
                completed_tile_indices = completedTilePairs,
            },
            tiles = records,
            empty_navmesh_tiles = emptyTiles,
            tile_bake_overrides = state.TileTasks.Where(static task => task.ContourSimplificationErrorOverride.HasValue)
                .Select(static task => new
                {
                    dt_tile_x = task.TileX,
                    dt_tile_z = task.TileZ,
                    reason = "rcBuildContours_bad_outline",
                    max_simplification_error = task.ContourSimplificationErrorOverride!.Value,
                    partition = task.PartitionOverride,
                    contour_flags = task.ContourFlagsOverride,
                    collision_excluded = task.CollisionExcludedFromBake,
                    baseline_max_simplification_error = NavmeshSettings.MaxSimplificationError,
                }).ToArray(),
        };
        WriteTextAtomically(Path.Combine(dnmRoot, "manifest.json"), JsonSerializer.Serialize(manifest, JsonOptions));
    }

    private static DnmSetVerification VerifyBatchDnmSet(string dnmRoot,
        IReadOnlyCollection<(int X, int Z)> bakedTiles)
    {
        if (bakedTiles.Count > 0)
        {
            return ForeverGeometryBakeVerifier.VerifyDnmFiles(dnmRoot, bakedTiles);
        }
        string[] files = Directory.EnumerateFiles(dnmRoot, "*.dnm").ToArray();
        if (files.Length > 0)
        {
            throw new InvalidDataException($"No target tile produced a navmesh, but DNM files remain: {string.Join(',', files.Select(Path.GetFileName))}.");
        }
        return new DnmSetVerification(0, 0, 0, false, false, 0, []);
    }

    private static ForeverGeometryTile ReadTileGeometry(string path) =>
        JsonSerializer.Deserialize<ForeverGeometryTile>(File.ReadAllText(path), JsonOptions)
        ?? throw new InvalidDataException($"Cached tile geometry is empty or malformed: {path}");

    private static void ValidateTileGeometryIdentity(ForeverGeometryTile tile, int mapId,
        int tileX, int tileZ, string product, int build, IReadOnlyCollection<BatchSourceTask> contributors)
    {
        if (tile.MapId != mapId || tile.DtTileX != tileX || tile.DtTileZ != tileZ ||
            !tile.ClientProduct.Equals(product, StringComparison.OrdinalIgnoreCase) || tile.ClientBuild != build ||
            tile.TileCounts.TerrainTriangles + tile.TileCounts.CollisionTriangles + tile.TileCounts.LiquidTriangles <= 0)
        {
            throw new InvalidDataException($"Tile geometry identity or raw geometry is invalid for ({tileX},{tileZ}).");
        }

        Dictionary<(int X, int Y), string> expectedSources = contributors.ToDictionary(
            static source => (source.AdtX, source.AdtY), static source => source.InputSha256);
        if (tile.SourceAdtsXY.Length != tile.SourceSha256s.Length ||
            tile.SourceAdtsXY.Length != expectedSources.Count ||
            tile.SourceAdtsXY.Select(static pair => (pair[0], pair[1])).Distinct().Count() != expectedSources.Count)
        {
            throw new InvalidDataException($"Tile geometry source ADT list is incomplete or duplicated for ({tileX},{tileZ}).");
        }
        for (int i = 0; i < tile.SourceAdtsXY.Length; i++)
        {
            int[] pair = tile.SourceAdtsXY[i];
            if (pair is not { Length: 2 } || !expectedSources.TryGetValue((pair[0], pair[1]), out string? expectedHash) ||
                !expectedHash.Equals(tile.SourceSha256s[i], StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Tile geometry source ADT/hash identity is invalid for ({tileX},{tileZ}).");
            }
        }
    }

    private static GeometrySourceRecord ToSourceRecord(BatchSourceTask task) => new(
        [task.AdtX, task.AdtY], Path.GetFileName(task.InputPath), task.InputSha256,
        task.Counts ?? throw new InvalidDataException($"Source ADT ({task.AdtX},{task.AdtY}) has no validated geometry counts."));

    private static NavmeshBakeOptions CreateOptions(ForeverGeometryBatchRequest request) => new()
    {
        AgentRadius = request.AgentRadius,
        AgentMaxClimb = request.AgentMaxClimb,
        WalkableSlope = request.WalkableSlope,
        MinWorldZ = request.MinWorldZ.HasValue
            ? new Dictionary<string, float?> { [request.Continent] = request.MinWorldZ.Value }
            : [],
    };

    private static string ComputeRequestSignature(ForeverGeometryBatchRequest request, string inputRoot, string dnmRoot,
        IReadOnlyList<AdtCoordinate> expectedAdts)
    {
        string tileSignature = request.TargetTiles is null
            ? "inferred"
            : string.Join(';', request.TargetTiles.OrderBy(static tile => tile.X).ThenBy(static tile => tile.Z)
                .Select(static tile => $"{tile.X},{tile.Z}"));
        string adtSignature = string.Join(';', expectedAdts.Select(static adt => $"{adt.X},{adt.Y}"));
        string value = string.Join('|', StateFormat, request.MapId,
            request.AdtList is null ? "rectangle" : "explicit_list", adtSignature,
            request.AdtMinX, request.AdtMinY, request.AdtMaxX, request.AdtMaxY, inputRoot, dnmRoot, request.Continent,
            request.AgentRadius.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            request.AgentMaxClimb.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            request.WalkableSlope.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            request.PaddingYards.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            request.MinWorldZ?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "<none>", tileSignature,
            NavmeshSettings.FormatVersion, typeof(NavmeshPathfinder).Assembly.GetName().Version?.ToString() ?? "0");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private static void WriteDnmAtomically(string path, DtMeshData data)
    {
        string temporary = path + ".partial";
        if (File.Exists(temporary)) File.Delete(temporary);
        using (FileStream stream = File.Create(temporary))
        using (BinaryWriter writer = new(stream))
        {
            new DtMeshDataWriter().Write(writer, data, RcByteOrder.LITTLE_ENDIAN, false);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private static void EnsureOnlyOwnedDnmFiles(BatchState state, string dnmRoot)
    {
        HashSet<string> owned = state.TileTasks.Select(task => Path.GetFullPath(
                string.IsNullOrWhiteSpace(task.DnmOutputPath)
                    ? Path.Combine(dnmRoot, $"tile_{task.TileX}_{task.TileZ}.dnm")
                    : task.DnmOutputPath))
            .Where(path => string.Equals(Path.GetDirectoryName(path), dnmRoot, StringComparison.OrdinalIgnoreCase))
            .Select(static path => Path.GetFileName(path)!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] actual = Directory.EnumerateFiles(dnmRoot, "*.dnm").Select(Path.GetFileName)
            .Where(static name => name is not null).Cast<string>().ToArray();
        if (actual.Any(name => !owned.Contains(name)))
        {
            throw new IOException("DNM output contains files not owned by this batch state; choose a clean directory or remove only the unowned files.");
        }
    }

    private static void RemoveOwnedOutputs(BatchState state, string outputRoot, string dnmRoot)
    {
        foreach (BatchTileTask task in state.TileTasks)
        {
            DeleteOwnedFile(string.IsNullOrWhiteSpace(task.GeometryOutputPath)
                ? Path.Combine(outputRoot, "tiles", $"tile_{task.TileX}_{task.TileZ}.geometry.json")
                : task.GeometryOutputPath, Path.Combine(outputRoot, "tiles"));
            DeleteOwnedFile(string.IsNullOrWhiteSpace(task.DnmOutputPath)
                ? Path.Combine(dnmRoot, $"tile_{task.TileX}_{task.TileZ}.dnm")
                : task.DnmOutputPath, dnmRoot);
        }
        DeleteOwnedFile(Path.Combine(dnmRoot, "manifest.json"), dnmRoot);
        DeleteOwnedFile(Path.Combine(dnmRoot, ForeverNavmeshCacheManifest.WdtCoverageEvidenceRelativePath
            .Replace('/', Path.DirectorySeparatorChar)), Path.Combine(dnmRoot, "coverage"));
    }

    private static void DeleteOwnedFile(string? path, string expectedDirectory)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string full = Path.GetFullPath(path);
        if (string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(expectedDirectory), StringComparison.OrdinalIgnoreCase) && File.Exists(full))
        {
            File.Delete(full);
        }
    }

    private static void SaveState(string path, BatchState state)
    {
        string fullPath = Path.GetFullPath(path);
        lock (StateSaveLocks.GetOrAdd(fullPath, static _ => new object()))
        {
            SaveStateLocked(fullPath, state);
        }
    }

    private static void SaveStateLocked(string fullPath, BatchState state)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool terminal = state.Status is "failed" or "succeeded";
        if (!terminal && LastStateSaveUtc.TryGetValue(fullPath, out DateTimeOffset lastSave) &&
            now - lastSave < StateCheckpointInterval)
        {
            return;
        }

        state.UpdatedUtc = now;
        string temporary = fullPath + ".partial";
        string serialized = JsonSerializer.Serialize(state, JsonOptions);
        Exception? lastError = null;
        int[] delaysMilliseconds = [0, 100, 250, 500, 1000];
        foreach (int delay in delaysMilliseconds)
        {
            if (delay > 0) Thread.Sleep(delay);
            try
            {
                File.WriteAllText(temporary, serialized);
                File.Move(temporary, fullPath, overwrite: true);
                LastStateSaveUtc[fullPath] = DateTimeOffset.UtcNow;
                return;
            }
            catch (IOException ex)
            {
                lastError = ex;
            }
            catch (UnauthorizedAccessException ex)
            {
                lastError = ex;
            }
        }

        throw new IOException($"Could not save batch checkpoint '{fullPath}' after retries.", lastError);
    }

    private static void RecordFailedBatch(string statePath, BatchState state, string outputRoot,
        string dnmRoot, Stopwatch totalTimer, long peakWorkingSet, string failure)
    {
        totalTimer.Stop();
        state.Status = "failed";
        state.FailureReason = failure;
        state.FailedTaskCount = state.SourceTasks.Count(static task => task.Status == "failed") +
                                state.TileTasks.Count(static task => task.Status == "failed");
        state.ElapsedMilliseconds = totalTimer.ElapsedMilliseconds;
        state.PeakSampledWorkingSetBytes = Math.Max(peakWorkingSet, ReadWorkingSet());
        state.OutputFileCount = Directory.EnumerateFiles(outputRoot, "*", SearchOption.AllDirectories).LongCount() +
                                Directory.EnumerateFiles(dnmRoot, "*", SearchOption.AllDirectories).LongCount();
        state.DiskBytes = SumFileBytes(outputRoot) + SumFileBytes(dnmRoot);
        state.UpdatedUtc = DateTimeOffset.UtcNow;
        SaveState(statePath, state);
    }

    private static string HashFile(string path) =>
        HashFileStreaming(path);

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static string HashFileStreaming(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static long ReadWorkingSet()
    {
        using Process process = Process.GetCurrentProcess();
        return process.WorkingSet64;
    }

    private static long SumFileBytes(string directory) => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Sum(static file => new FileInfo(file).Length);

    private static void EnsureDisjointDirectories(params string[] directories)
    {
        string[] full = directories.Select(Path.GetFullPath).ToArray();
        for (int i = 0; i < full.Length; i++)
        {
            for (int j = i + 1; j < full.Length; j++)
            {
                if (IsSameOrChild(full[i], full[j]) || IsSameOrChild(full[j], full[i]))
                {
                    throw new ArgumentException("Batch input, state/output, and DNM directories must be distinct and non-nested.");
                }
            }
        }
    }

    private static bool IsSameOrChild(string path, string parent)
    {
        string relative = Path.GetRelativePath(parent, path);
        return relative == "." || !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private sealed class IntPairComparer : IEqualityComparer<int[]>
    {
        public static readonly IntPairComparer Instance = new();
        public bool Equals(int[]? left, int[]? right) => left is not null && right is not null && left.Length == 2 && right.Length == 2 && left[0] == right[0] && left[1] == right[1];
        public int GetHashCode(int[] value) => HashCode.Combine(value[0], value[1]);
    }

    private sealed class BatchState
    {
        public string Format { get; set; } = "";
        public string RequestSignature { get; set; } = "";
        public string Status { get; set; } = "pending";
        public int MapId { get; set; }
        public int AdtMinX { get; set; }
        public int AdtMinY { get; set; }
        public int AdtMaxX { get; set; }
        public int AdtMaxY { get; set; }
        public string AdtSelectionMode { get; set; } = "rectangle";
        public int[][] RequestedAdts { get; set; } = [];
        public int[][] ExpectedTiles { get; set; } = [];
        public string InputDirectory { get; set; } = "";
        public string OutputDirectory { get; set; } = "";
        public string DnmOutputDirectory { get; set; } = "";
        public string Continent { get; set; } = "";
        public string? ClientProduct { get; set; }
        public int ClientBuild { get; set; }
        public string? SettingsHash { get; set; }
        public float AgentRadius { get; set; }
        public float AgentMaxClimb { get; set; }
        public float WalkableSlope { get; set; }
        public float PaddingYards { get; set; }
        public float? MinWorldZ { get; set; }
        public List<BatchSourceTask> SourceTasks { get; set; } = [];
        public List<BatchTileTask> TileTasks { get; set; } = [];
        public int[][] TargetTiles { get; set; } = [];
        public string? FailureReason { get; set; }
        public DnmSetVerification? Verification { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public long PeakSampledWorkingSetBytes { get; set; }
        public long OutputFileCount { get; set; }
        public long DiskBytes { get; set; }
        public int FailedTaskCount { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
    }

    private sealed class BatchSourceTask
    {
        public int AdtX { get; set; }
        public int AdtY { get; set; }
        public string Status { get; set; } = "pending";
        public int AttemptCount { get; set; }
        public string InputPath { get; set; } = "";
        public string InputSha256 { get; set; } = "";
        public string ClientProduct { get; set; } = "";
        public int ClientBuild { get; set; }
        public string ConfigHash { get; set; } = "";
        public GeometryCounts? Counts { get; set; }
        public int[][] ContributingTiles { get; set; } = [];
        public int[][] IndependentlyExpectedTiles { get; set; } = [];
        public string[] OutputFiles { get; set; } = [];
        public string? FailureReason { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public long PeakSampledWorkingSetBytes { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
    }

    private sealed class BatchTileTask
    {
        public int TileX { get; set; }
        public int TileZ { get; set; }
        public string ClientProduct { get; set; } = "";
        public int ClientBuild { get; set; }
        public string Status { get; set; } = "pending";
        public int AttemptCount { get; set; }
        public int[][] SourceAdts { get; set; } = [];
        public string[] SourceSha256s { get; set; } = [];
        public string SourceSetHash { get; set; } = "";
        public string ConfigHash { get; set; } = "";
        public string GeometryOutputPath { get; set; } = "";
        public string GeometrySha256 { get; set; } = "";
        public string DnmOutputPath { get; set; } = "";
        public string DnmSha256 { get; set; } = "";
        public bool EmptyNavmeshVerified { get; set; }
        public int TerrainTriangles { get; set; }
        public int CollisionTriangles { get; set; }
        public int LiquidTriangles { get; set; }
        public bool DnmReadbackSucceeded { get; set; }
        public bool HeightQuerySucceeded { get; set; }
        public bool ConnectedPathSucceeded { get; set; }
        public float? ContourSimplificationErrorOverride { get; set; }
        public string? PartitionOverride { get; set; }
        public int? ContourFlagsOverride { get; set; }
        public bool CollisionExcludedFromBake { get; set; }
        public int CrossTileLinkCount { get; set; }
        public string? FailureReason { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public long PeakSampledWorkingSetBytes { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
    }
}
