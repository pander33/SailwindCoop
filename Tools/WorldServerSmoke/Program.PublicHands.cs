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
    private static void TestDedicatedPublicHands(string tempRoot)
    {
        var config = new ServerConfig { WorldId = "public-hands", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, config.WorldId), wire, config);
        Vector3 shore = host.Database.DefaultSpawnPos;
        Vector3 remoteShore = shore + new Vector3(15000, 0, 0);
        var holder = IdentityCrypto.GenerateIdentity();
        var viewer = IdentityCrypto.GenerateIdentity();
        var distant = IdentityCrypto.GenerateIdentity();

        uint Join(uint sid, ClientIdentity identity, Vector3 pos, Action waiting = null)
        {
            var profile = host.Database.GetOrCreatePlayer(identity.PlayerId, "Hand test " + sid, "npc:auto|hand");
            profile.SupportKind = SupportAnchorKind.Shore;
            profile.SupportPos = pos;
            profile.HasCompletedInitialSpawn = true;
            uint id = AuthenticateModClient(host, wire, sid, identity, profile.Name, null, out bool rejected,
                beforeCatchUpAck: waiting);
            Assert(!rejected && host.Sessions.TryGetByNetId(id, out var s) && s.Stage == PeerJoinStage.Playing, "player admitted");
            return id;
        }

        const uint holderSid = 70, viewerSid = 71, distantSid = 72;
        uint holderNet = Join(holderSid, holder, shore);
        uint viewerNet = Join(viewerSid, viewer, shore);
        uint distantNet = Join(distantSid, distant, remoteShore);
        var originalBubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(holderNet));
        Assert(originalBubble.MemberNetIds.Contains(viewerNet) && !originalBubble.MemberNetIds.Contains(distantNet),
            "near and far observers must be in different scopes");
        uint leaderSid = originalBubble.LeaderNetId == holderNet ? holderSid : viewerSid;
        Assert(originalBubble.LeaderNetId == holderNet || originalBubble.LeaderNetId == viewerNet, "a known peer is leader");

        uint mug = host.Database.AllocateItemId();
        uint privateBox = host.Database.AllocateItemId();
        uint privateChild = host.Database.AllocateItemId();
        ItemRecord ShoreItem(uint id, int prefab) => new ItemRecord
        {
            ItemId = id, PrefabIndex = prefab, ItemRevision = 1, Health = 100, Amount = 1,
            Placement = ItemPlacementKind.WorldShore, LocalPos = shore, LastConfirmedPos = shore,
            LocalRot = Quaternion.identity, LastConfirmedRot = Quaternion.identity,
        };
        var mugRow = ShoreItem(mug, 71);
        var privateRow = ShoreItem(privateBox, 86);
        var childRow = ShoreItem(privateChild, 70);
        host.Database.Items[mug] = mugRow;
        host.Database.Items[privateBox] = privateRow;
        host.Database.Items[privateChild] = childRow;
        Assert(WorldServerHost.TrySetBeltPlacement(host.Database, privateRow, holder.PlayerId, 1, allowLooseLeader: true),
            "private container on belt");
        childRow.Placement = ItemPlacementKind.Container;
        childRow.ParentItemId = privateBox;
        mugRow.AccessMode = ItemAccessMode.Personal;
        mugRow.OwnerPlayerId = holder.PlayerId;

        ItemStateMsg Held(uint id, int prefab, uint revision, long sample, Vector3 position, int slot = -1) =>
            new ItemStateMsg { InstanceId = (int)id, PrefabIndex = prefab, Revision = revision, Tick = sample + 1,
                PoseTick = sample, HolderNetId = holderNet, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
                Pos = position, Rot = Quaternion.identity, Health = 80, Sold = true, Amount = 0.6f, InventorySlot = slot };
        void Send(uint sid, ItemStateMsg state, DeliveryMethod method)
        {
            var body = new NetDataWriter();
            state.Serialize(body);
            host.OnPacketReceived(sid, PeerExt.InteractiveChannel, method, MsgType.ItemState, new ArraySegment<byte>(body.CopyData()));
        }
        ModApiSmokeTransport.SentPacket[] HandPushes() => wire.Sent
            .Where(s => s.Msg is SpawnObjectMsg m && PublicHandSnapshot.IsSnapshot(m)).ToArray();

        Vector3 currentHand = shore + new Vector3(2f, 1.5f, 3f);
        const uint heldRevision = 4;
        const long currentSample = 1010;
        var current = Held(mug, 71, heldRevision, currentSample, currentHand);
        var older = Held(mug, 71, heldRevision, currentSample - 40, shore + new Vector3(3f, 1.5f, 4f));
        Send(leaderSid, current, DeliveryMethod.Unreliable);
        Send(leaderSid, older, DeliveryMethod.Unreliable);
        Assert(mugRow.Placement == ItemPlacementKind.PlayerHand && mugRow.LocalPos == shore,
            "server has hand custody but deliberately retains the last loose save pose");
        var joinCut = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(viewer.PlayerId, host.Database.ServerTick));
        Assert(!joinCut.Items.Any(i => i.ItemId == mug || i.ItemId == privateBox || i.ItemId == privateChild),
            "shared join cut contains neither other hands nor private belt trees");

        uint oldBubble = originalBubble.BubbleId, oldEpoch = originalBubble.BubbleEpoch;
        int previousWrites = (int)host.Database.LastOperationId;
        host.OnPeerDisconnected(viewerSid, "observer rejoin");
        const uint rejoinSid = 73;
        wire.Sent.Clear();
        uint rejoinNet = Join(rejoinSid, viewer, shore, waiting: () =>
        {
            Assert(!HandPushes().Any(p => p.SessionId == rejoinSid), "no live hand projection before catch-up acknowledgement");
        });
        var newBubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(rejoinNet));
        Assert(newBubble.BubbleId == oldBubble && newBubble.BubbleEpoch == oldEpoch &&
            newBubble.MemberNetIds.Contains(holderNet), "same bubble identity keeps its authority epoch on observer rejoin");
        var sends = HandPushes();
        Assert(sends.Length == 1 && sends[0].SessionId == rejoinSid &&
            sends[0].Method == DeliveryMethod.ReliableOrdered && sends[0].Channel == PeerExt.InteractiveChannel,
            "stationary holder's hand was sent exactly once and only to the rejoining observer");
        var spawned = (SpawnObjectMsg)sends[0].Msg;
        Assert(spawned.InstanceId == mug && spawned.HolderNetId == holderNet && spawned.Revision == heldRevision &&
            spawned.Tick == currentSample && spawned.Pos == currentHand && spawned.BoatIndex == ushort.MaxValue &&
            !spawned.IsBaselineItem && spawned.Requester == 0 && spawned.RequestId == 0,
            "projection uses the latest accepted live pose (not saved placement or a superseded sample), not an own request reply");
        Assert(wire.Sent.FindIndex(p => p.SessionId == rejoinSid && p.Msg is BubbleAssignMsg) <
               wire.Sent.FindIndex(p => ReferenceEquals(p.Msg, spawned)) &&
               wire.Sent.Any(p => p.SessionId == rejoinSid && p.Msg is ItemOwnershipMsg owns && owns.ItemId == mug && owns.Owner == holder.PlayerId) &&
               (int)host.Database.LastOperationId == previousWrites,
            "point-in-time hand projection follows assignment, names the owner and does not journal anything");
        var encoded = new NetDataWriter();
        spawned.Serialize(encoded);
        var reader = new NetDataReader(encoded.CopyData());
        Assert(Protocol.ReadBody(MsgType.SpawnObject, reader) is SpawnObjectMsg decoded &&
            reader.EndOfData && PublicHandSnapshot.IsSnapshot(decoded),
            "no new packet type, fields or negotiated message shape");

        wire.Sent.Clear();
        SendModWireMsg(host, distantSid, new PlayerStateMsg { NetId = distantNet, Frame = CoordFrame.World,
            Pos = shore + new Vector3(4, 0, 0), Rot = Quaternion.identity });
        host.StepClustering(host.ClockMs + 500L, forceRun: true);
        Assert(HandPushes().Count(p => p.SessionId == distantSid &&
            ((SpawnObjectMsg)p.Msg).InstanceId == mug) == 1, "newly in-scope observer receives a stationary hand after a bubble merge");

        var activeBubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(holderNet));
        leaderSid = activeBubble.LeaderNetId == holderNet ? holderSid :
            activeBubble.LeaderNetId == distantNet ? distantSid : rejoinSid;
        Assert(host.Sessions.TryGetBySessionId(leaderSid, out var leaderState) && leaderState.NetId == activeBubble.LeaderNetId,
            "valid sender for withdrawal invocation");

        wire.Sent.Clear();
        Send(leaderSid, Held(mug, 71, heldRevision + 1u, 1100, currentHand, slot: 2), DeliveryMethod.ReliableOrdered);
        Send(leaderSid, current, DeliveryMethod.Unreliable);
        Assert(mugRow.Placement == ItemPlacementKind.PlayerBelt &&
            !HandPushes().Any(), "committed belt storage rejects a late hand pose and doesn't publish it");
        // Preserve the last durable revision across a real reconnect while the mug is private.
        host.OnPeerDisconnected(rejoinSid, "rejoin with belt state");
        uint secondRejoinNet = Join(74, viewer, shore);
        Assert(!HandPushes().Any(p => p.SessionId == 74), "a new subscriber cannot see an item once the holder belts it");
        activeBubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(holderNet));
        leaderSid = activeBubble.LeaderNetId == holderNet ? holderSid :
            activeBubble.LeaderNetId == distantNet ? distantSid : 74;
        wire.Sent.Clear();
        Send(leaderSid, Held(mug, 71, heldRevision + 2u, 1200, currentHand), DeliveryMethod.ReliableOrdered);
        Assert(mugRow.Placement == ItemPlacementKind.PlayerHand &&
            HandPushes().Any(p => p.SessionId != holderSid && ((SpawnObjectMsg)p.Msg).InstanceId == mug),
            "belt withdrawal supplies an identity before any pose reaches an unaware peer");

        // A leader's peer snapshot stays an ordinary relay; it can't be mistaken for a server hand projection.
        wire.Sent.Clear();
        spawned.Revision = mugRow.ItemRevision;
        SendModWireMsg(host, leaderSid, spawned);
        Assert(!HandPushes().Any() && wire.Sent.Any(p => p.Msg is SpawnObjectMsg m && m.InstanceId == mug && !m.IsSnapshot),
            "the server reserves its projection marker, without dropping peer identity snapshots");

        host.OnPeerDisconnected(holderSid, "holder leaves");
        Assert(mugRow.Placement != ItemPlacementKind.PlayerHand && mugRow.HolderPlayerId == Guid.Empty,
            "the usual durable disconnect rollback remains authoritative");
        wire.Sent.Clear();
        uint newHolderNet = Join(75, holder, shore);
        Assert(newHolderNet != holderNet && !HandPushes().Any(),
            "a new session for the old profile inherits no hand sample");
        Assert(newHolderNet != secondRejoinNet, "observer identity remains separate");
        activeBubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(newHolderNet));
        leaderSid = activeBubble.LeaderNetId == newHolderNet ? 75u :
            activeBubble.LeaderNetId == distantNet ? distantSid : 74u;
        Send(leaderSid, Held(mug, 71, mugRow.ItemRevision + 1u, 1300, currentHand), DeliveryMethod.Unreliable);
        Assert(mugRow.Placement != ItemPlacementKind.PlayerHand && !HandPushes().Any(),
            "even a higher revision from a retired holder cannot seed an item");
        holderNet = newHolderNet;
        Send(leaderSid, Held(mug, 71, mugRow.ItemRevision + 1u, 1301, currentHand), DeliveryMethod.ReliableOrdered);
        Assert(HandPushes().Any(p => ((SpawnObjectMsg)p.Msg).HolderNetId == newHolderNet),
            "fresh public hand pose is published under the authenticated new holder net ID");

        // Three subsequent items moved into real belt slots via the typed custody
        // path, without streaming a leader drop. Do not lose the original hand.
        for (int i = 0; i < 4; i++)
        {
            uint other = host.Database.AllocateItemId();
            var otherRow = host.Database.Items[other] = ShoreItem(other, 70);
            Send(leaderSid, Held(other, 70, 2, 1350 + i, currentHand), DeliveryMethod.ReliableOrdered);
            if (i < 3)
                Assert(WorldServerHost.TrySetBeltPlacement(host.Database, otherRow, holder.PlayerId, i + 2, allowLooseLeader: false),
                    "typed storage accepted the other item without a held-state relay");
        }
        mugRow.MissionIndex = 2;
        LegacyMissionCargoFence.Record(host.Database, new[] { mug });
        wire.Sent.Clear();
        Join(77, IdentityCrypto.GenerateIdentity(), shore);
        var retained = HandPushes().Where(p => p.SessionId == 77).Select(p => (SpawnObjectMsg)p.Msg).ToArray();
        Assert(retained.Length == 2 && retained.Count(p => p.InstanceId == mug && p.MissionIndex ==
            LegacyMissionCargoFence.DetachedProjection) == 1 && mugRow.MissionIndex == 2,
            "live oldest hand survives belt churn; no private item or old cargo slot is projected");
        Assert(wire.Sent.Any(p => p.SessionId == 77 && p.Msg is ItemOwnershipMsg o && o.ItemId == mug &&
            o.MissionIndex == LegacyMissionCargoFence.DetachedProjection), "the hand snapshot and ownership agree on the retired mission");

        for (int i = 0; i < 6; i++)
        {
            uint id = host.Database.AllocateItemId();
            host.Database.Items[id] = ShoreItem(id, 71);
            Send(leaderSid, Held(id, 71, 2, 1400 + i, currentHand), DeliveryMethod.Unreliable);
        }
        wire.Sent.Clear();
        Join(76, IdentityCrypto.GenerateIdentity(), shore);
        Assert(HandPushes().Count(p => p.SessionId == 76 && ((SpawnObjectMsg)p.Msg).HolderNetId == holderNet) == 4,
            "even excess accepted game-state rows cannot grow the live hand bootstrap beyond the per-holder cap");
    }

    private static void TestSplitPublicHands(string tempRoot)
    {
        var config = new ServerConfig { WorldId = "split-public-hand", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, config.WorldId), wire, config);
        Vector3 shore = host.Database.DefaultSpawnPos;
        var peers = Enumerable.Range(80, 5).Select(id =>
        {
            var key = IdentityCrypto.GenerateIdentity();
            uint net = AuthenticateModClient(host, wire, (uint)id, key, "Split " + id, null, out bool rejected);
            Assert(!rejected, "split participant admitted");
            SendModWireMsg(host, (uint)id, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                Pos = shore, Rot = Quaternion.identity });
            return (Sid: (uint)id, Net: net);
        }).ToArray();
        long now = host.ClockMs + 500;
        host.StepClustering(now, forceRun: true);
        var old = host.Clusterer.CurrentBubbles.Values.Single(b => peers.All(p => b.MemberNetIds.Contains(p.Net)));
        var producer = peers.Single(p => p.Net == old.LeaderNetId);
        var pair = peers.Where(p => p.Net != producer.Net).Take(2).ToArray();
        Vector3 destination = shore + new Vector3(15000, 0, 0);
        foreach (var p in pair)
            SendModWireMsg(host, p.Sid, new PlayerStateMsg { NetId = p.Net, Frame = CoordFrame.World,
                Pos = destination, Rot = Quaternion.identity });

        var hands = pair.ToDictionary(p => p.Net, p =>
        {
            uint id = host.Database.AllocateItemId();
            var row = host.Database.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 71, ItemRevision = 1,
                Placement = ItemPlacementKind.WorldShore, LocalPos = shore, LocalRot = Quaternion.identity };
            SendModWireMsg(host, producer.Sid, new ItemStateMsg { InstanceId = (int)id, PrefabIndex = 71,
                Revision = 2, Tick = 123, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, HolderNetId = p.Net,
                Pos = destination + new Vector3(0, 1, 0), Rot = Quaternion.identity, Sold = true });
            Assert(row.Placement == ItemPlacementKind.PlayerHand, "held position accepted before the split");
            return id;
        });

        wire.Sent.Clear();
        host.StepClustering(now + 1000, forceRun: true);
        host.StepClustering(now + 1000 + BubbleClusterer.SplitHoldMs + 1, forceRun: true);
        var secondary = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(pair[0].Net));
        Assert(secondary.BubbleId != old.BubbleId && secondary.MemberNetIds.Count == 2 &&
            pair.All(p => secondary.MemberNetIds.Contains(p.Net)), "two former members occupy a newly allocated bubble");
        var promoted = pair.Single(p => p.Net == secondary.LeaderNetId);
        var other = pair.Single(p => p.Net != promoted.Net);
        int assignment = wire.Sent.FindIndex(p => p.SessionId == promoted.Sid && p.Msg is BubbleAssignMsg a &&
            a.BubbleId == secondary.BubbleId && a.LeaderNetId == promoted.Net &&
            p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered);
        int seed = wire.Sent.FindIndex(p => p.SessionId == promoted.Sid && p.Msg is SpawnObjectMsg s &&
            PublicHandSnapshot.IsSnapshot(s) && s.HolderNetId == other.Net && s.InstanceId == hands[other.Net] &&
            p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered);
        Assert(assignment >= 0 && seed > assignment &&
            wire.Sent.Count(p => p.Msg is SpawnObjectMsg s && PublicHandSnapshot.IsSnapshot(s)) == 1,
            "role assignment precedes the one stationary companion hand on the same ordered channel; no out-of-scope replay");

        // Move only the larger group. Neither the holder nor the previous leader
        // of the pair sends another item or player pose during this merge.
        wire.Sent.Clear();
        foreach (var p in peers.Where(p => !pair.Contains(p)))
            SendModWireMsg(host, p.Sid, new PlayerStateMsg { NetId = p.Net, Frame = CoordFrame.World,
                Pos = destination, Rot = Quaternion.identity });
        long mergeTime = now + 2000 + BubbleClusterer.SplitHoldMs;
        host.StepClustering(mergeTime, forceRun: true);
        var merged = host.Clusterer.CurrentBubbles.Values.Single(b => peers.All(p => b.MemberNetIds.Contains(p.Net)));
        Assert(merged.LeaderNetId != promoted.Net, "the previous leader of the pair is now a member");
        int demotion = wire.Sent.FindIndex(p => p.SessionId == promoted.Sid && p.Msg is BubbleAssignMsg a &&
            a.BubbleId == merged.BubbleId && a.LeaderNetId == merged.LeaderNetId &&
            p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered);
        var reseeds = wire.Sent.Where(p => p.SessionId == promoted.Sid && p.Msg is SpawnObjectMsg s &&
            PublicHandSnapshot.IsSnapshot(s)).ToList();
        Assert(reseeds.Count == 1 && reseeds[0].Msg is SpawnObjectMsg held &&
            held.HolderNetId == other.Net && held.InstanceId == hands[other.Net] && held.Revision == 2 &&
            held.Tick == 123 && held.Pos == destination + new Vector3(0, 1, 0) &&
            reseeds[0].Channel == PeerExt.InteractiveChannel && reseeds[0].Method == DeliveryMethod.ReliableOrdered &&
            demotion >= 0 && wire.Sent.IndexOf(reseeds[0]) > demotion,
            "demotion clears the source; the same companion's stationary hand is reseeded after assignment");
        var projection = (SpawnObjectMsg)reseeds[0].Msg;
        var seen = new ItemStateMsg { InstanceId = projection.InstanceId, PrefabIndex = projection.PrefabIndex,
            HolderNetId = projection.HolderNetId, Revision = projection.Revision, Tick = projection.Tick,
            Frame = projection.Frame, BoatIndex = projection.BoatIndex, Pos = projection.Pos, Sold = true };
        var newer = new ItemStateMsg { InstanceId = seen.InstanceId, PrefabIndex = seen.PrefabIndex, HolderNetId = other.Net,
            Revision = 2, Tick = 124, Frame = seen.Frame, BoatIndex = seen.BoatIndex,
            Pos = destination + new Vector3(1, 1, 0), Sold = true };
        Assert(ReferenceEquals(PublicHandSnapshot.CommittedObserverPose(seen, null, other.Net, -1, 2, 123), seen) &&
            ReferenceEquals(PublicHandSnapshot.CommittedObserverPose(seen, newer, other.Net, -1, 2, 124), newer),
            "an exact stationary duplicate can rebuild an empty visual; an accepted later pose is not rewound");
        Assert(PublicHandSnapshot.CommittedObserverPose(seen, null, other.Net, -1, 2, 124) == null &&
            PublicHandSnapshot.CommittedObserverPose(seen, newer, other.Net, 0, 2, 124) == null &&
            PublicHandSnapshot.CommittedObserverPose(seen, newer, 0, -1, 2, 124) == null &&
            PublicHandSnapshot.CommittedObserverPose(seen, newer, other.Net, -1, 3, 124) == null,
            "a stale replay cannot resurrect a missing later sample, belted, released or superseded item");
        Assert(!wire.Sent.Any(p => p.SessionId == other.Sid && p.Msg is SpawnObjectMsg s &&
            PublicHandSnapshot.IsSnapshot(s)), "an unchanged member of the pair keeps its playback without a duplicate");
        wire.Sent.Clear();
        host.StepClustering(mergeTime + 250, forceRun: true);
        Assert(!wire.Sent.Any(p => p.Msg is SpawnObjectMsg s && PublicHandSnapshot.IsSnapshot(s)),
            "no stationary hand traffic on the next unchanged clustering step");
    }

    private static void TestScopedPublicHandAfterGrant(string tempRoot)
    {
        var config = new ServerConfig { WorldId = "scoped-public-hands", Port = 0, RequireScopedAuthorityV1 = true };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, config.WorldId), wire, config);
        Vector3 shore = host.Database.DefaultSpawnPos;
        const uint holderSid = 85, viewerSid = 86;
        var holderKey = ScopedBegin(host, config, wire, holderSid, shore);
        ScopedSceneReady(host, holderKey);
        ScopedSend(host, holderSid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, holderKey)));
        Assert(host.Sessions.TryGetBySessionId(holderSid, out var holder) && holder.Stage == PeerJoinStage.Playing,
            "scoped producer admitted");
        uint item = host.Database.AllocateItemId();
        host.Database.Items[item] = new ItemRecord { ItemId = item, PrefabIndex = 71, ItemRevision = 1,
            Placement = ItemPlacementKind.WorldShore, LocalPos = shore, LocalRot = Quaternion.identity };
        Vector3 hand = shore + new Vector3(0, 2, 1);
        ScopedSend(host, holderSid, new ItemStateMsg { InstanceId = (int)item, PrefabIndex = 71, Revision = 2,
            Tick = 123, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, HolderNetId = holder.NetId,
            Sold = true, Amount = 1, Health = 90, Pos = hand, Rot = Quaternion.identity });
        Assert(host.Database.Items[item].Placement == ItemPlacementKind.PlayerHand, "scoped ingress accepted the hand");

        var viewerKey = ScopedBegin(host, config, wire, viewerSid, shore);
        ScopedSceneReady(host, viewerKey);
        int Seed() => wire.Sent.FindIndex(p => p.SessionId == viewerSid &&
            p.Msg is SpawnObjectMsg s && s.InstanceId == item && s.Pos == hand && PublicHandSnapshot.IsSnapshot(s));
        Assert(Seed() < 0, "protected join cut doesn't contain a live hand projection");
        var fence = ScopedFence(wire, viewerKey);
        ScopedSend(host, viewerSid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
        int live = wire.Sent.FindIndex(p => p.SessionId == viewerSid && p.Msg is BubbleControlEnvelopeMsg e &&
            e.SubType == (ushort)ScopedAuthorityOp.LiveGranted);
        Assert(live >= 0 && Seed() > live && wire.Sent[Seed()].Channel == PeerExt.InteractiveChannel,
            "current hand pose follows scoped live admission on the lifecycle channel");
        int count = wire.Sent.Count(p => p.SessionId == viewerSid && p.Msg is SpawnObjectMsg s && PublicHandSnapshot.IsSnapshot(s));
        ScopedSend(host, viewerSid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
        Assert(count == 1 &&
            wire.Sent.Count(p => p.SessionId == viewerSid && p.Msg is SpawnObjectMsg s && PublicHandSnapshot.IsSnapshot(s)) == count,
            "scoped grant retransmission doesn't repeat the hand baseline");
    }

    private static void TestPublicHandSplitMergeAndRoleSwap(string tempRoot)
    {
        var config = new ServerConfig { WorldId = "public-hand-split-role-swap", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, config.WorldId), wire, config);
        Vector3 shoreA = host.Database.DefaultSpawnPos;
        Vector3 shoreC = shoreA + new Vector3(15000f, 0f, 0f);
        var idA = IdentityCrypto.GenerateIdentity();
        var idB = IdentityCrypto.GenerateIdentity();
        var idC = IdentityCrypto.GenerateIdentity();

        uint JoinAt(uint sid, ClientIdentity id, Vector3 pos)
        {
            var profile = host.Database.GetOrCreatePlayer(id.PlayerId, "Swap " + sid, "npc:auto|hand");
            profile.SupportKind = SupportAnchorKind.Shore;
            profile.SupportPos = pos;
            profile.HasCompletedInitialSpawn = true;
            uint net = AuthenticateModClient(host, wire, sid, id, profile.Name, null, out bool rejected);
            Assert(!rejected && host.Sessions.TryGetByNetId(net, out var s) && s.Stage == PeerJoinStage.Playing,
                "participant admitted");
            return net;
        }

        const uint sidA = 90, sidB = 91, sidC = 92;
        uint netA = JoinAt(sidA, idA, shoreA);
        uint netB = JoinAt(sidB, idB, shoreA + new Vector3(2f, 0f, 0f));
        uint netC = JoinAt(sidC, idC, shoreC);

        long now = host.ClockMs + 500L;
        host.StepClustering(now, forceRun: true);
        var bubbleAB = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netA));
        var bubbleC = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netC));
        Assert(bubbleAB.MemberNetIds.Contains(netB) && !bubbleAB.MemberNetIds.Contains(netC) &&
            bubbleC.LeaderNetId == netC && bubbleC.MemberNetIds.Count == 1,
            "initial layout: A and B share bubble A while C leads bubble C");
        uint leaderAB = bubbleAB.LeaderNetId == netA ? sidA : sidB;

        uint scrollId = host.Database.AllocateItemId();
        var scrollRow = host.Database.Items[scrollId] = new ItemRecord
        {
            ItemId = scrollId, PrefabIndex = 88, ItemRevision = 1, Health = 100f, Amount = 1f,
            Placement = ItemPlacementKind.WorldShore,
            LocalPos = shoreA, LastConfirmedPos = shoreA,
            LocalRot = Quaternion.identity, LastConfirmedRot = Quaternion.identity,
            AccessMode = ItemAccessMode.Personal, OwnerPlayerId = idB.PlayerId,
        };

        void SendState(uint sid, ItemStateMsg state, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            var body = new NetDataWriter();
            state.Serialize(body);
            host.OnPacketReceived(sid, PeerExt.InteractiveChannel, method, MsgType.ItemState,
                new ArraySegment<byte>(body.CopyData()));
        }

        const uint heldRev = 4;
        Vector3 handAtA = shoreA + new Vector3(2f, 1.4f, 0f);
        Vector3 handAtC = shoreC + new Vector3(2f, 1.4f, 0f);
        var openDetails = new ItemDetails { HasScroll = true, ScrollOpen = true };
        SendState(leaderAB, new ItemStateMsg
        {
            InstanceId = (int)scrollId, PrefabIndex = 88, Revision = heldRev, Tick = 1010, PoseTick = 1010,
            HolderNetId = netB, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = handAtA, Rot = Quaternion.identity, Health = 100f, Sold = true, Amount = 1f,
            Details = openDetails,
        });
        Assert(scrollRow.Placement == ItemPlacementKind.PlayerHand && scrollRow.HolderPlayerId == idB.PlayerId &&
            scrollRow.ItemRevision == heldRev, "B holds open scroll in bubble A");

        // B departs bubble A (sailing out of range to midShore) with the open scroll, staying online.
        Vector3 midShore = shoreA + new Vector3(7500f, 0f, 0f);
        Vector3 handAtMid = midShore + new Vector3(0f, 1.4f, 0f);
        uint bSeq = 0;
        SendModWireMsg(host, sidB, new PlayerStateMsg
        {
            NetId = netB, PoseSequence = ++bSeq, Tick = 1020,
            Frame = CoordFrame.World, Pos = midShore, Rot = Quaternion.identity,
        });
        SendState(leaderAB, new ItemStateMsg
        {
            InstanceId = (int)scrollId, PrefabIndex = 88, Revision = heldRev, Tick = 1021, PoseTick = 1021,
            HolderNetId = netB, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = handAtMid, Rot = Quaternion.identity, Health = 100f, Sold = true, Amount = 1f,
            Details = openDetails,
        });

        wire.Sent.Clear();
        now += 1000L;
        host.StepClustering(now, forceRun: true);
        now += BubbleClusterer.SplitHoldMs + 10L;
        host.StepClustering(now, forceRun: true);

        var bubbleOnlyA = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netA));
        var bubbleSoloB = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netB));
        Assert(bubbleOnlyA.LeaderNetId == netA && bubbleOnlyA.MemberNetIds.Count == 1 &&
            bubbleSoloB.LeaderNetId == netB && bubbleSoloB.MemberNetIds.Count == 1 &&
            bubbleOnlyA.BubbleId != bubbleSoloB.BubbleId,
            "B departed bubble A into its own bubble while A remains sole leader of bubble A");

        // Old leader A sends a speculative free-release ItemState (higher revision) after B departed.
        wire.Sent.Clear();
        SendState(sidA, new ItemStateMsg
        {
            InstanceId = (int)scrollId, PrefabIndex = 88, Revision = heldRev + 1u, Tick = 1030, PoseTick = 1030,
            HolderNetId = 0u, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = handAtA, Rot = Quaternion.identity, Health = 100f, Sold = true, Amount = 1f,
        });
        Assert(scrollRow.Placement == ItemPlacementKind.PlayerHand && scrollRow.HolderPlayerId == idB.PlayerId &&
            scrollRow.ItemRevision == heldRev,
            "old leader A's post-departure free release is rejected and cannot drop B's custody or bump revision");

        // B arrives at C's bubble holding the open scroll.
        SendModWireMsg(host, sidB, new PlayerStateMsg
        {
            NetId = netB, PoseSequence = ++bSeq, Tick = 1035,
            Frame = CoordFrame.World, Pos = shoreC + new Vector3(2f, 0f, 0f), Rot = Quaternion.identity,
        });
        SendState(sidB, new ItemStateMsg
        {
            InstanceId = (int)scrollId, PrefabIndex = 88, Revision = heldRev, Tick = 1036, PoseTick = 1036,
            HolderNetId = netB, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = handAtC, Rot = Quaternion.identity, Health = 100f, Sold = true, Amount = 1f,
            Details = openDetails,
        });

        wire.Sent.Clear();
        now += 1000L;
        host.StepClustering(now, forceRun: true);
        var bubbleBC = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netB));
        Assert(bubbleBC.MemberNetIds.Contains(netC) && bubbleBC.MemberNetIds.Contains(netB) &&
            !bubbleBC.MemberNetIds.Contains(netA),
            "B merged with observer C while A remains separate");

        var pushedToC = wire.Sent
            .Where(p => p.SessionId == sidC && p.Msg is SpawnObjectMsg s && PublicHandSnapshot.IsSnapshot(s) && s.InstanceId == scrollId)
            .Select(p => (SpawnObjectMsg)p.Msg)
            .ToArray();
        Assert(pushedToC.Length == 1 && pushedToC[0].HolderNetId == netB && pushedToC[0].Revision == heldRev &&
            pushedToC[0].Details != null && pushedToC[0].Details.HasScroll && pushedToC[0].Details.ScrollOpen,
            "observer C receives B's open scroll hand projection with exact holder and revision");

        // Old leader A tries another stale release even after B merged with C.
        wire.Sent.Clear();
        SendState(sidA, new ItemStateMsg
        {
            InstanceId = (int)scrollId, PrefabIndex = 88, Revision = heldRev + 1u, Tick = 1038, PoseTick = 1038,
            HolderNetId = 0u, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = handAtA, Rot = Quaternion.identity, Health = 100f, Sold = true, Amount = 1f,
        });
        Assert(scrollRow.Placement == ItemPlacementKind.PlayerHand && scrollRow.HolderPlayerId == idB.PlayerId &&
            scrollRow.ItemRevision == heldRev &&
            !wire.Sent.Any(p => p.SessionId == sidC && p.Msg is ItemStateMsg st && st.InstanceId == scrollId),
            "old leader A's stale release cannot affect B+C");

        // Role swap: B departs C's bubble (via midShore) and returns to A's bubble.
        uint leaderBC = bubbleBC.LeaderNetId == netC ? sidC : sidB;
        SendModWireMsg(host, sidB, new PlayerStateMsg
        {
            NetId = netB, PoseSequence = ++bSeq, Tick = 1040,
            Frame = CoordFrame.World, Pos = midShore, Rot = Quaternion.identity,
        });
        SendState(leaderBC, new ItemStateMsg
        {
            InstanceId = (int)scrollId, PrefabIndex = 88, Revision = heldRev, Tick = 1041, PoseTick = 1041,
            HolderNetId = netB, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = handAtMid, Rot = Quaternion.identity, Health = 100f, Sold = true, Amount = 1f,
            Details = openDetails,
        });

        now += 1000L;
        host.StepClustering(now, forceRun: true);
        now += BubbleClusterer.SplitHoldMs + 10L;
        host.StepClustering(now, forceRun: true);

        var bubbleOnlyC = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netC));
        var bubbleSoloB2 = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netB));
        Assert(bubbleOnlyC.LeaderNetId == netC && bubbleOnlyC.MemberNetIds.Count == 1 &&
            bubbleSoloB2.LeaderNetId == netB && bubbleSoloB2.MemberNetIds.Count == 1,
            "role swap split: C is now sole leader of old bubble while B departed");

        // Old leader C sends a stale free release after B departed C's bubble.
        wire.Sent.Clear();
        SendState(sidC, new ItemStateMsg
        {
            InstanceId = (int)scrollId, PrefabIndex = 88, Revision = heldRev + 2u, Tick = 1050, PoseTick = 1050,
            HolderNetId = 0u, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = handAtC, Rot = Quaternion.identity, Health = 100f, Sold = true, Amount = 1f,
        });
        Assert(scrollRow.Placement == ItemPlacementKind.PlayerHand && scrollRow.HolderPlayerId == idB.PlayerId &&
            scrollRow.ItemRevision == heldRev,
            "old leader C's post-departure free release is also rejected after role swap");

        // B returns to A's bubble; A receives the intact open scroll PublicHandSnapshot.
        SendModWireMsg(host, sidB, new PlayerStateMsg
        {
            NetId = netB, PoseSequence = ++bSeq, Tick = 1055,
            Frame = CoordFrame.World, Pos = shoreA + new Vector3(2f, 0f, 0f), Rot = Quaternion.identity,
        });
        SendState(sidB, new ItemStateMsg
        {
            InstanceId = (int)scrollId, PrefabIndex = 88, Revision = heldRev, Tick = 1056, PoseTick = 1056,
            HolderNetId = netB, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = handAtA, Rot = Quaternion.identity, Health = 100f, Sold = true, Amount = 1f,
            Details = openDetails,
        });

        wire.Sent.Clear();
        now += 1000L;
        host.StepClustering(now, forceRun: true);

        var bubbleReturnAB = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netB));
        Assert(bubbleReturnAB.MemberNetIds.Contains(netA) && bubbleReturnAB.MemberNetIds.Contains(netB) &&
            !bubbleReturnAB.MemberNetIds.Contains(netC),
            "B returned to A's bubble while C remains separate");

        var pushedToA = wire.Sent
            .Where(p => p.SessionId == sidA && p.Msg is SpawnObjectMsg s && PublicHandSnapshot.IsSnapshot(s) && s.InstanceId == scrollId)
            .Select(p => (SpawnObjectMsg)p.Msg)
            .ToArray();
        Assert(pushedToA.Length == 1 && pushedToA[0].HolderNetId == netB && pushedToA[0].Revision == heldRev &&
            pushedToA[0].Details != null && pushedToA[0].Details.HasScroll && pushedToA[0].Details.ScrollOpen,
            "returning B's open scroll hand projection reaches A with intact custody, revision and scroll state");

        // Old leader C sends one more stale release after B rejoined A.
        wire.Sent.Clear();
        SendState(sidC, new ItemStateMsg
        {
            InstanceId = (int)scrollId, PrefabIndex = 88, Revision = heldRev + 3u, Tick = 1060, PoseTick = 1060,
            HolderNetId = 0u, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = handAtC, Rot = Quaternion.identity, Health = 100f, Sold = true, Amount = 1f,
        });
        Assert(scrollRow.Placement == ItemPlacementKind.PlayerHand && scrollRow.HolderPlayerId == idB.PlayerId &&
            scrollRow.ItemRevision == heldRev &&
            !wire.Sent.Any(p => p.SessionId == sidA && p.Msg is ItemStateMsg st && st.InstanceId == scrollId),
            "old leader C's stale release cannot affect returned B+A");
    }

    private static void TestPublicHandDisconnectReleaseAndBelt(string tempRoot)
    {
        var config = new ServerConfig { WorldId = "public-hand-disconnect-release", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, config.WorldId), wire, config);
        Vector3 shore = host.Database.DefaultSpawnPos;
        Vector3 confirmedShore = shore + new Vector3(5f, 0.2f, -3f);
        Vector3 carriedHand = shore + new Vector3(12f, 1.5f, 6f);
        var idA = IdentityCrypto.GenerateIdentity();
        var idB = IdentityCrypto.GenerateIdentity();

        uint JoinAt(uint sid, ClientIdentity id, Vector3 pos)
        {
            var profile = host.Database.GetOrCreatePlayer(id.PlayerId, "Disc " + sid, "npc:auto|hand");
            profile.SupportKind = SupportAnchorKind.Shore;
            profile.SupportPos = pos;
            profile.HasCompletedInitialSpawn = true;
            uint net = AuthenticateModClient(host, wire, sid, id, profile.Name, null, out bool rejected);
            Assert(!rejected && host.Sessions.TryGetByNetId(net, out var s) && s.Stage == PeerJoinStage.Playing,
                "disconnect test peer admitted");
            return net;
        }

        const uint sidA = 95, sidB = 96;
        uint netA = JoinAt(sidA, idA, shore);
        uint netB = JoinAt(sidB, idB, shore + new Vector3(1f, 0f, 0f));
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netA));
        Assert(bubble.MemberNetIds.Contains(netB), "A and B share a bubble");
        uint leaderSid = bubble.LeaderNetId == netA ? sidA : sidB;

        uint handItemId = host.Database.AllocateItemId();
        uint beltItemId = host.Database.AllocateItemId();
        var handRow = host.Database.Items[handItemId] = new ItemRecord
        {
            ItemId = handItemId, PrefabIndex = 71, ItemRevision = 1, Health = 90f, Amount = 0.8f,
            Placement = ItemPlacementKind.WorldShore,
            LocalPos = confirmedShore, LastConfirmedPos = confirmedShore,
            LocalRot = Quaternion.identity, LastConfirmedRot = Quaternion.identity,
            AccessMode = ItemAccessMode.Personal, OwnerPlayerId = idB.PlayerId,
        };
        var beltRow = host.Database.Items[beltItemId] = new ItemRecord
        {
            ItemId = beltItemId, PrefabIndex = 70, ItemRevision = 2, Health = 100f, Amount = 1f,
            Placement = ItemPlacementKind.WorldShore,
            LocalPos = confirmedShore, LastConfirmedPos = confirmedShore,
            LocalRot = Quaternion.identity, LastConfirmedRot = Quaternion.identity,
            AccessMode = ItemAccessMode.Personal, OwnerPlayerId = idB.PlayerId,
        };
        Assert(WorldServerHost.TrySetBeltPlacement(host.Database, beltRow, idB.PlayerId, 1, allowLooseLeader: true),
            "B stows belt item in slot 1");

        void SendState(uint sid, ItemStateMsg state)
        {
            var body = new NetDataWriter();
            state.Serialize(body);
            host.OnPacketReceived(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, MsgType.ItemState,
                new ArraySegment<byte>(body.CopyData()));
        }

        const uint revBeforeDisconnect = 3;
        SendState(leaderSid, new ItemStateMsg
        {
            InstanceId = (int)handItemId, PrefabIndex = 71, Revision = revBeforeDisconnect, Tick = 2000, PoseTick = 2000,
            HolderNetId = netB, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = carriedHand, Rot = Quaternion.identity, Health = 90f, Sold = true, Amount = 0.8f,
        });
        Assert(handRow.Placement == ItemPlacementKind.PlayerHand && handRow.HolderPlayerId == idB.PlayerId &&
            handRow.LastConfirmedPos == confirmedShore, "B holds hand item while LastConfirmedSupport stays at shore");

        // Real disconnect of B (works whether B was leader or member).
        wire.Sent.Clear();
        host.OnPeerDisconnected(sidB, "crash-disconnect");

        Assert(handRow.Placement == ItemPlacementKind.WorldShore && handRow.HolderPlayerId == Guid.Empty &&
            handRow.LocalPos == confirmedShore && handRow.ItemRevision == revBeforeDisconnect + 1u,
            "real disconnect restores held item to LastConfirmedSupport and bumps revision");
        Assert(beltRow.Placement == ItemPlacementKind.PlayerBelt && beltRow.HolderPlayerId == idB.PlayerId &&
            beltRow.SlotKey == 1 && host.Database.Players[idB.PlayerId].BeltItemIds[1] == beltItemId,
            "real disconnect preserves belt slot and ownership");

        int assignIdx = wire.Sent.FindIndex(p => p.SessionId == sidA && p.Msg is BubbleAssignMsg a &&
            !a.MemberNetIds.Contains(netB) && p.Channel == PeerExt.InteractiveChannel &&
            p.Method == DeliveryMethod.ReliableOrdered);
        int restoreIdx = wire.Sent.FindIndex(p => p.SessionId == sidA &&
            p.Msg is SpawnObjectMsg s && s.IsSnapshot && s.IsBaselineItem && s.InstanceId == handItemId &&
            p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered);
        Assert(assignIdx >= 0 && restoreIdx > assignIdx,
            "authoritative disconnect restore follows BubbleAssign on the same ordered Interactive channel");
        var restored = (SpawnObjectMsg)wire.Sent[restoreIdx].Msg;
        Assert(restored.HolderNetId == 0u && restored.Revision == revBeforeDisconnect + 1u &&
            restored.Frame == CoordFrame.World && restored.BoatIndex == 0 && restored.Pos == confirmedShore &&
            !PublicHandSnapshot.IsSnapshot(restored),
            "disconnect restore carries free LastConfirmedSupport pose and bumped revision, distinct from public hand projection");
        Assert(wire.Sent.Any(p => p.SessionId == sidA && p.Msg is ItemOwnershipMsg o &&
            o.ItemId == handItemId && o.Owner == idB.PlayerId),
            "disconnect restore pairs ownership alongside the restored item");
        Assert(!wire.Sent.Any(p => p.SessionId == sidA && p.Msg is SpawnObjectMsg s && s.InstanceId == beltItemId),
            "belt item is never released or broadcast to neighbors on disconnect");

        // B reconnects with a new NetId: belt remains intact, released hand item stays free until re-picked.
        const uint sidB2 = 97;
        wire.Sent.Clear();
        uint netB2 = JoinAt(sidB2, idB, shore + new Vector3(1f, 0f, 0f));
        Assert(netB2 != netB && handRow.Placement == ItemPlacementKind.WorldShore &&
            beltRow.Placement == ItemPlacementKind.PlayerBelt &&
            host.Database.Players[idB.PlayerId].BeltItemIds[1] == beltItemId,
            "reconnected B gets a fresh NetId with belt preserved and previously held item still free");

        // Now test failover disconnect when the disconnecting holder B WAS the bubble leader.
        host.OnPeerDisconnected(sidA, "hand leader seat to B");
        const uint sidA2 = 98;
        uint netA2 = JoinAt(sidA2, idA, shore);
        var bubbleBLeads = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netB2));
        Assert(bubbleBLeads.LeaderNetId == netB2 && bubbleBLeads.MemberNetIds.Contains(netA2),
            "B leads the bubble with A2 as member");
        uint revBeforeLeaderDisconnect = handRow.ItemRevision + 1u;
        SendState(sidB2, new ItemStateMsg
        {
            InstanceId = (int)handItemId, PrefabIndex = 71, Revision = revBeforeLeaderDisconnect, Tick = 2100, PoseTick = 2100,
            HolderNetId = netB2, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
            Pos = carriedHand, Rot = Quaternion.identity, Health = 90f, Sold = true, Amount = 0.8f,
        });
        Assert(handRow.Placement == ItemPlacementKind.PlayerHand && handRow.HolderPlayerId == idB.PlayerId,
            "leader B holds item before crashing");

        wire.Sent.Clear();
        host.OnPeerDisconnected(sidB2, "leader-crash");
        int promoteIdx = wire.Sent.FindIndex(p => p.SessionId == sidA2 && p.Msg is BubbleAssignMsg a &&
            a.LeaderNetId == netA2 && !a.MemberNetIds.Contains(netB2) &&
            p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered);
        int leaderRestoreIdx = wire.Sent.FindIndex(p => p.SessionId == sidA2 &&
            p.Msg is SpawnObjectMsg s && s.IsSnapshot && s.IsBaselineItem && s.InstanceId == handItemId &&
            p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered);
        Assert(promoteIdx >= 0 && leaderRestoreIdx > promoteIdx,
            "leader disconnect promotes surviving member A2 first and then delivers the authoritative hand restore");
        var promotedRestore = (SpawnObjectMsg)wire.Sent[leaderRestoreIdx].Msg;
        Assert(promotedRestore.HolderNetId == 0u && promotedRestore.Revision == revBeforeLeaderDisconnect + 1u &&
            promotedRestore.Pos == confirmedShore &&
            handRow.Placement == ItemPlacementKind.WorldShore && handRow.HolderPlayerId == Guid.Empty &&
            beltRow.Placement == ItemPlacementKind.PlayerBelt &&
            host.Database.Players[idB.PlayerId].BeltItemIds[1] == beltItemId,
            "failover disconnect restores leader B's hand to LastConfirmedSupport with bumped revision and preserves belt");
    }
}
