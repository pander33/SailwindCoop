using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestCargoCarrierWithdrawalFanout(string tempRoot)
    {
        const int prefab = 29;
        const int carrierIndex = 1; // Gold Rock City's native cart, not market port 1 (Al'Nilem).
        const uint otherRegionSid = 83;
        Assert(WorldPortCatalog.TryGetPort(0, out var goldRock) && goldRock.Name == "Gold Rock City",
            "expected the canonical Gold Rock City market");
        Assert(WorldPortCatalog.TryGetPort(carrierIndex, out var alNilem) && alNilem.Name == "Al'Nilem",
            "the numerically equal market is a different island");
        Vector3 cart = new Vector3(goldRock.X, 2f, goldRock.Z);
        Vector3 other = new Vector3(alNilem.X, 2f, alNilem.Z);
        Assert((cart - other).sqrMagnitude > 4500f * 4500f, "the two islands have distinct cart scope");

        var transport = new ModApiSmokeTransport();
        var config = new ServerConfig { WorldId = "cart-withdrawal", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        using var host = new WorldServerHost(Path.Combine(tempRoot, config.WorldId), transport, config);
        var sessions = new[] { (Sid: 80u, Position: cart), (Sid: 81u, Position: cart + new Vector3(3f, 0f, 0f)),
            (Sid: 82u, Position: cart + new Vector3(0f, 0f, 4f)), (Sid: otherRegionSid, Position: other) };
        var players = sessions.ToDictionary(s => s.Sid, s => IdentityCrypto.GenerateIdentity());
        var netIds = sessions.ToDictionary(s => s.Sid, s => {
            var id = players[s.Sid];
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor " + s.Sid, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = s.Position;
            uint netId = AuthenticateModClient(host, transport, s.Sid, id, player.Name, null, out bool rejected);
            Assert(!rejected, "ordinary player joins without EO or a special feature");
            return netId;
        });
        foreach (var s in sessions)
            SendModWireMsg(host, s.Sid, new PlayerStateMsg { NetId = netIds[s.Sid], Frame = CoordFrame.World,
                Pos = s.Position, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);
        var local = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netIds[80u]));
        var remote = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netIds[otherRegionSid]));
        Assert(local.BubbleId != remote.BubbleId && local.MemberNetIds.Count == 3, "one leader and two observing peers at Gold Rock");
        uint leader = netIds.Single(p => p.Value == local.LeaderNetId).Key;

        ItemRecord Stored(Vector3 position, Vector3 lastKnown, string location = "inv:101", Guid? cartOwner = null)
        {
            uint id = host.Database.AllocateItemId();
            var row = new ItemRecord
            {
                ItemId = id, PrefabIndex = prefab, Placement = ItemPlacementKind.WorldShore,
                AccessMode = ItemAccessMode.Personal, OwnerPlayerId = players[leader].PlayerId,
                CargoCarrierOwnerPlayerId = cartOwner ?? Guid.Empty,
                ItemRevision = 1u, LocalPos = position, LocalRot = Quaternion.identity,
                SceneKey = location, LastConfirmedKind = SupportAnchorKind.Shore,
                LastConfirmedSceneKey = location, LastConfirmedPos = lastKnown, LastConfirmedRot = Quaternion.identity,
                Health = 100f, Amount = 8f
            };
            host.Database.Items[id] = row;
            return row;
        }

        ItemStateMsg State(ItemRecord item, uint revision, Vector3 pos, int carrier = -1, uint holder = 0u) => new ItemStateMsg
        {
            InstanceId = (int)item.ItemId, PrefabIndex = prefab, Revision = revision, Sold = true,
            Frame = CoordFrame.World, Pos = pos, Rot = Quaternion.identity, Amount = item.Amount,
            Health = item.Health, CargoPort = carrier, HolderNetId = holder
        };

        uint[] Recipients(ItemStateMsg expected) => transport.Sent.Where(p => {
            ItemStateMsg state = p.Msg as ItemStateMsg;
            if (state == null && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.ItemState)
                state = Protocol.ReadBody(MsgType.ItemState, new NetDataReader(env.InnerPayload)) as ItemStateMsg;
            return state != null && state.InstanceId == expected.InstanceId && state.Revision == expected.Revision &&
                state.HolderNetId == expected.HolderNetId && state.CargoPort == expected.CargoPort && state.Pos == expected.Pos &&
                p.Method == DeliveryMethod.ReliableOrdered;
        }).Select(p => p.SessionId).OrderBy(i => i).ToArray();

        var crate = Stored(cart, cart, "");
        var stored = State(crate, 2u, cart, carrierIndex);
        transport.Sent.Clear();
        SendModWireMsg(host, leader, stored);
        var expectedPeers = netIds.Keys.Where(sid => sid != leader && sid != otherRegionSid).OrderBy(sid => sid).ToArray();
        var despawnedPeers = transport.Sent
            .Where(p => p.Msg is DespawnObjectMsg d && d.Kind == (byte)NetObjKind.Item && d.InstanceId == (int)crate.ItemId)
            .Select(p => p.SessionId).OrderBy(i => i).ToArray();
        Assert(crate.SceneKey == "inv:101" && crate.CargoCarrierOwnerPlayerId == players[leader].PlayerId &&
            Recipients(stored).Length == 0 && despawnedPeers.SequenceEqual(expectedPeers),
            "personal cart storage is persisted to the depositor and despawned for other observers");
        var reloaded = new WorldDatabase();
        reloaded.LoadWorldState(host.Database.SerializeWorldState());
        crate = reloaded.Items[crate.ItemId];
        host.Database.Items[crate.ItemId] = crate;
        Assert(crate.SceneKey == "inv:101" && crate.LocalPos == cart &&
            crate.CargoCarrierOwnerPlayerId == players[leader].PlayerId,
            "the save format preserves carrier identity, shore pose, and personal cart owner");

        var withdraw = State(crate, 3u, cart + new Vector3(0f, 1f, 2f), holder: netIds[leader]);
        transport.Sent.Clear();
        SendModWireMsg(host, leader, withdraw);
        Assert(crate.Placement == ItemPlacementKind.PlayerHand && crate.SceneKey == "" &&
            crate.CargoCarrierOwnerPlayerId == Guid.Empty &&
            crate.OwnerPlayerId == players[leader].PlayerId && crate.HolderPlayerId == players[leader].PlayerId &&
            Recipients(withdraw).SequenceEqual(expectedPeers),
            "withdraw from Gold Rock cart reaches both nearby observers and clears cart ownership");
        var snapshot = new WorldDatabase();
        snapshot.LoadWorldState(host.Database.SerializeWorldState());
        var released = snapshot.ReleaseDisconnectedPlayerHands(players[leader].PlayerId).Single(x => x.ItemId == crate.ItemId);
        Assert(released.Placement == ItemPlacementKind.WorldShore && released.SceneKey == "" &&
            released.LocalPos == sessions.Single(x => x.Sid == leader).Position &&
            released.OwnerPlayerId == players[leader].PlayerId,
            "withdrawal recovery cannot reinsert the crate into a cart or freeze it in the hand");
        var drop = State(crate, 4u, cart + new Vector3(0f, 0f, 6f));
        transport.Sent.Clear();
        SendModWireMsg(host, leader, drop);
        Assert(crate.Placement == ItemPlacementKind.WorldShore && crate.SceneKey == "" && crate.LocalPos == drop.Pos &&
            Recipients(drop).SequenceEqual(expectedPeers), "the same item is restored as a visible loose crate for both observers");

        var otherCart = Stored(cart, cart);
        transport.Sent.Clear();
        var outOfScope = State(otherCart, 2u, other, holder: netIds[otherRegionSid]);
        SendModWireMsg(host, otherRegionSid, outOfScope);
        Assert(otherCart.Placement == ItemPlacementKind.WorldShore && otherCart.SceneKey == "inv:101" &&
            otherCart.ItemRevision == 1u && Recipients(outOfScope).Length == 0,
            "the nearby cart does not belong to the unrelated island with the coincident market id");

        var recovered = Stored(Vector3.zero, cart);
        SendModWireMsg(host, leader, State(recovered, 2u, cart, holder: netIds[leader]));
        Assert(recovered.Placement == ItemPlacementKind.PlayerHand, "an older row can still use its recorded shore position");

        foreach (var missing in new[] { Stored(Vector3.zero, Vector3.zero), Stored(cart, Vector3.zero, "parent:900;inv:101") })
        {
            SendModWireMsg(host, leader, State(missing, 2u, cart, holder: netIds[leader]));
            SendModWireMsg(host, otherRegionSid, State(missing, 2u, other, holder: netIds[otherRegionSid]));
            Assert(missing.Placement == ItemPlacementKind.WorldShore && missing.ItemRevision == 1u,
                "an unknown or parent-relative cart position is not treated as an arbitrary market position");
        }
    }
}
