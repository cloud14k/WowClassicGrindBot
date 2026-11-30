using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Core;

/// <summary>
/// Contains a variety of methods useful in generating image hashes for image comparison
/// and recognition.
/// https://github.com/jforshee/ImageHashing
/// Credit for the AverageHash implementation to David Oftedal of the University of Oslo.
/// </summary>
public static class ImageHashing
{
    /// <summary>
    /// Computes the average hash of an image according to the algorithm given by Dr. Neal Krawetz
    /// on his blog: http://www.hackerfactor.com/blog/index.php?/archives/432-Looks-Like-It.html.
    /// </summary>
    /// <param name="image">The image to hash.</param>
    /// <returns>The hash of the image.</returns> 
    [SkipLocalsInit]
    public static unsafe ulong AverageHash(Bitmap image, Bitmap scaled, Graphics g, out ulong legacyHash)
    {
        Rectangle rect = new(0, 0, 8, 8);
        g.Clear(Color.Transparent);
        g.DrawImage(image, rect);

        // Store each pixel's intensity at its actual row and column.
        Span<byte> grayscale = stackalloc byte[64];
        BitmapData data = scaled.LockBits(rect, ImageLockMode.ReadOnly, scaled.PixelFormat);
        try
        {
            for (int y = 0; y < 8; y++)
            {
                byte* row = (byte*)data.Scan0 + y * data.Stride;
                for (int x = 0; x < 8; x++)
                {
                    byte* pixel = row + x * 4;
                    grayscale[y * 8 + x] = (byte)((pixel[0] + pixel[1] + pixel[2]) >> 2);
                }
            }
        }
        finally
        {
            scaled.UnlockBits(data);
        }

        // Old templates without a source bitmap used consecutive pairs of even
        // pixels. The final sample was outside the bitmap. Never read or match it.
        Span<byte> legacy = stackalloc byte[63];
        for (int i = 0; i < legacy.Length; i++)
            legacy[i] = grayscale[i + (i & 1)];
        legacyHash = Hash(legacy);
        return Hash(grayscale);
    }

    private static ulong Hash(ReadOnlySpan<byte> grayscale)
    {
        int sum = 0;
        foreach (byte gray in grayscale) sum += gray;
        int averageValue = sum / grayscale.Length;

        ulong hash = 0;
        for (int i = 0; i < grayscale.Length; i++)
        {
            if (grayscale[i] >= averageValue)
            {
                hash |= 1UL << (63 - i);
            }
        }

        return hash;
    }

    /// <summary>
    /// Returns a percentage-based similarity value between the two given hashes. The higher
    /// the percentage, the closer the hashes are to being identical.
    /// </summary>
    /// <param name="hash1">The first hash.</param>
    /// <param name="hash2">The second hash.</param>
    /// <returns>The similarity percentage.</returns>
    public static double Similarity(ulong hash1, ulong hash2)
    {
        return (64.0 - (uint)BitOperations.PopCount(hash1 ^ hash2)) * 100.0 / 64.0;
    }
}
