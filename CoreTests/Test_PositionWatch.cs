using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using Core;
using Game;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharedLib;
using SixLabors.ImageSharp.Advanced;

namespace CoreTests;

// Diagnostic only: read the position cells without publishing restricted frames
// to the production readers or declaring the whole addon state ready.
internal static class Test_PositionWatch
{
    public static void Run(ILogger logger, ILoggerFactory loggerFactory, bool useDxgi, string[] args)
    {
        Environment.ExitCode = 1;
        if (args.Length > 1 || (args.Length == 1 && (!int.TryParse(args[0], out int n) || n < 1 || n > 300)))
        {
            Console.WriteLine("Usage: position-watch [seconds: 1-300]");
            return;
        }
        int seconds = args.Length == 0 ? 30 : int.Parse(args[0]);
        if (!GameTestEnvironment.TryLoadFrameConfig(out DataFrame[] frames, out string reason) || frames.Length < 6)
        {
            Console.WriteLine($"Position: FAIL (frame configuration: {reason})");
            return;
        }
        if (!GameTestEnvironment.TryCreate(logger, loggerFactory, useDxgi, out var environment, out reason))
        {
            Console.WriteLine($"Position: FAIL ({reason})");
            return;
        }

        using (environment)
        {
            IWowScreen screen = environment.Services.GetRequiredService<IWowScreen>();
            IAddonDataProvider provider = environment.Services.GetRequiredService<IAddonDataProvider>();
            WorldMapAreaDB maps = environment.Services.GetRequiredService<WorldMapAreaDB>();
            screen.Enabled = true;
            Stopwatch elapsed = Stopwatch.StartNew();
            long lastAdvance = -1, nextPrint = 0;
            int lastClock = -1, advances = 0, samples = 0;
            Console.WriteLine("Read-only position watch. Move or turn manually; Ctrl+C stops. World height is unavailable.");
            while (elapsed.ElapsedMilliseconds < seconds * 1000L)
            {
                screen.Update();
                var image = screen.ScreenImage;
                bool InBounds(DataFrame f) => (uint)f.X < image.Width && (uint)f.Y < image.Height;
                if (InBounds(frames[0]) && InBounds(frames[^1]))
                {
                    var first = image.DangerousGetPixelRowMemory(frames[0].Y).Span[frames[0].X];
                    var last = image.DangerousGetPixelRowMemory(frames[^1].Y).Span[frames[^1].X];
                    if ((first.R | first.G | first.B) == 0 && ((last.R << 16) | (last.G << 8) | last.B) == 2000001)
                    {
                        provider.UpdateData();
                        int clock = provider.GetInt(frames.Length - 2);
                        if (clock != lastClock && clock > 0)
                        {
                            if (lastClock >= 0) advances++;
                            lastClock = clock;
                            lastAdvance = elapsed.ElapsedMilliseconds;
                        }
                        if (advances > 0 && elapsed.ElapsedMilliseconds - lastAdvance < 2000 && elapsed.ElapsedMilliseconds >= nextPrint)
                        {
                            int id = provider.GetInt(4);
                            float x = provider.GetFixed24(1), y = provider.GetFixed24(2), direction = provider.GetFixed20(3);
                            if (provider.GetInt(1) != 16777215 && provider.GetInt(2) != 16777215 &&
                                provider.GetInt(3) != 16777215 && x is >= 0 and <= 100 && y is >= 0 and <= 100 &&
                                direction is >= 0 and <= 6.284f && maps.TryGet(id, out WorldMapArea map))
                            {
                                Vector3 world = WorldMapAreaDB.ToWorld_FlipXY(new Vector3(x, y, 0), map);
                                Console.WriteLine($"{elapsed.Elapsed.TotalSeconds:F1}s UIMapId={id} MapId={map.MapID} Area={map.AreaName} Map=({x:F4},{y:F4}) WorldXY=({world.X:F2},{world.Y:F2}) Direction={direction:F4} rad Height=unknown Clock={clock}");
                                samples++;
                            }
                            else Console.WriteLine($"Position: unavailable (UIMapId={id}, raw=({provider.GetInt(1)},{provider.GetInt(2)},{provider.GetInt(3)}))");
                            nextPrint = elapsed.ElapsedMilliseconds + 1000;
                        }
                    }
                }
                Thread.Sleep(100);
            }
            Console.WriteLine($"Position watch: {(samples > 0 ? "samples captured; manual comparison required" : "FAIL: no valid advancing position samples")}");
            Environment.ExitCode = samples > 0 ? 0 : 1;
        }
    }
}
