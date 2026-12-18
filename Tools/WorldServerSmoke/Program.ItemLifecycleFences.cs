using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    private static void TestItemRetirementAndAdminMove(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "item-retirement", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, "item-retirement"), tx, cfg);
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        uint first = AuthenticateModClient(host, tx, 80, a, "A", null, out bool rejected);
        Assert(!rejected, "first observer joined");
        uint second = AuthenticateModClient(host, tx, 81, b, "B", null, out rejected);
        Assert(!rejected, "second observer joined");
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "test port exists");
        var shore = new Vector3(port.X, 2, port.Z);
        SendModWireMsg(host, 80, new PlayerStateMsg { NetId = first, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        SendModWireMsg(host, 81, new PlayerStateMsg { NetId = second, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(first) && x.MemberNetIds.Contains(second));
        Assert(bubble.LeaderNetId != 0, "active leader");
        uint leader = bubble.LeaderNetId == first ? 80u : 81u;
        uint observer = leader == 80u ? 81u : 80u;

        uint deadId = host.Database.AllocateItemId();
        uint liveId = host.Database.AllocateItemId();
        ItemRecord ShoreItem(uint id, ItemPlacementKind placement) => new ItemRecord
        {
            ItemId = id, PrefabIndex = 53, ItemRevision = 5, Placement = placement,
            LocalPos = shore, Health = 100, Amount = 1, LastConfirmedPos = shore
        };
        host.Database.Items[deadId] = ShoreItem(deadId, ItemPlacementKind.Tombstone);
        host.Database.Items[deadId].TombstoneReason = "BubbleDespawn";
        host.Database.Items[liveId] = ShoreItem(liveId, ItemPlacementKind.WorldShore);

        var lateBaseline = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(b.PlayerId, host.Database.ServerTick));
        Assert(!lateBaseline.Items.Any(x => x.ItemId == deadId), "late join has no prior tombstone to reject a peer echo");
        SpawnObjectMsg PeerSpawn(uint id, bool snapshot) => new SpawnObjectMsg
        {
            Kind = (byte)NetObjKind.Item, InstanceId = (int)id, PrefabIndex = 53, Revision = 5,
            Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = shore, Rot = Quaternion.identity,
            Amount = 1, Health = 100, Sold = true, CargoPort = -1, InventorySlot = -1, MissionIndex = -1,
            IsSnapshot = snapshot, IsBaselineItem = snapshot
        };
        tx.Sent.Clear();
        SendModWireMsg(host, leader, PeerSpawn(deadId, true));
        SendModWireMsg(host, leader, PeerSpawn(deadId, false));
        SendModWireMsg(host, leader, PeerSpawn(liveId, true));
        Assert(!tx.Sent.Any(s => s.Msg is SpawnObjectMsg m && m.InstanceId == deadId) &&
            host.Database.Items[deadId].Placement == ItemPlacementKind.Tombstone, "peer snapshot or spawn cannot republish a retired ID");
        Assert(tx.Sent.Any(s => s.SessionId == observer && s.Msg is SpawnObjectMsg m && m.InstanceId == liveId),
            "ordinary peer manifest for a live item is not suppressed");

        Row MoveRequest(string mode, string fingerprint = "", string operation = "") => new Row
        {
            ["entity"] = "item", ["mode"] = mode, ["action"] = "move", ["id"] = liveId.ToString(),
            ["target"] = new Row { ["kind"] = "port_pier", ["portId"] = 0 },
            ["fingerprint"] = fingerprint, ["operationId"] = operation
        };
        string Fingerprint()
        {
            var preview = host.RunPanelRpc(MoveRequest("preview"));
            Assert(((string[])preview["blocked"]).Length == 0, "move preview is allowed");
            return SimpleJson.GetString(preview, "fingerprint", "");
        }

        // A retired legacy cargo ID keeps its old slot in storage; direct same-ID
        // admin restores and ownership metadata must both project it as detached.
        host.Database.Items[liveId].MissionIndex = 2;
        LegacyMissionCargoFence.Record(host.Database, new[] { liveId });
        string fingerprint = Fingerprint();
        tx.Sent.Clear();
        var applied = host.RunPanelRpc(MoveRequest("apply", fingerprint, Guid.NewGuid().ToString("N")));
        Assert(SimpleJson.GetBool(applied, "applied", false)
            && host.Database.Items[liveId].Placement == ItemPlacementKind.WorldShore,
            "admin move preserves the same live identity");
        int evicted = tx.Sent.FindIndex(s => s.SessionId == observer &&
            s.Msg is DespawnObjectMsg d && d.InstanceId == liveId);
        int restored = tx.Sent.FindIndex(s => s.SessionId == observer &&
            s.Msg is SpawnObjectMsg m && m.InstanceId == liveId && m.IsBaselineItem && m.IsSnapshot);
        Assert(evicted >= 0 && restored > evicted, "authorized server restores the same ID after clearing the old replica");

        Assert(((SpawnObjectMsg)tx.Sent[restored].Msg).MissionIndex == LegacyMissionCargoFence.DetachedProjection &&
            tx.Sent.Any(p => p.SessionId == observer && p.Msg is ItemOwnershipMsg o && o.ItemId == liveId &&
                o.MissionIndex == LegacyMissionCargoFence.DetachedProjection) &&
            host.Database.Items[liveId].MissionIndex == 2, "server direct spawn agrees with ownership without rewriting legacy records");

        ulong beforeOpId = host.Database.LastOperationId;
        uint beforeRevision = host.Database.Items[liveId].ItemRevision;
        fingerprint = Fingerprint();
        tx.Sent.Clear();
        host.Wal.Dispose();
        bool failed = false;
        try
        {
            WorldServerHost.DispatchBuiltInAdminRpc(host.Database, host, cfg,
                MoveRequest("apply", fingerprint, Guid.NewGuid().ToString("N")), skipAdminBaseline: true);
        }
        catch (ObjectDisposedException) { failed = true; }
        Assert(failed && host.Database.LastOperationId == beforeOpId &&
            host.Database.Items[liveId].ItemRevision == beforeRevision &&
            !tx.Sent.Any(s => s.Msg is DespawnObjectMsg || s.Msg is SpawnObjectMsg),
            "failed WAL write cannot send a move's eviction or restore");
    }
}
