using Core;
using Core.GOAP;
using Core.Goals;
using Core.Training;

using Game;

using Microsoft.Extensions.Logging.Abstractions;

using SharedLib;

using SixLabors.ImageSharp;

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace CoreTests;

/// <summary>Replays the no-target combat gap without a game client or native input.</summary>
internal static class Test_CombatRecovery
{
    public static void Run()
    {
        using Fixture fixture = new();
        FindThreatGoal recovery = new(fixture.Finder, fixture.Config, fixture.CombatLog);
        GoapAgentState corpseState = new();
        ConsumeCorpseGoal consume = new(NullLogger<ConsumeCorpseGoal>.Instance,
            fixture.Config, corpseState);
        CorpseConsumedGoal finish = new(NullLogger<CorpseConsumedGoal>.Instance,
            fixture.Config, corpseState, fixture.Wait);
        GoapGoal[] goals = [recovery, consume, finish];

        BitVector32 world = new(1 << (int)GoapKey.incombat);
        Assert(Selected(goals, world) == recovery,
            "Logged state: combat, no target, no damage selects recovery.");

        world[1 << (int)GoapKey.producedcorpse] = true;
        Assert(Selected(goals, world) == consume,
            "A kill awaiting corpse processing wins while combat lingers.");
        world[1 << (int)GoapKey.producedcorpse] = false;
        world[1 << (int)GoapKey.consumecorpse] = true;
        Assert(Selected(goals, world) == finish,
            "Corpse bookkeeping finishes before no-damage recovery.");

        fixture.CombatLog.DamageTaken.Add(987);
        world[1 << (int)GoapKey.damagetaken] = true;
        world[1 << (int)GoapKey.dangercombat] = true;
        Assert(Selected(goals, world) == recovery,
            "An incoming attacker takes priority over corpse processing.");
        fixture.CombatLog.DamageTaken.Clear();

        world = new(1 << (int)GoapKey.incombat);
        world[1 << (int)GoapKey.targetisalive] = true;
        Assert(Selected([recovery], world) == null, "A live target leaves recovery.");
        world[1 << (int)GoapKey.targetisalive] = false;
        world[1 << (int)GoapKey.isdead] = true;
        Assert(Selected([recovery], world) == null, "Death leaves recovery.");
        world = new();
        Assert(Selected([recovery], world) == null, "Out of combat leaves recovery.");

        fixture.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.Tab) fixture.SetTarget(987, hostile: true, targetsUs: true);
        };
        fixture.Finder.FindPossibleThreats([]);
        Assert(fixture.Backend.Pressed.SequenceEqual([ConsoleKey.Tab]) && fixture.Bits.Target_Alive(),
            "Defensive pet without a target falls through immediately to Tab.");

        fixture.Reset();
        fixture.Provider.Data[PlayerReader.PetTargetGuidCell] = 987;
        fixture.Backend.OnPress = key =>
        {
            if (key == fixture.Config.TargetPet.ConsoleKey)
                fixture.SetTarget(1, hostile: false, targetsUs: false);
            // Simulate assist failing: the target stays on the pet.
            if (key == fixture.Config.ClearTarget.ConsoleKey)
                fixture.SetTarget(0, hostile: false, targetsUs: false);
            if (key == ConsoleKey.Tab)
                fixture.SetTarget(987, hostile: true, targetsUs: true);
        };
        fixture.Finder.FindPossibleThreats([]);
        Assert(fixture.Backend.Pressed.Contains(ConsoleKey.Tab) && fixture.Player.TargetGuid == 987,
            "Failed pet assist falls back to Tab rather than retaining the pet.");

        fixture.Reset();
        fixture.Backend.OnPress = _ => { };
        fixture.Finder.FindPossibleThreats([]);
        Assert(fixture.Backend.Pressed.SequenceEqual([ConsoleKey.Tab, fixture.Config.TurnLeftKey]),
            "No target after Tab turns to search another direction.");

        fixture.Reset();
        fixture.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.Tab) fixture.SetTarget(555, hostile: true, targetsUs: false);
            if (key == fixture.Config.ClearTarget.ConsoleKey)
                fixture.SetTarget(0, hostile: false, targetsUs: false);
        };
        fixture.Finder.FindPossibleThreats([]);
        Assert(!fixture.Bits.Target() && fixture.Backend.Pressed.Contains(fixture.Config.ClearTarget.ConsoleKey),
            "An unrelated hostile is cleared instead of handed to CombatGoal.");

        fixture.Reset();
        fixture.Config.TargetNearestTarget.Cooldown = 60000;
        fixture.Config.TargetNearestTarget.SetClicked();
        fixture.Finder.FindPossibleThreats([]);
        Assert(fixture.Backend.Pressed.Count == 0, "Tab cooldown prevents search input spam.");

        fixture.Reset();
        fixture.Config.Approach.ConsoleKey = ConsoleKey.Home;
        fixture.Provider.Data[49] = 5000; // 0–5 yd.
        fixture.Provider.Data[96] = 4000030;
        fixture.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.Tab)
                fixture.SetTarget(987, hostile: true, targetsUs: true);
        };
        recovery.Update();
        Assert(fixture.Backend.Pressed.SequenceEqual([ConsoleKey.Tab, ConsoleKey.Home]),
            "Combat recovery interacts with a melee threat before handing it to CombatGoal.");

        InterruptedSkinningYields();
        UnconfirmedMeleeSwing();
        HunterRangedFacing();
        Console.WriteLine("Combat recovery regression: PASS");
    }

    private static void InterruptedSkinningYields()
    {
        using Fixture f = new();
        using CancellationTokenSource<GoapAgent> session = new();
        using BagReader bag = new(null, new EquipmentReader(null));
        EquipmentReader equipment = new(null);
        f.Config.Skin = true;
        GoapAgentState state = new() { GatherableCorpseCount = 1 };
        using SkinningGoal skin = new(NullLogger<SkinningGoal>.Instance, f.Input, f.Player,
            f.CombatLog, bag, equipment, f.Bits, f.Wait,
            new StopMoving(f.ProcessInput, f.Player, session, f.Bits), null, null,
            state, f.Config, session);
        FindThreatGoal recovery = new(f.Finder, f.Config, f.CombatLog);
        BitVector32 world = new(1 << (int)GoapKey.incombat);
        world[1 << (int)GoapKey.shouldgather] = true;
        Assert(Selected([skin, recovery], world) == skin,
            "Normal skinning remains available while the combat flag lingers.");

        typeof(SkinningGoal).GetMethod("ExitInterruptOrFailed", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(skin, [true]);
        Assert(state.GatherableCorpseCount == 1 && Selected([skin, recovery], world) == recovery,
            "Interrupted skinning retains the corpse and yields to threat recovery without damage events.");
        typeof(SkinningGoal).GetField("interruptedAt", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(skin, System.Diagnostics.Stopwatch.GetTimestamp() - 2 * System.Diagnostics.Stopwatch.Frequency);
        Assert(!skin.CanRun(), "Skinning stays suspended while combat continues.");
        f.Provider.Data[8] &= ~(1 << 14);
        f.Bits.Update(f.Provider);
        Assert(skin.CanRun(), "Skinning can resume after combat ends.");
        world[1 << (int)GoapKey.dangercombat] = true;
        Assert(Selected([skin], world) == null, "Incoming damage prevents a new skinning attempt.");
    }

    private static void UnconfirmedMeleeSwing()
    {
        using Fixture fixture = new();
        using CancellationTokenSource<GoapAgent> session = new();
        StopMoving stop = new(fixture.ProcessInput, fixture.Player, session, fixture.Bits);
        CastingHandler casting = new(NullLogger<CastingHandler>.Instance,
            fixture.Input, fixture.Config, fixture.Bits,
            new ActionBarBits<IUsableAction>(), new ActionBarBits<ICurrentAction>(), new ActionBarCastTimeReader(),
            new CastEventReader(), fixture.Wait, null, fixture.Player, null, fixture.CombatLog, stop, null, null,
            new ApproachThrottle(fixture.Input, fixture.Player));

        fixture.Config.Approach.ConsoleKey = ConsoleKey.Home;
        fixture.Config.StopAttack.ConsoleKey = ConsoleKey.Delete;
        fixture.SetTarget(987, hostile: true, targetsUs: true);
        fixture.Provider.Data[49] = 5000; // 0–5 yd.
        fixture.Provider.Data[96] = 4000030;

        KeyAction raptor = new() { Name = "Raptor Strike", ConsoleKey = ConsoleKey.D4, AfterCastWaitSwing = true };
        System.Diagnostics.Stopwatch turning = new();
        using Timer turnFrames = new(_ =>
        {
            if (turning.IsRunning && turning.ElapsedMilliseconds < 180)
                fixture.Provider.Data[3] += 10000;
        }, null, 0, 10);
        fixture.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.Home)
            {
                fixture.Provider.Data[3] += 10000;
                turning.Start();
            }
        };
        Assert(!casting.Cast(raptor, () => false) && raptor.RetryDelayRemainingMs > 0 &&
            fixture.Backend.Pressed.SequenceEqual([ConsoleKey.Delete, ConsoleKey.D4, ConsoleKey.Home]),
            "A next-swing attack without feedback re-faces the target and defers the retry.");
        Assert(turning.ElapsedMilliseconds >= 180, "Combat waits for the interact turn to settle before issuing another action.");

        fixture.Config.Approach.ResetCooldown();
        fixture.Backend.Pressed.Clear();
        fixture.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.D4)
                fixture.SetTarget(456, hostile: true, targetsUs: true);
        };
        Assert(!casting.Cast(raptor, () => false) &&
            fixture.Backend.Pressed.SequenceEqual([ConsoleKey.Delete, ConsoleKey.D4]),
            "A failed swing does not interact with a different target selected during the attempt.");
    }

    private static void HunterRangedFacing()
    {
        using Fixture fixture = new();
        using CancellationTokenSource<GoapAgent> session = new();
        using BagReader bag = new(null, new EquipmentReader(null));
        StopMoving stop = new(fixture.ProcessInput, fixture.Player, session, fixture.Bits);
        ActionBarCastTimeReader castTimes = new();
        CastingHandler casting = new(NullLogger<CastingHandler>.Instance,
            fixture.Input, fixture.Config, fixture.Bits,
            new ActionBarBits<IUsableAction>(), new ActionBarBits<ICurrentAction>(), castTimes,
            new CastEventReader(), fixture.Wait, null, fixture.Player, bag, fixture.CombatLog, stop, null, null,
            new ApproachThrottle(fixture.Input, fixture.Player));
        MountHandler mount = new(NullLogger<MountHandler>.Instance, fixture.Input, fixture.Config,
            fixture.Bits, fixture.Wait, fixture.Player, null, null, stop, null);
        fixture.Config.AutoPetAttack = false;
        fixture.Config.Approach.ConsoleKey = ConsoleKey.Home;
        fixture.Provider.Data[46] = (int)UnitClass.Hunter * 100 + (int)ClientVersion.Forever;
        fixture.Provider.Data[49] = 20015; // 15–20 yd.
        fixture.Provider.Data[96] = 4000030;

        KeyAction autoShot = new() { Name = "Auto Shot", ConsoleKey = ConsoleKey.D3 };
        KeyAction melee = new() { Name = "AutoAttack", ConsoleKey = ConsoleKey.F8, BaseAction = true };
        RecordInt tick = new(0);
        autoShot.Init(NullLogger.Instance, false, fixture.Player, tick);
        melee.Init(NullLogger.Instance, false, fixture.Player, tick);
        autoShot.RequirementsRuntime = [new() { HasRequirement = () => !fixture.Bits.AutoShot() && !fixture.Player.IsInMeleeRange() }];
        melee.RequirementsRuntime = [new() { HasRequirement = fixture.Player.IsInMeleeRange }];
        fixture.Config.Combat.Sequence = [autoShot, melee];
        fixture.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.Tab)
            {
                fixture.SetTarget(987, hostile: true, targetsUs: true);
                fixture.Provider.Data[8] |= 1 << 13; // Ammo.
            }
            else if (key == ConsoleKey.Home)
            {
                fixture.Provider.Data[3] += 100000;
                fixture.Provider.Data[9] |= 1 << 22; // Interact begins moving toward the target.
            }
            else if (key == fixture.Config.ForwardKey)
            {
                fixture.Provider.Data[9] &= ~(1 << 22);
            }
            else if (key == ConsoleKey.D3)
            {
                fixture.Provider.Data[8] |= 1 << 16; // Auto Shot begins.
            }
            fixture.Bits.Update(fixture.Provider);
        };
        fixture.Finder.FindPossibleThreats(fixture.Config.Combat.Sequence);
        CombatGoal combat = new(NullLogger<CombatGoal>.Instance, fixture.Input, fixture.Wait, fixture.Player,
            stop, fixture.Bits, fixture.Config, fixture.Config, casting, fixture.CombatLog, mount, castTimes, fixture.Finder);
        combat.OnEnter();
        fixture.Provider.Data[0]++;
        tick.Update(fixture.Provider);
        combat.Update();
        Assert(fixture.Backend.Pressed.SequenceEqual([ConsoleKey.Tab, ConsoleKey.Home, fixture.Config.ForwardKey, ConsoleKey.D3]) &&
            fixture.Bits.AutoShot() && fixture.Bits.NotMoving() && fixture.Player.MinRange() == 15,
            "A Hunter re-acquiring a ranged threat faces it, stops closing and starts Auto Shot.");

        fixture.Config.Approach.ResetCooldown();
        fixture.Backend.Pressed.Clear();
        fixture.Provider.Data[0]++;
        tick.Update(fixture.Provider);
        combat.Update();
        Assert(fixture.Backend.Pressed.Count == 0, "A Hunter already shooting does not repeatedly interact.");

        fixture.Player.LastUIError = UI_ERROR.ERR_BADATTACKFACING;
        combat.Update();
        Assert(fixture.Backend.Pressed.SequenceEqual([ConsoleKey.Home, fixture.Config.ForwardKey]) && fixture.Bits.NotMoving(),
            "A ranged facing error re-aims without restarting Auto Shot or closing to melee.");

        fixture.Config.Approach.ResetCooldown();
        fixture.Backend.Pressed.Clear();
        fixture.Provider.Data[49] = 50045; // Beyond Auto Shot range.
        fixture.Player.LastUIError = UI_ERROR.ERR_BADATTACKFACING;
        combat.Update();
        Assert(fixture.Backend.Pressed.Count == 0, "Ranged facing leaves an out-of-range target to the approach goal.");

        fixture.Provider.Data[49] = 20015;
        fixture.Provider.Data[8] &= ~(1 << 16);
        fixture.Bits.Update(fixture.Provider);
        Action<ConsoleKey> onPress = fixture.Backend.OnPress;
        fixture.Backend.OnPress = key =>
        {
            if (key != ConsoleKey.D3)
                onPress(key);
        };
        Assert(!casting.Cast(autoShot, () => false) && autoShot.RetryDelayRemainingMs > 0 &&
            fixture.Backend.Pressed.SequenceEqual([ConsoleKey.D3, ConsoleKey.Home, fixture.Config.ForwardKey]),
            "An unconfirmed Auto Shot re-aims at range and defers the retry.");

        fixture.Provider.Data[49] = 10005;
        Assert(fixture.Player.WithInCombatRange(),
            "The planner keeps CombatGoal active for a Hunter in the 5–10 yard gap.");

        fixture.Config.Approach.ResetCooldown();
        fixture.Config.StopAttack.ConsoleKey = ConsoleKey.Delete;
        fixture.Backend.Pressed.Clear();
        fixture.Provider.Data[49] = 10008; // Range band says shootable, but the client rejects the shot.
        fixture.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.D3)
            {
                fixture.Provider.Data[47] = 1;
                fixture.Provider.Data[52] = (int)UI_ERROR.SPELL_FAILED_TOO_CLOSE;
                fixture.Player.Update(fixture.Provider);
                fixture.Provider.Data[52] = 0;
            }
            else if (key == ConsoleKey.Delete)
            {
                fixture.Provider.Data[8] &= ~(1 << 16);
                fixture.Bits.Update(fixture.Provider);
            }
            else
            {
                onPress(key);
            }
        };
        Assert(!casting.Cast(autoShot, () => false) && fixture.Backend.Pressed.SequenceEqual([ConsoleKey.D3]),
            "The client's too-close error suppresses ranged re-aiming and immediate cast retries.");

        fixture.Provider.Data[8] |= 1 << 16; // A pending auto-repeat must be stopped before moving in.
        fixture.Bits.Update(fixture.Provider);
        fixture.Backend.Pressed.Clear();
        combat.Update();
        autoShot.DelayUnconfirmedRetry(0);
        fixture.Provider.Data[0]++;
        tick.Update(fixture.Provider);
        combat.Update();
        Assert(fixture.Backend.Pressed.SequenceEqual([ConsoleKey.Delete, ConsoleKey.Home]),
            "Too-close recovery stops Auto Shot, closes on the same target and holds fire while closing.");

        fixture.Backend.Pressed.Clear();
        fixture.Provider.Data[49] = 5000;
        fixture.Provider.Data[0]++;
        tick.Update(fixture.Provider);
        combat.Update();
        Assert(fixture.Backend.Pressed.SequenceEqual([fixture.Config.ForwardKey, ConsoleKey.F8]) && fixture.Bits.NotMoving(),
            "Entering melee stops the approach and resumes melee attacks.");

        fixture.Backend.Pressed.Clear();
        fixture.Config.StopAttack.ResetCooldown();
        fixture.Provider.Data[8] |= 1 << 16;
        fixture.Bits.Update(fixture.Provider);
        fixture.Provider.Data[47]++;
        fixture.Provider.Data[52] = (int)UI_ERROR.SPELL_FAILED_TOO_CLOSE;
        fixture.Player.Update(fixture.Provider);
        combat.Update();
        Assert(fixture.Backend.Pressed.SequenceEqual([ConsoleKey.Delete, ConsoleKey.F8]) && fixture.Bits.NotMoving(),
            "A too-close warning at 0-5 yards switches straight to melee without moving.");
    }

    private static GoapGoal Selected(GoapGoal[] goals, BitVector32 world)
    {
        Stack<GoapGoal> plan = GoapPlanner.Plan(goals, world, GoapPlanner.EmptyGoalState);
        return plan.Count > 0 ? plan.Pop() : null;
    }

    private static void Assert(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS: {message}");
    }

    internal sealed class Fixture : IDisposable
    {
        private readonly CancellationTokenSource stopping = new();
        private readonly ManualResetEventSlim frameReady = new(true);
        private readonly TrainingRecorder recorder = new(new TrainingCollectionSettings());
        private readonly WowProcessInput processInput;
        private readonly Timer frameTicker;

        public NullAddonDataProvider Provider { get; } = new(120);
        public AddonBits Bits { get; } = new();
        public ClassConfiguration Config { get; } = new();
        public CombatLog CombatLog { get; }
        public PlayerReader Player { get; }
        public Wait Wait { get; }
        public FakeInput Backend { get; }
        public ThreatFinder Finder { get; }
        public ConfigurableInput Input { get; }
        public WowProcessInput ProcessInput => processInput;
        public ManualResetEventSlim FrameReady => frameReady;
        public void StopFrames() { frameTicker.Change(Timeout.Infinite, Timeout.Infinite); frameReady.Reset(); }

        public Fixture()
        {
            Config.TargetNearestTarget.ConsoleKey = ConsoleKey.Tab;
            Config.TargetNearestTarget.Cooldown = 0;
            Config.ClearTarget.ConsoleKey = ConsoleKey.Delete;
            Config.TargetPet.ConsoleKey = ConsoleKey.F1;
            Config.TargetTargetOfTarget.ConsoleKey = ConsoleKey.F2;
            processInput = new(NullLogger<WowProcessInput>.Instance, stopping, null);
            Backend = new(frameReady);
            // Replace the constructed backend before any input call. All keys
            // stay inside this fake; the test never sends Windows/game input.
            object router = typeof(WowProcessInput).GetField("nativeInput",
                BindingFlags.Instance | BindingFlags.NonPublic).GetValue(processInput);
            router.GetType().GetField("active", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(router, Backend);

            ConfigurableInput input = Input = new(NullLogger<ConfigurableInput>.Instance,
                processInput, Config, recorder);
            Player = new(Provider, null, null, Bits, new SpellInRange(), new Stance());
            CombatLog = new(Bits);
            Wait = new(frameReady, stopping);
            Finder = new(NullLogger<ThreatFinder>.Instance, input, Wait, Player, Bits, CombatLog);
            frameTicker = new(_ => frameReady.Set(), null, 0, 10);
            Reset();
        }

        public void Reset()
        {
            Array.Clear(Provider.Data);
            Provider.Data[8] = (1 << 14) | (1 << 6); // Combat + pet exists.
            Provider.Data[9] = 1 << 23; // Pet defensive, pet target not dead.
            Provider.Data[39] = 100;
            Provider.Data[68] = 1;
            Bits.Update(Provider);
            CombatLog.Reset();
            CombatLog.ToPull.Clear();
            Backend.OnPress = _ => { };
            Config.TargetNearestTarget.ResetCooldown();
            Backend.Pressed.Clear();
            frameReady.Set();
        }

        public void SetTarget(int guid, bool hostile, bool targetsUs)
        {
            Provider.Data[57] = guid;
            Provider.Data[8] = (1 << 14) | (1 << 6) |
                (guid != 0 ? 1 << 17 : 0) |
                (hostile ? 1 << 5 : 0) | (targetsUs ? 1 << 15 : 0);
            Bits.Update(Provider);
        }

        public void Dispose()
        {
            frameTicker.DisposeAsync().AsTask().GetAwaiter().GetResult();
            processInput.Dispose();
            recorder.Dispose();
            frameReady.Dispose();
            stopping.Dispose();
        }
    }

    internal sealed class FakeInput(ManualResetEventSlim frameReady) : IInput
    {
        public List<ConsoleKey> Pressed { get; } = [];
        public Action<ConsoleKey> OnPress { get; set; } = _ => { };
        public List<(ConsoleKey Key, bool Down)> States { get; } = [];
        public int PressRandom(int key, int milliseconds) => PressRandom(key, milliseconds, default);
        public int PressRandom(int key, int milliseconds, CancellationToken token)
        {
            Pressed.Add((ConsoleKey)key);
            OnPress((ConsoleKey)key);
            frameReady.Set();
            return milliseconds;
        }
        public void PressFixed(int key, int milliseconds, CancellationToken token)
            => PressRandom(key, milliseconds, token);
        public int PressRandomWithModifier(int key, ModifierKey modifier, int milliseconds, CancellationToken token)
            => PressRandom(key, milliseconds, token);
        public void KeyDown(int key) { States.Add(((ConsoleKey)key, true)); }
        public void KeyUp(int key) { States.Add(((ConsoleKey)key, false)); }
        public bool SetCursorPos(Point point) => true;
        public bool RightClick(Point point) => true;
        public void LeftClick(Point point) { }
        public void SendText(string value) { }
    }
}
