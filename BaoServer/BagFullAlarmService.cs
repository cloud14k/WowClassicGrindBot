using Core;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace BlazorServer;

public sealed class BagFullAlarmService(
    BagFullAlarmSettings settings, BagFullAlert alert, AddonReader addon,
    BagReader bags, ILogger<BagFullAlarmService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            long lastFrame = addon.GlobalTime.LastChanged;
            bool live = lastFrame != 0 && Stopwatch.GetElapsedTime(lastFrame) < TimeSpan.FromSeconds(1);
            long now = Environment.TickCount64;
            if (alert.Observe(live ? bags.GeneralFreeSlots : null, now))
                logger.LogWarning("背包已满，通用空位为 0。");

            if (settings.Enabled && OperatingSystem.IsWindows() && alert.TryScheduleSound(now))
            {
                try { Console.Beep(650, 220); }
                catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
                {
                    logger.LogWarning(ex, "无法播放包满提示音。");
                }
            }
        }
    }
}
