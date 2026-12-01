using Core.GOAP;

using Microsoft.Extensions.Logging;

using System;

using static System.Diagnostics.Stopwatch;

#pragma warning disable 162

namespace Core.Goals;

public sealed partial class ApproachTargetGoal : GoapGoal, IGoapEventListener
{
    private const bool debug = true;
    // Allow the client time to start moving, and require sustained inactivity
    // rather than interpreting one sampled frame as a stuck character.
    private const double STATIONARY_TIMEOUT_MS = 2000;
    private const double MAX_APPROACH_DURATION_MS = 15_000; // max time to chase to pull
    private const double MIN_TIME_TILL_IDLE = 2000;

    private const double NEAREST_PROBE_INTERVAL_MS = 3000;
    private const int NEAREST_PROBE_SETTLE_MS = 300;
    private const int NEAREST_PROBE_RESPONSE_MS = Wait.FRAME_TIMEOUT_MS;
    private const int SWAP_BACK_MAX_ATTEMPTS = 2;
    private const int STOP_ATTACK_TIMEOUT_MS = 250;

    public override float Cost => 8f;

    private readonly ILogger<ApproachTargetGoal> logger;
    private readonly ConfigurableInput input;
    private readonly Wait wait;
    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly StopMoving stopMoving;
    private readonly CombatTracker combatTracker;
    private readonly IMountHandler mountHandler;
    private readonly IBlacklist targetBlacklist;
    private readonly CombatLog combatLog;
    private readonly ApproachExecutor approachExecutor;
    private readonly bool selectedTargetOnly;
    private readonly NpcNameTargeting? npcNameTargeting;

    private long approachStart;
    private int timeoutAttempts;
    private long lastTimeoutAttempt;

    private long stationarySince;
    private bool approachPressed;

    private int initialTargetGuid;
    private float initialMinRange;

    private bool mouseChase;
    private long lastNearestProbe;
    private NearestProbe? pendingProbe;

    private readonly record struct NearestProbe(int OriginalGuid, int OriginalMin,
        float RunSpeed, bool Moving, long SampledAt);

    internal bool HasPendingTargetProbe => pendingProbe.HasValue;

    private double ApproachDurationMs => GetElapsedTime(approachStart).TotalMilliseconds;

    public ApproachTargetGoal(ILogger<ApproachTargetGoal> logger,
        ConfigurableInput input, Wait wait,
        PlayerReader playerReader, AddonBits addonBits,
        StopMoving stopMoving, CombatTracker combatTracker,
        IBlacklist blacklist,
        IMountHandler mountHandler,
        CombatLog combatLog,
        ApproachExecutor approachExecutor, bool selectedTargetOnly = false,
        NpcNameTargeting? npcNameTargeting = null)
        : base(nameof(ApproachTargetGoal))
    {
        this.logger = logger;
        this.input = input;

        this.wait = wait;
        this.playerReader = playerReader;
        this.bits = addonBits;

        this.stopMoving = stopMoving;
        this.combatTracker = combatTracker;
        this.mountHandler = mountHandler;
        this.targetBlacklist = blacklist;
        this.combatLog = combatLog;
        this.approachExecutor = approachExecutor;
        this.selectedTargetOnly = selectedTargetOnly;
        this.npcNameTargeting = npcNameTargeting;

        AddPrecondition(GoapKey.hastarget, true);
        AddPrecondition(GoapKey.targetisalive, true);
        AddPrecondition(GoapKey.targethostile, true);
        AddPrecondition(GoapKey.incombatrange, false);

        AddEffect(GoapKey.incombatrange, true);
    }

    public void OnGoapEvent(GoapEventArgs e)
    {
        if (e.GetType() == typeof(ResumeEvent))
        {
            approachStart = GetTimestamp();
            if (!HasPendingTargetProbe)
                mouseChase &= bits.Target_Alive() && playerReader.TargetGuid == initialTargetGuid;
            approachExecutor.ResetForNewChase();
            ResetStuckTracking();
            timeoutAttempts = 0;
        }
    }

    public override void OnEnter()
    {
        initialTargetGuid = playerReader.TargetGuid;
        mouseChase = !selectedTargetOnly && npcNameTargeting?.TakeMouseTarget(initialTargetGuid) == true;
        if (mouseChase)
            logger.LogDebug("Starting approach for mouse target {Guid}", initialTargetGuid);

        initialMinRange = playerReader.MinRange();

        approachStart = GetTimestamp();
        timeoutAttempts = 0;
        approachExecutor.ResetForNewChase();
        ResetStuckTracking();

        lastNearestProbe = 0;
    }

    public override void OnExit()
    {
        pendingProbe = null;
        input.StopForward(false);
    }

    public override void Update()
    {
        wait.Update();

        if (pendingProbe is NearestProbe probe)
        {
            ResolveCloserTarget(probe);
            return;
        }

        bool inCombat = combatLog.PlayerOrPetCombat();
        if (inCombat || !bits.Target_Alive() || playerReader.TargetGuid != initialTargetGuid)
            mouseChase = false;

        if (!bits.Target_Alive())
            return;

        if (bits.Combat() && !bits.Target_Combat() &&
            !combatLog.IsCurrentCombatTarget(playerReader) &&
            !(playerReader.TargetGuid == initialTargetGuid && bits.Any_AutoAttack()))
        {
            stopMoving.Stop();

            LogPreventExtraPull(logger);

            input.PressClearTarget();
            wait.Update();

            combatTracker.AcquiredTarget(5000);
            return;
        }

        // WithInCombatRange is the source of GoapKey.incombatrange and this
        // goal's own effect: once it holds the goal is done and GOAP simply
        // has not replanned yet. A press inside that lag window restarts the
        // interact run onto a mob the player already stands on, which is what
        // carries a melee class past it.
        if (ApproachDurationMs > MAX_APPROACH_DURATION_MS)
        {
            if (timeoutAttempts > 0 && GetElapsedTime(lastTimeoutAttempt).TotalMilliseconds < 1000)
                return;
            if (timeoutAttempts >= 3)
                throw new TargetClearFailedException(
                    $"Approach timed out; target clear not confirmed after {timeoutAttempts} attempts " +
                    $"(targetGuid={playerReader.TargetGuid}, target={bits.Target()}, combat={bits.Combat()}).");
            timeoutAttempts++;
            lastTimeoutAttempt = GetTimestamp();
            logger.LogWarning("Approach timed out; stopping movement and clearing target");
            stopMoving.Stop();
            input.PressClearTarget();
            wait.Update();
            return;
        }

        bool arrived = playerReader.WithInCombatRange();
        if (!arrived && CanProbeCloserTarget())
        {
            ProbeCloserTarget();
            return;
        }

        if (approachExecutor.TryPress(arrived))
            approachPressed = true;

        if (!inCombat && !arrived)
        {
            NonCombatApproach();
            RandomJump();
        }
    }

    private void NonCombatApproach()
    {
        if (bits.Moving())
        {
            stationarySince = 0;
        }
        else if (approachPressed)
        {
            if (stationarySince == 0)
                stationarySince = GetTimestamp();

            if (GetElapsedTime(stationarySince).TotalMilliseconds >= STATIONARY_TIMEOUT_MS)
            {
                stationarySince = GetTimestamp();
                if (playerReader.LastUIError is
                    UI_ERROR.ERR_AUTOFOLLOW_TOO_FAR or UI_ERROR.ERR_BADATTACKPOS)
                {
                    playerReader.LastUIError = UI_ERROR.NONE;

                    Log($"Target is too far({playerReader.MinRange()} yard) for interact, start moving forward!");
                    input.StartForward(false);

                    return;
                }
                // TODO: not sure why this is here!
                else if (playerReader.LastUIError == UI_ERROR.ERR_ATTACK_PACIFIED)
                {
                    playerReader.LastUIError = UI_ERROR.NONE;

                    if (mountHandler.IsMounted())
                    {
                        mountHandler.Dismount();

                        wait.While(bits.Falling);

                        input.PressInteract();
                        wait.Update();

                        ResetStuckTracking();

                        return;
                    }
                }

                Log($"Seems stuck! Clear Target.");

                input.PressClearTarget();
                input.TurnRandomDir(250 + Random.Shared.Next(250));
                wait.Update();

                return;
            }
        }

        if (ApproachDurationMs > MIN_TIME_TILL_IDLE &&
            initialMinRange < playerReader.MinRange())
        {
            Log($"Going away from the target! {initialMinRange} < {playerReader.MinRange()}");

            input.PressClearTarget();
            wait.Update();
        }
    }

    private void ResetStuckTracking()
    {
        stationarySince = 0;
        approachPressed = false;
    }

    private bool CanProbeCloserTarget() =>
        mouseChase && npcNameTargeting?.MouseTargetingEnabled == true &&
        (lastNearestProbe == 0 || GetElapsedTime(lastNearestProbe).TotalMilliseconds >= NEAREST_PROBE_INTERVAL_MS) &&
        !input.TargetNearestTarget.OnCooldown() &&
        !ProbeInterrupted() && !bits.Target_Combat() &&
        !playerReader.WithInPullRange();

    private bool ProbeInterrupted() =>
        combatLog.PlayerOrPetCombat() ||
        playerReader.IsCasting() || bits.Dead() || bits.GameMenuWindowShown();

    private void ProbeCloserTarget()
    {
        lastNearestProbe = GetTimestamp();
        int originalGuid = initialTargetGuid;
        if (bits.Any_AutoAttack())
        {
            // Cancel the interact run before asking the client to stop its attack.
            stopMoving.StopForward();
            input.PressStopAttack();
            wait.Until(STOP_ATTACK_TIMEOUT_MS, () => !bits.Any_AutoAttack() || ProbeInterrupted());
        }

        if (ProbeInterrupted() || bits.Any_AutoAttack())
        {
            logger.LogDebug("Tab probe blocked for {Guid}: PlayerCombat={PlayerCombat}, PetCombat={PetCombat}, Casting={Casting}, Dead={Dead}, Menu={Menu}, AutoShot={AutoShot}, Shoot={Shoot}, Melee={Melee}",
                originalGuid, bits.Combat(), combatLog.PetEngaged, playerReader.IsCasting(),
                bits.Dead(), bits.GameMenuWindowShown(), bits.AutoShot(), bits.Shoot(), bits.Auto_Attack());
            return;
        }

        if (!bits.Target_Alive() || !HasTarget(originalGuid) || bits.Target_Combat() ||
            playerReader.WithInPullRange() || playerReader.WithInCombatRange())
            return;

        NearestProbe probe = new(originalGuid, playerReader.MinRange(), playerReader.RunSpeed,
            bits.Moving(), GetTimestamp());
        pendingProbe = probe;
        input.PressNearestTarget();
        logger.LogDebug("Checking for a closer target with Tab. Current target {Guid}, minimum range {MinRange} yards",
            probe.OriginalGuid, probe.OriginalMin);
        wait.Until(NEAREST_PROBE_SETTLE_MS, () => ProbeInterrupted() || !HasTarget(probe.OriginalGuid));
        ResolveCloserTarget(probe);
    }

    private void ResolveCloserTarget(NearestProbe probe)
    {
        if (bits.Dead())
        {
            pendingProbe = null;
            return;
        }
        if (bits.GameMenuWindowShown() || playerReader.IsCasting())
            return;

        int candidateGuid = playerReader.TargetGuid;
        if (!bits.Target() || candidateGuid <= 0 || candidateGuid == probe.OriginalGuid)
        {
            if (GetElapsedTime(probe.SampledAt).TotalMilliseconds < NEAREST_PROBE_RESPONSE_MS)
                return;

            if (!HasTarget(probe.OriginalGuid) && !combatLog.PlayerOrPetCombat() &&
                !bits.Any_AutoAttack() && !RestoreChaseTarget(probe.OriginalGuid))
                return;
            pendingProbe = null;
            return;
        }

        // Validate range on a fresh frame with the same candidate.
        if (!wait.Update(NEAREST_PROBE_SETTLE_MS) || !HasTarget(candidateGuid) ||
            bits.GameMenuWindowShown() || bits.Dead() || playerReader.IsCasting())
            return;

        if (combatLog.PlayerOrPetCombat() || bits.Any_AutoAttack())
        {
            // Hand a real attacker to combat. A temporary Tab target must not drive a pull.
            if (!combatLog.IsCurrentCombatTarget(playerReader))
            {
                stopMoving.Stop();
                if (bits.Any_AutoAttack())
                    input.PressStopAttack();
                if (HasTarget(candidateGuid))
                {
                    input.PressClearTarget();
                    wait.Until(NEAREST_PROBE_SETTLE_MS, () => !HasTarget(candidateGuid));
                    if (HasTarget(candidateGuid))
                        throw new TargetClearFailedException($"Could not clear interrupted Tab target {candidateGuid}.");
                }
            }

            mouseChase = false;
            pendingProbe = null;
            return;
        }

        int candidateMin = playerReader.MinRange();
        int candidateMax = playerReader.MaxRange();
        double movementAllowance = 0;
        if (probe.Moving || bits.Moving())
        {
            float speed = Math.Max(probe.RunSpeed, playerReader.RunSpeed);
            movementAllowance = speed > 0
                ? Math.Ceiling(speed * GetElapsedTime(probe.SampledAt).TotalSeconds)
                : double.PositiveInfinity;
        }

        if (npcNameTargeting?.MouseTargetingEnabled == true &&
            bits.Target_Alive() && bits.Target_Hostile() && !targetBlacklist.Is() &&
            candidateMax > 0 && candidateMax + movementAllowance <= probe.OriginalMin &&
            candidateMin <= candidateMax && candidateMin < probe.OriginalMin && HasTarget(candidateGuid))
        {
            stopMoving.Stop();
            initialTargetGuid = candidateGuid;
            initialMinRange = candidateMin;
            approachStart = GetTimestamp();
            timeoutAttempts = 0;
            approachExecutor.ResetForNewChase();
            ResetStuckTracking();
            pendingProbe = null;
            logger.LogInformation("Chase target changed from {PreviousGuid} to {TargetGuid}: {MinRange}–{MaxRange} vs {PreviousMinRange}+ yards",
                probe.OriginalGuid, candidateGuid, candidateMin, candidateMax, probe.OriginalMin);
            return;
        }

        logger.LogDebug("Tab candidate {Guid} at {MinRange}–{MaxRange} yards rejected; restoring {OriginalGuid}",
            candidateGuid, candidateMin, candidateMax, probe.OriginalGuid);
        if (RestoreChaseTarget(probe.OriginalGuid))
            pendingProbe = null;
    }

    private bool HasTarget(int guid) => bits.Target() && playerReader.TargetGuid == guid;

    private bool RestoreChaseTarget(int originalGuid)
    {
        for (int attempt = 0; attempt < SWAP_BACK_MAX_ATTEMPTS; attempt++)
        {
            if (ProbeInterrupted() || bits.Any_AutoAttack() || HasTarget(originalGuid))
                return HasTarget(originalGuid);

            input.PressLastTarget();
            wait.Until(NEAREST_PROBE_SETTLE_MS, () => HasTarget(originalGuid) || ProbeInterrupted() || bits.Any_AutoAttack());
        }

        if (HasTarget(originalGuid) || !bits.Target())
            return true;
        if (ProbeInterrupted() || bits.Any_AutoAttack())
            return false;

        input.PressClearTarget();
        wait.Until(NEAREST_PROBE_SETTLE_MS, () => !bits.Target() || HasTarget(originalGuid));
        if (bits.Target() && !HasTarget(originalGuid))
            throw new TargetClearFailedException($"Could not restore chase target {originalGuid} or clear the rejected Tab target.");
        return true;
    }

    private void RandomJump()
    {
        if (ApproachDurationMs > MIN_TIME_TILL_IDLE &&
            input.Jump.SinceLastClickMs > Random.Shared.Next(5000, 25_000))
        {
            input.PressJump();
            wait.Update();
        }
    }

    private void Log(string text)
    {
        logger.LogDebug(text);
    }


    #region Logging

    [LoggerMessage(
        EventId = 4001,
        Level = LogLevel.Warning,
        Message = "Clear current target as not in combat!")]
    static partial void LogPreventExtraPull(ILogger logger);

    #endregion
}
