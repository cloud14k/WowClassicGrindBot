using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.PixelFormats;

namespace Core;

/// <summary>Reads an estimated fraction from the interior of a visible probe bar.</summary>
public static class ProbeBarReader
{
    public enum BarColor { Health, Power, Target }

    public static bool TryRead(Image<Bgra32> image, Rectangle interior, BarColor color,
        out float fraction)
    {
        fraction = 0;
        if (interior.Width < 2 || interior.Height < 1 || interior.X < 0 || interior.Y < 0 ||
            interior.Right > image.Width || interior.Bottom > image.Height)
            return false;

        int filled = 0, invalid = 0;
        bool sawEmpty = false;
        for (int x = interior.Left; x < interior.Right; x++)
        {
            int colorCount = 0, backgroundCount = 0;
            for (int y = interior.Top; y < interior.Bottom; y++)
            {
                Bgra32 pixel = image.DangerousGetPixelRowMemory(y).Span[x];
                if (Matches(pixel, color)) colorCount++;
                if (Background(pixel)) backgroundCount++;
            }

            if (colorCount * 2 >= interior.Height)
            {
                if (sawEmpty) return false;
                filled++;
            }
            else if (backgroundCount * 2 >= interior.Height)
            {
                sawEmpty = true;
            }
            else
            {
                invalid++;
            }
        }
        if (invalid > System.Math.Max(2, interior.Width / 100)) return false;
        fraction = (float)filled / interior.Width;
        return true;
    }

    private static bool Matches(Bgra32 p, BarColor color) => color switch
    {
        BarColor.Health => p.G > 120 && p.G > p.R * 1.5 && p.G > p.B * 1.4,
        BarColor.Power => p.B > 130 && p.B > p.R * 1.5 && p.B > p.G * 1.3,
        BarColor.Target => p.R > 130 && p.R > p.G * 1.7 && p.R > p.B * 1.7,
        _ => false
    };

    private static bool Background(Bgra32 p) => p.R >= 20 && p.R <= 55 &&
        System.Math.Max(System.Math.Max(p.R, p.G), p.B) -
        System.Math.Min(System.Math.Min(p.R, p.G), p.B) <= 5;
}
