using Core;
using Core.Decision;
using Core.GOAP;
using Core.Goals;
using Core.Training;
using Game;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PPather.Data;
using SharedLib;
using SharedLib.NpcFinder;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CoreTests;

internal static class Test_CorpseNavigation
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run()
    {
        using Fixture f = new();
        LootIdentity(f);
        LootRetry(f);
        UnknownCorpseRange(f);
        FullBagLoot(f);
        CursorHashUsesEveryPixel();
        ForeverCursorHashes();
        CursorSearchPoints();
        MouseTargetPrefersCloserRange(f.Base);
        MouseTargetingSettingsPersist();
        Test_ProbeBarReader.MouseOverFrameLayout();
        SlowApproach(f);
        KillCreditHandoff(f);
        EmptyMeshRoute(f);
        SplineInputOwnership(f);
        SplineArrivalRequiresPosition();
        RouteMapIdentity(f);
        WaitingForSpiritRelease(f);
        Console.WriteLine("Corpse/navigation regression: PASS");
    }

    private static void LootIdentity(Fixture f)
    {
        GoapAgentState state = new() { LootableCorpseCount = 2 };
        LootGoal goal = f.Loot(state);
        CorpseEvent a = f.Corpse(111, 1), b = f.Corpse(222, 2);
        goal.OnGoapEvent(a); goal.OnGoapEvent(b);
        f.DeadTarget(222);
        f.Base.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.F3) f.Base.Player.LootEvent.ForceUpdate((int)LootStatus.CLOSED);
        };
        RemovePoi removed = null;
        goal.GoapEvent += e => { if (e is RemovePoi poi) removed = poi; };
        goal.OnEnter();
        Check(state.RecentlyLooted.SetEquals([222]) && state.LootableCorpseCount == 1 &&
            removed?.MapLocation == b.MapLoc,
            "Looting the selected farther corpse removes that corpse, preserving the nearer one");
        var remaining = (List<CorpseEvent>)Get(goal, "corpseLocations");
        Check(remaining.Count == 1 && remaining[0].PackedGuid == 111,
            "The unlooted corpse keeps its identity after cleanup");

        // A cursor loot can complete without changing the hard target. The
        // metadata and skin event must use the bound mouseover corpse instead.
        GoapAgentState skinState = new();
        LootGoal skin = f.Loot(skinState);
        skin.OnGoapEvent(a); skin.OnGoapEvent(b);
        Check((bool)Call(skin, "BindCorpse", 222), "A tracked corpse can own a cursor transaction");
        Set(skin, "canGather", true); Set(skin, "targetId", 123);
        SkinCorpseEvent gather = null;
        skin.GoapEvent += e => { if (e is SkinCorpseEvent corpse) gather = corpse; };
        Call(skin, "GatherCorpseIfNeeded");
        Check(gather?.MapLoc == b.MapLoc && skinState.GatherableCorpseCount == 1,
            "Skinning uses the looted corpse location rather than the closest corpse");
        Check(!(bool)Call(skin, "BindCorpse", 999), "An unrelated corpse cannot replace a tracked transaction");
        Set(skin, "interactionStarted", true);
        Check(!(bool)Call(skin, "BindCorpse", 111),
            "A cursor fallback cannot attribute a delayed transaction to a different corpse");
        skinState.RecentlyLooted.Add(222);
        Check(!(bool)Call(skin, "BindCorpse", 222), "A completed corpse cannot be interacted with again");
    }

    private static void LootRetry(Fixture f)
    {
        GoapAgentState state = new() { LootableCorpseCount = 1 };
        LootGoal goal = f.Loot(state);
        goal.OnGoapEvent(f.Corpse(333, 1));
        f.DeadTarget(333);
        f.Base.Backend.OnPress = _ => { }; // Interact is ignored by the game.
        goal.OnEnter();
        Check(state.LootableCorpseCount == 1 && state.RecentlyLooted.Count == 0 && (bool)Get(goal, "retryPending"),
            "An unsuccessful transaction retains its corpse and schedules another attempt");
        Set(goal, "retryAfter", 0L);
        f.Base.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.Delete) { f.Base.SetTarget(0, false, false); }
            if (key == ConsoleKey.F4) f.DeadTarget(333);
            if (key == ConsoleKey.F3) f.Base.Player.LootEvent.ForceUpdate((int)LootStatus.CLOSED);
        };
        goal.Update();
        Check(state.LootableCorpseCount == 0 && state.RecentlyLooted.Contains(333),
            "The same GOAP goal retries and completes without requiring a goal transition");

        state = new() { LootableCorpseCount = 1 };
        goal = f.Loot(state);
        CorpseEvent corpse = f.Corpse(444, 1);
        goal.OnGoapEvent(corpse); Call(goal, "BindCorpse", 444);
        int removals = 0;
        goal.GoapEvent += e => { if (e is RemovePoi) removals++; };
        Call(goal, "FinishAttempt", false); Call(goal, "FinishAttempt", false);
        Check(state.LootableCorpseCount == 1 && removals == 0, "Two failed attempts retain the corpse POI");
        Call(goal, "FinishAttempt", false);
        Check(state.LootableCorpseCount == 0 && removals == 1 && state.RecentlyLooted.Count == 0,
            "A permanently failed corpse is explicitly abandoned after finite retries");
    }

    private static void UnknownCorpseRange(Fixture f)
    {
        f.Base.Config.Approach.ConsoleKey = ConsoleKey.F5;
        foreach (bool lootedByApproach in new[] { true, false })
        {
            int guid = lootedByApproach ? 530 : 531;
            GoapAgentState state = new() { LootableCorpseCount = 1 };
            LootGoal goal = f.Loot(state);
            goal.OnGoapEvent(f.Corpse(guid, 1));
            f.DeadTarget(guid);
            f.Base.Provider.Data[49] = 0;
            f.Base.Backend.Pressed.Clear();
            f.Base.Config.Approach.ResetCooldown();
            ConsoleKey lootKey = lootedByApproach ? ConsoleKey.F5 : ConsoleKey.F3;
            f.Base.Backend.OnPress = key =>
            {
                if (key != lootKey) return;
                f.Base.SetTarget(0, false, false);
                f.Base.Player.LootEvent.ForceUpdate((int)LootStatus.CLOSED);
            };
            goal.OnEnter();
            Check(state.RecentlyLooted.SetEquals([guid]) && state.LootableCorpseCount == 0 &&
                f.Base.Backend.Pressed.Count == (lootedByApproach ? 1 : 2),
                $"Unknown corpse range still confirms loot on {lootKey} after the target disappears");
        }
    }

    private static void FullBagLoot(Fixture f)
    {
        BagReader bags = f.Bags;
        foreach (Bag bag in bags.Bags) bag.FreeSlot = 0;
        f.Base.Config.KeyboardOnly = false;
        try
        {
            foreach (string scenario in new[] { "NoSignal", "ClosedOnly", "StackGain", "Coins", "ApproachLoot", "SoftTarget" })
            {
                const int guid = 540;
                GoapAgentState state = new() { LootableCorpseCount = 2 };
                LootTestLogger log = new();
                LootGoal goal = f.Loot(state, log);
                goal.OnGoapEvent(f.Corpse(541, 1));
                goal.OnGoapEvent(f.Corpse(guid, 2));
                f.DeadTarget(guid);
                if (scenario == "SoftTarget")
                {
                    f.Base.SetTarget(0, false, false);
                    f.Base.Provider.Data[100] = (1 << 10) | (1 << 6) | (1 << 1) | 1;
                    f.Base.Provider.Data[101] = guid;
                    f.Base.Provider.Data[103] = (int)GuidType.Creature;
                    f.Base.Bits.Update(f.Base.Provider);
                }
                if (scenario == "ApproachLoot") f.Base.Provider.Data[49] = 20010;
                f.Base.Backend.Pressed.Clear();
                f.Base.Config.Approach.ResetCooldown();
                f.Base.Backend.OnPress = key =>
                {
                    if (key == ConsoleKey.Delete) f.Base.SetTarget(0, false, false);
                    if (key != ConsoleKey.F3 && key != ConsoleKey.F5) return;
                    if (scenario == "StackGain")
                        Set(bags, "<HashNewOrStackGain>k__BackingField", bags.HashNewOrStackGain + 1);
                    if (scenario == "Coins") f.Base.Player.Money.ForceUpdate(f.Base.Player.Money.Value + 12);
                    if (scenario == "ClosedOnly" || scenario == "ApproachLoot")
                        f.Base.Player.LootEvent.ForceUpdate((int)LootStatus.CLOSED);
                };

                goal.OnEnter();
                goal.Update();
                bool gain = scenario is "StackGain" or "Coins";
                string outcome = gain ? "GainObserved" : "AttemptedUnconfirmed";
                string source = scenario switch { "SoftTarget" => "SoftTarget", "ApproachLoot" => "Approach", _ => "Target" };
                Check(state.LootableCorpseCount == 1 && state.RecentlyLooted.Contains(guid) == gain &&
                    ((List<CorpseEvent>)Get(goal, "corpseLocations")).Single().PackedGuid == 541 &&
                    !(bool)Get(goal, "retryPending") && f.Base.Backend.Pressed.Count(k => k is ConsoleKey.F3 or ConsoleKey.F5) == 1 &&
                    log.Messages.Any(m => m.Contains($"Guid=540 Attempt=1 Source={source} Outcome={outcome} Next=Continue")),
                    $"Full bags, {scenario}: one interaction, recorded outcome, only the bound corpse retired");
            }

            f.Base.Config.KeyboardOnly = true;
            f.Base.Provider.Data[100] = 0;
            f.Base.Bits.Update(f.Base.Provider);
            f.DeadTarget(999); // Visible corpse is unrelated to the tracked kill.
            GoapAgentState missing = new() { LootableCorpseCount = 1 };
            LootTestLogger misses = new();
            LootGoal retry = f.Loot(missing, misses);
            retry.OnGoapEvent(f.Corpse(550, 1));
            f.Base.Backend.OnPress = _ => { };
            retry.OnEnter();
            Check(missing.LootableCorpseCount == 1 && (bool)Get(retry, "retryPending") &&
                misses.Messages.Any(m => m.Contains("Outcome=NoInteraction Next=Retry")),
                "A full bag cannot turn a mismatched corpse into an attempted interaction");
            Set(retry, "retryAfter", 0L);
            retry.Update();
            Check(missing.LootableCorpseCount == 0 && missing.RecentlyLooted.Count == 0 &&
                misses.Messages.Any(m => m.Contains("Attempt=2 Source=None Outcome=NoInteraction Next=Continue")),
                "Two acquisition misses release the corpse with a searchable final reason");
        }
        finally
        {
            foreach (Bag bag in bags.Bags) bag.FreeSlot = 10;
            f.Base.Config.KeyboardOnly = true;
            f.Base.Provider.Data[100] = 0;
            f.Base.Bits.Update(f.Base.Provider);
        }
    }

    private sealed class LootTestLogger : ILogger<LootGoal>
    {
        public List<string> Messages { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception error,
            Func<TState, Exception, string> format) => Messages.Add(format(state, error));
    }

    private static void CursorHashUsesEveryPixel()
    {
        using System.Drawing.Bitmap image = new(8, 8);
        using System.Drawing.Bitmap scaled = new(8, 8, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using System.Drawing.Graphics graphics = System.Drawing.Graphics.FromImage(scaled);
        image.SetPixel(1, 0, System.Drawing.Color.White);
        image.SetPixel(7, 7, System.Drawing.Color.White);

        ulong hash = ImageHashing.AverageHash(image, scaled, graphics, out _);
        Check(hash == ((1UL << 62) | 1UL), "Cursor hash includes odd columns and the bottom-right pixel");
    }

    private static void ForeverCursorHashes()
    {
        (ulong Hash, CursorType Type)[] samples =
        [
            (16208587516100476928, CursorType.Kill),
            (17361649723433287680, CursorType.None),
            (17363902109241573376, CursorType.Loot),
        ];

        using CursorClassifier classifier = new();
        using System.Drawing.Bitmap image = new(8, 8);
        foreach ((ulong hash, CursorType type) in samples)
        {
            // Reconstruct the thresholded image from the observed hash bits.
            for (int i = 0; i < 64; i++)
                image.SetPixel(i % 8, i / 8, (hash & (1UL << (63 - i))) != 0
                    ? System.Drawing.Color.White : System.Drawing.Color.Black);

            CursorSample sample = classifier.InspectImage(image);
            Check(sample.Hash == hash && sample.Type == type,
                $"Forever cursor {hash} should be {type}, got {sample.Type} ({sample.Hash})");
        }
    }

    private static void CursorSearchPoints()
    {
        using FakeScreen screen = new();
        using NpcResetEvent reset = new();
        NpcNameFinder finder = new(NullLogger.Instance, screen, reset, new EmptySegments());
        NpcNameTargetingLocations locations = new(finder)
        {
            FindBy = [new(0, 0), new(0, 15), new(0, 100), new(-15, 100), new(15, 100)]
        };
        NpcPosition first = new(new Rectangle(100, 100, 80, 10), 10, 1);
        NpcPosition next = new(new Rectangle(300, 100, 80, 10), 10, 1);
        Point[] points = locations.SearchPoints(new[] { first, next }, true).ToArray();
        Check(points.Distinct().Count() == points.Length && points.Take(4).Contains(next.ClickPoint),
            "Cursor search checks each nameplate before deep offsets and visits each pixel once");
        int x = first.ClickPoint.X, y = first.ClickPoint.Y + 100;
        int nearSecond = Array.IndexOf(points, new(next.ClickPoint.X, next.ClickPoint.Y + 15));
        Check(nearSecond >= 0 && nearSecond < Array.IndexOf(points, new(x, y)),
            "Cursor search checks near offsets of later corpses before deep offsets");
        Check(new Point[] { new(x, y), new(x - 15, y), new(x + 15, y), new(x - 40, y), new(x + 40, y) }
            .All(points.Contains), "Cursor search covers configured offsets and both nameplate edges at screen scale");
    }

    private static void MouseTargetPrefersCloserRange(Test_CombatRecovery.Fixture fixture)
    {
        using FakeScreen screen = new();
        using NpcResetEvent reset = new();
        NpcNameFinder finder = new(NullLogger.Instance, screen, reset, new EmptySegments());
        NpcPosition far = new(new Rectangle(15, 35, 10, 5), 0, 0);
        NpcPosition near = new(new Rectangle(65, 30, 10, 5), 0, 0);
        typeof(NpcNameFinder).GetProperty(nameof(NpcNameFinder.Npcs)).SetValue(finder,
            new ArraySegment<NpcPosition>([far, near]));
        NpcNameTargetingLocations locations = new(finder) { Targeting = [new(0, 0), new(1, 0)] };
        const int farGuid = 101;
        const int nearGuid = 202;
        int farRange = 36031; // 30–35 yards
        int nearRange = 11006; // 5–10 yards
        bool changeOnConfirmation = false;
        List<int> probed = [];
        List<int> clicked = [];
        MouseTargetingSettings settings = new();
        TestMouseInput input = new(p =>
        {
            int guid = p == far.ClickPoint ? farGuid : p.X == near.ClickPoint.X + 1 ? nearGuid : 0;
            if (changeOnConfirmation && guid == nearGuid && probed.Contains(nearGuid))
                guid = farGuid;
            probed.Add(guid);
            fixture.Provider.Data[86] = guid;
            fixture.Provider.Data[87] = guid;
            fixture.Provider.Data[117] = guid == farGuid ? farRange : guid == nearGuid ? nearRange : 0;
            fixture.FrameReady.Set();
            return true;
        }, () =>
        {
            int guid = fixture.Player.MouseOverGuid;
            clicked.Add(guid);
            fixture.Provider.Data[57] = guid;
            fixture.FrameReady.Set();
        });
        using NpcNameTargeting targeting = new(NullLogger<NpcNameTargeting>.Instance,
            screen, finder, locations, input, fixture.Player, new NoBlacklist(), fixture.Wait,
            new MockGameMenuWindowShown(), fixture.Player, settings);
        Set(targeting, "sampleTargetCursor", (Func<(bool, CursorSample)>)(() =>
            (true, new CursorSample(0, CursorType.Kill, 100))));

        Check(targeting.AcquireNonBlacklisted(default, () => false) &&
            probed.SequenceEqual([farGuid, 0, nearGuid, nearGuid]) && clicked.SequenceEqual([nearGuid]),
            "One mouse sweep finds a near mob on a later offset and selects it with a left click");
        TabChecksMouseChase(fixture, targeting, nearGuid);

        farRange = 101; // 100 yards or farther, with no upper bound
        nearRange = 101046; // 45–100 yards
        probed.Clear();
        clicked.Clear();
        Check(!targeting.AcquireNonBlacklisted(default, () => false) && clicked.Count == 0,
            "The default 60 yard limit skips an unknown upper bound and a 45–100 yard interval");

        settings.Save(true, 100);
        probed.Clear();
        Check(targeting.AcquireNonBlacklisted(default, () => false) && clicked.SequenceEqual([nearGuid]),
            "A candidate exactly at the configured upper bound is eligible");

        settings.Save(false, 100);
        probed.Clear();
        clicked.Clear();
        Check(!targeting.AcquireNonBlacklisted(default, () => false) && probed.Count == 0 && clicked.Count == 0,
            "Disabling mouse targeting skips the sweep completely");

        settings.Save(true, 100);
        changeOnConfirmation = true;
        probed.Clear();
        Check(!targeting.AcquireNonBlacklisted(default, () => false) && clicked.Count == 0,
            "A changed mouseover GUID during confirmation cancels the selection");

        probed.Clear();
        Check(!targeting.AcquireNonBlacklisted(default, () => probed.Count > 0) && clicked.Count == 0,
            "A stop condition raised during the sweep cancels the selection");

        using NullAddonDataProvider legacy = new(FrameConfigMeta.LegacyCellCount);
        legacy.Data[117] = 36031; // In the old format, this is the frame clock.
        PlayerReader legacyReader = new(legacy, null, null, new AddonBits(), new SpellInRange(), new Stance());
        Check(legacyReader.MouseOverRange == (null, null),
            "Legacy frame time is never mistaken for a mouseover distance");
        fixture.Reset();
    }

    private static void TabChecksMouseChase(Test_CombatRecovery.Fixture fixture, NpcNameTargeting targeting, int originalGuid)
    {
        const int candidateGuid = 303;
        fixture.Provider.Data[46] = (int)UnitClass.Rogue * 100;
        fixture.Config.Approach.ConsoleKey = ConsoleKey.F3;
        fixture.Config.TargetLastTarget.ConsoleKey = ConsoleKey.F4;
        fixture.Config.StopAttack.ConsoleKey = ConsoleKey.F6;
        SelectTarget(originalGuid, 35030);
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        using StopMoving stop = new(fixture.ProcessInput, fixture.Player, session, fixture.Bits);
        var approach = new ApproachExecutor(fixture.Input, fixture.Wait, fixture.Bits, fixture.Player,
            new(fixture.Input, fixture.Player));
        var goal = new ApproachTargetGoal(NullLogger<ApproachTargetGoal>.Instance, fixture.Input, fixture.Wait,
            fixture.Player, fixture.Bits, stop, null, new NoBlacklist(), null, fixture.CombatLog,
            approach, npcNameTargeting: targeting);
        int candidateRange = 45040;
        fixture.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.Tab) SelectTarget(candidateGuid, candidateRange);
            if (key == ConsoleKey.F4) SelectTarget(originalGuid, 35030);
        };
        fixture.Backend.Pressed.Clear();
        goal.OnEnter();
        goal.Update();
        Check(fixture.Backend.Pressed.Contains(ConsoleKey.Tab) && fixture.Player.TargetGuid == originalGuid &&
            fixture.Backend.Pressed.Contains(ConsoleKey.F4) && !fixture.Backend.Pressed.Contains(ConsoleKey.F3),
            "The first Tab probe rejects a farther candidate before an approach can start auto attack");
        goal.Update();
        Check(fixture.Backend.Pressed.Contains(ConsoleKey.F3) &&
            fixture.Backend.Pressed.Count(key => key == ConsoleKey.Tab) == 1,
            "The original chase continues between Tab checks");

        Set(goal, "lastNearestProbe", 0L);
        fixture.Provider.Data[8] |= 1 << 16;
        fixture.Bits.Update(fixture.Provider);
        goal.Update();
        Check(fixture.Backend.Pressed.Contains(ConsoleKey.F6) &&
            fixture.Backend.Pressed.Count(key => key == ConsoleKey.Tab) == 1,
            "Tab does not fire when Auto Shot remains active after Stop Attack");

        fixture.Provider.Data[8] &= ~(1 << 16);
        fixture.Provider.Data[9] |= 1 << 22;
        fixture.Provider.Data[111] = 700000;
        fixture.Bits.Update(fixture.Provider);
        fixture.Backend.Pressed.Clear();
        fixture.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.F4) SelectTarget(originalGuid, 35030);
        };
        Set(goal, "lastNearestProbe", 0L);
        goal.Update();
        Check(Get(goal, "pendingProbe") is not null && fixture.Player.TargetGuid == originalGuid &&
            fixture.Backend.Pressed.SequenceEqual([ConsoleKey.Tab]),
            "An unchanged target at 300 ms keeps the Tab probe pending");
        SelectTarget(candidateGuid, 45040);
        GoapAgent agent = (GoapAgent)RuntimeHelpers.GetUninitializedObject(typeof(GoapAgent));
        var plan = new Stack<GoapGoal>();
        plan.Push(goal);
        Set(agent, "<Plan>k__BackingField", plan);
        Set(agent, "<CurrentGoal>k__BackingField", goal);
        Check(ReferenceEquals(Call(agent, "NextGoal"), goal) && plan.Count == 0,
            "A delayed Tab target cannot advance the GOAP plan before validation");
        goal.Update();
        Check(Get(goal, "pendingProbe") is null && fixture.Player.TargetGuid == originalGuid &&
            fixture.Backend.Pressed.Contains(ConsoleKey.F4) && !fixture.Backend.Pressed.Contains(ConsoleKey.F3),
            "A farther target arriving after 300 ms is restored without approaching it");

        fixture.Backend.Pressed.Clear();
        fixture.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.Tab) SelectTarget(candidateGuid, candidateRange);
        };
        candidateRange = 10005;
        Set(goal, "lastNearestProbe", 0L);
        Set(goal, "approachStart", Stopwatch.GetTimestamp() - (long)(14.5 * Stopwatch.Frequency));
        goal.Update();
        Check(fixture.Player.TargetGuid == candidateGuid && fixture.Backend.Pressed.Contains(ConsoleKey.Tab) &&
            !fixture.Backend.Pressed.Contains(ConsoleKey.F4),
            "A 5–10 yard Tab candidate replaces a 30–35 yard mouse target while moving");
        Check(Stopwatch.GetElapsedTime((long)Get(goal, "approachStart")).TotalSeconds < 1 &&
            Stopwatch.GetElapsedTime((long)Get(goal, "lastNearestProbe")).TotalSeconds < 1,
            "A new target gets a fresh chase timeout while retaining the Tab interval");
        fixture.Backend.OnPress = _ => { };

        void SelectTarget(int guid, int range)
        {
            fixture.SetTarget(guid, true, false);
            fixture.Provider.Data[8] &= ~(1 << 14);
            fixture.Provider.Data[49] = range;
            fixture.Bits.Update(fixture.Provider);
        }
    }

    private static void MouseTargetingSettingsPersist()
    {
        string path = Path.Combine(Path.GetTempPath(), $"mouse-targeting-{Guid.NewGuid():N}.json");
        try
        {
            MouseTargetingSettings settings = new(path);
            Check(settings.Current.Enabled && settings.Current.MaxRange == 60,
                "A new installation defaults to mouse targeting within 60 yards");
            settings.Save(false, 42);
            Check(new MouseTargetingSettings(path).Current == settings.Current &&
                !settings.Current.Enabled && settings.Current.MaxRange == 42,
                "Mouse targeting settings take effect immediately and survive reloading");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class TestMouseInput(Func<Point, bool> move, Action click) : IMouseInput
    {
        public bool SetCursorPos(Point point) => move(point);
        public void LeftClick(Point point) => click();
        public void InteractMouseOver(CancellationToken token) => throw new NotSupportedException();
        public bool RightClick(Point point) => throw new NotSupportedException();
    }

    private static void SlowApproach(Fixture f)
    {
        GoapAgentState state = new() { LootableCorpseCount = 1 };
        LootGoal goal = f.Loot(state);
        goal.OnGoapEvent(f.Corpse(555, 1));
        f.DeadTarget(555);
        f.Base.Provider.Data[49] = 20010;
        f.Base.Provider.Data[9] |= 1 << 22;
        f.Base.Bits.Update(f.Base.Provider);
        f.Base.Backend.OnPress = key =>
        {
            if (key == ConsoleKey.F3)
            {
                f.Base.Player.LootWindowCount.ForceUpdate(4);
                f.Base.Player.LootEvent.ForceUpdate((int)LootStatus.READY);
                f.Base.Provider.Data[100] |= 1 << 8;
                f.Base.Bits.Update(f.Base.Provider);
            }
        };
        Stopwatch clock = Stopwatch.StartNew();
        using Timer arrive = new(_ =>
        {
            f.Base.Provider.Data[49] = 5000;
            f.Base.Provider.Data[9] &= ~(1 << 22);
            f.Base.Bits.Update(f.Base.Provider);
        }, null, 3400, Timeout.Infinite);
        using Timer closeLoot = new(_ =>
        {
            if (!f.Base.Bits.LootFrameShown()) return;
            if (clock.ElapsedMilliseconds < 6800) return;
            f.Base.Provider.Data[100] &= ~(1 << 8);
            f.Base.Bits.Update(f.Base.Provider);
            f.Base.Player.LootWindowCount.ForceUpdate(0);
            f.Base.Player.LootEvent.ForceUpdate((int)LootStatus.CLOSED);
        }, null, 3500, 20);
        goal.OnEnter();
        Check(clock.ElapsedMilliseconds >= 6700 && state.RecentlyLooted.Contains(555) && state.LootableCorpseCount == 0,
            "Approach and multi-item loot each get their own budget beyond three seconds");
    }

    private static void KillCreditHandoff(Fixture f)
    {
        GoapAgent agent = (GoapAgent)RuntimeHelpers.GetUninitializedObject(typeof(GoapAgent));
        SessionStat stats = new(); GoapAgentState state = new();
        Set(agent, "active", true); Set(agent, "logger", NullLogger.Instance);
        Set(agent, "classConfig", f.Base.Config); Set(agent, "bits", f.Base.Bits);
        Set(agent, "trainingRecorder", f.Recorder); Set(agent, "playerReader", f.Base.Player);
        Set(agent, "combatLog", f.Base.CombatLog); Set(agent, "corpseTracker", new CorpseTracker(null));
        Set(agent, "<SessionStat>k__BackingField", stats); Set(agent, "<State>k__BackingField", state);
        Set(agent, "decisionManager", new DecisionManager(new DecisionSettings(new() { Mode = DecisionMode.AI }), null));
        Set(agent, "handledCorpses", Activator.CreateInstance(typeof(GoapAgent).GetField("handledCorpses", Private).FieldType));
        Set(agent, "pendingCorpses", Activator.CreateInstance(typeof(GoapAgent).GetField("pendingCorpses", Private).FieldType));
        Action credit = (Action)Delegate.CreateDelegate(typeof(Action), agent, typeof(GoapAgent).GetMethod("OnKillCredit", Private));
        Action<int> observed = typeof(GoapAgent).GetMethod("OnTargetDeathObserved", Private).CreateDelegate<Action<int>>(agent);
        Action<int> reported = typeof(GoapAgent).GetMethod("OnTargetCorpseReported", Private).CreateDelegate<Action<int>>(agent);
        f.Base.CombatLog.Reset();
        f.Base.CombatLog.KillCredit += credit;
        f.Base.CombatLog.TargetDeathObserved += observed;
        f.Base.CombatLog.TargetCorpseReported += reported;
        try
        {
            f.DeadTarget(666);
            f.Base.Provider.Data[66] = 0;
            f.Base.CombatLog.Update(f.Base.Provider);
            Call(agent, "DrainCorpses");
            Check(stats.Kills == 0 && state.ConsumableCorpseCount == 0,
                "Observed target death without credit cannot create our loot corpse");

            f.Base.CombatLog.DeadGuid.ForceUpdate(777);
            Parallel.For(0, 32, _ => credit());
            Check(stats.Kills == 0, "Addon callbacks only enqueue kills without changing GOAP counters");
            Call(agent, "DrainCorpses");
            Check(stats.Kills == 1 && state.ConsumableCorpseCount == 1 && state.PendingLootGuid == 777,
                "Concurrent duplicate notifications register exactly one kill on the execution thread");
            f.Base.CombatLog.DeadGuid.ForceUpdate(888);
            credit(); Set(agent, "corpseGeneration", 1L);
            Call(agent, "DrainCorpses");
            Check(stats.Kills == 1, "A kill queued before stopping cannot leak into a later activation");

            state = new();
            LootGoal loot = f.Loot(state);
            ConsumeCorpseGoal consume = new(NullLogger<ConsumeCorpseGoal>.Instance, f.Base.Config, state);
            RouteInfo routeInfo = (RouteInfo)RuntimeHelpers.GetUninitializedObject(typeof(RouteInfo));
            Set(routeInfo, "<PoiList>k__BackingField", new List<RouteInfoPoi>());
            Set(agent, "routeInfo", routeInfo);
            Set(agent, "<State>k__BackingField", state);
            Set(agent, "<AvailableGoals>k__BackingField", new GoapGoal[] { consume, loot });
            Set(agent, "decisionManager", new DecisionManager(new DecisionSettings(), null));
            f.Base.Provider.Data[46] = (int)ClientVersion.Forever;
            f.Base.Provider.Data[56] = 42;

            f.Base.SetTarget(890, true, true);
            Call(agent, "ObserveCorpseTarget", true, true);
            f.DeadTarget(890);
            f.Base.Provider.Data[8] |= 1 << 22;
            f.Base.Bits.Update(f.Base.Provider);
            f.Base.CombatLog.Update(f.Base.Provider);
            Call(agent, "DrainCorpses");
            Check(state.ConsumableCorpseCount == 0 && routeInfo.PoiList.Count == 0,
                "An observed corpse tagged by somebody else is excluded from loot");

            f.Base.SetTarget(891, true, true);
            Call(agent, "ObserveCorpseTarget", true, true);
            f.DeadTarget(891);
            f.Base.CombatLog.Update(f.Base.Provider);
            Call(agent, "DrainCorpses");
            Check(stats.Kills == 1 && state.LastCombatKillCount == 1 && routeInfo.PoiList.Count == 1,
                "An engaged Forever target with a visible death queues one corpse without awarding kill credit");

            f.Base.CombatLog.DeadGuid.ForceUpdate(891);
            credit();
            Call(agent, "DrainCorpses");
            Check(stats.Kills == 2 && state.LastCombatKillCount == 1 && routeInfo.PoiList.Count == 1,
                "Late kill credit is counted without duplicating the pending corpse");

            consume.OnEnter();
            f.Base.Backend.OnPress = key =>
            {
                if (key == ConsoleKey.F3)
                    f.Base.Player.LootEvent.ForceUpdate((int)LootStatus.CLOSED);
            };
            loot.OnEnter();
            Check(state.RecentlyLooted.Contains(891) && state.LootableCorpseCount == 0,
                "The observed corpse can complete the normal loot interaction");

            f.Base.Player.PlayerXp.ForceUpdate(100);
            f.Base.SetTarget(892, true, true);
            Call(agent, "ObserveCorpseTarget", true, true);
            f.Base.SetTarget(0, false, false);
            Call(agent, "ObserveCorpseTarget", false, false);
            Call(agent, "DrainCorpses");
            Check(routeInfo.PoiList.Count == 1,
                "Losing the selected target on its own does not queue another loot attempt");

            f.Base.Player.PlayerXp.ForceUpdate(125);
            Call(agent, "ObserveCorpseTarget", false, false);
            Call(agent, "DrainCorpses");
            Check(stats.Kills == 2 && routeInfo.PoiList.Count == 2 &&
                ((CorpseEvent)Call(loot, "GetClosestCorpse")).PackedGuid == 892,
                "Experience after target loss queues the recently engaged target without inventing credit");

            consume.OnEnter();
            f.Base.Backend.OnPress = key =>
            {
                if (key == ConsoleKey.F4)
                    f.DeadTarget(892);
                if (key == ConsoleKey.F3)
                {
                    f.Base.Player.Money.ForceUpdate(f.Base.Player.Money.Value + 1);
                    f.Base.Player.LootEvent.ForceUpdate((int)LootStatus.CLOSED);
                }
            };
            loot.OnEnter();
            Check(state.RecentlyLooted.Contains(892) && state.LootableCorpseCount == 0,
                "Loot reacquires the exact corpse through the last-target binding after it disappears");

            f.Base.SetTarget(893, true, true);
            Call(agent, "ObserveCorpseTarget", true, true);
            f.Base.SetTarget(0, false, false);
            f.Base.Provider.Data[99] = (7 << 20) | (3 << 10);
            f.Base.Provider.Data[98] = 894;
            f.Base.CombatLog.Update(f.Base.Provider);
            Call(agent, "DrainCorpses");
            Check(routeInfo.PoiList.Count == 2, "An addon report for a different GUID cannot queue a corpse");

            f.Base.Provider.Data[98] = 893;
            f.Base.CombatLog.Update(f.Base.Provider);
            f.Base.CombatLog.Update(f.Base.Provider);
            Call(agent, "DrainCorpses");
            Check(stats.Kills == 2 && routeInfo.PoiList.Count == 3 &&
                ((CorpseEvent)Call(loot, "GetClosestCorpse")).PackedGuid == 893,
                "An addon report for the recently engaged GUID queues one corpse without experience or kill credit");

            f.Base.CombatLog.DeadGuid.ForceUpdate(893);
            credit();
            Call(agent, "DrainCorpses");
            Check(stats.Kills == 3 && routeInfo.PoiList.Count == 3,
                "Normal kill credit still counts after an addon report without adding another corpse");
        }
        finally
        {
            f.Base.CombatLog.KillCredit -= credit;
            f.Base.CombatLog.TargetDeathObserved -= observed;
            f.Base.CombatLog.TargetCorpseReported -= reported;
            f.Base.Provider.Data[98] = 0;
            f.Base.Provider.Data[99] = 0;
        }
    }

    private static void EmptyMeshRoute(Fixture f)
    {
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        StopMoving stop = new(f.Base.ProcessInput, f.Base.Player, session, f.Base.Bits);
        StuckDetector stuck = new(NullLogger<StuckDetector>.Instance, f.Base.Input, f.Base.Bits, f.Base.Player, null, stop, f.Recorder);
        EmptyPather pather = new();
        Navigation nav = new(NullLogger<Navigation>.Instance, session, f.Direction, f.Base.Input, f.Base.Player,
            f.Base.Bits, stop, stuck, pather, null, f.Base.Config, null, Options.Create(new SplineFollowerOptions()), f.Recorder);
        try
        {
            f.Base.Provider.Data[9] = 0; f.Base.Bits.Update(f.Base.Provider);
            Vector3 start = f.Base.Player.WorldPos, end = start + new Vector3(4, 0, 0);
            nav.SetWayPoints([end]);
            int failures = 0; nav.OnNoPathFound += () => failures++;
            nav.Update();
            Check(pather.Called.Wait(1000), "Even a four-yard mesh hop is queried rather than blindly walked");
            Type request = typeof(Navigation).Assembly.GetType("Core.Goals.PathRequest");
            Type result = typeof(Navigation).Assembly.GetType("Core.Goals.PathResult");
            object req = Activator.CreateInstance(request, [f.Area.UIMapId, false, start, end, 4f, null]);
            object empty = Activator.CreateInstance(result, [req, Array.Empty<Vector3>(), null]);
            Call(nav, "PathCalculatedCallback", empty);
            Check(!nav.HasNext() && failures == 0, "A short unreachable mesh route is not turned into a straight route");
            Call(nav, "PathCalculatedCallback", empty); Call(nav, "PathCalculatedCallback", empty);
            Check(!nav.HasNext() && failures == 1 && (bool)Get(nav, "routeBlocked"),
                "Repeated empty mesh routes report failure without invoking blind unstuck movement");
            nav.Resume();
            Check(!(bool)Get(nav, "routeBlocked") && (int)Get(nav, "failedAttempt") == 0,
                "Explicit resume clears a recoverable failure and starts a new query budget");
            nav.SetWorldWayPoints([end, end + new Vector3(10, 0, 0)]);
            Set(nav, "failedAttempt", 3);
            nav.SkipCurrentWaypoint();
            Check((int)Get(nav, "failedAttempt") == 0,
                "Skipping one failed anchor cannot spend the next anchor's retry budget");

            Vector3 nearOrigin = new(20, 30, 50);
            nav.SetWorldWayPoints([nearOrigin]);
            Check(nav.TotalRoute.Contains(nearOrigin),
                "World coordinates inside the map-percent numeric range are not converted a second time");
            nav.SetWayPoints([nearOrigin, new(400, 500, 50)]);
            Check(nav.TotalRoute.Contains(nearOrigin),
                "Untyped legacy paths classify the entire coordinate batch rather than each point");
            Vector3 mapEdge = new(-1, 101, 0);
            nav.SetMapWayPoints([mapEdge]);
            Check(nav.TotalRoute.Contains(WorldMapAreaDB.ToWorld_FlipXY(mapEdge, f.Area)),
                "Explicit map points just outside a zone still use the zone transform");

            Vector3[] anchors = [new(300, 200, 50), new(400, 200, 60)];
            nav.SetWorldWayPoints(anchors);
            nav.Pause(); nav.Resume();
            Check(nav.TotalRoute.SequenceEqual(anchors),
                "Resuming a mesh route preserves its authored positions and heights instead of projecting a chord");
            int mapId = f.Base.Player.MapId;
            Set(f.Base.Player, "<MapId>k__BackingField", mapId + 1);
            bool rejectedOtherMap = false;
            try { nav.Update(); }
            catch (InvalidOperationException) { rejectedOtherMap = true; }
            finally { Set(f.Base.Player, "<MapId>k__BackingField", mapId); }
            Check(rejectedOtherMap, "A route from another continent cannot be followed after a map transition");
        }
        finally
        {
            session.Cancel(); nav.Dispose();
            Check(((Thread)Get(nav, "pathfinderThread")).Join(1000), "Navigation test worker exits cleanly");
            pather.Called.Dispose();
        }
    }

    private static void SplineInputOwnership(Fixture f)
    {
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        StopMoving stop = new(f.Base.ProcessInput, f.Base.Player, session, f.Base.Bits);
        StuckDetector stuck = new(NullLogger<StuckDetector>.Instance, f.Base.Input, f.Base.Bits, f.Base.Player, null, stop, f.Recorder);
        EmptyPather pather = new();
        Navigation nav = new(NullLogger<Navigation>.Instance, session, f.Direction, f.Base.Input, f.Base.Player,
            f.Base.Bits, stop, stuck, pather, null, f.Base.Config, null,
            Options.Create(new SplineFollowerOptions { Enabled = true }), f.Recorder);
        try
        {
            f.Base.Provider.Data[3] = 0;
            f.Base.Provider.Data[111] = 700_000;
            f.Base.Provider.Data[9] = 0;
            f.Base.Bits.Update(f.Base.Provider);
            f.Base.Config.Jump.ConsoleKey = ConsoleKey.Spacebar;
            f.Base.Config.Jump.Cooldown = 0;
            f.Base.Config.Jump.ResetCooldown();
            f.Base.Backend.OnPress = _ => { };
            f.Base.Input.Reset();
            Vector3 start = f.Base.Player.WorldPos;
            Vector3[] points = Enumerable.Range(0, 81).Select(i => start + new Vector3(i*0.5f,0,0)).ToArray();
            nav.SetWorldWayPoints([points[^1]]);
            ((SplineFollowerCore)Get(nav, "spline")).SetPath(points, 7);
            Stack<Vector3> route = (Stack<Vector3>)Get(nav, "routeToNextWaypoint");
            for(int i=points.Length-1;i>=0;i--) route.Push(points[i]);
            stuck.SetTargetLocation(points[10]);
            Set(nav, "<LastActive>k__BackingField", DateTime.UtcNow);
            Call(nav, "SplineUpdate", CancellationToken.None);
            f.Base.Backend.Pressed.Clear(); f.Base.Backend.States.Clear();
            // Frames may briefly report stationary immediately after a pivot
            // or forward command. The recovery grace must retain spline input.
            for(int i=0;i<10;i++) Call(nav, "SplineUpdate", CancellationToken.None);
            Check(f.Base.Backend.Pressed.Count == 0,
                "Stationary feedback inside the recovery interval cannot inject repeated jumps into spline control");
            Check(f.Base.Backend.States.Count(state => state.Key == f.Base.Input.ForwardKey && state.Down) == 0,
                "An unchanged forward hold is not resent on every spline frame");
            Set(stuck, "attemptTime", Stopwatch.GetTimestamp() - (long)(2.1*Stopwatch.Frequency));
            Call(nav, "SplineUpdate", CancellationToken.None);
            Check(stuck.AttemptCount == 1 && f.Base.Backend.Pressed.Count == 1,
                "A genuinely stalled spline still invokes one recovery attempt after its interval");
            stuck.Reset(); f.Base.Backend.Pressed.Clear();
            stuck.Update();
            Check(f.Base.Backend.Pressed.Count == 0,
                "The stuck detector's cooldown is quiet even when called directly");
            Set(nav, "brakeSinceMs", Environment.TickCount64-10_000);
            nav.SetWorldWayPoints([points[^1]]);
            Check((long)Get(nav, "brakeSinceMs") == 0,
                "Replacing a path starts a fresh pivot grace instead of inheriting an expired brake");
        }
        finally
        {
            session.Cancel(); nav.Dispose();
            ((Thread)Get(nav, "pathfinderThread")).Join(1000);
            pather.Called.Dispose();
        }
    }

    private static void SplineArrivalRequiresPosition()
    {
        Vector3[] path = Enumerable.Range(0, 41).Select(i => new Vector3(200+i*2.5f,200,10)).ToArray();
        foreach (bool falling in new[] { false, true })
        {
            SplineFollowerCore follower = new(new SplineFollowerOptions());
            follower.SetPath(path, 7);
            for (int i = 0; i <= 19; i++)
                follower.Tick(new(new(200+i*5,200),10,MathF.PI,7,false,false,true,i*700),1);
            SplineCommand afterDisplacement = follower.Tick(new(new(300,250),10,MathF.PI,7,false,falling,true,14000),1);
            Check(afterDisplacement.Status != SplineStatus.Completed,
                "Projecting onto the end after a knockback cannot complete a route fifty yards away");
        }
    }

    private static void RouteMapIdentity(Fixture f)
    {
        WorldMapAreaDB maps = (WorldMapAreaDB)Get(f.Base.Player, "worldMapAreaDB");
        PathSettings route = new() { UIMapId = f.Area.UIMapId, Path = [new(20,30,5)] };
        RecordInt clock = new(0); clock.ForceUpdate(1);
        route.Init(clock, f.Base.Player, 0);
        route.ConvertToWorldCoords(NullLogger.Instance, maps);
        Vector3 world = route.Path[0];
        route.ConvertToWorldCoords(NullLogger.Instance, maps);
        Check(route.Path[0] == world, "Reinitializing a route cannot convert its world coordinates a second time");
        Vector3 reloaded = new(10,20,6);
        route.Path = [reloaded];
        route.ConvertToWorldCoords(NullLogger.Instance, maps);
        Check(route.Path[0] == WorldMapAreaDB.ToWorld_FlipXY(reloaded, f.Area),
            "Reloading a new map path into the same settings still performs its coordinate conversion");
        int previousMap = f.Base.Player.MapId;
        try
        {
            Set(f.Base.Player, "<MapId>k__BackingField", f.Area.MapID);
            Check(route.CanRun(), "A route can run on the continent its coordinate transform belongs to");
            Set(f.Base.Player, "<MapId>k__BackingField", f.Area.MapID+1);
            Check(!route.CanRun() && route.GetDistanceXYFromPath() == int.MaxValue,
                "A route from another continent is ineligible even before navigation starts");
        }
        finally { Set(f.Base.Player, "<MapId>k__BackingField", previousMap); }
    }

    private static void WaitingForSpiritRelease(Fixture f)
    {
        using SharedLib.CancellationTokenSource<GoapAgent> session = new();
        StopMoving stop = new(f.Base.ProcessInput, f.Base.Player, session, f.Base.Bits);
        StuckDetector stuck = new(NullLogger<StuckDetector>.Instance, f.Base.Input, f.Base.Bits, f.Base.Player, null, stop, f.Recorder);
        EmptyPather pather = new();
        Navigation nav = new(NullLogger<Navigation>.Instance, session, f.Direction, f.Base.Input, f.Base.Player,
            f.Base.Bits, stop, stuck, pather, null, f.Base.Config, null, Options.Create(new SplineFollowerOptions()), f.Recorder);
        Core.Database.AreaDB area = (Core.Database.AreaDB)RuntimeHelpers.GetUninitializedObject(typeof(Core.Database.AreaDB));
        Core.Database.CreatureDB creatures = (Core.Database.CreatureDB)RuntimeHelpers.GetUninitializedObject(typeof(Core.Database.CreatureDB));
        Set(creatures, "<Entries>k__BackingField", System.Collections.Frozen.FrozenDictionary<int, Creature>.Empty);
        Set(area, "creatures", creatures);
        WalkToCorpseGoal goal = new(NullLogger<WalkToCorpseGoal>.Instance, f.Base.Input, f.Base.Wait,
            f.Base.Player, f.Base.Bits, nav, stop, area);
        try
        {
            f.Base.Provider.Data[8] = 1 << 2;
            f.Base.Provider.Data[9] = 0;
            f.Base.Provider.Data[6] = f.Base.Provider.Data[7] = 0;
            f.Base.Bits.Update(f.Base.Provider);
            f.Base.Backend.Pressed.Clear();
            Stopwatch clock = Stopwatch.StartNew();
            goal.OnEnter();
            Check(clock.ElapsedMilliseconds < 500, "Death entry yields immediately before spirit release");
            Set(goal, "onEnterTime", DateTime.UtcNow.AddMinutes(-2));
            for (int i = 0; i < 10; i++) goal.Update();
            Check(!nav.HasWaypoint() && f.Base.Backend.Pressed.Count == 0 && !(bool)Get(goal, "routeReady"),
                "Waiting beyond thirty seconds cannot start corpse navigation, jump, or invoke resurrection input");
            goal.OnGoapEvent(new PauseEvent());
            goal.OnGoapEvent(new ResumeEvent());
            Check(!nav.HasWaypoint(), "Pause and resume preserve the pending spirit release wait");
            f.Base.Provider.Data[8] = 0;
            f.Base.Provider.Data[6] = f.Base.Provider.Data[7] = 8_000_000;
            f.Base.Bits.Update(f.Base.Provider);
            goal.Update();
            Check(!nav.HasWaypoint(), "Resurrection while waiting cannot initialize a stale corpse route");
            f.Base.Provider.Data[8] = 1 << 2;
            f.Base.Provider.Data[9] = 1 << 1; // corpse already in retrieval range: no path query/input needed
            f.Base.Bits.Update(f.Base.Provider);
            goal.Update();
            Check((bool)Get(goal, "routeReady") && nav.TotalRoute.Length == 1,
                "Published corpse coordinates initialize the route on a later tick");
            goal.OnGoapEvent(new AbortEvent());
            Check(!(bool)Get(nav, "active"), "Death navigation honors session abort");
        }
        finally
        {
            session.Cancel(); goal.Dispose();
            Check(((Thread)Get(nav, "pathfinderThread")).Join(1000), "Death navigation regression worker exits");
            pather.Called.Dispose();
        }
    }

    private sealed class Fixture : IDisposable
    {
        public Test_CombatRecovery.Fixture Base { get; } = new();
        public TrainingRecorder Recorder { get; } = new(new TrainingCollectionSettings());
        public WorldMapArea Area { get; } = new() { MapID = 1, UIMapId = 100, AreaID = 215, AreaName = "Fixture", Continent = "Kalimdor", LocTop = 200, LocBottom = 1200, LocLeft = 200, LocRight = 1200 };
        public PlayerDirection Direction { get; }
        private readonly string root = Path.Combine(Path.GetTempPath(), "wow-corpse-test-" + Guid.NewGuid().ToString("N"));
        private readonly SharedLib.CancellationTokenSource<GoapAgent> session = new();
        private readonly CancellationTokenSource stopping = new();
        private readonly FakeScreen screen = new();
        private readonly NpcResetEvent reset = new();
        private readonly NpcNameTargeting targeting;
        private readonly BagReader bags;
        public Fixture()
        {
            string dbc = Path.Combine(root, "dbc", "forever"); Directory.CreateDirectory(dbc);
            File.WriteAllText(Path.Combine(dbc, "WorldMapArea.json"), Newtonsoft.Json.JsonConvert.SerializeObject(new[] { Area }));
            WorldMapAreaDB db = new(new DataConfig { Root = root, Exp = "forever" });
            Set(Base.Player, "worldMapAreaDB", db); Set(Base.Player, "<WorldMapArea>k__BackingField", Area);
            Base.Player.UIMapId.ForceUpdate(Area.UIMapId);
            Base.Config.KeyboardOnly = true; Base.Config.Loot = true;
            Base.Config.Interact.ConsoleKey = ConsoleKey.F3;
            Base.Config.TargetLastTarget.ConsoleKey = ConsoleKey.F4;
            Direction = new(NullLogger<PlayerDirection>.Instance, session, Base.Input, Base.Player);
            NpcNameFinder finder = new(NullLogger.Instance, screen, reset, new EmptySegments());
            targeting = (NpcNameTargeting)RuntimeHelpers.GetUninitializedObject(typeof(NpcNameTargeting));
            Set(targeting, "npcNameFinder", finder); Set(targeting, "screen", screen);
            bags = (BagReader)RuntimeHelpers.GetUninitializedObject(typeof(BagReader));
            Set(bags, "<Bags>k__BackingField", Enumerable.Range(0, 5).Select(_ => new Bag { FreeSlot = 10 }).ToArray());
        }
        public CorpseEvent Corpse(int guid, float offset) => new(new(offset, offset, 0), 1, 0, Base.Player.MapPos, guid);
        public BagReader Bags => bags;
        public LootGoal Loot(GoapAgentState state, ILogger<LootGoal> log = null) => new(log ?? NullLogger<LootGoal>.Instance, Base.Input, Base.Wait, Base.Player,
            null, bags, new StopMoving(Base.ProcessInput, Base.Player, session, Base.Bits), Base.Bits, Base.Config,
            targeting, Direction, state, Base.CombatLog, stopping, Recorder);
        public void DeadTarget(int guid)
        {
            Base.SetTarget(guid, true, false); Base.Provider.Data[8] |= 1 << 1;
            Base.Provider.Data[49] = 5000; Base.Bits.Update(Base.Provider);
            Base.Player.LootEvent.ForceUpdate((int)LootStatus.CORPSE);
        }
        public void Dispose()
        {
            Base.Dispose(); Recorder.Dispose(); stopping.Dispose(); session.Dispose(); reset.Dispose(); screen.Dispose();
            Directory.Delete(root, true);
        }
    }
    private sealed class EmptyPather : IPPather
    {
        public ManualResetEventSlim Called { get; } = new(false);
        public bool PathsAreSmoothed => true;
        public Vector3[] FindWorldRoute(int map, bool indoors, Vector3 a, Vector3 b) { Called.Set(); return []; }
        public Vector3[] FindMapRoute(int map, Vector3 a, Vector3 b) => [];
        public ValueTask DrawLines(List<LineArgs> lines) => ValueTask.CompletedTask;
        public ValueTask DrawSphere(SphereArgs args) => ValueTask.CompletedTask;
    }
    private sealed class EmptySegments : INpcLineSegmentProvider
    {
        public ReadOnlySpan<LineSegment> GetLineSegments(Rectangle area, float minLength, float minEndLength) => [];
    }
    private sealed class FakeScreen : IWowScreen
    {
        public bool Enabled { get; set; }
        public bool MinimapEnabled { get; set; }
        public bool EnablePostProcess { get; set; }
        public Image<Bgra32> ScreenImage { get; } = new(100, 100);
        public Image<Bgra32> MiniMapImage => ScreenImage;
        public Rectangle ScreenRect => new(0, 0, 100, 100);
        public Rectangle MiniMapRect => ScreenRect;
        public MinimapSettings MinimapSettings => default;
        public event Action OnChanged { add { } remove { } }
        public void GetPosition(ref Point p) { }
        public void GetRectangle(out Rectangle rect) => rect = ScreenRect;
        public void Update() { }
        public void PostProcess() { }
        public void Dispose() => ScreenImage.Dispose();
    }
    private static object Get(object obj, string field) => obj.GetType().GetField(field, Private).GetValue(obj);
    private static void Set(object obj, string field, object value) => obj.GetType().GetField(field, Private).SetValue(obj, value);
    private static object Call(object obj, string method, params object[] args)
    {
        try { return obj.GetType().GetMethod(method, Private).Invoke(obj, args); }
        catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
    }
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
}
