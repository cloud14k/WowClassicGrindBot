using System;

namespace SharedLib;

public sealed class StartupClientVersion
{
    public const string ForeverProductId = "wow_cn_beta";
    public const string ForeverLiveProductId = "wowf";

    public static bool IsForeverProduct(string? product) =>
        string.Equals(product, ForeverProductId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(product, ForeverLiveProductId, StringComparison.OrdinalIgnoreCase);

    public ClientVersion Version { get; }

    public string Path { get; }

    public string Product { get; }

    public int? Build { get; }

    public bool IsForever => Version == ClientVersion.Forever;

    public StartupClientVersion(Version v)
        : this(v, "", null)
    {
    }

    public StartupClientVersion(Version v, string? product, int? build)
    {
        Product = product?.Trim() ?? "";
        Build = build;

        if (IsForeverProduct(Product))
        {
            Version = ClientVersion.Forever;
            Path = "forever";
            return;
        }

        (Version, Path) = v switch
        {
            // --- Classic branch ---
            { Major: 1, Minor: >= 13 and <= 15 } => (ClientVersion.SoM, "som"), // Vanilla / SoM
            { Major: 2, Minor: >= 5 } => (ClientVersion.TBC, "tbc"),  // TBC Classic
            { Major: 3, Minor: >= 4 } => (ClientVersion.Wrath, "wrath"),
            { Major: 4, Minor: >= 4 } => (ClientVersion.Cata, "cata"),
            { Major: 5, Minor: >= 5 } => (ClientVersion.Mop, "mop"),

            // --- Legacy branch ---
            { Major: 1, Minor: <= 12 } => (ClientVersion.Legacy_Vanilla, "legacy_vanilla"),
            { Major: 2, Minor: <= 4 } => (ClientVersion.Legacy_TBC, "legacy_tbc"),
            { Major: 3, Minor: <= 3 } => (ClientVersion.Legacy_Wrath, "legacy_wrath"),
            { Major: 4, Minor: <= 3 } => (ClientVersion.Legacy_Cata, "legacy_cata"),
            { Major: 5, Minor: <= 4 } => (ClientVersion.Legacy_Mop, "legacy_mop"),

            // --- Retail fallback ---
            { Major: >= 9 } => (ClientVersion.Retail, "retail"),

            _ => (ClientVersion.None, "unknown")
        };
    }

}
