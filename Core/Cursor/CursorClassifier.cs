using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

using static WinAPI.NativeMethods;

namespace Core;

public readonly record struct CursorSample(ulong Hash, CursorType Type, double Similarity);

public sealed class CursorClassifier : IDisposable
{
    private const double MinimumSimilarity = 80;
    private const ulong ForeverKillHash = 16208587516100476928;
    private const ulong ForeverLootHash = 17363902109241573376;

    // Rebuilt from the reference captures in Cursors/ using cursor-hash.
    // Rows are in CursorType order, and identical hashes in one row are stored once.
    private static readonly ulong[][] imageHashes =
    [
        [17327666082450636800, 4665762466636897280, 2186180821493494038, 2168166422975754294], // None
        [16208728271408274973, 16208728271408270861],                                          // Kill
        [16206449657020954648, 16493554133265823760],                                          // Loot
        [13901748376454707200],                                                                // Skin
        [13965130540567294982, 13893072946529334276],                                          // Mine
        [14483575814880256032, 13907115062576832512],                                          // Herb
        [17940331267907139584, 17940331276598261760],                                          // Vendor
        [16788537869809489920, 13897578752758519816, 14185844589096599552, 16203597951057002496], // Repair
        [13893076532927934464, 13900043038601523200],                                          // Innkeeper
        [14770925090180439068, 17076768099394133020],                                          // Quest
        [],                                                                                   // Speak (no source image)
        [4665869401553600256]                                                                  // Mail
    ];

    // Preserve compatibility for older clients, including variants without a source image.
    private static readonly ulong[][] legacyHashes =
    [
        [4645529528554094592, 4665762466636896256, 6376251547633783040, 6376251547633783552],                           // None
        [9286546093378506253, 16208728271425048093, 16208728271425052189, 16276563724689350168, 16276563724695641624],  // Kill
        [16205332705670085656, 16495805933079509016, 16283318718186420248, 18012595853599471616],                       // Loot
        [13901748381153107456, 16207591392111181312, 9798142283158525952],                                              // Skin
        [4669700909741929478, 4669700909674820614],                                                                     // Mine
        [4683320813727784960, 4669700909741929478, 4683461550142398464],                                                // Herb
        [17940331276560775168, 17940331276594329600, 17940331276594460672, 18012595827828094976],                       // Vendor
        [16207573517913036808, 4669140166357294088, 14185844589096599552, 16491828335798648832],                        // Repair
        [4667452417086599168, 4676529985085517824],                                                                     // Innkeeper
        [4682718988357606424, 4682718988358655000],                                                                     // Quest
        [108225472810063872],                                                                                           // Speak
        [108227128140922368]                                                                                            // Mail
    ];

    private readonly Bitmap bitmap;
    private readonly Graphics graphics;

    private readonly Bitmap scaledBitmap;
    private readonly Graphics scaledGraphics;

    public CursorClassifier()
    {
        SixLabors.ImageSharp.Size size = GetCursorSize();
        bitmap = new(size.Width, size.Height);
        graphics = Graphics.FromImage(bitmap);

        scaledBitmap = new(8, 8, PixelFormat.Format32bppArgb);
        scaledGraphics = Graphics.FromImage(scaledBitmap);
        scaledGraphics.CompositingQuality = CompositingQuality.HighQuality;
        scaledGraphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
        scaledGraphics.SmoothingMode = SmoothingMode.HighQuality;
    }

    public void Dispose()
    {
        graphics.Dispose();
        bitmap.Dispose();

        scaledGraphics.Dispose();
        scaledBitmap.Dispose();
    }


    public void Classify(out CursorType classification, out double similarity)
    {
        TrySample(out CursorSample sample);
        classification = sample.Type;
        similarity = sample.Similarity;
    }

    public bool TrySample(out CursorSample sample, string? saveDirectory = null)
    {
        sample = default;
        CURSORINFO cursorInfo = new();
        cursorInfo.cbSize = Marshal.SizeOf(cursorInfo);
        if (!GetCursorInfo(ref cursorInfo) ||
            (cursorInfo.flags & CURSOR_SHOWING) == 0 || cursorInfo.hCursor == 0)
            return false;

        graphics.Clear(Color.Transparent);
        nint hdc = graphics.GetHdc();
        try
        {
            if (!DrawIcon(hdc, 0, 0, cursorInfo.hCursor)) return false;
        }
        finally
        {
            graphics.ReleaseHdc(hdc);
        }

        sample = InspectImage(bitmap);
        if (saveDirectory != null)
        {
            string path = Path.Combine(saveDirectory, $"{sample.Hash}.png");
            if (!File.Exists(path))
                bitmap.Save(path, ImageFormat.Png);
        }
        Debug.WriteLine($"[CursorClassifier.Classify] {sample.Hash} - {sample.Type} - {sample.Similarity}");
        return true;
    }

    public CursorSample InspectImage(Bitmap image)
    {
        ulong hash = ImageHashing.AverageHash(image, scaledBitmap, scaledGraphics, out ulong legacyHash);
        // Fuzzy matching these Forever hashes would also match its normal hand cursor.
        if (hash == ForeverKillHash)
            return new(hash, CursorType.Kill, 100);
        if (hash == ForeverLootHash)
            return new(hash, CursorType.Loot, 100);

        (CursorType type, double similarity) = BestMatch(hash, imageHashes, ulong.MaxValue);
        if (similarity < 100)
        {
            (CursorType previousType, double previousSimilarity) = BestMatch(legacyHash, legacyHashes, ~1UL);
            if (previousSimilarity == 100 || similarity == 0)
                (type, similarity) = (previousType, previousSimilarity);
        }
        return new(hash, type, similarity);
    }

    private static (CursorType, double) BestMatch(ulong hash, ulong[][] templates, ulong mask)
    {
        CursorType type = CursorType.None;
        double similarity = 0;
        for (int i = 0; i < templates.Length; i++)
        {
            foreach (ulong template in templates[i])
            {
                double sim = ImageHashing.Similarity(hash & mask, template & mask);
                if (sim > MinimumSimilarity && sim > similarity)
                {
                    type = (CursorType)i;
                    similarity = sim;
                }
            }
        }

        return (type, similarity);
    }
}
