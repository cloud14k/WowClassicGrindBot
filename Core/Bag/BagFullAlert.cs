using System;
using System.Threading;

namespace Core;

public sealed class BagFullAlarmSettings(string path) : AlarmSettings(path, enabledByDefault: true);

public sealed class BagFullAlert
{
    private const int ConfirmationMilliseconds = 500;
    private const int SoundIntervalMilliseconds = 5_000;
    private bool? candidateFull;
    private long candidateSince;
    private bool reportedFull;
    private long? lastSound;
    private int visible;

    public bool IsVisible => Volatile.Read(ref visible) != 0;
    public event Action? Changed;

    /// <returns>True once when a confirmed full episode starts.</returns>
    public bool Observe(int? freeSlots, long now)
    {
        if (freeSlots is null)
        {
            candidateFull = null;
            SetVisible(false);
            // An interrupted feed does not clear the previous full episode.
            return false;
        }

        bool full = freeSlots == 0;
        if (candidateFull != full)
        {
            candidateFull = full;
            candidateSince = now;
        }

        // Per-bag updates can transiently show an empty or full inventory during a transfer.
        if (now - candidateSince < ConfirmationMilliseconds)
            return false;

        bool started = full && !reportedFull;
        reportedFull = full;
        if (!full)
            lastSound = null;
        SetVisible(full);
        return started;
    }

    public bool TryScheduleSound(long now)
    {
        if (!IsVisible || candidateFull != true || now - candidateSince < ConfirmationMilliseconds)
            return false;
        if (lastSound is long previous && now - previous < SoundIntervalMilliseconds)
            return false;

        lastSound = now;
        return true;
    }

    private void SetVisible(bool value)
    {
        int next = value ? 1 : 0;
        if (Interlocked.Exchange(ref visible, next) != next)
            Changed?.Invoke();
    }
}
