using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private sealed class CartWorld : IDisposable
    {
        internal readonly CapturingTransport Wire = new CapturingTransport();
        internal readonly WorldServerHost Host;
        internal readonly Vector3 At = new Vector3(100, 2, 100);
        internal readonly WorldClientSession A, B, M;
        internal CartWorld(string root, string name)
        {
            var cfg = new ServerConfig { WorldId = name, Port = 0, UseRealStarterWorld = false,
                RequireScopedAuthorityV1 = true, PauseWhenEmpty = false };
            Host = new WorldServerHost(Path.Combine(root, name), Wire, cfg);
            Host.Tick(50);
            WorldClientSession Join(uint sid)
            {
                var key = ScopedBegin(Host, cfg, Wire, sid, At);
                ScopedSceneReady(Host, key);
                ScopedSend(Host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(Wire, key)));
                return Host.Sessions.ById[sid];
            }
            A = Join(80); B = Join(81); M = Join(82);
            Elect(A);
        }

        internal void Elect(WorldClientSession next)
        {
            foreach (var session in Host.Sessions.ById.Values)
                session.ScopedLeaseBackoffUntilMs = session == next ? 0 : long.MaxValue;
            Host.Tick(Host.ClockMs + 300);
            Host.StepClustering(Host.CurrentLogicMsExternal(), forceRun: true);
            Assert(Host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == next.NetId, "cart leader elected");
        }

        internal ItemRecord Add(ItemRecord parent = null, Guid? cart = null)
        {
            var row = new ItemRecord
            {
                ItemId = Host.Database.AllocateItemId(), PrefabIndex = 29, IsSold = true,
                Placement = parent == null ? ItemPlacementKind.WorldShore : ItemPlacementKind.Container,
                ParentItemId = parent?.ItemId ?? 0, ItemRevision = 1, Health = 81, Amount = 2,
                SceneKey = cart.HasValue ? VanillaSaveImporter.EncodeItemMetadataKey(0, 101) : "",
                CargoCarrierOwnerPlayerId = cart ?? Guid.Empty, DaysInStorage = cart.HasValue ? 4 : 0,
                LocalPos = At, LastConfirmedPos = At, LocalRot = Quaternion.identity, LastConfirmedRot = Quaternion.identity,
                LastConfirmedKind = SupportAnchorKind.Shore
            };
            Host.Database.Items.Add(row.ItemId, row);
            return row;
        }

        public void Dispose() => Host.Dispose();
    }

    private static void TestFormerLeaderMemberCartDeposit(string root)
    {
        using var w = new CartWorld(root, "former-member-cart");
        var host = w.Host;
        var m = w.M;

        var policies = new[] { ItemOwnershipPolicy.Open, ItemOwnershipPolicy.CoopProtected, ItemOwnershipPolicy.StrictPersonal };
        var rows = (from policy in policies
                    from mode in new[] { ItemAccessMode.Public, ItemAccessMode.Crew, ItemAccessMode.Personal }
                    select (policy, mode, item: w.Add())).ToArray();
        foreach (var row in rows)
            ItemAccessPolicyEngine.SetAccess(row.item, row.mode, row.mode == ItemAccessMode.Crew
                ? host.Database.Players[m.PlayerId].CrewId : m.PlayerId);
        var unknown = w.Add(); var own = w.Add(); var changed = w.Add();
        var repeated = w.Add();
        w.Elect(w.B);
        static void Deposit(CartWorld world, ItemRecord item, uint actor) => ScopedSend(world.Host, world.A.SessionId, new ItemStateMsg
        {
            InstanceId = (int)item.ItemId, PrefabIndex = item.PrefabIndex, Revision = 2, Sold = true,
            Requester = actor, RequestId = 42, CargoPort = 1, HolderNetId = 0, CrateId = 0, InventorySlot = -1,
            Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = Vector3.zero, Rot = Quaternion.identity,
            Amount = 2, Health = 81
        });
        var livePos = m.Routing.RealPos = w.At + new Vector3(5, 0, 0);
        foreach (var row in rows)
        {
            host.Economy.OwnershipPolicy = row.policy;
            w.Wire.Sent.Clear();
            Deposit(w, row.item, m.NetId);
            Assert(row.item.CargoCarrierOwnerPlayerId == m.PlayerId && row.item.LocalPos == livePos,
                "late member deposit uses member and live position " + row.policy + " " + row.mode);
            Assert(w.Wire.Sent.Count(p => p.SessionId == m.SessionId && p.Msg is ItemStateMsg s &&
                s.InstanceId == row.item.ItemId && s.Requester == 0 && s.RequestId == 0) == 1 &&
                !w.Wire.Sent.Any(p => p.SessionId != m.SessionId && p.Msg is ItemStateMsg),
                "only owner receives state and no stale ACK");
            w.Wire.Sent.Clear();
            Deposit(w, row.item, m.NetId);
            Assert(w.Wire.Sent.Count == 0, "duplicate did not relay");
        }
        Deposit(w, unknown, 90001);
        changed.ItemRevision++;
        Deposit(w, changed, m.NetId);
        Assert(unknown.ItemRevision == 1 && changed.CargoCarrierOwnerPlayerId == Guid.Empty, "unknown or changed rejected");
        Deposit(w, own, 0);
        Assert(own.CargoCarrierOwnerPlayerId == w.A.PlayerId, "zero requester is former leader");
        w.Elect(w.A);
        w.Elect(w.B);
        Deposit(w, repeated, m.NetId);
        Assert(repeated.ItemRevision == 1, "second shore demotion without Ready cannot reapply");

        using var splitWorld = new CartWorld(root, "former-member-split");
        host = splitWorld.Host;
        m = splitWorld.M;
        var cutPos = m.Routing.RealPos = splitWorld.At + new Vector3(3, 0, 0);
        var split = splitWorld.Add(); var disconnected = splitWorld.Add(); var reused = splitWorld.Add();
        splitWorld.Elect(splitWorld.B);
        m.Routing.RealPos = splitWorld.At + new Vector3(9000, 0, 0);
        long now = host.CurrentLogicMsExternal();
        host.StepClustering(now + 1, forceRun: true);
        host.StepClustering(now + BubbleClusterer.SplitHoldMs + 500, forceRun: true);
        Assert(m.Routing.BubbleId != splitWorld.B.Routing.BubbleId, "member split");
        splitWorld.Wire.Sent.Clear();
        Deposit(splitWorld, split, m.NetId);
        Assert(split.CargoCarrierOwnerPlayerId == m.PlayerId && !splitWorld.Wire.Sent.Any(p => p.Msg is ItemStateMsg),
            "split owner waits for baseline");
        host.OnPeerDisconnected(m.SessionId, "member departed");
        Deposit(splitWorld, disconnected, m.NetId);
        Assert(disconnected.CargoCarrierOwnerPlayerId == m.PlayerId && disconnected.LocalPos == cutPos, "offline cut position");
        host.Sessions.ByNetId[m.NetId] = splitWorld.B;
        try { Deposit(splitWorld, reused, m.NetId); }
        finally { host.Sessions.ByNetId.Remove(m.NetId); }
        Assert(reused.CargoCarrierOwnerPlayerId == m.PlayerId && reused.LocalPos == cutPos, "reused net ID cannot replace actor");
    }

    private static void TestNestedCartMoveByStateAndSpawn(string root)
    {
        foreach (bool spawn in new[] { false, true })
        {
            using var w = new CartWorld(root, "cart-tree-" + spawn);
            var host = w.Host;
            var db = host.Database;
            var m = w.M;
            var observer = w.B;
            void Move(ItemRecord row, ItemRecord parent, WorldClientSession actor, int port = -1)
            {
                int crate = (int)(parent?.ItemId ?? 0);
                if (spawn)
                    ScopedSend(host, w.A.SessionId, new SpawnObjectMsg { Kind = (byte)NetObjKind.Item,
                        InstanceId = (int)row.ItemId, PrefabIndex = 29, Revision = row.ItemRevision + 1, Sold = true,
                        AuthorRequester = actor.NetId, CrateId = crate, CargoPort = port, IsBaselineItem = true,
                        Frame = CoordFrame.World, Pos = w.At, Rot = Quaternion.identity, Health = 39 });
                else
                    ScopedSend(host, w.A.SessionId, new ItemStateMsg { InstanceId = (int)row.ItemId, PrefabIndex = 29,
                        Revision = row.ItemRevision + 1, Sold = true, Requester = actor.NetId, CrateId = crate,
                        CargoPort = port, Frame = CoordFrame.World, Pos = w.At, Rot = Quaternion.identity, Health = 39 });
            }
            var cart = w.Add(cart: m.PlayerId); var inner = w.Add(cart);
            var other = w.Add(cart: observer.PlayerId); var legacy = w.Add(cart: Guid.Empty);
            var moving = w.Add(); var child = w.Add(moving);
            host.Economy.OwnershipPolicy = ItemOwnershipPolicy.Open;
            Move(moving, inner, observer);
            Assert(moving.ItemRevision == 1 && moving.Health == 81 && moving.ParentItemId == 0, "foreign destination blocked under Open");
            var orphan = w.Add(inner);
            orphan.ParentItemId = 99999;
            Move(orphan, null, m);
            Assert(orphan.ItemRevision == 1 && orphan.ParentItemId == 99999, "broken source is not public");
            host.Economy.OwnershipPolicy = ItemOwnershipPolicy.StrictPersonal;
            ItemAccessPolicyEngine.SetAccess(child, ItemAccessMode.Personal, observer.PlayerId);
            Move(moving, inner, m);
            Assert(moving.ItemRevision == 1, "foreign child blocks deposit");
            ItemAccessPolicyEngine.SetAccess(child, ItemAccessMode.Personal, m.PlayerId);
            Move(moving, inner, m);
            Assert(moving.ParentItemId == inner.ItemId && moving.SceneKey == "" && moving.CargoCarrierOwnerPlayerId == Guid.Empty &&
                CargoCarrierOwnership.ResolveCartRoot(db, child) == cart, "deep deposit inherits cart");
            host.Economy.OwnershipPolicy = ItemOwnershipPolicy.Open;
            Move(moving, null, observer);
            Move(moving, other, m);
            Move(moving, child, m);
            Move(moving, inner, m, 1);
            Move(moving, new ItemRecord { ItemId = 99999 }, m);
            Assert(moving.ItemRevision == 2 && moving.ParentItemId == inner.ItemId && cart.DaysInStorage == 4,
                "foreign source, other owner, cycle, ambiguous and dangling target leave graph intact");
            observer.EvictedLiveItems?.Clear();
            Move(moving, cart, m);
            Assert(moving.ParentItemId == cart.ItemId && moving.ItemRevision == 3 && cart.DaysInStorage == 4,
                "same cart reparent preserves stay");
            observer.EvictedLiveItems?.Clear();
            Move(moving, null, m);
            Assert(moving.ParentItemId == 0 && observer.EvictedLiveItems.Contains(moving.ItemId) &&
                observer.EvictedLiveItems.Contains(child.ItemId) && !observer.EvictedLiveItems.Contains(cart.ItemId) &&
                !observer.EvictedLiveItems.Contains(inner.ItemId), "only moved subtree marked for revival");
            Move(legacy, null, m, 1);
            Assert(legacy.ItemRevision == 2 && legacy.CargoCarrierOwnerPlayerId == Guid.Empty && legacy.DaysInStorage == 4,
                "legacy refresh retains unowned stay");
            var deepest = inner;
            for (int i = 3; i <= 6; i++) deepest = w.Add(deepest);
            var seventh = w.Add(deepest);
            Move(moving, seventh, m);
            Assert(moving.ParentItemId == 0, "ninth record in subtree refused");
            Move(moving, deepest, m);
            Assert(moving.ParentItemId == deepest.ItemId && CargoCarrierOwnership.ResolveCartRoot(db, child) == cart,
                "eighth record fits");
            if (spawn)
            {
                uint next = db.NextItemId;
                var fresh = new ItemRecord { ItemId = next + 20 };
                Move(fresh, inner, observer);
                Assert(db.NextItemId == next && !db.Items.ContainsKey(fresh.ItemId), "rejected spawn leaves allocator untouched");
                Move(fresh, inner, m);
                Assert(db.Items[fresh.ItemId].ParentItemId == inner.ItemId && db.NextItemId == fresh.ItemId + 1,
                    "new nested spawn registered once");
            }
        }
    }
}
