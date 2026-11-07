using System;
using System.Diagnostics;
using System.Threading;
using Core;
using Game;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CoreTests;

/// <summary>Read-only live capture; never starts a session or sends input.</summary>
internal static class Test_ProbeWatch
{
    public static void Run(ILogger logger, ILoggerFactory loggerFactory, bool useDxgi)
    {
        if (!GameTestEnvironment.TryCreate(logger, loggerFactory, useDxgi, out var environment, out string reason))
            throw new InvalidOperationException(reason);
        using (environment)
        {
            IWowScreen screen = environment!.Services.GetRequiredService<IWowScreen>();
            if (screen is not IProbeCapture capture)
                throw new InvalidOperationException("Screen capture does not support the probe.");
            screen.Enabled = true;
            Console.WriteLine("PROBE WATCH READY: read-only capture for 60 seconds");
            Stopwatch timer = Stopwatch.StartNew();
            string? previous = null;
            string? previousError = null;
            DataFrame[] frames = FrameConfig.LoadFrames();
            while (timer.Elapsed < TimeSpan.FromSeconds(60) && !environment.Cancellation.IsCancellationRequested)
            {
                screen.Update();
                string? frameError = FrameErrorDiagnostic.Read(screen.ScreenImage, frames);
                if (frameError != previousError)
                {
                    Console.WriteLine($"{timer.Elapsed.TotalSeconds:F1}s frameError={frameError ?? "cleared"}");
                    previousError = frameError;
                }
                ProbeObservation? s = capture.ProbeObservation;
                static string Format(float? v) => v.HasValue ? $"{v.Value * 100:F1}%" : "unknown";
                string frameState = FrameState(screen, frames);
                string text = s == null ? "capture unavailable" :
                    $"health={Format(s.Health)} power={Format(s.Power)} target={Format(s.Target)} targetId={s.TargetGuid?.ToString() ?? "unknown"} frame={frameState}";
                if (text != previous)
                {
                    Console.WriteLine($"{timer.Elapsed.TotalSeconds:F1}s {text}");
                    previous = text;
                }
                Thread.Sleep(100);
            }
            Console.WriteLine("PROBE WATCH DONE");
        }
    }

    private static string FrameState(IWowScreen screen, DataFrame[] frames)
    {
        if (frames.Length < 119) return "uncalibrated";
        var image = screen.ScreenImage;
        static int? Read(SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Bgra32> image, DataFrame frame)
        {
            if ((uint)frame.X >= image.Width || (uint)frame.Y >= image.Height) return null;
            var p = image[frame.X, frame.Y];
            return (p.R << 16) | (p.G << 8) | p.B;
        }
        if (Read(image, frames[0]) != 0 || Read(image, frames[^1]) != 2000001) return "invalid";
        int bits = Read(image, frames[8]) ?? 0;
        int id = Read(image, frames[57]) ?? 0;
        return (bits & (1 << 17)) == 0 ? "no-target" : $"target:{id}";
    }
}
