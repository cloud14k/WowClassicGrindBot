using Core.GOAP;

using Microsoft.Extensions.Logging;
using System;

namespace Core.Goals;

public sealed class ParallelGoal : GoapGoal
{
    public override float Cost => 3f;

    private readonly ILogger logger;
    private readonly ConfigurableInput input;
    private readonly StopMoving stopMoving;
    private readonly Wait wait;
    private readonly PlayerReader playerReader;
    private readonly CastingHandler castingHandler;
    private readonly IMountHandler mountHandler;

    private static bool None() => false;

    private bool castSuccess;
    private bool foodUsed;
    private bool drinkUsed;

    public (bool Food, bool Drink) TakeRecoveryActions()
    {
        var result = (foodUsed, drinkUsed);
        foodUsed = drinkUsed = false;
        return result;
    }

    public ParallelGoal(ILogger logger, ConfigurableInput input, Wait wait,
        PlayerReader playerReader, StopMoving stopMoving, ClassConfiguration classConfig,
        CastingHandler castingHandler, IMountHandler mountHandler)
        : base(nameof(ParallelGoal))
    {
        this.logger = logger;
        this.input = input;
        this.stopMoving = stopMoving;
        this.wait = wait;
        this.playerReader = playerReader;
        this.castingHandler = castingHandler;
        this.mountHandler = mountHandler;

        AddPrecondition(GoapKey.incombat, false);

        Keys = classConfig.Parallel.Sequence;
    }

    public override bool CanRun()
    {
        for (int i = 0; i < Keys.Length; i++)
        {
            if (Keys[i].CanRun())
                return true;
        }
        return false;
    }

    public override void OnEnter()
    {
        if (mountHandler.IsMounted())
        {
            mountHandler.Dismount();
        }

        for (int i = 0; i < Keys.Length; i++)
        {
            if (Keys[i].BeforeCastStop)
            {
                stopMoving.Stop();
                wait.Update();
                break;
            }
        }
    }

    public override void Update()
    {
        if (castingHandler.SpellInQueue())
        {
            wait.Update();
            return;
        }

        if (!castSuccess)
        {
            for (int i = 0; i < Keys.Length; i++)
            {
                if (castingHandler.CastIfReady(Keys[i], None))
                {
                    if (Keys[i].Name.Equals("Food", StringComparison.OrdinalIgnoreCase)) foodUsed = true;
                    if (Keys[i].Name.Equals("Drink", StringComparison.OrdinalIgnoreCase)) drinkUsed = true;
                    Keys[i].SetClicked();
                    castSuccess = true;
                }
            }

            wait.Update(playerReader.DoubleNetworkLatency);
            wait.Update();
        }
    }

    public override void OnExit()
    {
        castSuccess = false;
        wait.Update();
    }
}
