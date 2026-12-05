using System;

namespace Core.Goals;

public sealed class BlacklistTargetGoal : GoapGoal
{
    public override float Cost => 2;

    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly ConfigurableInput input;
    private readonly Wait wait;
    private readonly IBlacklist targetBlacklist;
    private const int ClearRetryIntervalMs = 500;
    private long nextClearAt;

    public BlacklistTargetGoal(PlayerReader playerReader,
        AddonBits bits,
        ConfigurableInput input,
        IBlacklist blacklist,
        Wait wait)
        : base(nameof(BlacklistTargetGoal))
    {
        this.playerReader = playerReader;
        this.bits = bits;
        this.input = input;
        this.targetBlacklist = blacklist;
        this.bits = bits;
        this.wait = wait;
    }

    public override bool CanRun()
    {
        return bits.Target() && targetBlacklist.Is();
    }

    public override void OnEnter()
    {
        input.StopForward(true);
        if (playerReader.PetTarget() ||
            playerReader.IsCasting() ||
            bits.Any_AutoAttack())
        {
            input.PressStopAttack();
        }

        ClearTarget();
    }

    public override void Update()
    {
        if (Environment.TickCount64 >= nextClearAt && bits.Target() && targetBlacklist.Is())
            ClearTarget();
    }

    private void ClearTarget()
    {
        nextClearAt = Environment.TickCount64 + ClearRetryIntervalMs;
        input.PressClearTarget();
        wait.Update();
    }
}
