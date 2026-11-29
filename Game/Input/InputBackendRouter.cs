using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SharedLib;

namespace Game;

/// <summary>Switches the bot's input implementation while serializing it with in-flight actions.</summary>
internal sealed class InputBackendRouter : IInput, IDisposable
{
    private readonly object gate = new();
    private readonly Func<string, string, IInput> createBackend;
    private readonly ILogger logger;
    private readonly InputBackendSettings settings;
    private IInput? active;
    private IInputExecutionObserver? observer;
    private bool disposed;

    public InputBackendRouter(WowProcess process, CancellationTokenSource stopping, InputBackendSettings settings, ILogger logger)
        : this(settings, (backend, port) => backend == "Hid"
            ? new Esp32HidInput(port, process, stopping.Token)
            : new InputWindowsNative(process, stopping, InputDuration.FastPress), logger)
    {
    }

    internal InputBackendRouter(InputBackendSettings settings, Func<string, string, IInput> createBackend, ILogger logger)
    {
        this.createBackend = createBackend;
        this.logger = logger;
        this.settings = settings;
        try
        {
            active = createBackend(settings.Backend, settings.Port);
        }
        catch (Exception ex) when (settings.Backend == "Hid")
        {
            // A missing optional HID device must not prevent the web UI from starting.
            // Reconnection is attempted on an explicit probe or the next input action.
            logger.LogWarning(ex, "ESP32 HID CDC port {Port} is unavailable; starting without HID input", settings.Port);
        }
        settings.Changed += OnSettingsChanged;
    }

    public bool IsHid
    {
        get { lock (gate) return settings.Backend == "Hid"; }
    }

    public bool IsHidConnected
    {
        get { lock (gate) return active is Esp32HidInput hid && hid.IsConnected; }
    }

    public string? HidPort
    {
        get { lock (gate) return settings.Backend == "Hid" ? active is Esp32HidInput hid ? hid.PortName : settings.Port : null; }
    }

    public Task<byte> ProbeHidAsync(CancellationToken token = default)
    {
        lock (gate)
        {
            if (active is Esp32HidInput disconnected && !disconnected.IsConnected)
            {
                active = null;
                try { DisposeBackend(disconnected); }
                catch (Exception ex) { logger.LogDebug(ex, "Disconnected HID cleanup failed"); }
            }

            if (GetActiveLocked() is not Esp32HidInput hid)
                throw new InvalidOperationException("Bot 当前没有使用 ESP32 HID 后端。");
            return hid.ProbeAsync(token);
        }
    }

    public IInputExecutionObserver? ExecutionObserver
    {
        get { lock (gate) return observer; }
        set
        {
            lock (gate)
            {
                observer = value;
                ApplyObserver(active, value);
            }
        }
    }

    private void OnSettingsChanged()
    {
        // An HID action can be waiting indefinitely for WoW to regain focus.
        // Wake it before taking the gate so changing backends cannot block the UI.
        if (Volatile.Read(ref active) is Esp32HidInput currentHid)
            currentHid.CancelPending();
        lock (gate)
        {
            if (disposed) return;

            IInput next;
            try
            {
                next = createBackend(settings.Backend, settings.Port);
            }
            catch (Exception ex) when (settings.Backend == "Hid")
            {
                IInput? failedPrevious = active;
                active = null;
                try { DisposeBackend(failedPrevious); }
                catch (Exception cleanupEx) { logger.LogWarning(cleanupEx, "Previous input backend cleanup failed after switching to disconnected HID"); }
                logger.LogWarning(ex, "ESP32 HID CDC port {Port} is unavailable; the frontend remains available", settings.Port);
                return;
            }
            try
            {
                ApplyObserver(next, observer);
            }
            catch
            {
                DisposeBackend(next);
                throw;
            }
            IInput? previous = active;
            active = next;
            // The replacement is usable. Failure to clean up an unresponsive
            // old device must not dispose it or roll back the saved selection.
            try { DisposeBackend(previous); }
            catch (Exception ex) { logger.LogWarning(ex, "Previous input backend cleanup failed after switching to {Backend}", settings.Backend); }
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Input backend switched to {Backend} (port {Port})", settings.Backend, settings.Port);
        }
    }

    private static void ApplyObserver(IInput? backend, IInputExecutionObserver? value)
    {
        switch (backend)
        {
            case InputWindowsNative windows: windows.ExecutionObserver = value; break;
            case Esp32HidInput hid: hid.ExecutionObserver = value; break;
        }
    }

    private static void DisposeBackend(IInput? backend)
    {
        if (backend is IDisposable disposable)
            disposable.Dispose();
    }

    private IInput GetActiveLocked()
    {
        if (active is not null)
            return active;

        try
        {
            IInput next = createBackend(settings.Backend, settings.Port);
            ApplyObserver(next, observer);
            active = next;
            return next;
        }
        catch (Exception ex) when (settings.Backend == "Hid")
        {
            logger.LogWarning(ex, "ESP32 HID CDC port {Port} is unavailable", settings.Port);
            throw new IOException($"ESP32 HID CDC port {settings.Port} is unavailable. Connect the device and retry.", ex);
        }
    }

    public void KeyDown(int key) { lock (gate) GetActiveLocked().KeyDown(key); }
    public void KeyUp(int key) { lock (gate) GetActiveLocked().KeyUp(key); }
    public int PressRandom(int key, int milliseconds) { lock (gate) return GetActiveLocked().PressRandom(key, milliseconds); }
    public int PressRandom(int key, int milliseconds, CancellationToken token) { lock (gate) return GetActiveLocked().PressRandom(key, milliseconds, token); }
    public int PressRandomWithModifier(int key, ModifierKey modifier, int milliseconds, CancellationToken token)
    {
        lock (gate)
            return GetActiveLocked().PressRandomWithModifier(key, modifier, milliseconds, token);
    }

    public void PressFixed(int key, int milliseconds, CancellationToken token) { lock (gate) GetActiveLocked().PressFixed(key, milliseconds, token); }
    public bool SetCursorPos(SixLabors.ImageSharp.Point point) { lock (gate) return GetActiveLocked().SetCursorPos(point); }
    public bool RightClick(SixLabors.ImageSharp.Point point) { lock (gate) return GetActiveLocked().RightClick(point); }
    public void LeftClick(SixLabors.ImageSharp.Point point) { lock (gate) GetActiveLocked().LeftClick(point); }
    public void SendText(string text) { lock (gate) GetActiveLocked().SendText(text); }

    public void Dispose()
    {
        if (Volatile.Read(ref active) is Esp32HidInput currentHid)
            currentHid.CancelPending();
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            settings.Changed -= OnSettingsChanged;
            DisposeBackend(active);
        }
    }
}
