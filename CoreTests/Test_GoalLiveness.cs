using Core;
using Core.GOAP;
using Core.Goals;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PPather.Data;
using Core.Training;
using SharedLib;
using System;
using System.Collections.Generic;
using System.Collections.Frozen;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CoreTests;

// Offline regressions drive production goals with fake input. Reflection only
// advances clocks and seeds the narrow state windows that caused the deadlocks.
internal static class Test_GoalLiveness
{
    public static void Run()
    {
        StandalonePathSelection();
        ProfileClassValidation();
        HunterPetRecovery();
        HealthRecoverySettingsPersistence();
        TargetLevelFiltering();
        BlacklistedTargetRecovery();
        WaitDeadlines();
        ApproachRequiresSustainedInactivity();
        Test_ProbeBarReader.Run();
        UnknownRangeIsNotClose();
        HunterRangeAndSlotReadings();
        PauseWaitingTick();
        RecoveryKeepsSearching();
        CombatTimeout();
        OtherPlayerKill();
        ApproachCombatTransition();
        ApproachRecoveryDeadline();
        TargetClearAutoResume();
        RouteRecovery();
        InstantCastFeedback();
        RestrictedCastFeedback();
        SoftTargetRecovery();
        ControlledCastRecovery();
        Console.WriteLine("Goal liveness regression: PASS");
    }

    private sealed class AlwaysBlacklist : IBlacklist
    {
        public bool Is() => true;
    }

    private static void BlacklistedTargetRecovery()
    {
        using Test_CombatRecovery.Fixture f = new();
        f.SetTarget(987, true, false);
        BlacklistTargetGoal goal = new(f.Player, f.Bits, f.Input, new AlwaysBlacklist(), f.Wait);
        f.Input.StartForward(true);
        goal.OnEnter();
        Assert(!f.Input.IsKeyDown(f.Config.ForwardKey) && f.Backend.Pressed.Count(k => k == ConsoleKey.Delete) == 1,
            "Blacklisted target handling releases forward and attempts to clear the target");
        goal.Update();
        Assert(f.Backend.Pressed.Count(k => k == ConsoleKey.Delete) == 1,
            "A failed target clear is not retried every tick");
        Set(goal, "nextClearAt", 0L);
        goal.Update();
        Assert(f.Backend.Pressed.Count(k => k == ConsoleKey.Delete) == 2,
            "A target that remains blacklisted is cleared again after the retry interval");
        f.SetTarget(0, false, false);
        Set(goal, "nextClearAt", 0L);
        goal.Update();
        Assert(f.Backend.Pressed.Count(k => k == ConsoleKey.Delete) == 2,
            "Clearing stops once the target disappears");
    }

    private static void ProfileClassValidation()
    {
        ClassConfiguration profile = new() { ClassName = "Rogue", FileName = "Rogue_12.json" };
        profile.ValidatePlayerClass(UnitClass.Rogue);
        AssertThrows<InvalidOperationException>(() => profile.ValidatePlayerClass(UnitClass.Hunter),
            "A Rogue profile cannot be run on a Hunter");
        new ClassConfiguration().ValidatePlayerClass(UnitClass.Hunter);
    }

    private static void HunterPetRecovery()
    {
        using Test_CombatRecovery.Fixture f = new();
        HealthRecoverySettings settings = new();
        f.Provider.Data[46] = (int)UnitClass.Hunter * 100;
        f.Provider.Data[10] = f.Provider.Data[38] = 99;
        f.Provider.Data[11] = f.Provider.Data[39] = 80; // 81%
        var goal = new WaitForHealthGoal(f.Player, null!, f.Wait, f.Bits, settings);
        Assert(!goal.CanRun(), "A hunter and pet above 80% can continue");
        f.Provider.Data[39] = 79;
        Assert(goal.CanRun(), "A pet at 80% keeps the hunter waiting");
        f.Provider.Data[39] = 80;
        f.Provider.Data[11] = 79;
        Assert(goal.CanRun(), "A hunter at 80% waits when a pet is present");
        f.Provider.Data[8] &= ~(1 << 6);
        f.Bits.Update(f.Provider);
        Assert(goal.CanRun(), "Player recovery applies without a pet");
        f.Provider.Data[8] |= 1 << 6;
        f.Bits.Update(f.Provider);
        f.Provider.Data[11] = 80;
        f.Provider.Data[38] = 0;
        Assert(!goal.CanRun(), "Unknown pet health does not block the hunter");
        f.Provider.Data[11] = 78;
        Assert(goal.CanRun(), "Unknown pet health does not bypass player recovery");
        f.Provider.Data[11] = 80;
        settings.Save(true, 80, false, 80);
        f.Provider.Data[38] = 99;
        f.Provider.Data[39] = 30;
        Assert(!goal.CanRun(), "Pet recovery can be disabled");
        settings.Save(false, 80, true, 80);
        f.Provider.Data[11] = 30;
        f.Provider.Data[39] = 80;
        Assert(!goal.CanRun(), "Player recovery can be disabled independently");
        settings.Save(true, 60, true, 50);
        var parser = new ExpressionParser(
            new() { ["PetHealth%"] = f.Player.PetHealthPercent, ["PetRecoveryThreshold%"] = () => settings.Current.PetPercent },
            FrozenDictionary<string, Func<bool>>.Empty,
            FrozenDictionary<string, Func<ReadOnlySpan<char>, Requirement>>.Empty,
            NullLogger.Instance, new HashSet<string> { "PetHealth%" });
        Requirement heal = parser.Parse("PetHealth% <= PetRecoveryThreshold%");
        f.Provider.Data[11] = 60;
        f.Provider.Data[39] = 50;
        Assert(!goal.CanRun(), "Independent thresholds apply above their configured values");
        f.Provider.Data[39] = 49;
        Assert(goal.CanRun(), "The configured pet threshold blocks at its boundary");
        Assert(heal.HasRequirement(), "Pet healing uses the configured threshold");
        f.Provider.Data[39] = 50;
        Assert(!heal.HasRequirement(), "Pet healing stops above the configured threshold");
        f.Provider.Data[11] = 59;
        Assert(goal.CanRun(), "The configured player threshold blocks at its boundary");
        f.Provider.Data[11] = 60;
        f.Provider.Data[39] = 30;
        f.Provider.Data[46] = (int)UnitClass.Warlock * 100;
        Assert(!goal.CanRun(), "Pet recovery is restricted to hunters");
    }

    private static void HealthRecoverySettingsPersistence()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"health-recovery-{Guid.NewGuid():N}.json");
        try
        {
            HealthRecoverySettings settings = new(path);
            settings.Save(false, 45, true, 72);
            Assert(new HealthRecoverySettings(path).Current == settings.Current,
                "Recovery settings persist both switches and thresholds");
            AssertThrows<ArgumentOutOfRangeException>(() => settings.Save(true, 100, true, 72),
                "Recovery thresholds reject unreachable 100%");
        }
        finally { System.IO.File.Delete(path); }
    }

    private static void TargetLevelFiltering()
    {
        using Test_CombatRecovery.Fixture f = new();
        f.Provider.Data[5] = 12;
        f.Player.Level.Update(f.Provider);
        TestBlacklistSource mob = new() { UnitLevel = 30 };
        var blacklist = new Blacklist<TestBlacklistSource>(NullLogger<Blacklist<TestBlacklistSource>>.Instance,
            mob, f.Player, f.CombatLog, f.Config);
        Assert(!blacklist.Is(), "Target level differences are ignored by default");
        mob.UnitLevel = 1;
        Assert(!blacklist.Is(), "Low-level targets are also allowed by default");
        f.Config.CheckTargetLevels = true;
        blacklist = new Blacklist<TestBlacklistSource>(NullLogger<Blacklist<TestBlacklistSource>>.Instance,
            mob, f.Player, f.CombatLog, f.Config);
        Assert(blacklist.Is(), "Level filtering can be re-enabled for low-level targets");
        mob.UnitLevel = 30;
        Assert(blacklist.Is(), "Level filtering can be re-enabled for high-level targets");
        f.Config.CheckTargetLevels = false;
        f.Config.CheckTargetGivesExp = true;
        mob.Trivial = true;
        blacklist = new Blacklist<TestBlacklistSource>(NullLogger<Blacklist<TestBlacklistSource>>.Instance,
            mob, f.Player, f.CombatLog, f.Config);
        Assert(blacklist.Is(), "Experience filtering still applies independently of level filtering");
    }

    private sealed class TestBlacklistSource : IBlacklistSource
    {
        public int UnitGuid => 987;
        public int UnitId => 123;
        public string UnitName => "Test mob";
        public int UnitLevel { get; set; }
        public UnitClassification UnitClassification => UnitClassification.Normal;
        public bool Trivial { get; set; }
        public bool Exists() => true;
        public bool UnitTarget_PlayerOrPet() => false;
        public bool Unit_Player() => false;
        public bool Unit_PlayerControlled() => false;
        public bool Unit_Dead() => false;
        public bool Unit_Tagged() => false;
        public bool Unit_Hostile() => true;
        public bool Unit_Trivial() => Trivial;
    }

    private static void StandalonePathSelection()
    {
        ClassConfiguration config = new()
        {
            PathFilename = "legacy.json",
            OverridePathFilename = "old-override.json",
            PathsFilenames = ["human-group.json", "undead-group.json"],
            Paths = [new PathSettings { Requirements = ["Race:Human"] }]
        };
        config.UseStandalonePath("Undead/manual.json");
        Assert(config.PathFilename == "Undead/manual.json" && config.OverridePathFilename == string.Empty &&
            config.Paths.Length == 0 && config.PathsFilenames.Length == 0,
            "A standalone path replaces grouped routes and their race requirements");
        AssertThrows<ArgumentException>(() => config.UseStandalonePath(" "), "Blank standalone paths are rejected");
    }

    private static void UnknownRangeIsNotClose()
    {
        using Test_CombatRecovery.Fixture f = new();
        f.Provider.Data[49] = 0;
        Assert(!f.Player.MinRangeZero() && !f.Player.InCloseMeleeRange(),
            "Missing range bounds do not imply the target is close");
        f.Provider.Data[49] = 2000;
        Assert(f.Player.MinRangeZero() && f.Player.InCloseMeleeRange(),
            "A known 0-2 range remains close");
        f.Provider.Data[49] = 5000;
        Assert(f.Player.MinRangeZero() && !f.Player.InCloseMeleeRange() && f.Player.IsInMeleeRange(),
            "A known 0-5 range remains melee but not close melee");
    }

    private static void HunterRangeAndSlotReadings()
    {
        using Test_CombatRecovery.Fixture f = new();
        f.Provider.Data[46] = (int)UnitClass.Hunter * 100 + (int)ClientVersion.Forever;
        f.Provider.Data[49] = 30008;
        Assert(f.Player.WithInCombatRange() && f.Player.WithInPullRange(),
            "A known Forever Hunter range band allows ranged combat without spell-range flags");
        f.Provider.Data[49] = 8005;
        Assert(f.Player.WithInCombatRange(), "An in-combat Hunter keeps control while closing the 5–8 yard gap");
        f.Provider.Data[8] &= ~(1 << 14);
        f.Bits.Update(f.Provider);
        Assert(!f.Player.WithInCombatRange(), "An out-of-combat Hunter still approaches the 5–8 yard gap");
        f.Provider.Data[49] = 0;
        Assert(!f.Player.WithInCombatRange(), "The Hunter range fallback rejects unknown distance");

        KeyAction raptor = new() { Name = "Raptor Strike", Key = "4" };
        raptor.Init(NullLogger.Instance, false, f.Player, new RecordInt(0));
        ActionBarBits<ICurrentAction> current = new(25);
        ActionBarCooldownReader cooldown = new();
        ActionBarCostReader cost = new(NullLogger<ActionBarCostReader>.Instance);
        ActionBarCastTimeReader castTime = new();
        f.Provider.Data[25] = 1 << 3;
        f.Provider.Data[35] = 410002;
        f.Provider.Data[36] = 30;
        f.Provider.Data[37] = 400060;
        f.Provider.Data[112] = 450200;
        current.Update(f.Provider);
        cooldown.Update(f.Provider);
        cost.Update(f.Provider);
        castTime.Update(f.Provider);
        Assert(current.Is(raptor) && cooldown.Get(raptor) > 0 && cost.Get(raptor).Cost == 30 &&
            castTime.HasCastBar(raptor) && castTime.IsItem(raptor),
            "An ordinary action uses the current, cost, cooldown and cast-type readings from its slot");
        raptor.UseActionBarReadings = false;
        Assert(raptor.ConsoleKey == ConsoleKey.D4 && !current.Is(raptor) &&
            cooldown.Get(raptor) == 0 && cost.Get(raptor).Cost == 0 &&
            !castTime.HasCastBar(raptor) && !castTime.IsItem(raptor),
            "An explicitly configured key can ignore unrelated slot readings without changing the binding");
    }

    private static void PauseWaitingTick()
    {
        using Test_CombatRecovery.Fixture f = new();
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        using ManualResetEventSlim sessionGate = new(true), wake = new(false), entered = new(false), frame = new(false);
        using CancellationTokenSource control = new(), stopping = new();
        object sync = new();
        GoapAgent agent = (GoapAgent)RuntimeHelpers.GetUninitializedObject(typeof(GoapAgent));
        Set(agent, "controlSync", sync);
        Set(agent, "controlInterrupt", control);
        Set(agent, "retiredControlInterrupts", new List<CancellationTokenSource>());
        Set(agent, "active", true);
        Set(agent, "sessionPauseEvent", sessionGate);
        Set(agent, "controlWakeEvent", wake);
        Set(agent, "logger", NullLogger<GoapAgent>.Instance);
        Set(agent, "input", f.Input);
        Set(agent, "stopMoving", new StopMoving(f.ProcessInput, f.Player, session, f.Bits));
        Wait wait = new(frame, stopping);
        Task worker = Task.Run(() =>
        {
            try
            {
                lock (sync)
                {
                    using var scope = Wait.WithCancellation(session.Token, control.Token);
                    entered.Set();
                    wait.While(() => true);
                }
            }
            catch (OperationCanceledException) { }
        });
        Assert(entered.Wait(1000), "Simulated GOAP tick entered its control lock");
        Stopwatch clock = Stopwatch.StartNew();
        agent.Pause();
        Assert(worker.Wait(500) && agent.Paused && clock.ElapsedMilliseconds < 500 && !sessionGate.IsSet,
            "Pause interrupts a blocked tick before acquiring controlSync and resets the session gate");
        agent.Resume();
        Assert(!agent.Paused && sessionGate.IsSet &&
            !((CancellationTokenSource)Get(agent, "controlInterrupt")).IsCancellationRequested,
            "Resume supplies a fresh control token after cancellation");
        ((CancellationTokenSource)Get(agent, "controlInterrupt")).Dispose();
    }

    private static void WaitDeadlines()
    {
        using ManualResetEventSlim frame = new(false);
        using CancellationTokenSource stopping = new();
        Wait wait = new(frame, stopping);
        Stopwatch clock = Stopwatch.StartNew();
        Assert(wait.Until(40, () => false) < 0 && clock.ElapsedMilliseconds < 500,
            "A timed wait expires without addon frames");
        clock.Restart();
        Assert(wait.AfterEquals(40, 4, () => 1) < 0 && clock.ElapsedMilliseconds < 500,
            "Stability waits respect their total deadline");
        Assert(wait.Till(0, () => false), "Zero-duration Till reports timeout");

        using CancellationTokenSource operation = new();
        operation.CancelAfter(40);
        clock.Restart();
        Assert(wait.Until(5000, operation.Token) >= 0 && clock.ElapsedMilliseconds < 500,
            "Operation cancellation wakes a wait without frames");

        using CancellationTokenSource session = new();
        session.CancelAfter(40);
        using (Wait.WithCancellation(session.Token))
            AssertThrows<OperationCanceledException>(wait.Update,
                "Session cancellation interrupts no-argument frame wait");

        using CancellationTokenSource control = new();
        control.CancelAfter(40);
        using (Wait.WithCancellation(default, control.Token))
            AssertThrows<OperationCanceledException>(() => wait.While(() => true),
                "Pause/stop cancellation interrupts a condition wait with no frames");

        using CancellationTokenSource deadline = new();
        deadline.CancelAfter(40);
        using (Wait.WithCancellation(default))
        using (Wait.WithDeadline(deadline.Token))
            AssertThrows<OperationCanceledException>(() => wait.While(() => true),
                "A nested operation deadline interrupts frame waits");
        using (Wait.WithDeadline(default))
        using (Wait.WithCancellation(default, control.Token))
            AssertThrows<OperationCanceledException>(wait.Update,
                "An operation deadline does not hide pause cancellation");

        AssertThrows<AddonFrameTimeoutException>(() => wait.Until(5000, () => false),
            "Long waits report a missing feed instead of consuming stale frames");
        stopping.Cancel();
        AssertThrows<OperationCanceledException>(wait.Update,
            "Application cancellation interrupts frame waits");
    }

    private static void RecoveryKeepsSearching()
    {
        using Test_CombatRecovery.Fixture f = new();
        f.CombatLog.DamageTaken.Add(987);
        FindThreatGoal recovery = new(f.Finder, f.Config, f.CombatLog);
        for (int i = 0; i < 4; i++) f.Finder.FindPossibleThreats([]);
        BitVector32 state = new((1 << (int)GoapKey.incombat) | (1 << (int)GoapKey.damagetaken));
        Assert(GoapPlanner.Plan([recovery], state, GoapPlanner.EmptyGoalState).Pop() == recovery &&
            f.Backend.Pressed.Count(k => k == ConsoleKey.Tab) == 4 &&
            f.Backend.Pressed.Count(k => k == f.Config.TurnLeftKey) == 4,
            "Repeated failed searches keep recovery runnable and turn even without a route");
    }

    private static void CombatTimeout()
    {
        using Test_CombatRecovery.Fixture f = new();
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        f.SetTarget(987, true, true);
        StopMoving stop = new(f.ProcessInput, f.Player, session, f.Bits);
        CombatGoal goal = new(NullLogger<CombatGoal>.Instance, f.Input, f.Wait, f.Player,
            stop, f.Bits, f.Config, f.Config, null, f.CombatLog, new NoMount(), null, f.Finder);
        goal.OnEnter();
        Age(goal, "combatStartedAt", 181);
        Assert(Invoke<bool>(goal, "HandleCombatTimeout"), "Stalled combat initiates recovery");
        int clears = f.Backend.Pressed.Count;
        Age(goal, "lastTimeoutAttempt", 2);
        Assert(Invoke<bool>(goal, "HandleCombatTimeout") && f.Backend.Pressed.Count > clears,
            "Failed target clearing is retried rather than permanently latched");
        Age(goal, "lastTimeoutAttempt", 2);
        Invoke<bool>(goal, "HandleCombatTimeout");
        Age(goal, "lastTimeoutAttempt", 2);
        AssertThrows<InvalidOperationException>(() => Invoke<bool>(goal, "HandleCombatTimeout"),
            "Repeated failed combat recovery ends explicitly");
        f.SetTarget(988, true, true);
        Assert(!Invoke<bool>(goal, "HandleCombatTimeout"), "A new target resets combat timeout without goal re-entry");
        f.Provider.Data[18] = 100;
        f.Provider.Data[19] = 100;
        goal.OnEnter();
        Age(goal, "combatStartedAt", 181);
        f.Provider.Data[19] = 80;
        Assert(!Invoke<bool>(goal, "HandleCombatTimeout"), "Real target health progress resets the inactivity timeout");
        goal.OnGoapEvent(new PauseEvent());
        Age(goal, "pausedAt", 200);
        Age(goal, "combatStartedAt", 201);
        goal.OnGoapEvent(new ResumeEvent());
        Assert(!Invoke<bool>(goal, "HandleCombatTimeout"), "Paused time is excluded from combat inactivity");
        int corpseEvents = 0;
        goal.GoapEvent += _ => corpseEvents++;
        ((IGoapEventListener)goal).OnGoapEvent(new GoapStateEvent(GoapKey.producedcorpse, true));
        Assert(corpseEvents == 0, "Session event subscription does not publish duplicate corpses");
    }

    private static void OtherPlayerKill()
    {
        using Test_CombatRecovery.Fixture f = new();
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        f.Config.AutoPetAttack = false;
        f.SetTarget(987, true, true);
        f.Provider.Data[18] = 100;
        f.Provider.Data[19] = 100;
        f.Bits.Update(f.Provider);
        StopMoving stop = new(f.ProcessInput, f.Player, session, f.Bits);
        CombatGoal combat = new(NullLogger<CombatGoal>.Instance, f.Input, f.Wait, f.Player,
            stop, f.Bits, f.Config, f.Config, null, f.CombatLog, new NoMount(), null, f.Finder);
        combat.OnEnter();
        f.CombatLog.DamageDone.Add(987);
        f.CombatLog.DamageTaken.UnionWith([987, 999]);
        f.CombatLog.ToPull.Add(987);
        f.CombatLog.EnemySummons.Add(987);
        int killCredit = 0;
        f.CombatLog.KillCredit += () => killCredit++;

        // Another player kills the target. UNIT_HEALTH ran before UnitIsDead
        // became true, and the credited-death queue never publishes this GUID.
        f.Provider.Data[19] = 0;
        f.Bits.Update(f.Provider);
        Assert(f.Bits.Target_Dead() && !f.Bits.Target_Alive() && !f.Bits.Target_NotDead(),
            "Zero health with a known maximum detects target death despite a stale alive bit");
        f.CombatLog.Update(f.Provider);
        Assert(!f.CombatLog.DamageDone.Contains(987) && !f.CombatLog.DamageTaken.Contains(987) &&
            !f.CombatLog.ToPull.Contains(987) && !f.CombatLog.EnemySummons.Contains(987) &&
            f.CombatLog.DamageTaken.Contains(999),
            "Uncredited target death removes only that target's combat history");
        Assert(killCredit == 0 && f.CombatLog.DeadGuid.Value == 0,
            "Observed death does not invent kill credit or a loot corpse");
        Assert(f.CombatLog.RecentlyDead.Contains(987),
            "An uncredited dead target cannot be reacquired through stale pet targeting");

        GoapAgent agent = (GoapAgent)RuntimeHelpers.GetUninitializedObject(typeof(GoapAgent));
        Set(agent, "bits", f.Bits);
        Set(agent, "playerReader", f.Player);
        Set(agent, "combatLog", f.CombatLog);
        Set(agent, "mountHandler", new NoMount());
        Set(agent, "<State>k__BackingField", new GoapAgentState());
        Set(agent, "pendingCorpses", Activator.CreateInstance(typeof(GoapAgent)
            .GetField("pendingCorpses", BindingFlags.Instance | BindingFlags.NonPublic).FieldType));
        Invoke<object>(agent, "UpdateWorldState");
        FindThreatGoal recovery = new(f.Finder, f.Config, f.CombatLog);
        Assert(!agent.WorldState[1 << (int)GoapKey.targetisalive] &&
            GoapPlanner.Plan([combat, recovery], agent.WorldState, GoapPlanner.EmptyGoalState).Pop() == recovery,
            "Production world-state planning leaves Combat for threat recovery without a kill event");

        f.Config.StopAttack.ConsoleKey = ConsoleKey.F5;
        f.Provider.Data[8] |= 1 << 20;
        f.Bits.Update(f.Provider);
        f.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.Delete) f.SetTarget(0, false, false);
            if (key == ConsoleKey.Tab)
            {
                f.Provider.Data[19] = 100;
                f.SetTarget(999, true, true);
            }
        };
        combat.Update();
        Assert(f.Backend.Pressed.Contains(ConsoleKey.F5) &&
            f.Player.TargetGuid == 999,
            "An in-flight Combat tick stops attack and reacquires the remaining attacker");

        // Unknown health (e.g. just acquiring a target) is not evidence of death.
        f.Reset();
        f.SetTarget(1000, true, true);
        f.Bits.Update(f.Provider);
        Assert(f.Bits.Target_Alive(), "Unknown maximum health does not falsely declare a new target dead");
        f.Provider.Data[18] = 100;
        f.Provider.Data[19] = 1;
        f.Bits.Update(f.Provider);
        Assert(f.Bits.Target_Alive(), "A living target at one health remains alive");

        // The same cleanup must not suppress a real credited kill arriving later.
        f.Provider.Data[19] = 0;
        f.Provider.Data[66] = 1000;
        f.Bits.Update(f.Provider);
        f.CombatLog.Update(f.Provider);
        f.CombatLog.Update(f.Provider);
        Assert(killCredit == 1, "A credited death still publishes exactly one kill after observed-death cleanup");

        f.Reset();
        f.SetTarget(1001, true, true);
        f.Provider.Data[18] = 100;
        f.Provider.Data[19] = 100;
        f.Provider.Data[PlayerReader.PetTargetGuidCell] = 1001;
        f.Provider.Data[8] &= ~(1 << 14);
        f.CombatLog.DamageDone.Add(1001);
        f.Bits.Update(f.Provider);
        f.CombatLog.LastDamageDoneTime.UpdateTime();
        f.CombatLog.Update(f.Provider);
        Assert(f.CombatLog.PetEngaged, "Pet-only fight is engaged before the external kill");
        f.Provider.Data[19] = 0;
        f.Bits.Update(f.Provider);
        f.CombatLog.Update(f.Provider);
        Assert(!f.CombatLog.PlayerOrPetCombat(),
            "A pet-only fight ends when another player kills its target without kill credit");
        TargetPetTargetGoal petAssist = new(f.Input, f.Player, f.Bits, f.CombatLog, f.Wait);
        Assert(!petAssist.CanRun(), "Combat exit retains enough death history to reject the pet's stale corpse target");
        Invoke<object>(agent, "UpdateWorldState");
        WaitGoal idle = new(NullLogger<WaitGoal>.Instance, f.Wait);
        Assert(GoapPlanner.Plan([combat, recovery, idle], agent.WorldState, GoapPlanner.EmptyGoalState).Pop() == idle,
            "No remaining combat selects a non-combat goal even without a kill event");

        f.Reset();
        f.SetTarget(1002, true, true);
        f.Provider.Data[8] |= 1 << 1;
        f.Bits.Update(f.Provider);
        f.Backend.OnPress = key => { if (key == ConsoleKey.Delete) f.SetTarget(0, false, false); };
        combat.Update();
        Assert(f.Bits.Target_Dead() && f.Player.TargetGuid == 1002 && killCredit == 1,
            "A dead target is retained for looting without inventing kill credit");
    }

    private static void ApproachCombatTransition()
    {
        using Test_CombatRecovery.Fixture f = new();
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        f.SetTarget(987, true, true);
        f.Provider.Data[46] = (int)UnitClass.Rogue * 100;
        f.Provider.Data[49] = 20010;
        f.Config.Approach.ConsoleKey = ConsoleKey.F3;
        f.Config.Approach.Cooldown = 0;
        StopMoving stop = new(f.ProcessInput, f.Player, session, f.Bits);
        ApproachExecutor executor = new(f.Input, f.Wait, f.Bits, f.Player, new(f.Input, f.Player));
        ApproachTargetGoal goal = new(NullLogger<ApproachTargetGoal>.Instance,
            f.Input, f.Wait, f.Player, f.Bits, stop, null, new NoBlacklist(), new NoMount(),
            f.CombatLog, executor, selectedTargetOnly: true);
        goal.OnEnter();
        goal.Update();
        Assert(f.Backend.Pressed.Contains(ConsoleKey.F3) && !f.Backend.Pressed.Contains(ConsoleKey.Delete) &&
            !f.Backend.Pressed.Contains(ConsoleKey.Tab),
            "An attacker without the target combat flag remains selected while approaching");
        f.Provider.Data[8] |= 1 << 1;
        f.Bits.Update(f.Provider);
        f.Backend.Pressed.Clear();
        goal.Update();
        Assert(f.Backend.Pressed.Count == 0, "Approach leaves a dead target available for loot");
        f.SetTarget(987, true, true);
        Age(goal, "approachStart", 16);
        goal.Update();
        Assert(f.Backend.Pressed.Contains(ConsoleKey.Delete), "Combat approach also enforces a chase deadline");
        Age(goal, "lastTimeoutAttempt", 2);
        goal.Update();
        Age(goal, "lastTimeoutAttempt", 2);
        goal.Update();
        Age(goal, "lastTimeoutAttempt", 2);
        AssertThrows<TargetClearFailedException>(goal.Update,
            "Failed approach target clearing requests a recoverable pause");
        f.SetTarget(0, false, false);
        goal.Update();
        goal.OnGoapEvent(new ResumeEvent());
        Assert((int)Get(goal, "timeoutAttempts") == 0,
            "A resumed approach resets its target-clear retry count");
    }

    private static void ApproachRequiresSustainedInactivity()
    {
        using Test_CombatRecovery.Fixture f = new();
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        f.SetTarget(987, true, false);
        f.Provider.Data[8] &= ~(1 << 14);
        f.Provider.Data[46] = (int)UnitClass.Rogue * 100;
        f.Provider.Data[49] = 20010;
        f.Bits.Update(f.Provider);
        f.Config.Approach.ConsoleKey = ConsoleKey.F3;
        f.Config.Approach.Cooldown = 0;
        StopMoving stop = new(f.ProcessInput, f.Player, session, f.Bits);
        ApproachExecutor executor = new(f.Input, f.Wait, f.Bits, f.Player, new(f.Input, f.Player));
        ApproachTargetGoal goal = new(NullLogger<ApproachTargetGoal>.Instance,
            f.Input, f.Wait, f.Player, f.Bits, stop, null, new NoBlacklist(), new NoMount(),
            f.CombatLog, executor, selectedTargetOnly: true);
        goal.OnEnter();
        goal.Update();
        Assert(f.Backend.Pressed.Contains(ConsoleKey.F3) && !f.Backend.Pressed.Contains(ConsoleKey.Delete),
            "A newly pressed approach is not immediately treated as stuck");
        Age(goal, "stationarySince", 3);
        f.Provider.Data[9] |= 1 << 22;
        f.Bits.Update(f.Provider);
        goal.Update();
        Assert(!f.Backend.Pressed.Contains(ConsoleKey.Delete), "Movement resets the inactivity timer");
        f.Provider.Data[9] &= ~(1 << 22);
        f.Bits.Update(f.Provider);
        goal.Update();
        Assert(!f.Backend.Pressed.Contains(ConsoleKey.Delete), "A brief stop does not clear the target");
        Age(goal, "stationarySince", 3);
        goal.Update();
        Assert(f.Backend.Pressed.Contains(ConsoleKey.Delete), "Sustained inactivity still clears a stuck target");
    }

    private static void ApproachRecoveryDeadline()
    {
        using Test_CombatRecovery.Fixture f = new();
        f.SetTarget(987, true, true);
        f.Provider.Data[8] &= ~(1 << 14);
        f.Provider.Data[46] = (int)UnitClass.Rogue * 100;
        f.Provider.Data[49] = 5000;
        f.Provider.Data[100] = 3;
        f.Bits.Update(f.Provider);
        ApproachExecutor executor = new(f.Input, f.Wait, f.Bits, f.Player, new(f.Input, f.Player));
        ApproachRecoveryGoal goal = new(NullLogger<ApproachRecoveryGoal>.Instance,
            f.Player, f.Bits, f.CombatLog, executor, f.Input);
        goal.CanRun();
        Age(goal, "stalledSince", 11);
        f.Backend.OnPress = key => { if (key == ConsoleKey.Delete) f.SetTarget(0, false, false); };
        goal.Update();
        Assert(!f.Bits.Target() && f.Backend.Pressed.Contains(ConsoleKey.Delete),
            "Blocked approach input still reaches the recovery deadline and clears target");
        Assert(!goal.CanRun(), "Recovery exits after target clear succeeds");
        f.Backend.OnPress = _ => { };
        f.SetTarget(988, true, true);
        f.Provider.Data[8] &= ~(1 << 14);
        f.Bits.Update(f.Provider);
        goal.CanRun();
        Age(goal, "stalledSince", 11);
        goal.Update();
        Age(goal, "lastClearAt", 2);
        goal.Update();
        Age(goal, "lastClearAt", 2);
        goal.Update();
        Age(goal, "lastClearAt", 2);
        AssertThrows<TargetClearFailedException>(goal.Update,
            "Failed approach-recovery clearing requests a recoverable pause");
        goal.OnGoapEvent(new ResumeEvent());
        Assert((int)Get(goal, "clearAttempts") == 0,
            "Resuming approach recovery resets its target-clear retry count");
    }

    private static void TargetClearAutoResume()
    {
        using Test_CombatRecovery.Fixture f = new();
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        using ManualResetEventSlim wake = new(false);
        using ManualResetEventSlim gate = new(false);
        using CancellationTokenSource control = new();
        GoapAgent agent = (GoapAgent)RuntimeHelpers.GetUninitializedObject(typeof(GoapAgent));
        Set(agent, "bits", f.Bits);
        Set(agent, "cts", session);
        Set(agent, "logger", NullLogger<GoapAgent>.Instance);
        Set(agent, "controlSync", new object());
        Set(agent, "controlWakeEvent", wake);
        Set(agent, "sessionPauseEvent", gate);
        Set(agent, "controlInterrupt", control);
        Set(agent, "active", true);
        Set(agent, "paused", true);
        f.SetTarget(987, true, false);

        Task waiting = Task.Run(() => Invoke<object>(agent, "WaitForTargetClear", 0L));
        Assert(!waiting.Wait(100), "Target-clear recovery stays paused while a target is still reported");
        f.SetTarget(0, false, false);
        Assert(waiting.Wait(2000) && !agent.Paused && gate.IsSet,
            "Target-clear recovery resumes automatically when the target disappears");

        Set(agent, "paused", true);
        Set(agent, "pauseRequestGeneration", 1L);
        Invoke<object>(agent, "WaitForTargetClear", 0L);
        Assert(agent.Paused, "A later explicit pause prevents target-clear auto-resume");
    }

    private static void RouteRecovery()
    {
        using Test_CombatRecovery.Fixture f = new();
        f.Provider.Data[8] = 0;
        f.Bits.Update(f.Provider);
        PathSettings path = new();
        path.Init(new RecordInt(0), f.Player, 0);
        Set(path, "canRun", true);
        // Only use methods that do not drive the pathfinder; uninitialized
        // Navigation lets an unexpected movement call fail this regression.
        Navigation navigation = (Navigation)RuntimeHelpers.GetUninitializedObject(typeof(Navigation));
        FollowRouteGoal goal = new(20, path, NullLogger<FollowRouteGoal>.Instance,
            f.Input, f.Wait, f.Player, f.Bits, f.Config, navigation, f.Finder, new NoMount(),
            null, new NoBlacklist(), null, null, pathOnly: true);
        f.SetTarget(123, false, false);
        f.Provider.Data[8] &= ~(1 << 14);
        f.Bits.Update(f.Provider);
        ((CancellationTokenSource)Get(goal, "sideActivityCts")).Cancel();
        Set(goal, "targetHandoffStartedAt", Environment.TickCount64 - 1000);
        f.Backend.OnPress = key => { if (key == ConsoleKey.Delete) f.SetTarget(0, false, false); };
        goal.Update();
        Assert(!((CancellationTokenSource)Get(goal, "sideActivityCts")).IsCancellationRequested &&
            f.Backend.Pressed.Contains(ConsoleKey.Delete), "An unhandled live target cannot leave route navigation cancelled");
        Set(navigation, "routeBlocked", true);
        AssertThrows<NavigationBlockedException>(navigation.Update,
            "Blocked navigation reports the recoverable exception handled by the session pause loop");
        Set(goal, "consecutivePathFailures", 2);
        AssertThrows<NavigationBlockedException>(() => Invoke<object>(goal, "Navigation_OnNoPathFound"),
            "Repeated unreachable route anchors request a recoverable session pause");
        Set(navigation, "pathfinderFailure", new Exception("Injected pathfinder failure"));
        AssertThrows<InvalidOperationException>(navigation.Update, "Pathfinder worker failures reach the goal driver");

        // Exercise the actual navigation stacks and the route event callback.
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        StopMoving stop = new(f.ProcessInput, f.Player, session, f.Bits);
        using TrainingRecorder recorder = new(new TrainingCollectionSettings());
        StuckDetector stuck = new(NullLogger<StuckDetector>.Instance, f.Input,
            f.Bits, f.Player, null, stop, recorder);
        Navigation real = new(NullLogger<Navigation>.Instance, session, null,
            f.Input, f.Player, f.Bits, stop, stuck, new EmptyPather(), new NoMount(),
            f.Config, null, Options.Create(new SplineFollowerOptions()), recorder);
        try
        {
            PathSettings realPath = new() { Path = [new(200, 200, 1), new(300, 300, 1)] };
            realPath.Init(new RecordInt(0), f.Player, 0);
            FollowRouteGoal realGoal = new(20, realPath, NullLogger<FollowRouteGoal>.Instance,
                f.Input, f.Wait, f.Player, f.Bits, f.Config, real, f.Finder, new NoMount(),
                null, new AlwaysBlacklist(), null, null, pathOnly: true);
            f.Input.StartForward(true);
            // This path-only fixture has no target finder; cleanup reaches it
            // after stopping navigation and therefore throws as expected.
            AssertThrows<NullReferenceException>(realGoal.OnExit,
                "Route cleanup reaches the omitted target finder after stopping navigation");
            Assert(!f.Input.IsKeyDown(f.Config.ForwardKey),
                "Leaving a route releases forward even when the target is blacklisted");
            real.SetWayPoints(realPath.Path);
            Set(real, "failedAttempt", 2);
            real.Stop();
            real.Resume(resetPathFailures: false);
            Assert((int)Get(real, "failedAttempt") == 2, "Interleaved goals preserve consecutive failures for the same route");
            real.Resume();
            Assert((int)Get(real, "failedAttempt") == 0, "Explicit navigation resume starts a new retry sequence");
            Set(real, "routeBlocked", true);
            Invoke<object>(realGoal, "Navigation_OnNoPathFound");
            Assert(!(bool)Get(real, "routeBlocked") && real.HasWaypoint() && real.TotalRoute.Length == 1,
                "Route failure skips the blocked anchor and clears the real Navigation latch");
            realPath.Path = [];
            realGoal.OnEnter();
            Assert(!real.HasWaypoint(), "Empty generated routes do not index path[0] during entry");
        }
        finally
        {
            session.Cancel();
            real.Dispose();
            Assert(((Thread)Get(real, "pathfinderThread")).Join(1000), "Offline pathfinder worker exits cleanly");
        }
    }

    private static void SoftTargetRecovery()
    {
        using Test_CombatRecovery.Fixture f = new();
        f.Provider.Data[8] |= 1 << 20;
        f.Provider.Data[100] = 3;
        f.CombatLog.DamageTaken.Add(987);
        f.Bits.Update(f.Provider);
        f.Config.StrafeLeft.ConsoleKey = ConsoleKey.F4;
        Stopwatch clock = Stopwatch.StartNew();
        f.Finder.UnstuckDeadSoftTargetLock();
        Assert(clock.ElapsedMilliseconds < 4000 && f.Backend.Pressed.Contains(ConsoleKey.F4) &&
            !f.Input.IsKeyDown(f.Config.TurnLeftKey) && !f.Input.IsKeyDown(f.Config.TurnRightKey),
            "A stationary dead soft target times out, strafes, and releases turn keys");
        f.Backend.Pressed.Clear();
        clock.Restart();
        using (Timer rotation = new(_ =>
        {
            float bearing = (float)(clock.Elapsed.TotalMilliseconds / 100) % MathF.Tau;
            f.Provider.Data[3] = (int)(bearing * 100000);
        }, null, 0, 10))
        {
            f.Finder.UnstuckDeadSoftTargetLock();
            Assert(clock.ElapsedMilliseconds < 1500 && f.Backend.Pressed.Contains(ConsoleKey.F4),
                "Rotation across the zero-angle boundary accumulates a whole turn before the time limit");
        }
        f.StopFrames();
        AssertThrows<AddonFrameTimeoutException>(f.Finder.UnstuckDeadSoftTargetLock,
            "Dead-soft-target recovery propagates missing frames");
        Assert(!f.Input.IsKeyDown(f.Config.TurnLeftKey) && !f.Input.IsKeyDown(f.Config.TurnRightKey),
            "Turn keys are also released on frame failure");
    }

    private static void InstantCastFeedback()
    {
        using Test_CombatRecovery.Fixture f = new();
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        StopMoving stop = new(f.ProcessInput, f.Player, session, f.Bits);
        CastEventReader events = new();
        CastingHandler casting = new(NullLogger<CastingHandler>.Instance, f.Input, f.Config, f.Bits,
            new ActionBarBits<IUsableAction>(), new ActionBarBits<ICurrentAction>(), new ActionBarCastTimeReader(),
            events, f.Wait, null, f.Player, null, f.CombatLog, stop, null, null, null);
        KeyAction key = new() { Name = "Aspect of the Monkey", ConsoleKey = ConsoleKey.D6, SpellId = 13163 };
        f.Provider.Data[96] = 4000030;
        f.Provider.Data[8] = 0;
        f.Bits.Update(f.Provider);
        f.Backend.OnPress = _ =>
        {
            f.Provider.Data[113] = 253 * 65536 + key.SpellId;
            f.Provider.Data[114] = 1;
            events.Update(f.Provider);
        };
        Assert(Invoke<CastResult>(casting, "CastInstant", key, CancellationToken.None) == CastResult.Success,
            "A fresh successful event confirms the instant cast even when the action slot and global event miss it");

        f.Provider.Data[62] = (int)UI_ERROR.CAST_SUCCESS;
        f.Player.CastEvent.Update(f.Provider);
        f.Backend.OnPress = _ => { };
        Set(key, "globalTime", new RecordInt(0));
        Set(key, "canRun", true);
        AdhocGoal goal = new(key, NullLogger<AdhocGoal>.Instance, f.Input, f.Wait, f.Player, stop, casting,
            new NoMount(), f.Bits, f.CombatLog);
        int presses = f.Backend.Pressed.Count;
        goal.Update();
        Assert(f.Backend.Pressed.Count == presses + 1 && !goal.CanRun(),
            "Stale cast success is rejected and an unconfirmed ad hoc action yields to other goals");
        Age(goal, "lastFailedCast", 4);
        Age(key, "retryAfterTimestamp", 1);
        Assert(goal.CanRun(), "A failed ad hoc action becomes runnable again after its retry delay");
    }

    private static void RestrictedCastFeedback()
    {
        using Test_CombatRecovery.Fixture f = new();
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        using BagReader bag = new(null, new EquipmentReader(null));
        StopMoving stop = new(f.ProcessInput, f.Player, session, f.Bits);
        ActionBarCastTimeReader castTimes = new();
        CastingHandler casting = new(NullLogger<CastingHandler>.Instance, f.Input, f.Config, f.Bits,
            new ActionBarBits<IUsableAction>(), new ActionBarBits<ICurrentAction>(), castTimes,
            new CastEventReader(), f.Wait, null, f.Player, bag, f.CombatLog, stop, null, null, null);

        f.Provider.Data[96] = 4000030;
        f.Provider.Data[100] = 1 << 23;
        f.Config.AutoPetAttack = false;
        f.SetTarget(987, hostile: true, targetsUs: true);
        f.Bits.Update(f.Provider);
        Assert(f.Bits.CastFeedbackRestricted(), "The addon flag marks restricted cast feedback");

        KeyAction sting = new() { Name = "Serpent Sting", ConsoleKey = ConsoleKey.D2, SpellId = 1978 };
        KeyAction pullSting = new() { Name = "Serpent Sting", ConsoleKey = ConsoleKey.D2, SpellId = 1978 };
        KeyAction autoShot = new() { Name = "Auto Shot", ConsoleKey = ConsoleKey.D3 };
        foreach (KeyAction action in new[] { sting, pullSting, autoShot })
        {
            Set(action, "globalTime", new RecordInt(0));
            Set(action, "canRun", true);
        }
        f.Config.Combat.Sequence = [sting, autoShot];
        f.Config.Pull.Sequence = [pullSting];
        f.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.D3)
            {
                f.Provider.Data[8] |= 1 << 16;
                f.Bits.Update(f.Provider);
            }
        };
        CombatGoal combat = new(NullLogger<CombatGoal>.Instance, f.Input, f.Wait, f.Player,
            stop, f.Bits, f.Config, f.Config, casting, f.CombatLog, new NoMount(), castTimes, f.Finder);
        combat.OnEnter();
        combat.Update();
        Assert(f.Backend.Pressed.SequenceEqual([ConsoleKey.D2, ConsoleKey.D3]) &&
            !sting.CanRun() && !pullSting.CanRun() && f.Bits.AutoShot(),
            "Unconfirmed Serpent Sting yields to Auto Shot and cannot preempt the next combat tick");
        Age(sting, "retryAfterTimestamp", 1);
        Assert(sting.CanRun(), "An unconfirmed combat action becomes eligible again after its delay");

        KeyAction drink = new() { Name = "Drink", ConsoleKey = ConsoleKey.D7 };
        Set(drink, "globalTime", new RecordInt(0));
        Set(drink, "canRun", true);
        f.Config.Parallel.Sequence = [drink];
        ParallelGoal rest = new(NullLogger<ParallelGoal>.Instance, f.Input, f.Wait, f.Player,
            stop, f.Config, casting, new NoMount());
        rest.Update();
        Assert(f.Backend.Pressed.Last() == ConsoleKey.D7 && !rest.CanRun(),
            "Unconfirmed drinking yields the recovery goal so the route can resume");

        f.Backend.OnPress = _ =>
        {
            f.Provider.Data[47] = 1;
            f.Provider.Data[62] = (int)UI_ERROR.CAST_SENT;
            f.Provider.Data[63] = sting.SpellId;
            f.Player.CastEvent.Update(f.Provider);
            f.Player.CastSpellId.Update(f.Provider);
            f.Player.UIErrorTime.Update(f.Provider);
        };
        Assert(Invoke<CastResult>(casting, "CastInstant", sting, CancellationToken.None) == CastResult.UIFeedbackNotDetected,
            "A submitted input alone does not trigger post-cast handling when cast feedback is restricted");

        KeyAction spell = new() { Name = "Test cast bar", ConsoleKey = ConsoleKey.D4, SpellId = 1515 };
        f.Provider.Data[62] = (int)UI_ERROR.CAST_SENT;
        f.Player.CastEvent.Update(f.Provider);
        f.Backend.OnPress = _ => { };
        Assert(Invoke<CastResult>(casting, "CastCastbar", spell, CancellationToken.None) == CastResult.CurrentActionNotDetected,
            "A stale cast-sent marker cannot confirm a new cast bar");
        f.Backend.OnPress = _ => f.Provider.Data[53] = spell.SpellId;
        Assert(Invoke<CastResult>(casting, "CastCastbar", spell, CancellationToken.None) == CastResult.Success,
            "A new visible cast bar confirms the action even without a spell event");

        f.Backend.OnPress = _ =>
        {
            f.Provider.Data[47] = 2;
            f.Provider.Data[62] = (int)UI_ERROR.ERR_SPELL_OUT_OF_RANGE;
            f.Provider.Data[63] = sting.SpellId;
            f.Player.CastEvent.Update(f.Provider);
            f.Player.CastSpellId.Update(f.Provider);
            f.Player.UIErrorTime.Update(f.Provider);
        };
        Assert(Invoke<CastResult>(casting, "CastInstant", sting, CancellationToken.None) == CastResult.UIError,
            "A fresh matching error remains a real cast failure when feedback is restricted");
    }

    private static void ControlledCastRecovery()
    {
        using Test_CombatRecovery.Fixture f = new();
        f.Provider.Data[62] = (int)UI_ERROR.ERR_SPELL_FAILED_STUNNED;
        f.Player.CastEvent.Update(f.Provider);
        f.Provider.Data[55] = 1000000;
        ReactCastError react = new(NullLogger<ReactCastError>.Instance,
            f.Player, null, f.Bits, f.Wait, f.Input, null, null);
        Stopwatch clock = Stopwatch.StartNew();
        react.Do(new KeyAction());
        Assert(clock.ElapsedMilliseconds < 1000, "Unchanged debuff count yields to GOAP after a bounded retry window");
        using CancellationTokenSource cancel = new();
        cancel.Cancel();
        clock.Restart();
        react.Do(new KeyAction(), cancel.Token);
        Assert(clock.ElapsedMilliseconds < 100, "Control-error recovery honors casting cancellation");
    }

    private static object Get(object obj, string field) => obj.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(obj);
    private static void Set(object obj, string field, object value) => obj.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(obj, value);
    private static void Age(object obj, string field, int seconds) => Set(obj, field, Stopwatch.GetTimestamp() - Stopwatch.Frequency * seconds);
    private static T Invoke<T>(object obj, string method, params object[] args)
    {
        try { return (T)obj.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(obj, args); }
        catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
    private static void AssertThrows<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { Console.WriteLine("PASS: " + message); return; }
        throw new InvalidOperationException(message);
    }
    private sealed class NoMount : IMountHandler
    {
        public void MountUp() { }
        public void Dismount() { }
        public bool CanMount() => false;
        public bool ShouldMount(Vector3 point) => false;
        public bool IsMounted() => false;
    }
    private sealed class EmptyPather : IPPather
    {
        public bool PathsAreSmoothed => true;
        public Vector3[] FindMapRoute(int map, Vector3 from, Vector3 to) => [];
        public Vector3[] FindWorldRoute(int map, bool indoors, Vector3 from, Vector3 to) => [];
        public ValueTask DrawLines(List<LineArgs> lines) => ValueTask.CompletedTask;
        public ValueTask DrawSphere(SphereArgs sphere) => ValueTask.CompletedTask;
    }
}
