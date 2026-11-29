using Core.GOAP;

namespace Core.Goals;

/// <summary>Wait for health to recover after out-of-combat actions have run.</summary>
public sealed class WaitForHealthGoal : GoapGoal
{
    // Parallel food and drink actions take precedence over waiting.
    public override float Cost => 3.01f;

    private readonly PlayerReader player;
    private readonly StopMoving stopMoving;
    private readonly Wait wait;
    private bool eating;
    private bool drinking;

    public WaitForHealthGoal(PlayerReader player, StopMoving stopMoving, Wait wait)
        : base(nameof(WaitForHealthGoal))
    {
        this.player = player;
        this.stopMoving = stopMoving;
        this.wait = wait;
        AddPrecondition(GoapKey.incombat, false);
        AddPrecondition(GoapKey.isdead, false);
    }

    public void RecordActions(bool food, bool drink)
    {
        eating |= food;
        drinking |= drink;
    }

    public void ResetRecovery() => eating = drinking = false;

    public override bool CanRun()
    {
        int health = player.HealthPercent();
        int mana = player.ManaPercent();
        if (health >= 100) eating = false;
        if (mana >= 100) drinking = false;
        return health is >= 0 and < 80 || eating || drinking;
    }

    public override void OnEnter() => stopMoving.Stop();

    public override void Update() => wait.Update();
}
