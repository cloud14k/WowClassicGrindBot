using Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace BlazorServer;

/// <summary>Sounds on the game host, independently of browser tabs and bot activity.</summary>
public sealed class HealthAlarmService(
    HealthAlarmSettings settings, AddonReader addon, PlayerReader player,
    AddonBits bits, ILogger<HealthAlarmService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long lastBeep = 0;
        long lastPlayerLog = 0;
        long lastPetLog = 0;
        bool sounding = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                int? interval = null;
                if (settings.Enabled && addon.GlobalTime.LastChanged != 0 &&
                    Stopwatch.GetElapsedTime(addon.GlobalTime.LastChanged) < TimeSpan.FromSeconds(1))
                {
                    double? hp = bits.Dead() ? 0 : player.AlarmHealthPercent();
                    if (hp is >= 0 and < 50)
                    {
                        if (lastPlayerLog == 0 || Stopwatch.GetElapsedTime(lastPlayerLog) >= TimeSpan.FromSeconds(1))
                        {
                            lastPlayerLog = Stopwatch.GetTimestamp();
                            logger.LogInformation("Player health alarm: health={HealthPercent:F1}%, playerInterval={IntervalMs}ms, dead={Dead}",
                                hp.Value, HealthAlarm.IntervalMilliseconds(hp, null), bits.Dead());
                        }
                    }
                    else lastPlayerLog = 0;
                    double? pet = null;
                    if (player.PetGuid != 0)
                    {
                        int current = player.PetHealth();
                        int maximum = player.PetMaxHealth();
                        if (current >= 0 && maximum > 0)
                            pet = Math.Clamp(current * 100.0 / maximum, 0, 100);
                        else
                        {
                            int percent = player.PetHealthPercent();
                            if (percent >= 0) pet = percent;
                        }
                    }
                    int petPercent = player.PetHealthPercent();
                    if ((pet is < 50 || petPercent is >= 0 and < 50 ||
                        (player.PetGuid != 0) != bits.Pet()) &&
                        (lastPetLog == 0 || Stopwatch.GetElapsedTime(lastPetLog) >= TimeSpan.FromSeconds(5)))
                    {
                        lastPetLog = Stopwatch.GetTimestamp();
                        logger.LogInformation("Pet health diagnostic: hasPet={HasPet}, petGuid={PetGuid}, health={Health}, maxHealth={MaxHealth}, healPercent={HealPercent}, alarmPercent={AlarmPercent}, combat={Combat}",
                            bits.Pet(), player.PetGuid, player.PetHealth(), player.PetMaxHealth(), petPercent, pet, bits.Combat());
                    }
                    interval = HealthAlarm.IntervalMilliseconds(hp, pet);
                }
                else lastPlayerLog = 0;

                if (interval is null) sounding = false;
                else if (!sounding || Stopwatch.GetElapsedTime(lastBeep).TotalMilliseconds >= interval.Value)
                {
                    sounding = true;
                    lastBeep = Stopwatch.GetTimestamp();
                    if (OperatingSystem.IsWindows()) Console.Beep(900, 70);
                }
                await Task.Delay(50, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError(ex, "Health alarm stopped unexpectedly"); }
    }
}
