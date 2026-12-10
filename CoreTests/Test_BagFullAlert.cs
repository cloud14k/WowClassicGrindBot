using Core;
using Core.Database;

using System;
using System.IO;

namespace CoreTests;

internal static class Test_BagFullAlert
{
    public static void Run()
    {
        CheckAlertTransitions();

        DirectoryInfo directory = Directory.CreateTempSubdirectory("bag-full-alert-");
        try
        {
            DataConfig config = new() { Root = directory.FullName };
            Directory.CreateDirectory(config.ExpDbc);
            foreach (string file in new[] { "items.json", "foods.json", "waters.json" })
                File.WriteAllText(Path.Combine(config.ExpDbc, file), "[]");

            ItemDB items = new(config, null);
            using BagReader bags = new(items, new EquipmentReader(items));
            using NullAddonDataProvider cells = new(120);
            void Read(int capacity)
            {
                cells.Data[20] = capacity;
                bags.Update(cells);
            }

            Check(bags.GeneralFreeSlots is null, "initial capacity is unknown");
            Read(16);
            Check(bags.GeneralFreeSlots is null, "a full backpack alone is inconclusive");
            Read(1_106_008); // Quiver with six empty slots.
            Read(200_000);
            Read(300_000);
            Read(400_000);
            Check(bags.GeneralFreeSlots == 0, "specialty space does not count as general space");
            Read(1_016);
            Check(bags.GeneralFreeSlots == 1, "legacy updates release the alert");

            bags.Reset();
            Check(bags.GeneralFreeSlots is null, "refresh invalidates capacity");
            Read(15_900_000);
            Check(bags.GeneralFreeSlots == 0, "aggregate handles late capture of a full bag");
            Read(15_900_003);
            Check(bags.GeneralFreeSlots == 3, "aggregate reports available space");
            Read(15_900_500);
            Read(16);
            Check(bags.GeneralFreeSlots is null, "missing aggregate capacity does not fall back to stale bags");

            string path = Path.Combine(directory.FullName, "bag-full-alarm.json");
            BagFullAlarmSettings settings = new(path);
            Check(settings.Enabled, "sound is on by default");
            settings.SetEnabled(false);
            Check(!settings.Enabled && !new BagFullAlarmSettings(path).Enabled, "sound can be disabled and stays off");
        }
        finally { directory.Delete(recursive: true); }

        Console.WriteLine("Bag full alert tests passed.");
    }

    private static void CheckAlertTransitions()
    {
        BagFullAlert alert = new();
        Check(!alert.Observe(null, 0) && !alert.IsVisible, "unknown data stays quiet");
        alert.Observe(0, 100);
        Check(!alert.Observe(0, 599) && !alert.IsVisible, "transient fullness stays quiet");
        Check(!alert.TryScheduleSound(599), "unconfirmed fullness never sounds");
        Check(alert.Observe(0, 600) && alert.IsVisible && alert.TryScheduleSound(600), "confirmed fullness displays and sounds immediately");
        alert.Observe(1, 800);
        Check(!alert.Observe(0, 900) && alert.IsVisible, "temporary space during a transfer does not rearm");
        Check(!alert.Observe(null, 1000) && !alert.IsVisible, "stale data hides the warning");
        alert.Observe(0, 1100);
        Check(!alert.Observe(0, 1600) && alert.IsVisible && !alert.TryScheduleSound(1600), "reconnecting full preserves the sound interval");
        Check(!alert.TryScheduleSound(5599) && alert.TryScheduleSound(5600), "repeat is due after exactly five seconds");
        Check(!alert.TryScheduleSound(10599) && alert.TryScheduleSound(10600), "continued fullness repeats every five seconds");
        alert.Observe(1, 10700);
        Check(!alert.Observe(1, 11200) && !alert.IsVisible, "clearing space hides the warning");
        Check(!alert.TryScheduleSound(11200), "available space stops the sound");
        alert.Observe(0, 11300);
        Check(alert.Observe(0, 11800) && alert.IsVisible && alert.TryScheduleSound(11800), "the next full episode sounds immediately");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Bag full alert: " + message);
    }
}
