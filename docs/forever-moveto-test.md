# Forever regional MoveTo test

The regional test uses an explicitly pinned Forever navmesh pack and does not
mark restricted combat data ready. It checks live position, direction, clock,
movement flags, route coverage, floor height and movement bindings separately.
It stops on an invalid/stale frame, changed map, lost focus, or missing movement.
This is a short attended test, limited to destinations 5–15 yards away and
20 seconds. Mesh-derived height alone does not prove the selected floor.

For the local Silverpine pack prepared in this workspace, run from `BaoServer`:

```powershell
dotnet run --project ..\CoreTests\CoreTests.csproj -c Release -- moveto forward 8
dotnet run --project ..\CoreTests\CoreTests.csproj -c Release -- moveto world 1297 1063 0
```

The tester automatically loads `moveto-region.json` and `moveto-windows.json`
from the current directory when present. `world <x> <y> 0` samples the terrain
height from the verified navmesh; a non-zero Z remains an explicit height.
`map <x> <y>` also samples its height from the navmesh. Add `--dry-run` to check
the route without sending input. Add `--region <file>` or
`--input-settings <file>` to override the local defaults. The actual test requests the addon's
official binding refresh; the input backend enters its configured slash command after checking
that chat is open. It verifies the four movement bindings and uses them
for navigation. Ctrl+C stops it. The local pack excludes the tiles listed in
`tmp/silverpine-wowf-70790/omitted-tiles.txt`, and is not a continent pack.
The pack and local configuration are generated data, not distributed assets.

`moveto-windows.json` explicitly selects the original Windows message backend.
The test otherwise defaults to its own process's saved input backend, which may differ
from the running application's selection. To use an existing backend file,
add `--input-settings <path-to-input-backend.json>`. An HID settings file has
the form `{"Backend":"Hid","Port":"COMn"}` with the actual CDC port substituted.
The ESP32-S3 HID firmware's USB-OTG connection must be present; a programming
UART connection alone is not evidence of a usable HID device. Do not assume
the `COMn` value from another machine. The Windows message backend may not
trigger the game's binding refresh, in which case the test fails before moving.
