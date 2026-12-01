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
    private sealed class Calibration(ProbeLayout? layout)
    {
        public ProbeLayout? Layout { get; } = layout;
        public long NextLayoutScan { get; set; }
    }
    private sealed record Sample(Calibration Calibration, ProbeObservation Observation);
    private Calibration? calibration;
    private Sample? observation;
    private Calibration? lastCalibration;
    private int? targetGuid;
    private long targetSince;
    private bool petPresent;
    private long petSince;
    private long lastCapture;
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

    public void Configure(ProbeLayout? value, bool discover = false)
    {
        Volatile.Write(ref calibration, value.HasValue || discover ? new Calibration(value) : null);
    }

    public void Update(Image<Bgra32> image, ReadOnlySpan<DataFrame> frames)
    {
        Calibration? active = Volatile.Read(ref calibration);
        if (active == null) return;

        long now = Stopwatch.GetTimestamp();
        ProbeLayout current = active.Layout.GetValueOrDefault();
        float? health = Read(image, current.Health, ProbeBarReader.BarColor.Health);
        float? power = Read(image, current.Power, ProbeBarReader.BarColor.Power);

        // Only player bars can trigger a layout search. Hidden or obstructed
        // target and pet bars must never discard valid player readings.
        if ((!health.HasValue || !power.HasValue) && now >= active.NextLayoutScan)
        {
            active.NextLayoutScan = now + LayoutScanIntervalTicks;
            if (ProbeLayout.TryRelocate(image, active.Layout, out ProbeLayout moved))
            {
                Calibration replacement = new(moved) { NextLayoutScan = active.NextLayoutScan };
                // Do not overwrite a new configuration applied while scanning.
                if (!ReferenceEquals(Interlocked.CompareExchange(ref calibration, replacement, active), active))
                    return;
                active = replacement;
                current = moved;
                health = Read(image, current.Health, ProbeBarReader.BarColor.Health);
                power = Read(image, current.Power, ProbeBarReader.BarColor.Power);
            }
        }

        if (!health.HasValue || !power.HasValue)
        {
            petPresent = false;
            targetGuid = null;
            Volatile.Write(ref observation, new Sample(active, new ProbeObservation(now, health, power, null)));
            return;
        }

        if (!ReferenceEquals(active, lastCalibration))
        {
            targetGuid = null;
            targetSince = 0;
            petPresent = false;
            lastCapture = 0;
            lastCalibration = active;
        }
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
        int spacing = current.Power.Y - current.Health.Y;
        float? target = identity.HasValue && Stopwatch.GetElapsedTime(targetSince, now) >= TimeSpan.FromMilliseconds(150)
            ? ReadOptional(image, current, current.Target, 1, spacing, ProbeBarReader.BarColor.Target) : null;
        bool hasPet = ReadPetPresence(image, frames);
        if (hasPet != petPresent)
        {
            petPresent = hasPet;
            petSince = now;
        }
        float? pet = hasPet && Stopwatch.GetElapsedTime(petSince, now) >= TimeSpan.FromMilliseconds(150)
            ? ReadOptional(image, current, current.Pet, 2, spacing, ProbeBarReader.BarColor.Health) : null;
        Volatile.Write(ref observation, new Sample(active,
            new ProbeObservation(now, health, power, target, target.HasValue ? identity : null, pet)));
    }

    private static float? ReadOptional(Image<Bgra32> image, ProbeLayout layout, Rectangle calibrated,
        int rowsAfterPower, int spacing, ProbeBarReader.BarColor color)
    {
        if (calibrated != default)
            return Read(image, calibrated, color);

        int expectedY = layout.Power.Y + rowsAfterPower * spacing;
        int tolerance = rowsAfterPower * ProbeLayout.RowTolerance;
        for (int offset = 0; offset <= tolerance; offset++)
        {
            float? value = Read(image, new(layout.Power.X, expectedY - offset, layout.Power.Width, 1), color);
            if (value.HasValue) return value;
            if (offset == 0) continue;
            value = Read(image, new(layout.Power.X, expectedY + offset, layout.Power.Width, 1), color);
            if (value.HasValue) return value;
        }
        return null;
    }

    private static bool ReadPetPresence(Image<Bgra32> image, ReadOnlySpan<DataFrame> frames) =>
        FrameConfigMeta.SupportsCellCount(frames.Length) && frames[0].Index == 0 &&
        frames[8].Index == 8 && frames[^1].Index == frames.Length - 1 &&
        ReadCell(image, frames[0], out int first) && first == 0 &&
        ReadCell(image, frames[^1], out int last) && last == 2000001 &&
        ReadCell(image, frames[8], out int bits) && (bits & (1 << 6)) != 0;

    private static int? ReadTargetIdentity(Image<Bgra32> image, ReadOnlySpan<DataFrame> frames)
    {
        if (!FrameConfigMeta.SupportsCellCount(frames.Length) || frames[0].Index != 0 || frames[8].Index != 8 ||
            frames[57].Index != 57 || frames[^1].Index != frames.Length - 1) return null;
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
        if (rect.Width < 2 || rect.X < 1 || rect.Right >= image.Width || rect.Y < 0 || rect.Y >= image.Height)
            return false;
        Bgra32 left = image[rect.X - 1, rect.Y], right = image[rect.Right, rect.Y];
        return ProbeLayout.IsLeftMarker(left) && ProbeLayout.IsRightMarker(right);
    }
}
