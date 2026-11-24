# Forever Bar Probe

Visual probe module of DataToColor for Forever interface 16001. It passes current
health and power values directly to StatusBar, without inspecting secret values.
Drag the dark panel by its background; `/fhprobe` toggles it. Target bar is hidden
when there is no target. A fourth bar shows pet health when a pet exists. Bars are 240 UI units wide; actual physical pixels depend
on UI scale. The panel resets to the upper-left corner, below the pixel strip, on reload.

To measure a saved screenshot, install Pillow (`python -m pip install Pillow`)
and specify the full visible bar interior in physical screenshot coordinates:

```
python Utilities/ForeverBarProbe/measure.py screenshot.png --bar health --rect X Y WIDTH HEIGHT
```

Use `--bar power` or `--bar target` for the other colors. The result is a rough
percentage, not an exact amount. Record rectangle, screenshot resolution and UI
scale. Ensure the whole bar is visible, the correct target is selected, no panel
covers it, and the game is rendering fresh frames. Zero fill and a missing or stale
bar cannot be distinguished by color alone. The script is an offline experiment;
it does not read game memory, capture the screen, or drive the bot.

The project's C# reader can also be checked against all three bars in one image:

```
dotnet run --project CoreTests/CoreTests.csproj -- probe-screenshot IMAGE HP_X HP_Y HP_W HP_H POWER_X POWER_Y POWER_W POWER_H TARGET_X TARGET_Y TARGET_W TARGET_H
```

Coordinates are physical pixels in the image, and each rectangle must describe
the entire interior of its bar. An invalid bar reports `unknown` and returns a
nonzero exit code. These values are unverified: image freshness, panel identity,
and target identity are not established by this command. In particular, an
apparently empty gray region alone does not prove that the target bar is visible.
Live DXGI/WGC capture can produce unverified visual observations when the
existing frame initialization has saved a probe calibration. Markers are
checked on every capture, and observations expire after one second. A sample
requires a valid same-image addon frame and a stable observed target identifier
for at least 150 ms before exposing the target bar. Switching or losing the
target and an invalid frame clear the target observation on the next capture.
The identifier is compressed and may collide, and a valid screen capture does
not prove the bar has updated. Restricted player, resource, target and pet percentages can use these estimates as decision inputs. Pet estimates require a valid addon frame and a living pet flag; missing or stale observations remain unknown and cannot trigger healing.
Current restricted-data failures can prevent the existing frame initialization
from finishing; the visual observations do not resolve that problem.

Test with changing health and power, multiple targets and no target; compare the
visible fill and measured percentage, and check errors in BugSack. Future work must
explicitly handle stale and invalid readings and confirm actual client behavior.

The module is included by the project's Classic TOC and is guarded so that it
only runs on Forever. `/fhprobe` toggles the panel. Capture distant and nearby
live targets and a corpse. Unknown or restricted data is not zero.
