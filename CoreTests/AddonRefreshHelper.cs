using Core;

using Game;

using System;
using System.Diagnostics;
using System.Threading;

namespace CoreTests;

/// <summary>
/// Drives the production addon reader while a TimedQueue batch is being emitted.
/// The queue changes faster than a diagnostic that only sleeps and checks state,
/// so every wait must actively capture a frame and call AddonReader.Update().
/// </summary>
internal static class AddonRefreshHelper
{
    // A full DataToColor rebuild normally takes about 9 seconds on the live
    // client. Do not interrupt that rebuild with an early second flush.
    public const int DefaultTimeoutMs = 30_000;
    public const int UpdateIntervalMs = 2;
    private const int BaselineTimeoutMs = 5_000;
    // A refresh is one transaction: one reader reset and one CUSTOM_FLUSH.
    // Missing a queue item is reported as a refresh failure; issuing another
    // flush would clear the batch that may already be in flight.
    private const int MaxRefreshAttempts = 1;

    /// <summary>
    /// Requests only the current binding queue. Unlike a full CUSTOM_FLUSH,
    /// this does not reset player/spell/texture readers and is safe for partial
    /// Forever frames where DataReady is intentionally withheld.
    /// </summary>
    public static bool RequestBindingsAndWait(
        IWowScreen screen,
        AddonReader addonReader,
        WowProcessInput input,
        KeyBindingsReader keyBindingsReader,
        CancellationToken token,
        int timeoutMs,
        Action requestAction,
        out AddonRefreshStats stats,
        out string error,
        ActionBarTextureReader? textureReader = null)
    {
        screen.Enabled = true;
        Stopwatch timer = Stopwatch.StartNew();
        int updateCount = 0;
        if (keyBindingsReader.IsInitialized &&
            (textureReader is null || textureReader.IsInitialized))
        {
            Console.WriteLine("Binding queue already complete; skipping request");
            stats = CreateStats(timer, updateCount, addonReader);
            error = string.Empty;
            return true;
        }

        keyBindingsReader.Reset();
        textureReader?.Reset();
        if (!TryEstablishGlobalTimeBaseline(
                screen, addonReader, token, BaselineTimeoutMs,
                ref updateCount, null, out string baselineError))
        {
            stats = CreateStats(timer, updateCount, addonReader);
            error = $"BINDING REQUEST FAIL: Could not establish GlobalTime baseline ({baselineError})";
            return false;
        }

        Console.WriteLine($"Binding request baseline GlobalTime={addonReader.GlobalTime.Value}");
        input.SetForegroundWindow();
        Exception? requestException = null;
        Thread requestThread = new(() =>
        {
            try { requestAction(); }
            catch (Exception ex) { requestException = ex; }
        })
        {
            IsBackground = true,
            Name = "CoreTests.AddonRefresh.BindingsOnly"
        };
        requestThread.Start();

        try
        {
            while (timer.ElapsedMilliseconds < timeoutMs && !token.IsCancellationRequested)
            {
                screen.Update();
                addonReader.Update();
                updateCount++;
                if (keyBindingsReader.IsInitialized &&
                    (textureReader is null || textureReader.IsInitialized))
                {
                    Console.WriteLine(textureReader is null
                        ? $"Binding queue ready: {keyBindingsReader.ReceivedCount}/{keyBindingsReader.ExpectedCount}; full DataReady is unchanged"
                        : $"Read-only queues ready: bindings {keyBindingsReader.ReceivedCount}/{keyBindingsReader.ExpectedCount}, textures {textureReader.ReceivedCount}/{textureReader.ExpectedCount}; full DataReady is unchanged");
                    stats = CreateStats(timer, updateCount, addonReader);
                    error = string.Empty;
                    return true;
                }

                if (requestException is not null)
                {
                    error = $"Could not request the binding queue: {requestException.Message}";
                    stats = CreateStats(timer, updateCount, addonReader);
                    return false;
                }

                token.WaitHandle.WaitOne(UpdateIntervalMs);
            }
        }
        finally
        {
            requestThread.Join(2000);
        }

        stats = CreateStats(timer, updateCount, addonReader);
        error =
            $"Binding queue was not ready after {timeoutMs} ms " +
            $"(DataReady={addonReader.DataReady.IsSet}, ExpectedCount={keyBindingsReader.ExpectedCount}, " +
            $"ReceivedCount={keyBindingsReader.ReceivedCount}, BindingRaw={stats.BindingQueueRaw}, " +
            $"TextureExpectedCount={textureReader?.ExpectedCount ?? -1}, " +
            $"TextureReceivedCount={textureReader?.ReceivedCount ?? 0}, GlobalTime={stats.GlobalTime}).";
        return false;
    }

    public static bool RefreshAddonAndWaitForReaders(
        IWowScreen screen,
        AddonReader addonReader,
        WowProcessInput flushInput,
        KeyBindingsReader keyBindingsReader,
        CancellationToken token,
        int timeoutMs,
        Action<int> onUpdate,
        out AddonRefreshStats stats,
        out string error,
        bool bindingsOnly = false,
        Action? flushAction = null)
    {
        screen.Enabled = true;
        Stopwatch timer = Stopwatch.StartNew();
        int updateCount = 0;
        int refreshAttempts = 0;
        int lastReceivedCount = -1;
        int lastBindingRaw = int.MinValue;

        if (bindingsOnly ? keyBindingsReader.IsInitialized : IsReady(addonReader, keyBindingsReader))
        {
            Console.WriteLine("Refresh already complete; skipping CUSTOM_FLUSH");
            stats = CreateStats(timer, updateCount, addonReader);
            error = string.Empty;
            return true;
        }

        if (!TryEstablishGlobalTimeBaseline(
                screen,
                addonReader,
                token,
                BaselineTimeoutMs,
                ref updateCount,
                onUpdate,
                out string baselineError))
        {
            stats = CreateStats(timer, updateCount, addonReader);
            error = $"REFRESH FAIL: Could not establish GlobalTime baseline ({baselineError})";
            Console.WriteLine(error);
            return false;
        }

        Console.WriteLine($"Refresh baseline GlobalTime={addonReader.GlobalTime.Value}");
        Console.WriteLine("Baseline established");

        while (timer.ElapsedMilliseconds < timeoutMs &&
            !token.IsCancellationRequested &&
            refreshAttempts < MaxRefreshAttempts)
        {
            refreshAttempts++;
            Console.WriteLine("Refresh start");
            // BeginRefresh resets the reader graph and DataReady. The
            // following Shift+PageDown invokes the official CUSTOM_FLUSH.
            Thread flushThread = StartRefreshTransaction(addonReader, flushInput, flushAction);
            Console.WriteLine("Flush requested");

            bool flushAcknowledgedLogged = false;
            bool initPhaseFinishedLogged = false;
            bool bindingHeaderLogged = false;
            bool spellBookReadyLogged = false;
            bool textureReadyLogged = false;

            try
            {
                while (timer.ElapsedMilliseconds < timeoutMs && !token.IsCancellationRequested)
                {
                    // PressFlushKey has a humanized hold duration. Consume
                    // frames while it is in flight so the first post-flush
                    // header cannot be skipped by the screen capture buffer.
                    screen.Update();
                    addonReader.Update();
                    updateCount++;
                    onUpdate?.Invoke(updateCount);

                    if (!flushAcknowledgedLogged && addonReader.ExpectedRefreshResetCount > 0)
                    {
                        flushAcknowledgedLogged = true;
                        Console.WriteLine("Expected GlobalTime reset observed");
                        Console.WriteLine("Flush acknowledged");
                    }

                    if (!initPhaseFinishedLogged &&
                        flushAcknowledgedLogged &&
                        addonReader.GlobalTime.Value >= AddonTicks.INIT_PHASE)
                    {
                        initPhaseFinishedLogged = true;
                        Console.WriteLine("Init phase finished");
                    }

                    if (!bindingHeaderLogged && keyBindingsReader.ExpectedCount >= 0)
                    {
                        bindingHeaderLogged = true;
                        Console.WriteLine($"Binding header received: expected {keyBindingsReader.ExpectedCount}");
                    }

                    if (keyBindingsReader.ReceivedCount != lastReceivedCount ||
                        addonReader.BindingQueueRaw != lastBindingRaw)
                    {
                        if (keyBindingsReader.ExpectedCount >= 0 &&
                            (keyBindingsReader.ReceivedCount == 1 ||
                             keyBindingsReader.ReceivedCount == keyBindingsReader.ExpectedCount))
                        {
                            Console.WriteLine(
                                $"Binding {keyBindingsReader.ReceivedCount}/{keyBindingsReader.ExpectedCount}");
                        }

                        lastReceivedCount = keyBindingsReader.ReceivedCount;
                        lastBindingRaw = addonReader.BindingQueueRaw;
                    }

                    if (!spellBookReadyLogged && addonReader.SpellBookInitialized)
                    {
                        spellBookReadyLogged = true;
                        Console.WriteLine("SpellBook ready");
                    }

                    if (!textureReadyLogged && addonReader.TextureInitialized)
                    {
                        textureReadyLogged = true;
                        Console.WriteLine("Texture ready");
                    }

                    if (bindingsOnly
                        ? flushAcknowledgedLogged && keyBindingsReader.IsInitialized
                        : IsReady(addonReader, keyBindingsReader))
                    {
                        Console.WriteLine(bindingsOnly ? "Binding queue ready; full DataReady is unchanged" : "DataReady=true");
                        Console.WriteLine("Refresh complete");
                        stats = CreateStats(timer, updateCount, addonReader);
                        error = string.Empty;
                        return true;
                    }

                    token.WaitHandle.WaitOne(UpdateIntervalMs);
                }
            }
            finally
            {
                // The input press is short, but do not let a failed refresh
                // leave a background input operation behind.
                flushThread.Join(2000);
            }
        }

        stats = CreateStats(timer, updateCount, addonReader);
        error =
            $"Addon readers were not ready after {timeoutMs} ms " +
            $"(DataReady={addonReader.DataReady.IsSet}, " +
            $"KeyBindingsInitialized={keyBindingsReader.IsInitialized}, " +
            $"ExpectedCount={keyBindingsReader.ExpectedCount}, " +
            $"ReceivedCount={keyBindingsReader.ReceivedCount}, " +
            $"AddonUpdates={stats.UpdateCount}, RefreshAttempts={refreshAttempts}, " +
            $"FullResets={stats.FullResetCount}, " +
            $"ExpectedRefreshResets={stats.ExpectedRefreshResetCount}, " +
            $"GlobalTime={stats.GlobalTime}, BindingRaw={stats.BindingQueueRaw}, " +
            $"SpellBookInitialized={stats.SpellBookInitialized}, " +
            $"SpellBookRaw={stats.SpellBookQueueRaw}, " +
            $"TextureInitialized={stats.TextureInitialized}, " +
            $"TextureRaw={stats.TextureQueueRaw}).";
        return false;
    }

    private static bool TryEstablishGlobalTimeBaseline(
        IWowScreen screen,
        AddonReader addonReader,
        CancellationToken token,
        int timeoutMs,
        ref int updateCount,
        Action<int> onUpdate,
        out string error)
    {
        Stopwatch timer = Stopwatch.StartNew();
        int lastGlobalTime = addonReader.GlobalTime.Value;

        while (timer.ElapsedMilliseconds < timeoutMs && !token.IsCancellationRequested)
        {
            screen.Update();
            addonReader.Update();
            updateCount++;
            onUpdate?.Invoke(updateCount);

            int globalTime = addonReader.GlobalTime.Value;
            if (globalTime > AddonTicks.INIT_PHASE)
            {
                error = string.Empty;
                return true;
            }

            lastGlobalTime = globalTime;
            token.WaitHandle.WaitOne(UpdateIntervalMs);
        }

        error =
            $"GlobalTime={lastGlobalTime}, required > {AddonTicks.INIT_PHASE}, " +
            $"updates={updateCount}";
        return false;
    }

    private static Thread StartRefreshTransaction(
        AddonReader addonReader,
        WowProcessInput flushInput,
        Action? flushAction)
    {
        // PostMessage input is delivered to the WoW window, but protected
        // bindings can still be ignored while another window owns focus.
        // Keep the official Shift+PageDown/CUSTOM_FLUSH path; only make its
        // delivery deterministic for this live diagnostic.
        flushInput.SetForegroundWindow();
        addonReader.BeginRefresh();
        Thread flushThread = new(() =>
        {
            try { (flushAction ?? flushInput.PressFlushKey)(); }
            catch (Exception ex) { Console.WriteLine($"Flush input failed: {ex.Message}"); }
        })
        {
            IsBackground = true,
            Name = "CoreTests.AddonRefresh.Flush"
        };
        flushThread.Start();
        return flushThread;
    }

    public static bool IsReady(
        AddonReader addonReader,
        KeyBindingsReader keyBindingsReader) =>
        addonReader.DataReady.IsSet &&
        keyBindingsReader.IsInitialized &&
        addonReader.SpellBookInitialized &&
        addonReader.TextureInitialized;

    private static AddonRefreshStats CreateStats(
        Stopwatch timer,
        int updateCount,
        AddonReader addonReader) =>
        new(
            updateCount,
            timer.ElapsedMilliseconds,
            addonReader.FullResetCount,
            addonReader.ExpectedRefreshResetCount,
            addonReader.LastResetReason,
            addonReader.GlobalTime.Value,
            addonReader.BindingQueueRaw,
            addonReader.SpellBookInitialized,
            addonReader.SpellBookQueueRaw,
            addonReader.TextureInitialized,
            addonReader.TextureQueueRaw);
}

internal readonly record struct AddonRefreshStats(
    int UpdateCount,
    long ElapsedMilliseconds,
    int FullResetCount,
    int ExpectedRefreshResetCount,
    AddonResetReason? LastResetReason,
    int GlobalTime,
    int BindingQueueRaw,
    bool SpellBookInitialized,
    int SpellBookQueueRaw,
    bool TextureInitialized,
    int TextureQueueRaw)
{
    public double UpdatesPerSecond =>
        UpdateCount * 1000d / Math.Max(1, ElapsedMilliseconds);
}
