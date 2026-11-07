using System;
using System.Text;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.PixelFormats;

namespace Core;

/// <summary>Reads diagnostic text only from an explicitly invalid addon frame.</summary>
public static class FrameErrorDiagnostic
{
    private const int Signature = 0xD1A600;

    public static string? Read(Image<Bgra32> image, ReadOnlySpan<DataFrame> frames)
    {
        if (frames.Length < 103) return null;
        if (!TryRead(image, frames[0], out int first) || first != 0 ||
            !TryRead(image, frames[^1], out int last) || last != 0 ||
            !TryRead(image, frames[1], out int header)) return null;
        int length = header - Signature;
        if (length < 1 || length > 300) return null;
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i += 3)
        {
            if (!TryRead(image, frames[2 + i / 3], out int value)) return null;
            bytes[i] = (byte)(value >> 16);
            if (i + 1 < length) bytes[i + 1] = (byte)(value >> 8);
            if (i + 2 < length) bytes[i + 2] = (byte)value;
        }
        string message = Encoding.UTF8.GetString(bytes);
        foreach (char c in message)
            if (char.IsControl(c) && c != '\t') return null;
        return message;
    }

    private static bool TryRead(Image<Bgra32> image, DataFrame frame, out int value)
    {
        value = 0;
        if ((uint)frame.X >= image.Width || (uint)frame.Y >= image.Height) return false;
        Bgra32 p = image.DangerousGetPixelRowMemory(frame.Y).Span[frame.X];
        value = (p.R << 16) | (p.G << 8) | p.B;
        return true;
    }
}
