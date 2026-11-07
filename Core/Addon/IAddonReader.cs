using System;
using System.Threading;

namespace Core;

public interface IAddonReader
{
    double AvgUpdateLatency { get; }

    string TargetName { get; }

    event Action? AddonDataChanged;

    ManualResetEventSlim DataReady { get; }

    /// <summary>Signals that the active runtime has enough trustworthy data to execute.</summary>
    ManualResetEventSlim BotReady { get; }

    bool CanRunBot { get; }

    string BotReadinessReason { get; }

    void FullReset();

    /// <summary>Begins an explicit addon refresh before issuing its flush command.</summary>
    void BeginRefresh();

    void Update();
    void UpdateUI();
    void SessionReset();
}
