using Microsoft.Extensions.Hosting;

using Core;

using PPather;

using System;
using System.Threading;
using System.Threading.Tasks;

namespace BlazorServer;

/// <summary>
/// Waits until the bot is started, then verifies installed Forever navmesh
/// manifests in the background so app startup stays independent of cache size.
/// </summary>
public sealed class NavmeshCacheWarmupService(IBotController bot, PPatherService pather) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TaskCompletionSource<bool> botStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnStatusChanged()
        {
            if (bot.IsBotActive)
                botStarted.TrySetResult(true);
        }

        bot.StatusChanged += OnStatusChanged;
        try
        {
            // Subscribe before checking the current state so a start between the
            // subscription and this check cannot be missed.
            OnStatusChanged();
            await botStarted.Task.WaitAsync(stoppingToken);
            await Task.Run(() => pather.WarmInstalledForeverNavmeshes(stoppingToken), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown before or during cache warmup.
        }
        finally
        {
            bot.StatusChanged -= OnStatusChanged;
        }
    }
}
