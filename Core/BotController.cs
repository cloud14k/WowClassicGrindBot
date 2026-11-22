using Core.Goals;
using Core.GoalsComponent;
using Core.GOAP;
using Core.Training;

using Game;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using PPather.Data;

using SharedLib;
using SharedLib.NpcFinder;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;

using WinAPI;

using static Newtonsoft.Json.JsonConvert;
using static System.Diagnostics.Stopwatch;

namespace Core;

public sealed partial class BotController : IBotController, IDisposable
{
    private readonly IServiceProvider serviceProvider;
    private readonly ILogger<BotController> logger;
    private readonly IPPather pather;
    private readonly IPathVizualizer pathViz;
    private readonly MinimapNodeFinder minimapNodeFinder;
    private readonly DataConfig dataConfig;
    private readonly CancellationTokenSource cts;
    private readonly NpcNameFinder npcNameFinder;
    private readonly INpcResetEvent npcResetEvent;
    private readonly AddonReader addonReader;
    private readonly AddonBits bits;
    private readonly PlayerReader playerReader;
    private readonly Wait wait;
    private readonly IWowScreen screen;
    private readonly ActionBarSlotValidator slotValidator;
    private readonly ActionBarTextureReader textureReader;
    private readonly ActionBarMacroReader macroReader;
    private readonly WowProcessInput wowProcessInput;
    private readonly TrainingRecorder trainingRecorder;

    private readonly NpcNameOverlay? npcNameOverlay;

    public bool IsBotActive => GoapAgent != null && GoapAgent.Active;

    private readonly Thread addonThread;
    private readonly Thread playerInfoThread;

    private readonly Thread screenshotThread;
    private const int screenshotTickMs = 200;

    private readonly Thread? remotePathing;
    private const int remotePathingTickMs = 500;

    public string SelectedClassFilename { get; private set; } = string.Empty;
    public Dictionary<int, string> SelectedPathFilename { get; private set; } = [];
    public string SelectedStandalonePath { get; private set; } = string.Empty;
    public ClassConfiguration? ClassConfig { get; private set; }
    public GoapAgent? GoapAgent { get; private set; }
    public RouteInfo? RouteInfo { get; private set; }

    private IServiceScope? sessionScope;
    private ServiceProvider? sessionProvider;
    private GoalFactory.TestModules? sessionTestModules;
    private readonly object botControlSync = new();

    public event Action? ProfileLoaded;
    public event Action? StatusChanged;

    public double AvgScreenLatency { get; private set; }
    public double AvgNPCLatency { get; private set; }

    public BotController(
        ILogger<BotController> logger,
        CancellationTokenSource cts,
        IPPather pather,
        IPathVizualizer pathViz,
        DataConfig dataConfig,
        WowProcess process,
        IWowScreen screen,
        NpcNameFinder npcNameFinder,
        NpcNameTargetingLocations locations,
        INpcResetEvent npcResetEvent,
        PlayerReader playerReader, AddonReader addonReader,
        AddonBits bits, Wait wait,
        MinimapNodeFinder minimapNodeFinder,
        IScreenCapture screenCapture,
        IServiceProvider serviceProvider,
        IOptions<StartupConfigNpcOverlay> overlayOptions,
        ActionBarSlotValidator slotValidator,
        ActionBarTextureReader textureReader,
        ActionBarMacroReader macroReader,
        WowProcessInput wowProcessInput,
        TrainingRecorder trainingRecorder)
    {
        this.serviceProvider = serviceProvider;

        this.logger = logger;
        this.pather = pather;
        this.pathViz = pathViz;
        this.dataConfig = dataConfig;

        this.screen = screen;

        this.addonReader = addonReader;
        this.playerReader = playerReader;
        this.wait = wait;
        this.bits = bits;
        this.slotValidator = slotValidator;
        this.textureReader = textureReader;
        this.macroReader = macroReader;
        this.wowProcessInput = wowProcessInput;
        this.trainingRecorder = trainingRecorder;
        wowProcessInput.ExecutionObserver = trainingRecorder;

        this.minimapNodeFinder = minimapNodeFinder;

        this.cts = cts;
        this.npcNameFinder = npcNameFinder;
        this.npcResetEvent = npcResetEvent;


        if (overlayOptions.Value.Enabled)
            npcNameOverlay = new(process.MainWindowHandle, npcNameFinder, locations,
                overlayOptions.Value.ShowTargeting,
                overlayOptions.Value.ShowSkinning,
                overlayOptions.Value.ShowTargetVsAdd);

        // Subscribe before starting the addon thread, which can receive bindings immediately.
        KeyReader.GameBindingChanged += OnGameBindingChanged;

        addonThread = new(AddonThread);
        addonThread.Priority = ThreadPriority.AboveNormal;
        addonThread.Start();

        // Do not block singleton construction on addon identity data. The web UI
        // resolves IBotController while serving its first page, so waiting here
        // prevents both the configuration page and normal startup from loading.
        playerInfoThread = new(PlayerInfoThread);
        playerInfoThread.Start();

        screenshotThread = new(ScreenshotThread);
        screenshotThread.Start();

        if (pathViz is not NoPathVisualizer)
        {
            remotePathing = new(RemotePathingThread);
            remotePathing.Start();
        }

        // Subscribe to texture changes for deferred validation
        textureReader.TextureChanged += OnTextureChanged;

        // Subscribe to macro changes for deferred key resolution
        macroReader.MacroChanged += OnMacroChanged;
    }

    private void PlayerInfoThread()
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                if (Enum.IsDefined<UnitClass>(playerReader.Class) &&
                    playerReader.Class != UnitClass.None)
                {
                    LogPlayerInfo(logger, playerReader.Version, playerReader.Faction,
                        playerReader.Race, playerReader.Class);
                    return;
                }

                if (!wait.Update(5000) && !cts.IsCancellationRequested)
                    logger.LogError("There is a problem, unable " +
                        "to read the players UnitClass and UnitRace!");
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Normal application shutdown while waiting for addon data.
        }
    }

    private bool texturesValidated;

    private void OnTextureChanged(int slot, int textureId)
    {
        // Only validate once after textures are initialized and profile is loaded
        if (!texturesValidated && textureReader.IsInitialized && ClassConfig != null)
        {
            texturesValidated = true;
            slotValidator.ValidateClassConfig(ClassConfig);
        }
    }

    private void OnMacroChanged(int slot, int nameHash)
    {
        // Re-resolve macro keys whenever macros change on the action bar
        if (ClassConfig != null)
        {
            ReResolveMacroKeys(ClassConfig, slot, nameHash);
        }
    }

    private void ReResolveMacroKeys(ClassConfiguration config, int changedSlot = 0, int changedHash = 0)
    {
        foreach (KeyAction action in config.MacroActions)
        {
            int actionHash = ActionBarMacroReader.ComputeDJB2Hash24(action.Name) % 200000;

            // If a specific slot changed, only update actions that match the hash
            // or actions that were previously on that slot
            if (changedSlot > 0)
            {
                bool hashMatches = changedHash == actionHash;
                bool wasOnChangedSlot = action.Slot == changedSlot;

                if (!hashMatches && !wasOnChangedSlot)
                    continue;
            }

            // Try to find the macro's current slot
            (int preferredMin, int preferredMax) = KeyReader.GetPreferredSlotRange(action);
            int newSlot = macroReader.FindSlotByMacroName(action.Name, preferredMin, preferredMax);

            // Update if slot changed or was unresolved
            if (newSlot != action.Slot || action.ConsoleKey == ConsoleKey.NoName)
            {
                int oldSlot = action.Slot;
                action.Slot = newSlot;

                if (newSlot > 0 && KeyReader.ResolveFromSlot(action))
                {
                    if (oldSlot == 0)
                    {
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation(
                                "[{Name,-17}] Macro resolved: Slot:{Slot} -> Key:{ConsoleKey}", action.Name, newSlot, action.ConsoleKey);
                    }
                    else if (oldSlot != newSlot)
                    {
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation(
                                "[{Name,-17}] Macro moved: Slot:{OldSlot} -> {NewSlot} -> Key:{ConsoleKey}", action.Name, oldSlot, newSlot, action.ConsoleKey);
                    }
                }
                else if (newSlot == 0 && oldSlot > 0)
                {
                    // Try to resolve from Key string before giving up
                    if (!string.IsNullOrEmpty(action.Key) &&
                        KeyReader.ResolveFromKeyString(logger, action))
                    {
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation(
                                "[{Name,-17}] Macro not on action bar, using Key:{Key} -> {ConsoleKey}", action.Name, action.Key, action.ConsoleKey);
                    }
                    else
                    {
                        action.ConsoleKey = ConsoleKey.NoName;
                        logger.LogWarning(
                            "[{Name,-17}] Macro removed from action bar (was Slot:{OldSlot})", action.Name, oldSlot);
                    }
                }
            }
        }
    }

    public ClassConfiguration ResolveLoadedProfile()
    {
        return ClassConfig!;
    }

    private void AddonThread()
    {
        long time;
        int tickCount = 0;

        const int SIZE = 8;
        const int MOD = SIZE - 1;
        Span<double> times = stackalloc double[SIZE];

        while (!cts.IsCancellationRequested)
        {
            try
            {
                time = GetTimestamp();
                screen.Update();
                times[tickCount & MOD] =
                    GetElapsedTime(time).TotalMilliseconds;

                addonReader.Update();

                AvgScreenLatency = Average(times);
                tickCount++;

                Thread.Sleep(2);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A transient capture/DPI/window transition must not bring
                // down the whole bot. The next tick can recover the capture.
                logger.LogError(ex, "Addon thread iteration failed; continuing");
                Thread.Sleep(50);
            }
        }
        logger.LogWarning("Addon thread stopped!");

        static double Average(ReadOnlySpan<double> span)
        {
            double sum = 0;
            for (int i = 0; i < SIZE; i++)
            {
                sum += span[i];
            }
            return sum / SIZE;
        }
    }

    private void ScreenshotThread()
    {
        long time;
        int tickCount = 0;

        const int SIZE = 8;
        const int MOD = SIZE - 1;
        Span<double> npc = stackalloc double[SIZE];

        WaitHandle[] waitHandles = [
            cts.Token.WaitHandle,
            npcResetEvent.WaitHandle,
        ];

        while (true)
        {
            if (screen.Enabled)
            {
                time = GetTimestamp();
                npcNameFinder.Update();
                npc[tickCount & MOD] =
                    GetElapsedTime(time).TotalMilliseconds;

                if (screen.EnablePostProcess)
                    screen.PostProcess();
            }

            if (screen.MinimapEnabled)
            {
                time = GetTimestamp();
                minimapNodeFinder.Update();
                npc[tickCount & MOD] =
                    GetElapsedTime(time).TotalMilliseconds;

                screen.PostProcess();
            }

            AvgNPCLatency = Average(npc);

            int waitResult =
            WaitHandle.WaitAny(waitHandles,
            Math.Max(
                screenshotTickMs -
                (int)npc[tickCount & MOD],
                20));

            tickCount++;

            if (waitResult == 0)
                break;
        }

        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Screenshot Thread stopped!");

        static double Average(ReadOnlySpan<double> span)
        {
            double sum = 0;
            for (int i = 0; i < SIZE; i++)
            {
                sum += span[i];
            }
            return sum / SIZE;
        }
    }

    private void RemotePathingThread()
    {
        bool routeChanged = false;
        RouteInfo? routeInfo = null;

        ProfileLoaded += OnProfileLoaded;
        void OnProfileLoaded()
        {
            routeChanged = true;
            routeInfo = sessionScope!.ServiceProvider.GetRequiredService<RouteInfo>();
        }

        Vector3 oldPos = Vector3.Zero;
        Vector3[] mapRoute = Array.Empty<Vector3>();

        while (!cts.IsCancellationRequested)
        {
            cts.Token.WaitHandle.WaitOne(remotePathingTickMs);

            if (sessionScope == null || routeInfo == null)
                continue;

            if (routeChanged)
            {
                mapRoute = routeInfo.Route;
                if (mapRoute.Length == 0)
                {
                    continue;
                }

                pather.DrawLines(
                [
                    new LineArgs("grindpath", mapRoute, 2, playerReader.UIMapId.Value),
                ]).AsTask().Wait(cts.Token);

                oldPos = Vector3.Zero;
                routeChanged = false;
            }

            if (!routeChanged && playerReader.MapPos != oldPos)
            {
                oldPos = playerReader.MapPos;

                pather.DrawSphere(
                    new SphereArgs("Player", playerReader.MapPos,
                    bits.Combat() ? 1 : bits.Target() ? 6 : 2,
                    playerReader.UIMapId.Value))
                    .AsTask().Wait(cts.Token);

                _ = routeInfo.NextPoint();

                if (!routeInfo.Route.SequenceEqual(mapRoute))
                {
                    routeChanged = true;
                }
            }
        }

        ProfileLoaded -= OnProfileLoaded;

        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("RemotePathingThread stopped!");
    }

    public void ToggleBotStatus()
    {
        lock (botControlSync)
            SetBotActive(!IsBotActive);
    }

    private void OnGameBindingChanged(BindingID bindingId)
    {
        ClassConfiguration? config = ClassConfig;
        if (config == null)
            return;

        try
        {
            int refreshed = config.RefreshKeyBindingsFor(bindingId, logger);

            // WowProcessInput caches this action when the session is created, so keep
            // that cache in step with the live KeyAction when the addon reports a change.
            if (bindingId == BindingID.INTERACTMOUSEOVER)
            {
                wowProcessInput.InteractMouseover = config.InteractMouseOver.ConsoleKey;
                wowProcessInput.InteractMouseoverModifier = config.InteractMouseOver.Modifier;
                wowProcessInput.InteractMouseoverPress = config.InteractMouseOver.PressDuration;
            }

            if (refreshed > 0 && logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Refreshed {ActionCount} actions for game binding {BindingID}", refreshed, bindingId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unable to refresh actions for game binding {BindingID}", bindingId);
        }
    }

    /// <summary>Sets the agent state explicitly, avoiding stale UI state toggling the wrong direction.</summary>
    public void SetBotActive(bool active)
    {
        lock (botControlSync)
        {
            GoapAgent? agent = GoapAgent;
            if (agent == null)
                return;

            if (active && !addonReader.CanRunBot)
            {
                logger.LogWarning("Cannot start bot: {Reason}.", addonReader.BotReadinessReason);
                return;
            }

            if (active)
            {
                agent.Active = true;
            }
            else if (agent.Active)
            {
                // Stop ends this GOAP session completely. Rebuild it inactive so
                // the next Start gets fresh goals and cannot resume a stuck action.
                agent.Active = false;
                ClassConfiguration? config = ClassConfig;
                if (config != null)
                    CreateSession(config, sessionTestModules);
            }

            StatusChanged?.Invoke();
        }
    }

    /// <summary>Sets the current session's pause state and notifies UI subscribers.</summary>
    public void SetBotPaused(bool paused)
    {
        if (GoapAgent == null)
            return;

        if (paused)
            GoapAgent.Pause();
        else
            GoapAgent.Resume();

        StatusChanged?.Invoke();
    }

    private bool InitialiseFromFile(string classFile, Dictionary<int, string> pathFiles, string? standalonePath = null)
    {
        long startTime = GetTimestamp();
        try
        {
            var tryLoadConfig = ReadClassConfiguration(classFile);
            if (GoapAgent?.Active == true)
                SetBotActive(false);

            if (!string.IsNullOrWhiteSpace(standalonePath))
                tryLoadConfig.UseStandalonePath(standalonePath);
            tryLoadConfig.Initialise(serviceProvider, pathFiles);

            LogProfileLoaded(logger, classFile, tryLoadConfig.PathFilename);
            ClassConfig = tryLoadConfig;

            // Validate action bar slots against expected spells
            // (may be deferred if textures aren't ready yet)
            texturesValidated = false;
            slotValidator.ValidateClassConfig(ClassConfig);

            // Re-resolve macro keys if macro data already arrived
            // (will be deferred via OnMacroChanged if macros aren't ready yet)
            if (macroReader.IsInitialized)
            {
                ReResolveMacroKeys(ClassConfig);
            }

            CreateSession(ClassConfig);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, ex.Message);
            return false;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            double elapsedMs = GetElapsedTime(startTime).TotalMilliseconds;
            LogProfileLoadedTime(logger, elapsedMs);
        }

        return true;
    }

    private void CreateSession(ClassConfiguration config, GoalFactory.TestModules? testModules = null)
    {
        // Finish the previous session before constructing components that share the
        // game input and screen. Loading a profile is also allowed while it is active.
        if (GoapAgent?.Active == true)
            GoapAgent.Active = false;

        sessionScope?.Dispose();
        sessionProvider?.Dispose();
        sessionScope = null;
        sessionProvider = null;
        GoapAgent = null;
        RouteInfo = null;
        sessionTestModules = testModules;

        IServiceCollection s = new ServiceCollection();

        s.AddSingleton<IBotController>(this);
        s.AddSingleton(trainingRecorder);
        // A session keeps the exact in-memory profile it was built from. This also
        // lets the test session use a private path override without touching disk.
        s.AddScoped<ClassConfiguration>(_ => config);

        // GoalFactory validates AI capabilities while building its provider.
        // Register their route dependency before that validation runs.
        s.AddScoped<IEnumerable<IRouteProvider>>(GetPathProviders);
        s.AddScoped<RouteInfo>();

        GoalFactory.Create(s, serviceProvider, config, testModules);

        s.AddScoped<GoapAgent>();

        ServiceProvider provider = s.BuildServiceProvider(
            new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            });

        sessionProvider = provider;
        sessionScope = provider.CreateScope();

        GoapAgent = sessionScope.
            ServiceProvider.GetService<GoapAgent>();

        RouteInfo = sessionScope.
            ServiceProvider.GetService<RouteInfo>();

        screen.MinimapEnabled = config.GatheringMode;

        if (config.Mode == Mode.AutoGather)
        {
            sessionScope.ServiceProvider.GetRequiredService<FoundNodeListener>();
        }
    }

    private static IEnumerable<IRouteProvider> GetPathProviders(IServiceProvider sp)
    {
        return sp.GetServices<GoapGoal>()
            .OfType<IRouteProvider>();
    }

    private ClassConfiguration ReadClassConfiguration(string classFile)
    {
        string filePath = Path.Join(dataConfig.Class, classFile);
        ClassConfiguration config = DeserializeObject<ClassConfiguration>(File.ReadAllText(filePath))
            ?? throw new InvalidOperationException($"职业配置 {classFile} 为空。");
        config.FileName = classFile;
        config.ValidatePlayerClass(playerReader.Class);
        return config;
    }

    public void Dispose()
    {
        KeyReader.GameBindingChanged -= OnGameBindingChanged;
        // Signal cancellation before session cleanup. Stopping an active GOAP
        // session can wait on its worker and on synchronous HID reports; the
        // worker must see shutdown first so it can leave its current tick.
        cts.Cancel();

        npcNameOverlay?.Dispose();
        sessionScope?.Dispose();
        sessionProvider?.Dispose();
        wowProcessInput.ExecutionObserver = null;
        trainingRecorder.Dispose();
    }

    public void MinimapNodeFound()
    {
        GoapAgent?.NodeFound();
    }

    public void Shutdown()
    {
        cts.Cancel();
    }

    public IEnumerable<string> ClassFiles()
    {
        var root = Path.Join(dataConfig.Class, Path.DirectorySeparatorChar.ToString());
        var files = Directory.EnumerateFiles(root, "*.json*", SearchOption.AllDirectories)
            .Select(path => path.Replace(root, string.Empty))
            .OrderBy(x => x, new NaturalStringComparer())
            .ToList();

        files.Insert(0, "Press Init State first!");
        return files;
    }

    public IEnumerable<string> PathFiles()
    {
        var root = Path.Join(dataConfig.Path, Path.DirectorySeparatorChar.ToString());
        var files = Directory.EnumerateFiles(root, "*.json*", SearchOption.AllDirectories)
            .Select(path => path.Replace(root, string.Empty))
            .OrderBy(x => x, new NaturalStringComparer())
            .ToList();

        files.Insert(0, "Use Class Profile Default");
        return files;
    }

    public bool LoadClassProfile(string classFilename)
    {
        // A class profile's configured paths are the defaults for that profile. Do not
        // carry manual overrides from the previously loaded class into this session.
        bool success = InitialiseFromFile(classFilename, []);
        if (success)
        {
            SelectedStandalonePath = string.Empty;
            SelectedClassFilename = classFilename;
            SelectedPathFilename = ClassConfig!.Paths
                .Select((path, index) => (path, index))
                .ToDictionary(
                    entry => entry.index,
                    entry => GetPathProfileSelection(entry.path.FileName));
        }

        ProfileLoaded?.Invoke();
        return success;
    }

    private string GetPathProfileSelection(string filename)
    {
        if (string.IsNullOrWhiteSpace(filename) || !Path.IsPathRooted(filename))
            return filename;

        return Path.GetRelativePath(dataConfig.Path, filename);
    }

    /// <summary>Builds a behavior-test session from the source profile and the supplied in-memory module selection.</summary>
    public void CreateBehaviorTestSession(string classFilename, string? routeFilename, GoalFactory.TestModules modules)
    {
        if (modules.Combat && modules.TargetCombat)
            throw new InvalidOperationException("Combat 与选 target combat 不能同时启用。");

        if (modules.Wander)
        {
            if (modules.WanderRadius is < 5 or > 1000)
                throw new ArgumentOutOfRangeException(nameof(modules), "漫游半径须在 5 到 1000 码之间。");
            int uiMapId = playerReader.UIMapId.Value;
            if (uiMapId <= 0 || playerReader.WorldMapArea.UIMapId != uiMapId ||
                !float.IsFinite(playerReader.MapX) || !float.IsFinite(playerReader.MapY) ||
                playerReader.MapX is < 0 or > 100 || playerReader.MapY is < 0 or > 100)
                throw new InvalidOperationException("尚未读取角色地图位置，无法开始漫游。");
            modules = modules with { WanderCenter = playerReader.WorldPos };
        }

        ClassConfiguration config = ReadClassConfiguration(classFilename);
        if (GoapAgent?.Active == true)
            GoapAgent.Active = false;

        config.Mode = Mode.Grind;
        config.Loot = modules.Loot || modules.Combat || modules.TargetCombat;
        if (modules.Wander || ((modules.Combat || modules.TargetCombat) && !modules.PathMove && !modules.Pull))
        {
            // A test without Path Move uses no class-profile route. This also
            // keeps selected-target combat from inheriting automatic path search.
            config.PathFilename = string.Empty;
            config.OverridePathFilename = string.Empty;
            config.Paths = [];
            config.PathsFilenames = [];
        }
        if (!string.IsNullOrWhiteSpace(routeFilename))
        {
            // A manual route override is a session-local, standalone route. It must
            // replace path groups as well as an inline PathFilename; otherwise the
            // override inherits an unrelated first route's race/level requirements.
            config.PathFilename = routeFilename;
            config.OverridePathFilename = string.Empty;
            config.Paths = [];
            config.PathsFilenames = [];
        }
        config.Initialise(serviceProvider, new Dictionary<int, string>());
        ClassConfig = config;
        SelectedClassFilename = classFilename;
        SelectedStandalonePath = routeFilename ?? string.Empty;
        SelectedPathFilename = string.IsNullOrWhiteSpace(routeFilename)
            ? []
            : new Dictionary<int, string> { [0] = routeFilename };
        CreateSession(config, modules);
        ProfileLoaded?.Invoke();
    }

    public void LoadPathProfile(Dictionary<int, string> pathFilenames)
    {
        if (InitialiseFromFile(SelectedClassFilename, pathFilenames))
        {
            SelectedStandalonePath = string.Empty;
            SelectedPathFilename = pathFilenames;
        }

        ProfileLoaded?.Invoke();
    }

    public bool LoadStandalonePathProfile(string pathFilename)
    {
        if (string.IsNullOrWhiteSpace(SelectedClassFilename)) return false;
        if (string.IsNullOrWhiteSpace(pathFilename))
            return LoadClassProfile(SelectedClassFilename);

        try
        {
            string root = Path.GetFullPath(dataConfig.Path);
            string fullPath = Path.GetFullPath(Path.Combine(root, pathFilename));
            string relative = Path.GetRelativePath(root, fullPath);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                !File.Exists(fullPath))
                throw new InvalidOperationException("Path must be an existing file inside the path directory.");
            var points = Newtonsoft.Json.Linq.JArray.Parse(File.ReadAllText(fullPath));
            if (points.Count == 0 || points.Any(p => p.Type != Newtonsoft.Json.Linq.JTokenType.Object ||
                p["X"]?.Type is not (Newtonsoft.Json.Linq.JTokenType.Float or Newtonsoft.Json.Linq.JTokenType.Integer) ||
                p["Y"]?.Type is not (Newtonsoft.Json.Linq.JTokenType.Float or Newtonsoft.Json.Linq.JTokenType.Integer)))
                throw new InvalidOperationException("The selected JSON is not a waypoint path.");
            if (!InitialiseFromFile(SelectedClassFilename, [], relative)) return false;
            SelectedStandalonePath = relative;
            SelectedPathFilename = [];
            ProfileLoaded?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to load selected path {Path}", pathFilename);
            return false;
        }
    }

    public void OverrideClassConfig(ClassConfiguration classConfig)
    {
        this.ClassConfig = classConfig;
        CreateSession(this.ClassConfig);
    }

    public void SaveClassConfig()
    {
        if (ClassConfig?.MailConfig == null || string.IsNullOrEmpty(ClassConfig.FileName))
            return;

        var serializer = new Newtonsoft.Json.JsonSerializer
        {
            DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore
        };

        // External file mode: save to Json/mail/{MailFilename}
        if (!string.IsNullOrEmpty(ClassConfig.MailFilename))
        {
            string mailPath = Path.Join(dataConfig.Mail, ClassConfig.MailFilename);
            var mailJson = Newtonsoft.Json.Linq.JToken.FromObject(ClassConfig.MailConfig, serializer);
            File.WriteAllText(mailPath, mailJson.ToString(Newtonsoft.Json.Formatting.Indented));
            LogSavedMailSettings(logger, mailPath);

            // Update class config to reference external file and preserve Mail bool
            // Keep inline MailConfig as backup/reference - only update the external file reference
            string classFilePath = Path.Join(dataConfig.Class, ClassConfig.FileName);
            string existingJson = File.ReadAllText(classFilePath);
            var jsonObj = Newtonsoft.Json.Linq.JObject.Parse(existingJson);
            jsonObj[nameof(ClassConfiguration.Mail)] = ClassConfig.Mail;
            jsonObj[nameof(ClassConfiguration.MailFilename)] = ClassConfig.MailFilename;
            File.WriteAllText(classFilePath, jsonObj.ToString(Newtonsoft.Json.Formatting.Indented));
        }
        else
        {
            // Inline mode: save to class config
            string filePath = Path.Join(dataConfig.Class, ClassConfig.FileName);
            string existingJson = File.ReadAllText(filePath);
            var jsonObj = Newtonsoft.Json.Linq.JObject.Parse(existingJson);

            // Remove MailFilename if present, add inline MailConfig and Mail bool
            jsonObj.Remove(nameof(ClassConfiguration.MailFilename));
            jsonObj[nameof(ClassConfiguration.Mail)] = ClassConfig.Mail;
            jsonObj["MailConfig"] = Newtonsoft.Json.Linq.JToken.FromObject(ClassConfig.MailConfig, serializer);

            File.WriteAllText(filePath, jsonObj.ToString(Newtonsoft.Json.Formatting.Indented));
            LogSavedMailSettings(logger, filePath);
        }
    }

    #region logging

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Information,
        Message = "Saved Mail settings to {FilePath}")]
    static partial void LogSavedMailSettings(ILogger logger, string filePath);

    [LoggerMessage(
        EventId = 1000,
        Level = LogLevel.Information,
        Message = "Elapsed time: {time} ms")]
    static partial void LogProfileLoadedTime(ILogger logger, double time);

    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Information,
        Message = "ClassConfig: {profile} with Path: {path}")]
    static partial void LogProfileLoaded(ILogger logger, string profile, string path);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Information,
        Message = "{Version} {Faction} {Race} {Class}!")]
    static partial void LogPlayerInfo(ILogger logger, ClientVersion version, PlayerFaction faction, UnitRace race, UnitClass @class);

    #endregion
}
