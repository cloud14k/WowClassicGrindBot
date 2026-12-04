using Microsoft.Extensions.Logging;

using System;
using static System.Diagnostics.Stopwatch;

using static System.MathF;

namespace Core.Goals;

/// <summary>
/// Re-acquires whatever is currently attacking the player once the previous
/// target is gone or dead.
///
/// <para>
/// Lifted out of <see cref="CombatGoal"/> so <see cref="FindThreatGoal"/> can
/// reach it. The recovery only ever ran while CombatGoal was the active goal,
/// which requires a live target - so the exact state that needs it most
/// (in combat, target dead, still being hit) could not reach it.
/// </para>
/// </summary>
public sealed class ThreatFinder
{
    private readonly ILogger<ThreatFinder> logger;
    private readonly ConfigurableInput input;
    private readonly Wait wait;
    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly CombatLog combatLog;
    private int failedSearches;

    public ThreatFinder(ILogger<ThreatFinder> logger,
        ConfigurableInput input, Wait wait,
        PlayerReader playerReader, AddonBits bits,
        CombatLog combatLog)
    {
        this.logger = logger;
        this.input = input;
        this.wait = wait;
        this.playerReader = playerReader;
        this.bits = bits;
        this.combatLog = combatLog;
    }

    /// <param name="resetOnNewTarget">
    /// The combat key sequence whose <see cref="KeyAction.ResetOnNewTarget"/>
    /// entries are cleared once a new target is acquired, so per-target debuffs
    /// are not considered still on cooldown against a different mob.
    /// </param>
    public void FindPossibleThreats(ReadOnlySpan<KeyAction> resetOnNewTarget)
    {
        if (bits.Pet() && playerReader.PetAlive() && bits.Pet_Defensive() &&
            playerReader.PetTarget() && bits.PetTarget_Alive())
        {
            input.PressTargetPet();
            wait.Update();
            input.PressTargetOfTarget();
            wait.Update();

            if (bits.Target_Alive() && bits.Target_Hostile() &&
                playerReader.TargetGuid != playerReader.PetGuid)
            {
                logger.LogInformation("Found new target by pet.");
                PrepareAcquiredThreat(resetOnNewTarget);
                return;
            }

            logger.LogInformation("Pet target acquisition failed; falling back to Tab.");
            if (bits.Target())
            {
                input.PressClearTarget();
                wait.Update();
            }
        }

        // FindThreatGoal can own many consecutive ticks, unlike CombatGoal which
        // only reached this path on the tick its target died. Respect the key's
        // own cooldown so it cannot turn into Tab spam.
        if (input.TargetNearestTarget.OnCooldown())
        {
            wait.Update();
            return;
        }

        logger.LogInformation("Checking target in front...");
        input.PressNearestTarget();
        wait.Update();

        if (bits.Target() && !bits.Target_Dead() && bits.Target_Hostile())
        {
            // Only keep a threat to us or the pet. A nearby mob fighting
            // somebody else must not become the next combat goal's target.
            if (bits.TargetTarget_PlayerOrPet() ||
                combatLog.DamageTaken.Contains(playerReader.TargetGuid))
            {
                logger.LogWarning("Found new target!");
                PrepareAcquiredThreat(resetOnNewTarget);
                return;
            }
        }

        logger.LogWarning("Possible threats {DamageTakenCount}!", combatLog.DamageTakenCount());

        if (bits.Target())
        {
            input.PressClearTarget();
            wait.Update();
        }

        if (bits.SoftInteract_Enabled())
        {
            UnstuckDeadSoftTargetLock();
        }

        if (combatLog.PlayerOrPetCombat() && !bits.Dead() && !bits.Target_Alive())
        {
            failedSearches++;
            // Keep searching even when damage/corpse conditions prevent routes
            // from running. Turn in bounded steps to expose enemies behind us.
            input.PressFixed(input.TurnLeftKey, 250, default);
        }
    }

    private void ResetSearchFallback()
    {
        failedSearches = 0;
    }

    private void PrepareAcquiredThreat(ReadOnlySpan<KeyAction> combatSequence)
    {
        ResetCooldowns(combatSequence);
        ResetSearchFallback();

        // A threat already in melee goes straight to Combat, skipping the
        // interact that normally faces the target in ApproachTargetGoal.
        bool interacted = playerReader.IsInMeleeRange() && !playerReader.IsCasting() &&
            !bits.SoftInteract_CombatBlocker() && input.PressedApproachOnCooldown();
        wait.Update();
        if (interacted)
            wait.AfterEquals(playerReader.SpellQueueTimeMs, 2, playerReader._Direction);
    }

    private static void ResetCooldowns(ReadOnlySpan<KeyAction> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            KeyAction keyAction = span[i];
            if (keyAction.ResetOnNewTarget)
            {
                keyAction.ResetCooldown();
                keyAction.ResetCharges();
            }
        }
    }

    public void UnstuckDeadSoftTargetLock()
    {
        if (!bits.SoftInteract() ||
            !bits.SoftInteract_Dead() ||
            !bits.Auto_Attack() ||
            combatLog.LastDamageDoneTime.ElapsedMs() < playerReader.MainHandSpeedMs() * 2 ||
            combatLog.DamageTakenCount() == 0)
        {
            return;
        }

        logger.LogWarning("Turn away from dead softTarget due locking current target interaction!");

        float previousDirection = playerReader.Direction;
        float totalRotation = 0f;
        long started = GetTimestamp();

        ConsoleKey turnKey = Random.Shared.Next(2) == 0
            ? input.TurnLeftKey
            : input.TurnRightKey;

        try
        {
            input.SetKeyState(turnKey, true, false);
            while (bits.SoftInteract() && bits.SoftInteract_Dead() &&
                !bits.Dead() && combatLog.PlayerOrPetCombat() &&
                totalRotation < Tau - 0.2f && GetElapsedTime(started).TotalMilliseconds < 2500)
            {
                wait.Update();
                float currentDirection = playerReader.Direction;
                totalRotation += Abs(SplineFollowerCore.WrapPi(currentDirection - previousDirection));
                previousDirection = currentDirection;
            }
        }
        finally { input.SetKeyState(turnKey, false, true); }

        if (!bits.Dead() && combatLog.PlayerOrPetCombat() &&
            bits.SoftInteract() && bits.SoftInteract_Dead())
        {
            logger.LogWarning("Dead soft target persisted after bounded turn; strafing");
            input.PressFixed(input.StrafeLeft.ConsoleKey, 500, default);
            return;
        }
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Cleared dead soft target after {TurnDegrees:F0} degree turn", totalRotation * 180f / PI);
        }
    }
}
