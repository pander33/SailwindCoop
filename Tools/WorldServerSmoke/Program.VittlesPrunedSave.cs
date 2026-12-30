using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal partial class Program
{
    private static void TestVittlesPrunedAfterEating(string root)
    {
        var cfg = NativeConsumeConfig("vittles-pruned-food");
        var world = Path.Combine(root, cfg.WorldId);
        const uint id = 71043;
        var owner = Guid.NewGuid();
        var original = new Dictionary<string, string>{["Vittles.baked"] = id.ToString(), ["OtherMod.keep"] = "untouched"};
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            db.GetOrCreatePlayer(owner, "Baker", "");
            db.Items[id] = HeldConsume(id, 43, owner, 1, 2);
            var body = GalleyScopedItem.Pack(43, 0, 0, BitConverter.GetBytes(1 << 6));
            var stamp = new byte[9 + body.Length]; stamp[0] = 1; body.CopyTo(stamp, 9);
            Assert(host.ModApi.TryWriteState(GalleyScopedItem.ModId, ModStateScope.Item, GalleyScopedItem.Key, Guid.Empty, id, "", stamp,
                ModVisibility.Public, ModWritePolicy.ScopeAuthorityOnly, true, false, out uint rev) && rev == 1, "first durable baked item");
            VanillaExportState.CaptureModData(db, original);
            Assert(host.WriteEmbeddedCheckpoint() != null, "publish bound bread before eating");
            OwnerExportView.RequireSoloExportable(db);
            var eat = EatDrink(NativeEatDrinkKind.Eat, db.WorldEpoch, 21, db.LastOperationId, 1, db.Items[id]);
            Assert(new NativeConsumptionWal(host.WalTx).TryCommit(owner, eat, db.Items[id],
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out _, out var after, out _, out _) &&
                after.Placement == ItemPlacementKind.Tombstone, "actual native consumption must remove last scoped item");
            Assert(host.WriteEmbeddedCheckpoint() != null &&
                host.ModApi.EnumerateKeys(GalleyScopedItem.ModId).Count == 0, "ordinary checkpoint pruned last scoped row");
            host.SimulateCrashDispose();
        }
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var saved, out _, out _) &&
            (saved.RequiredDurableFeatures & DurableWorldFeatures.VittlesScopedItemsV1) != 0, "durable marker survived cold load");
        byte[] before = saved.Sidecars[ModStateStore.SidecarKey].ToArray();
        OwnerExportView.RequireSoloExportable(saved);
        var projected = new Dictionary<string, string>(original);
        VittlesNativeSave.Project(saved, projected, new Dictionary<uint, int>());
        Assert(projected["Vittles.baked"] == "" && projected["OtherMod.keep"] == "untouched" &&
            before.SequenceEqual(saved.Sidecars[ModStateStore.SidecarKey]) && !VittlesNativeSave.ValidGenesis(saved),
            "project only the surviving native state; preserve original checkpoint and never treat pruned data as native genesis");
    }

    private static void TestVittlesPrunedProof()
    {
        const uint item = 70043;
        var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures | DurableWorldFeatures.VittlesScopedItemsV1);
        byte[] Frame(uint[] mods, uint revision = 2, bool trailing = false)
        {
            using var body = new MemoryStream();
            using (var w = new BinaryWriter(body, System.Text.Encoding.UTF8, true))
            {
                w.Write(ModStateStore.FormatVersion); w.Write(mods.Length);
                foreach (uint mod in mods) { w.Write(mod); w.Write(revision); }
                w.Write(0); w.Write(0); if (trailing) w.Write((byte)42);
            }
            byte[] data = body.ToArray();
            return BitConverter.GetBytes(ModStateStore.MagicSma1).Concat(data).Concat(BitConverter.GetBytes(Crc32.Compute(data))).ToArray();
        }
        var own = new[]{GalleyScopedItem.ModId};
        var valid = Frame(own);
        var crc = (byte[])valid.Clone(); crc[crc.Length - 1] ^= 0x80;
        foreach (byte[] bad in new[]{null, new byte[2], crc, Frame(Array.Empty<uint>()), Frame(new[]{1u}),
            Frame(own, 0), Frame(own, 1), Frame(new[]{own[0], own[0]}), Frame(own, trailing:true)})
        {
            if (bad == null) db.Sidecars.Remove(ModStateStore.SidecarKey); else db.Sidecars[ModStateStore.SidecarKey] = bad;
            CarryRefuses(() => OwnerExportView.RequireSoloExportable(db), "Vittles");
            Assert(!VittlesNativeSave.ValidGenesis(db) &&
                (bad == null ? !db.Sidecars.ContainsKey(ModStateStore.SidecarKey) : bad.SequenceEqual(db.Sidecars[ModStateStore.SidecarKey])),
                "failed export did not create or overwrite damaged source");
        }
        db.Sidecars[ModStateStore.SidecarKey] = valid;
        // An empty Vittles namespace is independent of working state belonging to other mods.
        var mixed = new ModStateStore(db);
        var unrelated = new byte[]{27, 8, 11};
        Assert(mixed.TryWriteState(0x18af022f, ModStateScope.Global, 1, Guid.Empty, 0, "", unrelated,
            ModVisibility.Public, ModWritePolicy.AnyAuthenticatedPeer, true, false, out _), "write unrelated persistent row");
        mixed.SaveToSidecar(db);
        byte[] mixedBefore = db.Sidecars[ModStateStore.SidecarKey].ToArray();
        OwnerExportView.RequireSoloExportable(db);
        Assert(mixedBefore.SequenceEqual(db.Sidecars[ModStateStore.SidecarKey]), "unrelated mod rows survive unchanged");
        var wrongScope = db.CloneSnapshot();
        var unexpected = new ModStateStore(wrongScope);
        Assert(unexpected.TryWriteState(own[0], ModStateScope.Global, GalleyScopedItem.Key, Guid.Empty, 0, "", unrelated,
            ModVisibility.Public, ModWritePolicy.ScopeAuthorityOnly, true, false, out _), "construct intact but non-empty wrong-scope namespace");
        unexpected.SaveToSidecar(wrongScope);
        CarryRefuses(() => OwnerExportView.RequireSoloExportable(wrongScope), "Vittles");
        db.Sidecars[VanillaExportState.ModDataKey] = new byte[]{12};
        CarryRefuses(() => OwnerExportView.RequireSoloExportable(db), "Vittles");
        db.Sidecars.Remove(VanillaExportState.ModDataKey);
        db.Items[item] = new ItemRecord{ItemId = item, PrefabIndex = 43};
        var retained = new Dictionary<uint, int>{[item] = 43};
        var unbound = new Dictionary<string, string>{["Vittles.baked"] = item.ToString(), ["OtherMod.keep"] = "yes"};
        CarryRefuses(() => VittlesNativeSave.Project(db, unbound, retained), "Vittles");
        Assert(unbound.Count == 2 && unbound["Vittles.baked"] == item.ToString(), "reject a live unbound late overlay without partially consuming it");
        VanillaExportState.CaptureModData(db, unbound);
        CarryRefuses(() => OwnerExportView.RequireSoloExportable(db), "Vittles");
    }
}
