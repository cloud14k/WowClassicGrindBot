using System;
using Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace CoreTests;

internal static class Test_ProbeBarReader
{
    public static void Run()
    {
        using Image<Bgra32> image = new(100, 10);
        Fill(image, 0, 100, new Bgra32(31, 31, 31));
        Fill(image, 0, 37, new Bgra32(25, 230, 25));
        Rectangle rect = new(0, 0, 100, 10);
        Check(ProbeBarReader.TryRead(image, rect, ProbeBarReader.BarColor.Health, out float value) &&
            Math.Abs(value - 0.37f) < 0.001f, "partial health bar");
        Fill(image, 0, 100, new Bgra32(31, 31, 31));
        Check(ProbeBarReader.TryRead(image, rect, ProbeBarReader.BarColor.Health, out value) && value == 0,
            "empty visible bar");
        Fill(image, 0, 100, new Bgra32(25, 230, 25));
        Check(ProbeBarReader.TryRead(image, rect, ProbeBarReader.BarColor.Health, out value) && value == 1,
            "full bar");
        Fill(image, 40, 10, new Bgra32(0, 0, 0));
        Check(!ProbeBarReader.TryRead(image, rect, ProbeBarReader.BarColor.Health, out _), "occlusion rejected");
        Check(!ProbeBarReader.TryRead(image, new Rectangle(90, 0, 20, 10), ProbeBarReader.BarColor.Health, out _),
            "off-screen bar rejected");
        Fill(image, 0, 100, new Bgra32(31, 31, 31));
        Fill(image, 50, 20, new Bgra32(25, 230, 25));
        Check(!ProbeBarReader.TryRead(image, rect, ProbeBarReader.BarColor.Health, out _), "disconnected fill rejected");
        LayoutCalibration();
        RestrictedVitals();
        RestrictedMetadataQueues();
        FrameError();
        Console.WriteLine("Probe bar reader: PASS");
    }

    private static void RestrictedMetadataQueues()
    {
        using NullAddonDataProvider provider = new(119);
        using System.Threading.ManualResetEventSlim ready = new(true);
        TrackingReader combatReader = new();
        using ServiceProvider services = new ServiceCollection().AddSingleton<IReader>(combatReader).BuildServiceProvider();
        SpellBookReader? previous = KeyReader.SpellBookReader;
        try
        {
            SpellBookReader spellbook = new(null!);
            KeyBindingsReader bindings = new(NullLogger<KeyBindingsReader>.Instance);
            ActionBarTextureReader textures = new(NullLogger<ActionBarTextureReader>.Instance);
            AddonReader reader = new(NullLogger<AddonReader>.Instance, provider, null!, ready,
                null!, null!, null!, spellbook, bindings, textures, new DataFrame[119], services);
            provider.Data[46] = 10220;
            provider.Data[11] = 16777215;
            provider.Data[117] = AddonTicks.INIT_PHASE + 1;
            provider.Data[71] = AddonTicks.QUEUE_COUNT_MARKER;
            provider.Data[106] = AddonTicks.QUEUE_COUNT_MARKER;
            provider.Data[107] = AddonTicks.QUEUE_COUNT_MARKER;
            reader.Update();
            Check(!ready.IsSet, "restricted combat data keeps DataReady false");
            Check(reader.IncompleteReason.Contains("生命或资源数据受限"), "readiness reason names the restriction");
            Check(spellbook.IsInitialized && bindings.IsInitialized && textures.IsInitialized,
                "safe metadata queues advance while combat data is restricted");
            Check(combatReader.Updates == 0, "restricted frames do not update general combat readers");
        }
        finally { KeyReader.SpellBookReader = previous; }
    }

    private sealed class TrackingReader : IReader
    {
        public int Updates { get; private set; }
        public void Update(IAddonDataProvider reader) => Updates++;
        public void Reset() { }
    }

    private static void FrameError()
    {
        using Image<Bgra32> image = new(119, 1);
        DataFrame[] frames = new DataFrame[119];
        for (int i = 0; i < frames.Length; i++) frames[i] = new(i, i, 0);
        const string message = "Query.lua:668: missing API";
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(message);
        void Write(int cell, int value) => image[cell, 0] = new Bgra32((byte)(value >> 16), (byte)(value >> 8), (byte)value);
        Write(1, 0xD1A600 + bytes.Length);
        for (int i = 0; i < bytes.Length; i += 3)
            Write(2 + i / 3, (bytes[i] << 16) | ((i + 1 < bytes.Length ? bytes[i + 1] : 0) << 8) |
                (i + 2 < bytes.Length ? bytes[i + 2] : 0));
        Check(FrameErrorDiagnostic.Read(image, frames) == message, "invalid frame error decoded");
        Write(118, 2000001);
        Check(FrameErrorDiagnostic.Read(image, frames) == null, "valid frame is not treated as an error");
    }

    private static void RestrictedVitals()
    {
        int[] cells = new int[119];
        cells[46] = 10220;
        Check(!AddonReader.HasRestrictedVitals(cells), "ordinary Forever frame is not restricted");
        foreach (int index in new[] { 10, 11, 12, 13, 14, 15, 18, 19, 38, 39, 89, 90 })
        {
            cells[index] = 16777215;
            Check(AddonReader.HasRestrictedVitals(cells), "restricted vital is detected");
            cells[index] = 0;
        }
        cells[46] = 10201;
        cells[11] = 16777215;
        Check(!AddonReader.HasRestrictedVitals(cells), "sentinel is scoped to Forever");
        Check(!AddonReader.HasRestrictedVitals(Array.Empty<int>()), "short frame is safe");
        cells[46] = 10220;
        cells[30] = 16777215;
        Check(AddonReader.HasRestrictedActions(cells), "restricted action data is detected");
        cells[46] = 10201;
        Check(!AddonReader.HasRestrictedActions(cells), "restricted action marker is scoped to Forever");
        cells[46] = 10220;
        cells[30] = 0;
        cells[75] = 16777215;
        Check(AddonReader.HasRestrictedActions(cells), "restricted melee speed is detected");
        cells[75] = 0;
        cells[88] = 16777215;
        Check(AddonReader.HasRestrictedActions(cells), "restricted ranged speed is detected");
        foreach (int index in new[] { 53, 58 })
        {
            cells[index] = 16777215;
            Check(AddonReader.HasRestrictedCasts(cells), "restricted cast is detected");
            cells[46] = 10201;
            Check(!AddonReader.HasRestrictedCasts(cells), "restricted cast marker is scoped to Forever");
            cells[46] = 10220;
            cells[index] = 0;
        }
        Check(!AddonReader.HasRestrictedCasts(Array.Empty<int>()), "short cast frame is safe");
        cells[100] = 1 << 19;
        Check(AddonReader.HasRestrictedAuras(cells), "restricted aura state is detected");
        cells[46] = 10201;
        Check(!AddonReader.HasRestrictedAuras(cells), "restricted aura marker is scoped to Forever");
    }

    private static void LayoutCalibration()
    {
        using Image<Bgra32> image = new(200, 100);
        foreach (int y in new[] { 10, 35, 60 })
            for (int row = y; row < y + 6; row++)
            {
                for (int x = 20; x < 25; x++) image[x, row] = new Bgra32(212, 18, 179);
                for (int x = 125; x < 130; x++) image[x, row] = new Bgra32(10, 212, 194);
            }
        Check(ProbeLayout.TryLocate(image, out ProbeLayout layout), "three probe marker pairs located");
        Check(layout.Health.X == 25 && layout.Health.Width == 100 && layout.Power.Y > layout.Health.Y &&
              layout.Target.Y > layout.Power.Y, "probe rectangles follow marker positions");
        DataFrameConfig config = new(FrameConfigMeta.Version, new Version(1, 0), new Rectangle(0, 0, 200, 100),
            DataFrameMeta.Empty, Array.Empty<DataFrame>(), layout);
        string json = Newtonsoft.Json.JsonConvert.SerializeObject(config);
        DataFrameConfig restored = Newtonsoft.Json.JsonConvert.DeserializeObject<DataFrameConfig>(json);
        Check(restored.Probe == layout, "probe calibration survives frame configuration serialization");
        foreach (int y in new[] { layout.Health.Y, layout.Power.Y, layout.Target.Y })
            for (int x = 25; x < 125; x++) image[x, y] = new Bgra32(31, 31, 31);
        for (int x = 25; x < 75; x++) image[x, layout.Health.Y] = new Bgra32(25, 230, 25);
        ProbeCapture capture = new();
        capture.Configure(layout);
        capture.Update(image, Array.Empty<DataFrame>());
        Check(capture.Observation?.Health == 0.5f, "capture records fresh health fraction");
        image[24, layout.Health.Y] = default;
        capture.Update(image, Array.Empty<DataFrame>());
        Check(capture.Observation?.Health == null, "moved or hidden marker invalidates the observation");
        capture.Configure(null);
        Check(capture.Observation == null, "clearing calibration clears samples");
        image[24, layout.Health.Y] = new Bgra32(212, 18, 179);
        TargetIdentity(image, layout);
        for (int y = 60; y < 66; y++)
            for (int x = 125; x < 130; x++) image[x, y] = default;
        Check(!ProbeLayout.TryLocate(image, out _), "incomplete calibration rejected");
    }

    private static void TargetIdentity(Image<Bgra32> image, ProbeLayout layout)
    {
        DataFrame[] frames = new DataFrame[119];
        for (int i = 0; i < frames.Length; i++) frames[i] = new DataFrame(i, i, 0);
        void Write(int cell, int value) => image[cell, 0] = new Bgra32((byte)(value >> 16), (byte)(value >> 8), (byte)value, 255);
        Write(0, 0);
        Write(118, 2000001);
        Write(8, 1 << 17);
        Write(57, 123);
        for (int x = layout.Target.Left; x < layout.Target.Right; x++)
            image[x, layout.Target.Y] = new Bgra32(255, 50, 40, 255);
        ProbeCapture capture = new();
        capture.Configure(layout);
        capture.Update(image, frames);
        Check(capture.Observation?.Target == null, "target is withheld on first identity observation");
        System.Threading.Thread.Sleep(175);
        capture.Update(image, frames);
        Check(capture.Observation?.Target == 1f && capture.Observation?.TargetGuid == 123,
            "stable target identity allows a visual estimate");
        Write(57, 456);
        capture.Update(image, frames);
        Check(capture.Observation?.Target == null, "target change immediately invalidates old health");
        System.Threading.Thread.Sleep(175);
        capture.Update(image, frames);
        Check(capture.Observation?.TargetGuid == 456, "new target becomes observable after settling");
        System.Threading.Thread.Sleep(1050);
        Check(capture.Observation == null, "stale capture expires instead of retaining target health");
        capture.Update(image, frames);
        Check(capture.Observation?.Target == null, "capture recovery requires target to settle again");
        Write(8, 0);
        capture.Update(image, frames);
        Check(capture.Observation?.Target == null && capture.Observation?.TargetGuid == null,
            "no target never exposes an old bar");
        Write(8, 1 << 17);
        Write(118, 0);
        capture.Update(image, frames);
        Check(capture.Observation?.Target == null, "invalid addon frame does not establish identity");
    }

    private static void Fill(Image<Bgra32> image, int left, int width, Bgra32 color)
    {
        for (int y = 0; y < image.Height; y++)
            for (int x = left; x < left + width; x++)
                image[x, y] = color;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
