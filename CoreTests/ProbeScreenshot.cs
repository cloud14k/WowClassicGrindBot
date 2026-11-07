using System;
using System.Globalization;
using Core;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace CoreTests;

internal static class ProbeScreenshot
{
    public static void Run(string[] args)
    {
        if (args.Length != 13)
            throw new ArgumentException("Usage: probe-screenshot IMAGE HP_X HP_Y HP_W HP_H POWER_X POWER_Y POWER_W POWER_H TARGET_X TARGET_Y TARGET_W TARGET_H");

        using Image<Bgra32> image = Image.Load<Bgra32>(args[0]);
        Console.WriteLine($"Image: {image.Width}x{image.Height}; values are estimates, not fresh or target-validated.");
        var colors = new[] { ProbeBarReader.BarColor.Health, ProbeBarReader.BarColor.Power, ProbeBarReader.BarColor.Target };
        bool allValid = true;
        for (int i = 0; i < colors.Length; i++)
        {
            int offset = 1 + i * 4;
            Rectangle rect = new(int.Parse(args[offset], CultureInfo.InvariantCulture),
                int.Parse(args[offset + 1], CultureInfo.InvariantCulture),
                int.Parse(args[offset + 2], CultureInfo.InvariantCulture),
                int.Parse(args[offset + 3], CultureInfo.InvariantCulture));
            if (ProbeBarReader.TryRead(image, rect, colors[i], out float value))
                Console.WriteLine($"{colors[i]}: {value * 100:F1}% (unverified)");
            else
            {
                allValid = false;
                Console.WriteLine($"{colors[i]}: unknown (invalid rectangle or bar)");
            }
        }
        if (!allValid) Environment.ExitCode = 1;
    }
}
