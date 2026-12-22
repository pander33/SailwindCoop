using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    private static string HeldRepairCatalog(bool active, int declaredPrice = 17)
    {
        const string product = "hand-tool:24570:24570:1";
        const string offer = "tool-gold-rock:hand-tool:0:0:80:120000";
        string[] offers = active ? new[] {offer, "@repair-held-item-v1|hand-tool|0|" + declaredPrice} : new[] {offer};
        string repair = active ? @"""worldOperation"":{""kind"":""repair-held-item-v1"",""product"":""hand-tool"",""currency"":0,""price"":17}," : "";
        return @"{""schema"":" + (active ? "3" : "2") + @",""mods"":[{""guid"":""examples.sailwind.repair"",""version"":""1.0.0"",""schema"":1,
            ""configFingerprint"":""" + ModConsumable.WorldContentFingerprint(offers).ToString("x8") +
            @""",""prefabFingerprint"":""" + ModConsumable.WorldContentPrefabFingerprint(new[]{product}).ToString("x8") +
            @""",""products"":[{""kind"":""item"",""key"":""hand-tool"",""boxPrefab"":24570}]," + repair +
            @"""offers"":[{""key"":""tool-gold-rock"",""product"":""hand-tool"",""port"":0,""currency"":0,""price"":80,""restockMs"":120000,
            ""x"":-43645.439,""y"":2.797,""z"":-44054.786}]}]}";
    }

    private static void TestModWorldOperationPortableRepair(string parent)
    {
        string root = Path.Combine(parent, "r57");
        Directory.CreateDirectory(root);
        string temporary = Path.Combine(root, "preview.json");
        File.WriteAllText(temporary, HeldRepairCatalog(false));
        Assert(WorldContentCatalog.Read(temporary, ItemCatalogService.Default).Mods.Values.Single().Repair == null,
            "An existing unmodified catalog does not elect any paid operations.");
        File.WriteAllText(temporary, HeldRepairCatalog(true, declaredPrice:18));
        try { WorldContentCatalog.Read(temporary, ItemCatalogService.Default); throw new Exception("Stale repair terms were not rejected."); }
        catch (InvalidDataException ex) { Assert(ex.Message.Contains("fingerprint"), "The repair price is part of the mod's negotiated fingerprint."); }

        string key = M4LocalOwner(root, out Guid owner);
        var identity = IdentityCrypto.ReadExistingKeyFile(key);
        uint sourceTool = 0; const uint destinationTool = 9812;
        Guid sourceOperation = Guid.NewGuid(), refusedOperation = Guid.NewGuid();
        try
        {
            var fresh = EmbeddedOwnedWorld.SelectNew(Path.Combine(root, "worlds"), key);
            string source = fresh.WorldDirectory;
            using (var seed = PlayableWorldStartup.PrepareEmbedded(source, PlayableWorldSelection.ForOwnedWorld(fresh)).Open(new NullTransport()))
                Assert(seed.TryFinalizeShutdown(out var error), "Could not stop the fresh world: " + error);
            string catalogPath = Path.Combine(source, WorldContentCatalog.FileName);
            File.WriteAllText(catalogPath, HeldRepairCatalog(true));
            var installed = WorldContentCatalog.Read(catalogPath, ItemCatalogService.Default).Mods.Values.Single().Registration.Clone();
            installed.Flags |= Wire.RegistrationFlag;
            var owned = EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(source), Guid.Parse(fresh.WorldId), key);
            var transport = new ModApiSmokeTransport();

            Wire.Request Request(Guid operation, uint epoch, ItemRecord item) => new Wire.Request
            {
                Id = operation, BubbleEpoch = epoch, ChargeRegion = 0, ChargeAmount = 17,
                Updated = new[] { new Wire.Item { Id = item.ItemId, Revision = item.ItemRevision, Health = 1f } }
            };
            uint Epoch(WorldServerHost host, uint net) =>
                host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(net)).BubbleEpoch;

            using (var embedded = PlayableWorldStartup.PrepareEmbedded(source, PlayableWorldSelection.ForOwnedWorld(owned)).Open(transport))
            {
                uint net = AdmitOwnedWorldMod(embedded, transport, 71, identity, installed, HelloExtMsg.ModeFlagWorldContent);
                var player = embedded.Database.Players[owner];
                var wallet = embedded.Economy.ResolveActiveWallet(player, out _);
                var catalog = WorldContentCatalog.Read(catalogPath,ItemCatalogService.Default);
                var merchant = catalog.Offers.Single();
                SendModWireMsg(embedded, 71, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                    Pos = merchant.Position, Rot = UnityEngine.Quaternion.identity });
                embedded.Tick(embedded.ClockMs + 500L);
                wallet[0] = 180;
                var purchase = new ModConsumable.Request { Id = Guid.NewGuid(), Op = 1, PrefabIndex = 24570,
                    ExpectedAmount = 1, OfferKey = merchant.Key };
                SendModWireMsg(embedded, 71, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToWorldServer,
                    ModId = installed.ModId, MessageId = ModConsumable.RequestId, Payload = ModConsumable.Encode(purchase) });
                var purchasePacket = transport.Sent.Where(x => x.SessionId == 71).Select(x => x.Msg).OfType<ModPacketReliableMsg>()
                    .Single(x => x.ModId == installed.ModId && x.MessageId == ModConsumable.ResponseId);
                if (!ModConsumable.TryReadWorldContent(purchasePacket.Payload,out ModConsumable.Reply bought) || !bought.Success)
                    throw new Exception("Expected a sale by the existing World Content producer: " + bought?.Reason);
                sourceTool = bought.GrantedId;
                var item = embedded.Database.Items[sourceTool];
                Assert(item.Placement == ItemPlacementKind.PlayerHand && item.HolderPlayerId == owner &&
                    item.Health == 1f && wallet[0] == 100,"A freshly sold product has full normalized health and costs 80.");
                var freshTool = ExchangeWorldOperation(embedded, transport, 71, net, installed.ModId,
                    Request(refusedOperation, Epoch(embedded,net),item));
                Assert(freshTool.Status == OperationReceiptStatus.Rejected && freshTool.Durable && wallet[0] == 100,
                    "A freshly purchased item is not charged for a repair.");
                // Model subsequent wear and an independently owned, worn item in the belt.
                item.Health = .25f;
                ulong beforeRetry = embedded.Database.LastOperationId;
                var deniedAgain = ExchangeWorldOperation(embedded, transport, 71, net, installed.ModId,
                    Request(refusedOperation, Epoch(embedded,net), item));
                Assert(deniedAgain.Durable && deniedAgain.Status == OperationReceiptStatus.Rejected &&
                    embedded.Database.LastOperationId == beforeRetry && item.Health == .25f && wallet[0] == 100,
                    "Wear after a refusal cannot turn the same operation into a paid repair.");
                player.BeltItemIds[1] = destinationTool;
                embedded.Database.Items.Add(destinationTool,new ItemRecord { ItemId = destinationTool, PrefabIndex = 24570,
                    HolderPlayerId = owner, OwnerPlayerId = owner, AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.PlayerBelt,
                    SlotKey = 1, Health = .20f });
                // Check detached observations: an unowned public tool and a stale belt association
                // are not authorized, even though the actor is recorded as their current holder.
                var rule = catalog.Mods.Values.Single().Repair;
                var detached = embedded.Database.Items[destinationTool].Clone();
                var witness = new ModWorldRecipeContext(Guid.NewGuid(),player.Clone(),(int[])wallet.Clone(),
                    Array.Empty<ItemRecord>(),new[] {detached},Array.Empty<EconomyEngine.BoatView>());
                detached.AccessMode = ItemAccessMode.Public; detached.OwnerPlayerId = Guid.Empty;
                Assert(rule.Build(witness) == null, "Holding a public item is not proof of ownership.");
                detached.AccessMode = ItemAccessMode.Personal; detached.OwnerPlayerId = owner;
                detached.SlotKey = 0;
                Assert(rule.Build(witness) == null, "The belt must confirm the specific slot the item claims.");
                detached.SlotKey = 1;
                Assert(rule.Build(witness) != null, "The matching owned item and exact belt slot are accepted.");
                var proposed = Request(sourceOperation, Epoch(embedded,net), item);
                var paid = ExchangeWorldOperation(embedded, transport, 71, net, installed.ModId, proposed);
                Assert(paid.Status == OperationReceiptStatus.Applied && paid.Durable && paid.Intent.SequenceEqual(Wire.IntentHash(proposed)) &&
                    paid.Created.Length == 0 && wallet[0] == 83 && embedded.Database.Items[sourceTool].Health == 1f,
                    "Explicit ordinary Embedded composition elects the exact paid repair.");
                var noRepair = ExchangeWorldOperation(embedded, transport, 71, net, installed.ModId,
                    Request(Guid.NewGuid(), Epoch(embedded,net), embedded.Database.Items[sourceTool]));
                Assert(noRepair.Status == OperationReceiptStatus.Rejected && noRepair.Durable && wallet[0] == 83,
                    "An undamaged tool is not charged a second time.");
                Assert(embedded.TryFinalizeShutdown(out var stop), "Could not stop the repaired world: " + stop);
            }
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(source,out _,out _,out var cut), "Expected stopped repair checkpoint.");
            string dest = TransferOwnedModWorld(root, source, fresh.WorldId, cut.DurableFingerprint(), key);
            var targetTransport = new ModApiSmokeTransport();
            using var dedicated = M5OrdinaryStartup(dest).Open(targetTransport);
            uint targetNet = AdmitOwnedWorldMod(dedicated, targetTransport, 72, identity, installed, HelloExtMsg.ModeFlagWorldContent);
            var targetWallet = dedicated.Economy.ResolveActiveWallet(dedicated.Database.Players[owner],out _);
            ulong op = dedicated.Database.LastOperationId;
            var declined = ExchangeWorldOperation(dedicated, targetTransport, 72, targetNet, installed.ModId,
                new Wire.Request { Id = refusedOperation, StatusOnly = true });
            Assert(declined.Durable && declined.Status == OperationReceiptStatus.Rejected &&
                op == dedicated.Database.LastOperationId, "A lost repair refusal remains queryable after transfer.");
            var status = ExchangeWorldOperation(dedicated, targetTransport, 72, targetNet, installed.ModId,
                new Wire.Request { Id = sourceOperation, StatusOnly = true });
            Assert(status.Durable && status.Status == OperationReceiptStatus.Applied && targetWallet[0] == 83 &&
                dedicated.Database.Items[sourceTool].Health == 1f && op == dedicated.Database.LastOperationId,
                "The policy and receipt survive normal World Pack activation; status does not charge.");
            var next = Request(Guid.NewGuid(), Epoch(dedicated,targetNet), dedicated.Database.Items[destinationTool]);
            var repaired = ExchangeWorldOperation(dedicated, targetTransport, 72, targetNet, installed.ModId, next);
            Assert(repaired.Durable && repaired.Status == OperationReceiptStatus.Applied && targetWallet[0] == 66 &&
                dedicated.Database.Items[destinationTool].Health == 1f,
                "Standalone Dedicated independently elects the same pinned recipe without any plugin code or manual registration.");
            Assert(dedicated.TryFinalizeShutdown(out var last), "Could not stop the Dedicated world: " + last);
        }
        finally { Array.Clear(identity.PrivateKey,0,identity.PrivateKey.Length); }
    }
}
