using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    private static void TestDedicatedDeckManifestRelay(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "deck-manifest", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, "deck-manifest"), tx, cfg);
        var boat = host.Database.AddStarterVessel(20, new Vector3(230f, 0f, -112f));
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        foreach (var id in new[] { a, b })
        {
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor", "");
            player.SupportKind = SupportAnchorKind.Vessel;
            player.SupportVesselId = boat.VesselId;
            player.SupportBoatIndex = boat.BoatIndex;
        }

        const uint leaderCandidate = 91u, observerCandidate = 92u;
        uint first = AuthenticateModClient(host, tx, leaderCandidate, a, "A", null, out bool rejected);
        Assert(!rejected && first != 0u, "first player admitted");
        uint second = AuthenticateModClient(host, tx, observerCandidate, b, "B", null, out rejected);
        Assert(!rejected && second != 0u, "second player admitted");
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x =>
            x.MemberNetIds.Contains(first) && x.MemberNetIds.Contains(second) &&
            x.SimulatedBoatIndices.Contains(boat.BoatIndex));
        Assert(bubble.LeaderNetId == first || bubble.LeaderNetId == second, "one player simulates the dhow");
        uint leader = bubble.LeaderNetId == first ? leaderCandidate : observerCandidate;
        uint observer = leader == leaderCandidate ? observerCandidate : leaderCandidate;

        // The medium dhow's hull has a real yaw and vertical offset relative to its saveable body.
        var hullPos = new Vector3(3.25f, 0.4f, -1.75f);
        var hullRot = new Quaternion(0f, 0.258819f, 0f, 0.9659258f);
        Assert(WorldPortCatalog.ConvertHullLocalToBodyLocal(boat.PrefabIndex, hullPos, hullRot,
            out var bodyPos, out var bodyRot) && hullPos != bodyPos && hullRot != bodyRot,
            "fixture distinguishes both coordinate and rotation bases");
        var deck = new ItemRecord
        {
            ItemId = host.Database.AllocateItemId(), PrefabIndex = 53, ItemRevision = 23,
            Placement = ItemPlacementKind.VesselDeck, VesselId = boat.VesselId,
            LocalPos = bodyPos, LocalRot = bodyRot, Health = 100f, Amount = 2f
        };
        host.Database.Items.Add(deck.ItemId, deck);
        var manifest = new SpawnObjectMsg
        {
            Kind = (byte)NetObjKind.Item, InstanceId = (int)deck.ItemId, PrefabIndex = deck.PrefabIndex,
            IsBaselineItem = true, IsSnapshot = true, Revision = deck.ItemRevision + 1, Tick = 1234,
            Frame = CoordFrame.Boat, BoatIndex = boat.BoatIndex, Pos = hullPos, Rot = hullRot,
            Sold = true, Health = deck.Health, Amount = deck.Amount,
        };
        ulong beforeOpId = host.Database.LastOperationId;
        ulong beforeWalId = host.Wal.LastOperationId;
        tx.Sent.Clear();
        SendModWireMsg(host, leader, manifest);
        SendModWireMsg(host, leader, manifest);
        var echoes = tx.Sent.Where(s => s.Msg is SpawnObjectMsg m && m.InstanceId == manifest.InstanceId).ToArray();
        Assert(echoes.Length == 2 && echoes.All(s => s.SessionId == observer),
            "peer deck manifest and its repeat reach only the observer");
        manifest.IsSnapshot = false;
        byte[] Wire(SpawnObjectMsg msg)
        {
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            return writer.CopyData();
        }
        byte[] ordinaryManifest = Wire(manifest);
        Assert(echoes.All(s => s.Channel == PeerExt.InteractiveChannel &&
            s.Method == DeliveryMethod.ReliableOrdered &&
            Wire((SpawnObjectMsg)s.Msg).SequenceEqual(ordinaryManifest)),
            "raw peer relays retain the baseline identity, revision and hull pose without claiming a server restore");
        var unchanged = host.Database.Items[deck.ItemId];
        Assert(host.Database.LastOperationId == beforeOpId && host.Wal.LastOperationId == beforeWalId &&
            unchanged.VesselId == boat.VesselId && unchanged.Placement == ItemPlacementKind.VesselDeck &&
            unchanged.ItemRevision == 23 && unchanged.LocalPos.Equals(bodyPos) && unchanged.LocalRot.Equals(bodyRot),
            "a peer snapshot is only a projection, not a save repair or a placement operation");

        Row Move(string mode, string fingerprint = "", string operation = "") => new Row
        {
            ["entity"] = "item", ["mode"] = mode, ["action"] = "move", ["id"] = deck.ItemId.ToString(),
            ["target"] = new Row { ["kind"] = "vessel_deck", ["vesselId"] = boat.VesselId.ToString("N") },
            ["fingerprint"] = fingerprint, ["operationId"] = operation
        };
        var preview = host.RunPanelRpc(Move("preview"));
        Assert(((string[])preview["blocked"]).Length == 0, "test admin deck move is allowed");
        tx.Sent.Clear();
        var applied = host.RunPanelRpc(Move("apply", SimpleJson.GetString(preview, "fingerprint", ""), Guid.NewGuid().ToString("N")));
        Assert(SimpleJson.GetBool(applied, "applied", false), "test admin deck move succeeds");
        var moved = host.Database.Items[deck.ItemId];
        Assert(tx.Sent.Any(s => s.SessionId == observer && s.Msg is SpawnObjectMsg m &&
            m.InstanceId == deck.ItemId && m.IsBaselineItem && m.IsSnapshot &&
            m.Frame == CoordFrame.Boat && m.BoatIndex == boat.BoatIndex &&
            m.Revision == moved.ItemRevision && m.Pos.Equals(moved.LocalPos) && m.Rot.Equals(moved.LocalRot)),
            "direct server restores still transmit the canonical saveable-body pose");
    }
}
