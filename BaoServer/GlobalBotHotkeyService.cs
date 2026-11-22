using Core;
using Frontend.Services;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using WinAPI;

namespace BlazorServer;

/// <summary>
/// Owns the process-wide Ctrl+F1 hotkey and the page-scoped F4 behavior test
/// hotkey. RegisterHotKey delivers WM_HOTKEY to the registering thread, so this
/// service keeps a small dedicated message loop instead of depending on browser focus.
/// </summary>
public sealed class GlobalBotHotkeyService : IHostedService, IBehaviorTestHotkey, IDisposable
{
    private static readonly TimeSpan StartupReadyTimeout = TimeSpan.FromSeconds(2);
    private const int HotkeyId = 0x4553;
    private const int BehaviorTestHotkeyId = 0x4554;
    private const uint ActivateBehaviorTestHotkeyMessage = NativeMethods.WM_APP + 1;
    private const uint DeactivateBehaviorTestHotkeyMessage = NativeMethods.WM_APP + 2;

    private readonly IBotController botController;
    private readonly ILogger<GlobalBotHotkeyService> logger;
    private readonly ManualResetEventSlim ready = new(false);

    private Thread? thread;
    private uint threadId;
    private int activeBehaviorTestPages;
    private bool registered;
    private bool behaviorTestHotkeyRegistered;
    private bool disposed;

    public event Action? Pressed;

    public void Activate()
    {
        if (Interlocked.Increment(ref activeBehaviorTestPages) == 1)
            PostHotkeyControlMessage(ActivateBehaviorTestHotkeyMessage);
    }

    public void Deactivate()
    {
        var activePages = Interlocked.Decrement(ref activeBehaviorTestPages);
        if (activePages == 0)
            PostHotkeyControlMessage(DeactivateBehaviorTestHotkeyMessage);
        else if (activePages < 0)
            Interlocked.Exchange(ref activeBehaviorTestPages, 0);
    }

    public GlobalBotHotkeyService(
        IBotController botController,
        ILogger<GlobalBotHotkeyService> logger)
    {
        this.botController = botController;
        this.logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            logger.LogWarning("Global Ctrl+F1 bot hotkey is only available on Windows.");
            return Task.CompletedTask;
        }

        thread = new(MessageLoop)
        {
            IsBackground = true,
            Name = "Global Bot Hotkey"
        };
        try
        {
            thread.Start();

            if (!ready.Wait(StartupReadyTimeout, cancellationToken))
            {
                logger.LogWarning(
                    "Global hotkey thread did not become ready within {Timeout}; continuing web server startup.",
                    StartupReadyTimeout);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Hotkeys are optional. A failure to create their message loop must
            // not prevent Kestrel from starting and serving the configuration UI.
            logger.LogError(ex, "Unable to start the global hotkey message loop; continuing web server startup.");
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (thread == null)
            return Task.CompletedTask;

        if (threadId != 0)
        {
            NativeMethods.PostThreadMessage(
                threadId, NativeMethods.WM_QUIT, 0, nint.Zero);
        }

        if (!thread.Join(TimeSpan.FromSeconds(1)))
            logger.LogWarning("Global bot hotkey message loop did not stop within one second.");

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        ready.Dispose();
    }

    private void MessageLoop()
    {
        try
        {
            threadId = NativeMethods.GetCurrentThreadId();

            // A thread message queue must exist before PostThreadMessage can wake it.
            NativeMethods.PeekMessage(
                out _, nint.Zero, 0, 0, NativeMethods.PM_NOREMOVE);

            registered = NativeMethods.RegisterHotKey(
                nint.Zero,
                HotkeyId,
                NativeMethods.MOD_CONTROL,
                NativeMethods.VK_F1);

            if (registered)
            {
                logger.LogInformation("Global bot hotkey registered: Ctrl+F1.");
            }
            else
            {
                int error = Marshal.GetLastWin32Error();
                logger.LogWarning("Unable to register global Ctrl+F1 bot hotkey. Win32 error: {Error}.", error);
            }

        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unable to initialize the global bot hotkey.");
            return;
        }
        finally
        {
            ready.Set();
        }

        try
        {
            while (NativeMethods.GetMessage(
                       out NativeMethods.MSG message,
                       nint.Zero,
                       0,
                       0) > 0)
            {
                if (message.message == ActivateBehaviorTestHotkeyMessage)
                {
                    RegisterBehaviorTestHotkey();
                    continue;
                }
                if (message.message == DeactivateBehaviorTestHotkeyMessage)
                {
                    UnregisterBehaviorTestHotkey();
                    continue;
                }
                if (message.message != NativeMethods.WM_HOTKEY)
                    continue;

                if (message.wParam == (nuint)HotkeyId)
                {
                    try
                    {
                        botController.ToggleBotStatus();
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Global Ctrl+F1 bot toggle failed.");
                    }
                }
                else if (message.wParam == (nuint)BehaviorTestHotkeyId)
                {
                    try
                    {
                        Pressed?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Global F4 behavior test hotkey failed.");
                    }
                }
            }
        }
        finally
        {
            UnregisterBehaviorTestHotkey();
            if (registered)
            {
                NativeMethods.UnregisterHotKey(nint.Zero, HotkeyId);
                registered = false;
            }

            if (behaviorTestHotkeyRegistered)
            {
                NativeMethods.UnregisterHotKey(nint.Zero, BehaviorTestHotkeyId);
                behaviorTestHotkeyRegistered = false;
            }
        }
    }

    private void RegisterBehaviorTestHotkey()
    {
        if (behaviorTestHotkeyRegistered || !OperatingSystem.IsWindows())
            return;

        behaviorTestHotkeyRegistered = NativeMethods.RegisterHotKey(
            nint.Zero, BehaviorTestHotkeyId, NativeMethods.MOD_NOREPEAT, NativeMethods.VK_F4);
        if (behaviorTestHotkeyRegistered)
            logger.LogInformation("Global behavior test hotkey registered: F4.");
        else
            logger.LogWarning("Unable to register global F4 behavior test hotkey. Win32 error: {Error}.", Marshal.GetLastWin32Error());
    }

    private void UnregisterBehaviorTestHotkey()
    {
        if (!behaviorTestHotkeyRegistered)
            return;

        NativeMethods.UnregisterHotKey(nint.Zero, BehaviorTestHotkeyId);
        behaviorTestHotkeyRegistered = false;
    }

    private void PostHotkeyControlMessage(uint message)
    {
        if (threadId == 0 || !NativeMethods.PostThreadMessage(threadId, message, 0, nint.Zero))
            logger.LogWarning("Unable to update F4 hotkey registration. Win32 error: {Error}.", Marshal.GetLastWin32Error());
    }
}
