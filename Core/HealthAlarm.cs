using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Core;

/// <summary>Persistent, immediately applied host-wide alarm switch.</summary>
public abstract class AlarmSettings
{
    private readonly string path;
    private readonly object writeLock = new();
    private int enabled;

    protected AlarmSettings(string path, bool enabledByDefault)
    {
        this.path = path;
        enabled = enabledByDefault ? 1 : 0;
        try
        {
            if (File.Exists(path))
                enabled = JsonSerializer.Deserialize<bool>(File.ReadAllText(path)) ? 1 : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public bool Enabled => Volatile.Read(ref enabled) != 0;

    public void SetEnabled(bool value)
    {
        lock (writeLock)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(value));
                File.Move(temporary, path, true);
                Volatile.Write(ref enabled, value ? 1 : 0);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}

public sealed class HealthAlarmSettings(string path) : AlarmSettings(path, enabledByDefault: false);

public static class HealthAlarm
{
    // One shared sound stream: whichever unit is in more danger sets the pace.
    public static int? IntervalMilliseconds(double? playerPercent, double? petPercent)
    {
        int? player = Interval(playerPercent, 50);
        int? pet = Interval(petPercent, 100.0 / 3);
        return player is null ? pet : pet is null ? player : Math.Min(player.Value, pet.Value);
    }

    private static int? Interval(double? percent, double threshold)
    {
        if (percent is null || percent < 0 || percent >= threshold) return null;
        return 160 + (int)(1040 * Math.Clamp(percent.Value / threshold, 0, 1));
    }
}
