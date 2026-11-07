using SixLabors.ImageSharp;

using System;

namespace Core;

public readonly record struct DataFrameConfig
{
    public int Version { get; }
    public Version AddonVersion { get; }
    public Rectangle Rect { get; }
    public DataFrameMeta Meta { get; }
    public DataFrame[] Frames { get; }
    public ProbeLayout? Probe { get; }

    public DataFrameConfig(int version, Version addonVersion, Rectangle rect, DataFrameMeta meta, DataFrame[] frames, ProbeLayout? probe = null)
    {
        Version = version;
        this.AddonVersion = addonVersion;
        this.Rect = rect;
        this.Meta = meta;
        this.Frames = frames;
        this.Probe = probe;
    }
}
