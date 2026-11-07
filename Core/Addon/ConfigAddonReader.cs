using System;
using System.Threading;

namespace Core.Addon;

public sealed class ConfigAddonReader : IAddonReader
{
    private readonly IAddonDataProvider reader;

    public double AvgUpdateLatency => throw new NotImplementedException();
    public string TargetName => throw new NotImplementedException();

    public ManualResetEventSlim DataReady { get; }
    public ManualResetEventSlim BotReady { get; }
    public bool CanRunBot => BotReady.IsSet;
    public string BotReadinessReason => CanRunBot ? string.Empty : "插件帧尚未就绪";

    public event Action? AddonDataChanged;

    public ConfigAddonReader(IAddonDataProvider reader, ManualResetEventSlim resetEvent)
    {
        this.reader = reader;
        DataReady = resetEvent;
        BotReady = resetEvent;
    }

    public void FullReset()
    {
        DataReady.Reset();
        BotReady.Reset();
    }

    public void BeginRefresh() => FullReset();

    public void Update()
    {
        reader.UpdateData();
        DataReady.Set();
    }

    public void UpdateUI()
    {
        AddonDataChanged?.Invoke();
    }

    public void SessionReset()
    {
        throw new NotImplementedException();
    }
}
