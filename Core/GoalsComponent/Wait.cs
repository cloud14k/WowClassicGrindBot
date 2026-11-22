using System;
using System.Collections.Generic;
using System.Threading;

using static System.Diagnostics.Stopwatch;

namespace Core;

public sealed class AddonFrameTimeoutException : TimeoutException
{
    public AddonFrameTimeoutException() : base("No addon frame received for 1000ms.") { }
}

public sealed class Wait : IDisposable
{
    public const int FRAME_TIMEOUT_MS = 1000;
    private readonly ManualResetEventSlim? globalTime;
    private readonly object frameSync = new();
    private long frameGeneration;
    private readonly CancellationToken token;
    private readonly RecordInt? globalTimeRecord;

    // Wait is process-wide; session cancellation belongs to the executing thread.
    [ThreadStatic] private static CancellationToken executionToken;
    [ThreadStatic] private static CancellationToken controlToken;
    [ThreadStatic] private static CancellationToken deadlineToken;
    public static CancellationScope WithCancellation(CancellationToken token, CancellationToken control = default) => new(token, control);

    public static DeadlineScope WithDeadline(CancellationToken token) => new(token);

    public readonly struct DeadlineScope : IDisposable
    {
        private readonly CancellationToken previous;
        internal DeadlineScope(CancellationToken token)
        {
            previous = deadlineToken;
            deadlineToken = token;
        }
        public void Dispose() => deadlineToken = previous;
    }

    public readonly struct CancellationScope : IDisposable
    {
        private readonly CancellationToken previous;
        private readonly CancellationToken previousControl;
        internal CancellationScope(CancellationToken token, CancellationToken control)
        {
            previous = executionToken;
            previousControl = controlToken;
            executionToken = token;
            controlToken = control;
        }
        public void Dispose()
        {
            executionToken = previous;
            controlToken = previousControl;
        }
    }

    public Wait(AddonReader addonReader, CancellationTokenSource cts)
    {
        RecordInt frameClock = addonReader.GlobalTime;
        globalTimeRecord = frameClock;
        frameClock.Changed += OnGlobalTimeChanged;
        token = cts.Token;
    }

    public Wait(ManualResetEventSlim frameUpdated, CancellationTokenSource cts)
    {
        globalTime = frameUpdated;
        token = cts.Token;
    }

    private void OnGlobalTimeChanged()
    {
        lock (frameSync)
        {
            frameGeneration++;
            Monitor.PulseAll(frameSync);
        }
    }

    public void Dispose()
    {
        if (globalTimeRecord is not null)
            globalTimeRecord.Changed -= OnGlobalTimeChanged;
    }

    private void CheckCancellation()
    {
        token.ThrowIfCancellationRequested();
        executionToken.ThrowIfCancellationRequested();
        controlToken.ThrowIfCancellationRequested();
        deadlineToken.ThrowIfCancellationRequested();
    }

    private bool NextFrame(int timeoutMs, CancellationToken cancellation = default)
    {
        if (globalTimeRecord is not null)
            return NextAddonFrame(timeoutMs, cancellation);

        long start = GetTimestamp();
        do
        {
            CheckCancellation();
            if (cancellation.IsCancellationRequested) return false;
            int remaining = Math.Max(0, timeoutMs - (int)GetElapsedTime(start).TotalMilliseconds);
            ManualResetEventSlim frameUpdated = globalTime!;
            if (frameUpdated.Wait(Math.Min(remaining, 50), token))
            {
                CheckCancellation();
                if (cancellation.IsCancellationRequested) return false;
                frameUpdated.Reset();
                return true;
            }
        } while (GetElapsedTime(start).TotalMilliseconds < timeoutMs);
        return false;
    }

    private bool NextAddonFrame(int timeoutMs, CancellationToken cancellation)
    {
        long start = GetTimestamp();
        lock (frameSync)
        {
            long observedGeneration = frameGeneration;
            while (frameGeneration == observedGeneration)
            {
                CheckCancellation();
                if (cancellation.IsCancellationRequested) return false;

                int remaining = Math.Max(0, timeoutMs - (int)GetElapsedTime(start).TotalMilliseconds);
                if (remaining == 0) return false;
                Monitor.Wait(frameSync, Math.Min(remaining, 50));
            }
        }

        CheckCancellation();
        return !cancellation.IsCancellationRequested;
    }

    public void Update() => Update(CancellationToken.None);

    public void Update(CancellationToken cancellation)
    {
        if (!NextFrame(FRAME_TIMEOUT_MS, cancellation) && !cancellation.IsCancellationRequested)
            throw new AddonFrameTimeoutException();
    }

    public bool Update(int timeoutMs) => NextFrame(timeoutMs);

    public void Fixed(int durationMs)
    {
        long start = GetTimestamp();
        while (GetElapsedTime(start).TotalMilliseconds < durationMs)
        {
            CheckCancellation();
            token.WaitHandle.WaitOne(Math.Min(50,
                Math.Max(1, durationMs - (int)GetElapsedTime(start).TotalMilliseconds)));
        }
    }

    private bool NextFrameUntil(long start, int timeoutMs, CancellationToken cancellation = default)
    {
        int remaining = Math.Max(0, timeoutMs - (int)GetElapsedTime(start).TotalMilliseconds);
        bool received = NextFrame(Math.Min(remaining, FRAME_TIMEOUT_MS), cancellation);
        if (!received && !cancellation.IsCancellationRequested && remaining > FRAME_TIMEOUT_MS)
            throw new AddonFrameTimeoutException();
        return received;
    }

    public bool Till(int timeoutMs, Func<bool> interrupt) => timeoutMs <= 0 || Until(timeoutMs, interrupt) < 0;

    public float Until(int timeoutMs, Func<bool> interrupt)
    {
        long start = GetTimestamp();
        while (GetElapsedTime(start).TotalMilliseconds < timeoutMs)
        {
            CheckCancellation();
            if (interrupt()) return (float)GetElapsedTime(start).TotalMilliseconds;
            if (!NextFrameUntil(start, timeoutMs)) break;
        }
        return -(float)GetElapsedTime(start).TotalMilliseconds;
    }

    public float UntilCount(int count, Func<bool> interrupt)
    {
        long start = GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            CheckCancellation();
            if (interrupt()) return (float)GetElapsedTime(start).TotalMilliseconds;
            Update();
        }
        return -(float)GetElapsedTime(start).TotalMilliseconds;
    }

    public float Until(int timeoutMs, CancellationToken cancellation)
    {
        long start = GetTimestamp();
        while (GetElapsedTime(start).TotalMilliseconds < timeoutMs)
        {
            CheckCancellation();
            if (cancellation.IsCancellationRequested) return (float)GetElapsedTime(start).TotalMilliseconds;
            if (!NextFrameUntil(start, timeoutMs, cancellation)) break;
        }
        float elapsed = (float)GetElapsedTime(start).TotalMilliseconds;
        return cancellation.IsCancellationRequested ? elapsed : -elapsed;
    }

    public float Until(int timeoutMs, Func<bool> interrupt, Action repeat)
        => UntilCore(timeoutMs, interrupt, repeat, repeatFirst: true);

    public float UntilWithoutRepeat(int timeoutMs, Func<bool> interrupt, Action repeat)
        => UntilCore(timeoutMs, interrupt, repeat, repeatFirst: false);

    private float UntilCore(int timeoutMs, Func<bool> interrupt, Action repeat, bool repeatFirst)
    {
        long start = GetTimestamp();
        while (GetElapsedTime(start).TotalMilliseconds < timeoutMs)
        {
            CheckCancellation();
            if (repeatFirst) repeat();
            if (interrupt()) return (float)GetElapsedTime(start).TotalMilliseconds;
            if (!repeatFirst) repeat();
            if (!NextFrameUntil(start, timeoutMs)) break;
        }
        return -(float)GetElapsedTime(start).TotalMilliseconds;
    }

    public float AfterEquals<T>(int timeoutMs, int updateCount, Func<T> func, Action? repeat = null)
    {
        long start = GetTimestamp();
        while (GetElapsedTime(start).TotalMilliseconds < timeoutMs)
        {
            CheckCancellation();
            T initial = func();
            repeat?.Invoke();
            for (int i = 0; i < updateCount; i++)
                if (!NextFrameUntil(start, timeoutMs))
                    return -(float)GetElapsedTime(start).TotalMilliseconds;
            if (EqualityComparer<T>.Default.Equals(initial, func()))
                return (float)GetElapsedTime(start).TotalMilliseconds;
        }
        return -(float)GetElapsedTime(start).TotalMilliseconds;
    }

    public void While(Func<bool> condition, CancellationToken cancellation = default)
    {
        long start = GetTimestamp();
        while (!cancellation.IsCancellationRequested && condition())
        {
            if (GetElapsedTime(start).TotalMilliseconds >= 30_000)
                throw new TimeoutException("Addon condition did not complete within 30 seconds.");
            Update(cancellation);
        }
    }
}
