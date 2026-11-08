using Core.Database;
using Core.GOAP;
using Core.Training;

using Microsoft.Extensions.Logging;

using SharedLib;
using SharedLib.Extensions;
using SharedLib.NpcFinder;

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

using WowheadDB;

namespace Core.Goals;

public sealed partial class LootGoal : GoapGoal, IGoapEventListener
{
    public override float Cost => 4.6f;

    private const int MAX_TIME_TO_REACH_MELEE = 10000;

    private readonly ILogger<LootGoal> logger;
    private readonly ConfigurableInput input;

    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly Wait wait;
    private readonly AreaDB areaDb;
    private readonly StopMoving stopMoving;
    private readonly BagReader bagReader;
    private readonly ClassConfiguration classConfig;
    private readonly NpcNameTargeting npcNameTargeting;
    private readonly CombatLog combatLog;
    private readonly PlayerDirection playerDirection;
    private readonly GoapAgentState state;
    private readonly TrainingRecorder trainingRecorder;

    private readonly CancellationToken token;

    private readonly List<CorpseEvent> corpseLocations = [];

    private bool canGather;
    private int targetId;

    // Whether OnEnter managed to park the loot state machine at CORPSE before
    // interacting. Only then can a later CLOSED be attributed to this corpse
    // rather than being left over from the previous one. See LootWindowOpen.
    private bool lootStateReset;

    // Snapshot taken before the interact press, so anything that lands during
    // it still counts. See LootWindowOpen.
    private int bagHashBeforeLoot;
    private int moneyBeforeLoot;

    public LootGoal(ILogger<LootGoal> logger,
        ConfigurableInput input, Wait wait,
        PlayerReader playerReader, AreaDB areaDb, BagReader bagReader,
        StopMoving stopMoving, AddonBits bits,
        ClassConfiguration classConfig, NpcNameTargeting npcNameTargeting,
        PlayerDirection playerDirection,
        GoapAgentState state, CombatLog combatLog,
        CancellationTokenSource cts,
        TrainingRecorder trainingRecorder)
        : base(nameof(LootGoal))
    {
        this.logger = logger;
        this.trainingRecorder = trainingRecorder;
        this.input = input;
        this.wait = wait;
        this.playerReader = playerReader;
        this.bits = bits;
        this.areaDb = areaDb;
        this.stopMoving = stopMoving;
        this.bagReader = bagReader;
        this.combatLog = combatLog;
        this.classConfig = classConfig;
        this.npcNameTargeting = npcNameTargeting;
        this.playerDirection = playerDirection;
        this.state = state;

        this.token = cts.Token;
        AddPrecondition(GoapKey.pulled, false);
        AddPrecondition(GoapKey.dangercombat, false);
        AddPrecondition(GoapKey.shouldloot, true);
        AddEffect(GoapKey.shouldloot, false);
    }

    public override void OnEnter()
    {
        // A LootGoal instance can be reused across plans. Do not carry the previous
        // corpse's gatherability into this loot transaction.
        canGather = false;
        targetId = 0;

        trainingRecorder.RecordEvent("LootStart");
        stopMoving.StopForward();

        float e = wait.UntilCount(Loot.RESET_UPDATE_COUNT, LootReset);
        lootStateReset = e >= 0;
        if (e < 0)
        {
            LogWarnWindowStillOpen(logger, playerReader.LootWindowCount.Value, e);
            wait.Fixed(Loot.LOOT_PER_ITEM_TIME_MS);
        }

        if (combatLog.DamageTakenCount() == 0)
        {
            WaitForLosingTarget();
        }

        CheckInventoryFull();

        // Baseline before the interact press, not after: the corpse can be
        // emptied by the first press inside LootKeyboard, long before
        // HandleSuccessfulLoot starts watching. Money covers the coin-only
        // corpses that leave the bags untouched.
        bagHashBeforeLoot = bagReader.HashNewOrStackGain;
        moneyBeforeLoot = playerReader.Money.Value;

        if (TryLoot())
        {
            HandleSuccessfulLoot();
        }
        else
        {
            HandleFailedLoot();
        }

        CleanUpAfterLooting();
        trainingRecorder.RecordEvent("LootEnd");

        ClearTargetIfNeeded();
    }

    private void WaitForLosingTarget()
    {
        if (bits.Target() && bits.Target_Dead())
            return;

        float elapsedMs = wait.Until(playerReader.DoubleNetworkLatency, bits.NoTarget);

        LogLostTarget(logger, elapsedMs);
    }

    private void CheckInventoryFull()
    {
        if (!bagReader.BagsFull())
            return;

        logger.LogWarning("Inventory is full");
    }

    private bool TryLoot()
    {
        bool reachedCorpse = LootKeyboard();
        int maxTimeLootWindowOpenMs =
            Math.Max(playerReader.DoubleNetworkLatency, Loot.LOOTFRAME_OPEN_TIME_MS);

        // LootKeyboard reports that the corpse was targeted/reached. That does
        // not prove an interaction opened a loot transaction, especially when
        // SoftInteract is disabled and LastTarget is used. Give the client its
        // normal response window before deciding that keyboard looting worked.
        if (reachedCorpse && wait.Until(maxTimeLootWindowOpenMs, LootWindowOpen) >= 0)
        {
            return true;
        }

        if (reachedCorpse)
        {
            logger.LogWarning(
                "Keyboard reached corpse but no loot transaction was observed; trying cursor loot. Target={HasTarget} LootStatus={LootStatus}",
                bits.Target(), playerReader.LootEvent.Value);
        }
        else
        {
            LogKeyboardLootFailed(logger, bits.Target());
        }

        return !input.KeyboardOnly && LootMouse();
    }

    private void HandleSuccessfulLoot()
    {
        int maxTimeLootWindowOpenMs =
            Math.Max(playerReader.DoubleNetworkLatency, Loot.LOOTFRAME_OPEN_TIME_MS);

        float windowOpenElapsedMs = wait.Until(maxTimeLootWindowOpenMs,
            LootWindowOpen,
            TryPressSafeApproachOnCooldown);

        int availableItems = playerReader.LootWindowCount.Value;
        state.RecentlyLooted.Add(playerReader.TargetGuid);

        int maxTimeLootWindowClosedMs =
            Math.Max(playerReader.LootWindowCount.Value, 1) *
            (playerReader.DoubleNetworkLatency + Loot.LOOT_PER_ITEM_TIME_MS);

        float windowClosedElapsedMs = wait.Until(maxTimeLootWindowClosedMs, LootWindowClosed);

        bool success = windowOpenElapsedMs >= 0 && windowClosedElapsedMs >= 0;
        if (success)
        {
            trainingRecorder.RecordEvent("LootSuccess");
            LogLootSuccess(logger, availableItems, windowOpenElapsedMs, windowClosedElapsedMs);
            // Keyboard looting can succeed before LootMouse reaches its corpse-target
            // branch, where gatherability used to be checked. Evaluate it here so
            // every successful loot path can queue a skinnable corpse.
            CheckForCanGather();
        }
        else
        {
            trainingRecorder.RecordEvent("LootFailed");
            SendGoapEvent(ScreenCaptureEvent.Default);
            LogLootFailed(logger, windowOpenElapsedMs, windowClosedElapsedMs);
        }

        if (success)
        {
            GatherCorpseIfNeeded();
        }

        if (bits.LootFrameShown())
        {
            input.PressESC();
            wait.Update();
        }
    }

    private void GatherCorpseIfNeeded()
    {
        if (!canGather)
            return;

        state.GatherableCorpseCount++;

        CorpseEvent? ce = GetClosestCorpse();
        if (ce == null)
            return;

        SendGoapEvent(new SkinCorpseEvent(ce.MapLoc, ce.Radius, targetId));
    }

    private void HandleFailedLoot()
    {
        trainingRecorder.RecordEvent("LootFailed", "Target not found");
        SendGoapEvent(ScreenCaptureEvent.Default);
        Log("Loot Failed, target not found!");
    }

    private void CleanUpAfterLooting()
    {
        SendGoapEvent(new RemoveClosestPoi(CorpseEvent.NAME));
        state.LootableCorpseCount = Math.Max(0, state.LootableCorpseCount - 1);

        if (corpseLocations.Count > 0)
        {
            corpseLocations.Remove(GetClosestCorpse()!);
        }
    }

    private void ClearTargetIfNeeded()
    {
        if (canGather || !bits.Target())
        {
            return;
        }

        if (bits.Target() && bits.Target_Dead())
        {
            input.PressClearTarget();
            wait.Update();
        }

        if (bits.Target())
        {
            SendGoapEvent(ScreenCaptureEvent.Default);
            LogWarning("Unable to clear target! Check Bindpad settings!");
        }
    }

    public void OnGoapEvent(GoapEventArgs e)
    {
        if (e is CorpseEvent corpseEvent)
        {
            corpseLocations.Add(corpseEvent);
        }
    }

    private bool FoundByCursor()
    {
        npcNameTargeting.ChangeNpcType(NpcNames.Corpse);

        wait.Fixed(playerReader.NetworkLatency);
        npcNameTargeting.WaitForUpdate();

        ReadOnlySpan<CursorType> types = [CursorType.Loot, CursorType.Vendor];
        if (!npcNameTargeting.FindBy(types, token))
        {
            logger.LogWarning("Loot corpse scan found no lootable nameplate. TrackedCorpses={Count}",
                corpseLocations.Count);
            return false;
        }

        Log("Nearest Corpse clicked...");

        // A direct right-click can quick-loot without ever selecting the corpse
        // as the target, so observe the loot transaction before requiring a target.
        int maxTimeLootWindowOpenMs =
            Math.Max(playerReader.DoubleNetworkLatency, Loot.LOOTFRAME_OPEN_TIME_MS);
        if (wait.Until(maxTimeLootWindowOpenMs, LootWindowOpen) >= 0)
        {
            Log("Loot transaction observed after clicking corpse nameplate.");
            return true;
        }

        float elapsedMs = wait.Until(playerReader.DoubleNetworkLatency, bits.Target);
        LogFoundNpcNameCount(logger, npcNameTargeting.NpcCount, elapsedMs);

        npcNameTargeting.ChangeNpcType(NpcNames.None);

        CheckForCanGather();

        bool reachedCorpse = (bits.Target() && playerReader.MinRangeZero()) || MoveToTargetAndReached();
        if (!reachedCorpse)
            return false;

        // With soft-interact disabled, the branch above only restores the dead
        // unit as target. It must still send Interact Target once in melee range;
        // otherwise LootKeyboard reports success without ever opening/autolooting
        // the corpse, and LootGoal never falls back to mouse interaction.
        bool lootAlreadyStarted = bits.LootFrameShown() ||
            playerReader.LootWindowCount.Value > 0 ||
            bagHashBeforeLoot != bagReader.HashNewOrStackGain ||
            moneyBeforeLoot != playerReader.Money.Value;
        if (!lootAlreadyStarted)
        {
            input.PressInteract();
            wait.Update();
        }

        // Reaching a corpse only proves that the target was found. Interact can
        // be ignored by the client (for example, if the corpse is just outside
        // its interaction radius), so let TryLoot fall through to cursor loot
        // unless the addon reports a loot window, items/money, or its completed
        // open/close transition.
        bool transactionObserved = wait.Until(maxTimeLootWindowOpenMs,
            LootWindowOpen,
            TryPressSafeApproachOnCooldown) >= 0;
        if (!transactionObserved)
        {
            logger.LogWarning(
                "Corpse nameplate clicked but no loot transaction observed. Target={HasTarget} LootStatus={LootStatus} LootCount={LootCount}",
                bits.Target(), playerReader.LootEvent.Value, playerReader.LootWindowCount.Value);
        }

        return transactionObserved;
    }

    private CorpseEvent? GetClosestCorpse()
    {
        CorpseEvent? closest = null;

        float minDistance = float.MaxValue;
        Vector3 playerWorldLoc = playerReader.WorldPos;

        foreach (CorpseEvent corpse in corpseLocations)
        {
            Vector3 worldPos = WorldMapAreaDB.ToWorld_FlipXY(corpse.MapLoc, playerReader.WorldMapArea);

            float distance = playerWorldLoc.WorldDistanceXYTo(worldPos);
            if (distance < minDistance)
            {
                minDistance = distance;
                closest = corpse;
            }
        }

        return closest;
    }

    private void CheckForCanGather()
    {
        if (!classConfig.GatherCorpse)
        {
            logger.LogInformation(
                "Cannot evaluate corpse gathering: Skin={Skin} Herb={Herb} Mine={Mine} Salvage={Salvage}",
                classConfig.Skin, classConfig.Herb, classConfig.Mine, classConfig.Salvage);
            return;
        }

        int currentTargetId = playerReader.TargetId;
        if (currentTargetId > 0)
        {
            targetId = currentTargetId;
        }

        if (targetId <= 0)
        {
            canGather = false;
            logger.LogWarning("Cannot evaluate corpse gathering: no creature target ID is available.");
            return;
        }

        Area? area = areaDb.CurrentArea;

        if (area == null && (classConfig.Herb || classConfig.Mine || classConfig.Salvage))
        {
            logger.LogWarning(
                "Current area is not loaded; area-based gathering checks are unavailable. TargetId={TargetId}",
                targetId);
        }

        bool skinAvailable = false;
        if (classConfig.Skin)
        {
            bool creatureFound = areaDb.TryGetCreature(targetId, out Creature creature);
            skinAvailable = creatureFound && creature.SkinLoot != 0;
            logger.LogInformation(
                "Skinning metadata: TargetId={TargetId} CreatureFound={CreatureFound} SkinLoot={SkinLoot} Available={Available}",
                targetId, creatureFound, creatureFound ? creature.SkinLoot : 0, skinAvailable);
        }

        canGather = skinAvailable || (area != null && GatherAvailable(classConfig, areaDb, area, targetId));

        LogShouldGather(logger, targetId, canGather);
    }

    private static bool GatherAvailable(ClassConfiguration config, AreaDB areaDB, Area area, int npcId) =>
        (config.Skin && areaDB.TryGetCreature(npcId, out Creature c) && c.SkinLoot != 0) ||
        (config.Herb && area.gatherable.AsSpan().BinarySearch(npcId) >= 0) ||
        (config.Mine && area.minable.AsSpan().BinarySearch(npcId) >= 0) ||
        (config.Salvage && area.salvegable.AsSpan().BinarySearch(npcId) >= 0);

    /// <summary>
    /// "A loot transaction happened", not literally "the frame is open right now".
    ///
    /// <para>
    /// Cell 97 (<c>GetNumLootItems() * 10 + lastLoot</c>) is written once per addon
    /// frame, so it can only report a state that outlives one frame. Looting does
    /// not: the items are taken during <c>LOOT_OPENED</c> - by the client on quick
    /// loot, or by the addon's own <c>LootSlot</c> loop when the client declines it -
    /// so by the next write <c>GetNumLootItems()</c> is back to 0 and lastLoot has
    /// already run READY -> CLOSED. Sampling for READY alone therefore misses every
    /// such corpse and the caller's wait always expires, reporting a failure for
    /// loot that is already in the bags.
    /// </para>
    ///
    /// <para>
    /// CLOSED is the one part of that sequence that survives sampling - the addon
    /// holds it for LOOT_RESET_RATE frames before reverting to CORPSE - and OnEnter
    /// has already parked the state at CORPSE, so seeing CLOSED here means the
    /// window came and went between two reads.
    /// </para>
    ///
    /// <para>
    /// CLOSED still reverts after LOOT_RESET_RATE though, so a corpse emptied by
    /// the first interact press can have run the whole cycle before this is first
    /// called. The bag hash and the coin count are levels rather than pulses -
    /// they never revert - so comparing them against the snapshot OnEnter took
    /// before pressing catches that case regardless of timing. Coin-only loot
    /// leaves the bags untouched, which is why money is checked too.
    /// </para>
    /// </summary>
    private bool LootWindowOpen()
    {
        if (playerReader.LootWindowCount.Value > 0 ||
            bagHashBeforeLoot != bagReader.HashNewOrStackGain ||
            moneyBeforeLoot != playerReader.Money.Value)
        {
            return true;
        }

        LootStatus status = (LootStatus)playerReader.LootEvent.Value;

        return status is LootStatus.READY ||
            (lootStateReset && status is LootStatus.CLOSED);
    }

    private bool LootWindowClosed() => !bits.LootFrameShown();

    private bool LootMouse()
    {
        stopMoving.Stop();
        wait.Update();

        if (FoundByCursor())
        {
            return true;
        }
        else if (corpseLocations.Count > 0)
        {
            Vector3 playerMap = playerReader.MapPos;
            CorpseEvent e = GetClosestCorpse()!;
            float heading = DirectionCalculator.CalculateMapHeading(playerMap, e.MapLoc);
            playerDirection.SetDirection(heading);
            wait.Fixed(playerReader.DoubleNetworkLatency);
            wait.Update();

            logger.LogInformation("Look at possible closest corpse and try once again...");

            if (FoundByCursor())
            {
                return true;
            }
        }

        bool reachedCorpse = LootKeyboard();
        if (!reachedCorpse)
            return false;

        int maxTimeLootWindowOpenMs =
            Math.Max(playerReader.DoubleNetworkLatency, Loot.LOOTFRAME_OPEN_TIME_MS);
        return wait.Until(maxTimeLootWindowOpenMs, LootWindowOpen) >= 0;
    }

    private bool LootKeyboard()
    {
        CorpseEvent? e = GetClosestCorpse();
        if (e != null)
        {
            float targetDirection = DirectionCalculator.CalculateMapHeading(playerReader.MapPos, e.MapLoc);
            playerDirection.SetDirection(targetDirection);

            wait.Fixed(playerReader.DoubleNetworkLatency);
            wait.Update();
        }

        if (bits.SoftInteract_Enabled() &&
            (!bits.SoftInteract() || EligibleCorpseSoftTargetExists()))
        {
            input.PressInteract();
            wait.Update();

            if (state.RecentlyLooted.Contains(playerReader.TargetGuid))
            {
                logger.LogError("Keyboard target already looted 1");
                input.PressClearTarget();
                wait.Update();
            }
        }

        if (!SelectCorpseTargetWithRetries())
        {
            LogWarning("Keyboard No target found after TargetLastTarget retries!");
            return false;
        }

        if (bits.Target())
        {
            int targetGuid = playerReader.TargetGuid;
            Log($"Loot target selected {targetGuid}!");
            if (state.RecentlyLooted.Contains(targetGuid))
            {
                input.PressClearTarget();
                wait.Update();

                LogWarning($"Keyboard target already looted! {targetGuid}");
            }
            else
            {
                Log($"Loot target found {targetGuid}!");
            }
        }

        if (!bits.Target_Dead())
        {
            LogWarning("Keyboard Don't attack alive target!");

            input.PressClearTarget();
            wait.Update();

            return false;
        }

        CheckForCanGather();

        bool reachedCorpse = (bits.Target() && playerReader.MinRangeZero()) || MoveToTargetAndReached();
        if (!reachedCorpse)
            return false;

        // The old keyboard flow interacted again once the dead target was in
        // range. The earlier soft-interact attempt can happen before LastTarget
        // has selected this corpse, so it is not enough to prove this corpse was
        // actually opened.
        bool targetInteractAllowed = !bits.SoftInteract_Enabled() ||
            !bits.SoftInteract() || EligibleCorpseSoftTargetExists();
        if (targetInteractAllowed && !LootWindowOpen())
        {
            input.PressInteract();
            wait.Update();
        }

        return true;
    }

    private bool SelectCorpseTargetWithRetries()
    {
        const int maxAttempts = 3;
        const int targetWaitMs = 500;
        int expectedGuid = GetClosestCorpse()?.PackedGuid ?? 0;

        bool IsExpectedCorpseTarget() => bits.Target() && bits.Target_Dead() &&
            !state.RecentlyLooted.Contains(playerReader.TargetGuid) &&
            (expectedGuid == 0 || playerReader.TargetGuid == expectedGuid);

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (IsExpectedCorpseTarget())
            {
                logger.LogInformation(
                    "Expected corpse {TargetGuid} is already selected; skipping TargetLastTarget.",
                    playerReader.TargetGuid);
                return true;
            }

            int previousGuid = bits.Target() ? playerReader.TargetGuid : 0;
            if (state.RecentlyLooted.Contains(previousGuid))
                logger.LogWarning("TargetLastTarget is currently on an already looted corpse {TargetGuid}.",
                    previousGuid);

            // TargetLastTarget toggles between recent targets. Keep the current
            // target while retrying so each G can advance to the previous one;
            // clearing first can erase the toggle state and repeat the same miss.
            input.PressLastTarget();
            wait.Until(targetWaitMs, () => bits.Target() &&
                playerReader.TargetGuid != previousGuid);
            if (IsExpectedCorpseTarget())
            {
                logger.LogInformation(
                    "TargetLastTarget selected corpse {TargetGuid} on attempt {Attempt}/{MaxAttempts}.",
                    playerReader.TargetGuid, attempt, maxAttempts);
                return true;
            }

            logger.LogWarning(
                "TargetLastTarget attempt {Attempt}/{MaxAttempts} did not select expected corpse. HasTarget={HasTarget} TargetGuid={TargetGuid} Dead={Dead} ExpectedGuid={ExpectedGuid}",
                attempt, maxAttempts, bits.Target(), playerReader.TargetGuid,
                bits.Target() && bits.Target_Dead(), expectedGuid);
        }

        return false;
    }

    private bool EligibleCorpseSoftTargetExists() =>
        bits.SoftInteract() &&
        bits.SoftInteract_Hostile() &&
        bits.SoftInteract_Dead() &&
        !bits.SoftInteract_Tagged() &&
        playerReader.SoftInteract_Type == GuidType.Creature;

    private bool MoveToTargetAndReached()
    {
        if (!bits.Moving())
        {
            logger.LogInformation("Moving to corpse...");
            wait.While(input.Approach.OnCooldown);

            TryPressSafeApproachOnCooldownIfNeeded();
            float movementStartedMs = wait.Until(input.Approach.PressDuration, bits.Moving);
            logger.LogWarning("Movement Detected ? {elapsedMs}ms", movementStartedMs);
        }

        float elapsedMs = wait.Until(MAX_TIME_TO_REACH_MELEE,
            NotMovingOrLootAvailable, TryPressSafeApproachOnCooldownIfNeeded);

        if (logger.IsEnabled(LogLevel.Information))
        {
            bool target = bits.Target();
            bool moving = bits.Moving();
            bool minRangeZero = playerReader.MinRangeZero();
            LogReachedCorpse(logger, target, moving, minRangeZero, elapsedMs);
        }

        return bits.Target() && playerReader.MinRangeZero();
    }

    private bool NotMovingOrLootAvailable() => !bits.Target() || bits.NotMoving() || playerReader.LootWindowCount.Value > 0;

    private void TryPressSafeApproachOnCooldownIfNeeded()
    {
        if (bits.Target() && (!bits.SoftInteract() || EligibleCorpseSoftTargetExists()))
        {
            if (!bits.Moving() && !playerReader.IsInMeleeRange())
            {
                if (input.PressedApproachOnCooldown())
                {
                    wait.Update();
                }
            }
        }
    }

    private void TryPressSafeApproachOnCooldown()
    {
        if (bits.Target() && input.PressedApproachOnCooldown())
        {
            wait.Update();
        }
    }


    private bool LootReset()
    {
        return (LootStatus)playerReader.LootEvent.Value == LootStatus.CORPSE;
    }

    #region Logging

    private void Log(string text)
    {
        logger.LogInformation(text);
    }

    private void LogWarning(string text)
    {
        logger.LogWarning(text);
    }

    [LoggerMessage(
        EventId = 0130,
        Level = LogLevel.Information,
        Message = "Loot Successful items: {count} - open: {openElapsedMs}ms - close: {closedElapsedMs}ms")]
    static partial void LogLootSuccess(ILogger logger, int count, float openElapsedMs, float closedElapsedMs);

    [LoggerMessage(
        EventId = 0131,
        Level = LogLevel.Information,
        Message = "Loot Failed open: {openElapsedMs}ms - close: {closedElapsedMs}ms")]
    static partial void LogLootFailed(ILogger logger, float openElapsedMs, float closedElapsedMs);

    [LoggerMessage(
        EventId = 0132,
        Level = LogLevel.Information,
        Message = "Found NpcName Count: {npcCount} {elapsedMs}ms")]
    static partial void LogFoundNpcNameCount(ILogger logger, int npcCount, float elapsedMs);

    [LoggerMessage(
        EventId = 0133,
        Level = LogLevel.Information,
        Message = "Has target ? {hasTarget} | moving ? {moving} | meleeRange ? {meleeRange} | Reached corpse ? {elapsedMs}ms")]
    static partial void LogReachedCorpse(ILogger logger, bool hasTarget, bool moving, bool meleeRange, float elapsedMs);

    [LoggerMessage(
        EventId = 0134,
        Level = LogLevel.Information,
        Message = "Should gather {targetId} ? {shouldGather}")]
    static partial void LogShouldGather(ILogger logger, int targetId, bool shouldGather);

    [LoggerMessage(
        EventId = 0135,
        Level = LogLevel.Information,
        Message = "Lost target {elapsedMs}ms")]
    static partial void LogLostTarget(ILogger logger, float elapsedMs);

    [LoggerMessage(
        EventId = 0136,
        Level = LogLevel.Error,
        Message = "Keyboard loot failed! Has target ? {hasTarget}")]
    static partial void LogKeyboardLootFailed(ILogger logger, bool hasTarget);

    [LoggerMessage(
        EventId = 0147,
        Level = LogLevel.Warning,
        Message = "OnEnter window still open! Available Loot: {count} {elapsedMs}ms")]
    static partial void LogWarnWindowStillOpen(ILogger logger, int count, float elapsedMs);

    #endregion
}
