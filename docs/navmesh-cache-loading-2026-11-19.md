# Forever navmesh cache preparation

The runtime uses the configured DataConfig Root, not the raw bake folders under
E:\wow-navmesh. On this workstation the installed caches are:

- D:\work\business\wowespidf\Json\PathInfo\navmesh\forever\Azeroth\8c4be9e9
- D:\work\business\wowespidf\Json\PathInfo\navmesh\forever\Kalimdor\b2a0aa91

The previous bot-start warmup visited every installed continent in MapID order.
Runtime validation opened, SHA-256 hashed and deserialized every DNM, even though
NavmeshTileCache repeats hash/header checks on the actual bytes it loads. Shared
query/coverage locks made a Kalimdor request wait behind Azeroth preparation.
The reported session took 13.9 + 18.4 seconds; a slower target disk can take longer.

Normal bot activation now leaves unrelated continents alone. The first query
validates only its continent's index: product/build/settings, exact tile sets,
WDT coverage proof and empty-tile evidence. DNM file reads, hash verification and
header checks occur only for tiles requested near the query. Missing, corrupt or
misidentified tiles remain unusable and are never classified as verified empty.
Unlisted DNM files cannot be queued by the certified tile cache. Publication and
explicit offline full validation retain their complete file/hash/header checks.

The runtime logs the absolute cache path and index preparation time. No geometry,
settings hash, pinned build or installed asset was changed.

Read-only comparison on the same machine (filesystem cache state uncontrolled):

| Continent | Previous full validation | Index validation | Baked tiles |
| --- | ---: | ---: | ---: |
| Azeroth | 6569 ms | 583 ms | 11776 |
| Kalimdor | 7067 ms | 349 ms | 15798 |

Validation passed:

- Release build of BaoServer and CoreTests.
- `CoreTests navmesh-cache`: no DNM access during index preparation (exclusive
  file lock), valid tile loading, rejection of missing/corrupt tiles and wrong
  coordinate headers, build identity and WDT proof validation.
- `CoreTests p45`: complete existing client identity/cache/geometry regressions,
  including regional index parity and operator-pin/source-set enforcement.

To repeat the read-only timing comparison:

```powershell
dotnet run --project CoreTests/CoreTests.csproj -c Release -- navmesh-cache `
  D:\work\business\wowespidf\Json\PathInfo\navmesh\forever\Azeroth\8c4be9e9 `
  D:\work\business\wowespidf\Json\PathInfo\navmesh\forever\Kalimdor\b2a0aa91
```

The currently running server retains its previously loaded assemblies until
restarted. Target-machine speed must be confirmed after deploying this build.
