using System;
using System.IO;
using LiteNetLib;
using LiteNetLib.Utils;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestReleasedMissionDelivery(string root)
    {
        const uint leader = 91, next = 92, member = 93;
        const int prefab = 55, id = 598;
        var cfg = new ServerConfig { WorldId = "mission-release", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false, PinFirstClientMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        var center = WorldServerHost.GoldRockHandInCenter;
        host.Database.AddStarterVessel(10, center);
        var players = new[] { IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity(), IdentityCrypto.GenerateIdentity() };
        var nets = new uint[3];
        void Join(uint sid, int index, bool enabled = true, ModCapabilityEntry[] capabilities = null)
        {
            var key = players[index];
            var sailor = host.Database.GetOrCreatePlayer(key.PlayerId, "Sailor" + index, "");
            sailor.SupportKind = SupportAnchorKind.Shore;
            sailor.SupportPos = center;
            var flags = HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
                HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo;
            if (enabled) flags |= HelloExtClientFeatures.ReleasedMissionDelivery;
            nets[index] = AuthenticateModClient(host, tx, sid, key, sailor.Name, null, out bool rejected,
                capabilities: capabilities, gameVersion: index == 1 ? "1.0.3" : "1.0.4", coreFeatures: flags);
            var ack = tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Last(x => x.Mode != 0);
            Assert(!rejected && nets[index] != 0 &&
                ((ack.ServerFlags & (uint)HelloExtServerFlags.ReleasedMissionDelivery) != 0) == enabled,
                "release witness requires a matching hello extension");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = nets[index], Frame = CoordFrame.World,
                Pos = center, Rot = Quaternion.identity });
        }
        Join(leader, 0);
        Join(next, 1);
        Join(member, 2);
        host.Tick(host.ClockMs + 2000L);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == nets[0], "release fixture leader");
        var actor = host.Database.Players[players[2].PlayerId];
        var crew = host.Database.Crews[actor.CrewId];
        var mission = new MissionEntry { MissionIndex = 1, OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = prefab,
            GoodCount = 1, TotalPrice = 80, Distance = 2f, DueDay = host.Database.GameDay };
        crew.SavedMissions.Add(mission);
        var item = new ItemRecord { ItemId = id, PrefabIndex = prefab, MissionIndex = 1, AccessMode = ItemAccessMode.Crew,
            OwnerCrewId = crew.CrewId, LocalPos = center };
        host.Database.Items[id] = item;
        uint rev = 1, active = leader, holder = member;
        void Pose(bool held, uint request, float offset = 0, int cargoId = id)
        {
            var row = host.Database.Items[(uint)cargoId];
            SendModWireMsg(host, active, new ItemStateMsg { InstanceId = cargoId, PrefabIndex = prefab, Sold = true,
                Frame = CoordFrame.World, Pos = center + new Vector3(offset, 0, 0), Rot = Quaternion.identity,
                Revision = ++rev, HolderNetId = held ? nets[2] : 0, Requester = nets[2], RequestId = request });
            Assert(row.ItemRevision == rev && row.Placement == (held ? ItemPlacementKind.PlayerHand : ItemPlacementKind.WorldShore),
                "leader pose accepted by item ledger");
        }
        MissionDeliverMsg Release(uint request, bool submit = true, float offset = 0, bool reordered = false, int cargoId = id)
        {
            var row = host.Database.Items[(uint)cargoId];
            Pose(true, request - 1, cargoId: cargoId);
            if (submit)
                SendModWireMsg(host, holder, new ItemRequestMsg { Action = ItemAction.Drop, RequestId = request,
                    InstanceId = cargoId, PrefabIndex = prefab, Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Sold = true });
            if (reordered)
            {
                var motion = new ItemStateMsg { InstanceId = cargoId, PrefabIndex = prefab, Sold = true,
                    Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Tick = 200,
                    Revision = ++rev, Requester = nets[2], RequestId = request };
                var wire = new NetDataWriter();
                motion.Serialize(wire);
                host.OnPacketReceived(active, PeerExt.ChannelFor(motion.Type), DeliveryMethod.Unreliable,
                    motion.Type, new ArraySegment<byte>(wire.CopyData()));
                Assert(row.Placement == ItemPlacementKind.WorldShore && row.ItemRevision == rev,
                    "newer loose motion arrives first");
                motion.Tick = 100;
                motion.Pos = center + new Vector3(22, 0, 0);
                SendModWireMsg(host, active, motion);
                Assert((row.LocalPos - center).sqrMagnitude < 0.1f, "late reliable ACK cannot rewind the accepted loose pose");
            }
            else Pose(false, request, offset, cargoId);
            return new MissionDeliverMsg { InstanceId = cargoId, PrefabIndex = prefab, PortIndex = 0,
                RequestId = request, ReleaseActor = nets[2], ReleaseRevision = rev };
        }
        int cash = actor.Currencies[0];
        void MustNotSettle(uint sender, MissionDeliverMsg witness)
        {
            tx.Sent.Clear();
            SendModWireMsg(host, sender, witness);
            Assert(actor.Currencies[0] == cash && crew.SavedMissions.Single().Equals(mission) &&
                item.Placement != ItemPlacementKind.Tombstone &&
                !tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.MissionDeliver),
                "invalid or stale release witness cannot commit or fall back: " + witness.RequestId);
        }

        MustNotSettle(leader, Release(10, submit: false));
        MustNotSettle(leader, Release(12, offset: 21));
        var witness = Release(14);
        MustNotSettle(member, witness);
        witness.PortIndex = 9;
        MustNotSettle(leader, witness);
        witness.PortIndex = 0;
        Pose(true, 15);
        MustNotSettle(leader, witness);
        witness = Release(18);
        host.Tick(host.ClockMs + 8000L);
        MustNotSettle(leader, witness);
        witness = Release(20);
        host.OnPeerDisconnected(leader, "leader handoff");
        host.Tick(host.ClockMs + 10000L);
        active = next;
        Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == nets[1], "new release fixture leader");
        MustNotSettle(next, witness);
        witness = Release(22);
        host.OnPeerDisconnected(member, "member reconnect");
        holder = 94;
        Join(holder, 2, enabled: false);
        host.Tick(host.ClockMs + 12000L);
        MustNotSettle(next, witness);
        MustNotSettle(next, Release(24));
        host.OnPeerDisconnected(holder, "updated member");
        holder = 95;
        Join(holder, 2);
        host.Tick(host.ClockMs + 14000L);
        witness = Release(26);
        item.LifecycleRevision++;
        MustNotSettle(next, witness);
        witness = Release(28, reordered: true);
        tx.Sent.Clear();
        SendModWireMsg(host, next, witness);
        SendModWireMsg(host, next, witness);
        Assert(actor.Currencies[0] == cash + 80 && crew.SavedMissions.Count == 0 &&
            item.Placement == ItemPlacementKind.Tombstone &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionDeliverResultMsg m && m.Delivered && m.RequestId == 0) == 1 &&
            !tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.MissionDeliver),
            "fresh foreign crew drop after handoff: one atomic hand-in, actor notice, no native relay");

        ItemRecord NewCargo(int cargoId) => new ItemRecord
        {
            ItemId = (uint)cargoId, PrefabIndex = prefab, MissionIndex = mission.MissionIndex,
            AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId, LocalPos = center,
            Placement = ItemPlacementKind.WorldShore,
        };
        Guid Bind(MissionEntry entry, params int[] cargoIds)
        {
            var token = Guid.NewGuid();
            Assert(host.SessionsByIdInternal[holder].SupportsBoundMissionCargo &&
                host.Economy.AcceptFreight(actor, crew, entry, token, host.ClockMs), "fixture accepts a bound freight generation");
            foreach (int cargoId in cargoIds)
                Assert(host.Economy.RegisterFreight(actor, NewCargo(cargoId), token, host.ClockMs, out _),
                    "fixture registers an exact freight crate");
            return token;
        }

        // Both valid Drops reach the server before either native trigger witness.
        var multi = mission;
        multi.GoodCount = 2;
        multi.TotalPrice = 160;
        Bind(multi, 26001, 26002);
        var first = Release(30, cargoId: 26001);
        var second = Release(32, cargoId: 26002);
        cash = actor.Currencies[0];
        ulong before = host.Database.LastOperationId;
        tx.Sent.Clear();
        SendModWireMsg(host, active, first);
        Assert(crew.SavedMissions.Single().DeliveredGoods == 1 && host.Database.Items[26001].Placement == ItemPlacementKind.Tombstone,
            "the first released crate advances the same bound mission");
        SendModWireMsg(host, active, second);
        SendModWireMsg(host, active, first);
        SendModWireMsg(host, active, second);
        Assert(crew.SavedMissions.Count == 0 && actor.Currencies[0] == cash + 160 &&
            host.Database.Items[26002].Placement == ItemPlacementKind.Tombstone && host.Database.LastOperationId == before + 2 &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionDeliverResultMsg m && m.Delivered && m.RequestId == 0) == 2,
            "each stacked release settles exactly once after progress on the same bound freight");

        var old = Bind(mission, 26003);
        var cancelled = Release(34, cargoId: 26003);
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = mission.MissionIndex,
            Op = CrewMissionOp.AbandonSlot, FreightId = old, BaseMissions = new[] { mission } });
        Assert(crew.SavedMissions.Count == 0 && host.Database.Items[26003].TombstoneReason == "MissionAbandon",
            "abandon retires released cargo before its witness can settle");
        var replacement = Bind(mission, 26004);
        Assert(replacement != old, "identical journal terms have a different freight generation");
        cash = actor.Currencies[0];
        before = host.Database.LastOperationId;
        SendModWireMsg(host, active, cancelled);
        Assert(crew.SavedMissions.Single().Equals(mission) && actor.Currencies[0] == cash &&
            host.Database.LastOperationId == before && host.Database.Items[26004].Placement != ItemPlacementKind.Tombstone,
            "a stale release cannot settle the replacement in the same slot");
        SendModWireMsg(host, active, Release(36, cargoId: 26004));
        Assert(crew.SavedMissions.Count == 0 && actor.Currencies[0] == cash + 80, "fresh bound release still settles");

        // Imported/legacy freight has no identity to prove continuity across journal changes.
        crew.SavedMissions.Add(multi);
        host.Database.Items[26005] = NewCargo(26005);
        host.Database.Items[26006] = NewCargo(26006);
        var legacyFirst = Release(38, cargoId: 26005);
        var legacySecond = Release(40, cargoId: 26006);
        SendModWireMsg(host, active, legacyFirst);
        cash = actor.Currencies[0];
        before = host.Database.LastOperationId;
        tx.Sent.Clear();
        SendModWireMsg(host, active, legacySecond);
        SendModWireMsg(host, active, legacySecond);
        Assert(actor.Currencies[0] == cash && host.Database.LastOperationId == before &&
            crew.SavedMissions.Single().DeliveredGoods == 1 && host.Database.Items[26006].Placement != ItemPlacementKind.Tombstone &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionDeliverResultMsg m && !m.Delivered &&
                m.RequestId == 0 && m.Text.Contains("try again")) == 1,
            "changed legacy journal is conservative and tells the dropper once to retry");
        SendModWireMsg(host, active, Release(42, cargoId: 26006));
        Assert(crew.SavedMissions.Count == 0 && actor.Currencies[0] == cash + 80, "fresh legacy evidence can settle");

        crew.SavedMissions.Add(mission);
        host.Database.Items[26007] = NewCargo(26007);
        var replacedLegacy = Release(44, cargoId: 26007);
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = mission.MissionIndex,
            Op = CrewMissionOp.AbandonSlot, BaseMissions = new[] { mission } });
        Assert(crew.SavedMissions.Count == 0, "legacy journal actually abandoned");
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = mission.MissionIndex,
            Op = CrewMissionOp.AcceptOrUpdateSlot, Missions = new[] { mission } });
        Assert(crew.SavedMissions.Count == 0, "an old two-step cross-crew setup cannot save a phantom mission");
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId,
            Op = CrewMissionOp.SyncSnapshot, Missions = new[] { mission } });
        cash = actor.Currencies[0];
        before = host.Database.LastOperationId;
        SendModWireMsg(host, active, replacedLegacy);
        Assert(crew.SavedMissions.Single().Equals(mission) && actor.Currencies[0] == cash &&
            host.Database.LastOperationId == before && host.Database.Items[26007].Placement != ItemPlacementKind.Tombstone,
            "legacy journal disappearance invalidates a witness even if identical terms later reuse its slot");

        // A foreign simulator can report the native trigger before the last
        // motion sample without generating another OnTriggerEnter in Unity.
        void LatePose(int cargoId, uint request)
        {
            SendModWireMsg(host, active, new ItemStateMsg { InstanceId = cargoId, PrefabIndex = prefab, Sold = true,
                Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Tick = 300,
                Revision = rev, Requester = nets[2], RequestId = request });
            Assert((host.Database.Items[(uint)cargoId].LocalPos - center).sqrMagnitude < 0.1f, "late physical pose applied");
        }
        long sim = host.ClockMs + 16000L;
        host.Tick(sim);
        // Existing legacy cargo is unconfirmed after its old generation. Do not repair it.
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = mission.MissionIndex,
            Op = CrewMissionOp.AbandonSlot, BaseMissions = new[] { mission } });
        Bind(mission, 26009);
        var delayed = Release(50, offset: 22, cargoId: 26009);
        before = host.Database.LastOperationId;
        cash = actor.Currencies[0];
        tx.Sent.Clear();
        SendModWireMsg(host, active, delayed);
        SendModWireMsg(host, active, delayed);
        Assert(host.Database.LastOperationId == before, "the native trigger alone cannot consume a distant crate");
        LatePose(26009, 50);
        host.Tick(sim += 800L);
        Assert(actor.Currencies[0] == cash + 80 && host.Database.Items[26009].Placement == ItemPlacementKind.Tombstone &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionDeliverResultMsg m && m.Delivered && m.RequestId == 0) == 1,
            "a late foreign release pose credits the original actor once without another trigger");

        // On independent channels the trigger may also beat the physical hand->loose ACK.
        Bind(mission, 26010);
        Pose(true, 51, cargoId: 26010);
        SendModWireMsg(host, holder, new ItemRequestMsg { Action = ItemAction.Drop, RequestId = 52,
            InstanceId = 26010, PrefabIndex = prefab, Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Sold = true });
        var aheadOfDrop = new MissionDeliverMsg { InstanceId = 26010, PrefabIndex = prefab, PortIndex = 0,
            RequestId = 52, ReleaseActor = nets[2], ReleaseRevision = rev + 1 };
        tx.Sent.Clear();
        SendModWireMsg(host, active, aheadOfDrop);
        SendModWireMsg(host, active, aheadOfDrop);
        Assert(host.Database.Items[26010].Placement == ItemPlacementKind.PlayerHand, "wait for the actual loose transition");
        Pose(false, 52, cargoId: 26010);
        host.Tick(sim += 300L); // refresh the bubble object, but not its authority epoch
        host.Tick(sim += 500L);
        Assert(host.Database.Items[26010].Placement == ItemPlacementKind.Tombstone &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionDeliverResultMsg m && m.Delivered) == 1,
            "the early explicit witness is matched to exactly its later transition");

        // A leader of the same crew observes the trigger on its own journal.
        // Match that observation to the verified Drop, not to the leader's wallet.
        var leaderPlayer = host.Database.Players[players[1].PlayerId];
        long wall = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert(host.Economy.CreateOrRenameCrew(actor.PlayerId, "Released freight", false, wall, out string err), err);
        Assert(host.Economy.JoinCrew(leaderPlayer.PlayerId, actor.CrewId, wall, out err), err);
        var odd = mission;
        odd.TotalPrice = 81;
        Bind(odd, 26008);
        // A shared journal can still have a privately owned crate. The observer
        // does not acquire permission to settle it merely by simulating it.
        ItemAccessPolicyEngine.SetAccess(host.Database.Items[26008], ItemAccessMode.Personal, actor.PlayerId);
        Assert(!host.Economy.CanDeliverCargo(leaderPlayer, host.Database.Items[26008], prefab, 0), "the leader does not own this crate");
        Release(46, offset: 22, cargoId: 26008);
        int leaderCash = leaderPlayer.Currencies[0];
        cash = actor.Currencies[0];
        tx.Sent.Clear();
        var ownJournal = new MissionDeliverMsg { InstanceId = 26008, PrefabIndex = prefab, PortIndex = 0,
            PrepareOnly = true, RequestId = 0x80000083u };
        uint firstObserverRequest = ownJournal.RequestId;
        int ObserverReplies(uint request, bool delivered) => tx.Sent.Count(p => p.SessionId == active &&
            p.Msg is MissionDeliverResultMsg m && m.RequestId == request && m.Delivered == delivered);
        SendModWireMsg(host, active, ownJournal);
        SendModWireMsg(host, active, ownJournal);
        Assert(host.Database.Items[26008].Placement == ItemPlacementKind.WorldShore &&
            !tx.Sent.Any(p => p.Msg is MissionDeliverResultMsg), "a same crew release reserves its actor while waiting for the pose");
        uint secondObserverRequest = ++ownJournal.RequestId;
        SendModWireMsg(host, active, ownJournal);
        SendModWireMsg(host, active, ownJournal);
        Assert(ObserverReplies(secondObserverRequest, false) == 1 && ObserverReplies(firstObserverRequest, false) == 0,
            "a distinct PortDude entry gets one refusal and does not complete the first request");
        LatePose(26008, 46);
        before = host.Database.LastOperationId;
        host.Tick(sim += 800L);
        WalJournal.ScanReadOnly(Path.Combine(root, cfg.WorldId), before, out var paid);
        Assert(paid.Count(r => r.PlayerId == actor.PlayerId && r.OpKind == (ushort)WalOpKind.CrewMutation) == 1 &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionDeliverResultMsg m && m.Delivered && m.RequestId == 0) == 1 &&
            ObserverReplies(firstObserverRequest, true) == 1 && ObserverReplies(secondObserverRequest, true) == 0,
            "deferred result fences the original leader receipt separately from the durable submitter");
        Assert(host.Database.Items[26008].Placement == ItemPlacementKind.Tombstone && crew.SavedMissions.Count == 0 &&
            actor.Currencies[0] == cash + 41 && leaderPlayer.Currencies[0] == leaderCash + 40 &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionRewardMsg m && m.IsPreparedActorLog) == 1 &&
            !tx.Sent.Any(p => p.SessionId == active && p.Msg is MissionRewardMsg m && m.IsPreparedActorLog),
            "same crew shakeout: the remainder and actor history belong to the crew member who actually released the crate");

        // A reliable repeat must not fall through to ordinary mission handling
        // after the successful hand-in has retired the physical cargo.
        ownJournal.RequestId = firstObserverRequest;
        SendModWireMsg(host, active, ownJournal);
        ownJournal.RequestId = secondObserverRequest;
        SendModWireMsg(host, active, ownJournal);
        uint lateObserverRequest = ++ownJournal.RequestId;
        SendModWireMsg(host, active, ownJournal);
        SendModWireMsg(host, active, ownJournal);
        Assert(ObserverReplies(firstObserverRequest, true) == 1 && ObserverReplies(firstObserverRequest, false) == 0 &&
            ObserverReplies(secondObserverRequest, false) == 1 && ObserverReplies(lateObserverRequest, false) == 1 &&
            ObserverReplies(lateObserverRequest, true) == 0 && host.Database.LastOperationId == before + 1,
            "a consumed release sends no second result for known IDs and no second reward for a new ID");

        Bind(odd, 26012);
        Release(62, offset: 22, cargoId: 26012);
        ownJournal.InstanceId = 26012;
        uint oldRequest = ++ownJournal.RequestId;
        tx.Sent.Clear();
        SendModWireMsg(host, active, ownJournal);
        Release(64, cargoId: 26012);
        ownJournal.RequestId++;
        before = host.Database.LastOperationId;
        SendModWireMsg(host, active, ownJournal);
        host.Tick(sim += 800L);
        Assert(host.Database.LastOperationId == before + 1 && crew.SavedMissions.Count == 0 &&
            tx.Sent.Count(p => p.SessionId == active && p.Msg is MissionDeliverResultMsg m && !m.Delivered && m.RequestId == oldRequest) == 1 &&
            tx.Sent.Count(p => p.SessionId == active && p.Msg is MissionDeliverResultMsg m && m.Delivered && m.RequestId == ownJournal.RequestId) == 1,
            "a newly witnessed release of the same crate supersedes its stale pose wait without losing the new trigger");

        var interrupted = Bind(odd, 26013);
        Release(66, offset: 22, cargoId: 26013);
        ownJournal.InstanceId = 26013;
        ownJournal.RequestId++;
        before = host.Database.LastOperationId;
        cash = actor.Currencies[0];
        leaderCash = leaderPlayer.Currencies[0];
        tx.Sent.Clear();
        SendModWireMsg(host, active, ownJournal);
        Assert(!tx.Sent.Any(p => p.Msg is MissionDeliverResultMsg) && host.Database.LastOperationId == before,
            "the observer is waiting for the released crate's pose");
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = odd.MissionIndex,
            Op = CrewMissionOp.AbandonSlot, FreightId = interrupted, BaseMissions = new[] { odd } });
        int AbandonResults(uint sid, uint requestId) => tx.Sent.Count(p => p.SessionId == sid &&
            p.Msg is MissionDeliverResultMsg m && !m.Delivered && m.RequestId == requestId && m.Text == "Mission abandoned.");
        Assert(AbandonResults(holder, 0) == 1 && AbandonResults(active, ownJournal.RequestId) == 1,
            "abandon immediately closes both the original drop and its leader's waiting PortDude request");
        host.Tick(sim += 800L);
        Assert(tx.Sent.Count(p => p.Msg is MissionDeliverResultMsg) == 2 &&
            host.Database.LastOperationId == before + 1 && crew.SavedMissions.Count == 0 &&
            host.Database.Items[26013].TombstoneReason == "MissionAbandon" &&
            actor.Currencies[0] == cash && leaderPlayer.Currencies[0] == leaderCash,
            "the retired deferred check cannot send duplicates or pay for abandoned freight");

        // PortDude can arrive before the first physical transition. If the member
        // drops again, retire the first observer's UI, not the new item/mission.
        Bind(odd, 26014);
        Pose(true, 69, cargoId: 26014);
        void DropEarly(uint request, int cargoId) => SendModWireMsg(host, holder, new ItemRequestMsg
        {
            Action = ItemAction.Drop, RequestId = request, InstanceId = cargoId, PrefabIndex = prefab,
            Frame = CoordFrame.World, Pos = center, Rot = Quaternion.identity, Sold = true,
        });
        DropEarly(70, 26014);
        ownJournal.InstanceId = 26014;
        uint earlyUi = ++ownJournal.RequestId;
        tx.Sent.Clear();
        SendModWireMsg(host, active, ownJournal);
        DropEarly(70, 26014); // same authenticated request is not a replacement
        SendModWireMsg(host, active, ownJournal);
        Assert(!tx.Sent.Any(p => p.Msg is MissionDeliverResultMsg), "duplicates keep the original early witness");
        uint earlyDuplicate = ++ownJournal.RequestId;
        SendModWireMsg(host, active, ownJournal);
        SendModWireMsg(host, active, ownJournal);
        Assert(ObserverReplies(earlyDuplicate, false) == 1 && ObserverReplies(earlyUi, false) == 0,
            "a second UI request while waiting for the hand ACK does not replace the first or generate duplicate results");
        Pose(false, 70, cargoId: 26014);
        Pose(true, 71, cargoId: 26014);
        DropEarly(72, 26014);
        before = host.Database.LastOperationId;
        cash = actor.Currencies[0];
        leaderCash = leaderPlayer.Currencies[0];
        host.Tick(sim += 800L);
        Assert(tx.Sent.Count(p => p.SessionId == active && p.Msg is MissionDeliverResultMsg m &&
            !m.Delivered && m.RequestId == earlyUi) == 1 &&
            tx.Sent.Count(p => p.SessionId == holder && p.Msg is MissionDeliverResultMsg m && !m.Delivered && m.RequestId == 0) == 1 &&
            actor.Currencies[0] == cash && leaderPlayer.Currencies[0] == leaderCash &&
            crew.SavedMissions.Single().Equals(odd) && host.Database.LastOperationId == before,
            "superseded early witness closes both original requests without paying or consuming the new drop");
        Pose(false, 72, cargoId: 26014);
        ownJournal.RequestId++;
        SendModWireMsg(host, active, ownJournal);
        host.Tick(sim += 800L);
        Assert(crew.SavedMissions.Count == 0 && host.Database.Items[26014].TombstoneReason == "MissionDeliver" &&
            actor.Currencies[0] == cash + 41 && leaderPlayer.Currencies[0] == leaderCash + 40 &&
            tx.Sent.Count(p => p.SessionId == active && p.Msg is MissionDeliverResultMsg m && m.RequestId == earlyUi) == 1 &&
            tx.Sent.Count(p => p.SessionId == active && p.Msg is MissionDeliverResultMsg m &&
            m.Delivered && m.RequestId == ownJournal.RequestId) == 1,
            "only new physical evidence can settle the replacement, with no second old UI result");

        // Abandon between the physical ACK and the scheduled PortDude retry.
        var cancelledEarly = Bind(odd, 26015);
        Pose(true, 73, cargoId: 26015);
        DropEarly(74, 26015);
        ownJournal.InstanceId = 26015;
        uint abandonedUi = ++ownJournal.RequestId;
        tx.Sent.Clear();
        SendModWireMsg(host, active, ownJournal);
        Pose(false, 74, cargoId: 26015);
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = odd.MissionIndex,
            Op = CrewMissionOp.AbandonSlot, FreightId = cancelledEarly, BaseMissions = new[] { odd } });
        Assert(AbandonResults(holder, 0) == 1 && AbandonResults(active, abandonedUi) == 1,
            "cancel after the hand ACK closes the early observer immediately");
        before = host.Database.LastOperationId;
        cash = actor.Currencies[0];
        host.Tick(sim += 800L);
        Assert(tx.Sent.Count(p => p.Msg is MissionDeliverResultMsg) == 2 && before == host.Database.LastOperationId &&
            actor.Currencies[0] == cash && host.Database.Items[26015].TombstoneReason == "MissionAbandon",
            "the old early timer cannot complete or pay an abandoned mission");

        Bind(odd, 26011);
        Release(54, offset: 22, cargoId: 26011);
        ownJournal.InstanceId = 26011;
        ownJournal.RequestId++;
        SendModWireMsg(host, active, ownJournal);
        before = host.Database.LastOperationId;
        Pose(true, 55, cargoId: 26011);
        host.Tick(sim += 800L);
        Assert(host.Database.LastOperationId == before && host.Database.Items[26011].Placement == ItemPlacementKind.PlayerHand &&
            tx.Sent.Any(p => p.SessionId == active && p.Msg is MissionDeliverResultMsg m && !m.Delivered && m.RequestId == ownJournal.RequestId),
            "pickup during the grace period cancels the settled release instead of paying a different item revision");

        // Two normal players can use different economic mods when the server does
        // not pin mods. The vanilla leader's callback is not the vanilla actor.
        int testIndex = 0;
        foreach (var mod in new[] {
            new ModCapabilityEntry { Guid = "com.nandbrew.missionrework", Version = "1.0.0", FeatureFlags = (ulong)ModFeatures.MissionRework },
            new ModCapabilityEntry { Guid = "DogEggz.EconomyOverhaul", Version = "1.2.4", FeatureFlags = (ulong)ModFeatures.EconomyOverhaul },
        })
        {
            host.OnPeerDisconnected(holder, "rejoin with a different supported gameplay configuration");
            holder = (uint)(96 + testIndex);
            Join(holder, 2, enabled: testIndex == 0, capabilities: new[] { mod });
            host.Tick(sim += 1300L);
            Assert((host.SessionsByIdInternal[holder].ModFeatures & (ModFeatures)mod.FeatureFlags) != 0,
                "the member's advertised economy is active");
            Release((uint)(56 + testIndex * 2), cargoId: 26011);
            before = host.Database.LastOperationId;
            cash = actor.Currencies[0]; leaderCash = leaderPlayer.Currencies[0];
            tx.Sent.Clear();
            ownJournal.RequestId++;
            SendModWireMsg(host, active, ownJournal);
            SendModWireMsg(host, active, ownJournal);
            Assert(host.Database.LastOperationId == before && actor.Currencies[0] == cash &&
                leaderPlayer.Currencies[0] == leaderCash && host.Database.Items[26011].Placement != ItemPlacementKind.Tombstone &&
                tx.Sent.Count(p => p.SessionId == active && p.Msg is MissionDeliverResultMsg m && !m.Delivered &&
                    m.RequestId == ownJournal.RequestId) == 1 &&
                !tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.MissionDeliver),
                "incompatible economy does not fall back to settlement in the simulator's name");
            testIndex++;
        }

        // Test a real reward broadcast using a transport that retains message
        // references. An older recipient must not clear a capable peer's projection.
        var observerId = IdentityCrypto.GenerateIdentity();
        const uint observerSid = 99;
        var observer = host.Database.GetOrCreatePlayer(observerId.PlayerId, "Observer", "");
        observer.SupportKind = SupportAnchorKind.Shore; observer.SupportPos = center;
        AuthenticateModClient(host, tx, observerSid, observerId, observer.Name, null, out bool observerRejected,
            gameVersion: "1.0.3");
        Assert(!observerRejected && host.Economy.JoinCrew(observer.PlayerId, actor.CrewId, wall, out err),
            "join an observer without the optional mission projection");
        var ordinary = multi;
        ordinary.MissionIndex = 2;
        crew.SavedMissions.Add(ordinary);
        var advanced = ordinary; advanced.DeliveredGoods++;
        tx.Sent.Clear();
        SendModWireMsg(host, holder, new CrewMissionRequestMsg { SourceCrewId = crew.CrewId, Slot = ordinary.MissionIndex,
            Op = CrewMissionOp.DeliverCargo, DeliveredIncrement = 1, BaseMissions = new[] { odd, ordinary },
            Missions = new[] { odd, advanced }, CurrencyRegion = 0, RepRegion = 0, RewardAmount = 80 });
        CrewMissionStateMsg Notice(uint sid) => tx.Sent.Where(p => p.SessionId == sid)
            .Select(p => p.Msg).OfType<CrewMissionStateMsg>().Single(m => m.HasRewardNotice);
        var capableNotice = Notice(active); var oldNotice = Notice(observerSid);
        Assert(!ReferenceEquals(capableNotice, oldNotice) && capableNotice.FreightIds[odd.MissionIndex] != Guid.Empty &&
            oldNotice.FreightIds == null && capableNotice.Revision == oldNotice.Revision && oldNotice.RewardAmount == 80,
            "buffered sends independently retain the recipient's negotiated projection and the same journal revision");
    }

    private static void TestReleasedMissionObserverRouteChanges(string root)
    {
        foreach (bool early in new[] { true, false })
        for (int scenario = 0; scenario < 3; scenario++)
        {
            const uint observerSid = 80, actorSid = 81, companionSid = 82;
            const int itemId = 599, prefab = 55;
            var cfg = new ServerConfig
            {
                WorldId = "release-observer-" + (early ? "early" : "pose") + "-" + scenario,
                Port = 0, UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams,
                ShareMods = false, PinFirstClientMods = false,
            };
            var tx = new ModApiSmokeTransport();
            using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
            Vector3 center = WorldServerHost.GoldRockHandInCenter;
            host.Database.AddStarterVessel(10, center);
            const HelloExtClientFeatures flags = HelloExtClientFeatures.MissionPortPolicy |
                HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
                HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo |
                HelloExtClientFeatures.ReleasedMissionDelivery;
            var observer = IdentityCrypto.GenerateIdentity();
            var releaser = IdentityCrypto.GenerateIdentity();
            var companion = IdentityCrypto.GenerateIdentity();
            uint Join(uint sid, ClientIdentity identity, string name)
            {
                var player = host.Database.GetOrCreatePlayer(identity.PlayerId, name, "");
                player.SupportKind = SupportAnchorKind.Shore;
                player.SupportPos = center;
                uint netId = AuthenticateModClient(host, tx, sid, identity, name, null,
                    out bool rejected, gameVersion: "1.0.3", coreFeatures: flags);
                Assert(!rejected && netId != 0, "observer route fixture joins");
                SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                    Pos = center, Rot = Quaternion.identity });
                return netId;
            }

            uint observerNet = Join(observerSid, observer, "Observer");
            uint actorNet = Join(actorSid, releaser, "Releaser");
            Join(companionSid, companion, "Companion");
            long sim = host.ClockMs + 2000L;
            host.Tick(sim);
            var group = host.Clusterer.CurrentBubbles.Values.Single();
            Assert(group.LeaderNetId == observerNet && group.MemberNetIds.Count == 3, "observer route fixture has three nearby sailors");
            uint initialEpoch = group.BubbleEpoch;
            uint initialSubscription = host.SessionsByIdInternal[observerSid].SubscriptionId;

            var actor = host.Database.Players[releaser.PlayerId];
            var simulator = host.Database.Players[observer.PlayerId];
            long wall = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(host.Economy.CreateOrRenameCrew(actor.PlayerId, "Observer receipts", false, wall, out string err), err);
            Assert(host.Economy.JoinCrew(simulator.PlayerId, actor.CrewId, wall, out err), err);
            var crew = host.Database.Crews[actor.CrewId];
            var mission = new MissionEntry { MissionIndex = 1, OriginPort = 9, DestinationPort = 0,
                GoodPrefabIndex = prefab, GoodCount = 1, TotalPrice = 80, Distance = 2f, DueDay = host.Database.GameDay };
            Guid freight = Guid.NewGuid();
            Assert(host.Economy.AcceptFreight(actor, crew, mission, freight, host.ClockMs), "fixture accepts freight");
            Assert(host.Economy.RegisterFreight(actor, new ItemRecord { ItemId = itemId, PrefabIndex = prefab,
                MissionIndex = mission.MissionIndex, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crew.CrewId,
                LocalPos = center, Placement = ItemPlacementKind.WorldShore }, freight, host.ClockMs, out _),
                "fixture registers an attributed crate");

            void Pose(bool held, float offset, long tick)
            {
                SendModWireMsg(host, observerSid, new ItemStateMsg
                {
                    InstanceId = itemId, PrefabIndex = prefab, Frame = CoordFrame.World, Sold = true,
                    Pos = center + new Vector3(offset, 0, 0), Rot = Quaternion.identity,
                    Tick = tick, Revision = held ? 2u : 3u, HolderNetId = held ? actorNet : 0u,
                    Requester = actorNet, RequestId = held ? 10u : 11u,
                });
            }

            Pose(true, 0, 100);
            SendModWireMsg(host, actorSid, new ItemRequestMsg { Action = ItemAction.Drop, RequestId = 11,
                InstanceId = itemId, PrefabIndex = prefab, Frame = CoordFrame.World, Pos = center,
                Rot = Quaternion.identity, Sold = true });
            if (!early) Pose(false, 22, 200);
            var witness = new MissionDeliverMsg { InstanceId = itemId, PrefabIndex = prefab, PortIndex = 0,
                PrepareOnly = true, RequestId = 0x8000008au };
            tx.Sent.Clear();
            SendModWireMsg(host, observerSid, witness);
            Assert(!tx.Sent.Any(p => p.Msg is MissionDeliverResultMsg), early
                ? "the observer waits for the hand ACK" : "the observer waits for the port pose");
            if (early) Pose(false, 0, 200);

            if (scenario == 0)
                host.OnPeerDisconnected(actorSid, "releaser left before validation ended");
            else if (scenario == 1)
            {
                // Unrelated member departure keeps the current route; a real route move invalidates the original topology.
                host.OnPeerDisconnected(companionSid, "crew companion left");
                if (!early) Pose(false, 0, 300);
                Assert(host.Clusterer.CurrentBubbles.Values.Single().BubbleEpoch == initialEpoch &&
                    host.SessionsByIdInternal[observerSid].Routing.IsBubbleLeader,
                    "unrelated member departure keeps the observer's authority epoch");
                ForceSameLeaderNewRoute(host, host.SessionsByIdInternal[observerSid]);
                Assert(host.Clusterer.CurrentBubbles.Values.Single().BubbleEpoch != initialEpoch &&
                    host.SessionsByIdInternal[observerSid].Routing.IsBubbleLeader &&
                    (host.Database.Items[itemId].LocalPos - center).sqrMagnitude < 0.1f,
                    "both players and a valid loose pose persist through a real route turnover");
            }
            else
            {
                // Transport session IDs can be reused after a normal reconnect.
                host.OnPeerDisconnected(observerSid, "observer reconnected");
                Join(observerSid, observer, "Observer");
                Assert(host.SessionsByIdInternal[observerSid].SubscriptionId != initialSubscription,
                    "a rejoined observer has a new subscription");
            }

            ulong before = host.Database.LastOperationId;
            int actorCash = actor.Currencies[0], observerCash = simulator.Currencies[0];
            host.Tick(sim += 800L);
            if (scenario != 2) SendModWireMsg(host, observerSid, witness);
            host.Tick(sim += 800L);
            var results = tx.Sent.Where(p => p.Msg is MissionDeliverResultMsg).ToList();
            Assert(results.Count == (scenario == 2 ? 0 : 1) &&
                results.All(p => p.SessionId == observerSid && p.Msg is MissionDeliverResultMsg m &&
                    m.RequestId == witness.RequestId && !m.Delivered && m.Text.Contains("interrupted")),
                "route loss closes only the original live observer's request, never a new subscription");
            Assert(host.Database.LastOperationId == before && crew.SavedMissions.Single().Equals(mission) &&
                host.Database.Items[itemId].Placement == ItemPlacementKind.WorldShore &&
                actor.Currencies[0] == actorCash && simulator.Currencies[0] == observerCash &&
                !tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg m && m.InnerMsgType == MsgType.MissionDeliver),
                "route-loss receipt does not authorize removal, reward, or a vanilla delivery fallback");
        }
    }
}
