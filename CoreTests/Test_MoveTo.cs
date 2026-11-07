using Core;
using Core.Goals;
using Core.GOAP;

using Game;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using SharedLib;
using SharedLib.Extensions;

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using PPather;
using PPather.Navmesh;

namespace CoreTests;

/// <summary>
/// Live integration test for the production Navigation component.
/// The tester owns only command parsing, target construction, observation, and
/// the test timeout. All movement and steering are delegated to Navigation.
/// </summary>
internal static class Test_MoveTo
{
    private const int PreflightTimeoutMs = 5000;
    private const int NavigationTimeoutMs = 120_000;
    private const int UpdateIntervalMs = 100;
    private const int LogIntervalMs = 500;

    public static void Run(
        ILogger logger,
        ILoggerFactory loggerFactory,
        bool useDxgi,
        string[] args)
    {
        Environment.ExitCode = 1;
        GameTestEnvironment? environment = null;
        ServiceProvider? navigationServices = null;
        IServiceScope? navigationScope = null;
        Navigation? navigation = null;
        StopMoving? stopMoving = null;
        ConfigurableInput? input = null;
        CancellationTokenSource<GoapAgent>? navigationCancellation = null;

        ConsoleCancelEventHandler? cancelHandler = null;

        try
        {
            bool dryRun = args.Contains("--dry-run", StringComparer.OrdinalIgnoreCase);
            string? regionFile = null;
            string? inputSettingsPath = null;
            var commandArgs = new System.Collections.Generic.List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--dry-run", StringComparison.OrdinalIgnoreCase)) continue;
                if (args[i].Equals("--region", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    regionFile = args[++i];
                    continue;
                }
                if (args[i].Equals("--input-settings", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    inputSettingsPath = args[++i];
                    continue;
                }
                commandArgs.Add(args[i]);
            }
            // The live Forever tester should work with its short documented form.
            // BaoServer's local pinned region and Windows-message input profile are
            // the defaults; callers can still override either explicitly.
            if (regionFile is null && File.Exists("moveto-region.json"))
                regionFile = "moveto-region.json";
            if (inputSettingsPath is null && File.Exists("moveto-windows.json"))
                inputSettingsPath = "moveto-windows.json";
            NavmeshQueryOptions? queryOptions = regionFile is null ? null : new()
            {
                ForeverRegion = JsonSerializer.Deserialize<ForeverNavmeshRegionOptions>(File.ReadAllText(regionFile))
                    ?? throw new InvalidDataException("Region configuration is empty.")
            };
            if (dryRun && queryOptions is null)
                throw new ArgumentException("--dry-run requires a local moveto-region.json or --region <file>.");
            if (!TryParseCommand(commandArgs.ToArray(), out MoveCommand command, out string parseError))
            {
                PrintUsage(parseError);
                return;
            }

            if (!GameTestEnvironment.TryCreate(
                    logger,
                    loggerFactory,
                    useDxgi,
                    out environment,
                    out string environmentReason, queryOptions, inputSettingsPath))
            {
                Fail(environmentReason);
                return;
            }

            IServiceProvider root = environment.Services;
            IWowScreen screen = root.GetRequiredService<IWowScreen>();
            AddonReader addonReader = root.GetRequiredService<AddonReader>();
            PlayerReader playerReader = root.GetRequiredService<PlayerReader>();
            environment.MarkReaderGraphInitialized();

            MovePositionGate? positionGate = null;
            if (queryOptions is not null)
            {
                if (!StartupClientVersion.IsForeverProduct(environment.Process.ClientProduct))
                    throw new InvalidOperationException("Regional movement mode requires a recognized Forever client.");
                if (!GameTestEnvironment.TryLoadFrameConfig(out DataFrame[] frames, out string frameError))
                    throw new InvalidOperationException(frameError);
                positionGate = new(screen, root.GetRequiredService<IAddonDataProvider>(), addonReader, playerReader,
                    root.GetRequiredService<AddonBits>(), root.GetRequiredService<WorldMapAreaDB>(), frames);
                screen.Enabled = true;
                Stopwatch wait = Stopwatch.StartNew();
                string positionError = "No valid frame.";
                while (wait.ElapsedMilliseconds < PreflightTimeoutMs && !positionGate.Update(out positionError))
                    environment.Cancellation.Token.WaitHandle.WaitOne(50);
                if (!string.IsNullOrEmpty(positionError))
                    throw new InvalidOperationException(positionError);
            }
            else if (!WaitForPlayerData(
                    screen,
                    addonReader,
                    playerReader,
                    environment.Cancellation.Token,
                    out string playerDataError))
            {
                Fail(playerDataError);
                return;
            }

            if (positionGate is not null && !dryRun)
            {
                InputBackendSettings backendSettings = root.GetRequiredService<InputBackendSettings>();
                if (backendSettings.Backend == "Hid")
                {
                    Console.WriteLine("MoveTo: waiting up to 60 seconds for the WoW window to receive focus.");
                    Stopwatch focusWait = Stopwatch.StartNew();
                    bool foreground = false;
                    while (focusWait.ElapsedMilliseconds < 60_000 && !environment.Cancellation.IsCancellationRequested)
                    {
                        nint window = WinAPI.NativeMethods.GetForegroundWindow();
                        foreground = window != nint.Zero &&
                            WinAPI.NativeMethods.GetWindowThreadProcessId(window, out uint foregroundPid) != 0 &&
                            foregroundPid == environment.Process.Id;
                        if (foreground) break;
                        environment.Cancellation.Token.WaitHandle.WaitOne(100);
                    }
                    if (!foreground)
                        throw new InvalidOperationException("WoW did not receive focus within 60 seconds.");
                }
                KeyBindingsReader bindingReader = root.GetRequiredService<KeyBindingsReader>();
                if (!bindingReader.IsInitialized)
                {
                    Console.WriteLine("MoveTo: refreshing the addon binding queue before sending movement keys.");
                    WowProcessInput refreshInput = root.GetRequiredService<WowProcessInput>();
                    IAddonDataProvider refreshProvider = root.GetRequiredService<IAddonDataProvider>();
                    Action? flushAction = null;
                    if (backendSettings.Backend is "Hid" or "Windows")
                    {
                        AddonConfig addonConfig = AddonConfig.Load();
                        string commandName = addonConfig.CommandFlush;
                        if (addonConfig.IsDefault() || commandName.Length > 64 ||
                            !commandName.All(char.IsAsciiLetterOrDigit))
                            throw new InvalidOperationException("Addon slash command configuration is missing or invalid.");
                        flushAction = () =>
                        {
                            bool ChatOpen() => (refreshProvider.GetInt(100) & (1 << 9)) != 0;
                            if (ChatOpen()) throw new InvalidOperationException("Chat input was already open.");
                            refreshInput.PressFixed(ConsoleKey.Enter, 70, environment.Cancellation.Token);
                            Stopwatch chatWait = Stopwatch.StartNew();
                            while (!ChatOpen() && chatWait.ElapsedMilliseconds < 2000 && !environment.Cancellation.IsCancellationRequested)
                                environment.Cancellation.Token.WaitHandle.WaitOne(25);
                            if (!ChatOpen()) throw new InvalidOperationException("Could not confirm that game chat opened; no command was entered.");
                            refreshInput.SendText("/" + commandName);
                            if (!ChatOpen()) throw new InvalidOperationException("Chat closed while entering the addon command.");
                            refreshInput.PressFixed(ConsoleKey.Enter, 70, environment.Cancellation.Token);
                        };
                    }
                    if (!AddonRefreshHelper.RefreshAddonAndWaitForReaders(screen, addonReader,
                            refreshInput, bindingReader,
                            environment.Cancellation.Token, AddonRefreshHelper.DefaultTimeoutMs,
                            _ => { }, out _, out string refreshError, bindingsOnly: true, flushAction))
                        throw new InvalidOperationException(refreshError);
                    if (!GameTestEnvironment.TryLoadFrameConfig(out DataFrame[] frames, out string frameError))
                        throw new InvalidOperationException(frameError);
                    positionGate = new(screen, root.GetRequiredService<IAddonDataProvider>(), addonReader, playerReader,
                        root.GetRequiredService<AddonBits>(), root.GetRequiredService<WorldMapAreaDB>(), frames);
                    Stopwatch wait = Stopwatch.StartNew();
                    string positionError = "No valid frame after binding refresh.";
                    while (wait.ElapsedMilliseconds < PreflightTimeoutMs && !positionGate.Update(out positionError))
                        environment.Cancellation.Token.WaitHandle.WaitOne(50);
                    if (!string.IsNullOrEmpty(positionError))
                        throw new InvalidOperationException(positionError);
                }
            }

            if (!TryBuildTarget(command, playerReader, out MoveTarget target, out string targetError))
            {
                Fail(targetError);
                return;
            }

            ConsoleKey forwardKey = ConsoleKey.UpArrow, backwardKey = ConsoleKey.DownArrow;
            ConsoleKey turnLeftKey = ConsoleKey.LeftArrow, turnRightKey = ConsoleKey.RightArrow;
            if (positionGate is not null)
            {
                PPatherService pather = root.GetRequiredService<PPatherService>();
                NavmeshPathfinder? mesh = pather.GetQueryNavmeshForMap(playerReader.MapId);
                if (mesh is null || !mesh.TryGetHeight(playerReader.WorldPos.X, playerReader.WorldPos.Y, out float startZ))
                    throw new InvalidOperationException("No verified navmesh height at the current location.");
                playerReader.WorldPosZ = startZ;
                Vector3 destination = target.WorldPointForObservation;
                if (command.Kind != MoveKind.World || command.C == 0)
                {
                    if (!mesh.TryGetHeight(destination.X, destination.Y, out float destinationZ))
                        throw new InvalidOperationException("Destination is outside verified navigable coverage.");
                    destination.Z = destinationZ;
                    if (command.Kind == MoveKind.World)
                    {
                        target = target with
                        {
                            NavigationPoint = destination,
                            WorldPointForObservation = destination,
                            Description = $"world ({destination.X:F2},{destination.Y:F2}; mesh height {destination.Z:F2})"
                        };
                    }
                }
                var route = mesh.FindPathWithResult(playerReader.WorldPos, destination, false);
                if (route.Path is null || route.Diagnostic is not null || route.Stats.EndGapYd > 0.5f)
                    throw new InvalidOperationException("Read-only path preflight did not reach the requested destination.");
                Console.WriteLine($"MoveTo path preflight: PASS start={Format(playerReader.WorldPos)} target={Format(destination)} endGap={route.Stats.EndGapYd:F2}");
                if (dryRun) { Environment.ExitCode = 0; return; }
                KeyBindingsReader bindings = root.GetRequiredService<KeyBindingsReader>();
                if (!bindings.IsInitialized)
                    throw new InvalidOperationException("Movement bindings are not initialized; refresh and verify the binding queue before sending keys.");
                ConsoleKey ReadBinding(BindingID id)
                {
                    if (!bindings.Bindings.TryGetValue(id, out var binding) || binding.Modifier != ModifierKey.None || binding.Key == ConsoleKey.NoName)
                        throw new InvalidOperationException($"Missing or modified movement binding: {id}.");
                    return binding.Key;
                }
                forwardKey = ReadBinding(BindingID.MOVEFORWARD);
                backwardKey = ReadBinding(BindingID.MOVEBACKWARD);
                turnLeftKey = ReadBinding(BindingID.TURNLEFT);
                turnRightKey = ReadBinding(BindingID.TURNRIGHT);
                InputBackendSettings inputSettings = root.GetRequiredService<InputBackendSettings>();
                Console.WriteLine($"MoveTo input: backend={inputSettings.Backend} forward={forwardKey} backward={backwardKey} left={turnLeftKey} right={turnRightKey}");
                if (playerReader.WorldPos.WorldDistanceXYTo(destination) < 5)
                    throw new InvalidOperationException("Use a distance of at least 5 yards for this movement test; shorter distances can satisfy the navigation arrival tolerance without moving.");
            }

            // GoalFactory wires ConfigurableInput, PlayerDirection, StopMoving,
            // StuckDetector, IMountHandler, and Navigation exactly as the bot does.
            // The tester does not provide replacements for any of those components.
            ServiceCollection registrations = new();
            ClassConfiguration classConfig = new()
            {
                // No route/combat goal is started by this test. AttendedGrind keeps
                // GoalFactory's navigation dependencies lightweight while retaining
                // the production movement key configuration defaults.
                Mode = Mode.AttendedGrind,
                ForwardKey = forwardKey, BackwardKey = backwardKey,
                TurnLeftKey = turnLeftKey, TurnRightKey = turnRightKey
            };
            registrations.AddScoped<ClassConfiguration>(_ => classConfig);
            navigationServices = (ServiceProvider)GoalFactory.Create(
                registrations,
                root,
                classConfig);
            navigationScope = navigationServices.CreateScope();

            IServiceProvider session = navigationScope.ServiceProvider;
            navigation = session.GetRequiredService<Navigation>();
            stopMoving = session.GetRequiredService<StopMoving>();
            input = session.GetRequiredService<ConfigurableInput>();
            navigationCancellation = session.GetRequiredService<CancellationTokenSource<GoapAgent>>();

            bool destinationReached = false;
            bool noPathFound = false;

            void OnDestinationReached() => destinationReached = true;
            void OnNoPathFound() => noPathFound = true;

            navigation.OnDestinationReached += OnDestinationReached;
            navigation.OnNoPathFound += OnNoPathFound;

            cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                environment.Cancellation.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;

            try
            {
                // All command forms converge here. Navigation itself converts map
                // points, computes paths, steers, follows them, and detects arrival.
                Vector3[] points = [target.NavigationPoint];
                navigation.SetWayPoints(points);

                Console.WriteLine($"MoveTo target ({target.Description})");
                Console.WriteLine($"Current WorldPos={Format(playerReader.WorldPos)} " +
                    $"Direction={playerReader.Direction:F3}");

                Stopwatch timer = Stopwatch.StartNew();
                long nextLogMs = 0;
                Vector3 initialPosition = playerReader.WorldPos;
                int initialUiMapId = playerReader.UIMapId.Value;
                long forwardSince = -1;

                while (!destinationReached && !noPathFound &&
                    !environment.Cancellation.IsCancellationRequested &&
                    timer.ElapsedMilliseconds < NavigationTimeoutMs)
                {
                    // This is the same live update order used by the bot's addon thread.
                    if (positionGate is not null)
                    {
                        if (!positionGate.Update(out string liveError))
                            throw new InvalidOperationException($"Movement state lost: {liveError}");
                        if (playerReader.UIMapId.Value != initialUiMapId)
                            throw new InvalidOperationException("Player changed maps during the movement test.");
                        if (WinAPI.NativeMethods.GetForegroundWindow() != environment.Process.MainWindowHandle)
                            throw new InvalidOperationException("Game window lost focus during the movement test.");
                        if (input.IsKeyDown(forwardKey))
                        {
                            if (forwardSince < 0) forwardSince = timer.ElapsedMilliseconds;
                            if (timer.ElapsedMilliseconds - forwardSince > 2000 &&
                                playerReader.WorldPos.WorldDistanceXYTo(initialPosition) < 0.5f)
                                throw new InvalidOperationException("Forward input produced no observed movement within 2 seconds.");
                        }
                    }
                    else
                    {
                        screen.Update();
                        addonReader.Update();
                    }

                    // Use the production navigation tick; no movement or steering is
                    // performed by the tester itself.
                    navigation.Update(environment.Cancellation.Token);

                    if (timer.ElapsedMilliseconds >= nextLogMs)
                    {
                        Vector3 current = playerReader.WorldPos;
                        float distance = current.WorldDistanceXYTo(target.WorldPointForObservation);
                        logger.LogInformation(
                            "MoveTo current={Current} direction={Direction:F3} target={Target} distance={Distance:F2} waypoint={HasWaypoint} next={HasNext}",
                            Format(current), playerReader.Direction,
                            Format(target.WorldPointForObservation), distance,
                            navigation.HasWaypoint(), navigation.HasNext());
                        nextLogMs = timer.ElapsedMilliseconds + LogIntervalMs;
                    }

                    environment.Cancellation.Token.WaitHandle.WaitOne(UpdateIntervalMs);
                }

                if (destinationReached)
                {
                    if (positionGate is not null && playerReader.WorldPos.WorldDistanceXYTo(initialPosition) < 1)
                        throw new InvalidOperationException("Navigation reported arrival without observed movement.");
                    Console.WriteLine("MoveTo: PASS (Navigation.OnDestinationReached)");
                    Environment.ExitCode = 0;
                }
                else if (noPathFound)
                {
                    Fail("Navigation.OnNoPathFound");
                }
                else if (environment.Cancellation.IsCancellationRequested)
                {
                    Console.WriteLine("MoveTo: STOPPED (Ctrl+C)");
                    Environment.ExitCode = 130;
                }
                else
                {
                    Fail($"Navigation timeout after {(positionGate is null ? NavigationTimeoutMs : 20_000)} ms");
                }
            }
            finally
            {
                navigation.OnDestinationReached -= OnDestinationReached;
                navigation.OnNoPathFound -= OnNoPathFound;
            }
        }
        catch (Exception ex)
        {
            Fail($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (cancelHandler is not null)
                Console.CancelKeyPress -= cancelHandler;

            // Safety is deliberately layered on the formal components. Stop() releases
            // turn state, StopMovement() releases forward movement, StopMoving handles
            // the normal production stop path, and ConfigurableInput.Reset() is the
            // final key-state fallback.
            try { navigation?.Stop(); } catch (Exception ex) { logger.LogWarning(ex, "MoveTo Navigation.Stop failed"); }
            try { navigation?.StopMovement(); } catch (Exception ex) { logger.LogWarning(ex, "MoveTo Navigation.StopMovement failed"); }
            try { stopMoving?.Stop(); } catch (Exception ex) { logger.LogWarning(ex, "MoveTo StopMoving.Stop failed"); }
            try { input?.Reset(); } catch (Exception ex) { logger.LogWarning(ex, "MoveTo ConfigurableInput.Reset failed"); }

            // Navigation owns a pathfinder thread whose token is session-scoped and
            // separate from the live reader cancellation token. Cancel it before
            // disposing the scope so the test process can terminate cleanly.
            try { navigationCancellation?.Cancel(); } catch (Exception ex) { logger.LogWarning(ex, "MoveTo navigation cancellation failed"); }

            navigationScope?.Dispose();
            navigationServices?.Dispose();
            environment?.Dispose();
        }
    }

    private static bool TryBuildTarget(
        MoveCommand command,
        PlayerReader playerReader,
        out MoveTarget target,
        out string error)
    {
        switch (command.Kind)
        {
            case MoveKind.Forward:
            {
                Vector3 current = playerReader.WorldPos;
                Vector2 direction = DirectionCalculator.ToNormalRadianNoFlip(playerReader.Direction);
                Vector3 offset = new(direction.X * command.A, direction.Y * command.A, 0);

                // The target calculation is the only movement-specific calculation in
                // this tester. In the project's WoW direction convention this is the
                // actual forward vector; Navigation receives the resulting world point.
                Vector3 world = current + offset;
                target = new MoveTarget(world, world, $"forward {command.A.ToString("F2", CultureInfo.InvariantCulture)}");
                error = string.Empty;
                return true;
            }
            case MoveKind.World:
            {
                Vector3 world = new(command.A, command.B, command.C);
                target = new MoveTarget(world, world, $"world {Format(world)}");
                error = string.Empty;
                return true;
            }
            case MoveKind.Map:
            {
                Vector3 map = new(command.A, command.B, 0);
                Vector3 world = WorldMapAreaDB.ToWorld_FlipXY(map, playerReader.WorldMapArea);
                target = new MoveTarget(map, world, $"map {command.A.ToString("F2", CultureInfo.InvariantCulture)} {command.B.ToString("F2", CultureInfo.InvariantCulture)}");
                error = string.Empty;
                return true;
            }
            default:
                target = default;
                error = "Unknown moveto mode.";
                return false;
        }
    }

    private static bool TryParseCommand(
        string[] args,
        out MoveCommand command,
        out string error)
    {
        command = default;
        error = string.Empty;

        if (args.Length == 0)
        {
            error = "Missing mode.";
            return false;
        }

        string mode = args[0].ToLowerInvariant();
        switch (mode)
        {
            case "forward" when args.Length == 2 && TryFloat(args[1], out float distance) && distance > 0:
                command = new MoveCommand(MoveKind.Forward, distance, 0, 0);
                return true;
            case "world" when args.Length == 4 &&
                TryFloat(args[1], out float worldX) &&
                TryFloat(args[2], out float worldY) &&
                TryFloat(args[3], out float worldZ):
                command = new MoveCommand(MoveKind.World, worldX, worldY, worldZ);
                return true;
            case "map" when args.Length == 3 &&
                TryFloat(args[1], out float mapX) &&
                TryFloat(args[2], out float mapY):
                command = new MoveCommand(MoveKind.Map, mapX, mapY, 0);
                return true;
            default:
                error = "Expected: forward <distance>, world <x> <y> <z>, or map <x> <y>.";
                return false;
        }
    }

    private static bool TryFloat(string value, out float result) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) &&
        float.IsFinite(result);

    private static bool WaitForPlayerData(
        IWowScreen screen,
        AddonReader addonReader,
        PlayerReader playerReader,
        CancellationToken token,
        out string error)
    {
        Stopwatch timer = Stopwatch.StartNew();
        screen.Enabled = true;

        while (timer.ElapsedMilliseconds < PreflightTimeoutMs && !token.IsCancellationRequested)
        {
            screen.Update();
            addonReader.Update();

            if (addonReader.DataReady.IsSet &&
                playerReader.UIMapId.Value > 0 &&
                playerReader.HealthMax() > 0)
            {
                error = string.Empty;
                return true;
            }

            token.WaitHandle.WaitOne(50);
        }

        error =
            $"Live player data was not ready after {PreflightTimeoutMs} ms " +
            $"(DataReady={addonReader.DataReady.IsSet}, UIMapId={playerReader.UIMapId.Value}).";
        return false;
    }

    private static string Format(Vector3 value) =>
        $"({value.X:F3},{value.Y:F3},{value.Z:F3})";

    private static void PrintUsage(string error)
    {
        Console.WriteLine($"MoveTo: INVALID ({error})");
        Console.WriteLine("Usage:");
        Console.WriteLine("  moveto forward <distance>");
        Console.WriteLine("  moveto world <x> <y> <z>  (z=0 uses the verified terrain height)");
        Console.WriteLine("  moveto map <x> <y>");
        Console.WriteLine("  Uses moveto-region.json and moveto-windows.json from the current directory when present.");
        Console.WriteLine("  Add --region <file> [--dry-run] to override the region.");
        Console.WriteLine("  Add --input-settings <file> to use a saved input backend configuration.");
    }

    private static void Fail(string reason) =>
        Console.WriteLine($"MoveTo: FAIL ({reason})");

    private enum MoveKind
    {
        Forward,
        World,
        Map
    }

    private readonly record struct MoveCommand(MoveKind Kind, float A, float B, float C);

    private readonly record struct MoveTarget(
        Vector3 NavigationPoint,
        Vector3 WorldPointForObservation,
        string Description);
}
