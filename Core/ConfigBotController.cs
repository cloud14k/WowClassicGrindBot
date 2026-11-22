using Core.GOAP;

using Game;

using Microsoft.Extensions.Logging;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using PPather.Data;

namespace Core;

public sealed class ConfigBotController : IBotController, IDisposable
{
    private readonly ILogger logger;
    private readonly CancellationTokenSource cts;

    private readonly Thread addonThread;
    private readonly IAddonReader addonReader;
    private readonly IWowScreen screen;
    private readonly DataConfig dataConfig;
    private readonly Dictionary<int, string> selectedPathFilename = [];

    public GoapAgent? GoapAgent => null;
    public RouteInfo? RouteInfo => null;
    public string SelectedClassFilename => string.Empty;
    public Dictionary<int, string> SelectedPathFilename => selectedPathFilename;
    public string SelectedStandalonePath => string.Empty;

    public ClassConfiguration? ClassConfig => null;

    public bool IsBotActive => false;

    public double AvgScreenLatency => 0;
    public double AvgNPCLatency => 0;

    public event Action? ProfileLoaded;
    public event Action? StatusChanged;

    public ConfigBotController(ILogger logger,
        IAddonReader addonReader,
        IWowScreen screen,
        CancellationTokenSource cts,
        DataConfig dataConfig)
    {
        this.logger = logger;
        this.cts = cts;
        this.addonReader = addonReader;
        this.screen = screen;
        this.dataConfig = dataConfig;

        addonThread = new(AddonThread);
        addonThread.Start();
    }

    public void Dispose()
    {
        cts.Cancel();
    }

    private void AddonThread()
    {
        while (!cts.IsCancellationRequested)
        {
            screen.Update();
            addonReader.Update();
            Thread.Sleep(20);
        }
        logger.LogWarning("Thread stopped!");
    }


    public void Shutdown()
    {
        cts.Cancel();
    }

    public void MinimapNodeFound()
    {
        // Minimap capture is unavailable until the live bot environment is ready.
    }

    public void ToggleBotStatus()
    {
        logger.LogWarning("Bot controls are unavailable until the game addon is installed and initialized.");
        StatusChanged?.Invoke();
    }

    public IEnumerable<string> ClassFiles() => EnumerateJsonFiles(dataConfig.Class);

    public IEnumerable<string> PathFiles() => EnumerateJsonFiles(dataConfig.Path);

    public bool LoadClassProfile(string classFilename)
    {
        ProfileLoaded?.Invoke();
        return false;
    }

    public void LoadPathProfile(Dictionary<int, string> pathFilenames)
    {
        selectedPathFilename.Clear();
        foreach ((int index, string filename) in pathFilenames)
            selectedPathFilename[index] = filename;
        ProfileLoaded?.Invoke();
        throw new NotImplementedException();
    }

    public bool LoadStandalonePathProfile(string pathFilename) => false;

    public void OverrideClassConfig(ClassConfiguration classConfiguration)
    {
        logger.LogWarning("Class profiles cannot be activated until the game addon is initialized.");
    }

    public ClassConfiguration ResolveLoadedProfile() => ClassConfig ?? new ClassConfiguration();

    public void SaveClassConfig()
    {
        // No-op for config-only controller
    }

    private static IEnumerable<string> EnumerateJsonFiles(string directory)
    {
        if (!Directory.Exists(directory))
            return [];

        string root = Path.GetFullPath(directory);
        return Directory.EnumerateFiles(root, "*.json*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
