using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestRetiredOperationProjection(string tempRoot)
    {
        var config = new ServerConfig { WorldId = "retired-result", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, "retired-result"), tx, config);
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        uint first = AuthenticateModClient(host, tx, 80, a, "A", null, out bool rejected);
        Assert(!rejected, "first peer joined");
        var db = host.Database;
        uint retired = db.AllocateItemId();
        db.Items[retired] = new ItemRecord { ItemId = retired, PrefabIndex = 53, ItemRevision = 3,
            Placement = ItemPlacementKind.Tombstone, TombstoneReason = "BubbleDespawn" };

        uint second = AuthenticateModClient(host, tx, 81, b, "B", null, out rejected);
        Assert(!rejected && !JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(b.PlayerId, db.ServerTick))
            .Items.Any(row => row.ItemId == retired), "new peer has no local tombstone for a retired output");
        Vector3 shore = db.DefaultSpawnPos;
        SendModWireMsg(host, 80, new PlayerStateMsg { NetId = first, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        SendModWireMsg(host, 81, new PlayerStateMsg { NetId = second, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(first) && x.MemberNetIds.Contains(second));
        Assert(bubble.LeaderNetId != 0, "active leader");
        uint leader = bubble.LeaderNetId == first ? 80u : 81u;
        uint observer = leader == 80u ? 81u : 80u;

        ItemStateMsg State(uint id) => new ItemStateMsg { InstanceId = (int)id, PrefabIndex = 53, Revision = 3,
            Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity, Sold = true, CargoPort = -1, InventorySlot = -1 };
        var old = new CreatedItemState { LocalId = 12, State = State(retired) };
        var left = new CreatedItemState { LocalId = 11, State = State(db.AllocateItemId()) };
        var right = new CreatedItemState { LocalId = 13, State = State(db.AllocateItemId()) };
        var change = State(db.AllocateItemId());
        var result = new ItemOperationResultMsg
        {
            OperationId = 20, Actor = bubble.LeaderNetId, WorldTick = 42, WorldEffects = 1,
            Created = new[] { left, old, right }, Changed = new[] { old.State, change }, Consumed = new[] { (int)db.AllocateItemId() }
        };
        ItemOperationResultMsg Relay()
        {
            tx.Sent.Clear();
            SendModWireMsg(host, leader, result);
            return tx.Sent.Where(p => p.SessionId == observer).Select(p => p.Msg).OfType<ItemOperationResultMsg>().Single();
        }
        var actual = Relay();
        Assert(actual.Created.Select(c => c.LocalId).SequenceEqual(new[] { 11, 13 }) &&
            actual.Changed.Single().InstanceId == change.InstanceId && actual.Status == ItemOperationBody.PartialFault,
            "a retained operation cannot recreate or wait for a retired item on late join");
        Assert(actual.Consumed.SequenceEqual(result.Consumed) && actual.WorldEffects == 1 && actual.WorldTick == 42 &&
            actual.Actor == result.Actor && actual.OperationId == result.OperationId &&
            db.Items[retired].Placement == ItemPlacementKind.Tombstone, "keep siblings, effects, acknowledgements and canonical retirement");

        result.Created = new[] { old };
        result.Changed = Array.Empty<ItemStateMsg>();
        result.Status = ItemOperationBody.MissingTarget;
        actual = Relay();
        Assert(actual.Created.Length == 0 && actual.Status == result.Status && actual.Consumed.SequenceEqual(result.Consumed),
            "all outputs retired still delivers unmatched prediction cleanup and consumed inputs");

        result.Created = new[] { left, right };
        result.Status = ItemOperationBody.Applied;
        Assert(Protocol.Write(Relay()).CopyData().SequenceEqual(Protocol.Write(result).CopyData()),
            "ordinary operation body does not change");
    }
}
