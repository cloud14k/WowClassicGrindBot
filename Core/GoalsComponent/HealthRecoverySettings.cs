using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Core;

public sealed class HealthRecoverySettings
{
    public sealed record Options(bool WaitForPlayer = true, int PlayerPercent = 80,
        bool WaitForPet = true, int PetPercent = 80);

    private readonly string? path;
    private readonly object saveLock = new();
    private Options current = new();
    public Options Current => Volatile.Read(ref current);

    public HealthRecoverySettings(string? path = null)
    {
        this.path = path;
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Options>(File.ReadAllText(path)) is { } saved &&
                Valid(saved.PlayerPercent) && Valid(saved.PetPercent))
                current = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private static bool Valid(int percent) => percent is >= 0 and <= 99;

    public void Save(bool waitForPlayer, int playerPercent, bool waitForPet, int petPercent)
    {
        if (!Valid(playerPercent) || !Valid(petPercent))
            throw new ArgumentOutOfRangeException(nameof(playerPercent), "Health thresholds must be between 0 and 99.");
        Options updated = new(waitForPlayer, playerPercent, waitForPet, petPercent);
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
                finally { File.Delete(temporary); }
            }
            Volatile.Write(ref current, updated);
        }
    }
}
