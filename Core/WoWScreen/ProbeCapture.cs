using System;
using System.Diagnostics;
using System.Threading;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Core;

/// <summary>Fresh visual estimates from the calibrated probe bars.</summary>
public sealed record ProbeObservation(long CapturedAt, float? Health, float? Power, float? Target, int? TargetGuid = null, float? Pet = null);

public interface IProbeCapture
{
    ProbeObservation? ProbeObservation { get; }
    void ConfigureProbe(ProbeLayout? layout);
}

internal sealed class NullProbeCapture : IProbeCapture
{
    public static NullProbeCapture Instance { get; } = new();
    public ProbeObservation? ProbeObservation => null;
    public void ConfigureProbe(ProbeLayout? layout) { }
}

public sealed class ProbeCapture
{
    private sealed record Calibration(ProbeLayout Layout);
    private sealed record Sample(Calibration Calibration, ProbeObservation Observation);
    private Calibration? calibration;
    private Sample? observation;
    private Calibration? lastCalibration;
    private int? targetGuid;
    private long targetSince;
    private bool petPresent;
    private long petSince;
    private long lastCapture;
    private long nextLayoutScan;
    private static readonly long LayoutScanIntervalTicks = Stopwatch.Frequency;
    public bool Enabled => Volatile.Read(ref calibration) != null;
    public ProbeObservation? Observation
    {
        get
        {
            Sample? sample = Volatile.Read(ref observation);
            return sample != null && ReferenceEquals(sample.Calibration, Volatile.Read(ref calibration)) &&
                   Stopwatch.GetElapsedTime(sample.Observation.CapturedAt) < TimeSpan.FromSeconds(1)
                ? sample.Observation : null;
        }
    }

    public void Configure(ProbeLayout? value)
    {
        Volatile.Write(ref calibration, value is { } layout ? new Calibration(layout) : null);
        Volatile.Write(ref observation, null);
        nextLayoutScan = 0;
    }

    public void Update(Image<Bgra32> image, ReadOnlySpan<DataFrame> frames)
    {
        Calibration? active = Volatile.Read(ref calibration);
        if (active == null) return;

        // The probe panel is deliberately draggable. FrameConfig stores its setup
        // position, so detect a move from the colored edge markers and recalibrate
        // at a low rate instead of returning unknown forever at stale coordinates.
        if (!MarkersMatch(image, active.Layout.Health) ||
            !MarkersMatch(image, active.Layout.Power) ||
            !MarkersMatch(image, active.Layout.Target) ||
            (active.Layout.Pet != default && !MarkersMatch(image, active.Layout.Pet)) ||
            (active.Layout.Pet == default && HasPetMarker(image, active.Layout)))
        {
            long scanNow = Stopwatch.GetTimestamp();
            if (scanNow >= nextLayoutScan)
            {
                nextLayoutScan = scanNow + LayoutScanIntervalTicks;
                if (ProbeLayout.TryLocate(image, out ProbeLayout movedLayout))
                {
                    active = new Calibration(movedLayout);
                    Volatile.Write(ref calibration, active);
                }
                else
                {
                    petPresent = false;
                    targetGuid = null;
                    Volatile.Write(ref observation, new Sample(active,
                        new ProbeObservation(scanNow, null, null, null)));
                    return;
                }
            }
            else
            {
                petPresent = false;
                targetGuid = null;
                long retryNow = Stopwatch.GetTimestamp();
                Volatile.Write(ref observation, new Sample(active,
                    new ProbeObservation(retryNow, null, null, null)));
                return;
            }
        }

        if (!ReferenceEquals(active, lastCalibration))
        {
            targetGuid = null;
            targetSince = 0;
            petPresent = false;
            lastCapture = 0;
            lastCalibration = active;
        }
        ProbeLayout current = active.Layout;
        float? health = Read(image, current.Health, ProbeBarReader.BarColor.Health);
        float? power = Read(image, current.Power, ProbeBarReader.BarColor.Power);
        long now = Stopwatch.GetTimestamp();
        if (lastCapture != 0 && Stopwatch.GetElapsedTime(lastCapture, now) >= TimeSpan.FromSeconds(1))
        {
            targetGuid = null;
            petPresent = false;
        }
        lastCapture = now;
        int? identity = ReadTargetIdentity(image, frames);
        if (identity != targetGuid)
        {
            targetGuid = identity;
            targetSince = now;
        }
        float? target = identity.HasValue && Stopwatch.GetElapsedTime(targetSince, now) >= TimeSpan.FromMilliseconds(150)
            ? Read(image, current.Target, ProbeBarReader.BarColor.Target) : null;
        bool hasPet = ReadPetPresence(image, frames);
        if (hasPet != petPresent)
        {
            petPresent = hasPet;
            petSince = now;
        }
        float? pet = hasPet && current.Pet != default &&
            Stopwatch.GetElapsedTime(petSince, now) >= TimeSpan.FromMilliseconds(150)
            ? Read(image, current.Pet, ProbeBarReader.BarColor.Health) : null;
        Volatile.Write(ref observation, new Sample(active,
            new ProbeObservation(now, health, power, target, target.HasValue ? identity : null, pet)));
    }

    private static bool HasPetMarker(Image<Bgra32> image, ProbeLayout layout)
    {
        Rectangle expected = new(layout.Target.X, layout.Target.Y + layout.Target.Y - layout.Power.Y,
            layout.Target.Width, layout.Target.Height);
        return MarkersMatch(image, expected);
    }

    private static bool ReadPetPresence(Image<Bgra32> image, ReadOnlySpan<DataFrame> frames) =>
        frames.Length >= 119 && frames[0].Index == 0 && frames[8].Index == 8 && frames[^1].Index == 118 &&
        ReadCell(image, frames[0], out int first) && first == 0 &&
        ReadCell(image, frames[^1], out int last) && last == 2000001 &&
        ReadCell(image, frames[8], out int bits) && (bits & (1 << 6)) != 0;

    private static int? ReadTargetIdentity(Image<Bgra32> image, ReadOnlySpan<DataFrame> frames)
    {
        if (frames.Length < 119 || frames[0].Index != 0 || frames[8].Index != 8 ||
            frames[57].Index != 57 || frames[^1].Index != 118) return null;
        if (!ReadCell(image, frames[0], out int first) || first != 0 ||
            !ReadCell(image, frames[^1], out int last) || last != 2000001 ||
            !ReadCell(image, frames[8], out int bits) || (bits & (1 << 17)) == 0 ||
            !ReadCell(image, frames[57], out int guid) || guid == 0 || guid == 16777215) return null;
        return guid;
    }

    private static bool ReadCell(Image<Bgra32> image, DataFrame frame, out int value)
    {
        value = 0;
        if ((uint)frame.X >= image.Width || (uint)frame.Y >= image.Height) return false;
        Bgra32 pixel = image[frame.X, frame.Y];
        if (pixel.A != 255) return false;
        value = (pixel.R << 16) | (pixel.G << 8) | pixel.B;
        return true;
    }

    private static float? Read(Image<Bgra32> image, Rectangle rect, ProbeBarReader.BarColor color)
    {
        if (!MarkersMatch(image, rect)) return null;
        return ProbeBarReader.TryRead(image, rect, color, out float fraction) ? fraction : null;
    }

    private static bool MarkersMatch(Image<Bgra32> image, Rectangle rect)
    {
        if (rect.X < 1 || rect.Right >= image.Width || rect.Y < 0 || rect.Y >= image.Height)
            return false;
        Bgra32 left = image[rect.X - 1, rect.Y], right = image[rect.Right, rect.Y];
        return left.R > 180 && left.G < 60 && left.B > 130 &&
               right.R < 60 && right.G > 180 && right.B > 150;
    }
}
