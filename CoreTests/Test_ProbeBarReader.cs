using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using Core;
using Core.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLib;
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
        RestrictedCombatValues();
        ForeverWorldReadinessAndNames();
        FrameError();
        StaleAddonFrame();
        StartupCalibrationAndCaptureSize();
        Console.WriteLine("Probe bar reader: PASS");
    }

    private static void StartupCalibrationAndCaptureSize()
    {
        Version version = new(1, 13, 6);
        DataFrameConfig config = new(FrameConfigMeta.Version, version, new(0, 0, 2560, 1600),
            DataFrameMeta.Empty, [new(0, 0, 0), new(1, 1, 0)]);
        Check(!FrameConfig.IsValid(config, Rectangle.Empty, version), "A transient zero-size game window cannot validate calibration");
        Check(FrameConfig.IsValid(config, new(50, 50, 2560, 1600), version),
            "Retained calibration is valid again after the window returns at the same client size");
        Check(!FrameConfig.IsValid(config, new(0, 0, 1920, 1080), version), "A real resolution change still requires calibration");
        var clamp = typeof(WowScreenWGC).Assembly.GetType("Core.ScreenCaptureHelper")!
            .GetMethod("ClampContentSize")!;
        Size restored = (Size)clamp.Invoke(null, [2582, 1626, 2560, 1600])!;
        Check(restored == new Size(2560, 1600), "Restored WGC content cannot exceed the actual texture allocation");
        Size smaller = (Size)clamp.Invoke(null, [1920, 1080, 2560, 1600])!;
        Check(smaller == new Size(1920, 1080), "A smaller WGC content rectangle excludes unused texture pixels");
    }

    private static void RestrictedMetadataQueues()
    {
        using NullAddonDataProvider provider = new(119);
        using System.Threading.ManualResetEventSlim ready = new(true);
        TrackingReader combatReader = new();
        SpellBookReader? previous = KeyReader.SpellBookReader;
        try
        {
            SpellBookReader spellbook = new(null!);
            KeyBindingsReader bindings = new(NullLogger<KeyBindingsReader>.Instance);
            ActionBarTextureReader textures = new(NullLogger<ActionBarTextureReader>.Instance);
            AddonBits bits = new();
            PlayerReader player = new(provider, null!, null!, bits, new SpellInRange(), null!);
            using ServiceProvider services = new ServiceCollection()
                .AddSingleton<IReader>(combatReader).AddSingleton<IReader>(spellbook)
                .AddSingleton<IReader>(bindings).AddSingleton<IReader>(textures).BuildServiceProvider();
            AddonReader reader = new(NullLogger<AddonReader>.Instance, provider, player, ready,
                null!, new CombatLog(bits), null!, spellbook, bindings, textures, new DataFrame[119], services);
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

    private static void StaleAddonFrame()
    {
        using NullAddonDataProvider provider = new(119);
        using System.Threading.ManualResetEventSlim ready = new(true);
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        AddonReader reader = new(NullLogger<AddonReader>.Instance, provider, null!, ready,
            null!, null!, null!, null!, null!, null!, new DataFrame[119], services);
        reader.GlobalTime.ForceUpdate(500);
        reader.GlobalTime.UpdateTime();
        provider.Data[117] = 500;
        reader.BotReady.Set();
        reader.Update();
        Check(ready.IsSet && reader.BotReady.IsSet, "a duplicate frame inside the freshness window remains ready");
        typeof(RecordInt).GetField("<LastChanged>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(reader.GlobalTime, System.Diagnostics.Stopwatch.GetTimestamp() - 2 * System.Diagnostics.Stopwatch.Frequency);
        reader.Update();
        Check(!ready.IsSet && !reader.BotReady.IsSet, "stale unrestricted frames clear both readiness gates");
    }

    private sealed class FixedProbe : IProbeCapture
    {
        public ProbeObservation? ProbeObservation { get; set; } = new(0, 1, 1, 1f / 240f, 123);
        public void ConfigureProbe(ProbeLayout? layout) { }
    }

    private static void RestrictedCombatValues()
    {
        using NullAddonDataProvider provider = new(119);
        AddonBits bits = new();
        FixedProbe probe = new();
        PlayerReader player = new(provider, null!, null!, bits, new SpellInRange(), null!, probe);
        provider.Data[46] = 10820;
        provider.Data[100] = 1 << 21;
        provider.Data[14] = 1000;
        provider.Data[15] = 0xFFFFFF;
        provider.Data[38] = 300;
        provider.Data[39] = 0xFFFFFF;
        provider.Data[8] = 1 << 17;
        provider.Data[57] = 123;
        provider.Data[18] = 1000;
        provider.Data[19] = 0xFFFFFF;
        bits.Update(provider);
        Check(player.ManaCurrent() == 1000 && player.ManaPercent() == 100,
            "The observed mana fraction is converted to points using the readable maximum");
        Check(bits.Target_Alive(), "One visible target-health pixel cannot set the death flag");
        probe.ProbeObservation = probe.ProbeObservation! with { Target = 0 };
        bits.Update(provider);
        Check(bits.Target_Alive(), "Even an empty visual bar cannot confirm death");
        provider.Data[8] |= 1 << 1;
        bits.Update(provider);
        Check(bits.Target_Dead(), "The confirmed addon death flag is still honored");

        var parser = new ExpressionParser(
            new() { ["PetHealth%"] = player.PetHealthPercent, ["Mana"] = player.ManaCurrent },
            FrozenDictionary<string, Func<bool>>.Empty,
            FrozenDictionary<string, Func<ReadOnlySpan<char>, Requirement>>.Empty,
            NullLogger.Instance, new HashSet<string> { "PetHealth%", "Mana" });
        Requirement healPet = parser.Parse("PetHealth% < 40");
        Check(parser.Parse("Mana >= 150").HasRequirement(), "A 150-mana spell passes at 1000 mana");
        provider.Data[100] = 0;
        Check(player.ManaCurrent() == -1 && player.ManaPercent() == -1 &&
            !parser.Parse("Mana < 150").HasRequirement(), "A different resource leaves mana unknown");
        provider.Data[46] = 10320; // Forever hunter: displayed primary power is mana.
        Check(player.ManaCurrent() == 1000 && player.ManaPercent() == 100,
            "A Forever hunter can use the displayed power probe when power type is restricted");
        provider.Data[46] = 10820;
        provider.Data[15] = 273;
        Check(player.ManaCurrent() == 273, "Readable mana remains exact even when another resource is displayed");
        Check(player.PetHealthPercent() == -1 && !player.PetAlive() && !healPet.HasRequirement() &&
            !parser.Parse("!(PetHealth% >= 40)").HasRequirement() &&
            parser.Parse("(PetHealth% < 40) || (Mana > 150)").HasRequirement(),
            "Unavailable pet health stays unknown through comparisons and negation");
        provider.Data[8] |= 1 << 6;
        bits.Update(provider);
        Check(player.PetAlive(), "Pet liveness comes from the addon pet flag when health is unavailable");
        probe.ProbeObservation = probe.ProbeObservation! with { Pet = 0.37f };
        Check(player.PetHealthPercent() == 37 && healPet.HasRequirement(), "Restricted pet health uses the visual bar for healing");
        probe.ProbeObservation = probe.ProbeObservation! with { Pet = null };
        Check(player.PetHealthPercent() == -1 && !healPet.HasRequirement(), "Missing pet observation stays unknown");
        provider.Data[100] = 1 << 22;
        provider.Data[39] = 37;
        Check(player.PetHealth() == -1 && healPet.HasRequirement(), "Published pet percent supports healing without inventing health points");
        provider.Data[100] = 0;
        provider.Data[39] = 90;
        Check(healPet.HasRequirement(), "Readable pet health still drives the profile rule");
    }

    private static void ForeverWorldReadinessAndNames()
    {
        DirectoryInfo fixture = Directory.CreateTempSubdirectory("forever-frame-");
        try
        {
            DataConfig config = new() { Root = fixture.FullName, Exp = "forever" };
            Directory.CreateDirectory(config.ExpDbc);
            File.WriteAllText(Path.Join(config.ExpDbc, "creatures.json"), """[{"Entry":7,"Name":"Blacklisted mob"}]""");
            File.WriteAllText(Path.Join(config.ExpDbc, "WorldMapArea.json"),
                """[{"UIMapId":89,"MapID":1,"AreaID":5,"AreaName":"Test","Continent":"Kalimdor"}]""");
            VerifyWorldReadinessAndNames(config);
        }
        finally { fixture.Delete(recursive: true); }
    }

    private static void VerifyWorldReadinessAndNames(DataConfig config)
    {
        using NullAddonDataProvider provider = new(119);
        using System.Threading.ManualResetEventSlim ready = new(false);
        var creatures = new CreatureDB(NullLogger<CreatureDB>.Instance, config);
        var maps = new WorldMapAreaDB(config);
        using var areas = new AreaDB(NullLogger.Instance, config, creatures, maps, null!);
        AddonBits bits = new();
        PlayerReader player = new(provider, maps, areas, bits, new SpellInRange(), null!);
        CombatLog combat = new(bits);
        Core.TextReader names = new(NullLogger<Core.TextReader>.Instance);
        using ServiceProvider services = new ServiceCollection().AddSingleton<IReader>(player)
            .AddSingleton<IReader>(bits).AddSingleton<IReader>(names).BuildServiceProvider();
        AddonReader reader = new(NullLogger<AddonReader>.Instance, provider, player, ready,
            creatures, combat, names, null!, null!, null!, new DataFrame[119], services, new FixedProbe());
        provider.Data[4] = 89;
        provider.Data[8] = (1 << 17) | (1 << 4);
        provider.Data[11] = 0xFFFFFF;
        provider.Data[46] = 10820;
        provider.Data[56] = provider.Data[86] = 7;
        provider.Data[57] = 123;
        provider.Data[117] = 500;
        reader.Update();
        Check(!reader.CanRunBot, "Zero position with no validity flag does not enable restricted navigation");
        Check(reader.TargetName == "Blacklisted mob" && reader.MouseOverName == reader.TargetName,
            "NPC names resolve in restricted frames for both blacklist sources");
        provider.Data[100] = 1 << 20;
        provider.Data[117]++;
        reader.Update();
        Check(reader.CanRunBot, "An explicitly valid map origin enables navigation");
        provider.Data[4] = 999;
        provider.Data[1] = provider.Data[2] = 50000;
        provider.Data[11] = 1;
        provider.Data[117]++;
        reader.Update();
        Check(!reader.CanRunBot, "An unmapped UI map blocks navigation even on an unrestricted frame");
        provider.Data[4] = 89;
        provider.Data[100] = 0;
        provider.Data[117]++;
        reader.Update();
        Check(reader.CanRunBot && reader.TargetName == "Blacklisted mob",
            "A nonzero legacy position is accepted and the same NPC retains its name after recovery");
        provider.Data[1] = provider.Data[2] = 0;
        provider.Data[117]++;
        reader.Update();
        Check(!reader.CanRunBot, "An unrestricted missing position clears readiness again");

        provider.Data[8] = (1 << 17) | (1 << 21);
        provider.Data[56] = 0;
        provider.Data[57] = 124;
        provider.Data[98] = ('1' << 16) | ('2' << 8) | '4';
        provider.Data[99] = (5 << 20) | (5 << 10);
        provider.Data[117]++;
        reader.Update();
        provider.Data[98] = (':' << 16) | ('B' << 8);
        provider.Data[99] += 3;
        provider.Data[117]++;
        reader.Update();
        Check(reader.TargetName == "B", "An asynchronously received name resolves for the matching target");
        provider.Data[57] = 125;
        provider.Data[99] = 0;
        provider.Data[117]++;
        reader.Update();
        Check(reader.TargetName == string.Empty, "An old target name cannot match a different target");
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
        PetCapture(image, layout);
        for (int y = 60; y < 66; y++)
            for (int x = 125; x < 130; x++) image[x, y] = default;
        Check(!ProbeLayout.TryLocate(image, out _), "incomplete calibration rejected");
    }

    private static void PetCapture(Image<Bgra32> image, ProbeLayout oldLayout)
    {
        for (int row = 85; row < 91; row++)
        {
            for (int x = 20; x < 25; x++) image[x, row] = new Bgra32(212, 18, 179);
            for (int x = 125; x < 130; x++) image[x, row] = new Bgra32(10, 212, 194);
        }
        Check(ProbeLayout.TryLocate(image, out ProbeLayout layout) && layout.Pet.Y > layout.Target.Y, "Pet bar is calibrated");
        for (int x = layout.Pet.Left; x < layout.Pet.Right; x++)
            image[x, layout.Pet.Y] = x < layout.Pet.Left + 30 ? new Bgra32(25, 230, 25) : new Bgra32(31, 31, 31);
        DataFrame[] frames = new DataFrame[119];
        for (int i = 0; i < frames.Length; i++) frames[i] = new(i, i, 0);
        void Write(int cell, int value) => image[cell, 0] = new Bgra32((byte)(value >> 16), (byte)(value >> 8), (byte)value, 255);
        Write(0, 0); Write(118, 2000001); Write(8, 1 << 6);
        ProbeCapture capture = new();
        capture.Configure(oldLayout);
        capture.Update(image, frames);
        Check(capture.Observation?.Pet == null, "Pet observation waits after appearance");
        System.Threading.Thread.Sleep(175);
        capture.Update(image, frames);
        Check(capture.Observation?.Pet == 0.3f, "Old calibration discovers and reads pet bar");
        Write(8, 0);
        capture.Update(image, frames);
        Check(capture.Observation?.Pet == null, "Pet disappearance clears observation");
        Write(8, 1 << 6); Write(118, 0);
        capture.Update(image, frames);
        Check(capture.Observation?.Pet == null, "Invalid frame cannot establish pet presence");
        Write(118, 2000001);
        capture.Update(image, frames);
        Check(capture.Observation?.Pet == null, "Pet reappearance must settle again");
    }

    internal static void MouseOverFrameLayout()
    {
        using Image<Bgra32> image = new(200, 100);
        ProbeLayout layout = new(new(25, 10, 100, 1), new(25, 35, 100, 1), new(25, 60, 100, 1));
        foreach (Rectangle bar in new[] { layout.Health, layout.Power, layout.Target })
        {
            image[bar.Left - 1, bar.Y] = new Bgra32(212, 18, 179);
            image[bar.Right, bar.Y] = new Bgra32(10, 212, 194);
            for (int x = bar.Left; x < bar.Right; x++) image[x, bar.Y] = new Bgra32(31, 31, 31);
        }
        TargetIdentity(image, layout, FrameConfigMeta.CellCountWithMouseOverRange);
        Console.WriteLine("PASS: Target identity works with the new mouseover range frame layout");
    }

    private static void TargetIdentity(Image<Bgra32> image, ProbeLayout layout, int cellCount = FrameConfigMeta.LegacyCellCount)
    {
        DataFrame[] frames = new DataFrame[cellCount];
        int sentinel = frames.Length - 1;
        for (int i = 0; i < frames.Length; i++) frames[i] = new DataFrame(i, i, 0);
        void Write(int cell, int value) => image[cell, 0] = new Bgra32((byte)(value >> 16), (byte)(value >> 8), (byte)value, 255);
        Write(0, 0);
        Write(sentinel, 2000001);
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
        Write(sentinel, 0);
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
