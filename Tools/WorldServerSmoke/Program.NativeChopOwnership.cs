using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using LiteNetLib;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNativeChopOwnershipReceipt(string root)
    {
        const uint leaderSid = 81, actorSid = 82;
        var cfg = new ServerConfig { WorldId = "stock-hatchet-ownership", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        var center = new Vector3(20f, 0f, 15f);
        WorldClientSession Join(uint sid, string name)
        {
            var identity = IdentityCrypto.GenerateIdentity();
            var actor = host.Database.GetOrCreatePlayer(identity.PlayerId, name, "");
            actor.SupportKind = SupportAnchorKind.Shore;
            actor.SupportPos = center;
            uint n = AuthenticateModClient(host, tx, sid, identity, name, null, out bool denied, gameVersion: "1.0.7");
            Assert(!denied && n != 0, "native client joins");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = n, Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity });
            return host.SessionsByIdInternal[sid];
        }
        var leader = Join(leaderSid, "Simulator"); var guest = Join(actorSid, "Cutter");
        host.Tick(host.ClockMs + 2000L);
        Assert(host.Clusterer.CurrentBubbles[guest.Routing.BubbleId].LeaderNetId == leader.NetId, "independent simulator");
        int seed = 4200;
        var crew = Guid.NewGuid();
        host.Database.Players[guest.PlayerId].CrewId = crew;
        foreach (var mode in new[] { ItemAccessMode.Personal, ItemAccessMode.Crew })
        {
            int id = seed; seed += 10;
            var input = new ItemRecord { ItemId = (uint)id, PrefabIndex = 104, ItemRevision = 1, IsSold = true,
                Placement = ItemPlacementKind.WorldShore, LocalPos = center, LocalRot = Quaternion.identity, AccessMode = mode,
                OwnerPlayerId = mode == ItemAccessMode.Personal ? guest.PlayerId : Guid.Empty,
                OwnerCrewId = mode == ItemAccessMode.Crew ? crew : Guid.Empty };
            host.Database.Items[input.ItemId] = input;
            var result = new ItemOperationResultMsg { Actor = guest.NetId, OperationId = (uint)id, Status = ItemOperationBody.MissingTarget };
            void Send() => SendModWireMsg(host, leaderSid, result);
            Send(); Send();
            bool Live(int i) => host.Database.Items.TryGetValue((uint)i, out var item) && item.Placement != ItemPlacementKind.Tombstone;
            Assert(Live(id) && input.AccessMode == mode && !Live(id+1) && !Live(id+2), "refusal mutated an owned source or published partial logs");

            result.OperationId++;
            result.Status = ItemOperationBody.Applied;
            result.Consumed = new[] {id};
            result.Created = new[] {0,1}.Select(i => new CreatedItemState {
                LocalId = 1021+i, State = new ItemStateMsg { InstanceId = id+1+i, PrefabIndex = 282+i,
                    Frame = CoordFrame.World, Pos = center + new Vector3(i*.1f, 0f, 0f), Rot = Quaternion.identity, Revision = 1, Sold = true } }).ToArray();
            int before = host.Database.Items.Count;
            Send(); Send();
            // The simulator follows the correlated result with the ordinary registry despawn.
            SendModWireMsg(host, leaderSid, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = id });
            Send();
            Assert(!Live(id) && host.Database.Items.Count <= before + 2 && Live(id+1) && Live(id+2),
                "complete receipt plus native retirement must leave only the two expected new identities");
            foreach (var row in result.Created)
            {
                Assert(host.Database.Items.TryGetValue((uint)row.State.InstanceId, out var log) && log.PrefabIndex == row.State.PrefabIndex &&
                    log.AccessMode == mode && log.OwnerPlayerId == input.OwnerPlayerId && log.OwnerCrewId == input.OwnerCrewId,
                    "complete receipt failed to inherit exact owner and both log identities on shore");
            }
        }
    }
}
