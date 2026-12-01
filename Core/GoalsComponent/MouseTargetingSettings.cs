using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Core;

public sealed class MouseTargetingSettings
{
    public const int DefaultMaxRange = 60;
    public const int MaxSupportedRange = 998;

    public sealed record Options(bool Enabled = true, int MaxRange = DefaultMaxRange);

    private readonly string? path;
    private readonly object saveLock = new();
    private Options current = new();

    public Options Current => Volatile.Read(ref current);

    public MouseTargetingSettings(string? path = null)
    {
        this.path = path;
        try
        {
            if (File.Exists(path) &&
                JsonSerializer.Deserialize<Options>(File.ReadAllText(path)) is { } saved &&
                saved.MaxRange is >= 1 and <= MaxSupportedRange)
            {
                current = saved;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public void Save(bool enabled, int maxRange)
    {
        if (maxRange is < 1 or > MaxSupportedRange)
            throw new ArgumentOutOfRangeException(nameof(maxRange));

        Options updated = new(enabled, maxRange);
        lock (saveLock)
        {
            if (path is not null)
            {
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, JsonSerializer.Serialize(updated));
                    File.Move(temporary, path, overwrite: true);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
            Volatile.Write(ref current, updated);
        }
    }
}
