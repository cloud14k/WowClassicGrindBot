using System;
using System.Diagnostics;
using Core;
using Game;
using SharedLib;
using SixLabors.ImageSharp.Advanced;

namespace CoreTests;

/// <summary>Move-only data; never asserts AddonReader.DataReady for restricted frames.</summary>
internal sealed class MovePositionGate(IWowScreen screen, IAddonDataProvider provider,
    AddonReader addon, PlayerReader player, AddonBits bits, WorldMapAreaDB maps, DataFrame[] frames)
{
    private int lastClock = -1;
    private long lastAdvance;
    private int advances;

    public bool Update(out string error)
    {
        screen.Update();
        var image = screen.ScreenImage;
        if (frames.Length < 113 || (uint)frames[0].X >= image.Width || (uint)frames[0].Y >= image.Height ||
            (uint)frames[^1].X >= image.Width || (uint)frames[^1].Y >= image.Height)
        {
            error = "Invalid frame configuration or capture bounds.";
            return false;
        }
        foreach (DataFrame frame in frames)
        {
            if ((uint)frame.X >= image.Width || (uint)frame.Y >= image.Height || (uint)frame.Index >= frames.Length)
            {
                error = "Frame coordinates or indices are invalid.";
                return false;
            }
        }
        var first = image.DangerousGetPixelRowMemory(frames[0].Y).Span[frames[0].X];
        var last = image.DangerousGetPixelRowMemory(frames[^1].Y).Span[frames[^1].X];
        if ((first.R | first.G | first.B) != 0 || ((last.R << 16) | (last.G << 8) | last.B) != 2000001)
        {
            error = "Invalid addon frame marker.";
            return false;
        }
        addon.Update();
        int clock = provider.GetInt(frames.Length - 2);
        if (clock > 0 && clock != lastClock)
        {
            if (lastClock >= 0 && clock <= lastClock)
            {
                error = "Addon clock reset during movement.";
                return false;
            }
            if (lastClock >= 0) advances++;
            lastClock = clock;
            lastAdvance = Stopwatch.GetTimestamp();
        }
        if (advances == 0 || Stopwatch.GetElapsedTime(lastAdvance).TotalMilliseconds > 1000)
        {
            error = "Addon frame clock has not advanced or is stale.";
            return false;
        }
        int id = provider.GetInt(4);
        float x = provider.GetFixed24(1), y = provider.GetFixed24(2), direction = provider.GetFixed20(3);
        if (provider.GetInt(1) == 16777215 || provider.GetInt(2) == 16777215 ||
            provider.GetInt(3) == 16777215 || x is < 0 or > 100 || y is < 0 or > 100 ||
            direction is < 0 or > 6.284f || !maps.TryGet(id, out _))
        {
            error = $"Position or map unavailable (UIMapId={id}).";
            return false;
        }
        if (provider.GetInt(8) == 16777215 || provider.GetInt(9) == 16777215 ||
            provider.GetInt(111) <= 0 || provider.GetInt(111) == 16777215)
        {
            error = "Movement state or running speed is unavailable.";
            return false;
        }
        bits.Update(provider);
        if (bits.Dead() || bits.Combat() || bits.Falling() || bits.Flying() || bits.OnTaxi() || bits.Swimming() || bits.Mounted() || bits.Indoors() || bits.GameMenuWindowShown() || bits.ChatInputIsVisible())
        {
            error = "Player is in combat, dead, falling, flying, mounted, swimming, indoors, on a taxi, or has a menu/chat open.";
            return false;
        }
        player.UpdatePositionIdentity(provider);
        error = string.Empty;
        return true;
    }
}
