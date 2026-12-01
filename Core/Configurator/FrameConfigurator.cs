using Game;

using Microsoft.Extensions.Logging;

using SharedLib;

using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

using System;
using System.Threading;

namespace Core;

public sealed partial class FrameConfigurator : IDisposable
{
    private enum Stage
    {
        Reset,
        DetectRunningGame,
        CheckGameWindowLocation,
        EnterConfigMode,
        WaitEnterConfigMode,
        ValidateMetaSize,
        CreateDataFrames,
        ReturnNormalMode,
        WaitReturnNormalMode,
        UpdateReader,
        ValidateData,
        Done
    }

    private Stage stage = Stage.Reset;

    private const int MAX_HEIGHT = 25; // this one just arbitrary number for sanity check
    private const int INTERVAL = 500;
    private const int CAPTURE_POLL_INTERVAL_MS = 50;
    private const int CONFIG_MODE_TIMEOUT_MS = 5000;

    private readonly ILogger<FrameConfigurator> logger;
    private readonly WowProcess process;
    private readonly IWowScreen screen;
    private readonly WowProcessInput input;
    private readonly AddonConfigurator addonConfigurator;
    private readonly Wait wait;
    private readonly IAddonDataProvider reader;
    private readonly ExecGameCommand command;

    private Thread? screenshotThread;
    private CancellationTokenSource cts = new();

    public DataFrameMeta DataFrameMeta { get; private set; } = DataFrameMeta.Empty;

    public DataFrame[] DataFrames { get; private set; } = Array.Empty<DataFrame>();
    public ProbeLayout? Probe { get; private set; }

    public bool Saved { get; private set; }
    public bool AddonNotVisible { get; private set; }

    public string ImageBase64 { private set; get; } = "iVBORw0KGgoAAAANSUhEUgAAAAUAAAAFCAYAAACNbyblAAAAHElEQVQI12P4//8/w38GIAXDIBKE0DHxgljNBAAO9TXL0Y4OHwAAAABJRU5ErkJggg==";

    private Rectangle screenRect = Rectangle.Empty;
    private Size size = Size.Empty;
    private long configWaitStarted;
    private bool requestedConfigMode;
    private readonly object calibrationSync = new();

    public event Action? OnUpdate;

    public FrameConfigurator(ILogger<FrameConfigurator> logger, Wait wait,
        WowProcess process, IAddonDataProvider reader,
        IWowScreen screen, WowProcessInput input,
        AddonConfigurator addonConfigurator, ExecGameCommand command)
    {
        this.logger = logger;
        this.wait = wait;
        this.process = process;
        this.screen = screen;
        // Configuration mode gives general addon readers a zero-filled
        // NullAddonDataProvider until frame setup completes. FrameConfigurator
        // must still read the pixels it just mapped, so prefer the live screen
        // provider when the screen implements it.
        this.reader = screen as IAddonDataProvider ?? reader;
        this.input = input;
        this.addonConfigurator = addonConfigurator;
        this.command = command;
    }

    public void Dispose()
    {
        cts.Cancel();
    }

    private void ManualConfigThread()
    {
        bool wasEnabled = screen.Enabled;
        screen.Enabled = true;
        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                DoConfig(false);

                OnUpdate?.Invoke();
                cts.Token.WaitHandle.WaitOne(INTERVAL);
            }
        }
        finally
        {
            lock (calibrationSync)
            {
                screen.Enabled = wasEnabled;
                screenshotThread = null;
            }
        }
    }

    private bool DoConfig(bool auto)
    {
        switch (stage)
        {
            case Stage.Reset:
                screenRect = Rectangle.Empty;
                size = Size.Empty;
                ResetConfigState();

                stage++;
                break;
            case Stage.DetectRunningGame:
                if (process.IsRunning)
                {
                    if (auto && logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation(
                            "Found WowProcess with pid={Id} {ProcessName}",
                            process.Id, process.ProcessName);
                    }
                    stage++;
                }
                else
                {
                    if (auto)
                    {
                        logger.LogWarning("WowProcess no longer running!");
                        return false;
                    }
                    stage--;
                }
                break;
            case Stage.CheckGameWindowLocation:
                screen.GetRectangle(out screenRect);
                if (screenRect.Location.X < 0 || screenRect.Location.Y < 0)
                {
                    logger.LogWarning("Client window outside of the visible area of the screen {Location}", screenRect.Location);
                    stage = Stage.Reset;

                    if (auto)
                    {
                        return false;
                    }
                }
                else
                {
                    AddonNotVisible = false;
                    stage++;

                    if (auto && logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation("Client window: {ScreenRect}", screenRect);
                    }
                }
                break;
            case Stage.EnterConfigMode:
                if (auto)
                {
                    Version? version = addonConfigurator.GetInstallVersion();
                    if (version == null)
                    {
                        stage = Stage.Reset;
                        logger.LogError("Addon is not installed!");
                        return false;
                    }
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation("Addon installed! Version: {Version}", version);
                        logger.LogInformation("Enter configuration mode.");
                    }
                    input.SetForegroundWindow();
                    wait.Fixed(INTERVAL);
                    SetInGameConfiguration(true);
                    configWaitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    stage = Stage.WaitEnterConfigMode;
                }
                else
                {
                    // Manual mode: just check if already in config mode
                    DataFrameMeta temp = GetDataFrameMeta();
                    if (DataFrameMeta == DataFrameMeta.Empty && temp != DataFrameMeta.Empty)
                    {
                        DataFrameMeta = temp;
                        stage = Stage.ValidateMetaSize;
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation("{DataFrameMeta}", DataFrameMeta);
                    }
                }
                break;
            case Stage.WaitEnterConfigMode:
                {
                    DataFrameMeta temp = GetDataFrameMeta();
                    if (DataFrameMeta == DataFrameMeta.Empty && temp != DataFrameMeta.Empty)
                    {
                        DataFrameMeta = temp;
                        stage = Stage.ValidateMetaSize;
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation("{DataFrameMeta}", DataFrameMeta);
                    }
                    else
                    {
                        if (System.Diagnostics.Stopwatch.GetElapsedTime(configWaitStarted).TotalMilliseconds >= CONFIG_MODE_TIMEOUT_MS)
                        {
                            logger.LogError(
                                "No addon configuration marker found in the WoW capture after {Timeout} ms. Check that /{Command} on displays the setup colours.",
                                CONFIG_MODE_TIMEOUT_MS, addonConfigurator.Config.Command);
                            stage = Stage.Reset;
                            if (auto) return false;
                        }
                    }
                }
                break;
            case Stage.ValidateMetaSize:
                size = DataFrameMeta.EstimatedSize(screenRect);
                if (!size.IsEmpty &&
                    size.Width <= screenRect.Size.Width &&
                    size.Height <= screenRect.Size.Height &&
                    size.Height <= MAX_HEIGHT)
                {
                    stage++;
                }
                else
                {
                    logger.LogWarning("Addon Rect({Size}) size issue. Either too small or too big!", size);
                    stage = Stage.Reset;

                    if (auto)
                        return false;
                }
                break;
            case Stage.CreateDataFrames:
                {
                    // WoW UI scaling can make physical pixels larger than the
                    // logical size encoded by the addon.
                    int scanWidth = Math.Min(screenRect.Width, Math.Max(size.Width + 256, 512));
                    int scanHeight = Math.Min(screenRect.Height, Math.Max(size.Height + 64, 128));
                    using var cropped = screen.ScreenImage.Clone(x => x.Crop(scanWidth, scanHeight));

                    if (!auto)
                        ImageBase64 = cropped.ToBase64String(JpegFormat.Instance);

                    DataFrames = FrameConfig.CreateFrames(DataFrameMeta, cropped);
                    Probe = ProbeLayout.TryLocate(screen.ScreenImage, out ProbeLayout layout) ? layout : null;
                    if (DataFrames.Length == DataFrameMeta.Count)
                    {
                        stage++;
                    }
                    else
                    {
                        logger.LogWarning("DataFrameMeta and FrameConfig dosen't match Frames: ({FrameCount}) != Meta: ({MetaCount})", DataFrames.Length, DataFrameMeta.Count);
                        stage = Stage.Reset;

                        if (auto)
                            return false;
                    }
                    break;
                }
            case Stage.ReturnNormalMode:
                if (auto)
                {
                    logger.LogInformation("Exit configuration mode.");
                    input.SetForegroundWindow();
                    SetInGameConfiguration(false);
                    configWaitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    stage = Stage.WaitReturnNormalMode;
                }
                else
                {
                    // Manual mode: just check if already in normal mode
                    DataFrameMeta temp = GetDataFrameMeta();
                    if (temp == DataFrameMeta.Empty)
                    {
                        if (logger.IsEnabled(LogLevel.Debug))
                            logger.LogDebug(temp.ToString());
                        stage = Stage.UpdateReader;
                    }
                }
                break;
            case Stage.WaitReturnNormalMode:
                {
                    DataFrameMeta temp = GetDataFrameMeta();
                    if (temp == DataFrameMeta.Empty)
                    {
                        if (logger.IsEnabled(LogLevel.Debug))
                            logger.LogDebug(temp.ToString());
                        stage = Stage.UpdateReader;
                    }
                    else
                    {
                        if (System.Diagnostics.Stopwatch.GetElapsedTime(configWaitStarted).TotalMilliseconds >= CONFIG_MODE_TIMEOUT_MS)
                        {
                            logger.LogError("Unable to return normal mode!");
                            ResetConfigState();
                            return false;
                        }
                    }
                }
                break;
            case Stage.UpdateReader:
                reader.InitFrames(DataFrames);
                configWaitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                stage++;
                break;
            case Stage.ValidateData:
                reader.UpdateData();
                if (TryResolveRaceAndClass(out UnitRace race, out UnitClass @class, out ClientVersion clientVersion))
                {
                    if (auto)
                    {
                        LogFoundPlayer(logger, clientVersion, race, @class);
                    }

                    stage++;
                }
                else if (System.Diagnostics.Stopwatch.GetElapsedTime(configWaitStarted).TotalMilliseconds >= CONFIG_MODE_TIMEOUT_MS)
                {
                    int rawCell46 = reader.Data.Length > 46 ? reader.GetInt(46) : -1;
                    logger.LogError(
                        "Unable to identify ClientVersion UnitRace and UnitClass! RawCell46={RawCell46} DataLength={DataLength}",
                        rawCell46, reader.Data.Length);
                    LogCell46CaptureDiagnostic(rawCell46);
                    string? frameError = FrameErrorDiagnostic.Read(screen.ScreenImage, DataFrames);
                    if (frameError != null)
                        logger.LogError("Addon frame error: {FrameError}", frameError);
                    stage = Stage.Reset;

                    if (auto)
                        return false;
                }
                break;
            case Stage.Done:
                return false;
            default:
                break;
        }

        return true;
    }


    private void ResetConfigState()
    {
        screenRect = Rectangle.Empty;
        size = Size.Empty;

        AddonNotVisible = true;
        stage = Stage.Reset;
        Saved = false;

        DataFrameMeta = DataFrameMeta.Empty;
        DataFrames = Array.Empty<DataFrame>();
        Probe = null;

        reader.InitFrames(DataFrames);

        logger.LogDebug("ResetConfigState");
    }

    private DataFrameMeta GetDataFrameMeta()
    {
        // The WoW client can occupy the first few rows of the client area even
        // with third-party addons disabled. Find the metadata marker instead of
        // assuming it is visible at (0, 0).
        int maxX = Math.Min(screen.ScreenImage.Width, 256);
        int maxY = Math.Min(screen.ScreenImage.Height, FrameConfigMeta.TopOffset + 64);

        for (int y = 0; y < maxY; y++)
        {
            ReadOnlySpan<Bgra32> row = screen.ScreenImage.DangerousGetPixelRowMemory(y).Span;
            for (int x = 0; x < maxX; x++)
            {
                DataFrameMeta meta = FrameConfig.GetMeta(row[x]);
                // Keep the fixed layout markers while accepting the configured
                // cell size (1-9). Cell size is an addon configuration value,
                // not part of the C# reader's fixed protocol.
                if (meta == DataFrameMeta.Empty ||
                    meta.Spacing != 1 ||
                    meta.Sizes < 1 ||
                    meta.Sizes > 9 ||
                    meta.Rows != 1 ||
                    !FrameConfigMeta.SupportsCellCount(meta.Count))
                {
                    continue;
                }

                int expectedHash = meta.Spacing * 10000000 +
                    meta.Sizes * 100000 +
                    meta.Rows * 1000 +
                    meta.Count;
                if (meta.Hash == expectedHash)
                    return meta;
            }
        }

        return DataFrameMeta.Empty;
    }

    public void ToggleManualConfig()
    {
        lock (calibrationSync)
        {
            if (screenshotThread != null)
            {
                cts.Cancel();
                return;
            }

            ResetConfigState();

            cts.Dispose();
            cts = new();
            screenshotThread = new Thread(ManualConfigThread);
            screenshotThread.Start();
        }
    }

    public bool FinishConfig()
    {
        Version? version = addonConfigurator.GetInstallVersion();
        if (version == null ||
            DataFrames.Length == 0 ||
            DataFrameMeta.Count == 0 ||
            DataFrames.Length != DataFrameMeta.Count ||
            !TryResolveRaceAndClass(out _, out _, out _))
        {
            logger.LogInformation("Frame configuration was incomplete! Please try again, after resolving the previusly mentioned issues...");
            ResetConfigState();
            return false;
        }

        screen.GetRectangle(out Rectangle rect);
        FrameConfig.Save(rect, version, DataFrameMeta, DataFrames, Probe);
        if (screen is IProbeCapture capture) capture.ConfigureProbe(Probe);
        logger.LogInformation("Frame configuration was successful! Configuration saved!");
        Saved = true;

        return true;
    }

    public bool StartAutoConfig()
    {
        if (!Monitor.TryEnter(calibrationSync))
            return false;

        try
        {
            if (screenshotThread != null)
                return false;

            return RunAutoConfig();
        }
        finally
        {
            Monitor.Exit(calibrationSync);
        }
    }

    private bool RunAutoConfig()
    {
        bool wasEnabled = screen.Enabled;
        screen.Enabled = true;
        stage = Stage.Reset;

        try
        {
            // Setup pixels are read from the captured image. There is no
            // decoded addon clock before calibration or while setup is active.
            while (DoConfig(true))
                wait.Fixed(CAPTURE_POLL_INTERVAL_MS);

            return stage == Stage.Done && FinishConfig();
        }
        finally
        {
            screen.Enabled = wasEnabled;
            if (requestedConfigMode)
                SetInGameConfiguration(false);
        }
    }

    public static void DeleteConfig()
    {
        FrameConfig.Delete();
    }

    private void SetInGameConfiguration(bool enabled)
    {
        string name = addonConfigurator.Config.Command;
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("Addon command is not configured.");
        command.Run($"/{name} {(enabled ? "on" : "off")}");
        requestedConfigMode = enabled;
    }

    public bool TryResolveRaceAndClass(out UnitRace race, out UnitClass @class, out ClientVersion version)
    {
        if (reader.Data.Length <= 46)
        {
            race = 0;
            @class = 0;
            version = 0;
            return false;
        }

        int value = reader.GetInt(46);

        // FACTION_ID * 1000000 + RACE_ID * 10000 + CLASS_ID * 100 + ClientVersion
        race = (UnitRace)(value / 10000 % 100);
        @class = (UnitClass)(value / 100 % 100);
        version = (ClientVersion)(value % 100);

        return Enum.IsDefined(race) && Enum.IsDefined(@class) && Enum.IsDefined(version) &&
            race != UnitRace.None && @class != UnitClass.None && version != ClientVersion.None;
    }

    private void LogCell46CaptureDiagnostic(int rawCell46)
    {
        if (DataFrames.Length <= 46)
            return;

        DataFrame cell = DataFrames[46];
        Image<Bgra32> image = screen.ScreenImage;
        if ((uint)cell.X >= (uint)image.Width || (uint)cell.Y >= (uint)image.Height)
        {
            logger.LogError(
                "Frame capture diagnostic: cell46 index={Index} point=({X},{Y}) is outside image={Width}x{Height}; frames={FrameCount} data={DataLength}",
                cell.Index, cell.X, cell.Y, image.Width, image.Height, DataFrames.Length, reader.Data.Length);
            return;
        }

        Bgra32 cellPixel = image.DangerousGetPixelRowMemory(cell.Y).Span[cell.X];
        Bgra32 firstPixel = ReadFramePixel(DataFrames[0], image);
        Bgra32 lastPixel = ReadFramePixel(DataFrames[^1], image);
        logger.LogError(
            "Frame capture diagnostic: cell46 index={Index} point=({X},{Y}) rgb=({R},{G},{B}) data={DataValue}; first rgb=({FirstR},{FirstG},{FirstB}); last rgb=({LastR},{LastG},{LastB}); frames={FrameCount} image={Width}x{Height}",
            cell.Index, cell.X, cell.Y, cellPixel.R, cellPixel.G, cellPixel.B, rawCell46,
            firstPixel.R, firstPixel.G, firstPixel.B,
            lastPixel.R, lastPixel.G, lastPixel.B,
            DataFrames.Length, image.Width, image.Height);
    }

    private static Bgra32 ReadFramePixel(DataFrame frame, Image<Bgra32> image)
    {
        if ((uint)frame.X >= (uint)image.Width || (uint)frame.Y >= (uint)image.Height)
            return default;
        return image.DangerousGetPixelRowMemory(frame.Y).Span[frame.X];
    }

    [LoggerMessage(
        EventId = 2000,
        Level = LogLevel.Information,
        Message = "Found {ClientVersion} {Race} {Class}!")]
    static partial void LogFoundPlayer(ILogger logger, ClientVersion clientVersion, UnitRace race, UnitClass @class);
}
