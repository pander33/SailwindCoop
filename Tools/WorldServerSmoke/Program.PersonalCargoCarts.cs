using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestPersonalCargoCartsIsolation(string tempRoot)
    {
        const int prefab = 29;
        const int carrierIndex = 1; // Gold Rock City cart
        Assert(WorldPortCatalog.TryGetPort(0, out var goldRock) && goldRock.Name == "Gold Rock City",
            "expected canonical Gold Rock City port");
        Vector3 cartPos = new Vector3(goldRock.X, 2f, goldRock.Z);

        var transport = new ModApiSmokeTransport();
        var config = new ServerConfig
        {
            WorldId = "personal-carts-isolation",
            Port = 0,
            UseRealStarterWorld = false,
            ShareMods = false,
            ItemOwnershipPolicy = ItemOwnershipPolicy.CoopProtected,
        };
        string worldDir = Path.Combine(tempRoot, config.WorldId);
        using var host = new WorldServerHost(worldDir, transport, config);

        var alice = IdentityCrypto.GenerateIdentity();
        var bob = IdentityCrypto.GenerateIdentity();
        var carol = IdentityCrypto.GenerateIdentity();
        var idBySid = new[] { (Sid: 90u, Id: alice, Name: "Alice"), (Sid: 91u, Id: bob, Name: "Bob"), (Sid: 92u, Id: carol, Name: "Carol") };
        var netIds = idBySid.ToDictionary(s => s.Sid, s =>
        {
            var pr = host.Database.GetOrCreatePlayer(s.Id.PlayerId, s.Name, "");
            pr.SupportKind = SupportAnchorKind.Shore;
            pr.SupportPos = cartPos;
            uint netId = AuthenticateModClient(host, transport, s.Sid, s.Id, s.Name, null, out bool rejected,
                coreFeatures: HelloExtClientFeatures.CargoStorageAge);
            Assert(!rejected, s.Name + " joined personal cart test world");
            return netId;
        });
        foreach (var s in idBySid)
            SendModWireMsg(host, s.Sid, new PlayerStateMsg { NetId = netIds[s.Sid], Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);

        var bubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netIds[90u]));
        uint leaderSid = netIds.Single(p => p.Value == bubble.LeaderNetId).Key;
        uint memberSid = idBySid.First(s => s.Sid != leaderSid).Sid;
        uint observerSid = idBySid.First(s => s.Sid != leaderSid && s.Sid != memberSid).Sid;
        var leaderId = idBySid.Single(s => s.Sid == leaderSid).Id.PlayerId;
        var memberId = idBySid.Single(s => s.Sid == memberSid).Id.PlayerId;
        var observerId = idBySid.Single(s => s.Sid == observerSid).Id.PlayerId;

        ItemRecord MakeCrate(Guid owner, ItemAccessMode mode = ItemAccessMode.Personal)
        {
            uint id = host.Database.AllocateItemId();
            var row = new ItemRecord
            {
                ItemId = id, PrefabIndex = prefab, Placement = ItemPlacementKind.WorldShore,
                AccessMode = mode, OwnerPlayerId = mode == ItemAccessMode.Personal ? owner : Guid.Empty,
                ItemRevision = 1u, LocalPos = cartPos, LocalRot = Quaternion.identity,
                LastConfirmedKind = SupportAnchorKind.Shore, LastConfirmedPos = cartPos, LastConfirmedRot = Quaternion.identity,
                IsSold = true, Health = 100f, Amount = 4f
            };
            host.Database.Items[id] = row;
            return row;
        }

        // 1. Member cannot store leader's Personal crate into member's personal cart under CoopProtected.
        var leaderCrate = MakeCrate(leaderId);
        transport.Sent.Clear();
        SendModWireMsg(host, memberSid, new ItemRequestMsg
        {
            Action = ItemAction.Cargo, IsInteraction = true, RequestId = 1u,
            InstanceId = (int)leaderCrate.ItemId, PrefabIndex = prefab,
            Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity,
            Sold = true, CargoPort = carrierIndex, InventorySlot = -1,
        });
        Assert(transport.Sent.Any(p => p.SessionId == memberSid && p.Msg is GameplayNoticeMsg n && n.Kind == GameplayNoticeKind.ActionUnavailable),
            "member receives decline notice when attempting to store another player's personal crate");
        Assert(transport.Sent.Any(p => p.SessionId == memberSid && p.Msg is ItemStateMsg st &&
            st.InstanceId == (int)leaderCrate.ItemId && st.RequestId == 1u && st.Requester == netIds[memberSid] && st.CargoPort == -1),
            "rejected foreign personal cart store returns correlated authoritative ItemState to reconcile client gate");
        Assert(!transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is ItemRequestMsg),
            "forbidden foreign personal cart store is never forwarded to bubble leader");

        // 2. Member stores member's own crate -> leader publishes ItemState(CargoPort=1, Requester=member)
        //    -> member receives ItemState confirmation, leader & observer receive DespawnObject!
        var memberCrate = MakeCrate(memberId);
        transport.Sent.Clear();
        SendModWireMsg(host, memberSid, new ItemRequestMsg
        {
            Action = ItemAction.Cargo, IsInteraction = true, RequestId = 2u,
            InstanceId = (int)memberCrate.ItemId, PrefabIndex = prefab,
            Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity,
            Sold = true, CargoPort = carrierIndex, InventorySlot = -1,
        });
        Assert(transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.ItemRequest),
            "valid personal cart store request is forwarded to bubble leader");

        transport.Sent.Clear();
        SendModWireMsg(host, leaderSid, new ItemStateMsg
        {
            InstanceId = (int)memberCrate.ItemId, PrefabIndex = prefab, Revision = 2u,
            Requester = netIds[memberSid], RequestId = 2u, Sold = true,
            Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity,
            Amount = memberCrate.Amount, Health = memberCrate.Health, CargoPort = carrierIndex, InventorySlot = -1,
        });
        Assert(WorldServerHost.CargoCarrierIndex(memberCrate) == carrierIndex &&
            memberCrate.CargoCarrierOwnerPlayerId == memberId,
            "server assigns personal cart ownership to the requesting member");
        Assert(transport.Sent.Any(p => p.SessionId == memberSid && p.Msg is ItemStateMsg st && st.InstanceId == (int)memberCrate.ItemId && st.CargoPort == carrierIndex),
            "depositing member receives ItemState ack for their personal cart");
        Assert(transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is DespawnObjectMsg d && d.InstanceId == (int)memberCrate.ItemId),
            "bubble leader receives DespawnObject so member's cart item never lingers on leader");
        Assert(transport.Sent.Any(p => p.SessionId == observerSid && p.Msg is DespawnObjectMsg d && d.InstanceId == (int)memberCrate.ItemId),
            "observer receives DespawnObject instead of member's cart state");
        Assert(!transport.Sent.Any(p => p.SessionId == observerSid && p.Msg is ItemStateMsg),
            "observer never receives ItemState for another player's personal cart");

        // 3. Leader stores leader's own crate into leader's personal cart.
        transport.Sent.Clear();
        SendModWireMsg(host, leaderSid, new ItemStateMsg
        {
            InstanceId = (int)leaderCrate.ItemId, PrefabIndex = prefab, Revision = 2u, Sold = true,
            Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity,
            Amount = leaderCrate.Amount, Health = leaderCrate.Health, CargoPort = carrierIndex, InventorySlot = -1,
        });
        Assert(WorldServerHost.CargoCarrierIndex(leaderCrate) == carrierIndex &&
            leaderCrate.CargoCarrierOwnerPlayerId == leaderId,
            "leader crate is stored in leader's personal cart");

        // 4. Bootstrap, Solo export, and CargoStorageAge isolation.
        JoinBootstrapData DecodeBoot(Guid pid)
        {
            byte[] packed = host.Database.BuildJoinBootstrapCompressed(pid, host.Database.ServerTick, out int rawLen, out _);
            return JoinBootstrapCodec.Decode(packed.Length == rawLen ? packed : SaveCompression.Unpack(packed, rawLen));
        }
        var leaderBoot = DecodeBoot(leaderId);
        var memberBoot = DecodeBoot(memberId);
        var observerBoot = DecodeBoot(observerId);
        Assert(leaderBoot.Items.Any(i => i.ItemId == leaderCrate.ItemId) && !leaderBoot.Items.Any(i => i.ItemId == memberCrate.ItemId),
            "leader bootstrap contains only leader's cart item");
        Assert(memberBoot.Items.Any(i => i.ItemId == memberCrate.ItemId) && !memberBoot.Items.Any(i => i.ItemId == leaderCrate.ItemId),
            "member bootstrap contains only member's cart item");
        Assert(!observerBoot.Items.Any(i => i.ItemId == leaderCrate.ItemId || i.ItemId == memberCrate.ItemId),
            "observer bootstrap contains neither player's personal cart items");

        var soloExport = host.Database.CreateSoloExportProjection(leaderId);
        Assert(soloExport.Items.Any(i => i.ItemId == leaderCrate.ItemId) && !soloExport.Items.Any(i => i.ItemId == memberCrate.ItemId),
            "solo export includes only owner's cart items");

        transport.Sent.Clear();
        int prevDay = host.Database.GameDay;
        host.Database.GameDay += 2;
        host.AdvanceCargoStorageAge(prevDay);
        var leaderAgeIds = transport.Sent.Where(p => p.SessionId == leaderSid).Select(p => p.Msg).OfType<CargoStorageAgeMsg>().SelectMany(m => m.Rows).Select(r => r.ItemId).ToArray();
        var memberAgeIds = transport.Sent.Where(p => p.SessionId == memberSid).Select(p => p.Msg).OfType<CargoStorageAgeMsg>().SelectMany(m => m.Rows).Select(r => r.ItemId).ToArray();
        var observerAgeIds = transport.Sent.Where(p => p.SessionId == observerSid).Select(p => p.Msg).OfType<CargoStorageAgeMsg>().SelectMany(m => m.Rows).Select(r => r.ItemId).ToArray();
        Assert(leaderAgeIds.Contains((int)leaderCrate.ItemId) && !leaderAgeIds.Contains((int)memberCrate.ItemId),
            "cargo storage age for leader includes only leader's cart");
        Assert(memberAgeIds.Contains((int)memberCrate.ItemId) && !memberAgeIds.Contains((int)leaderCrate.ItemId),
            "cargo storage age for member includes only member's cart");
        Assert(observerAgeIds.Length == 0, "observer receives no cargo storage age rows for other players' carts");

        // 5. Foreign withdrawal is blocked (both by observer via ItemRequest and by leader via ItemState).
        transport.Sent.Clear();
        SendModWireMsg(host, observerSid, new ItemRequestMsg
        {
            Action = ItemAction.Cargo, IsInteraction = true, RequestId = 10u,
            InstanceId = (int)memberCrate.ItemId, PrefabIndex = prefab,
            Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity,
            Sold = true, CargoPort = -1, InventorySlot = -1,
        });
        Assert(transport.Sent.Any(p => p.SessionId == observerSid && p.Msg is GameplayNoticeMsg n && n.Kind == GameplayNoticeKind.ActionUnavailable) &&
            transport.Sent.Any(p => p.SessionId == observerSid && p.Msg is DespawnObjectMsg d && d.InstanceId == (int)memberCrate.ItemId) &&
            !transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is ItemRequestMsg),
            "observer cannot withdraw from member's personal cart and receives despawn");

        transport.Sent.Clear();
        SendModWireMsg(host, leaderSid, new ItemStateMsg
        {
            InstanceId = (int)memberCrate.ItemId, PrefabIndex = prefab, Revision = 3u,
            HolderNetId = netIds[leaderSid], Sold = true,
            Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity,
            Amount = memberCrate.Amount, Health = memberCrate.Health, CargoPort = -1, InventorySlot = -1,
        });
        Assert(WorldServerHost.CargoCarrierIndex(memberCrate) == carrierIndex && memberCrate.CargoCarrierOwnerPlayerId == memberId,
            "bubble leader cannot withdraw from member's personal cart via ItemState");

        // 6. Owner withdrawal: vanilla WithdrawItem sends Pickup BEFORE Cargo.
        // Observer Pickup against foreign cart item is rejected; owner Pickup restores once and following Cargo does not duplicate restore.
        transport.Sent.Clear();
        SendModWireMsg(host, observerSid, new ItemRequestMsg
        {
            Action = ItemAction.Pickup, IsInteraction = true, RequestId = 11u,
            InstanceId = (int)memberCrate.ItemId, PrefabIndex = prefab,
            Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity,
            Sold = true, CargoPort = -1, InventorySlot = -1,
        });
        Assert(transport.Sent.Any(p => p.SessionId == observerSid && p.Msg is DespawnObjectMsg d && d.InstanceId == (int)memberCrate.ItemId) &&
            !transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.ItemRequest),
            "observer Pickup against member's personal cart item is rejected");

        transport.Sent.Clear();
        SendModWireMsg(host, memberSid, new ItemRequestMsg
        {
            Action = ItemAction.Pickup, IsInteraction = true, RequestId = 3u,
            InstanceId = (int)memberCrate.ItemId, PrefabIndex = prefab,
            Frame = CoordFrame.World, Pos = cartPos + new Vector3(0f, 1f, 0f), Rot = Quaternion.identity,
            Sold = true, CargoPort = -1, InventorySlot = -1,
        });
        SendModWireMsg(host, memberSid, new ItemRequestMsg
        {
            Action = ItemAction.Cargo, IsInteraction = true, RequestId = 4u,
            InstanceId = (int)memberCrate.ItemId, PrefabIndex = prefab,
            Frame = CoordFrame.World, Pos = cartPos + new Vector3(0f, 1f, 0f), Rot = Quaternion.identity,
            Sold = true, CargoPort = -1, InventorySlot = -1,
        });
        int spawnIdx = transport.Sent.FindIndex(p => p.SessionId == leaderSid && p.Msg is SpawnObjectMsg sp &&
            sp.InstanceId == (int)memberCrate.ItemId && sp.IsBaselineItem && sp.IsSnapshot && sp.CargoPort == -1);
        int spawnCount = transport.Sent.Count(p => p.SessionId == leaderSid && p.Msg is SpawnObjectMsg sp &&
            sp.InstanceId == (int)memberCrate.ItemId && sp.IsBaselineItem && sp.IsSnapshot);
        int reqIdx = transport.Sent.FindIndex(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env &&
            env.InnerMsgType == MsgType.ItemRequest);
        Assert(spawnIdx >= 0 && spawnCount == 1 && reqIdx > spawnIdx,
            "member cart withdrawal (Pickup then Cargo) restores a single non-cart replica to bubble leader before ItemRequest");

        // 6b. Nested child inside a crate stored in a personal cart:
        // storing parent crate evicts both crate and child on non-owners, fullWorldExport omits child,
        // non-owner Pickup on child is rejected, and owner withdrawal restores parent then child to leader.
        var nestedParent = MakeCrate(memberId, ItemAccessMode.Personal);
        var nestedChild = new ItemRecord
        {
            ItemId = host.Database.AllocateItemId(),
            PrefabIndex = 53,
            OwnerPlayerId = memberId,
            AccessMode = ItemAccessMode.Personal,
            IsSold = true,
            Placement = ItemPlacementKind.Container,
            ParentItemId = nestedParent.ItemId,
            LocalPos = Vector3.zero,
            LocalRot = Quaternion.identity,
            LastConfirmedKind = SupportAnchorKind.Shore,
            LastConfirmedPos = cartPos,
            LastConfirmedRot = Quaternion.identity,
            Amount = 1f,
            Health = 100f,
            ItemRevision = 1u,
        };
        host.Database.Items[nestedChild.ItemId] = nestedChild;
        // A wide tree (many modest-sized containers) is valid cargo. Every
        // live child must be revoked/restored, not just the first 64 rows.
        var nestedIds = new System.Collections.Generic.HashSet<uint> { nestedChild.ItemId, nestedParent.ItemId };
        for (int branch = 0; branch < 8; branch++)
        {
            var box = MakeCrate(memberId);
            box.Placement = ItemPlacementKind.Container;
            box.ParentItemId = nestedParent.ItemId;
            nestedIds.Add(box.ItemId);
            for (int child = 0; child < 8; child++)
            {
                var content = nestedChild.Clone();
                content.ItemId = host.Database.AllocateItemId();
                content.ParentItemId = box.ItemId;
                host.Database.Items.Add(content.ItemId, content);
                nestedIds.Add(content.ItemId);
            }
        }
        transport.Sent.Clear();
        SendModWireMsg(host, leaderSid, new ItemStateMsg
        {
            InstanceId = (int)nestedParent.ItemId, PrefabIndex = prefab, Revision = 2u,
            Requester = netIds[memberSid], RequestId = 20u, Sold = true,
            Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity,
            Amount = nestedParent.Amount, Health = nestedParent.Health, CargoPort = carrierIndex, InventorySlot = -1,
        });
        Assert(nestedParent.CargoCarrierOwnerPlayerId == memberId &&
            transport.Sent.Any(p => p.SessionId == observerSid && p.Msg is DespawnObjectMsg d && d.InstanceId == (int)nestedParent.ItemId) &&
            transport.Sent.Any(p => p.SessionId == observerSid && p.Msg is DespawnObjectMsg d && d.InstanceId == (int)nestedChild.ItemId) &&
            transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is DespawnObjectMsg d && d.InstanceId == (int)nestedChild.ItemId),
            "storing a crate with nested contents in personal cart evicts both crate and child on non-owners");
        foreach (uint viewer in new[] { observerSid, leaderSid })
            Assert(nestedIds.SetEquals(transport.Sent.Where(p => p.SessionId == viewer &&
                p.Msg is DespawnObjectMsg d && nestedIds.Contains((uint)d.InstanceId))
                .Select(p => (uint)((DespawnObjectMsg)p.Msg).InstanceId)),
                "personal cart deposit revokes the complete wide tree");
        var fullExportWithNested = JoinBootstrapCodec.Decode(
            host.Database.BuildJoinBootstrapRaw(Guid.Empty, 1L, fullWorldExport: true));
        Assert(!fullExportWithNested.Items.Any(i => i.ItemId == nestedParent.ItemId || i.ItemId == nestedChild.ItemId),
            "fullWorldExport excludes both personal cart crate and its nested child");
        transport.Sent.Clear();
        SendModWireMsg(host, observerSid, new ItemRequestMsg
        {
            Action = ItemAction.Pickup, IsInteraction = true, RequestId = 21u,
            InstanceId = (int)nestedChild.ItemId, PrefabIndex = nestedChild.PrefabIndex,
            Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity,
            Sold = true, CargoPort = -1, InventorySlot = -1,
        });
        Assert(transport.Sent.Any(p => p.SessionId == observerSid && p.Msg is DespawnObjectMsg d && d.InstanceId == (int)nestedChild.ItemId) &&
            !transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.ItemRequest),
            "observer cannot interact with nested child inside member's personal cart crate");
        transport.Sent.Clear();
        SendModWireMsg(host, memberSid, new ItemRequestMsg
        {
            Action = ItemAction.Pickup, IsInteraction = true, RequestId = 22u,
            InstanceId = (int)nestedParent.ItemId, PrefabIndex = prefab,
            Frame = CoordFrame.World, Pos = cartPos + new Vector3(0f, 1f, 0f), Rot = Quaternion.identity,
            Sold = true, CargoPort = -1, InventorySlot = -1,
        });
        int parentRestoreIdx = transport.Sent.FindIndex(p => p.SessionId == leaderSid && p.Msg is SpawnObjectMsg sp &&
            sp.InstanceId == (int)nestedParent.ItemId && sp.IsBaselineItem && sp.IsSnapshot);
        int childRestoreIdx = transport.Sent.FindIndex(p => p.SessionId == leaderSid && p.Msg is SpawnObjectMsg sp &&
            sp.InstanceId == (int)nestedChild.ItemId && sp.IsBaselineItem && sp.IsSnapshot);
        Assert(parentRestoreIdx >= 0 && childRestoreIdx > parentRestoreIdx,
            "owner cart withdrawal restores crate before its nested child on bubble leader");
        AssertOrderedProjections(leaderSid, "member withdrawal restores every nested row parent first");
        void AssertOrderedProjections(uint viewer, string description)
        {
            var seen = new System.Collections.Generic.HashSet<uint>();
            foreach (var packet in transport.Sent)
            {
                if (packet.SessionId != viewer || !(packet.Msg is SpawnObjectMsg sp) ||
                    !nestedIds.Contains((uint)sp.InstanceId) || !sp.IsBaselineItem || !sp.IsSnapshot) continue;
                if (sp.CrateId != 0)
                    Assert(seen.Contains((uint)sp.CrateId), description + ": parent missing");
                seen.Add((uint)sp.InstanceId);
            }
            Assert(nestedIds.SetEquals(seen), description);
        }

        // 6b2. ItemOperationRequest touching a foreign personal cart item is blocked.
        transport.Sent.Clear();
        SendModWireMsg(host, observerSid, new ItemOperationRequestMsg
        {
            OperationId = 77u,
            Consumed = new[] { (int)nestedParent.ItemId },
        });
        Assert(!transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.ItemOperationRequest),
            "observer ItemOperationRequest touching another player's personal cart item is blocked");

        // 6b3. Late joiner (who never saw nestedChild) receives nestedChild automatically once owner withdraws & drops nestedParent.
        var lateJoiner = IdentityCrypto.GenerateIdentity();
        const uint lateSid = 93u;
        var latePr = host.Database.GetOrCreatePlayer(lateJoiner.PlayerId, "Dave", "");
        latePr.SupportKind = SupportAnchorKind.Shore;
        latePr.SupportPos = cartPos;
        uint lateNetId = AuthenticateModClient(host, transport, lateSid, lateJoiner, "Dave", null, out bool lateRejected,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge);
        Assert(!lateRejected, "late joiner Dave joins world while nestedParent is in member's personal cart");
        SendModWireMsg(host, lateSid, new PlayerStateMsg { NetId = lateNetId, Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 1500L);
        transport.Sent.Clear();
        // Owner withdraws nestedParent onto shore (leader confirms ItemState CargoPort = -1).
        SendModWireMsg(host, leaderSid, new ItemStateMsg
        {
            InstanceId = (int)nestedParent.ItemId, PrefabIndex = prefab, Revision = 3u,
            Requester = netIds[memberSid], RequestId = 23u, Sold = true,
            Frame = CoordFrame.World, Pos = cartPos + new Vector3(1f, 0f, 0f), Rot = Quaternion.identity,
            Amount = nestedParent.Amount, Health = nestedParent.Health, CargoPort = -1, InventorySlot = -1,
        });
        host.Tick(host.ClockMs + 2500L);
        int lateParentIdx = transport.Sent.FindIndex(p => p.SessionId == lateSid && p.Msg is SpawnObjectMsg sp &&
            sp.InstanceId == (int)nestedParent.ItemId && sp.IsBaselineItem && sp.IsSnapshot);
        int lateChildIdx = transport.Sent.FindIndex(p => p.SessionId == lateSid && p.Msg is SpawnObjectMsg sp &&
            sp.InstanceId == (int)nestedChild.ItemId && sp.IsBaselineItem && sp.IsSnapshot);
        Assert(lateParentIdx >= 0 && lateChildIdx > lateParentIdx,
            "late joiner receives parent crate before nested child via evicted revival when withdrawn from personal cart");
        AssertOrderedProjections(lateSid, "late joiner revives the complete tree parent first");

        // 6c. TradeSaleMsg against personal cart: foreign public cart sale blocked, owner sale restores & authorizes leader despawn.
        var publicCartItem = MakeCrate(Guid.Empty, ItemAccessMode.Public);
        publicCartItem.SceneKey = VanillaSaveImporter.EncodeItemMetadataKey(0, 100 + carrierIndex);
        publicCartItem.LastConfirmedSceneKey = publicCartItem.SceneKey;
        publicCartItem.CargoCarrierOwnerPlayerId = memberId;
        Guid tradeWorld = TradeWorldIdentity.DeriveDedicated(host.Config.WorldId, host.Database.WorldEpoch);
        transport.Sent.Clear();
        SendModWireMsg(host, observerSid, new TradeSaleMsg
        {
            World = tradeWorld, Sale = Guid.NewGuid(),
            Instance = (int)publicCartItem.ItemId, Prefab = prefab,
        });
        Assert(!transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.TradeSale),
            "observer cannot sell a public item stored in member's personal cart via TradeSaleMsg");
        transport.Sent.Clear();
        SendModWireMsg(host, memberSid, new TradeSaleMsg
        {
            World = tradeWorld, Sale = Guid.NewGuid(),
            Instance = (int)publicCartItem.ItemId, Prefab = prefab,
        });
        Assert(transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is SpawnObjectMsg sp && sp.InstanceId == (int)publicCartItem.ItemId) &&
            transport.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.TradeSale),
            "owner TradeSaleMsg from personal cart restores replica and forwards to bubble leader");
        SendModWireMsg(host, leaderSid, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)publicCartItem.ItemId });
        Assert(publicCartItem.Placement == ItemPlacementKind.Tombstone,
            "bubble leader despawn succeeds for an authorized member personal cart sale");

        // 7. Checkpoint persistence + legacy migration without sidecar.
        byte[] saved = host.Database.SerializeWorldState();
        var reloaded = new WorldDatabase();
        reloaded.LoadWorldState(saved);
        Assert(reloaded.Items[leaderCrate.ItemId].CargoCarrierOwnerPlayerId == leaderId &&
            reloaded.Items[memberCrate.ItemId].CargoCarrierOwnerPlayerId == memberId,
            "personal cart owners survive checkpoint round-trip");

        // Simulate legacy world without item:cargo_carrier_owner.v1 sidecar:
        // personal item migrates to OwnerPlayerId; public item remains legacy shared (Guid.Empty).
        var legacyPublic = MakeCrate(Guid.Empty, ItemAccessMode.Public);
        legacyPublic.SceneKey = VanillaSaveImporter.EncodeItemMetadataKey(0, 100 + carrierIndex);
        legacyPublic.LastConfirmedSceneKey = legacyPublic.SceneKey;
        var legacyDb = host.Database.CloneSnapshot();
        legacyDb.Items[leaderCrate.ItemId].CargoCarrierOwnerPlayerId = Guid.Empty;
        legacyDb.Items[memberCrate.ItemId].CargoCarrierOwnerPlayerId = Guid.Empty;
        legacyDb.Items[legacyPublic.ItemId].CargoCarrierOwnerPlayerId = Guid.Empty;
        legacyDb.Sidecars.Remove(CargoCarrierOwnership.SidecarKey);
        byte[] legacyBytes = legacyDb.SerializeWorldState();
        var migrated = new WorldDatabase();
        migrated.LoadWorldState(legacyBytes);
        Assert(migrated.Items[leaderCrate.ItemId].CargoCarrierOwnerPlayerId == leaderId &&
            migrated.Items[memberCrate.ItemId].CargoCarrierOwnerPlayerId == memberId &&
            migrated.Items[legacyPublic.ItemId].CargoCarrierOwnerPlayerId == Guid.Empty,
            "legacy migration assigns personal cart items to OwnerPlayerId and keeps public items accessible");

        // Ambient leader state for an already-stored legacy public cart item must not hijack ownership.
        SendModWireMsg(host, leaderSid, new ItemStateMsg
        {
            InstanceId = (int)legacyPublic.ItemId, PrefabIndex = prefab, Revision = 2u, Sold = true,
            Frame = CoordFrame.World, Pos = cartPos, Rot = Quaternion.identity,
            Amount = legacyPublic.Amount, Health = legacyPublic.Health, CargoPort = carrierIndex, InventorySlot = -1,
        });
        Assert(WorldServerHost.CargoCarrierIndex(legacyPublic) == carrierIndex &&
            legacyPublic.CargoCarrierOwnerPlayerId == Guid.Empty,
            "ambient leader state on an already-stored legacy cart item does not claim personal ownership");

        // 8. OwnerExportView leaves guest personal cart items out of owner's solo save, and ResetPlayer cleans only the reset player's cart.
        var ownerView = OwnerExportView.Create(host.Database, leaderId);
        Assert(ownerView.Database.Items.ContainsKey(leaderCrate.ItemId) &&
            !ownerView.Database.Items.ContainsKey(memberCrate.ItemId) &&
            ownerView.LeftItems.Contains(memberCrate.ItemId),
            "OwnerExportView keeps owner's cart item and leaves guest's personal cart item in LeftItems");

        bool resetOk = host.Economy.ResetPlayer(memberId, host.ClockMs, out _, out string resetErr);
        Assert(resetOk && string.IsNullOrEmpty(resetErr), "reset-player succeeds for member with personal cart item: " + resetErr);
        Assert(!host.Database.Items.ContainsKey(memberCrate.ItemId) ||
            host.Database.Items[memberCrate.ItemId].Placement == ItemPlacementKind.Tombstone,
            "reset-player removes member's personal cart item");
        Assert(host.Database.Items.TryGetValue(leaderCrate.ItemId, out var survivingLeaderCrate) &&
            survivingLeaderCrate.Placement != ItemPlacementKind.Tombstone &&
            survivingLeaderCrate.CargoCarrierOwnerPlayerId == leaderId,
            "reset-player leaves other players' personal cart items intact");
    }
}
