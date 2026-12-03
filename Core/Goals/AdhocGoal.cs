using Core.GOAP;

using Microsoft.Extensions.Logging;

using System.Diagnostics;

namespace Core.Goals;

public sealed class AdhocGoal : GoapGoal
{
    public override float Cost => key.Cost;

    private readonly ILogger logger;
    private readonly ConfigurableInput input;

    private readonly Wait wait;
    private readonly StopMoving stopMoving;
    private readonly PlayerReader playerReader;

    private readonly KeyAction key;
    private readonly CastingHandler castingHandler;
    private readonly IMountHandler mountHandler;
    private readonly AddonBits bits;
    private readonly CombatLog combatLog;

    private readonly bool? combatMatters;
    private const int FailedCastRetryDelayMs = 3000;
    private long lastFailedCast;
    private bool confirmedMonkeyWhileAuraRestricted;
    private readonly PetHealDiagnostics petHealDiagnostics = new();

    public AdhocGoal(KeyAction key, ILogger logger,
        ConfigurableInput input, Wait wait,
        PlayerReader playerReader, StopMoving stopMoving,
        CastingHandler castingHandler, IMountHandler mountHandler,
        AddonBits bits, CombatLog combatLog)
        : base(nameof(AdhocGoal))
    {
        this.logger = logger;
        this.input = input;
        this.wait = wait;
        this.stopMoving = stopMoving;
        this.playerReader = playerReader;
        this.key = key;
        this.castingHandler = castingHandler;
        this.mountHandler = mountHandler;
        this.bits = bits;
        this.combatLog = combatLog;

        if (bool.TryParse(key.InCombat, out bool result))
        {
            AddPrecondition(GoapKey.incombat, result);
            combatMatters = result;
        }

        Keys = [key];
    }

    public override bool CanRun()
    {
        if (!bits.Combat())
            petHealDiagnostics.Log(logger, "Adhoc", key, playerReader, bits, castingHandler.SpellInQueue());

        if (bits.Dead() || !playerReader.AuraDataRestricted)
            confirmedMonkeyWhileAuraRestricted = false;

        return !confirmedMonkeyWhileAuraRestricted &&
            (lastFailedCast == 0 || Stopwatch.GetElapsedTime(lastFailedCast).TotalMilliseconds >= FailedCastRetryDelayMs) &&
            key.CanRun();
    }

    public override void OnEnter()
    {
        if (key.BeforeCastDismount && mountHandler.IsMounted())
        {
            mountHandler.Dismount();
        }
    }

    public override void Update()
    {
        wait.Update();

        if (!CanRun() || castingHandler.SpellInQueue())
            return;

        if (key.Charge >= 1)
        {
            if (!castingHandler.CastIfReady(key, Interrupt))
                lastFailedCast = Stopwatch.GetTimestamp();
            else if (playerReader.AuraDataRestricted &&
                key.Name.Equals("Aspect of the Monkey", System.StringComparison.OrdinalIgnoreCase))
                confirmedMonkeyWhileAuraRestricted = true;
        }
    }

    private bool Interrupt()
    {
        if (key.Interrupts.Count > 0 && key.CanBeInterrupted())
            return true;

        return combatMatters.HasValue
            ? combatMatters.Value == bits.Combat() && combatLog.DamageTakenCount() > 0
            : combatLog.DamageTakenCount() > 0;
    }
}
