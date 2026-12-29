using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestPendingDeckAuthority(string tempRoot)
    {
        var config = new ServerConfig { WorldId = "pending-deck", UseRealStarterWorld = false, Port = 0, ShareMods = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, "pending-deck"), transport, config);
        var id1 = IdentityCrypto.GenerateIdentity();
        var id2 = IdentityCrypto.GenerateIdentity();
        var vessel = host.Database.AddStarterVessel(101, new Vector3(20, 0, 15));
        var independent = host.Database.AddStarterVessel(101, new Vector3(30, 0, 25));
        foreach (var id in new[] { id1, id2 })
        {
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor", "");
            player.SupportKind = SupportAnchorKind.Vessel;
            player.SupportVesselId = vessel.VesselId;
            player.SupportBoatIndex = vessel.BoatIndex;
        }

        uint a = AuthenticateModClient(host, transport, 91, id1, "First", Array.Empty<ModRegistrationRecord>(), out var rejected);
        Assert(!rejected && a != 0, "first client missing");
        uint b = AuthenticateModClient(host, transport, 92, id2, "Second", Array.Empty<ModRegistrationRecord>(), out rejected);
        Assert(!rejected && b != 0, "second client missing");

        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.SimulatedBoatIndices.Contains(vessel.BoatIndex));
        Assert(bubble.SimulatedBoatIndices.Contains(independent.BoatIndex) &&
            (bubble.LeaderNetId == a || bubble.LeaderNetId == b), "test must have an unrelated boat in the same bubble");
        uint leader = bubble.LeaderNetId, prior = leader == a ? b : a;
        uint leaderSession = leader == a ? 91u : 92u, priorSession = leader == a ? 92u : 91u;
        Guid leaderProfile = leader == a ? id1.PlayerId : id2.PlayerId;
        // Hold fixtures only at this injected deterministic transfer boundary.
        // Admission, ordinary frames, checkpoints, receipts and manifests go through the real dispatcher.
        var deck = new ItemRecord
        {
            ItemId = 1001, PrefabIndex = 5, Placement = ItemPlacementKind.VesselDeck, VesselId = vessel.VesselId,
            LocalPos = new Vector3(1, 0, 2), LocalRot = Quaternion.identity, ItemRevision = 1, Amount = 2,
        };
        var nested = new ItemRecord
        {
            ItemId = 1002, PrefabIndex = 5, Placement = ItemPlacementKind.Container, ParentItemId = deck.ItemId,
            LocalPos = Vector3.zero, LocalRot = Quaternion.identity, ItemRevision = 1, Amount = 2,
        };
        var outside = new ItemRecord
        {
            ItemId = 1003, PrefabIndex = 5, Placement = ItemPlacementKind.WorldShore,
            LocalPos = vessel.RealPos, LocalRot = Quaternion.identity, ItemRevision = 1, Amount = 2,
        };
        var held = new ItemRecord
        {
            ItemId = 1004, PrefabIndex = 5, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = leaderProfile,
            LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = vessel.VesselId,
            LocalPos = vessel.RealPos, LocalRot = Quaternion.identity, ItemRevision = 1, Amount = 2,
        };
        foreach (var ir in new[] { deck, nested, outside, held }) host.Database.Items[ir.ItemId] = ir;

        // WST7 has no support type for wall mounts. Model the passive gate's
        // omission, not a fictional Fixture parent or a saved attached flag.
        var wallPosition = new Vector3(1, 1.5f, 0.25f);
        var freePosition = new Vector3(2, 0.1f, 1);
        Guid hookOwner = prior == a ? id1.PlayerId : id2.PlayerId;
        ItemRecord Hook(uint id, Vector3 pos) => new ItemRecord
        {
            ItemId = id, PrefabIndex = 79, Placement = ItemPlacementKind.VesselDeck,
            VesselId = vessel.VesselId, LocalPos = pos, LocalRot = Quaternion.identity, ItemRevision = 1,
            LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = vessel.VesselId,
            LastConfirmedPos = pos, LastConfirmedRot = Quaternion.identity,
            AccessMode = ItemAccessMode.Personal, OwnerPlayerId = hookOwner,
        };
        var wall = Hook(1005, wallPosition);
        var free = Hook(1006, freePosition);
        var supported = Hook(1007, wallPosition + Vector3.one);
        host.Database.Items[supported.ItemId] = supported;
        host.Database.Items[wall.ItemId] = wall;
        host.Database.Items[free.ItemId] = free;

        var basePos = vessel.RealPos;
        var deckPos = deck.LocalPos;
        var movedPos = new Vector3(125, 25, 115);
        var transfer = host.Handovers.BeginHandover(vessel.BoatIndex, vessel.VesselId, bubble.BubbleId,
            bubble.BubbleEpoch, prior, leader, host.ClockMs);
        var commit = new VesselHandoverCommitMsg
        {
            BoatIndex = vessel.BoatIndex, NewEpoch = bubble.BubbleEpoch, HandoverId = transfer.HandoverId
        };
        SendModWireMsg(host, leaderSession, commit);
        Assert(host.Handovers.HasActiveHandover(vessel.BoatIndex), "early commit released the frozen deck");
        transport.Sent.Clear();

        ItemStateMsg State(ItemRecord item, ushort boat = 0, int crate = 0, uint holder = 0) => new ItemStateMsg
        {
            InstanceId = (int)item.ItemId, PrefabIndex = item.PrefabIndex, Sold = true, Amount = item.Amount,
            Revision = 2, Pos = movedPos, Rot = Quaternion.identity, CrateId = crate, HolderNetId = holder,
            Frame = boat == 0 ? CoordFrame.World : CoordFrame.Boat, BoatIndex = boat
        };
        // Same actor, current routing epoch: optimistic deck frames are normal
        // during reparent and apply on the committed route, not on this one.
        SendModWireMsg(host, leaderSession, State(deck));
        SendModWireMsg(host, leaderSession, State(nested));
        SendModWireMsg(host, leaderSession, State(outside, vessel.BoatIndex));
        SendModWireMsg(host, leaderSession, State(outside, crate: (int)deck.ItemId));
        SendModWireMsg(host, leaderSession, new FarBoatStateMsg
        {
            BoatIndex = vessel.BoatIndex, Generation = vessel.Generation, RealPos = movedPos, Rot = Quaternion.identity
        });
        var cp = new BubbleCheckpointMsg
        {
            BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch,
            Tick = Math.Max(vessel.LastCheckpointTick, host.Database.ServerTick) + 1,
            Vessels = new[] {
                new VesselCheckpointDto { BoatIndex = vessel.BoatIndex, VesselId = vessel.VesselId,
                    Generation = vessel.Generation, RealPos = movedPos, Rot = Quaternion.identity },
                new VesselCheckpointDto { BoatIndex = independent.BoatIndex, VesselId = independent.VesselId,
                    Generation = independent.Generation, RealPos = new Vector3(31, 0, 25), Rot = Quaternion.identity }
            },
            SettledItems = new[] { new SettledItemPoseDto { ItemId = deck.ItemId, ItemRevision = 2,
                VesselId = vessel.VesselId, LocalPos = movedPos, LocalRot = Quaternion.identity } }
        };
        SendModWireMsg(host, leaderSession, cp);
        Assert(vessel.RealPos == basePos && deck.LocalPos == deckPos && deck.ItemRevision == 1 &&
            deck.Placement == ItemPlacementKind.VesselDeck && nested.ParentItemId == deck.ItemId &&
            outside.Placement == ItemPlacementKind.WorldShore &&
            independent.RealPos == new Vector3(31, 0, 25) &&
            !transport.Sent.Any(s => s.Msg is FarBoatStateMsg || s.Msg is ItemStateMsg),
            "pending state wrote/relayed the frozen deck or stopped unrelated boat updates");

        SendModWireMsg(host, leaderSession, State(outside));
        SendModWireMsg(host, leaderSession, State(held, holder: leader));
        Assert(outside.LocalPos == movedPos && held.HolderPlayerId == leaderProfile && held.ItemRevision == 2,
            "the fence affected shore/held items not attached to the deck");

        var snapshot = new VesselHandoverSnapshotMsg
        {
            HandoverId = transfer.HandoverId, NewEpoch = transfer.NewEpoch, BoatIndex = transfer.BoatIndices[0],
            Generation = vessel.Generation, Tick = cp.Tick, RealPos = basePos + Vector3.one, Rot = Quaternion.identity,
            LiveItems = new[] { new DeckItemPoseDto { ItemId = deck.ItemId, PrefabIndex = deck.PrefabIndex,
                ItemRevision = 2, LocalPos = deckPos + Vector3.one, LocalRot = Quaternion.identity },
                new DeckItemPoseDto { ItemId = free.ItemId, PrefabIndex = free.PrefabIndex,
                    ItemRevision = 2, LocalPos = freePosition + Vector3.one, LocalRot = Quaternion.identity } }
        };
        transport.Sent.Clear();
        SendModWireMsg(host, priorSession, snapshot);
        var offer = transport.Sent.Single(s => s.SessionId == leaderSession && s.Msg is VesselHandoverSnapshotMsg);
        Assert(((VesselHandoverSnapshotMsg)offer.Msg).LiveItems.Select(i => i.ItemId)
                .OrderBy(id => id).SequenceEqual(new[] { deck.ItemId, free.ItemId }) &&
            host.BuildVesselManifestExternal(vessel).DeckItems.Single(x => x.ItemId == deck.ItemId).LocalPos == deckPos &&
            vessel.RealPos == basePos && deck.LocalPos == deckPos, "staged transfer leaked into canonical manifest");
        var retry = host.Handovers.PollTimeouts(host.ClockMs + 4000, 1500, host.Database).Single();
        Assert(retry.Value.HandoverId == transfer.HandoverId && retry.Key == leader,
            "timeout dropped the server transfer instead of retrying it");
        SendModWireMsg(host, leaderSession, commit);
        Assert(!host.Handovers.HasActiveHandover(vessel.BoatIndex) &&
            transport.Sent.Any(s => s.SessionId == leaderSession && s.Msg is VesselHandoverCommitMsg ack &&
                ack.HandoverId == transfer.HandoverId) &&
            vessel.RealPos == snapshot.RealPos && deck.LocalPos == deckPos + Vector3.one && deck.ItemRevision == 2,
            "commit did not atomically release and promote the staged pose, or did not echo to new leader");
        var newFree = freePosition + new Vector3(2, 0, 0);
        var newSupported = wallPosition + new Vector3(0, 0, 0.75f);
        Assert(free.LocalPos == freePosition + Vector3.one && wall.LocalPos == wallPosition,
            "sparse handover dropped a free hook or moved the omitted wall hook");
        SendModWireMsg(host, leaderSession, new BubbleCheckpointMsg
        {
            BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch, Tick = cp.Tick + 1,
            SettledItems = new[] { new SettledItemPoseDto { ItemId = free.ItemId, ItemRevision = 3,
                VesselId = vessel.VesselId, LocalPos = newFree, LocalRot = Quaternion.identity },
                new SettledItemPoseDto { ItemId = supported.ItemId, ItemRevision = 3,
                    VesselId = vessel.VesselId, LocalPos = newSupported, LocalRot = Quaternion.identity } }
        });
        var manifest = host.BuildVesselManifestExternal(vessel);
        var reload = new WorldDatabase();
        reload.LoadWorldState(host.Database.SerializeWorldState());
        foreach (var hook in new[] { wall, free, supported })
        {
            var restored = reload.Items[hook.ItemId];
            var expected = hook == wall ? wallPosition : hook == free ? newFree : newSupported;
            Assert(restored.LocalPos == expected && restored.LastConfirmedPos == expected &&
                restored.ItemRevision == (hook == wall ? 1u : 3u) &&
                restored.OwnerPlayerId == hookOwner && !restored.Nailed &&
                restored.ParentItemId == 0 && restored.Placement == ItemPlacementKind.VesselDeck &&
                manifest.DeckItems.Single(x => x.ItemId == hook.ItemId).LocalPos == expected,
                $"hook {hook.ItemId}: expected={expected}, local={restored.LocalPos}, last={restored.LastConfirmedPos}, " +
                $"revision={restored.ItemRevision}, owner={restored.OwnerPlayerId == hookOwner}, " +
                $"anchor={restored.Placement}/{restored.ParentItemId}, manifest={manifest.DeckItems.Single(x => x.ItemId == hook.ItemId).LocalPos}");
        }
        SendModWireMsg(host, leaderSession, State(deck));
        Assert(deck.Placement == ItemPlacementKind.WorldShore && deck.LocalPos == movedPos,
            "ordinary updates are still fenced after commit");

        var verification = host.Handovers.BeginHandover(vessel.BoatIndex, vessel.VesselId, bubble.BubbleId,
            bubble.BubbleEpoch, prior, leader, host.ClockMs);
        snapshot.HandoverId = verification.HandoverId;
        snapshot.LiveItems = Array.Empty<DeckItemPoseDto>();
        SendModWireMsg(host, priorSession, snapshot);
        // A superseding local canonical write invalidates a previously
        // offered pose. The stale confirmation must not grant authority.
        vessel.LastCheckpointTick = snapshot.Tick + 1;
        commit.HandoverId = verification.HandoverId;
        transport.Sent.Clear();
        SendModWireMsg(host, leaderSession, commit);
        Assert(host.Handovers.TryGetActive(vessel.BoatIndex, out var updated) &&
            updated.HandoverId != verification.HandoverId &&
            !transport.Sent.Any(s => s.Msg is VesselHandoverCommitMsg),
            "stale accepted pose released the deck without a new canonical offer");
        TestAttachedDeckFailover(host);
        TestHangingLampRestart(host);
        TestBeltWithdrawalUdp(tempRoot);
    }

    private static void TestHangingLampRestart(WorldServerHost host)
    {
        var vessel = host.Database.AddStarterVessel(50, new Vector3(20, 0, 7));
        ItemRecord Add(uint id, int prefab, float height)
        {
            var row = new ItemRecord
            {
                ItemId = id, PrefabIndex = prefab, ItemRevision = 4,
                Placement = ItemPlacementKind.VesselDeck, VesselId = vessel.VesselId,
                LocalPos = new Vector3(0.04f, height, -10.71f), LocalRot = Quaternion.identity,
                LastLoosePose = new ItemRecord.LoosePoseClock { SampleTick = 10, Revision = 4, Attached = true }
            };
            host.Database.Items.Add(id, row);
            return row;
        }
        var hook = Add(1440374376, 79, 4.48f);
        var lamp = Add(1243940405, 133, 4.352f);
        var transfer = new PendingHandover { BoatIndex = vessel.BoatIndex, HandoverId = 90, NewEpoch = 2 };
        Assert(HandoverCoordinator.SynthesizeFromDatabase(transfer, host.Database).LiveItems.Length == 0,
            "warm attached lamp entered the loose overlay");
        foreach (bool nailed in new[] { false, true })
        {
            hook.Nailed = nailed;
            var loaded = new WorldDatabase();
            loaded.LoadWorldState(host.Database.SerializeWorldState());
            var deck = host.BuildVesselManifestExternal(vessel).DeckItems.ToDictionary(row => row.ItemId);
            var overlay = HandoverCoordinator.SynthesizeFromDatabase(transfer, loaded).LiveItems;
            Assert(deck.Count == 2 && deck[hook.ItemId].Nailed == nailed &&
                overlay.Length == (nailed ? 1 : 2) && overlay.Any(p => p.ItemId == lamp.ItemId) &&
                overlay.All(p => p.RepeatsStationaryDeckRow(deck[p.ItemId])),
                "restarted Brig must keep both endpoints and repeat only non-nailed rows");
        }
    }

    private static void TestAttachedDeckFailover(WorldServerHost host)
    {
        // Reconnect after the original leader leaves: 24 deck rows, including
        // four mounted lamp hooks, a map and a knife. Another hook is loose.
        var vessel = host.Database.AddStarterVessel(101, new Vector3(12, 0, 7));
        const uint first = 8100;
        for (uint i = 0; i < 24; ++i)
        {
            var row = new ItemRecord
            {
                ItemId = first + i, PrefabIndex = i == 4 ? 116 : i == 5 ? 370 : i < 7 ? 79 : 5,
                Placement = ItemPlacementKind.VesselDeck, VesselId = vessel.VesselId,
                LocalPos = new Vector3(i, 1, 0), LocalRot = Quaternion.identity, ItemRevision = 27,
                LastLoosePose = new ItemRecord.LoosePoseClock
                {
                    SampleTick = 10, Revision = i == 6 ? 26u : 27u, Attached = i <= 6,
                }
            };
            host.Database.Items.Add(row.ItemId, row);
        }

        var transfers = new HandoverCoordinator();
        transfers.BeginHandover(vessel.BoatIndex, vessel.VesselId, 1, 4, 3, 2, 0);
        var failed = transfers.HandleLeaderDisconnected(3, 10, host.Database, null).Single().Value;
        var deck = host.BuildVesselManifestExternal(vessel).DeckItems.ToDictionary(row => row.ItemId);
        Assert(deck.Count == 24 && failed.LiveItems.Length == 18 &&
            failed.LiveItems.All(p => p.ItemId >= first + 6 && p.RepeatsStationaryDeckRow(deck[p.ItemId])) &&
            failed.LiveItems.Any(p => p.ItemId == first + 6),
            "fallback dropped a loose hook, reactivated current attachments or changed deck membership");

        // A restarted server has no runtime attachment hints. Its duplicate
        // overlays are safe only for matching, already reconciled static replicas.
        var loaded = new WorldDatabase();
        loaded.LoadWorldState(host.Database.SerializeWorldState());
        var fallback = HandoverCoordinator.SynthesizeFromDatabase(new PendingHandover
        {
            BoatIndex = vessel.BoatIndex, HandoverId = 89, NewEpoch = 9,
        }, loaded);
        var wire = new LiteNetLib.Utils.NetDataReader(Protocol.Write(fallback).CopyData());
        var replay = (VesselHandoverSnapshotMsg)Protocol.ReadBody((MsgType)wire.GetByte(), wire);
        Assert(wire.AvailableBytes == 0 && replay.LiveItems.Length == 24 &&
            replay.LiveItems.All(p => p.RepeatsStationaryDeckRow(deck[p.ItemId])),
            "reloaded deck did not produce the duplicate overlays seen by a new leader");
        var hook = replay.LiveItems.Single(p => p.ItemId == first);
        var expected = deck[first];
        Assert(!hook.RepeatsStationaryDeckRow(null) && !hook.RepeatsStationaryDeckRow(deck[first + 1]),
            "missing or different item passed as a static duplicate");
        hook.LinearVel = new Vector3(0, 0.001f, 0);
        Assert(!hook.RepeatsStationaryDeckRow(expected), "lost incoming velocity");
        hook.LinearVel = Vector3.zero;
        hook.AngularVel = Vector3.one;
        Assert(!hook.RepeatsStationaryDeckRow(expected), "lost incoming spin");
        hook.AngularVel = Vector3.zero;
        hook.LocalPos += Vector3.one;
        Assert(!hook.RepeatsStationaryDeckRow(expected), "lost incoming pose");
        hook.LocalPos = expected.LocalPos;
        ++hook.ItemRevision;
        Assert(!hook.RepeatsStationaryDeckRow(expected), "lost newer revision");
        hook.ItemRevision = expected.ItemRevision;
        ++hook.PrefabIndex;
        Assert(!hook.RepeatsStationaryDeckRow(expected), "wrong prefab passed as a static duplicate");
    }
}
