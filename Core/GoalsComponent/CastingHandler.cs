using Game;

using Microsoft.Extensions.Logging;

using System;
using static System.Diagnostics.Stopwatch;
using System.Threading;

using static Core.AddonTicks;
using static System.Math;

namespace Core.Goals;

public sealed partial class CastingHandler
{
#if DEBUG
    private const bool DEBUG = true;
#else
    private const bool DEBUG = false;
#endif

    public const int GCD = 1500;
    public const int MIN_GCD = 1000;
    public const int SPELL_QUEUE = 400;

    public const int SPELL_QUEUE_HALF = 200;

    private const int MAX_WAIT_MELEE_RANGE = 10_000;
    private const int UNCONFIRMED_RETRY_DELAY_MS = 2000;
    private const int RESTRICTED_FEEDBACK_MIN_MS = 100;

    private readonly ILogger<CastingHandler> logger;
    private readonly bool Log;
    private readonly ConfigurableInput input;

    private readonly Wait wait;
    private readonly PlayerReader playerReader;
    private readonly AddonReader addonReader;
    private readonly AddonBits bits;
    private readonly BagReader bagReader;

    private readonly CombatLog combatLog;

    private readonly ActionBarBits<IUsableAction> usableAction;
    private readonly ActionBarBits<ICurrentAction> currentAction;
    private readonly ActionBarCastTimeReader castTimeReader;
    private readonly CastEventReader castEventReader;

    private readonly ClassConfiguration classConfig;
    private readonly FormKeyActions forms;
    private readonly StopMoving stopMoving;

    private readonly ReactCastError react;

    private readonly CastingHandlerInterruptWatchdog interruptWatchdog;

    private readonly ApproachThrottle approachThrottle;

    public bool SpellInQueue()
    {
        // Returns true while a non-base press would be wasted; CombatGoal
        // uses this to skip non-base actions during the wait.
        //
        // Semantics line up with WoW's spell-queue window:
        //   - During cast: skip while RemainCast > SQW; inside the last SQW
        //     ms of the cast, return false so the next press queues.
        //   - During GCD: skip while GCD > SQW; inside the last SQW ms of
        //     the GCD, return false so the next press queues against the
        //     end-of-GCD boundary (the SpellQueueWindow CVar window).
        // The GCD branch used to gate on HalfSQW which both wasted press
        // attempts before SQW opened and skipped the SQW window itself —
        // the inversion here enables actual GCD-tail queueing.
        if (playerReader.IsCasting())
        {
            return playerReader.RemainCastMs > playerReader.SpellQueueTimeMs;
        }

        return playerReader.GCD.Value > playerReader.SpellQueueTimeMs;
    }

    public static int _GCD() => GCD;

    public CastingHandler(
        ILogger<CastingHandler> logger,
        ConfigurableInput input,
        ClassConfiguration classConfig,
        AddonBits bits,
        ActionBarBits<IUsableAction> usableAction,
        ActionBarBits<ICurrentAction> currentAction,
        ActionBarCastTimeReader castTimeReader,
        CastEventReader castEventReader,
        Wait wait,
        AddonReader addonReader,
        PlayerReader playerReader,
        BagReader bagReader,
        CombatLog combatLog,
        StopMoving stopMoving,
        ReactCastError react,
        CastingHandlerInterruptWatchdog interruptWatchdog,
        ApproachThrottle approachThrottle)
    {
        this.logger = logger;
        this.input = input;

        this.wait = wait;
        this.bits = bits;
        this.addonReader = addonReader;
        this.playerReader = playerReader;
        this.bagReader = bagReader;

        this.combatLog = combatLog;

        this.usableAction = usableAction;
        this.currentAction = currentAction;
        this.castTimeReader = castTimeReader;
        this.castEventReader = castEventReader;

        this.classConfig = classConfig;
        Log = classConfig.Log;
        forms = classConfig.Form;

        this.stopMoving = stopMoving;

        this.react = react;

        this.interruptWatchdog = interruptWatchdog;

        this.approachThrottle = approachThrottle;
    }

    /// <summary>
    /// Keepalive for the melee swing wait. The point here is staying on the mob and
    /// facing it, not reaching combat range, so this passes no arrival condition -
    /// see <see cref="ApproachThrottle.ShouldPress()"/> for why suppressing the press
    /// at close melee range was wrong.
    /// </summary>
    private void PressApproachThrottled()
    {
        if (approachThrottle.ShouldPress())
        {
            input.PressApproach();

            approachThrottle.OnPressed();
        }
    }

    internal bool TryFaceHunterRangedTarget(int targetGuid, CancellationToken token = default)
    {
        if (playerReader.Class != UnitClass.Hunter || !bits.Ammo() ||
            !combatLog.PlayerOrPetCombat() || bits.Dead() || token.IsCancellationRequested ||
            targetGuid == 0 || playerReader.TargetGuid != targetGuid ||
            !bits.Target_Alive() || !bits.Target_Hostile() ||
            playerReader.IsInMeleeRange() || !playerReader.WithInCombatRange() ||
            playerReader.IsCasting() || bits.SoftInteract_CombatBlocker() ||
            !approachThrottle.ShouldPress())
        {
            return false;
        }

        // Interact turns toward the target and may start running. Cancel that
        // movement once the heading settles so shots can start at range.
        if (playerReader.LastUIError == UI_ERROR.ERR_BADATTACKFACING)
            playerReader.LastUIError = UI_ERROR.NONE;
        input.PressApproach(token);
        try
        {
            wait.Update(token);
            wait.AfterEquals(Max(SPELL_QUEUE_HALF, playerReader.SpellQueueTimeMs), 2, playerReader._Direction);
        }
        finally
        {
            stopMoving.StopForward();
        }
        approachThrottle.OnPressed();
        wait.Until(SPELL_QUEUE_HALF, () => bits.NotMoving() || token.IsCancellationRequested);
        return true;
    }

    internal void ApproachHunterMeleeTarget()
    {
        if (!playerReader.IsCasting() && !bits.SoftInteract_CombatBlocker())
            PressApproachThrottled();
    }

    private int PressKeyAction(KeyAction item, CancellationToken token)
    {
        playerReader.LastUIError = UI_ERROR.NONE;

        if (item.AfterCastWaitSwing)
        {
            if (Log && item.Log)
                LogAfterCastWaitSwing(logger, item.Name);

            input.PressStopAttack();
        }

        long start = GetTimestamp();
        input.PressRandom(item, token);
        return (int)GetElapsedTime(start).TotalMilliseconds;
    }

    private static bool CastInstantSuccessful(int uiEvent)
    {
        return
            (UI_ERROR)uiEvent is
            UI_ERROR.CAST_START or
            UI_ERROR.CAST_SENT or
            UI_ERROR.CAST_SUCCESS or
            UI_ERROR.SPELL_FAILED_TARGETS_DEAD;
    }

    private int CastFeedbackWindow(int duration) =>
        bits.CastFeedbackRestricted()
            ? Min(duration, Max(RESTRICTED_FEEDBACK_MIN_MS, playerReader.DoubleNetworkLatency))
            : duration;

    private bool HasFreshCastEvent(KeyAction item, int beforeCastEventTime) =>
        beforeCastEventTime != playerReader.UIErrorTime.Value &&
        playerReader.CastState != UI_ERROR.NONE &&
        (item.SpellId == 0 || item.SpellId == playerReader.CastSpellId.Value);

    private bool AutoRepeatActive(KeyAction item) => item.Name switch
    {
        "Auto Shot" => bits.AutoShot(),
        "Shoot" => bits.Shoot(),
        _ => false
    };

    private static void WaitForItemCastResolution(Wait wait,
        AddonBits bits, PlayerReader playerReader,
        CancellationToken token)
    {
        bool wasAnyAuto = bits.Any_AutoAttack();
        int afterSentUIErrorTime = playerReader.UIErrorTime.Value;

        wait.Until(playerReader.DoubleNetworkLatency, Resolved);

        bool Resolved() =>
            bits.Any_AutoAttack() != wasAnyAuto ||
            afterSentUIErrorTime != playerReader.UIErrorTime.Value ||
            token.IsCancellationRequested;
    }

    private CastResult CastInstant(KeyAction item, CancellationToken token)
    {
        if (!playerReader.IsCasting() && bits.Moving() && item.BeforeCastStop)
        {
            stopMoving.Stop();
            wait.Until(SPELL_QUEUE_HALF,
                () => bits.NotMoving() || token.IsCancellationRequested);
        }

        int beforeAuraHash = playerReader.AuraCount.Hash;
        int beforeCastEventTime = playerReader.UIErrorTime.Value;
        UI_ERROR beforeCastEventValue = playerReader.CastState;
        bool beforeUsable = usableAction.Is(item);
        bool beforeAction = currentAction.Is(item);
        bool wasAutoRepeating = AutoRepeatActive(item);
        int hunterTargetGuid = playerReader.Class == UnitClass.Hunter ? playerReader.TargetGuid : 0;

        int castEventSequence = castEventReader.Sequence;
        int pressMs = PressKeyAction(item, token);
        if (item.BaseAction)
        {
            item.SetClicked();

            if (Log && item.Log)
                LogInstantBaseAction(logger, item.Name, pressMs);

            return CastResult.Success;
        }

        bool StartedAutoRepeat() => !wasAutoRepeating && AutoRepeatActive(item);

        bool FreshError() => HasFreshCastEvent(item, beforeCastEventTime) &&
            !CastInstantSuccessful(playerReader.CastEvent.Value);

        bool ConfirmedInstant() =>
            StartedAutoRepeat() ||
            castEventReader.HasSuccessfulEventSince(castEventSequence, item.SpellId) ||
            (HasFreshCastEvent(item, beforeCastEventTime) &&
             CastInstantSuccessful(playerReader.CastEvent.Value) &&
             (!bits.CastFeedbackRestricted() || playerReader.CastState != UI_ERROR.CAST_SENT));

        bool observedAction = false;
        bool ObservedAttempt()
        {
            observedAction = currentAction.Is(item);
            return observedAction || ConfirmedInstant() ||
                HasFreshCastEvent(item, beforeCastEventTime) || playerReader.TargetTooClose(hunterTargetGuid) ||
                token.IsCancellationRequested;
        }

        float elapsedMs = wait.Until(
            CastFeedbackWindow(Max(playerReader.HalfSpellQueueTimeMs, playerReader.RemainCastMs)
                + playerReader.NetworkLatency),
            ObservedAttempt);

        if (token.IsCancellationRequested)
            return CastResult.TokenInterrupted;

        if (playerReader.TargetTooClose(hunterTargetGuid))
            return CastResult.UIError;

        if (DEBUG && Log && item.Log)
            LogInstantInput(logger, item.Name, pressMs,
                playerReader.CastState, elapsedMs);

        if (elapsedMs < 0)
        {
            if (!DEBUG || (Log && item.Log))
                LogInstantInput(logger, item.Name, pressMs,
                    playerReader.CastState, elapsedMs);

            // Recheck feedback at the deadline in case it arrived with the final addon frame.
            if (!ConfirmedInstant())
            {
                if (FreshError())
                {
                    return CastResult.UIError;
                }

                return CastResult.CurrentActionNotDetected;
            }
        }

        // Melee Swing
        if (item.AfterCastWaitSwing)
        {
            elapsedMs = AfterCastWaitSwing(
                playerReader.MainHandSpeedMs() + playerReader.NetworkLatency,
                wait, item, playerReader, currentAction,
                PressApproachThrottled, token);

            static float AfterCastWaitSwing(int duration, Wait wait,
                KeyAction item,
                PlayerReader playerReader,
                ActionBarBits<ICurrentAction> currentAction,
                Action repeat, CancellationToken token)
                => wait.Until(
                    playerReader.MainHandSpeedMs() + playerReader.NetworkLatency,
                interrupt: () =>
                    !currentAction.Is(item) ||
                    playerReader.MainHandSwing.ElapsedMs() < playerReader.SpellQueueTimeMs ||
                    token.IsCancellationRequested, // swing timer reset from any miss
                repeat: repeat);
        }
        // Trinkets / Consumables
        // Spells appears in CombatLog
        else
        {
            int waitTime = CastFeedbackWindow(playerReader.SpellQueueTimeMs + playerReader.DoubleNetworkLatency);

            elapsedMs = wait.Until(waitTime, () =>
                beforeAuraHash != playerReader.AuraCount.Hash ||
                FreshError() ||
                ConfirmedInstant() ||
                token.IsCancellationRequested);
        }

        if (token.IsCancellationRequested)
            return CastResult.TokenInterrupted;

        if (DEBUG && Log && item.Log)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                bool usable = usableAction.Is(item);
                bool action = currentAction.Is(item);
                LogInstantUsableChange(logger, item.Name,
                    beforeUsable, usable,
                    beforeAction, action,
                    beforeCastEventValue,
                    playerReader.CastState);
            }
        }

        if (!ConfirmedInstant())
        {
            if (FreshError())
            {
                LogInstantInputFailed(logger, item.Name, pressMs, playerReader.CastState, elapsedMs);
                return CastResult.UIError;
            }

            if (elapsedMs < 0 && (!DEBUG || (Log && item.Log)))
            {
                if (logger.IsEnabled(LogLevel.Information))
                {
                    bool usable = usableAction.Is(item);
                    bool action = currentAction.Is(item);
                    LogInstantUsableChange(logger, item.Name,
                        beforeUsable, usable,
                        beforeAction, action,
                        beforeCastEventValue,
                        playerReader.CastState);
                }
            }

            return CastResult.UIFeedbackNotDetected;
        }

        if (!DEBUG && Log && item.Log)
        {
            LogInstantInput(logger, item.Name, pressMs,
                playerReader.CastState, elapsedMs);
        }

        if ((item.SpellId == 0 || observedAction) && beforeCastEventTime != playerReader.UIErrorTime.Value &&
            playerReader.CastState == UI_ERROR.CAST_SUCCESS)
        {
            item.SpellId = playerReader.CastSpellId.Value;
        }

        bool isItem = castTimeReader.IsItem(item);

        // For items (especially auto-repeat actions like Shoot / Auto Shot),
        // CAST_SENT confirms the keypress was registered but the action may
        // still fail at the server (e.g. ERR_BADATTACKFACING, OUT_OF_RANGE).
        // Wait a short follow-up window for either the auto-attack bit to
        // toggle (success) or a UNIT_SPELLCAST_FAILED to overwrite CastEvent
        // with the error code (failure -> outer retry path runs react.Do).
        if (isItem && !StartedAutoRepeat())
        {
            WaitForItemCastResolution(wait, bits, playerReader, token);

            // Per-spell event lookup — the global CastEvent cell would leak
            // events from other spells (pet cast, auto-shoot tick, etc.) and
            // either cause false-positive failures or hide real ones (a
            // BADATTACKFACING immediately overwritten by a later success).
            // CastEventReader maintains a per-spellId log so we read exactly
            // this item's most recent event. TryConsume clears the entry so
            // a stale event from a previous attempt can't fire twice.
            //
            // Fallback: when item.SpellId is 0 (never cast yet, or item
            // without a known spell ID), fall back to the global cell with
            // the cross-spell guard.
            if (item.SpellId != 0)
            {
                if (castEventReader.TryConsume(item.SpellId, out UI_ERROR ev) &&
                    !CastInstantSuccessful((int)ev))
                {
                    LogInstantInputFailed(logger, item.Name, pressMs, ev, 0);
                    return CastResult.UIError;
                }
            }
            else
            {
                UI_ERROR latest = (UI_ERROR)playerReader.CastEvent.Value;
                int latestSpellId = playerReader.CastSpellId.Value;
                bool eventIsOursOrUnknown =
                    latestSpellId == 0 || latestSpellId == item.SpellId;

                if (eventIsOursOrUnknown && HasFreshCastEvent(item, beforeCastEventTime) &&
                    !CastInstantSuccessful((int)latest))
                {
                    LogInstantInputFailed(logger, item.Name, pressMs, latest, 0);
                    return CastResult.UIError;
                }
            }
        }

        item.SetClicked();
        if (isItem)
        {
            playerReader.ResetLastCastGCD();
            wait.Update(token);
        }
        else
            playerReader.ReadLastCastGCD();

        return CastResult.Success;
    }

    private CastResult CastCastbar(KeyAction item, CancellationToken token)
    {
        wait.While(bits.Falling, token);

        if (!playerReader.IsCasting() && bits.Moving())
        {
            stopMoving.Stop();
            wait.Until(SPELL_QUEUE_HALF,
                () => bits.NotMoving() || token.IsCancellationRequested);
        }

        bool beforeUsable = usableAction.Is(item);
        int beforeCastEventTime = playerReader.UIErrorTime.Value;
        UI_ERROR beforeCastEventValue = playerReader.CastState;
        int beforeCastCount = playerReader.CastCount;
        int beforeCastSpell = playerReader.SpellBeingCast;
        bool wasChanneling = bits.Channeling();
        bool beforeAction = currentAction.Is(item);

        int castEventSequence = castEventReader.Sequence;
        int pressMs = PressKeyAction(item, token);

        if (item.BaseAction)
        {
            if (Log && item.Log)
                LogCastbarBaseAction(logger, item.Name, pressMs);

            item.SetClicked();
            return CastResult.Success;
        }

        bool StartedCasting()
        {
            int castingSpell = playerReader.SpellBeingCast;
            return (castingSpell != 0 &&
                    (castingSpell != beforeCastSpell || playerReader.CastCount != beforeCastCount) &&
                    (item.SpellId == 0 || castingSpell == item.SpellId)) ||
                (!wasChanneling && bits.Channeling());
        }

        bool ResolvedCastFeedback() =>
            StartedCasting() ||
            castEventReader.HasSuccessfulEventSince(castEventSequence, item.SpellId) ||
            (HasFreshCastEvent(item, beforeCastEventTime) && playerReader.CastState != UI_ERROR.CAST_SENT);

        float elapsedMs = wait.Until(
            CastFeedbackWindow(playerReader.DoubleNetworkLatency + playerReader.SpellQueueTimeMs),
            () => ResolvedCastFeedback() || HasFreshCastEvent(item, beforeCastEventTime) ||
                (!beforeAction && currentAction.Is(item)) || token.IsCancellationRequested);

        if (token.IsCancellationRequested)
            return CastResult.TokenInterrupted;

        if (DEBUG && Log && item.Log)
            LogCastbarInput(logger, item.Name, pressMs, elapsedMs);

        if (elapsedMs >= 0 && !ResolvedCastFeedback())
        {
            // A queued action can become a visible cast on the next frame.
            wait.Until(CastFeedbackWindow(Max(playerReader.DoubleNetworkLatency, SPELL_QUEUE_HALF)),
                () => ResolvedCastFeedback() || token.IsCancellationRequested);
        }

        if (token.IsCancellationRequested)
            return CastResult.TokenInterrupted;

        if (!ResolvedCastFeedback() &&
            (bits.CastFeedbackRestricted() || !HasFreshCastEvent(item, beforeCastEventTime)))
            return elapsedMs < 0 ? CastResult.CurrentActionNotDetected : CastResult.UIFeedbackNotDetected;

        if (DEBUG && Log && item.Log)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                bool casting = playerReader.IsCasting();
                bool channeling = bits.Channeling();
                bool usable = usableAction.Is(item);
                LogCastbarUsableChange(logger, item.Name,
                    casting, channeling,
                    playerReader.CastCount, beforeUsable, usable,
                    beforeCastEventValue,
                    playerReader.CastState);
            }
        }

        if (HasFreshCastEvent(item, beforeCastEventTime) &&
            playerReader.CastState < UI_ERROR.MAX_ERROR_RANGE)
        {
            return CastResult.UIError;
        }

        // at this point the player has castbar
        playerReader.ResetLastCastGCD();
        if (HasFreshCastEvent(item, beforeCastEventTime) && playerReader.CastSpellId.Value != 0)
            item.SpellId = playerReader.CastSpellId.Value;
        else if (StartedCasting() && playerReader.SpellBeingCast != 0)
            item.SpellId = playerReader.SpellBeingCast;
        item.SetClicked();

        if (item.AfterCastWaitCastbar)
        {
            if (playerReader.IsCasting() || bits.Channeling())
            {
                int expected = castTimeReader.Get(item);
                int remainMs = Max(0, Max(playerReader.RemainCastMs, expected) - playerReader.SpellQueueTimeMs);
                if (Log && item.Log)
                    LogVisibleAfterCastWaitCastbar(logger, item.Name, remainMs);

                WaitTillNoLongerCastingOrChanneling(remainMs, wait, playerReader, bits, RepeatPetAttack, token);
                if (token.IsCancellationRequested)
                {
                    if (Log && item.Log)
                        LogVisibleAfterCastWaitCastbarInterrupted(logger, item.Name);

                    return CastResult.TokenInterrupted;
                }
            }
            else if (HasFreshCastEvent(item, beforeCastEventTime) && playerReader.CastState == UI_ERROR.CAST_START)
            {
                beforeCastEventValue = playerReader.CastState;

                int expected = castTimeReader.Get(item);
                int remainMs = Max(0, Max(playerReader.RemainCastMs, expected) - playerReader.SpellQueueTimeMs);
                if (Log && item.Log)
                    LogHiddenAfterCastWaitCastbar(logger, item.Name, remainMs);

                WaitTilCastStateChange(remainMs, beforeCastEventValue, wait, playerReader, RepeatPetAttack, token);

                if (token.IsCancellationRequested)
                {
                    if (Log && item.Log)
                        LogHiddenAfterCastWaitCastbarInterrupted(logger, item.Name);

                    return CastResult.TokenInterrupted;
                }
            }

            // Apply the Cooldown
            // Successfull Cast
            item.SetClicked();
        }
        else if (!DEBUG && Log && item.Log)
            LogCastbarInput(logger, item.Name, pressMs, elapsedMs);

        return CastResult.Success;
    }

    private static void WaitTillNoLongerCastingOrChanneling(int remainMs, Wait wait,
        PlayerReader playerReader, AddonBits bits, Action repeat, CancellationToken token)
    {
        wait.Until(remainMs,
            interrupt: () =>
            (!playerReader.IsCasting() && !bits.Channeling()) ||
            token.IsCancellationRequested,
            repeat);
    }

    private static float WaitTilCastStateChange(int durationMs, UI_ERROR beforeCastEventValue,
        Wait wait, PlayerReader playerReader, Action repeat, CancellationToken token)
    {
        return wait.Until(durationMs,
            interrupt: () =>
            beforeCastEventValue != playerReader.CastState ||
            token.IsCancellationRequested,
            repeat);
    }

    public bool CastIfReady(KeyAction item, Func<bool> interrupt)
    {
        return item.CanRun() && Cast(item, interrupt);
    }

    private bool PreparedForCast(KeyAction item, CancellationToken token)
    {
        if (item.HasForm && playerReader.Form != item.FormValue)
        {
            bool beforeUsable = usableAction.Is(item);
            Form beforeForm = playerReader.Form;

            if (!SwitchForm(item, token))
            {
                return false;
            }

            if (!WaitForGCD(item, false, false, token))
            {
                return false;
            }

            //TODO: upon form change and GCD - have to check Usable state
            if (!beforeUsable && !usableAction.Is(item))
            {
                if (Log && item.Log)
                    LogAfterFormSwitchNotUsable(logger, item.Name, beforeForm, playerReader.Form);

                return false;
            }
        }

        if (bits.Shoot())
        {
            input.PressStopAttack();
            input.PressStopAttack();

            int waitTimeMs = playerReader.GCD.Value;

            float elapsedMs = wait.Until(waitTimeMs, token);
            LogStopShootAndWait(logger, waitTimeMs, elapsedMs);

            if (elapsedMs >= 0)
            {
                wait.Update(token);
                return false;
            }
        }

        if (!item.BaseAction && !WaitForGCD(item, true, false, token))
        {
            return false;
        }

        if (item.BeforeCastFaceTarget && !playerReader.IsCasting())
        {
            input.PressFastInteract();

            const int updateCount = 2;
            float e = wait.AfterEquals(playerReader.SpellQueueTimeMs,
                updateCount, playerReader._Direction);

            stopMoving.StopForward();

            if (Log && item.Log)
                LogBeforeCastFaceTarget(logger, item.Name, e);
        }

        if (item.BeforeCastDelay > 0)
        {
            if (!playerReader.IsCasting() && bits.Moving() && (item.BeforeCastStop || castTimeReader.HasCastBar(item)))
            {
                stopMoving.Stop();
                wait.Until(SPELL_QUEUE_HALF,
                    () => bits.NotMoving() || token.IsCancellationRequested);
            }
            int delay = Random.Shared.Next(item.BeforeCastDelay, item.BeforeCastMaxDelay);

            if (Log && item.Log)
                LogBeforeCastDelay(logger, item.Name, delay);

            wait.Until(delay, token);
        }

        return true;
    }

    private void CheckPostCastFlags(KeyAction item, int auraHash, CancellationToken token)
    {
        int bagHash = bagReader.Hash;

        if (item.AfterCastWaitBuff)
        {
            int totalTime =
                Max(playerReader.GCD.Value, playerReader.RemainCastMs) +
                playerReader.SpellQueueTimeMs +
                playerReader.NetworkLatency;

            float elapsedMs = AfterCastWaitBuff(totalTime,
                auraHash, wait, playerReader, combatLog, token);

            if (Log && item.Log)
            {
                if (logger.IsEnabled(LogLevel.Information))
                {
                    string auraCount = playerReader.AuraCount.ToString();
                    LogAfterCastWaitBuff(logger,
                        item.Name, auraCount,
                        (MissType)combatLog.TargetMissType.Value, elapsedMs);
                }
            }

            static float AfterCastWaitBuff(int totalTime, int auraHash, Wait wait,
                PlayerReader playerReader, CombatLog combatLog, CancellationToken token)
                => wait.Until(totalTime, () =>
                auraHash != playerReader.AuraCount.Hash ||
                (MissType)combatLog.TargetMissType.Value != MissType.NONE ||
                token.IsCancellationRequested);
        }

        if (item.AfterCastAuraExpected)
        {
            int delay = playerReader.SpellQueueTimeMs +
                Max(playerReader.RemainCastMs,
                castTimeReader.IsItem(item) ? 0 : playerReader.LastCastGCD);

            if (Log && item.Log)
                LogAfterCastAuraExpected(logger, item.Name,
                    (MissType)combatLog.TargetMissType.Value, delay);

            item.SetClicked(delay);
        }

        if (item.AfterCastWaitBag)
        {
            int waitTimeMs =
                playerReader.SpellQueueTimeMs +
                playerReader.DoubleNetworkLatency +
                (BAG_UPDATE * (int)addonReader.AvgUpdateLatency);

            float elapsedMs = AfterCastWaitBag(waitTimeMs, bagHash, wait, bagReader, token);
            if (Log && item.Log)
                LogAfterCastWaitBag(logger, item.Name, bagHash, bagReader.Hash, elapsedMs);

            static float AfterCastWaitBag(int totalTime, int bagHash, Wait wait,
                BagReader bagReader, CancellationToken token) =>
                wait.Until(totalTime,
                () => bagHash != bagReader.Hash || token.IsCancellationRequested);
        }

        if (item.AfterCastWaitCombat)
        {
            float elapsedMs = AfterCastWaitCombat(2 * GCD, wait, bits, token);

            if (Log && item.Log)
                LogAfterCastWaitCombat(logger, item.Name, elapsedMs);

            static float AfterCastWaitCombat(int timeMs, Wait wait, AddonBits bits,
                CancellationToken token)
                => wait.Until(timeMs,
                () => bits.Combat() || token.IsCancellationRequested);
        }

        if (item.AfterCastWaitMeleeRange)
        {
            int lastKnownHealth = playerReader.HealthCurrent();
            int initialMinRange = playerReader.MinRange();

            float elapsedMs = AfterCastWaitMeleeRange(MAX_WAIT_MELEE_RANGE,
                lastKnownHealth, initialMinRange,
                wait, playerReader, token);

            if (Log && item.Log)
                LogAfterCastWaitMeleeRange(logger, item.Name, elapsedMs);

            static float AfterCastWaitMeleeRange(int duration,
                int lastKnownHealth, int initialMinRange,
                Wait wait, PlayerReader playerReader,
                CancellationToken token)
                => wait.Until(duration,
                () =>
                playerReader.MinRange() > initialMinRange ||
                playerReader.IsInMeleeRange() ||
                playerReader.IsTargetCasting() ||
                playerReader.HealthCurrent() < lastKnownHealth ||
                token.IsCancellationRequested);
        }

        if (item.AfterCastStepBack != 0 && !token.IsCancellationRequested)
        {
            int pressDurationMs =
                item.AfterCastStepBack != -1
                ? item.AfterCastStepBack
                : playerReader.GCD.Value != 0
                ? playerReader.GCD.Value
                : MIN_GCD - playerReader.SpellQueueTimeMs;

            if (Log && item.Log)
                LogAfterCastStepBack(logger, item.Name, pressDurationMs);

            input.StartBackward(true);

            if (Random.Shared.Next(3) == 0)
                input.PressJump();

            float elapsedMs = wait.Until(pressDurationMs, token);

            // todo: does this necessary ?
            if (Log && item.Log)
                LogAfterCastStepBackInterrupted(logger, item.Name, elapsedMs);

            input.StopBackward(false);
        }

        if (item.AfterCastWaitGCD)
        {
            if (Log && item.Log)
                LogAfterCastWaitGCD(logger, item.Name, playerReader.GCD.Value);

            wait.Until(playerReader.GCD.Value, token);
        }

        if (item.AfterCastDelay > 0)
        {
            int delay = Random.Shared.Next(item.AfterCastDelay, item.AfterCastMaxDelay);

            if (Log && item.Log)
                LogAfterCastDelay(logger, item.Name, delay);

            float elapsedMs = wait.Until(delay, token);
            if (Log && item.Log && elapsedMs >= 0)
            {
                LogAfterCastDelayInterrupted(logger, item.Name, elapsedMs);
            }
        }
    }

    public bool Cast(KeyAction item, Func<bool> interrupt)
    {
        CancellationToken token = CancellationToken.None;

        bool hasCastBar = castTimeReader.HasCastBar(item);

        if (item.PressDuration > InputDuration.DefaultPress ||
            hasCastBar)
            token = interruptWatchdog.Set(interrupt);

        if (!PreparedForCast(item, token))
            return false;

        int auraHash = playerReader.AuraCount.Hash;

        Func<KeyAction, CancellationToken, CastResult> castStrategy =
            hasCastBar
            ? CastCastbar
            : CastInstant;

        int targetGuid = playerReader.TargetGuid;
        int beforeCastEventTime = playerReader.UIErrorTime.Value;
        CastResult result = castStrategy(item, token);
        if (playerReader.Class == UnitClass.Hunter && targetGuid != 0 && playerReader.TargetGuid == targetGuid &&
            (playerReader.TargetTooClose(targetGuid) ||
                (result == CastResult.UIError && playerReader.CastState == UI_ERROR.SPELL_FAILED_TOO_CLOSE &&
                    HasFreshCastEvent(item, beforeCastEventTime))))
        {
            playerReader.RecordUIError(UI_ERROR.SPELL_FAILED_TOO_CLOSE, targetGuid);
            item.DelayUnconfirmedRetry(UNCONFIRMED_RETRY_DELAY_MS);
            return false;
        }
        if (result == CastResult.UIError && !token.IsCancellationRequested)
        {
            LogFailedAttemptTryAgain(logger, item.Name);
            react.Do(item, token);

            if (!token.IsCancellationRequested)
                result = castStrategy(item, token);
        }

        if (result != CastResult.Success)
        {
            if (DeferUnconfirmedCast(item, result))
            {
                if (item.Name.Equals("Auto Shot", StringComparison.OrdinalIgnoreCase))
                    TryFaceHunterRangedTarget(targetGuid, token);

                // A rejected next-swing attack can produce no cast event and
                // exit before its usual interact keepalive. Re-face the same
                // target while keeping the normal retry delay.
                if (item.AfterCastWaitSwing && !token.IsCancellationRequested &&
                    combatLog.PlayerOrPetCombat() && !bits.Dead() &&
                    targetGuid != 0 && playerReader.TargetGuid == targetGuid &&
                    bits.Target_Alive() && bits.Target_Hostile() &&
                    playerReader.IsInMeleeRange() && !playerReader.IsCasting() &&
                    !bits.SoftInteract_CombatBlocker())
                {
                    if (approachThrottle.ShouldPress())
                    {
                        float directionBefore = playerReader.Direction;
                        input.PressApproach(token);
                        wait.Update(token);
                        float turnStart = wait.UntilCount(5, () =>
                            playerReader.Direction != directionBefore || token.IsCancellationRequested ||
                            playerReader.TargetGuid != targetGuid || !bits.Target_Alive());
                        if (turnStart >= 0 && playerReader.Direction != directionBefore &&
                            !token.IsCancellationRequested && playerReader.TargetGuid == targetGuid && bits.Target_Alive())
                        {
                            wait.AfterEquals(1000, 4, playerReader._Direction);
                        }
                        approachThrottle.OnPressed();
                    }
                }

                return false;
            }

            if (result == CastResult.TokenInterrupted && item.CancelOnInterrupt)
            {
                input.PressESC();
                WaitForGCD(item, false, true, CancellationToken.None);
                wait.Fixed(playerReader.NetworkLatency);
            }

            LogFailedDueReason(logger, item.Name, result);
            return false;
        }

        if (!item.BaseAction)
        {
            int durationMs = UpdateGCD();

            if (DEBUG && Log && item.Log)
                LogWaitForGCD(logger, item.Name, playerReader.LastCastGCD,
                    playerReader.GCD.Value, playerReader.RemainCastMs, durationMs);
        }

        CheckPostCastFlags(item, auraHash, token);

        item.ConsumeCharge();

        return true;
    }

    private bool DeferUnconfirmedCast(KeyAction item, CastResult result)
    {
        if (result is not (CastResult.CurrentActionNotDetected or CastResult.UIFeedbackNotDetected))
            return false;

        item.DelayUnconfirmedRetry(UNCONFIRMED_RETRY_DELAY_MS);
        // Pull and combat can contain distinct KeyAction instances for the same
        // spell. Carry the retry delay across that goal transition as well.
        foreach (KeyAction action in classConfig.Pull.Sequence)
            DelayMatchingAction(action, item);
        foreach (KeyAction action in classConfig.Combat.Sequence)
            DelayMatchingAction(action, item);
        if (Log && item.Log)
            LogUnconfirmedCast(logger, item.Name, result, UNCONFIRMED_RETRY_DELAY_MS);
        return true;
    }

    private static void DelayMatchingAction(KeyAction action, KeyAction attempted)
    {
        if (!ReferenceEquals(action, attempted) && !action.BaseAction &&
            action.ConsoleKey == attempted.ConsoleKey &&
            string.Equals(action.Name, attempted.Name, StringComparison.OrdinalIgnoreCase))
            action.DelayUnconfirmedRetry(UNCONFIRMED_RETRY_DELAY_MS);
    }

    public bool WaitForGCD(KeyAction item, bool spellQueue, bool ignoreRemainCast, CancellationToken token)
    {
        int duration = ignoreRemainCast
            ? playerReader.GCD.Value
            : Max(playerReader.GCD.Value, playerReader.RemainCastMs);

        duration += playerReader.NetworkLatency;

        if (spellQueue)
            duration -= playerReader.SpellQueueTimeMs;

        if (duration <= 0)
            return true;

        float elapsedMs = wait.Until(duration, token);

        if (DEBUG && Log && item.Log)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                bool usable = usableAction.Is(item);
                LogGCD(logger, item.Name, usable, duration, elapsedMs);
            }
        }

        return elapsedMs < 0;
    }

    private int UpdateGCD()
    {
        int durationMs =
            Max(playerReader.LastCastGCD, playerReader.GCD.Value)
            - playerReader.SpellQueueTimeMs;

        return durationMs;
    }

    public bool SwitchForm(KeyAction item, CancellationToken token)
    {
        return
            forms.Get(item.FormValue, out KeyAction? formAction)
            && CastInstant(formAction!, token) == CastResult.Success;
    }

    private void RepeatPetAttack()
    {
        if (classConfig.AutoPetAttack &&
            bits.Combat() &&
            bits.Pet() &&
            (!playerReader.PetTarget() ||
            playerReader.TargetGuid != playerReader.PetTargetGuid) &&
            !input.PetAttack.OnCooldown())
        {
            if (!playerReader.IsCasting() && !bits.Channeling())
                input.PressStopAttack();

            input.PressPetAttack();
        }
    }

    #region Logging

    [LoggerMessage(
        EventId = 0060,
        Level = LogLevel.Information,
        Message = "Stop Shoot and wait {WaitTimeMs}ms | {ElapsedMs}ms")]
    static partial void LogStopShootAndWait(ILogger logger, int waitTimeMs, float elapsedMs);

    [LoggerMessage(
        EventId = 0070,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastWaitSwing")]
    static partial void LogAfterCastWaitSwing(ILogger logger, string name);

    [LoggerMessage(
        EventId = 0071,
        Level = LogLevel.Information,
        Message = "[{name,-17}] instant input {pressTime}ms")]
    static partial void LogInstantBaseAction(ILogger logger, string name, int pressTime);

    [LoggerMessage(
        EventId = 0072,
        Level = LogLevel.Information,
        Message = "[{name,-17}] instant input {pressTime}ms {castState} {inputElapsedMs}ms")]
    static partial void LogInstantInput(ILogger logger, string name, int pressTime, UI_ERROR castState, float inputElapsedMs);

    [LoggerMessage(
        EventId = 0073,
        Level = LogLevel.Warning,
        Message = "[{name,-17}] instant input {pressTime}ms {castState} {inputElapsedMs}ms")]
    static partial void LogInstantInputFailed(ILogger logger, string name, int pressTime, UI_ERROR castState, float inputElapsedMs);

    [LoggerMessage(
        EventId = 0074,
        Level = LogLevel.Information,
        Message = "[{name,-17}] " +
        "instant usable: {beforeUsable}->{afterUsable} | " +
        "current: {beforeCurrent}->{afterCurrent} | " +
        "{beforeCastEvent}->{afterCastEvent}")]
    static partial void LogInstantUsableChange(ILogger logger, string name,
        bool beforeUsable, bool afterUsable,
        bool beforeCurrent, bool afterCurrent,
        UI_ERROR beforeCastEvent, UI_ERROR afterCastEvent);

    [LoggerMessage(
        EventId = 0075,
        Level = LogLevel.Information,
        Message = "[{name,-17}] castbar input {pressTime}ms")]
    static partial void LogCastbarBaseAction(ILogger logger, string name, int pressTime);

    [LoggerMessage(
        EventId = 0076,
        Level = LogLevel.Information,
        Message = "[{name,-17}] castbar input {pressTime}ms {inputElapsedMs}ms")]
    static partial void LogCastbarInput(ILogger logger, string name, int pressTime, float inputElapsedMs);

    [LoggerMessage(
        EventId = 0077,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... count: {castCount} | casting: {casting} | channeling: {channeling} | usable: {beforeUsable}->{afterUsable} | {beforeCastEvent}->{afterCastEvent}")]
    static partial void LogCastbarUsableChange(ILogger logger, string name, bool casting, bool channeling, int castCount, bool beforeUsable, bool afterUsable, UI_ERROR beforeCastEvent, UI_ERROR afterCastEvent);

    [LoggerMessage(
        EventId = 0078,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastWaitCastbar(V) {remain}ms or interrupt...")]
    static partial void LogVisibleAfterCastWaitCastbar(ILogger logger, string name, int remain);

    [LoggerMessage(
        EventId = 0079,
        Level = LogLevel.Warning,
        Message = "[{name,-17}] ... AfterCastWaitCastbar(v) interrupted!")]
    static partial void LogVisibleAfterCastWaitCastbarInterrupted(ILogger logger, string name);

    [LoggerMessage(
        EventId = 0080,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastWaitCastbar(h) {remain}ms or interrupt...")]
    static partial void LogHiddenAfterCastWaitCastbar(ILogger logger, string name, int remain);

    [LoggerMessage(
        EventId = 0081,
        Level = LogLevel.Warning,
        Message = "[{name,-17}] ... AfterCastWaitCastbar(h) interrupted!")]
    static partial void LogHiddenAfterCastWaitCastbarInterrupted(ILogger logger, string name);


    [LoggerMessage(
        EventId = 0082,
        Level = LogLevel.Warning,
        Message = "[{name,-17}] ... after {before}->{after} form switch still not usable!")]
    static partial void LogAfterFormSwitchNotUsable(ILogger logger, string name, Form before, Form after);

    [LoggerMessage(
        EventId = 0083,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... BeforeCastDelay {delayBeforeCast}ms")]
    static partial void LogBeforeCastDelay(ILogger logger, string name, int delayBeforeCast);

    [LoggerMessage(
        EventId = 0084,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastWaitBuff count: {auraCount} | miss: {missType} | {elapsedMs}ms")]
    static partial void LogAfterCastWaitBuff(ILogger logger, string name, string auraCount, MissType missType, float elapsedMs);

    [LoggerMessage(
        EventId = 0085,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastWaitCombat {delayAfterCast}ms")]
    static partial void LogAfterCastWaitCombat(ILogger logger, string name, float delayAfterCast);

    [LoggerMessage(
        EventId = 0086,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastDelay {delayAfterCast}ms")]
    static partial void LogAfterCastDelay(ILogger logger, string name, int delayAfterCast);

    [LoggerMessage(
        EventId = 0087,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastDelay interrupted {delayElaspedMs}ms")]
    static partial void LogAfterCastDelayInterrupted(ILogger logger, string name, float delayElaspedMs);

    [LoggerMessage(
        EventId = 0088,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastStepBack {stepBackAfterCast}ms")]
    static partial void LogAfterCastStepBack(ILogger logger, string name, int stepBackAfterCast);

    [LoggerMessage(
        EventId = 0089,
        Level = LogLevel.Information,
        Message = "[{name,-17}] .... AfterCastStepBack {stepbackElapsedMs}ms")]
    static partial void LogAfterCastStepBackInterrupted(ILogger logger, string name, float stepbackElapsedMs);

    [LoggerMessage(
        EventId = 0090,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... GCD usable: {usable} | remain: {remain}ms | {elapsedMs}ms")]
    static partial void LogGCD(ILogger logger, string name, bool usable, int remain, float elapsedMs);

    [LoggerMessage(
        EventId = 0091,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... form {before}->{after} | {elapsedMs}ms")]
    static partial void LogFormChanged(ILogger logger, string name, Form before, Form after, float elapsedMs);

    [LoggerMessage(
        EventId = 0092,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastWaitBag {before}->{after} {elapsedMs}ms")]
    static partial void LogAfterCastWaitBag(ILogger logger, string name, int before, int after, float elapsedMs);

    [LoggerMessage(
        EventId = 0093,
        Level = LogLevel.Information,
        Message = "[{name,-17}] PrevGCD: {prevGCD}ms | GCD: {gcd}ms | Cast: {remainCastMs}ms | Next spell {duration}ms")]
    static partial void LogWaitForGCD(ILogger logger, string name, int prevGCD, int gcd, int remainCastMs, float duration);

    [LoggerMessage(
        EventId = 0094,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastAuraExpected miss: {miss} {delay}ms")]
    static partial void LogAfterCastAuraExpected(ILogger logger, string name, MissType miss, int delay);

    [LoggerMessage(
        EventId = 0095,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastWaitGCD {gcd}ms")]
    static partial void LogAfterCastWaitGCD(ILogger logger, string name, int gcd);

    [LoggerMessage(
        EventId = 0096,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... AfterCastWaitMeleeRange {elapsedMs}ms")]
    static partial void LogAfterCastWaitMeleeRange(ILogger logger, string name, float elapsedMs);

    [LoggerMessage(
        EventId = 0097,
        Level = LogLevel.Warning,
        Message = "[{name,-17}] ... Failed try again!")]
    static partial void LogFailedAttemptTryAgain(ILogger logger, string name);

    [LoggerMessage(
        EventId = 0098,
        Level = LogLevel.Error,
        Message = "[{name,-17}] ... Cast failed due {reason}!")]
    static partial void LogFailedDueReason(ILogger logger, string name, CastResult reason);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "[{name,-17}] ... Cast unconfirmed ({reason}), deferring retries for at least {delayMs}ms")]
    static partial void LogUnconfirmedCast(ILogger logger, string name, CastResult reason, int delayMs);

    [LoggerMessage(
        EventId = 0099,
        Level = LogLevel.Information,
        Message = "[{name,-17}] ... BeforeCastFaceTarget {elapsedMs}ms")]
    static partial void LogBeforeCastFaceTarget(ILogger logger, string name, float elapsedMs);


    #endregion
}
