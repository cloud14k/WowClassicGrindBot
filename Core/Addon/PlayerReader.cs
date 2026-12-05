using Core.Addon;
using Core.Database;

using SharedLib;

using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Numerics;

namespace Core;

public sealed partial class PlayerReader : IMouseOverReader, IReader
{
    private readonly IAddonDataProvider reader;
    private readonly WorldMapAreaDB worldMapAreaDB;
    private readonly AreaDB areaDb;
    private readonly AddonBits bits;
    private readonly IProbeCapture? probeCapture;

    public PlayerReader(
        IAddonDataProvider reader,
        WorldMapAreaDB mapAreaDB,
        AreaDB areaDb,
        AddonBits addonBits,
        SpellInRange spellInRange,
        Stance stance,
        IProbeCapture? probeCapture = null)
    {
        this.worldMapAreaDB = mapAreaDB;
        this.areaDb = areaDb;
        this.reader = reader;

        bits = addonBits;
        SpellInRange = spellInRange;
        Stance = stance;
        this.probeCapture = probeCapture;

        // TODO: inject! value type tho
        CustomTrigger1 = new(reader.GetInt(74));
    }

    public WorldMapArea WorldMapArea { get; private set; }

    public Vector3 MapPos => new(MapX, MapY, WorldPosZ);
    public Vector3 MapPosNoZ => new(MapX, MapY, 0);
    public Vector3 _MapPosNoZ() => MapPosNoZ;
    public Vector3 WorldPos => worldMapAreaDB.ToWorld_FlipXY(UIMapId.Value, MapPos);

    public float WorldPosZ { get; set; } // MapZ not exists. Alias for WorldLoc.Z

    public float MapX => reader.GetFixed24(1);
    public float MapY => reader.GetFixed24(2);

    public Vector3 TargetMapPos
    {
        get
        {
            if (!bits.Target())
            {
                return Vector3.Zero;
            }

            float targetDistance = (MaxRange() + MinRange()) / 2;

            return PointEstimator.GetMapPos(WorldMapArea, WorldPos, Direction, targetDistance);
        }
    }

    public float Direction => reader.GetFixed20(3);

    public float _Direction() => Direction;

    public RecordInt UIMapId { get; } = new(4);

    public int MapId { get; private set; }
    public bool AuraDataRestricted => AddonReader.HasRestrictedAuras(reader.Data);

    public RecordInt Level { get; } = new(5);

    public Vector3 CorpseMapPos => new(CorpseMapX, CorpseMapY, 0);
    public float CorpseMapX => reader.GetFixed24(6);
    public float CorpseMapY => reader.GetFixed24(7);

    // On the Forever client a restricted value must never escape as the 0xFFFFFF
    // sentinel. The normalized 0..100 pair lets existing percentage-based GOAP
    // requirements continue to work while keeping exact health unavailable.
    public int HealthMax() => IsRestrictedCell(10) || IsRestrictedCell(11) ? 100 : reader.GetInt(10);
    public int HealthCurrent() => IsRestrictedCell(10) || IsRestrictedCell(11)
        ? RestrictedPercent(reader.GetInt(11), reader.GetInt(10), probeCapture?.ProbeObservation?.Health) ?? 0
        : reader.GetInt(11);
    public int HealthPercent() => Version == ClientVersion.Forever
        ? VisualPercent(probeCapture?.ProbeObservation?.Health)
        : IsRestrictedCell(10) || IsRestrictedCell(11)
        ? RestrictedPercent(reader.GetInt(11), reader.GetInt(10), probeCapture?.ProbeObservation?.Health) ?? 0
        : (1 + reader.GetInt(11)) * 100 / (1 + reader.GetInt(10));

    // The alarm must use the same fresh visual bar as the UI. Addon health
    // cells may be restricted, so an unavailable visual reading stays unknown.
    public double? AlarmHealthPercent()
    {
        float? visualHealth = probeCapture?.ProbeObservation?.Health;
        if (visualHealth is >= 0 and <= 1)
            return Math.Clamp(visualHealth.Value * 100.0, 0, 100);
        return null;
    }

    public int PTMax() => ReadAmount(12);
    public int PTCurrent() => IsRestrictedCell(13)
        ? EstimatePower(PTMax(), probeCapture?.ProbeObservation?.Power) : reader.GetInt(13);
    public int PTPercentage() => IsRestrictedCell(12) || IsRestrictedCell(13)
        ? RestrictedPercent(reader.GetInt(13), reader.GetInt(12), probeCapture?.ProbeObservation?.Power) ?? -1
        : reader.GetInt(12) == 0 ? 0 : Math.Clamp(reader.GetInt(13) * 100 / reader.GetInt(12), 0, 100);

    // UnitPowerType can itself be restricted, leaving the displayed-mana flag
    // unset. These Forever classes always display mana as their primary power.
    private float? DisplayedMana => ((reader.GetInt(100) & AddonBits.DisplayedManaMask) != 0 ||
        (Version == ClientVersion.Forever && Class is UnitClass.Hunter or UnitClass.Mage or
            UnitClass.Priest or UnitClass.Warlock or UnitClass.Paladin or UnitClass.Shaman))
        ? probeCapture?.ProbeObservation?.Power : null;
    public int ManaMax() => ReadAmount(14);
    public int ManaCurrent() => IsRestrictedCell(15)
        ? EstimatePower(ManaMax(), DisplayedMana) : reader.GetInt(15);
    public int ManaPercent() => Version == ClientVersion.Forever
        ? VisualPercent(DisplayedMana)
        : IsRestrictedCell(14) || IsRestrictedCell(15)
        ? RestrictedPercent(reader.GetInt(15), reader.GetInt(14), DisplayedMana) ?? -1
        : (1 + reader.GetInt(15)) * 100 / (1 + reader.GetInt(14));

    public int MaxRune() => IsRestrictedCell(14) ? 0 : reader.GetInt(14);

    public int BloodRune() => IsRestrictedCell(15) ? 0 : reader.GetInt(15) / 100 % 10;
    public int FrostRune() => IsRestrictedCell(15) ? 0 : reader.GetInt(15) / 10 % 10;
    public int UnholyRune() => IsRestrictedCell(15) ? 0 : reader.GetInt(15) % 10;

    public int TargetMaxHealth() => IsRestrictedCell(18) || IsRestrictedCell(19) ? 100 : reader.GetInt(18);
    public int TargetHealth()
    {
        if (!IsRestrictedCell(18) && !IsRestrictedCell(19)) return reader.GetInt(19);
        ProbeObservation? observation = probeCapture?.ProbeObservation;
        return observation?.TargetGuid == TargetGuid && observation.Target is { } fraction
            ? Math.Clamp((int)MathF.Round(fraction * 100), 0, 100)
            : 100; // Unknown target health is treated as alive, never as a confirmed kill.
    }
    public int TargetHealthPercent()
    {
        ProbeObservation? observation = probeCapture?.ProbeObservation;
        float? targetHealth = observation?.TargetGuid == TargetGuid ? observation.Target : null;
        if (IsRestrictedCell(18) || IsRestrictedCell(19))
            return RestrictedPercent(reader.GetInt(19), reader.GetInt(18), targetHealth) ?? 100;
        return (1 + reader.GetInt(19)) * 100 / (1 + reader.GetInt(18));
    }

    private static int? RestrictedPercent(int current, int maximum, float? visualFraction)
    {
        const int RestrictedValue = 16777215;
        if ((current != RestrictedValue && maximum != RestrictedValue) || !visualFraction.HasValue)
            return null;
        return Math.Clamp((int)MathF.Round(visualFraction.Value * 100), 0, 100);
    }

    private static int VisualPercent(float? fraction) => fraction is >= 0 and <= 1
        ? Math.Clamp((int)MathF.Round(fraction.Value * 100), 0, 100) : -1;

    private int ReadAmount(int cell) => IsRestrictedCell(cell) ? -1 : reader.GetInt(cell);

    private static int EstimatePower(int maximum, float? fraction) =>
        maximum >= 0 && fraction is >= 0 and <= 1 ? (int)MathF.Round(maximum * fraction.Value) : -1;

    private bool PetPercentOnly => Version == ClientVersion.Forever &&
        (reader.GetInt(100) & AddonBits.PetHealthPercentMask) != 0;
    public int PetMaxHealth() => ReadAmount(38);
    public int PetHealth() => PetPercentOnly ? -1 : ReadAmount(39);
    public int PetHealthPercent()
    {
        if (PetPercentOnly)
        {
            int percent = reader.GetInt(39);
            return percent is >= 0 and <= 100 ? percent : -1;
        }
        if (IsRestrictedCell(38) || IsRestrictedCell(39))
            return bits.Pet() ? RestrictedPercent(reader.GetInt(39), reader.GetInt(38), probeCapture?.ProbeObservation?.Pet) ?? -1 : -1;
        int current = PetHealth(), maximum = PetMaxHealth();
        return current < 0 || maximum <= 0 ? -1 : (1 + current) * 100 / (1 + maximum);
    }
    public bool PetAlive()
    {
        int health = PetHealth();
        return health < 0 ? bits.Pet() : health > 0;
    }

    public SpellInRange SpellInRange { get; }
    public bool WithInPullRange() => SpellInRange.WithinPullRange(this, Class);
    public bool WithInCombatRange() => SpellInRange.WithinCombatRange(this, Class) ||
        (Class == UnitClass.Hunter && bits.Combat() && MinRange() >= 5 && MinRange() < 8 &&
         MaxRange() >= MinRange() && MaxRange() <= 10);
    public bool OutOfCombatRange() => !WithInCombatRange();

    // TargetLevel * 100 + TargetClass
    public int TargetLevel => reader.GetInt(43) / 100;
    public UnitClassification TargetClassification => (UnitClassification)(reader.GetInt(43) % 100);

    public bool TargetIsElite() => TargetClassification == UnitClassification.Elite;

    // Copper, split across two cells because one cannot hold a full purse.
    public RecordInt Money { get; } = new(44, 45, 1000000);

    // FACTION_ID * 1000000 + RACE_ID * 10000 + CLASS_ID * 100 + ClientVersion
    public UnitRace Race => (UnitRace)(reader.GetInt(46) / 10000 % 100);
    public UnitClass Class => (UnitClass)(reader.GetInt(46) / 100 % 100);
    public ClientVersion Version => (ClientVersion)(reader.GetInt(46) % 100);

    // Sent by the addon rather than derived from the race: a Pandaren is
    // Neutral until the Wandering Isle is finished, then becomes either side.
    public PlayerFaction Faction => (PlayerFaction)(reader.GetInt(46) / 1000000);

    // 47 empty

    public Stance Stance { get; }
    public Form Form => Stance.Get(Class, bits.Stealthed(), Version);

    public int MinRange() => reader.GetInt(49) % 1000;
    public int MaxRange() => reader.GetInt(49) / 1000 % 1000;
    // A zero maximum is the addon's sentinel for an unavailable upper bound.
    public bool MinRangeZero() => MinRange() == 0 && MaxRange() != 0;

    public bool IsInMeleeRange() => MinRange() == 0 && MaxRange() != 0 && MaxRange() <= 5;
    public bool InCloseMeleeRange() => MinRangeZero() && MaxRange() <= 2;

    public bool IsInDeadZone() => MinRange() >= 5 && SpellInRange.Target_Trade; // between 5-8 yard - hunter and warrior

    public RecordInt PlayerXp { get; } = new(50);

    public int PlayerMaxXp => reader.GetInt(51);
    public int PlayerXpPercent => (1 + PlayerXp.Value) * 100 / (1 + PlayerMaxXp);

    public int _PlayerXpPercent() => PlayerXpPercent;

    public RecordInt UIErrorTime { get; } = new(47);

    private UI_ERROR UIError => (UI_ERROR)reader.GetInt(52);
    public UI_ERROR LastUIError { get; set; }
    private int lastUIErrorTargetGuid;
    private long lastTooCloseAt;

    internal void RecordUIError(UI_ERROR error, int targetGuid)
    {
        lastUIErrorTargetGuid = targetGuid;
        if (error == UI_ERROR.SPELL_FAILED_TOO_CLOSE)
            lastTooCloseAt = Stopwatch.GetTimestamp();
        LastUIError = error;
    }

    internal bool TargetTooClose(int guid) => guid != 0 && guid == lastUIErrorTargetGuid &&
        LastUIError == UI_ERROR.SPELL_FAILED_TOO_CLOSE && Stopwatch.GetElapsedTime(lastTooCloseAt).TotalMilliseconds < 1000;

    public int SpellBeingCast => RestrictedToZero(reader.GetInt(53));
    public bool IsCasting() => SpellBeingCast != 0;

    // avgEquipDurability * 100 + target combo points
    public int ComboPoints() => reader.GetInt(54) % 100;
    public int AvgEquipDurability() => reader.GetInt(54) / 100; // 0-99

    public const int WeaponDurabilityCell = 116;

    // mainHandDurability * 10000 + offHandDurability * 100 + rangedDurability
    // Each is 0-99, where 99 also covers an empty slot or an equipped item that
    // has no durability - a thrown weapon, an off hand tome, a relic.
    public int MainHandDurability() => reader.GetInt(WeaponDurabilityCell) / 10000;
    public int OffHandDurability() => reader.GetInt(WeaponDurabilityCell) / 100 % 100;
    public int RangedDurability() => reader.GetInt(WeaponDurabilityCell) % 100;

    // The weapon closest to breaking. 99 = nothing equipped that can break.
    public int MinWeaponDurability() =>
        Math.Min(MainHandDurability(), Math.Min(OffHandDurability(), RangedDurability()));

    public AuraCount AuraCount => new(reader, 55);

    public int TargetId => reader.GetInt(56);
    public int TargetGuid => reader.GetInt(57);

    public int SpellBeingCastByTarget => RestrictedToZero(reader.GetInt(58));
    public bool IsTargetCasting() => SpellBeingCastByTarget != 0;

    // 10 * MouseOverTarget + TargetTarget
    public UnitsTarget MouseOverTarget => (UnitsTarget)(reader.GetInt(59) / 10 % 10);
    public UnitsTarget TargetTarget => (UnitsTarget)(reader.GetInt(59) % 10);
    public bool TargetsMe() => TargetTarget == UnitsTarget.Me;
    public bool TargetsPet() => TargetTarget == UnitsTarget.Pet;
    public bool TargetsNone() => TargetTarget == UnitsTarget.None;

    public RecordInt AutoShot { get; } = new(60);
    public RecordInt MainHandSwing { get; } = new(61);
    public RecordInt CastEvent { get; } = new(62);
    public UI_ERROR CastState => (UI_ERROR)CastEvent.Value;
    public RecordInt CastSpellId { get; } = new(63);

    public const int PetTargetGuidCell = 69;

    public int PetGuid => reader.GetInt(68);
    public int PetTargetGuid => reader.GetInt(PetTargetGuidCell);
    public bool PetTarget() => PetTargetGuid != 0;

    public int CastCount => reader.GetInt(70);

    public BitVector32 CustomTrigger1;

    // 10000 * off * 100 + main * 100
    public int MainHandSpeedMs() => RestrictedToZero(reader.GetInt(75)) % 10000 * 10;
    public int OffHandSpeed => reader.GetInt(75) / 10000 * 10;

    public int RemainCastMs => reader.GetInt(76);


    // MouseOverLevel * 100 + MouseOverClassification
    public int MouseOverLevel => reader.GetInt(85) / 100;
    public UnitClassification MouseOverClassification => (UnitClassification)(reader.GetInt(85) % 100);
    public int MouseOverId => reader.GetInt(86);
    public int MouseOverGuid => reader.GetInt(87);
    public (int? Min, int? Max) MouseOverRange
    {
        get
        {
            if (reader.Data.Length < FrameConfigMeta.CellCountWithMouseOverRange)
                return default;

            int encoded = reader.GetInt(117);
            if ((uint)encoded > 999999)
                return default;

            int lower = encoded % 1000 - 1;
            int upper = encoded / 1000 - 1;
            return (lower >= 0 ? lower : null, upper >= 0 ? upper : null);
        }
    }

    public int FocusHealthMax() => IsRestrictedCell(89) || IsRestrictedCell(90) ? 100 : reader.GetInt(89);
    public int FocusHealthCurrent() => IsRestrictedCell(89) || IsRestrictedCell(90) ? 100 : reader.GetInt(90);
    public int FocusHealthPercent() => IsRestrictedCell(89) || IsRestrictedCell(90)
        ? 100 : (1 + FocusHealthCurrent()) * 100 / (1 + FocusHealthMax());

    public int LastCastGCD { get; private set; }
    public void ResetLastCastGCD()
    {
        LastCastGCD = 0;
    }
    public void ReadLastCastGCD()
    {
        LastCastGCD = reader.GetInt(94);
    }

    public RecordInt GCD { get; } = new(95);

    public int NetworkLatency => reader.GetInt(96) % 10000;

    public int DoubleNetworkLatency => 2 * NetworkLatency;

    public int HalfNetworkLatency => NetworkLatency / 2;

    public int SpellQueueTimeMs => reader.GetInt(96) / 10000 % 10000;

    public int _SpellQueueTimeMs() => SpellQueueTimeMs;

    public int _SpellQueueTimeMsNegative() => -SpellQueueTimeMs;

    public int HalfSpellQueueTimeMs => SpellQueueTimeMs / 2;

    // Formula (10 * LootWindowCount) + LootEvent(0-9)
    public RecordInt LootEvent { get; } = new(97);
    public RecordInt LootWindowCount { get; } = new(97);

    public int FocusGuid => reader.GetInt(77);
    public int FocusTargetGuid => reader.GetInt(78);

    public int RangedSpeedMs() => RestrictedToZero(reader.GetInt(88)) * 10;

    public int SoftInteract_Guid => reader.GetInt(101);

    public float RunSpeed => reader.GetFixed20(111);

    private int previousHealthPercent;
    private long lastDamageTakenTimestamp;

    public int SinceDamageTakenMs() =>
        lastDamageTakenTimestamp == 0
            ? int.MaxValue
            : (int)Stopwatch.GetElapsedTime(lastDamageTakenTimestamp).TotalMilliseconds;

    public int SoftInteract_Id => reader.GetInt(102);

    public GuidType SoftInteract_Type => (GuidType)reader.GetInt(103);

    /// <summary>Refresh only map identity and its coordinate transform.</summary>
    public void UpdatePositionIdentity(IAddonDataProvider reader)
    {
        if (UIMapId.Updated(reader) && UIMapId.Value != 0 &&
            worldMapAreaDB.TryGet(UIMapId.Value, out WorldMapArea wma))
        {
            // The addon reports map X/Y but no player height. Height inferred on the
            // previous map must not be reused after a zone/map transition.
            WorldPosZ = 0;
            WorldMapArea = wma;
            MapId = wma.MapID;

            areaDb.Update(wma.AreaID);
        }
    }

    public void Update(IAddonDataProvider reader)
    {
        UpdatePositionIdentity(reader);

        CustomTrigger1 = new(reader.GetInt(74));

        PlayerXp.Update(reader);
        Level.Update(reader);

        AutoShot.Update(reader);
        MainHandSwing.Update(reader);
        CastEvent.Update(reader);
        CastSpellId.Update(reader);

        LootEvent.UpdateIncludeLeastSignificantDigit(reader, 10);
        LootWindowCount.UpdateExcludingLeastSignificantDigits(reader, 10);

        Money.Update(reader);

        GCD.Update(reader);

        UIErrorTime.Update(reader);

        UI_ERROR error = UIError;
        if (error != UI_ERROR.NONE)
            RecordUIError(error, TargetGuid);

        int currentHealth = HealthPercent();
        if (currentHealth < previousHealthPercent && previousHealthPercent > 0)
        {
            lastDamageTakenTimestamp = Stopwatch.GetTimestamp();
        }
        previousHealthPercent = currentHealth;
    }

    public void Reset()
    {
        UIMapId.Reset();

        // Reset all RecordInt
        AutoShot.Reset();
        MainHandSwing.Reset();
        CastEvent.Reset();
        CastSpellId.Reset();

        PlayerXp.Reset();
        Level.Reset();

        LootEvent.Reset();
        LootWindowCount.Reset();
        UIErrorTime.Reset();
        lastUIErrorTargetGuid = 0;

        GCD.Reset();
    }

    public bool IsMeleeSwingingDefault() => IsMeleeSwinging(500);

    public bool IsMeleeSwinging(int extraMarginMs)
    {
        if (reader.GetInt(75) == RestrictedValue)
            return false;

        // Only relevant when in melee range
        if (!IsInMeleeRange())
            return false;

        // Check if swing timer shows recent activity
        int swingSpeed = MainHandSpeedMs();
        int elapsed = MainHandSwing.ElapsedMs();

        // Buffer: swing speed + network latency + 250ms margin
        int maxExpectedElapsed = swingSpeed + NetworkLatency + extraMarginMs;

        return elapsed < maxExpectedElapsed;
    }

    private const int RestrictedValue = 16777215;

    private bool IsRestrictedCell(int index) =>
        reader.Data.Length > index && reader.GetInt(index) == RestrictedValue &&
        reader.Data.Length > 46 && reader.GetInt(46) % 100 == 20;

    private static int RestrictedToZero(int value) => value == RestrictedValue ? 0 : value;
}
