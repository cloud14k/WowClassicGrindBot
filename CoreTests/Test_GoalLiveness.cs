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
        WaitDeadlines();
        PauseWaitingTick();
        RecoveryKeepsSearching();
        CombatTimeout();
        ApproachCombatTransition();
        ApproachRecoveryDeadline();
        RouteRecovery();
        SoftTargetRecovery();
        ControlledCastRecovery();
        Console.WriteLine("Goal liveness regression: PASS");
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

    private static void ApproachCombatTransition()
    {
        using Test_CombatRecovery.Fixture f = new();
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        f.SetTarget(987, true, true);
        f.CombatLog.ToPull.Add(987);
        f.Provider.Data[46] = (int)UnitClass.Rogue * 100;
        f.Provider.Data[49] = 20010;
        f.Config.Approach.ConsoleKey = ConsoleKey.F3;
        f.Config.Approach.Cooldown = 0;
        StopMoving stop = new(f.ProcessInput, f.Player, session, f.Bits);
        ApproachExecutor executor = new(f.Input, f.Wait, f.Bits, f.Player, new(f.Input, f.Player));
        ApproachTargetGoal goal = new(NullLogger<ApproachTargetGoal>.Instance,
            f.Input, f.Wait, f.Player, f.Bits, stop, null, new NoBlacklist(), new NoMount(), f.CombatLog, executor);
        goal.OnEnter();
        Type probe = typeof(ApproachTargetGoal).GetNestedType("CloserTargetProbe", BindingFlags.NonPublic);
        Set(goal, "probe", Enum.Parse(probe, "Settling"));
        goal.Update();
        Assert(f.Backend.Pressed.Contains(ConsoleKey.F3) && Get(goal, "probe").ToString() == "Idle",
            "Entering combat during target probing releases the probe and approaches");
        Age(goal, "approachStart", 16);
        goal.Update();
        Assert(f.Backend.Pressed.Contains(ConsoleKey.Delete), "Combat approach also enforces a chase deadline");
        Age(goal, "lastTimeoutAttempt", 2);
        goal.Update();
        Age(goal, "lastTimeoutAttempt", 2);
        goal.Update();
        Age(goal, "lastTimeoutAttempt", 2);
        AssertThrows<InvalidOperationException>(goal.Update,
            "Failed approach target clearing also has a finite retry limit");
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
        AssertThrows<InvalidOperationException>(goal.Update,
            "Failed approach-recovery clearing exits explicitly after retries");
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
        AssertThrows<InvalidOperationException>(navigation.Update,
            "A blocked navigation with no recovery handler fails explicitly");
        Set(goal, "consecutivePathFailures", 2);
        AssertThrows<InvalidOperationException>(() => Invoke<object>(goal, "Navigation_OnNoPathFound"),
            "Repeated unreachable route anchors fail explicitly instead of looping forever");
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
                null, new NoBlacklist(), null, null, pathOnly: true);
            real.SetWayPoints(realPath.Path);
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
    private static T Invoke<T>(object obj, string method)
    {
        try { return (T)obj.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(obj, null); }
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
        public Vector3[] FindMapRoute(int map, Vector3 from, Vector3 to) => [];
        public Vector3[] FindWorldRoute(int map, bool indoors, Vector3 from, Vector3 to) => [];
        public ValueTask DrawLines(List<LineArgs> lines) => ValueTask.CompletedTask;
        public ValueTask DrawSphere(SphereArgs sphere) => ValueTask.CompletedTask;
    }
}
