using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SailwindWorldMap.ServerPlugin;

internal sealed class AtlasCurrencyDef
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("key")]
    public string Key { get; init; } = "";

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("symbol")]
    public string Symbol { get; init; } = "";

    [JsonPropertyName("shortName")]
    public string ShortName { get; init; } = "";
}

internal sealed class AtlasRegionDef
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("key")]
    public string Key { get; init; } = "";

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("currency")]
    public string Currency { get; init; } = "";

    [JsonPropertyName("currencyIndex")]
    public int CurrencyIndex { get; init; }

    [JsonPropertyName("color")]
    public string Color { get; init; } = "";

    [JsonPropertyName("centerX")]
    public double CenterX { get; init; }

    [JsonPropertyName("centerZ")]
    public double CenterZ { get; init; }

    [JsonPropertyName("radiusMeters")]
    public double RadiusMeters { get; init; }
}

internal sealed class AtlasPortDef
{
    [JsonPropertyName("portIndex")]
    public int PortIndex { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("region")]
    public int Region { get; init; }

    [JsonPropertyName("hub")]
    public bool Hub { get; init; }

    [JsonPropertyName("x")]
    public double X { get; init; }

    [JsonPropertyName("z")]
    public double Z { get; init; }
}

internal sealed class AtlasGoodDef
{
    [JsonPropertyName("goodIndex")]
    public int GoodIndex { get; init; }

    [JsonPropertyName("prefabIndex")]
    public int PrefabIndex { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("nativeRegion")]
    public int NativeRegion { get; init; }

    [JsonPropertyName("size")]
    public string Size { get; init; } = "";
}

internal sealed class AtlasProjectionDef
{
    [JsonPropertyName("metersPerDegree")]
    public double MetersPerDegree { get; init; } = 9000.0;

    [JsonPropertyName("latZeroOffsetDeg")]
    public double LatZeroOffsetDeg { get; init; } = 36.0;
}

internal sealed class WorldMapAtlasDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("source")]
    public string Source { get; init; } = "vanilla";

    [JsonPropertyName("atlasHash")]
    public string AtlasHash { get; set; } = "";

    [JsonPropertyName("projection")]
    public AtlasProjectionDef Projection { get; init; } = new();

    [JsonPropertyName("currencies")]
    public AtlasCurrencyDef[] Currencies { get; set; } = [];

    [JsonPropertyName("regions")]
    public AtlasRegionDef[] Regions { get; set; } = [];

    [JsonPropertyName("ports")]
    public AtlasPortDef[] Ports { get; set; } = [];

    [JsonPropertyName("goods")]
    public AtlasGoodDef[] Goods { get; set; } = [];
}

internal static class VanillaSailwindAtlas
{
    public static readonly AtlasCurrencyDef[] Currencies =
    [
        new() { Id = 0, Key = "lions", Name = "Al'Ankh Lions", Symbol = "A", ShortName = "Lions" },
        new() { Id = 1, Key = "dragons", Name = "Emerald Dragons", Symbol = "E", ShortName = "Dragons" },
        new() { Id = 2, Key = "crowns", Name = "Aestrin Crowns", Symbol = "C", ShortName = "Crowns" },
        new() { Id = 3, Key = "gold", Name = "Gold Lions", Symbol = "G", ShortName = "Gold" },
    ];

    public static readonly AtlasRegionDef[] Regions =
    [
        new() { Id = 0, Key = "alankh", Name = "Al'Ankh", Currency = "Al'Ankh Lions", CurrencyIndex = 0, Color = "#d49b4b", CenterX = -44500.0, CenterZ = -39000.0, RadiusMeters = 17500.0 },
        new() { Id = 1, Key = "emerald", Name = "Emerald Archipelago", Currency = "Emerald Dragons", CurrencyIndex = 1, Color = "#38a169", CenterX = 43000.0, CenterZ = -40500.0, RadiusMeters = 13500.0 },
        new() { Id = 2, Key = "aestrin", Name = "Aestrin", Currency = "Aestrin Crowns", CurrencyIndex = 2, Color = "#5b8fd9", CenterX = 6000.0, CenterZ = 39500.0, RadiusMeters = 11500.0 },
        new() { Id = 3, Key = "lagoon", Name = "Fire Fish Lagoon", Currency = "Emerald Dragons", CurrencyIndex = 1, Color = "#2b9e8f", CenterX = 26400.0, CenterZ = -70200.0, RadiusMeters = 6000.0 },
    ];

    public static readonly AtlasPortDef[] Ports =
    [
        new() { PortIndex = 0, Name = "Gold Rock City", Region = 0, Hub = true, X = -43634.7, Z = -44085.9 },
        new() { PortIndex = 1, Name = "Al'Nilem", Region = 0, Hub = false, X = -49032.2, Z = -42919.4 },
        new() { PortIndex = 2, Name = "Neverdin", Region = 0, Hub = false, X = -48883.1, Z = -45969.9 },
        new() { PortIndex = 3, Name = "Albacore Town", Region = 0, Hub = false, X = -40468.1, Z = -46660.4 },
        new() { PortIndex = 4, Name = "Alchemist's Island", Region = 0, Hub = false, X = -43817.9, Z = -47970.2 },
        new() { PortIndex = 5, Name = "Al'Ankh Academy", Region = 0, Hub = false, X = -48307.4, Z = -40307.2 },
        new() { PortIndex = 6, Name = "Oasis", Region = 0, Hub = false, X = -45691.7, Z = -29284.2 },
        new() { PortIndex = 9, Name = "Dragon Cliffs", Region = 1, Hub = true, X = 42947.3, Z = -41899.4 },
        new() { PortIndex = 10, Name = "Sanctuary", Region = 1, Hub = false, X = 46179.8, Z = -37093.3 },
        new() { PortIndex = 11, Name = "Crab Beach", Region = 1, Hub = false, X = 43987.3, Z = -38791.5 },
        new() { PortIndex = 12, Name = "New Port", Region = 1, Hub = false, X = 42656.5, Z = -35039.8 },
        new() { PortIndex = 13, Name = "Sage Hills", Region = 1, Hub = false, X = 40588.2, Z = -45954.8 },
        new() { PortIndex = 14, Name = "Serpent Isle", Region = 1, Hub = false, X = 39615.5, Z = -37908.5 },
        new() { PortIndex = 15, Name = "Fort Aestrin", Region = 2, Hub = true, X = 5720.0, Z = 39008.4 },
        new() { PortIndex = 16, Name = "Sunspire", Region = 2, Hub = false, X = 8444.3, Z = 37855.7 },
        new() { PortIndex = 17, Name = "Mount Malefic", Region = 2, Hub = false, X = 10468.8, Z = 35422.0 },
        new() { PortIndex = 18, Name = "Siren Song", Region = 2, Hub = false, X = 5187.5, Z = 42780.7 },
        new() { PortIndex = 19, Name = "Eastwind", Region = 2, Hub = false, X = 1948.7, Z = 44146.4 },
        new() { PortIndex = 20, Name = "Happy Bay", Region = 2, Hub = true, X = 32233.4, Z = -5727.2 },
        new() { PortIndex = 21, Name = "Chronos", Region = 2, Hub = false, X = 201823.3, Z = 21549.6 },
        new() { PortIndex = 22, Name = "Kicia Bay", Region = 3, Hub = false, X = 26042.2, Z = -70993.3 },
        new() { PortIndex = 23, Name = "Fire Fish Town", Region = 3, Hub = false, X = 28401.3, Z = -70686.5 },
        new() { PortIndex = 24, Name = "On'na", Region = 3, Hub = false, X = 25442.4, Z = -69426.7 },
        new() { PortIndex = 25, Name = "Sen'na", Region = 3, Hub = false, X = 24594.2, Z = -69832.5 },
        new() { PortIndex = 26, Name = "Aestra Abbey", Region = 2, Hub = false, X = 3119.7, Z = 39209.1 },
        new() { PortIndex = 27, Name = "Fey Valley", Region = 2, Hub = false, X = 6588.7, Z = 42401.5 },
        new() { PortIndex = 28, Name = "Firefly Grotto", Region = 2, Hub = false, X = 7159.6, Z = 40847.0 },
        new() { PortIndex = 29, Name = "Turtle Island", Region = 1, Hub = false, X = 47305.8, Z = -41074.8 },
        new() { PortIndex = 30, Name = "Dead Cove", Region = 1, Hub = false, X = 38568.3, Z = -40140.3 },
        new() { PortIndex = 31, Name = "Old Ankh Town", Region = 0, Hub = false, X = -45172.2, Z = -47318.2 },
        new() { PortIndex = 32, Name = "Mirage Mountain", Region = 0, Hub = false, X = -40507.0, Z = -26403.5 },
        new() { PortIndex = 33, Name = "Saffron Island", Region = 0, Hub = false, X = -37751.7, Z = -17208.1 },
    ];

    public static readonly AtlasGoodDef[] Goods =
    [
        new() { GoodIndex = 1, PrefabIndex = 1, Name = "Salmon", NativeRegion = 1, Size = "standard" },
        new() { GoodIndex = 2, PrefabIndex = 2, Name = "Dates", NativeRegion = 0, Size = "small" },
        new() { GoodIndex = 3, PrefabIndex = 3, Name = "Coconuts", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 4, PrefabIndex = 4, Name = "Lamb", NativeRegion = 0, Size = "standard" },
        new() { GoodIndex = 5, PrefabIndex = 5, Name = "Tea", NativeRegion = 1, Size = "standard" },
        new() { GoodIndex = 6, PrefabIndex = 6, Name = "Tuna", NativeRegion = 0, Size = "standard" },
        new() { GoodIndex = 7, PrefabIndex = 7, Name = "Cheese", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 8, PrefabIndex = 8, Name = "Goat Cheese", NativeRegion = 0, Size = "standard" },
        new() { GoodIndex = 9, PrefabIndex = 9, Name = "Sunspot Fish", NativeRegion = 0, Size = "standard" },
        new() { GoodIndex = 10, PrefabIndex = 10, Name = "Water", NativeRegion = -1, Size = "barrel" },
        new() { GoodIndex = 11, PrefabIndex = 11, Name = "Rum", NativeRegion = -1, Size = "barrel" },
        new() { GoodIndex = 12, PrefabIndex = 12, Name = "Beer", NativeRegion = -1, Size = "barrel" },
        new() { GoodIndex = 13, PrefabIndex = 13, Name = "Wine", NativeRegion = -1, Size = "barrel" },
        new() { GoodIndex = 14, PrefabIndex = 14, Name = "North Fish", NativeRegion = 2, Size = "standard" },
        new() { GoodIndex = 15, PrefabIndex = 15, Name = "Sausages", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 16, PrefabIndex = 16, Name = "Pork", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 17, PrefabIndex = 17, Name = "Bananas", NativeRegion = -1, Size = "large" },
        new() { GoodIndex = 18, PrefabIndex = 18, Name = "Trout", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 19, PrefabIndex = 19, Name = "Eel", NativeRegion = 1, Size = "small" },
        new() { GoodIndex = 20, PrefabIndex = 20, Name = "Gems", NativeRegion = -1, Size = "small" },
        new() { GoodIndex = 21, PrefabIndex = 21, Name = "Iron", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 22, PrefabIndex = 22, Name = "Gold", NativeRegion = -1, Size = "small" },
        new() { GoodIndex = 23, PrefabIndex = 23, Name = "Copper", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 24, PrefabIndex = 24, Name = "Spices", NativeRegion = 0, Size = "barrel" },
        new() { GoodIndex = 25, PrefabIndex = 25, Name = "Grain", NativeRegion = 2, Size = "large" },
        new() { GoodIndex = 26, PrefabIndex = 26, Name = "Medicine", NativeRegion = -1, Size = "small" },
        new() { GoodIndex = 27, PrefabIndex = 27, Name = "Seafood", NativeRegion = -1, Size = "small" },
        new() { GoodIndex = 28, PrefabIndex = 28, Name = "Silk", NativeRegion = 0, Size = "standard" },
        new() { GoodIndex = 29, PrefabIndex = 29, Name = "Generic Goods", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 30, PrefabIndex = 30, Name = "Books", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 31, PrefabIndex = 201, Name = "Venison", NativeRegion = 2, Size = "standard" },
        new() { GoodIndex = 32, PrefabIndex = 202, Name = "Truffles", NativeRegion = 2, Size = "small" },
        new() { GoodIndex = 33, PrefabIndex = 203, Name = "Tools", NativeRegion = -1, Size = "large" },
        new() { GoodIndex = 34, PrefabIndex = 204, Name = "Sculptures", NativeRegion = -1, Size = "very large" },
        new() { GoodIndex = 35, PrefabIndex = 205, Name = "Logs", NativeRegion = -1, Size = "huge" },
        new() { GoodIndex = 36, PrefabIndex = 206, Name = "Mead", NativeRegion = -1, Size = "barrel" },
        new() { GoodIndex = 37, PrefabIndex = 207, Name = "White Tobacco", NativeRegion = 0, Size = "small" },
        new() { GoodIndex = 38, PrefabIndex = 208, Name = "Green Tobacco", NativeRegion = 1, Size = "small" },
        new() { GoodIndex = 39, PrefabIndex = 209, Name = "Black Tobacco", NativeRegion = 2, Size = "small" },
        new() { GoodIndex = 40, PrefabIndex = 210, Name = "Brown Tobacco", NativeRegion = -1, Size = "small" },
        new() { GoodIndex = 41, PrefabIndex = 211, Name = "Blue Tobacco", NativeRegion = 1, Size = "small" },
        new() { GoodIndex = 42, PrefabIndex = 212, Name = "Rice", NativeRegion = 1, Size = "large" },
        new() { GoodIndex = 43, PrefabIndex = 213, Name = "Oranges", NativeRegion = 1, Size = "medium" },
        new() { GoodIndex = 44, PrefabIndex = 214, Name = "Forest Mushrooms", NativeRegion = -1, Size = "small" },
        new() { GoodIndex = 46, PrefabIndex = 216, Name = "Cave Mushrooms", NativeRegion = -1, Size = "small" },
        new() { GoodIndex = 47, PrefabIndex = 217, Name = "Lumber", NativeRegion = -1, Size = "very large" },
        new() { GoodIndex = 48, PrefabIndex = 218, Name = "Nails", NativeRegion = 2, Size = "standard" },
        new() { GoodIndex = 49, PrefabIndex = 219, Name = "Leather", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 50, PrefabIndex = 220, Name = "Rabbit Furs", NativeRegion = 1, Size = "small" },
        new() { GoodIndex = 51, PrefabIndex = 221, Name = "Mail", NativeRegion = -1, Size = "small" },
        new() { GoodIndex = 52, PrefabIndex = 222, Name = "Wool", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 53, PrefabIndex = 223, Name = "Olive Oil", NativeRegion = 2, Size = "barrel" },
        new() { GoodIndex = 54, PrefabIndex = 224, Name = "Apples", NativeRegion = 2, Size = "standard" },
        new() { GoodIndex = 55, PrefabIndex = 225, Name = "Marble", NativeRegion = 2, Size = "very large" },
        new() { GoodIndex = 56, PrefabIndex = 226, Name = "Silver", NativeRegion = -1, Size = "small" },
        new() { GoodIndex = 57, PrefabIndex = 227, Name = "Sulfur", NativeRegion = -1, Size = "barrel" },
        new() { GoodIndex = 58, PrefabIndex = 228, Name = "Cider", NativeRegion = 2, Size = "barrel" },
        new() { GoodIndex = 59, PrefabIndex = 229, Name = "Hemp", NativeRegion = -1, Size = "standard" },
        new() { GoodIndex = 60, PrefabIndex = 230, Name = "Dyes", NativeRegion = -1, Size = "small" },
        new() { GoodIndex = 61, PrefabIndex = 231, Name = "Rubber", NativeRegion = 1, Size = "barrel" },
        new() { GoodIndex = 62, PrefabIndex = 232, Name = "Coffee", NativeRegion = 0, Size = "barrel" },
        new() { GoodIndex = 63, PrefabIndex = 233, Name = "Salt", NativeRegion = -1, Size = "barrel" },
        new() { GoodIndex = 64, PrefabIndex = 234, Name = "Saffron", NativeRegion = 0, Size = "small" },
    ];

    public static byte[] BuildDefaultAtlasJsonBytes()
    {
        var doc = new WorldMapAtlasDocument
        {
            SchemaVersion = 1,
            Source = "vanilla",
            Projection = new AtlasProjectionDef(),
            Currencies = Currencies,
            Regions = Regions,
            Ports = Ports,
            Goods = Goods,
        };
        return SerializeWithHash(doc);
    }

    public static byte[] SerializeWithHash(WorldMapAtlasDocument doc)
    {
        doc.AtlasHash = "";
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(doc, new JsonSerializerOptions { WriteIndented = false });
        doc.AtlasHash = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant()[..16];
        return JsonSerializer.SerializeToUtf8Bytes(doc, new JsonSerializerOptions { WriteIndented = false });
    }
}
