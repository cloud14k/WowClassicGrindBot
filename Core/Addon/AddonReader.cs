using Core.Database;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using SharedLib;

using System;
using System.Collections.Immutable;
using System.Threading;

using static System.Diagnostics.Stopwatch;

namespace Core;

public sealed partial class AddonReader : IAddonReader
{
    private readonly ILogger<AddonReader> logger;
    private readonly IAddonDataProvider reader;

    private readonly PlayerReader playerReader;
    private readonly CreatureDB creatureDb;

    private readonly CombatLog combatLog;
    private readonly TextReader textReader;

    private readonly ImmutableArray<IReader> readers;

    private readonly SpellBookReader spellBookReader;
    private readonly KeyBindingsReader keyBindingsReader;
    private readonly ActionBarTextureReader textureReader;
    private readonly IProbeCapture? probeCapture;

    private bool awaitingReinitialization;
    private bool refreshInProgress;
    private bool expectedResetObserved;
    private bool restrictedMode;
    private long reinitStartTime;

    public event Action? AddonDataChanged;

    public ManualResetEventSlim DataReady { get; }
    public ManualResetEventSlim BotReady { get; } = new(false);
    public bool CanRunBot => DataReady.IsSet || BotReady.IsSet;

    public RecordInt GlobalTime { get; }

    public int FullResetCount { get; private set; }
    public int ExpectedRefreshResetCount { get; private set; }
    public AddonResetReason? LastResetReason { get; private set; }
    public bool SpellBookInitialized => spellBookReader.IsInitialized;
    public bool TextureInitialized => textureReader.IsInitialized;
    public string IncompleteReason
    {
        get
        {
            string reason = string.Empty;
            if (HasRestrictedVitals(reader.Data)) reason = "生命或资源数据受限";
            if (HasRestrictedActions(reader.Data)) reason += (reason.Length > 0 ? "、" : "") + "技能或攻击速度受限";
            if (HasRestrictedCasts(reader.Data)) reason += (reason.Length > 0 ? "、" : "") + "施法数据受限";
            if (HasRestrictedAuras(reader.Data)) reason += (reason.Length > 0 ? "、" : "") + "光环数据受限";
            return reason.Length > 0 ? reason : "插件数据或初始化队列尚未就绪";
        }
    }
    public string BotReadinessReason
    {
        get
        {
            if (DataReady.IsSet || BotReady.IsSet) return string.Empty;
            if (!IsForeverClient(reader.Data)) return IncompleteReason;
            ProbeObservation? probe = probeCapture?.ProbeObservation;
            if (restrictedMode && (probe?.Health is null || probe.Power is null))
                return "请显示 /fhprobe 面板并保持生命、资源条可见";
            if (GetElapsedTime(GlobalTime.LastChanged) >= TimeSpan.FromSeconds(1))
                return "插件帧已停止更新，请确认游戏与插件仍在运行";
            if (!HasWorldStateInitialized())
                return "地图、职业或坐标数据尚未就绪";
            return "无限服核心运行数据尚未就绪";
        }
    }
    public int BindingQueueRaw => reader.Data.Length > 106 ? reader.GetInt(106) : -1;
    public int SpellBookQueueRaw => reader.Data.Length > 71 ? reader.GetInt(71) : -1;
    public int TextureQueueRaw => reader.Data.Length > 107 ? reader.GetInt(107) : -1;

    private int previousGlobalTime;

    private int lastDeathQueueCellValue;
    public string TargetName { get; private set; } = string.Empty;

    public string MouseOverName { get; private set; } = string.Empty;

    /// <summary>Copies the decoded addon cells for lossless future reinterpretation.</summary>
    public int[] CopyRawData() => (int[])reader.Data.Clone();

    public double AvgUpdateLatency { private set; get; }

    public AddonReader(ILogger<AddonReader> logger,
        IAddonDataProvider reader,
        PlayerReader playerReader, ManualResetEventSlim resetEvent,
        CreatureDB creatureDb,
        CombatLog combatLog,
        TextReader textReader,
        SpellBookReader spellBookReader,
        KeyBindingsReader keyBindingsReader,
        ActionBarTextureReader textureReader,
        DataFrame[] frames,
        IServiceProvider sp,
        IProbeCapture? probeCapture = null)
    {
        this.logger = logger;
        this.reader = reader;
        this.creatureDb = creatureDb;
        this.combatLog = combatLog;
        this.textReader = textReader;
        this.playerReader = playerReader;
        this.spellBookReader = spellBookReader;
        this.keyBindingsReader = keyBindingsReader;
        this.textureReader = textureReader;
        this.probeCapture = probeCapture;
        DataReady = resetEvent;

        GlobalTime = new(frames.Length - 2);

        readers = sp.GetServices<IReader>().ToImmutableArray();
    }

    public void Update()
    {
        IAddonDataProvider reader = this.reader;
        reader.UpdateData();

        // Cell 66 is the addon-to-C# kill-credit handoff. Log only transitions
        // involving a nonzero GUID so a missing queue value can be separated
        // from a C# reader/GOAP issue without adding per-frame log noise.
        int deathQueueCellValue = reader.Data.Length > 66 ? reader.GetInt(66) : -1;
        if (deathQueueCellValue != lastDeathQueueCellValue)
        {
            int previousDeathQueueCellValue = lastDeathQueueCellValue;
            lastDeathQueueCellValue = deathQueueCellValue;
            if (deathQueueCellValue > 0 || previousDeathQueueCellValue > 0)
            {
                logger.LogInformation(
                    "Addon death queue cell 66 changed {PreviousGuid}->{CurrentGuid}; targetGuidCell57={TargetGuid} bits1Cell8={Bits1}",
                    previousDeathQueueCellValue,
                    deathQueueCellValue,
                    reader.Data.Length > 57 ? reader.GetInt(57) : -1,
                    reader.Data.Length > 8 ? reader.GetInt(8) : -1);
            }
        }

        // A valid Forever frame can still have unavailable combat data. Clear
        // readiness immediately, but keep clock and read-only metadata queues
        // advancing so users can inspect spells, bindings and action textures.
        bool restricted = HasRestrictedVitals(reader.Data) || HasRestrictedActions(reader.Data) || HasRestrictedAuras(reader.Data) || HasRestrictedCasts(reader.Data);
        if (restricted)
        {
            DataReady.Reset();
            if (GetElapsedTime(GlobalTime.LastChanged) >= TimeSpan.FromSeconds(1) ||
                probeCapture?.ProbeObservation is not { Health: not null, Power: not null })
                BotReady.Reset();
            if (!restrictedMode)
                ResetRestrictedOnlyReaders();
        }
        restrictedMode = restricted;

        long lastUpdate = GlobalTime.LastChanged;

        if (!GlobalTime.Updated(reader))
        {
            // Invalid sentinels leave the last decoded cells untouched. This
            // applies to unrestricted clients too: old coordinates must not
            // keep movement enabled while capture is black or frozen.
            if (GetElapsedTime(GlobalTime.LastChanged) >= TimeSpan.FromSeconds(1))
            {
                DataReady.Reset();
                BotReady.Reset();
            }
            return;
        }

        AvgUpdateLatency = GetElapsedTime(lastUpdate).TotalMilliseconds;

        bool inInitPhase = GlobalTime.Value < AddonTicks.INIT_PHASE;
        bool rolledBack = GlobalTime.Value < previousGlobalTime;
        if (inInitPhase || rolledBack)
        {
            if (refreshInProgress)
            {
                // Only the first low/rollback sample belongs to the flush we
                // explicitly requested. A later rollback means the addon
                // restarted again during the refresh and must still take the
                // normal production reset path.
                if (expectedResetObserved && rolledBack)
                {
                    int previousUnexpectedRollback = previousGlobalTime;
                    previousGlobalTime = GlobalTime.Value;
                    refreshInProgress = false;
                    ResetReaders(
                        AddonResetReason.GlobalTimeRollback,
                        previousUnexpectedRollback,
                        GlobalTime.Value);
                    return;
                }

                int previousExpected = previousGlobalTime;
                if (!expectedResetObserved)
                {
                    expectedResetObserved = true;
                    ExpectedRefreshResetCount++;
                    LogExpectedRefreshReset(logger, previousExpected, GlobalTime.Value);
                }

                // BeginRefresh already reset every reader. The low/rollback
                // value emitted by the requested addon flush command is expected. Do not
                // reset again, and do not skip this frame: if the capture starts
                // after INIT_PHASE, this may be the first frame containing the
                // queue header.
            }
            else
            {
                int previousUnexpected = previousGlobalTime;
                previousGlobalTime = GlobalTime.Value;
                ResetReaders(
                    rolledBack
                        ? AddonResetReason.GlobalTimeRollback
                        : AddonResetReason.GlobalTimeInitPhase,
                    previousUnexpected,
                    GlobalTime.Value);
                return;
            }
        }

        previousGlobalTime = GlobalTime.Value;

        if (restricted)
        {
            // Keep the restricted-runtime allowlist fresh. Readers for aura
            // state and action usability are intentionally excluded because
            // the Forever client publishes sentinels for those cells.
            UpdateRestrictedSafeReaders(reader);
            // Other restricted cells do not imply that the independent aura
            // masks are unavailable. Keep those masks current when readable.
            if (!HasRestrictedAuras(reader.Data))
            {
                foreach (IReader current in readers)
                {
                    if (current is BuffStatus<IPlayer> or BuffStatus<IFocus> or TargetDebuffStatus)
                        current.Update(reader);
                }
            }
            UpdateTargetNames();
            CompleteQueueReinitialization();
            if (CanStartRestrictedBot()) BotReady.Set();
            else BotReady.Reset();
            return;
        }

        ReadOnlySpan<IReader> span = readers.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            span[i].Update(reader);
        }

        UpdateTargetNames();

        // Queue readers are useful metadata, but they are not required to accept
        // a live frame. In particular, some clients delay or omit queue headers;
        // keep consuming them in the background without holding Init/Start hostage.
        CompleteQueueReinitialization();

        if (IsForeverClient(reader.Data) && !HasWorldStateInitialized())
        {
            DataReady.Reset();
            BotReady.Reset();
            return;
        }
        DataReady.Set();
        BotReady.Set();
    }

    private void UpdateRestrictedSafeReaders(IAddonDataProvider provider)
    {
        ReadOnlySpan<IReader> span = readers.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            IReader current = span[i];
            if (current is PlayerReader or AddonBits or SpellInRange or Stance or CombatLog or TextReader or
                EquipmentReader or BagReader or GossipReader or SpellBookReader or TalentReader or TrainerReader or
                KeyBindingsReader or ActionBarTextureReader or ActionBarMacroReader or ActionBarCostReader or
                ActionBarCooldownReader or ActionBarCastTimeReader or CastEventReader ||
                current is ActionBarBits<ICurrentAction>)
                current.Update(provider);
        }
    }

    private void ResetRestrictedOnlyReaders()
    {
        ReadOnlySpan<IReader> span = readers.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            IReader current = span[i];
            bool safe = current is PlayerReader or AddonBits or SpellInRange or Stance or CombatLog or TextReader or
                EquipmentReader or BagReader or GossipReader or SpellBookReader or TalentReader or TrainerReader or
                KeyBindingsReader or ActionBarTextureReader or ActionBarMacroReader or ActionBarCostReader or
                ActionBarCooldownReader or ActionBarCastTimeReader or CastEventReader ||
                current is ActionBarBits<ICurrentAction>;
            if (!safe) current.Reset();
        }
    }

    private void UpdateTargetNames()
    {
        bool targetIsPlayer = (reader.GetInt(8) & (1 << 21)) != 0;
        bool matchingName = targetIsPlayer && (!IsForeverClient(reader.Data) ||
            textReader.LastTargetNameGuid == playerReader.TargetGuid);
        TargetName = matchingName ? textReader.LastTargetName :
            playerReader.TargetId > 0 && creatureDb.Entries.TryGetValue(playerReader.TargetId, out Creature target)
                ? target.Name : string.Empty;
        MouseOverName = playerReader.MouseOverId > 0 && creatureDb.Entries.TryGetValue(playerReader.MouseOverId, out Creature mouseOver)
            ? mouseOver.Name : string.Empty;
    }

    private bool CanStartRestrictedBot()
    {
        if (!IsForeverClient(reader.Data) || probeCapture?.ProbeObservation is not { Health: not null, Power: not null })
            return false;
        if (GetElapsedTime(GlobalTime.LastChanged) >= TimeSpan.FromSeconds(1)) return false;
        return HasWorldStateInitialized();
    }

    private bool HasWorldStateInitialized() =>
        playerReader.UIMapId.Value != 0 && playerReader.Class is not UnitClass.None &&
        playerReader.WorldMapArea.UIMapId == playerReader.UIMapId.Value &&
        ((reader.GetInt(100) & AddonBits.PositionKnownMask) != 0 || playerReader.MapX != 0 || playerReader.MapY != 0) &&
        playerReader.MapX is >= 0 and <= 100 && playerReader.MapY is >= 0 and <= 100;

    private static bool IsForeverClient(ReadOnlySpan<int> data) => data.Length > 46 && data[46] % 100 == 20;

    private bool CompleteQueueReinitialization()
    {
        if (!awaitingReinitialization) return true;
        awaitingReinitialization = false;
        refreshInProgress = false;
        expectedResetObserved = false;
        float elapsed = (float)GetElapsedTime(reinitStartTime).TotalSeconds;
        LogReinitComplete(logger, elapsed,
            spellBookReader.IsInitialized, keyBindingsReader.IsInitialized, textureReader.IsInitialized);
        return true;
    }

    public static bool HasRestrictedVitals(ReadOnlySpan<int> data)
    {
        const int restricted = 16777215;
        if (data.Length <= 90 || data[46] % 100 != 20) return false;
        return (data.Length > 100 && (data[100] & AddonBits.PetHealthPercentMask) != 0) ||
            data[10] == restricted || data[11] == restricted ||
            data[12] == restricted || data[13] == restricted ||
            data[14] == restricted || data[15] == restricted ||
            data[18] == restricted || data[19] == restricted ||
            data[38] == restricted || data[39] == restricted ||
            data[89] == restricted || data[90] == restricted;
    }

    public static bool HasRestrictedActions(ReadOnlySpan<int> data)
    {
        if (data.Length <= 88 || data[46] % 100 != 20) return false;
        for (int i = 30; i <= 34; i++)
            if (data[i] == 16777215) return true;
        return data[75] == 16777215 || data[88] == 16777215;
    }

    public static bool HasRestrictedCasts(ReadOnlySpan<int> data) =>
        data.Length > 58 && data[46] % 100 == 20 &&
        (data[53] == 16777215 || data[58] == 16777215);

    public static bool HasRestrictedAuras(ReadOnlySpan<int> data) =>
        data.Length > 100 && data[46] % 100 == 20 && (data[100] & (1 << 19)) != 0;

    public void SessionReset()
    {
        combatLog.Reset();
    }

    public void FullReset()
    {
        ResetReaders(AddonResetReason.Other, previousGlobalTime, GlobalTime.Value);
    }

    /// <summary>
    /// Starts the one official refresh transaction used by live diagnostics.
    /// The following low/init GlobalTime value is produced by the requested
    /// Lua addon flush command, so AddonReader.Update must observe it without resetting
    /// the readers a second time.
    /// </summary>
    public void BeginRefresh()
    {
        refreshInProgress = true;
        expectedResetObserved = false;
        ResetReaders(AddonResetReason.ManualRefresh, previousGlobalTime, GlobalTime.Value);
    }

    private void ResetReaders(AddonResetReason reason, int previous, int current)
    {
        ReadOnlySpan<IReader> span = readers.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            span[i].Reset();
        }

        DataReady.Reset();
        BotReady.Reset();
        awaitingReinitialization = true;
        reinitStartTime = GetTimestamp();
        FullResetCount++;
        LastResetReason = reason;
        LogFullReset(logger, reason, previous, current);

        SessionReset();
    }

    public void UpdateUI()
    {
        AddonDataChanged?.Invoke();
    }

    [LoggerMessage(
        EventId = 100,
        Level = LogLevel.Information,
        Message = "FullReset Reason={reason} Previous={previous} Current={current}: pausing bot until readers reinitialize")]
    static partial void LogFullReset(
        ILogger logger,
        AddonResetReason reason,
        int previous,
        int current);

    [LoggerMessage(
        EventId = 102,
        Level = LogLevel.Information,
        Message = "Expected refresh GlobalTime reset observed Previous={previous} Current={current}")]
    static partial void LogExpectedRefreshReset(ILogger logger, int previous, int current);

    [LoggerMessage(
        EventId = 101,
        Level = LogLevel.Information,
        Message = "Core addon frame ready after {elapsedSec:F1}s; metadata queues initialized: spells={spellsReady}, bindings={bindingsReady}, textures={texturesReady}")]
    static partial void LogReinitComplete(
        ILogger logger, float elapsedSec, bool spellsReady, bool bindingsReady, bool texturesReady);
}
