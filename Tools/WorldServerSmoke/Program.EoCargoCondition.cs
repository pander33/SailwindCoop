using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestEoCargoCondition()
    {
        const ModFeatures enabled = ModFeatures.EconomyOverhaul | ModFeatures.EconomyCargoCondition124;
        Assert(ModCapabilityMap.ClampClientFlags("DogEggz.EconomyOverhaul", (ulong)enabled) == enabled &&
            ModCapabilityMap.ClampClientFlags("unknown", (ulong)enabled) == 0, "EO cargo capability escaped its GUID");
        var vanilla = new float[] { 1, 2, 3, 4, 5 };
        var row = new EoCargoCondition(81.25f, 19.5f, 30, 0.6f);
        var values = row.Append(vanilla);
        Assert(values.Take(5).SequenceEqual(vanilla) && row.Matches(values) && row.Fragile && row.Opened &&
            row.Exposure == 2 && row.Wetting && !row.Drying && !row.IsPristine, "EO physical fields");
        var item = new ItemRecord { ItemId = 51, PrefabIndex = 42, ItemRevision = 7, Health = 13, ExtraValues = values };
        bool Accept(float[] data, uint revision = 8, ModFeatures mask = enabled) =>
            WorldServerHost.AcceptCondition(mask, 42, data, item, revision);
        Assert(!Accept(values, 6) && !Accept(values, 8, ModFeatures.EconomyOverhaul) &&
            Accept(values, 7) && Accept(vanilla, 7, 0), "revision, legacy or negotiation gate");
        var dry = new EoCargoCondition(99, 19.5f, 45, 0).Append(null);
        Assert(Accept(dry) && !Accept(dry, 7) && !Accept(new EoCargoCondition(99, 0, 45, 0).Append(null)) &&
            !Accept(new EoCargoCondition(99, 19.5f, 37, 0).Append(null)), "repaired impact, reopened or stale cargo");
        foreach (var bad in new (int, float)[] { (6, float.NaN), (6, 101), (7, -1), (7, float.PositiveInfinity),
            (8, 1.5f), (8, 3), (8, 64), (9, -1), (9, float.NaN) })
        {
            var broken = (float[])values.Clone();
            broken[bad.Item1] = bad.Item2;
            Assert(!Accept(broken), "invalid EO physical state accepted");
        }
        Assert(!Accept(values.Take(9).ToArray()) && !Accept(values.Concat(new float[] { 1 }).ToArray()), "EO extension length");
        var writer = new NetDataWriter();
        new ItemStateMsg { InstanceId = 51, PrefabIndex = 42, Extras = values, Health = 13 }.Serialize(writer);
        var state = new ItemStateMsg();
        state.Deserialize(new NetDataReader(writer.CopyData()));
        Assert(row.Matches(state.Extras) && state.Health == 13 && state.InstanceId == 51, "EO overwrote vanilla health");
        writer.Reset();
        new SpawnObjectMsg { InstanceId = 51, PrefabIndex = 42, Extras = values, Health = 13 }.Serialize(writer);
        var spawn = new SpawnObjectMsg();
        spawn.Deserialize(new NetDataReader(writer.CopyData()));
        Assert(row.Matches(spawn.Extras) && spawn.Health == 13 && spawn.InstanceId == 51, "EO spawn extension");

        var db = WorldDatabase.CreateDefault("eo-conditions");
        db.Items.Add(item.ItemId, item);
        var raw = db.SerializeWorldState();
        var restored = new WorldDatabase();
        restored.LoadWorldState(raw);
        Assert(row.Matches(restored.Items[51].ExtraValues) && restored.Items[51].Health == 13 &&
            raw.SequenceEqual(restored.SerializeWorldState()), "checkpoint did not preserve EO cargo");
        byte[] Join(bool enabledForPeer) => restored.BuildJoinBootstrapRaw(Guid.Empty, 99, true, enabledForPeer);
        var legacy = Join(false);
        var modern = Join(true);
        Assert(JoinBootstrapCodec.Decode(legacy).Items.Single().ExtraValues.SequenceEqual(vanilla) &&
            modern.Length == legacy.Length + 20 && row.Matches(JoinBootstrapCodec.Decode(modern).Items.Single().ExtraValues),
            "legacy or negotiated JBOT extension");
        foreach (var invalid in new[] { modern.Take(modern.Length - 1).ToArray(), modern.Concat(new byte[] { 0 }).ToArray() })
        {
            try { JoinBootstrapCodec.Decode(invalid); throw new Exception("accepted invalid JBOT extension"); }
            catch (InvalidDataException) { }
        }
        // EO 1.3.3: the purchase survives a sender without it, a checkpoint and a join.
        var bought = new EoCargoPurchase(70001, 2, 7, 0.05f);
        var priced = new EoCargoCondition(81.25f, 19.5f, 30, 0.6f, bought);
        var pricedValues = priced.Append(vanilla);
        Assert(values.Length == 10 && pricedValues.Length == 15 && priced.Matches(pricedValues) && !row.Matches(pricedValues) &&
            pricedValues.Take(5).SequenceEqual(vanilla), "EO purchase row");
        Assert(new EoCargoCondition(1, 0, 0, 0, new EoCargoPurchase(int.MaxValue, 31, ushort.MaxValue, 1f)) is var most &&
            most.Matches(most.Append(null)), "the largest purchase loses digits in float slots");
        foreach (var bad in new (int, float)[] { (10, -1), (10, 32768), (11, 0.5f), (11, 65536), (12, 32), (13, 0), (14, 1.5f), (14, float.NaN) })
        {
            var broken = (float[])pricedValues.Clone();
            broken[bad.Item1] = bad.Item2;
            Assert(!Accept(broken), "invalid EO purchase accepted");
        }
        item.ExtraValues = pricedValues;
        Assert(Accept(values, 7) && Accept(dry) && row.KeepPurchase(priced).Same(priced), "a repeat without the purchase was refused or erased it");
        var pricedDb = WorldDatabase.CreateDefault("eo-purchases");
        pricedDb.Items.Add(item.ItemId, item);
        pricedDb.Items.Add(52, new ItemRecord { ItemId = 52, PrefabIndex = 42, ItemRevision = 1, ExtraValues = row.Append(vanilla) });
        var pricedLoaded = new WorldDatabase();
        pricedLoaded.LoadWorldState(pricedDb.SerializeWorldState());
        var pricedJoin = JoinBootstrapCodec.Decode(pricedLoaded.BuildJoinBootstrapRaw(Guid.Empty, 99, true, true)).Items;
        Assert(priced.Matches(pricedLoaded.Items[51].ExtraValues) && row.Matches(pricedLoaded.Items[52].ExtraValues) &&
            priced.Matches(pricedJoin.Single(i => i.ItemId == 51).ExtraValues) && row.Matches(pricedJoin.Single(i => i.ItemId == 52).ExtraValues),
            "checkpoint or join lost an EO purchase");

        restored.Items[51].Placement = ItemPlacementKind.Tombstone;
        db.LoadWorldState(restored.SerializeWorldState());
        Assert(!EoCargoCondition.Tagged(db.Items[51].ExtraValues), "retired EO condition resurrected");
    }
}
