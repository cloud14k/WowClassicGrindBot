using SharedLib.NpcFinder;

using System;
using System.Threading;

namespace Core.Goals;

public sealed class TargetFinder
{
    private const int waitMs = 200;

    private readonly ConfigurableInput input;
    private readonly AddonBits bits;
    private readonly NpcNameTargeting npcNameTargeting;
    private readonly Wait wait;

    private DateTime lastActive;
    private long searchDeferredUntil;

    public int ElapsedMs =>
        (int)(DateTime.UtcNow - lastActive).TotalMilliseconds;

    public TargetFinder(ConfigurableInput input,
        AddonBits bits, NpcNameTargeting npcNameTargeting, Wait wait)
    {
        this.input = input;
        this.bits = bits;
        this.npcNameTargeting = npcNameTargeting;
        this.wait = wait;

        lastActive = DateTime.UtcNow;
    }

    public void Reset()
    {
        npcNameTargeting.ChangeNpcType(NpcNames.None);
    }

    public bool Search(
        NpcNames target, Func<bool> validTarget, CancellationToken token)
    {
        if (Environment.TickCount64 < Interlocked.Read(ref searchDeferredUntil))
            return false;
        return LookForTarget(target, token) && validTarget();
    }

    public void DeferSearchAfterRejectedTarget() =>
        Interlocked.Exchange(ref searchDeferredUntil, Environment.TickCount64 + 1500);

    private bool LookForTarget(
        NpcNames target, CancellationToken token)
    {
        if (ElapsedMs < waitMs)
            return bits.Target();

        if (!bits.Target())
            npcNameTargeting.ClearMouseTarget();

        if (!input.TargetNearestTarget.OnCooldown())
        {
            lastActive = DateTime.UtcNow;
            input.PressNearestTarget(token);
            wait.Update(token);
        }

        if (!token.IsCancellationRequested &&
            !input.KeyboardOnly && npcNameTargeting.MouseTargetingEnabled && !bits.Target())
        {
            npcNameTargeting.ChangeNpcType(target);
            npcNameTargeting.WaitForUpdate(token);

            if (token.IsCancellationRequested)
                return false;

            if (npcNameTargeting.FoundAny() && !StopMouseSearch())
            {
                lastActive = DateTime.UtcNow;
                return npcNameTargeting.AcquireNonBlacklisted(token, StopMouseSearch);
            }
        }

        return bits.Target();
    }

    private bool StopMouseSearch() => bits.Target() || bits.Combat() ||
        input.IsKeyDown(input.TurnLeftKey) || input.IsKeyDown(input.TurnRightKey);

}
