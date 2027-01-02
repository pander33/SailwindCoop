using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestPersonalCartProjection(string tempRoot)
    {
        const uint ownerSid = 110u, distantSid = 111u, loadingSid = 112u, waitingSid = 113u, liveSid = 114u;
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "cart port exists");
        var at = new Vector3(port.X, 2f, port.Z);
        var far = at + new Vector3(2000f, 0f, 0f);
        var wire = new ModApiSmokeTransport();
        var cfg = new ServerConfig { WorldId = "personal-cart-projection", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), wire, cfg);
        var owner = IdentityCrypto.GenerateIdentity();
        var crate = new ItemRecord
        {
            ItemId = host.Database.AllocateItemId(), PrefabIndex = 29,
            Placement = ItemPlacementKind.WorldShore, AccessMode = ItemAccessMode.Personal, OwnerPlayerId = owner.PlayerId,
            IsSold = true, Amount = 2f, Health = 100f, ItemRevision = 1u,
            LocalPos = at, LocalRot = Quaternion.identity, LastConfirmedKind = SupportAnchorKind.Shore,
            LastConfirmedPos = at, LastConfirmedRot = Quaternion.identity,
        };
        var child = crate.Clone();
        child.ItemId = host.Database.AllocateItemId();
        child.PrefabIndex = 53; child.Placement = ItemPlacementKind.Container; child.ParentItemId = crate.ItemId;
        host.Database.Items.Add(crate.ItemId, crate);
        host.Database.Items.Add(child.ItemId, child);

        uint Join(uint sid, ClientIdentity identity, Vector3 pos, Action waiting = null, Action loading = null)
        {
            var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Cart observer " + sid, "");
            player.SupportKind = SupportAnchorKind.Shore; player.SupportPos = pos;
            // Each observer starts in range of the public, loose crate before it is stored.
            Assert(JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(identity.PlayerId, 1L))
                .Items.Any(i => i.ItemId == child.ItemId), "observer has child in the original baseline");
            uint netId = AuthenticateModClient(host, wire, sid, identity, "Cart observer " + sid,
                null, out bool rejected, coreFeatures: HelloExtClientFeatures.CargoStorageAge,
                beforeCatchUpAck: waiting, finishScopedBootstrap: loading);
            Assert(!rejected, "observer admitted");
            if (loading == null && waiting == null)
                SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                    Pos = pos, Rot = Quaternion.identity });
            return netId;
        }

        uint ownerNet = Join(ownerSid, owner, at);
        uint distantNet = Join(distantSid, IdentityCrypto.GenerateIdentity(), far);
        host.Tick(host.ClockMs + 1500L);
        // The distant observer once had the baseline, and then sailed well out
        // of its original shore radius. Its cached native item still needs the
        // identity-only revocation.
        SendModWireMsg(host, distantSid, new PlayerStateMsg { NetId = distantNet, Frame = CoordFrame.World,
            Pos = far + new Vector3(5000f, 0f, 0f), Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 2500L);
        Assert((host.Sessions.ById[distantSid].Routing.RealPos - at).sqrMagnitude > 3000f * 3000f,
            "previous observer is now outside original join radius");
        Assert(host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(ownerNet)).LeaderNetId == ownerNet &&
            !host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(ownerNet)).MemberNetIds.Contains(distantNet),
            "owner and earlier observer are in separate bubbles");

        uint liveNet = Join(liveSid, IdentityCrypto.GenerateIdentity(), at);
        host.Tick(host.ClockMs + 500L);
        var liveCrate = crate.Clone();
        liveCrate.ItemId = host.Database.AllocateItemId();
        host.Database.Items.Add(liveCrate.ItemId, liveCrate);
        wire.Sent.Clear();
        SendModWireMsg(host, ownerSid, new SpawnObjectMsg
        {
            Kind = (byte)NetObjKind.Item, InstanceId = (int)liveCrate.ItemId, PrefabIndex = liveCrate.PrefabIndex,
            Revision = 1u, Frame = CoordFrame.World, Pos = at, Rot = Quaternion.identity, Sold = true,
            Amount = liveCrate.Amount, Health = liveCrate.Health, CargoPort = -1, InventorySlot = -1, MissionIndex = -1,
        });
        Assert(wire.Sent.Any(p => p.SessionId == liveSid && p.Msg is SpawnObjectMsg sp &&
            sp.InstanceId == (int)liveCrate.ItemId), "the second observer received a normal live spawn after joining");
        SendModWireMsg(host, liveSid, new PlayerStateMsg { NetId = liveNet, Frame = CoordFrame.World,
            Pos = far + new Vector3(7000f, 0f, 0f), Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 2500L);
        Assert((host.Sessions.ById[liveSid].Routing.RealPos - at).sqrMagnitude > 3000f * 3000f,
            "live-spawn observer is now outside original join radius");
        // Spatial separation alone isn't enough while the clusterer's
        // normal split grace is still active.
        long splitAt = host.CurrentLogicMsExternal() + 1000L;
        host.StepClustering(splitAt, forceRun: true);
        host.StepClustering(splitAt + BubbleClusterer.SplitHoldMs + 500L, forceRun: true);
        Assert(!host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(ownerNet)).MemberNetIds.Contains(liveNet),
            "live-spawn observer has really left the source bubble");

        // A child added after the original two observers left has never
        // been materialized in their trees. Its ID is not in their audience.
        var newChild = child.Clone();
        newChild.ItemId = host.Database.AllocateItemId();
        host.Database.Items.Add(newChild.ItemId, newChild);
        Assert(host.Sessions.ById[distantSid].CartProjectionItems?.Contains(newChild.ItemId) != true &&
            host.Sessions.ById[liveSid].CartProjectionItems?.Contains(newChild.ItemId) != true,
            "neither departed observer has ever been sent the new child");

        Join(loadingSid, IdentityCrypto.GenerateIdentity(), at, loading: () => { });
        Assert(host.Sessions.ById[loadingSid].Stage == PeerJoinStage.LoadingBootstrap, "loading observer is between cuts");
        // Exercise the same immutable join cut that a negotiated scoped join retains.
        // The delivered-ID witness is separate and must remove identities after a revocation.
        var loadingPeer = host.Sessions.ById[loadingSid];
        loadingPeer.ScopedJoinItems = new System.Collections.Generic.HashSet<uint>(loadingPeer.CartProjectionItems);
        Join(waitingSid, IdentityCrypto.GenerateIdentity(), at, waiting: () =>
        {
            Assert(host.Sessions.ById[waitingSid].Stage == PeerJoinStage.WaitingCatchUpAck, "waiting observer has applied the first cut");
            wire.Sent.Clear();
            SendModWireMsg(host, ownerSid, new ItemStateMsg
            {
                InstanceId = (int)crate.ItemId, PrefabIndex = crate.PrefabIndex, Revision = 2u,
                Frame = CoordFrame.World, Pos = at, Rot = Quaternion.identity, CargoPort = 1,
                Amount = crate.Amount, Health = crate.Health, InventorySlot = -1, Sold = true
            });
            Assert(crate.CargoCarrierOwnerPlayerId == owner.PlayerId, "normal deposit committed on server");
            bool OrderedRevocation(System.Collections.Generic.IEnumerable<INetMessage> packets)
            {
                var ids = packets.OfType<DespawnObjectMsg>().Select(d => d.InstanceId).ToArray();
                return Array.IndexOf(ids, (int)child.ItemId) >= 0 &&
                    Array.IndexOf(ids, (int)crate.ItemId) > Array.IndexOf(ids, (int)child.ItemId);
            }
            Assert(OrderedRevocation(wire.Sent.Where(p => p.SessionId == distantSid).Select(p => p.Msg)),
                "earlier observer in a separate bubble revokes child before root");
            Assert(!wire.Sent.Any(p => (p.SessionId == distantSid || p.SessionId == liveSid) &&
                p.Msg is DespawnObjectMsg d && d.InstanceId == (int)newChild.ItemId),
                "a previously observed root does not authorize removal of a newly materialized child to outsiders");
            Assert(OrderedRevocation(wire.Sent.Where(p => p.SessionId == waitingSid).Select(p => p.Msg)),
                "observer waiting for catch-up ack revokes child before root");
            Assert(OrderedRevocation(host.Sessions.ById[loadingSid].CatchUpQueue.Select(p => p.Value)),
                "loading observer queues revocation of child before root");
            Assert(!wire.Sent.Any(p => p.SessionId == ownerSid && p.Msg is DespawnObjectMsg d &&
                (d.InstanceId == (int)crate.ItemId || d.InstanceId == (int)child.ItemId)),
                "depositor keeps their native cargo cart");
            Assert(host.Database.Items[child.ItemId].ParentItemId == crate.ItemId &&
                child.Placement == ItemPlacementKind.Container, "private projection does not rewrite nested item data");

            // A legal refresh of the owner's still-stored item does not
            // duplicate already queued removal rows on a slow joining peer.
            wire.Sent.Clear();
            SendModWireMsg(host, ownerSid, new ItemStateMsg
            {
                InstanceId = (int)crate.ItemId, PrefabIndex = crate.PrefabIndex, Revision = 3u,
                Frame = CoordFrame.World, Pos = at, Rot = Quaternion.identity, CargoPort = 1,
                Amount = crate.Amount, Health = crate.Health, InventorySlot = -1, Sold = true
            });
            Assert(crate.ItemRevision == 3u, "stored state refresh committed");
            Assert(loadingPeer.CatchUpQueue.Count(p => p.Value is DespawnObjectMsg d &&
                d.InstanceId == (int)crate.ItemId) == 1, "immutable scoped cut cannot re-queue an already revoked ID");

            wire.Sent.Clear();
            SendModWireMsg(host, ownerSid, new ItemStateMsg
            {
                InstanceId = (int)liveCrate.ItemId, PrefabIndex = liveCrate.PrefabIndex, Revision = 2u,
                Frame = CoordFrame.World, Pos = at, Rot = Quaternion.identity, CargoPort = 1,
                Amount = liveCrate.Amount, Health = liveCrate.Health, InventorySlot = -1, Sold = true
            });
            Assert(liveCrate.CargoCarrierOwnerPlayerId == owner.PlayerId, "second normal deposit committed");
            Assert(wire.Sent.Any(p => p.SessionId == liveSid && p.Msg is DespawnObjectMsg d &&
                d.InstanceId == (int)liveCrate.ItemId), "observer of live spawn also revokes departed projection");
            Assert(!wire.Sent.Any(p => p.SessionId == distantSid && p.Msg is DespawnObjectMsg d &&
                d.InstanceId == (int)liveCrate.ItemId), "other-region observer who never saw that spawn is skipped");
        });
    }

    private static void TestRestoredCartManifestProjection(string tempRoot)
    {
        const uint viewerSid = 120u, loadingSid = 121u, ownerSid = 122u;
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "starter port exists");
        var dock = new Vector3(port.X, 2f, port.Z);
        var far = dock + new Vector3(10000f, 0f, 0f);
        var tx = new ModApiSmokeTransport();
        var cfg = new ServerConfig { WorldId = "restored-cart-manifest", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), tx, cfg);
        var owner = IdentityCrypto.GenerateIdentity();
        var ownerProfile = host.Database.GetOrCreatePlayer(owner.PlayerId, "Returning captain", "");
        ownerProfile.HasCompletedInitialSpawn = true;
        ownerProfile.SupportKind = SupportAnchorKind.Shore;
        ownerProfile.SupportPos = dock;
        var vessel = host.Database.AddStarterVessel(10, dock);
        vessel.OriginalOwnerPlayerId = owner.PlayerId;
        vessel.OwnerCrewId = Guid.Empty;
        vessel.IsStarterVessel = true;
        vessel.StarterRegion = 0;
        vessel.IsStored = true;
        vessel.StoredAtUtcMs = 1000;
        var crate = new ItemRecord
        {
            ItemId = host.Database.AllocateItemId(), PrefabIndex = 29, IsSold = true,
            Placement = ItemPlacementKind.VesselDeck, VesselId = vessel.VesselId,
            OwnerPlayerId = owner.PlayerId, AccessMode = ItemAccessMode.Personal, ItemRevision = 1u,
            LocalPos = new Vector3(1f, 1f, 1f), LocalRot = Quaternion.identity, Amount = 2f, Health = 100f,
        };
        host.Database.Items.Add(crate.ItemId, crate);
        WorldClientSession Join(uint sid, ClientIdentity identity, Vector3 pos, bool loading)
        {
            var profile = host.Database.GetOrCreatePlayer(identity.PlayerId, "Reader " + sid, "");
            profile.HasCompletedInitialSpawn = true; profile.SupportKind = SupportAnchorKind.Shore; profile.SupportPos = pos;
            uint netId = AuthenticateModClient(host, tx, sid, identity, profile.Name, null, out bool rejected,
                finishScopedBootstrap: loading ? (Action)(() => { }) : null);
            Assert(!rejected, "ordinary player admitted");
            if (!loading)
                SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                    Pos = pos, Rot = Quaternion.identity });
            return host.Sessions.ById[sid];
        }
        var viewer = Join(viewerSid, IdentityCrypto.GenerateIdentity(), far, false);
        var loadingPeer = Join(loadingSid, IdentityCrypto.GenerateIdentity(), far, true);
        Assert(viewer.CartProjectionItems?.Contains(crate.ItemId) != true &&
            loadingPeer.CartProjectionItems?.Contains(crate.ItemId) != true,
            "stored hull and cargo excluded from original baselines");
        tx.Sent.Clear();
        Join(ownerSid, owner, dock, false);
        Assert(!vessel.IsStored, "returning captain restores idle starter vessel");
        bool Restored(INetMessage message) => message is VesselLifecycleStateMsg m &&
            m.VesselId == vessel.VesselId && m.ErrorReason == "restored" &&
            m.Manifest != null && m.Manifest.DeckItems.Any(d => d.ItemId == crate.ItemId);
        Assert(tx.Sent.Any(p => p.SessionId == viewerSid && Restored(p.Msg)) &&
            loadingPeer.CatchUpQueue.Any(p => Restored(p.Value)),
            "restored lifecycle delivers the new cargo by both direct and queued routes");
        Assert(viewer.CartProjectionItems?.Contains(crate.ItemId) == true &&
            loadingPeer.CartProjectionItems?.Contains(crate.ItemId) == true,
            "the restored manifest records both actual projection audiences");
    }
}
