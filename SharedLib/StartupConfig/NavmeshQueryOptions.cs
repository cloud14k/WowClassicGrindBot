using System;
using System.Collections.Generic;

namespace SharedLib;

/// <summary>
/// Query-time navmesh parameters, bound from configuration (section
/// <see cref="Position"/>). None of these affect the baked tiles, so changing
/// them needs no rebake and does not enter the settings hash.
/// </summary>
public sealed class NavmeshQueryOptions
{
    public const string Position = "Navmesh:Query";

    /// <summary>
    /// Optional explicit pin to a previously baked Forever client build. The
    /// selected cache is still fully validated against its own content-hash
    /// manifest and all tile/coverage evidence. Leave unset to require the
    /// currently running client's exact build.
    /// </summary>
    public int? ForeverCacheBuildOverride { get; set; }

    /// <summary>
    /// Optional per-continent build pins. These take precedence over the global
    /// override, allowing a newly available continent to use the active client
    /// build while retaining validated older caches for other continents.
    /// </summary>
    public Dictionary<string, int> ForeverCacheBuildOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Explicit local pilot opt-in. The operator pins a verified regional
    /// manifest and its source/target sets in configuration. Null retains the
    /// complete-continent WDT gate; a region never becomes a continent pack.
    /// </summary>
    public ForeverNavmeshRegionOptions? ForeverRegion { get; set; }

    /// <summary>Distance interior corners are pushed off boundary walls, yards. 0 disables the push.</summary>
    public float EdgeMargin { get; set; } = 1.5f;

    /// <summary>Catmull-Rom spline point spacing, yards. 0 restores the fixed per-segment subdivision.</summary>
    public float PathSpacing { get; set; } = 2.5f;

    /// <summary>Corridor band half-width loaded around the straight route, tiles.</summary>
    public int CorridorTiles { get; set; } = 2;

    /// <summary>Ceiling the widen-and-retry escalation may grow the band to, tiles.</summary>
    public int CorridorMaxTiles { get; set; } = 4;

    /// <summary>Widen the loaded band and retry when a search stalls short of the goal.</summary>
    public bool CorridorWiden { get; set; } = true;

    /// <summary>Skip widening when the route is shorter than the band - a stall there is geometry, not residency.</summary>
    public bool SkipWidenShortRoutes { get; set; } = true;

    /// <summary>Road-attractor core half-width, yards.</summary>
    public float RoadCore { get; set; } = 8f;
}

public sealed class ForeverNavmeshRegionOptions
{
    public int MapId { get; set; } = -1;
    public string Continent { get; set; } = "";
    public string ManifestSha256 { get; set; } = "";
    public int[][] SourceAdts { get; set; } = [];
    public int[][] Tiles { get; set; } = [];
}
