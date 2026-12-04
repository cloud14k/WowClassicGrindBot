using Core.GOAP;

using Game;

using Microsoft.Extensions.Logging;

using System;
using System.Diagnostics;
using static System.MathF;

namespace Core.Goals;

public sealed class CombatGoal : GoapGoal, IGoapEventListener
{
    public const int COMBAT_TIMEOUT_MS = 180_000;
    private const int HUNTER_CLOSE_RECOVERY_MS = 2000;

    public override float Cost => 4f;
    public override bool CanRun() => bits.Target_Alive();

    private readonly ILogger<CombatGoal> logger;
    private readonly ConfigurableInput input;
    private readonly ClassConfiguration classConfig;
    private readonly Wait wait;
    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly StopMoving stopMoving;
    private readonly CastingHandler castingHandler;
    private readonly IMountHandler mountHandler;
    private readonly CombatLog combatLog;
    private readonly ActionBarCastTimeReader castTimeReader;
    private readonly ThreatFinder threatFinder;
    private readonly bool selectedTargetOnly;

    private float lastDirection;
    private float lastMinDistance;
    private float lastMaxDistance;
    private long combatStartedAt;
    private int trackedTargetGuid;
    private int rangedFacingTargetGuid;
    private int hunterClosingTargetGuid;
    private long hunterTooCloseAt;
    private int hunterTooCloseMinRange;
    private int lastTargetHealth;
    private int timeoutAttempts;
    private long lastTimeoutAttempt;
    private long pausedAt;
    private readonly PetHealDiagnostics petHealDiagnostics = new();

    public CombatGoal(ILogger<CombatGoal> logger, ConfigurableInput input,
        Wait wait, PlayerReader playerReader, StopMoving stopMoving, AddonBits bits,
        ClassConfiguration classConfiguration, ClassConfiguration classConfig,
        CastingHandler castingHandler, CombatLog combatLog,
        IMountHandler mountHandler,
        ActionBarCastTimeReader castTimeReader,
        ThreatFinder threatFinder, bool selectedTargetOnly = false)
        : base(nameof(CombatGoal))
    {
        this.threatFinder = threatFinder;
        this.selectedTargetOnly = selectedTargetOnly;

        this.logger = logger;
        this.input = input;

        this.wait = wait;
        this.playerReader = playerReader;
        this.bits = bits;
        this.combatLog = combatLog;

        this.stopMoving = stopMoving;
        this.castingHandler = castingHandler;
        this.mountHandler = mountHandler;
        this.classConfig = classConfig;
        this.castTimeReader = castTimeReader;

        AddPrecondition(GoapKey.incombat, true);
        AddPrecondition(GoapKey.hastarget, true);
        AddPrecondition(GoapKey.targetisalive, true);
        AddPrecondition(GoapKey.targethostile, true);
        //AddPrecondition(GoapKey.targettargetsus, true);
        AddPrecondition(GoapKey.incombatrange, true);

        AddEffect(GoapKey.producedcorpse, true);
        AddEffect(GoapKey.targetisalive, false);
        AddEffect(GoapKey.hastarget, false);

        Keys = classConfiguration.Combat.Sequence;
    }

    // Retained for production Goal drivers that explicitly publish a corpse
    // context after driving CombatGoal outside the GoapAgent loop. In normal
    // sessions GoapAgent publishes corpse events directly from kill credit so
    // Loot-only sessions do not need CombatGoal registered as an action goal.
    public void OnGoapEvent(GoapEventArgs e)
    {
        if (e is PauseEvent)
            pausedAt = Stopwatch.GetTimestamp();
        else if (e is ResumeEvent)
        {
            if (pausedAt != 0)
                combatStartedAt += Stopwatch.GetTimestamp() - pausedAt;
            else
                ResetCombatTracking();
            pausedAt = 0;
        }
        else if (e is AbortEvent)
            ResetCombatTracking();
        if (e is GoapStateEvent state && state.Key == GoapKey.producedcorpse)
        {
            float distance = (lastMaxDistance + lastMinDistance) / 2f;
            SendGoapEvent(new CorpseEvent(
                GetCorpseLocation(distance),
                distance,
                playerReader.Direction,
                playerReader.MapPos,
                combatLog.DeadGuid.Value));
        }
    }

    // The agent already publishes corpse locations from kill credit. Only
    // session-control events belong to the normal listener registration.
    void IGoapEventListener.OnGoapEvent(GoapEventArgs e)
    {
        if (e is PauseEvent or ResumeEvent or AbortEvent)
            OnGoapEvent(e);
    }

    public override void OnEnter()
    {
        ResetCombatTracking();
        rangedFacingTargetGuid = 0;
        hunterClosingTargetGuid = 0;
        hunterTooCloseAt = 0;

        if (mountHandler.IsMounted())
        {
            mountHandler.Dismount();
        }

        lastDirection = playerReader.Direction;
        lastMinDistance = playerReader.MinRange();
        lastMaxDistance = playerReader.MaxRange();
    }

    public override void OnExit()
    {
        if ((combatLog.DamageTakenCount() > 0 && !bits.Target()) ||
            (bits.Target() && bits.Target_Dead()))
        {
            stopMoving.Stop();
        }
    }

    public override void Update()
    {
        wait.Update();

        if (HandleLostTarget())
            return;

        if (HandleCombatTimeout())
        {
            return;
        }

        if (Abs(lastDirection - playerReader.Direction) > PI / 2)
        {
            logger.LogInformation("Turning too fast!");
            stopMoving.Stop();
        }

        lastDirection = playerReader.Direction;
        lastMinDistance = playerReader.MinRange();
        lastMaxDistance = playerReader.MaxRange();
        if (bits.Drowning())
        {
            input.PressJumpAscend();
            return;
        }

        if (!selectedTargetOnly && bits.SoftInteract_Enabled())
        {
            threatFinder.UnstuckDeadSoftTargetLock();
        }

        int targetGuid = playerReader.TargetGuid;
        bool hunter = playerReader.Class == UnitClass.Hunter;
        bool closingToMelee = hunter && HandleHunterDeadZone(targetGuid);
        if (hunter && !closingToMelee &&
            (rangedFacingTargetGuid != targetGuid || playerReader.LastUIError == UI_ERROR.ERR_BADATTACKFACING) &&
            castingHandler.TryFaceHunterRangedTarget(targetGuid))
        {
            rangedFacingTargetGuid = targetGuid;
            if (HandleLostTarget() || playerReader.TargetGuid != targetGuid || !playerReader.WithInCombatRange())
                return;
        }

        if (classConfig.AutoPetAttack &&
            bits.Pet() &&
            bits.Target_Alive() &&
            (!playerReader.PetTarget() || playerReader.PetTargetGuid != playerReader.TargetGuid) &&
            !input.PetAttack.OnCooldown())
        {
            input.PressPetAttack();
        }

        if (closingToMelee)
            return;

        ReadOnlySpan<KeyAction> span = Keys;
        for (int i = 0; bits.Target_Alive() && i < span.Length; i++)
        {
            KeyAction keyAction = span[i];

            petHealDiagnostics.Log(logger, "Combat", keyAction, playerReader, bits, castingHandler.SpellInQueue());

            if (castingHandler.SpellInQueue() && !keyAction.BaseAction)
            {
                continue;
            }

            // Items / auto-repeat actions (Shoot, Auto Shot, trinkets,
            // on-use items) cannot be queued against an in-progress spell
            // cast — pressing them now triggers ERR_SPELL_FAILED_ANOTHER_IN_PROGRESS.
            // Cast-time spells DO benefit from SQW so they are not gated here.
            if (playerReader.IsCasting() &&
                !keyAction.BaseAction &&
                castTimeReader.IsItem(keyAction))
            {
                continue;
            }

            bool interrupt() => bits.Target_Alive() && keyAction.CanBeInterrupted();

            if (castingHandler.CastIfReady(keyAction, interrupt) || (hunter && playerReader.TargetTooClose(targetGuid)))
            {
                break;
            }
        }

        HandleLostTarget();
    }

    private bool HandleHunterDeadZone(int targetGuid)
    {
        if (targetGuid == 0 || !bits.Target_Alive() || !bits.Target_Hostile())
            return false;

        if (hunterClosingTargetGuid != targetGuid)
            hunterTooCloseAt = 0;
        int min = playerReader.MinRange();
        int max = playerReader.MaxRange();
        bool tooClose = playerReader.TargetTooClose(targetGuid);
        if (tooClose)
        {
            playerReader.LastUIError = UI_ERROR.NONE;
            hunterTooCloseAt = Stopwatch.GetTimestamp();
            hunterTooCloseMinRange = min;
        }

        bool melee = playerReader.IsInMeleeRange();
        bool inGap = min is >= 5 and < 8 && max >= min && max <= 10 &&
            !playerReader.SpellInRange.Hunter_AutoShoot;
        bool closingAfterError = hunterTooCloseAt != 0 &&
            Stopwatch.GetElapsedTime(hunterTooCloseAt).TotalMilliseconds < HUNTER_CLOSE_RECOVERY_MS &&
            min <= Max(8, hunterTooCloseMinRange);

        if ((inGap || closingAfterError || (melee && hunterClosingTargetGuid == targetGuid)) &&
            bits.AutoShot() && !input.StopAttack.OnCooldown())
        {
            input.PressStopAttack();
            wait.Update();
            if (playerReader.TargetGuid != targetGuid || !bits.Target_Alive() || !bits.Target_Hostile())
                return true;
            melee = playerReader.IsInMeleeRange();
        }

        if (melee || (!inGap && !closingAfterError))
        {
            if (hunterClosingTargetGuid == targetGuid)
                stopMoving.StopForward();
            hunterClosingTargetGuid = 0;
            hunterTooCloseAt = 0;
            return false;
        }

        if (hunterClosingTargetGuid != targetGuid)
            logger.LogInformation("Hunter closing into melee against target {TargetGuid} at {MinRange}-{MaxRange} yards", targetGuid, min, max);
        hunterClosingTargetGuid = targetGuid;
        rangedFacingTargetGuid = 0;
        castingHandler.ApproachHunterMeleeTarget();
        return true;
    }

    private bool HandleLostTarget()
    {
        if (bits.Target_Alive())
            return false;

        logger.LogInformation("Target lost or dead; ending combat against {TargetGuid}", playerReader.TargetGuid);
        stopMoving.Stop();
        if (bits.Target())
        {
            if (playerReader.IsCasting() || bits.Any_AutoAttack())
                input.PressStopAttack();

            // Keep a confirmed dead target selected for LootGoal. Clearing it
            // here forces LootGoal to reconstruct the corpse through TargetLastTarget,
            // which is only a toggle and can fail when another action changed the
            // previous-target slot during combat teardown.
            if (!bits.Target_Dead())
            {
                input.PressClearTarget();
                wait.Update();
            }
            else
            {
                logger.LogInformation(
                    "Keeping dead target {TargetGuid} selected for looting",
                    playerReader.TargetGuid);
            }
        }

        if (!selectedTargetOnly && !bits.Target_Alive() &&
            combatLog.PlayerOrPetCombat() && combatLog.DamageTakenCount() > 0)
            threatFinder.FindPossibleThreats(Keys);

        return true;
    }

    private bool HandleCombatTimeout()
    {
        int health = playerReader.TargetHealthPercent();
        if (trackedTargetGuid != playerReader.TargetGuid || health < lastTargetHealth)
            ResetCombatTracking();
        lastTargetHealth = health;

        if (Stopwatch.GetElapsedTime(combatStartedAt).TotalMilliseconds < COMBAT_TIMEOUT_MS)
        {
            return false;
        }

        if (timeoutAttempts > 0 && Stopwatch.GetElapsedTime(lastTimeoutAttempt).TotalMilliseconds < 1000)
            return true;
        if (timeoutAttempts >= 3)
            throw new InvalidOperationException("Combat target could not be cleared after three recovery attempts.");
        timeoutAttempts++;
        lastTimeoutAttempt = Stopwatch.GetTimestamp();
        logger.LogWarning(
            "Combat exceeded {TimeoutMs}ms for target {TargetGuid}; clearing target to replan",
            COMBAT_TIMEOUT_MS, playerReader.TargetGuid);

        stopMoving.Stop();
        if (bits.Target())
        {
            if (playerReader.PetTarget() ||
                playerReader.IsCasting() ||
                bits.Any_AutoAttack())
            {
                input.PressStopAttack();
            }

            input.PressClearTarget();
            wait.Update();
        }

        return true;
    }

    private void ResetCombatTracking()
    {
        trackedTargetGuid = playerReader.TargetGuid;
        lastTargetHealth = playerReader.TargetHealthPercent();
        combatStartedAt = Stopwatch.GetTimestamp();
        timeoutAttempts = 0;
        lastTimeoutAttempt = 0;
        pausedAt = 0;
    }

    private System.Numerics.Vector3 GetCorpseLocation(float distance)
    {
        return PointEstimator.GetMapPos(playerReader.WorldMapArea, playerReader.WorldPos, playerReader.Direction, distance);
    }

}
