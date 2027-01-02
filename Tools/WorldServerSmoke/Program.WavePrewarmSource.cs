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
    private static void TestSingleWavePrewarmSource(string temp)
    {
        var config = new ServerConfig { WorldId = "single-wave-source", Port = 0, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(temp, "single-wave-source"), tx, config);
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "cart port exists");
        var dock = new Vector3(port.X, 2f, port.Z);
        var origin = dock + new Vector3(1700f, 0f, 0f);
        VesselRecord home = host.Database.AddStarterVessel(10, origin);
        VesselRecord east = host.Database.AddStarterVessel(20, origin + new Vector3(8000f, 0f, 0f));
        VesselRecord west = host.Database.AddStarterVessel(30, origin + new Vector3(-8000f, 0f, 0f));

        uint Join(uint sid, VesselRecord vessel, string name)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var profile = host.Database.GetOrCreatePlayer(id.PlayerId, name, "");
            profile.SupportKind = SupportAnchorKind.Vessel;
            profile.SupportVesselId = vessel.VesselId;
            profile.SupportBoatIndex = vessel.BoatIndex;
            profile.SupportPos = Vector3.zero;
            uint netId = AuthenticateModClient(host, tx, sid, id, name, null, out bool rejected);
            Assert(!rejected, name + " admitted");
            SendModWireMsg(host, sid, new PlayerStateMsg { Frame = CoordFrame.Boat, BoatIndex = vessel.BoatIndex,
                Rot = Quaternion.identity });
            return netId;
        }

        long tick = 1000;
        host.Tick(tick);
        uint homeNetId = Join(80u, home, "Observer");
        uint eastNetId = Join(81u, east, "First source");
        uint westNetId = Join(82u, west, "Second source");
        host.Tick(tick += 500L);
        Assert(host.Clusterer.CurrentBubbles.Values.Any(b => b.LeaderNetId == homeNetId) &&
            host.Clusterer.CurrentBubbles.Values.Any(b => b.LeaderNetId == eastNetId) &&
            host.Clusterer.CurrentBubbles.Values.Any(b => b.LeaderNetId == westNetId), "three separate active bubbles");

        uint baseSeq = 0u;
        void Cycle(uint sid, float time, long? captured = null)
        {
            var s = host.Sessions.ById[sid];
            SendModWireMsg(host, sid, new EnvStateMsg { Tick = captured ?? host.CurrentLogicMsExternal(), HasCrest = true, CrestOceanTime = time,
                HostTimeScale = 1f, CrestWindWavesWeight = 0.6f, WindRot = Quaternion.identity, WavesRot = Quaternion.identity,
                CrestSourceBubble = s.Routing.BubbleId, CrestSourceEpoch = s.Routing.BubbleEpoch,
                CrestSourceLeader = s.NetId, CrestBaseId = 1u, CrestActiveMask = 7 });
        }

        void Phases(uint sid, float value)
        {
            var s = host.Sessions.ById[sid];
            SendModWireMsg(host, sid, new WavePhasesMsg
            {
                SourceBubble = s.Routing.BubbleId, SourceEpoch = s.Routing.BubbleEpoch, SourceLeader = s.NetId,
                BaseId = ++baseSeq, ServerTick = host.CurrentLogicMsExternal(), OceanTime = 50f, Rate = 1f,
                ActiveMask = 7, WavesInertia = 10f,
                Layouts = new uint[] { 10u, 11u, 12u }, Directions = new float[] { 0f, 0f, 0f }, Weights = new float[] { 0.5f, 0.5f, 0.5f },
                Sets = new[] { new[] { value }, new[] { 0.8f }, new[] { 0.9f } },
            });
        }

        void Waves(uint sid, float time)
        {
            Cycle(sid, time);
            Phases(sid, time / 100f);
        }

        void Move(uint sid, VesselRecord vessel, float x)
        {
            var msg = new FarBoatStateMsg { BoatIndex = vessel.BoatIndex, Generation = vessel.Generation,
                Tick = tick, RealPos = origin + new Vector3(x, 0f, 0f), Rot = Quaternion.identity };
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            host.OnPacketReceived(sid, PeerExt.ChannelFor(msg.Type), DeliveryMethod.Unreliable, msg.Type,
                new ArraySegment<byte>(writer.CopyData()));
            SendModWireMsg(host, sid, new PlayerStateMsg { Frame = CoordFrame.Boat, BoatIndex = vessel.BoatIndex,
                Rot = Quaternion.identity });
            host.Tick(tick += 500L);
        }

        BubblePrewarmMsg[] ToHome() => tx.Sent.Where(p => p.SessionId == 80u).Select(p => p.Msg).OfType<BubblePrewarmMsg>().ToArray();
        long firstTick = host.CurrentLogicMsExternal();
        Waves(81u, 32f);
        Cycle(81u, 20f, firstTick - 1L); // reordered behind the current frame
        Waves(82u, 64f);

        tx.Sent.Clear();
        Move(81u, east, 1700f);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == eastNetId && p.Cycle.CurrentTime == 32f &&
            p.PhasesWindAndInertia.Length > 0 && p.IncomingVessels.Any(v => v.BoatIndex == east.BoatIndex)), "first source chosen");

        tx.Sent.Clear();
        Move(82u, west, -1700f);
        var other = ToHome().Single(p => p.IncomingVessels.Any(v => v.BoatIndex == west.BoatIndex));
        Assert(other.TargetLeaderNetId == 0u && other.Cycle.CurrentTime < 0f && other.PhasesWindAndInertia.Length == 0 &&
            ToHome().All(p => p.TargetLeaderNetId != westNetId), "second active source preloads boats without replacing the wave target");

        // A new ordinary deck item appears after the initial prewarm. The
        // observer has no separate live relay or prior bootstrap for this ID.
        var westOwner = host.Sessions.ById[82u].PlayerId;
        var crate = new ItemRecord
        {
            ItemId = host.Database.AllocateItemId(), PrefabIndex = 29,
            Placement = ItemPlacementKind.VesselDeck, VesselId = west.VesselId,
            AccessMode = ItemAccessMode.Personal, OwnerPlayerId = westOwner,
            LocalPos = new Vector3(1f, 1f, 1f), LocalRot = Quaternion.identity,
            Health = 100f, Amount = 2f, IsSold = true, ItemRevision = 1u,
        };
        host.Database.Items.Add(crate.ItemId, crate);
        Assert(host.Sessions.ById[80u].CartProjectionItems?.Contains(crate.ItemId) != true,
            "new deck item not previously projected");

        tx.Sent.Clear();
        Move(81u, east, 8000f);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == westNetId && p.Cycle.CurrentTime == 64f &&
            p.PhasesWindAndInertia.Length > 0 && p.IncomingVessels.Any(v => v.BoatIndex == west.BoatIndex)),
            "once the first source leaves, an already preloaded second source is selected and sent again");
        Assert(ToHome().Any(p => p.IncomingVessels.Any(v => v.DeckItems.Any(d => d.ItemId == crate.ItemId))),
            "repeated manifest materially delivers the new deck item");
        Assert(!tx.Sent.Any(p => p.SessionId == 80u && p.Msg is ItemOwnershipMsg o && o.ItemId == crate.ItemId),
            "wave-only repeat still omits ownership side traffic");

        tx.Sent.Clear();
        SendModWireMsg(host, 82u, new ItemStateMsg
        {
            InstanceId = (int)crate.ItemId, PrefabIndex = crate.PrefabIndex, Revision = 2u,
            Frame = CoordFrame.World, Pos = dock, Rot = Quaternion.identity, CargoPort = 1,
            InventorySlot = -1, Sold = true, Amount = crate.Amount, Health = crate.Health
        });
        Assert(crate.CargoCarrierOwnerPlayerId == westOwner && WorldServerHost.CargoCarrierIndex(crate) == 1,
            "ordinary local cart deposit after the repeat manifest");
        Assert(tx.Sent.Any(p => p.SessionId == 80u && p.Msg is DespawnObjectMsg d && d.InstanceId == (int)crate.ItemId),
            "other bubble's newly prewarmed crate is revoked on deposit");
        Assert(!tx.Sent.Any(p => p.SessionId == 81u && p.Msg is DespawnObjectMsg d && d.InstanceId == (int)crate.ItemId),
            "unrelated bubble did not receive the new deck ID");

        tx.Sent.Clear();
        uint firstSpare = Join(83u, west, "West spare one");
        uint secondSpare = Join(84u, west, "West spare two");
        host.Tick(tick += 500L);
        uint WestLeader() => host.Clusterer.CurrentBubbles.Values.Single(b => b.SimulatedBoatIndices.Contains(west.BoatIndex)).LeaderNetId;
        Assert(WestLeader() == westNetId, "joining spare players retains the original wave producer");
        Assert(!ToHome().Any(),
            "membership-only changes keep the wave producer's epoch and do not reissue redundant prewarm views");

        uint ReplaceProducer(uint sessionId)
        {
            tx.Sent.Clear();
            host.OnPeerDisconnected(sessionId, "wave cache fixture");
            host.Tick(tick += 500L);
            uint replacement = WestLeader();
            var proposals = ToHome().Where(p => p.TargetLeaderNetId == replacement).ToArray();
            Assert((replacement == firstSpare || replacement == secondSpare) && proposals.Length > 0 &&
                proposals.All(p => p.Cycle.CurrentTime < 0f && p.PhasesWindAndInertia.Length == 0),
                "replacement source's prewarm must not carry any sample from the departed leader");
            return host.Sessions.ByNetId[replacement].SessionId;
        }

        uint phaseOnly = ReplaceProducer(82u);
        tx.Sent.Clear();
        Phases(phaseOnly, 0.23f);
        host.Tick(tick += 500L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() && p.Cycle.CurrentTime < 0f &&
            p.PhasesWindAndInertia.SequenceEqual(new[] { 0.23f, 0.8f, 0.9f })),
            "the first new leader can supply its phases before it has sent wind or a cycle");

        uint latest = ReplaceProducer(phaseOnly);
        tx.Sent.Clear();
        Cycle(latest, 96f);
        host.Tick(tick += 500L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() && p.Cycle.CurrentTime == 96f &&
            p.PhasesWindAndInertia.Length == 0), "the latest leader's cycle is not combined with the previous phase-only cache");

        tx.Sent.Clear();
        Phases(latest, 0.92f);
        host.Tick(tick += 500L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() && p.Cycle.CurrentTime == 96f &&
            p.PhasesWindAndInertia.SequenceEqual(new[] { 0.92f, 0.8f, 0.9f })),
            "prewarm resumes with both samples from the same current leader");

        // No membership change: expiry must be advertised once, and a fresh sample
        // must relight this existing receiver without waiting for another join.
        tx.Sent.Clear();
        host.Tick(tick += 7500L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() && p.Cycle.CurrentTime < 0f &&
            p.PhasesWindAndInertia.SequenceEqual(new[] { 0.92f, 0.8f, 0.9f })),
            "the legacy cycle expires independently of the slower phase stream");
        tx.Sent.Clear();
        host.Tick(tick += 500L);
        Assert(ToHome().Length == 0, "expired samples do not re-send vessel manifests on every sweep");
        tx.Sent.Clear();
        Cycle(latest, 112f);
        host.Tick(tick += 500L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() && p.Cycle.CurrentTime == 112f &&
            p.PhasesWindAndInertia.Length == 3), "fresh cycle reapplies to an existing prewarm view");
        tx.Sent.Clear();
        host.Tick(tick += 3100L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() && p.Cycle.CurrentTime == 112f &&
            p.PhasesWindAndInertia.Length == 0), "phase lifetime cannot be extended by a newer ocean time");
        tx.Sent.Clear();
        Phases(latest, 0.71f);
        host.Tick(tick += 500L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() &&
            p.PhasesWindAndInertia.SequenceEqual(new[] { 0.71f, 0.8f, 0.9f })), "phase stream also recovers");
        tx.Sent.Clear();
        var latestSess = host.Sessions.ById[latest];
        SendModWireMsg(host, latest, new WavePhasesMsg
        {
            SourceBubble = latestSess.Routing.BubbleId, SourceEpoch = latestSess.Routing.BubbleEpoch, SourceLeader = latestSess.NetId,
            BaseId = ++baseSeq, ServerTick = host.CurrentLogicMsExternal(), OceanTime = 112f, Rate = 1f, ActiveMask = 7, WavesInertia = 10f,
            Layouts = new uint[] { 10u, 11u, 12u }, Directions = new float[] { 0f, 0f, 0f }, Weights = new float[] { 0.5f, 0.5f, 0.5f },
            Sets = new[] { new float[WavePhasesMsg.MaxPhasesPerSet], new float[WavePhasesMsg.MaxPhasesPerSet], new float[WavePhasesMsg.MaxPhasesPerSet] },
        });
        host.Tick(tick += 500L);
        Assert(ToHome().Any(p => p.TargetLeaderNetId == WestLeader() && p.PhasesWindAndInertia.Length == 0),
            "an oversized legacy phase layout cannot masquerade as an exact truncated match");
    }
}
