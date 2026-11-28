//#define SAVE_ADDON_IMAGE
//#define SAVE_SCREEN_IMAGE
//#define SAVE_RAW_FRAME
//#define SAVE_MINIMAP_IMAGE

using Game;

using Microsoft.Extensions.Logging;

using SharpGen.Runtime;

using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

using SharedLib;

using WinAPI;

using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

using static WinAPI.NativeMethods;

namespace Core;

/// <summary>
/// Windows Graphics Capture based screen capture implementation.
/// Supports capturing WoW window even when it's behind other windows.
/// Requires Windows 10 version 2004 (build 19041) or later for borderless capture.
/// </summary>
public sealed partial class WowScreenWGC : IWowScreen, IAddonDataProvider, IGpuTextureProvider, IProbeCapture
{
    private readonly ProbeCapture probeCapture = new();
    public ProbeObservation? ProbeObservation => probeCapture.Observation;
    public void ConfigureProbe(ProbeLayout? layout) =>
        probeCapture.Configure(layout, StartupClientVersion.IsForeverProduct(process.ClientProduct));
    private static readonly Bgra32 addonLastColor = new(30, 132, 129, 255);

    private readonly ILogger<WowScreenWGC> logger;
    private readonly WowProcess process;
    private const int Bgra32Size = ScreenCaptureHelper.Bgra32Size;

    public event Action? OnChanged;

    public bool Enabled { get => true; set { } }
    public bool EnablePostProcess { get => true; set { } }
    public bool MinimapEnabled { get; set; }

    public Rectangle ScreenRect => screenRect;
    private Rectangle screenRect;

    public Image<Bgra32> ScreenImage { get; private set; }

    // ScreenImage is read by several worker threads. Keep replaced images alive
    // until the capture object is disposed so a reader that already obtained the
    // old reference cannot observe a disposed image during a resize.
    private readonly List<Image<Bgra32>> retiredScreenImages = [];

    private readonly SixLabors.ImageSharp.Configuration ContiguousJpegConfiguration
        = new(new JpegConfigurationModule()) { PreferContiguousImageBuffers = true };

    public const int MiniMapSize = 200;
    public Rectangle MiniMapRect { get; private set; }
    public Image<Bgra32> MiniMapImage { get; init; }

    public MinimapSettings MinimapSettings =>
        Data.Length > 2
        ? new(Data[16], Data[17])
        : new(9013, 220016); //debug only

    // D3D11 resources
    private static readonly FeatureLevel[] s_featureLevels =
    [
        FeatureLevel.Level_12_1,
        FeatureLevel.Level_12_0,
        FeatureLevel.Level_11_0,
    ];

    // Cached reflection for borderless capture (IsBorderRequired not in SDK 19041)
    private static readonly PropertyInfo? s_borderRequiredProp = typeof(GraphicsCaptureSession)
        .GetProperty("IsBorderRequired", BindingFlags.Public | BindingFlags.Instance);

    private readonly ID3D11Device device;
    private readonly ID3D11DeviceContext deviceContext;

    // WGC resources
    private readonly IDirect3DDevice winrtDevice;
    private GraphicsCaptureItem? captureItem;
    private Direct3D11CaptureFramePool? framePool;
    private GraphicsCaptureSession? captureSession;

    private bool deviceRemoved;

    // Double-buffer: WGC writes async, Update() reads
    private readonly object frameLock = new();
    private ID3D11Texture2D? writeStagingTexture;
    private ID3D11Texture2D? readStagingTexture;
    private SizeInt32 stagingTextureSize;
    private SizeInt32 latestFrameSize;
    private bool hasNewFrame;

    // IGpuTextureProvider -- Default-usage copy for GPU compute shader
    private ID3D11Texture2D? gpuTextureCopy;
    private SizeInt32 gpuTextureSize;

    ID3D11Device IGpuTextureProvider.Device => device;
    ID3D11DeviceContext IGpuTextureProvider.DeviceContext => deviceContext;

    ID3D11Texture2D? IGpuTextureProvider.GetCapturedTexture()
    {
        lock (frameLock)
        {
            return gpuTextureCopy;
        }
    }

    // Client area offset (WGC captures full window including title bar)
    private Point clientOffset;

    // IAddonDataProvider
    private SixLabors.ImageSharp.Size addonSize;
    private DataFrame[] frames = null!;
    private Image<Bgra32> addonImage = null!;
    private bool loggedInvalidAddonSentinels;
    private bool loggedScreenSizeMismatch;

    public int[] Data { get; private set; } = [];
    public StringBuilder TextBuilder { get; } = new(3);

    public WowScreenWGC(ILogger<WowScreenWGC> logger, WowProcess process, DataFrame[] frames)
    {
        this.logger = logger;
        this.process = process;

        GetRectangle(out screenRect);
        clientOffset = NativeMethods.GetClientAreaOffset(process.MainWindowHandle);
        ScreenImage = new(ContiguousJpegConfiguration, screenRect.Width, screenRect.Height);

        MiniMapRect = new(0, 0, MiniMapSize, MiniMapSize);
        MiniMapImage = new(ContiguousJpegConfiguration, MiniMapSize, MiniMapSize);

        // Create D3D11 device
        D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            s_featureLevels,
            out device!);

        deviceContext = device.ImmediateContext;

        using (ID3D11Multithread multithread = device.QueryInterface<ID3D11Multithread>())
        {
            multithread.SetMultithreadProtected(true);
        }

        // Create WinRT device for WGC
        winrtDevice = GraphicsCaptureInterop.CreateDirect3DDeviceFromD3D11(device)
            ?? throw new InvalidOperationException("Failed to create WinRT Direct3D device");

        InitFrames(frames);
        InitializeCapture();

        LogWgcInitialized(logger, screenRect, clientOffset.X, clientOffset.Y, GraphicsCaptureInterop.IsBorderlessSupported);
    }

    private void InitializeCapture()
    {
        // Create capture item for WoW window
        captureItem = GraphicsCaptureInterop.CreateCaptureItemForWindow(process.MainWindowHandle)
            ?? throw new InvalidOperationException(
                $"Failed to create GraphicsCaptureItem for window handle {process.MainWindowHandle}");

        // Subscribe to size changes
        captureItem.Closed += OnCaptureItemClosed;

        // Create frame pool with room for 2 frames
        framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            captureItem.Size);

        framePool.FrameArrived += OnFrameArrived;

        // Create capture session
        captureSession = framePool.CreateCaptureSession(captureItem);

        TryConfigureCaptureSession(captureSession);

        captureSession.StartCapture();
    }

    private void OnCaptureItemClosed(GraphicsCaptureItem sender, object args)
    {
        logger.LogWarning("Capture item closed - WoW window may have been closed");
        StopCapture();
    }

    private int frameCount;
    private int successfulFrameCount;
    private int processedFrameCount;
    private int mapAttemptCount;
    private int droppedFrameCount;
    private long lastCallbackDiagnostic;
    private long lastProcessedDiagnostic;
    private long lastNoFrameDiagnostic;
    private long lastDroppedFrameDiagnostic;

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        frameCount++;

        using Direct3D11CaptureFrame? frame = sender.TryGetNextFrame();
        if (frame == null)
        {
            logger.LogWarning("OnFrameArrived: TryGetNextFrame returned null (frame #{FrameCount})", frameCount);
            return;
        }

        // Get the surface and convert to D3D11 texture
        IDirect3DSurface surface = frame.Surface;
        IntPtr dxgiSurfacePtr = GraphicsCaptureInterop.GetDXGISurface(surface, out int hresult);

        if (dxgiSurfacePtr == IntPtr.Zero)
        {
            logger.LogWarning("OnFrameArrived: GetDXGISurface returned Zero, HRESULT=0x{Hr:X8} (frame #{FrameCount})",
                hresult, frameCount);
            return;
        }

        try
        {
            using IDXGISurface dxgiSurface = new(dxgiSurfacePtr);
            using ID3D11Texture2D frameTexture = dxgiSurface.QueryInterface<ID3D11Texture2D>();

            if (!Monitor.TryEnter(frameLock))
            {
                int dropped = Interlocked.Increment(ref droppedFrameCount);
                long now = Environment.TickCount64;
                long last = Interlocked.Read(ref lastDroppedFrameDiagnostic);
                if (now - last >= 5000 &&
                    Interlocked.CompareExchange(ref lastDroppedFrameDiagnostic, now, last) == last)
                {
                    logger.LogWarning(
                        "WGC dropped frame while staging readback is active: callbacks={FrameCount}, dropped={DroppedFrameCount}",
                        frameCount, dropped);
                }
                return;
            }

            try
            {
                Texture2DDescription sourceDescription = frameTexture.Description;
                // WGC can briefly advertise the restored window's new content
                // size on a texture still allocated at the previous size.
                SixLabors.ImageSharp.Size boundedSize = ScreenCaptureHelper.ClampContentSize(
                    frame.ContentSize.Width, frame.ContentSize.Height, (int)sourceDescription.Width, (int)sourceDescription.Height);
                SizeInt32 contentSize = new() { Width = boundedSize.Width, Height = boundedSize.Height };
                if (contentSize.Width <= 0 || contentSize.Height <= 0) return;

                // Recreate staging textures only when frame size changes
                if (writeStagingTexture == null ||
                    stagingTextureSize.Width != (int)sourceDescription.Width ||
                    stagingTextureSize.Height != (int)sourceDescription.Height)
                {
                    writeStagingTexture?.Dispose();
                    readStagingTexture?.Dispose();

                    Texture2DDescription desc = frameTexture.Description;
                    desc.Usage = ResourceUsage.Staging;
                    desc.BindFlags = BindFlags.None;
                    desc.CPUAccessFlags = CpuAccessFlags.Read;
                    desc.MiscFlags = ResourceOptionFlags.None;

                    writeStagingTexture = device.CreateTexture2D(desc);
                    readStagingTexture = device.CreateTexture2D(desc);
                    stagingTextureSize = new() { Width = (int)sourceDescription.Width, Height = (int)sourceDescription.Height };
                }

                deviceContext.CopyResource(writeStagingTexture, frameTexture);

                // Copy client area only to GPU texture for compute shader
                // (WGC captures full window including title bar; match CPU path)
                // Clamp to frame content bounds to avoid out-of-bounds copy
                // during window resize or DPI changes
                int gpuCopyWidth = Math.Min(screenRect.Width, contentSize.Width - clientOffset.X);
                int gpuCopyHeight = Math.Min(screenRect.Height, contentSize.Height - clientOffset.Y);

                if (gpuCopyWidth > 0 && gpuCopyHeight > 0)
                {
                    if (gpuTextureCopy == null ||
                        gpuTextureSize.Width != gpuCopyWidth ||
                        gpuTextureSize.Height != gpuCopyHeight)
                    {
                        Texture2DDescription gpuDesc = frameTexture.Description;
                        gpuDesc.Width = (uint)gpuCopyWidth;
                        gpuDesc.Height = (uint)gpuCopyHeight;
                        gpuDesc.Usage = ResourceUsage.Default;
                        gpuDesc.BindFlags = BindFlags.ShaderResource;
                        gpuDesc.CPUAccessFlags = CpuAccessFlags.None;
                        gpuDesc.MiscFlags = ResourceOptionFlags.None;

                        ID3D11Texture2D? oldGpuTexture = gpuTextureCopy;
                        gpuTextureCopy = device.CreateTexture2D(gpuDesc);
                        gpuTextureSize = new SizeInt32
                        {
                            Width = gpuCopyWidth,
                            Height = gpuCopyHeight
                        };
                        oldGpuTexture?.Dispose();
                    }

                    Box clientBox = new(
                        clientOffset.X, clientOffset.Y, 0,
                        clientOffset.X + gpuCopyWidth,
                        clientOffset.Y + gpuCopyHeight, 1);
                    deviceContext.CopySubresourceRegion(
                        gpuTextureCopy, 0, 0, 0, 0,
                        frameTexture, 0, clientBox);
                }

                // Update holds the same lock until Unmap. Publish the texture
                // and its dimensions together; resizing cannot dispose a
                // texture while the consumer is reading it.
                (writeStagingTexture, readStagingTexture) = (readStagingTexture, writeStagingTexture);

                latestFrameSize = contentSize;
                hasNewFrame = true;
                successfulFrameCount++;
            }
            finally
            {
                Monitor.Exit(frameLock);
            }

            if (successfulFrameCount == 1)
            {
                LogFirstFrameCaptured(logger, latestFrameSize.Width, latestFrameSize.Height, dxgiSurfacePtr);
            }
            else
            {
                long now = Environment.TickCount64;
                long last = Interlocked.Read(ref lastCallbackDiagnostic);
                if (now - last >= 5000 &&
                    Interlocked.CompareExchange(ref lastCallbackDiagnostic, now, last) == last)
                {
                    logger.LogInformation(
                        "WGC frame stream active: callbacks={FrameCount}, successful={SuccessfulFrameCount}, size={Width}x{Height}",
                        frameCount, successfulFrameCount, latestFrameSize.Width, latestFrameSize.Height);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OnFrameArrived: Error processing captured frame #{FrameCount}", frameCount);
        }
    }

    /// <summary>
    /// Configures capture session: disables cursor capture (available since SDK 19041)
    /// and attempts borderless capture via reflection (build 20348+).
    /// </summary>
    private void TryConfigureCaptureSession(GraphicsCaptureSession session)
    {
        session.IsCursorCaptureEnabled = false;

        if (!GraphicsCaptureInterop.IsBorderlessSupported)
            return;

        try
        {
            s_borderRequiredProp?.SetValue(session, false);
            logger.LogDebug("Borderless capture enabled via reflection");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not enable borderless capture - yellow border may appear");
        }
    }

    public void Dispose()
    {
        StopCapture();

        winrtDevice?.Dispose();
        gpuTextureCopy?.Dispose();
        writeStagingTexture?.Dispose();
        readStagingTexture?.Dispose();
        ScreenImage.Dispose();
        foreach (Image<Bgra32> retired in retiredScreenImages)
            retired.Dispose();
        retiredScreenImages.Clear();
        deviceContext?.Dispose();
        device?.Dispose();
    }

    private void ResizeScreenImage(int width, int height)
    {
        if (width <= 0 || height <= 0 || (ScreenImage.Width == width && ScreenImage.Height == height))
            return;

        Image<Bgra32> replacement = new(ContiguousJpegConfiguration, width, height);
        Image<Bgra32> previous = ScreenImage;
        ScreenImage = replacement;
        retiredScreenImages.Add(previous);
        loggedScreenSizeMismatch = false;
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Screen image resized to {Width}x{Height}", width, height);
    }

    private void StopCapture()
    {
        try { captureSession?.Dispose(); }
        catch (Exception ex) { logger.LogDebug(ex, "Error disposing capture session"); }
        captureSession = null;

        try { framePool?.Dispose(); }
        catch (Exception ex) { logger.LogDebug(ex, "Error disposing frame pool"); }
        framePool = null;

        if (captureItem != null)
        {
            captureItem.Closed -= OnCaptureItemClosed;
            captureItem = null;
        }
    }

    public void InitFrames(DataFrame[] frames)
    {
        try { ConfigureProbe(FrameConfig.Exists() ? FrameConfig.Load().Probe : null); }
        catch { ConfigureProbe(null); }
        this.frames = frames;
        Data = new int[frames.Length];
        loggedInvalidAddonSentinels = false;

        addonSize = new();
        for (int i = 0; i < frames.Length; i++)
        {
            addonSize.Width = Math.Max(addonSize.Width, frames[i].X);
            addonSize.Height = Math.Max(addonSize.Height, frames[i].Y);
        }
        addonSize.Width++;
        addonSize.Height++;

        addonImage = new(ContiguousJpegConfiguration, addonSize.Width, addonSize.Height);

        LogDataFrames(logger, frames.Length, addonSize);
    }

    [SkipLocalsInit]
    public void Update()
    {
        if (deviceRemoved)
            return;

        // Get latest window rect
        GetRectangle(out Rectangle newRect);

        // Handle window resize
        if (newRect != screenRect)
            clientOffset = NativeMethods.GetClientAreaOffset(process.MainWindowHandle);
        if (newRect.Width != screenRect.Width || newRect.Height != screenRect.Height)
        {
            screenRect = newRect;
            ResizeScreenImage(screenRect.Width, screenRect.Height);
            RecreateFramePool();
        }
        screenRect = newRect;

        // A pending write used to set hasNewFrame without swapping textures
        // while processingFrame was true. The next Update then read the old
        // texture with the new frame's size, losing the newest capture.
        Monitor.Enter(frameLock);
        try
        {
        if (!hasNewFrame || readStagingTexture == null)
        {
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref lastNoFrameDiagnostic);
            if (now - last >= 5000 &&
                Interlocked.CompareExchange(ref lastNoFrameDiagnostic, now, last) == last)
            {
                logger.LogWarning(
                    "WGC waiting for frames: callbacks={FrameCount}, successful={SuccessfulFrameCount}, processed={ProcessedFrameCount}, hasNewFrame={HasNewFrame}",
                    frameCount, successfulFrameCount, processedFrameCount, hasNewFrame);
            }
            return;
        }
        ID3D11Texture2D frameToProcess = readStagingTexture;
        SizeInt32 frameSize = latestFrameSize;
        hasNewFrame = false;

        try
        {
            int mapAttempt = Interlocked.Increment(ref mapAttemptCount);
            if (mapAttempt <= 5)
            {
                logger.LogInformation(
                    "WGC staging Map starting: attempt={MapAttempt}, callbacks={FrameCount}, successful={SuccessfulFrameCount}, processed={ProcessedFrameCount}, size={Width}x{Height}",
                    mapAttempt, frameCount, successfulFrameCount, processedFrameCount, frameSize.Width, frameSize.Height);
            }
            MappedSubresource resource = deviceContext.Map(frameToProcess, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            if (mapAttempt <= 5)
                logger.LogInformation("WGC staging Map returned: attempt={MapAttempt}, rowPitch={RowPitch}", mapAttempt, resource.RowPitch);
            try
            {
                int rowPitch = (int)resource.RowPitch;
                ReadOnlySpan<byte> fullFrame = resource.AsSpan(frameSize.Height * rowPitch);

#if SAVE_RAW_FRAME
                SaveRawFrame(fullFrame, rowPitch, frameSize);
#endif

                if (frames.Length > 2)
                    UpdateAddonImage(fullFrame, rowPitch, frameSize);

                if (Enabled || probeCapture.Enabled)
                    UpdateScreenImage(fullFrame, rowPitch, frameSize);

                if (MinimapEnabled)
                    UpdateMinimapImage(fullFrame, rowPitch, frameSize);

                processedFrameCount++;
                long now = Environment.TickCount64;
                long last = Interlocked.Read(ref lastProcessedDiagnostic);
                if (now - last >= 5000 &&
                    Interlocked.CompareExchange(ref lastProcessedDiagnostic, now, last) == last)
                {
                    logger.LogInformation(
                        "WGC frame processing active: callbacks={FrameCount}, successful={SuccessfulFrameCount}, processed={ProcessedFrameCount}",
                        frameCount, successfulFrameCount, processedFrameCount);
                }
            }
            finally
            {
                deviceContext.Unmap(frameToProcess, 0);
                if (mapAttempt <= 5)
                    logger.LogInformation("WGC staging Unmap completed: attempt={MapAttempt}", mapAttempt);
            }
        }
        catch (SharpGenException) when (CheckDeviceRemoved())
        {
            // Device lost — silently stop capturing
        }
        catch (Exception ex)
        {
            // Window resize/DPI transitions can briefly produce a frame whose
            // dimensions do not match the image buffer. Drop that frame instead
            // of allowing the addon thread to terminate the bot process.
            logger.LogWarning(ex, "Skipping invalid WGC frame {Width}x{Height}", frameSize.Width, frameSize.Height);
        }
        }
        finally
        {
            Monitor.Exit(frameLock);
        }
    }

#if SAVE_RAW_FRAME
    private bool rawFrameSaved;
    private void SaveRawFrame(ReadOnlySpan<byte> fullFrame, int rowPitch, SizeInt32 frameSize)
    {
        if (rawFrameSaved)
            return;

        try
        {
            using Image<Bgra32> rawImage = new(frameSize.Width, frameSize.Height);
            if (rawImage.DangerousTryGetSinglePixelMemory(out Memory<Bgra32> memory))
            {
                Span<byte> dest = MemoryMarshal.Cast<Bgra32, byte>(memory.Span);
                ScreenCaptureHelper.CopyRegion(fullFrame, rowPitch, 0, 0, dest, frameSize.Width, frameSize.Height);

                rawImage.SaveAsJpeg("raw_frame_wgc.jpg");
                logger.LogInformation("Saved raw frame: {Width}x{Height}", frameSize.Width, frameSize.Height);
            }

            rawFrameSaved = true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to save raw frame");
        }
    }
#endif

    private bool CheckDeviceRemoved()
    {
        try
        {
            if (device.DeviceRemovedReason.Success)
                return false;
        }
        catch { }

        deviceRemoved = true;
        logger.LogError("GPU device removed (DXGI_ERROR_DEVICE_REMOVED). Screen capture disabled. Restart the bot to recover.");
        return true;
    }

    private void RecreateFramePool()
    {
        if (captureItem == null || framePool == null)
            return;

        try
        {
            SizeInt32 size = new()
            {
                Width = screenRect.Width,
                Height = screenRect.Height
            };

            framePool.Recreate(
                winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                size);

            LogFramePoolRecreated(logger, screenRect.Width, screenRect.Height);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to recreate frame pool");
        }
    }

    [SkipLocalsInit]
    private void UpdateAddonImage(ReadOnlySpan<byte> fullFrame, int rowPitch, SizeInt32 frameSize)
    {
        if (!addonImage.DangerousTryGetSinglePixelMemory(out Memory<Bgra32> memory))
            return;

        // WGC captures full window including title bar/borders, offset to client area
        if (!RegionFitsInFrame(clientOffset.X, clientOffset.Y, addonSize.Width, addonSize.Height, frameSize))
            return;

        Span<byte> dest = MemoryMarshal.Cast<Bgra32, byte>(memory.Span);
        ScreenCaptureHelper.CopyRegion(fullFrame, rowPitch, clientOffset.X, clientOffset.Y, dest, addonSize.Width, addonSize.Height);

#if SAVE_ADDON_IMAGE
        addonImage.SaveAsJpeg("addon_wgc.jpg");
#endif
    }

    [SkipLocalsInit]
    private void UpdateScreenImage(ReadOnlySpan<byte> fullFrame, int rowPitch, SizeInt32 frameSize)
    {
        if (!ScreenImage.DangerousTryGetSinglePixelMemory(out Memory<Bgra32> memory))
            return;

        // The capture item can report a transient desktop-sized frame while
        // WoW is minimized, restored, or moved between DPI contexts. Never
        // copy more pixels than the destination image can hold.
        int copyWidth = Math.Min(screenRect.Width, ScreenImage.Width);
        int copyHeight = Math.Min(screenRect.Height, ScreenImage.Height);
        if (copyWidth <= 0 || copyHeight <= 0)
            return;
        if (copyWidth != screenRect.Width || copyHeight != screenRect.Height)
        {
            if (!loggedScreenSizeMismatch)
            {
                loggedScreenSizeMismatch = true;
                logger.LogWarning(
                    "WGC frame/window size mismatch; limiting screen copy to {CopyWidth}x{CopyHeight} (window {WindowWidth}x{WindowHeight}, image {ImageWidth}x{ImageHeight})",
                    copyWidth, copyHeight, screenRect.Width, screenRect.Height, ScreenImage.Width, ScreenImage.Height);
            }
        }
        else
        {
            loggedScreenSizeMismatch = false;
        }

        // Copy client area (offset past title bar/borders)
        if (!RegionFitsInFrame(clientOffset.X, clientOffset.Y, copyWidth, copyHeight, frameSize))
            return;

        Span<byte> dest = MemoryMarshal.Cast<Bgra32, byte>(memory.Span);
        ScreenCaptureHelper.CopyRegion(fullFrame, rowPitch, clientOffset.X, clientOffset.Y, dest, copyWidth, copyHeight);
        if (copyWidth == screenRect.Width && copyHeight == screenRect.Height)
            probeCapture.Update(ScreenImage, frames);

#if SAVE_SCREEN_IMAGE
        ScreenImage.SaveAsJpeg("screen_wgc.jpg");
#endif
    }

    [SkipLocalsInit]
    private void UpdateMinimapImage(ReadOnlySpan<byte> fullFrame, int rowPitch, SizeInt32 frameSize)
    {
        if (!MiniMapImage.DangerousTryGetSinglePixelMemory(out Memory<Bgra32> memory))
            return;

        // Minimap is at top-right of client area
        int minimapX = clientOffset.X + screenRect.Width - MiniMapSize;
        int minimapY = clientOffset.Y;

        if (!RegionFitsInFrame(minimapX, minimapY, MiniMapRect.Width, MiniMapRect.Height, frameSize))
            return;

        Span<byte> dest = MemoryMarshal.Cast<Bgra32, byte>(memory.Span);
        ScreenCaptureHelper.CopyRegion(fullFrame, rowPitch, minimapX, minimapY, dest, MiniMapRect.Width, MiniMapRect.Height);

#if SAVE_MINIMAP_IMAGE
        MiniMapImage.SaveAsJpeg("minimap_wgc.jpg");
#endif
    }

    private static bool RegionFitsInFrame(
        int srcX, int srcY, int width, int height, SizeInt32 frameSize)
        => srcX >= 0 && srcY >= 0
        && srcX + width <= frameSize.Width
        && srcY + height <= frameSize.Height;

    public void UpdateData()
    {
        if (frames.Length <= 2)
            return;

        ref readonly Bgra32 first = ref addonImage.DangerousGetPixelRowMemory(frames[0].Y)
            .Span[frames[0].X];
        ref readonly Bgra32 last = ref addonImage.DangerousGetPixelRowMemory(frames[^1].Y)
            .Span[frames[^1].X];

        bool validSentinels = first.Equals(new Bgra32(0, 0, 0, 255)) && last.Equals(addonLastColor);
        if (!loggedInvalidAddonSentinels && !validSentinels)
        {
            loggedInvalidAddonSentinels = true;
            StringBuilder candidates = new();
            int candidateCount = 0;
            int rowsToScan = Math.Min(20, ScreenImage.Height);
            for (int y = 0; y < rowsToScan; y++)
            {
                ReadOnlySpan<Bgra32> row = ScreenImage.DangerousGetPixelRowMemory(y).Span;
                for (int x = 0; x < row.Length; x++)
                {
                    if (!row[x].Equals(addonLastColor))
                        continue;

                    candidateCount++;
                    if (candidateCount <= 8)
                    {
                        if (candidates.Length > 0)
                            candidates.Append(' ');
                        candidates.Append('(').Append(x).Append(',').Append(y).Append(')');
                    }
                }
            }

            logger.LogWarning(
                "Addon sentinel mismatch: First=({FirstR},{FirstG},{FirstB},{FirstA}) Last=({LastR},{LastG},{LastB},{LastA}) Frames={FrameCount} ExpectedLastCandidatesTop20={Candidates} CandidateCount={CandidateCount} ClientOffset={ClientOffset} Capture={CaptureWidth}x{CaptureHeight}",
                first.R, first.G, first.B, first.A,
                last.R, last.G, last.B, last.A,
                frames.Length, candidates.ToString(), candidateCount, clientOffset, latestFrameSize.Width, latestFrameSize.Height);
        }

        if (loggedInvalidAddonSentinels && validSentinels)
        {
            loggedInvalidAddonSentinels = false;
            logger.LogInformation("Addon sentinel validation recovered");
        }

        IAddonDataProvider.InternalUpdate(addonImage, frames, Data);
    }

    public void PostProcess()
    {
        OnChanged?.Invoke();
    }

    public void GetPosition(ref Point point)
    {
        NativeMethods.GetPosition(process.MainWindowHandle, ref point);
    }

    public void GetRectangle(out Rectangle rect)
    {
        NativeMethods.GetWindowRect(process.MainWindowHandle, out rect);
    }

    #region Logging

    [LoggerMessage(
        EventId = 3000,
        Level = LogLevel.Information,
        Message = "WGC initialized - {ScreenRect} - ClientOffset: ({OffsetX}, {OffsetY}) - Borderless: {Borderless}")]
    static partial void LogWgcInitialized(ILogger logger, Rectangle screenRect, int offsetX, int offsetY, bool borderless);

    [LoggerMessage(
        EventId = 3001,
        Level = LogLevel.Information,
        Message = "OnFrameArrived: First successful frame captured! Size: {Width}x{Height}, SurfacePtr: 0x{Ptr:X}")]
    static partial void LogFirstFrameCaptured(ILogger logger, int width, int height, IntPtr ptr);

    [LoggerMessage(
        EventId = 3002,
        Level = LogLevel.Debug,
        Message = "DataFrames {FrameCount} - Addon: {AddonSize}")]
    static partial void LogDataFrames(ILogger logger, int frameCount, SixLabors.ImageSharp.Size addonSize);

    [LoggerMessage(
        EventId = 3003,
        Level = LogLevel.Debug,
        Message = "Frame pool recreated for size: {Width}x{Height}")]
    static partial void LogFramePoolRecreated(ILogger logger, int width, int height);

    #endregion
}
