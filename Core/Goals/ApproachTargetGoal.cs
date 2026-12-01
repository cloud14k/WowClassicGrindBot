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
    private double nextNearestProbeTime;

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
            mouseChase &= bits.Target_Alive() && playerReader.TargetGuid == initialTargetGuid;
            nextNearestProbeTime = 0;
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

        nextNearestProbeTime = 0;
    }

    public override void OnExit()
    {
        input.StopForward(false);
    }

    public override void Update()
    {
        wait.Update();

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
        mouseChase &&
        ApproachDurationMs >= nextNearestProbeTime &&
        !input.TargetNearestTarget.OnCooldown() &&
        !ProbeInterrupted() && !bits.Target_Combat() &&
        !playerReader.WithInPullRange();

    private bool ProbeInterrupted() =>
        combatLog.PlayerOrPetCombat() ||
        playerReader.IsCasting() || bits.Dead() || bits.GameMenuWindowShown();

    private bool CanUseProbeResult() => !ProbeInterrupted() && !bits.Any_AutoAttack();

    private void ProbeCloserTarget()
    {
        nextNearestProbeTime = ApproachDurationMs + NEAREST_PROBE_INTERVAL_MS;
        int originalGuid = initialTargetGuid;
        if (bits.Any_AutoAttack())
        {
            input.PressStopAttack();
            wait.Until(STOP_ATTACK_TIMEOUT_MS, () => !bits.Any_AutoAttack() || ProbeInterrupted());
            if (!CanUseProbeResult())
            {
                logger.LogDebug("Tab probe skipped because attack remained active for mouse target {Guid}", originalGuid);
                return;
            }
        }

        if (!CanUseProbeResult() || !bits.Target_Alive() || !HasTarget(originalGuid) ||
            playerReader.WithInPullRange() || playerReader.WithInCombatRange())
            return;

        int originalMin = playerReader.MinRange();
        float speed = playerReader.RunSpeed;
        bool moving = bits.Moving();
        long sampledAt = GetTimestamp();
        // Resolve the candidate before GOAP can pull the temporary target.
        input.PressNearestTarget();
        logger.LogDebug("Checking for a closer target with Tab. Current target {Guid}, minimum range {MinRange} yards",
            originalGuid, originalMin);
        wait.Until(NEAREST_PROBE_SETTLE_MS, () => !CanUseProbeResult() ||
            (bits.Target() && playerReader.TargetGuid > 0 && playerReader.TargetGuid != originalGuid));

        if (!CanUseProbeResult() || HasTarget(originalGuid))
            return;

        // Give the addon one more frame to settle the candidate's range.
        if (bits.Target() && wait.Update(NEAREST_PROBE_SETTLE_MS) && CanUseProbeResult())
        {
            int candidateGuid = playerReader.TargetGuid;
            int candidateMin = playerReader.MinRange();
            int candidateMax = playerReader.MaxRange();
            // Allow for the distance closed on the original target since its range was sampled.
            double movementAllowance = 0;
            if (moving || bits.Moving())
            {
                movementAllowance = speed > 0
                    ? Math.Ceiling(speed * GetElapsedTime(sampledAt).TotalSeconds)
                    : double.PositiveInfinity;
            }

            if (candidateGuid > 0 && candidateGuid != originalGuid && bits.Target_Alive() &&
                bits.Target_Hostile() && !targetBlacklist.Is() &&
                candidateMax > 0 && candidateMax + movementAllowance <= originalMin &&
                candidateMin <= candidateMax && candidateMin < originalMin &&
                HasTarget(candidateGuid))
            {
                stopMoving.Stop();
                initialTargetGuid = candidateGuid;
                initialMinRange = candidateMin;
                approachExecutor.ResetForNewChase();
                ResetStuckTracking();
                logger.LogInformation("Chase target changed from {PreviousGuid} to {TargetGuid}: {MinRange}–{MaxRange} vs {PreviousMinRange}+ yards",
                    originalGuid, candidateGuid, candidateMin, candidateMax, originalMin);
                return;
            }
            logger.LogDebug("Tab candidate {Guid} at {MinRange}–{MaxRange} yards rejected; restoring {OriginalGuid}",
                candidateGuid, candidateMin, candidateMax, originalGuid);
        }

        RestoreChaseTarget(originalGuid);
    }

    private bool HasTarget(int guid) => bits.Target() && playerReader.TargetGuid == guid;

    private void RestoreChaseTarget(int originalGuid)
    {
        for (int attempt = 0; attempt < SWAP_BACK_MAX_ATTEMPTS; attempt++)
        {
            if (!CanUseProbeResult() || HasTarget(originalGuid))
                return;

            input.PressLastTarget();
            wait.Until(NEAREST_PROBE_SETTLE_MS, () => HasTarget(originalGuid) || !CanUseProbeResult());
        }

        if (!CanUseProbeResult() || HasTarget(originalGuid) || !bits.Target())
            return;

        input.PressClearTarget();
        wait.Update();
        if (bits.Target() && CanUseProbeResult() && !HasTarget(originalGuid))
            throw new TargetClearFailedException($"Could not restore chase target {originalGuid} or clear the rejected Tab target.");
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
