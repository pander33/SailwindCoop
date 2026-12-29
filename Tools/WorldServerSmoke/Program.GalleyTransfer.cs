using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal partial class Program
{
    private static void TestGalleyPortablePolicy(string root)
    {
        uint mod = ModIdHasher.ComputeModId(GalleyScopedItem.Guid);
        const uint item = 19356;
        foreach (bool withServing in new[] { false, true })
        {
            var actor = Guid.NewGuid(); byte[] detail = GalleyScopedItem.Pack(156, 4f, 0, new byte[] { 1, 23, 7 });
            ulong serving = 0;
            var f = new M5OwnedPackFixture(root, pending: false, beforeStop: host => {
                var p = host.Database.GetOrCreatePlayer(actor, "Galley", ""); p.Food = NativeConsumeBefore.Food; p.Water = NativeConsumeBefore.Water;
                var pot = HeldConsume(item, 156, actor, 2, 4); pot.ExtraValues = new float[] { 2, .5f, .1f, 4, 8 };
                host.Database.Items[item] = pot; host.Database.NextItemId = item + 1;
                if (!withServing)
                    Assert(host.ModApi.TryWriteState(mod, ModStateScope.Item, GalleyScopedItem.Key, Guid.Empty, item, "", detail,
                        ModVisibility.Public, ModWritePolicy.ScopeAuthorityOnly, true, false, out _), "write scoped details without any serving");
                else
                {
                    var req = new NativeConsumptionWire.Request(NativeEatDrinkKind.GalleySoup, Guid.NewGuid(), host.Database.WorldEpoch, 21, 0, 1, item, 1, 2, 4, NativeConsumeBefore, new[] { .25f });
                    var store = new NativeConsumptionWal(host.WalTx, fence: host.Checkpoints.FenceOptionalFeature);
                    Assert(store.TryCommit(actor, req, pot, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out serving, out _, out _, out _), "serving alone promotes marker");
                }
            });
            string json = Path.Combine(f.Root,"galley-lossy.json"); bool refused = false;
            var cfg = ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(f.Source,"server.config.json"), true, out _);
            try { SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(f.Source, json, cfg); }
            catch (InvalidDataException ex) { refused = ex.Message.IndexOf("full WorldPack", StringComparison.OrdinalIgnoreCase) >= 0; }
            Assert(refused && !File.Exists(json), "partial handoff must refuse specifically rather than silently dropping the loaded recipe or receipt");
            string stage = M5EmptyPackStage(f.Root, "galley-pack"), target=Path.Combine(Path.GetDirectoryName(stage), "galley-dedicated");
            using(var t=StoppedWorldPackPreparation.CreateVerifiedStage(f.Source,stage,target,StoppedWorldPackPreparation.TargetShell.Dedicated,f.Fingerprint,f.OwnerKey)) t.ConfirmPreparation(t.Preview);
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(stage,out var db,out var receipts,out _), "full pack restored");
            if (withServing) Assert((db.RequiredDurableFeatures & DurableWorldFeatures.GalleyPotV1) != 0 && receipts.Any(r=>r.OperationId == serving), "full copy retains serving receipt and downgrade fence");
            else { var state = new ModStateStore(db,null,null,null); Assert((db.RequiredDurableFeatures & DurableWorldFeatures.VittlesScopedItemsV1) != 0 && state.TryGetItem(item,mod,GalleyScopedItem.Key,out var value,out _) && value.SequenceEqual(detail), "full copy keeps exact scoped recipe"); }
        }
    }
}
