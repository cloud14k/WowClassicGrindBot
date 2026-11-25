using Core;
using System;
using System.IO;

namespace CoreTests;

internal static class Test_HealthAlarm
{
    public static void Run()
    {
        Check(HealthAlarm.IntervalMilliseconds(50, null) is null, "player threshold");
        Check(HealthAlarm.IntervalMilliseconds(null, 100.0 / 3) is null, "pet threshold");
        int slow = HealthAlarm.IntervalMilliseconds(49, null)!.Value;
        int fast = HealthAlarm.IntervalMilliseconds(10, null)!.Value;
        int dead = HealthAlarm.IntervalMilliseconds(0, null)!.Value;
        Check(slow > fast && fast > dead, "urgency increases toward death");
        Check(HealthAlarm.IntervalMilliseconds(null, 0) == dead, "pet death");
        Check(HealthAlarm.IntervalMilliseconds(49, 10) == HealthAlarm.IntervalMilliseconds(null, 10), "most urgent unit wins");
        Check(HealthAlarm.IntervalMilliseconds(null, -1) is null, "unknown health is silent");
        string path = Path.Combine(Path.GetTempPath(), "health-alarm-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            HealthAlarmSettings settings = new(path);
            Check(!settings.Enabled, "disabled by default");
            settings.SetEnabled(true);
            Check(new HealthAlarmSettings(path).Enabled, "setting persists");
            settings.SetEnabled(false);
            Check(!new HealthAlarmSettings(path).Enabled, "disable persists");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
        Console.WriteLine("Health alarm tests passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Health alarm: " + message);
    }
}
