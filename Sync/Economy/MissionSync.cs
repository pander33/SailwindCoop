using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Mirrors the host's five mission slots on each guest. Guests forward accept, abandon and delivery
    /// requests to the host, which updates the journal and splits delivery proceeds among players in the world.
    /// Mission cargo replicates through item sync.
    /// </summary>
    public sealed partial class MissionSync
    {
        public static MissionSync Instance { get; private set; }

        internal const int Slots = 5;

        private readonly CoopNet _net;
        private Guid _journalCrew;
        private MissionEntry[] _serverBase = Array.Empty<MissionEntry>();
        private MissionEntry[] _localBase = Array.Empty<MissionEntry>();
        private string _lastSig = null;     // host: last broadcast journal signature
        private const float CheckSeconds = 0.25f;
        private float _checkTimer;
        private bool _suppressLocalPatch;
        private sealed class PendingDelivery
        {
            public uint Request;
            public Guid Crew;
            public MissionEntry Journal;
            public bool RequirePreparation;
            public float Until;
        }
        private readonly List<PendingDelivery> _pendingDeliveries = new List<PendingDelivery>();
        private int _forwardedSlot = -1;
        private bool _forwardedReward;
        private sealed class CrossCrewCargoEntry
        {
            internal uint RequesterNetId;
            internal byte Slot;
            internal int DestinationPort;
        }
        private readonly Dictionary<int, CrossCrewCargoEntry> _crossCrewCargo = new Dictionary<int, CrossCrewCargoEntry>();
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mission, CrossCrewCargoEntry> _crossCrewMissions =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Mission, CrossCrewCargoEntry>();
        private sealed class ExpectedForeignCargoSpawn
        {
            internal int PrefabIndex;
            internal int Slot;
            internal int Remaining;
            internal float ExpiresAtRealtime;
        }
        private readonly List<ExpectedForeignCargoSpawn> _expectedForeignCargoSpawns = new List<ExpectedForeignCargoSpawn>();
        private readonly HashSet<int> _foreignAcceptedCargoIds = new HashSet<int>();

        public string MissionText { get; private set; } = "—";

        public MissionSync(CoopNet net)
        {
            _net = net;
            Instance = this;
        }

        public void Tick(float dt)
        {
            if (!SessionGateway.IsConnected(_net)) return;
            bool isDed = SessionGateway.IsDedicatedPlaying;
            bool isLeader = SessionGateway.IsBubbleLeader(_net);
            if (!isLeader && !(isDed && !IsDedicatedSameCrewAsLeader())) return;

            // The signature is a string, a list and an array: built 4 times a second, not every frame.
            _checkTimer += Time.unscaledDeltaTime;   // also while the host's world is held (timeScale 0)
            if (_lastSig != null && _checkTimer < CheckSeconds) return;
            _checkTimer = 0f;
            bool includeMod = EconomyOverhaulCompat.Present && SessionGateway.HasAnyModPeer(_net, ModFeatures.EconomyOverhaul);
            string sig = BuildSignature(includeMod, out var entries);
            if (sig == _lastSig) return;
            _lastSig = sig;
            if (isDed)
            {
                SendCrewMissionSnapshot(CrewMissionOp.SyncSnapshot, entries);
                // WorldServer distributes the merged team journal across all bubbles.
                MissionText = entries.Length + " missions (crew)";
                return;
            }
            var journal = new MissionJournalMsg { Missions = entries };
            if (includeMod)
            {
                var vanilla = (MissionEntry[])entries.Clone();
                for (int i = 0; i < vanilla.Length; i++)
                {
                    vanilla[i].ModModifiers = 0;
                    vanilla[i].ModFlags = 0;
                    vanilla[i].ModOffered = 0;
                }
                _net.BroadcastForFeature(ModFeatures.EconomyOverhaul, journal, new MissionJournalMsg { Missions = vanilla });
            }
            else SessionGateway.Send(_net, journal, LiteNetLib.DeliveryMethod.ReliableOrdered);
            MissionText = entries.Length + " missions (host)";
        }

        public void Resync() => _lastSig = null;

        /// <summary>Host: the journal for one client whose world has just loaded. The broadcast in
        /// <see cref="Tick"/> is change-only, and the load replaces whatever arrived before it.</summary>
        public void SendBaseline(LiteNetLib.NetPeer peer)
        {
            if (!SessionGateway.IsP2PHost(_net) || peer == null) return;
            BuildSignature((_net.FeaturesOf(peer) & ModFeatures.EconomyOverhaul) != 0, out var entries);
            peer.Send(new MissionJournalMsg { Missions = entries }, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

        // Host: build the wire journal + a cheap change signature.

        private string BuildSignature(bool includeMod, out MissionEntry[] entries)
        {
            var list = new System.Collections.Generic.List<MissionEntry>(Slots);
            var sb = new StringBuilder();
            var missions = PlayerMissions.missions;
            if (missions != null)
            {
                for (int i = 0; i < missions.Length && i < Slots; i++)
                {
                    var m = missions[i];
                    if (m == null) continue;
                    SaveMissionData d;
                    try { d = m.PrepareSaveData(); }
                    catch { continue; }
                    list.Add(new MissionEntry
                    {
                        MissionIndex = (byte)d.missionIndex,
                        OriginPort = d.originPort,
                        DestinationPort = d.destinationPort,
                        GoodPrefabIndex = d.goodPrefabIndex,
                        GoodCount = d.goodCount,
                        TotalPrice = d.totalPrice,
                        InsuranceLevel = d.insuranceLevel,
                        Distance = d.distance,
                        DeliveredGoods = d.deliveredGoods,
                        DueDay = d.dueDay,
                    });
                    if (PostalExpansionCompat.SyncEnabled)
                    {
                        var entry = list[list.Count - 1];
                        PostalExpansionCompat.Describe(m, out entry.PostalKind, out entry.PostalLetterId);
                        list[list.Count - 1] = entry;
                        sb.Append(entry.PostalKind).Append(':').Append(entry.PostalLetterId).Append(':');
                    }
                    var withMod = list[list.Count - 1];
                    if (includeMod && EconomyOverhaulCompat.ReadRecord(ref withMod))
                    {
                        list[list.Count - 1] = withMod;
                        sb.Append(withMod.ModModifiers).Append(':').Append(withMod.ModFlags).Append(':').Append(withMod.ModOffered).Append(':');
                    }
                    // Every sent field: a slot refilled between two ticks must not look unchanged.
                    sb.Append(d.missionIndex).Append(':').Append(d.originPort).Append(':').Append(d.destinationPort).Append(':')
                        .Append(d.goodPrefabIndex).Append(':').Append(d.goodCount).Append(':').Append(d.totalPrice).Append(':')
                        .Append(d.insuranceLevel).Append(':').Append(d.distance).Append(':')
                        .Append(d.deliveredGoods).Append(':').Append(d.dueDay).Append('|');
                }
            }
            entries = list.ToArray();
            return sb.ToString();
        }

        // Client: mirror the journal + receive reward.

        public void OnMissionJournal(MissionJournalMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (!SessionGateway.IsBubbleMember(_net) || msg?.Missions == null) return;
            if (SessionGateway.IsDedicatedActive) return;
            // Always applied: the host sends only a change or the post-load baseline, and a world load
            // may have replaced the local journal since the previous one.
            ApplyJournal(msg.Missions);
            if (PostalExpansionCompat.GuestBoard) PostalExpansionCompat.RefreshGuestBoard();
            MissionText = msg.Missions.Length + " missions (mirror)";
        }

        public void OnCrewMissionState(CrewMissionStateMsg msg)
        {
            if (msg == null || !SessionGateway.IsDedicatedPlaying) return;
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop != null ? coop.Dedicated : null;
            var roster = ded != null ? ded.LatestCrewRoster : null;
            if (roster != null && msg.CrewId != Guid.Empty && roster.CrewId != Guid.Empty && msg.CrewId != roster.CrewId)
                return;

            if (SessionGateway.IsDedicatedPlaying && !IsDedicatedSameCrewAsLeader() && msg.Missions != null)
            {
                var prev = PlayerMissions.missions;
                for (int i = 0; i < msg.Missions.Length; i++)
                {
                    MissionEntry me = msg.Missions[i];
                    if (me.MissionIndex >= Slots || me.GoodPrefabIndex <= 0 || me.GoodCount <= 0)
                        continue;
                    Mission prevM = prev != null && me.MissionIndex < prev.Length ? prev[me.MissionIndex] : null;
                    bool sameExisting = false;
                    if (prevM != null)
                    {
                        try
                        {
                            SaveMissionData pd = prevM.PrepareSaveData();
                            sameExisting = pd.goodPrefabIndex == me.GoodPrefabIndex && pd.destinationPort == me.DestinationPort;
                        }
                        catch { }
                    }
                    if (!sameExisting)
                        RegisterExpectedForeignCargoSpawn(me.GoodPrefabIndex, me.MissionIndex, me.GoodCount);
                }
            }

            bool absoluteRep = msg.ReputationGeneration != 0;
            bool appliedAbsoluteRep = absoluteRep && ded != null &&
                ded.ApplyPreparedMissionReputation(msg.ReputationGeneration, msg.AbsoluteReputation);
            if (appliedAbsoluteRep)
                ded.FlushCharacterState(force: true);

            ApplyFreightProjection(msg);
            ApplyJournal(msg.Missions ?? Array.Empty<MissionEntry>());
            bool includeMod = EconomyOverhaulCompat.Present && SessionGateway.HasRemoteModFeature(_net, ModFeatures.EconomyOverhaul);
            ItemOwnership.RefreshMissionBindings();
            _journalCrew = msg.CrewId;
            _serverBase = msg.Missions ?? Array.Empty<MissionEntry>();
            _lastSig = BuildSignature(includeMod, out _localBase);
            MissionText = (msg.Missions != null ? msg.Missions.Length : 0) + " missions (crew)";

            if (msg.HasRewardNotice)
            {
                if (absoluteRep && appliedAbsoluteRep && msg.RepAmount != 0)
                {
                    try { ReputationNotifUI.instance?.ShowNotif(); } catch { }
                }
                else if (!absoluteRep && msg.RepAmount != 0)
                {
                    try
                    {
                        PlayerReputation.ChangeReputation(msg.RepAmount, (PortRegion)msg.RepRegion);
                        if (ReputationNotifUI.instance != null)
                            ReputationNotifUI.instance.ShowNotif();
                    }
                    catch { }
                    var coopDed = Runtime.CoopBehaviour.Instance;
                    if (coopDed != null && coopDed.Dedicated != null)
                        coopDed.Dedicated.FlushCharacterState(force: true);
                }
                if (msg.RewardAmount > 0 && WalletSync.Instance != null && WalletSync.Instance.Shared)
                {
                    try
                    {
                        if (NotificationUi.instance != null)
                            NotificationUi.instance.ShowNotification("Crew delivered cargo: +" + msg.RewardAmount);
                    }
                    catch { }
                }
            }
        }

        private void ApplyJournal(MissionEntry[] entries)
        {
            if (entries == null) return;
            try
            {
                if (PlayerMissions.missions == null || PlayerMissions.missions.Length != Slots)
                    PlayerMissions.missions = new Mission[Slots];
                var missions = PlayerMissions.missions;
                for (int i = 0; i < missions.Length; i++) missions[i] = null;

                foreach (var e in entries)
                {
                    if (e.MissionIndex >= missions.Length) continue;
                    if (e.PostalKind != PostalExpansionCompat.KindNone && !PostalExpansionCompat.GuestBoard) continue;
                    try
                    {
                        var data = new SaveMissionData((int)e.MissionIndex, e.OriginPort, e.DestinationPort,
                            e.GoodPrefabIndex, e.GoodCount, e.TotalPrice, e.InsuranceLevel, e.Distance,
                            e.DeliveredGoods, e.DueDay);
                        var mission = new Mission(data);
                        if (PostalExpansionCompat.GuestBoard)
                            PostalExpansionCompat.Attach(mission, e.PostalKind, e.PostalLetterId);
                        missions[e.MissionIndex] = mission;
                    }
                    catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] mission " + e.MissionIndex + ": " + ex.Message); }
                }
                if (SessionGateway.HasRemoteModFeature(_net, ModFeatures.EconomyOverhaul))
                    EconomyOverhaulCompat.MirrorRecords(entries);
                MissionPatches.RefreshOpenPersonalJournal();
                Plugin.Logger.LogInfo("[MissionSync] journal mirrored: " + entries.Length + " missions");
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] ApplyJournal: " + ex.Message); }
        }

        // Accept / abandon — host-authoritative (mediated). The mission OFFER list is generated per
        // machine (depends on personal reputation/prices), so a client sends the FULL mission spec and
        // the host accepts THAT, not an offer-list index. Goods spawn host-side and replicate via ItemSync.

        /// <summary>Client: forward an accept to the host instead of running it locally. Returns true if forwarded.</summary>
        public bool RequestAccept(Mission mission)
        {
            if (mission != null && SessionGateway.IsBubbleLeader(_net))
            {
                if (FreightProjectionPending)
                {
                    ShowHandInSyncHint("Wait for your mission journal to sync.");
                    return true;
                }
                if (BoundFreightAvailable) BeginFreight(mission);
            }
            if (_suppressLocalPatch || !IsConnectedClient || mission == null) return false;
            SaveMissionData d;
            try { d = mission.PrepareSaveData(); }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionSync] PrepareSaveData: " + e.Message); return false; }

            bool crossCrew = SessionGateway.IsDedicatedPlaying && !IsDedicatedSameCrewAsLeader();
            int assignedSlot = -1;
            if (crossCrew)
            {
                if (FreightProjectionPending)
                {
                    ShowHandInSyncHint("Wait for your mission journal to sync.");
                    return true;
                }
                if (PlayerMissions.missions == null)
                    PlayerMissions.missions = new Mission[Slots];
                assignedSlot = PlayerMissions.GetEmptySlot();
                if (assignedSlot == -1)
                {
                    NotificationUi nuiFull = NotificationUi.instance;
                    if (nuiFull != null) nuiFull.ShowNotification("Mission log full!");
                    return true;
                }
            }

            var entry = new MissionEntry
            {
                MissionIndex = assignedSlot >= 0 ? (byte)assignedSlot : (byte)0,
                OriginPort = d.originPort,
                DestinationPort = d.destinationPort,
                GoodPrefabIndex = d.goodPrefabIndex,
                GoodCount = d.goodCount,
                TotalPrice = d.totalPrice,
                InsuranceLevel = d.insuranceLevel,
                Distance = d.distance,
                DueDay = d.dueDay,
            };
            PostalExpansionCompat.Describe(mission, out entry.PostalKind, out entry.PostalLetterId);
            if (PostalExpansionCompat.SyncEnabled && GameState.inPortMissionList)
            {
                MissionListUI listUi = MissionListUI.instance;
                entry.PostalTab = PostalExpansionCompat.CurrentTab(listUi != null && listUi.worldMissions);
            }
            if ((entry.PostalKind != PostalExpansionCompat.KindNone || entry.PostalTab == 2) && !PostalExpansionCompat.GuestBoard)
            {
                NotificationUi nuiPostal = NotificationUi.instance;
                if (nuiPostal != null) nuiPostal.ShowNotification("Postal missions require the same Postal Expansion version as the host.");
                return true;
            }
            if (ItemSync.Instance != null && !ItemSync.Instance.CanAuthorSharedPrefab(d.goodPrefabIndex))
            {
                NotificationUi nuiCargo = NotificationUi.instance;
                if (nuiCargo != null) nuiCargo.ShowNotification("This mission cargo is not installed on the host.");
                return true;
            }
            // Economy Overhaul rolls modifiers per offer object on this machine; the host builds a new one.
            if (SessionGateway.HasRemoteModFeature(_net, ModFeatures.EconomyOverhaul) &&
                EconomyOverhaulCompat.ReadOffer(mission, out int modifiers, out bool world, out int offered))
            {
                entry.ModModifiers = modifiers;
                entry.ModFlags = (byte)(1 | (world ? 2 : 0));
                entry.ModOffered = offered;
            }

            if (crossCrew)
            {
                if ((entry.ModFlags & 1) != 0 && !EconomyOverhaulCompat.CanAcceptCrewMission(mission))
                {
                    if (NotificationUi.instance != null)
                        NotificationUi.instance.ShowNotification("Economy Overhaul did not allow this mission.");
                    return true;
                }
                mission.missionIndex = assignedSlot;
                PlayerMissions.missions[assignedSlot] = mission;
                try
                {
                    if (mission.originPort != null)
                    {
                        IslandMissionOffice office = mission.originPort.GetComponent<IslandMissionOffice>();
                        if (office != null) office.AcceptMission(mission);
                    }
                }
                catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] local office: " + ex.Message); }
                if ((entry.ModFlags & 1) != 0) EconomyOverhaulCompat.CompleteCrewMissionAccept(mission);
                try
                {
                    if (NotificationUi.instance != null)
                        NotificationUi.instance.ShowNotification("Accepted mission:\n" + mission.missionName);
                    if (UISoundPlayer.instance != null)
                        UISoundPlayer.instance.PlayWritingSound();
                    MissionPatches.RefreshOpenPersonalJournal();
                }
                catch { }
                RegisterExpectedForeignCargoSpawn(d.goodPrefabIndex, assignedSlot, d.goodCount);
                SendCrewMissionSnapshot(CrewMissionOp.AcceptOrUpdateSlot, slot: (byte)assignedSlot);
            }

            SessionGateway.Send(_net, new MissionAcceptMsg { Mission = entry }, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogInfo("[MissionSync] out accept dest=" + d.destinationPort + " good=" + d.goodPrefabIndex +
                (crossCrew ? " (cross-crew slot=" + assignedSlot + ")" : ""));
            return true;
        }

        /// <summary>Client: forward an abandon (by shared journal slot). Returns true if forwarded.</summary>
        public bool RequestAbandon(int missionIndex)
        {
            if (_suppressLocalPatch || missionIndex < 0 || missionIndex >= Slots) return false;
            if (FreightProjectionPending)
            {
                ShowHandInSyncHint("Wait for your mission journal to sync.");
                return true;
            }
            if (SessionGateway.IsDedicatedPlaying && IsBoundFreightSlot(missionIndex))
            {
                RequestFreightCancel(missionIndex);
                return true;
            }
            if (!IsConnectedClient) return false;
            if (SessionGateway.IsDedicatedPlaying && !IsDedicatedSameCrewAsLeader())
            {
                _suppressLocalPatch = true;
                try
                {
                    if (PlayerMissions.missions != null && missionIndex < PlayerMissions.missions.Length && PlayerMissions.missions[missionIndex] != null)
                        PlayerMissions.AbandonMission(missionIndex);
                }
                finally { _suppressLocalPatch = false; }
                SendCrewMissionSnapshot(CrewMissionOp.AbandonSlot, slot: (byte)missionIndex);
                return true;
            }
            SessionGateway.Send(_net, new MissionAbandonMsg { MissionIndex = (byte)missionIndex }, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogInfo("[MissionSync] out abandon slot=" + missionIndex);
            return true;
        }

        public void OnMissionAccept(MissionAcceptMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (!SessionGateway.IsBubbleLeader(_net)) return;
            try
            {
                var e = msg.Mission;
                bool crossCrew = SessionGateway.IsDedicatedPlaying && !IsPeerInLeaderCrew(fromPeer);
                bool postal = e.PostalKind != PostalExpansionCompat.KindNone || e.PostalTab == 2;
                if (postal && (!PostalExpansionCompat.SyncEnabled ||
                    (!SessionGateway.IsDedicatedPlaying && (_net.FeaturesOf(fromPeer) & ModFeatures.PostalExpansion) == 0))) return;
                var data = new SaveMissionData(crossCrew ? (int)e.MissionIndex : -1, e.OriginPort, e.DestinationPort, e.GoodPrefabIndex,
                    e.GoodCount, e.TotalPrice, e.InsuranceLevel, e.Distance, 0, e.DueDay);
                var mission = postal
                    ? PostalExpansionCompat.FindOffer(PostalExpansionCompat.PortAt(e.OriginPort), e.PostalTab, e)
                    : new Mission(data);
                if (mission == null) return;
                if (postal)
                {
                    mission.goodCount = e.GoodCount;
                    mission.totalPrice = e.TotalPrice;
                }
                // Cross-crew spawns do not own this contract. Do not retain foreign
                // Mission objects in EO's local offer dictionaries.
                if (!crossCrew && (e.ModFlags & 1) != 0 &&
                    SessionGateway.HasPeerModFeature(_net, fromPeer, ModFeatures.EconomyOverhaul))
                    EconomyOverhaulCompat.WriteOffer(mission, e.ModModifiers, (e.ModFlags & 2) != 0, e.ModOffered);

                if (crossCrew)
                {
                    mission.missionIndex = e.MissionIndex;
                    uint requesterNetId = SessionGateway.SenderNetId(_net, fromPeer);
                    var entry = new CrossCrewCargoEntry
                    {
                        RequesterNetId = requesterNetId,
                        Slot = e.MissionIndex,
                        DestinationPort = e.DestinationPort,
                    };
                    _crossCrewMissions.Remove(mission);
                    _crossCrewMissions.Add(mission, entry);
                    if (mission.originPort != null) mission.originPort.SpawnGoods(mission);
                    if (mission.destinationPort != null) mission.destinationPort.ReduceDemand(mission);
                    Plugin.Logger.LogInfo("[MissionSync] in cross-crew crate spawn dest=" + e.DestinationPort +
                        " slot=" + e.MissionIndex + " count=" + e.GoodCount);
                    return;
                }

                PlayerMissions.AcceptMission(mission);   // host vanilla: assigns slot, spawns goods, reduces demand
                if (postal && GameState.inPortMissionList) PostalExpansionCompat.RefreshHostBoard(MissionListUI.instance);
                Plugin.Logger.LogInfo("[MissionSync] in accept dest=" + e.DestinationPort + " good=" + e.GoodPrefabIndex);
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] OnMissionAccept: " + ex.Message); }
        }

        public void OnMissionAbandon(MissionAbandonMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (!SessionGateway.IsBubbleLeader(_net)) return;
            if (SessionGateway.IsDedicatedPlaying && !IsPeerInLeaderCrew(fromPeer)) return;
            try
            {
                int idx = msg.MissionIndex;
                if (SessionGateway.IsDedicatedPlaying && idx < Slots && _freightIds[idx] != Guid.Empty) return;
                if (PlayerMissions.missions != null && idx >= 0 && idx < PlayerMissions.missions.Length && PlayerMissions.missions[idx] != null)
                {
                    PlayerMissions.AbandonMission(idx);
                    Plugin.Logger.LogInfo("[MissionSync] in abandon slot=" + idx);
                }
                else Plugin.Logger.LogInfo("[MissionSync] in abandon: empty slot " + idx);
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] OnMissionAbandon: " + ex.Message); }
        }

        // Delivery by a client. The host copy of a carried good has no collider, so the trigger
        // can't fire there; the client forwards it instead.

        private int _lastDeliverId;
        private float _lastDeliverAt;
        private float _nextHandInSyncHintAt;

        public bool IsConnectedClient => SessionGateway.IsBubbleMember(_net) && SessionGateway.IsGameplayConnected(_net);

        /// <summary>Client: forward a delivery from the relevant vanilla or mod interaction.</summary>
        public bool RequestDeliver(ShipItem item, int portIndex, bool postalDropOff = false, uint requestId = 0,
            bool stagedCargo = false)
        {
            if (!IsConnectedClient || item == null) return false;
            if (MissionPatches.RefuseNativeCreditMission()) return false;
            if (!ItemOwnership.Allowed(item, delivery: true)) return true;
            var items = ItemSync.Instance;
            if (items == null) return false;
            int id, prefab;
            if (!((postalDropOff || stagedCargo) ? items.TrySharedIdentity(item, out id, out prefab)
                                : items.TryGetLocallyHeldKey(item, out id, out prefab))) return false;
            // The trigger fires repeatedly for the same crate.
            if (id == _lastDeliverId && Time.realtimeSinceStartup - _lastDeliverAt < 1f) return false;
            bool dedicatedFreight = SessionGateway.IsDedicatedPlaying && !postalDropOff && !stagedCargo;
            Good localGood = dedicatedFreight && item.CompareTag("Good") ? item.GetComponent<Good>() : null;
            Mission localMission = localGood?.GetAssignedMission();
            bool attributionKnown = TryClassifyFreightGood(localGood, out bool bound);
            bool prepared = dedicatedFreight && CrewPreparedDeliveryAvailable && CanPrepareFreightRoute(localMission) &&
                !PostalExpansionCompat.IsLetter(item.GetComponent<SaveablePrefab>()) &&
                (!ItemOwnership.IsExplicitPublicMissionCargo(id) || bound);
            if (dedicatedFreight && (FreightProjectionPending || !attributionKnown || bound && !prepared))
            {
                ShowHandInSyncHint(bound && !FreightProjectionPending ? "This bound cargo needs a compatible route and crew leader." :
                    "Wait for your mission journal to sync.");
                return false;
            }
            bool proposedSameCrew = prepared && IsDedicatedSameCrewAsLeader();
            if (SessionGateway.IsDedicatedPlaying && !postalDropOff &&
                (!IsDedicatedSameCrewAsLeader() || proposedSameCrew))
            {
                if (localGood == null && item.CompareTag("Good")) localGood = item.GetComponent<Good>();
                if (localMission == null) localMission = localGood?.GetAssignedMission();
                if (localMission == null || localMission.destinationPort == null || localMission.destinationPort.portIndex != portIndex)
                {
                    _lastDeliverId = id;
                    _lastDeliverAt = Time.realtimeSinceStartup;
                    NotificationUi nuiWrong = NotificationUi.instance;
                    if (nuiWrong != null)
                    {
                        nuiWrong.ShowNotification(localMission == null
                            ? "This cargo is not in your crew's mission journal."
                            : "You are at the wrong port!");
                    }
                    return true;
                }
                if (!TryArmDelivery(localGood, prefab, portIndex, out requestId, requireCurrentJournal: proposedSameCrew,
                    requirePreparation: bound))
                {
                    if (proposedSameCrew) ShowHandInSyncHint();
                    return false;
                }
            }
            _lastDeliverId = id;
            _lastDeliverAt = Time.realtimeSinceStartup;
            SessionGateway.Send(_net, new MissionDeliverMsg { InstanceId = id, PrefabIndex = prefab, PortIndex = portIndex,
                           PostalDropOff = postalDropOff, RequestId = requestId, StagedCargo = stagedCargo,
                           // A known ordinary follower accepts a permission-checked
                           // legacy route only if the server still proves it unbound.
                           PrepareOnly = bound },
                           LiteNetLib.DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogInfo("[MissionSync] out deliver item=" + id + " port=" + portIndex);
            return true;
        }

        private static bool CrewPreparedDeliveryAvailable =>
            SessionGateway.IsDedicatedPlaying && !SessionGateway.AtomicCargoCredit && !EconomyOverhaulCompat.Present &&
            !MissionReworkCompat.Ready && !MissionReworkCompat.HostUsesStaging && !WorldContentCompat.HasBetterPorts &&
            Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsCrewPreparedMissionDelivery == true;

        private bool TryArmDelivery(Good good, int prefab, int port, out uint request, bool requireCurrentJournal = false,
            bool requirePreparation = false)
        {
            request = 0;
            int slot = good.GetMissionIndex();
            int index = Array.FindIndex(_serverBase, m => m.MissionIndex == slot);
            if (index < 0 || _journalCrew == Guid.Empty || _serverBase[index].GoodPrefabIndex != prefab ||
                _serverBase[index].DestinationPort != port) return false;
            if (requireCurrentJournal)
            {
                var journal = _serverBase[index];
                var native = good.GetAssignedMission()?.PrepareSaveData();
                if (native == null || native.originPort != journal.OriginPort || native.destinationPort != port ||
                    native.goodPrefabIndex != prefab || native.goodCount != journal.GoodCount ||
                    native.deliveredGoods != journal.DeliveredGoods || native.totalPrice != journal.TotalPrice ||
                    native.dueDay != journal.DueDay)
                    return false;
            }
            float now = SafeRealtimeSinceStartup();
            _pendingDeliveries.RemoveAll(p => p.Until <= now);
            if (_pendingDeliveries.Count >= 32) return false;
            uint token;
            do { token = BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0) | 0x80000000u; }
            while (_pendingDeliveries.Exists(p => p.Request == token));
            _pendingDeliveries.Add(new PendingDelivery
            {
                Request = token, Crew = _journalCrew, Journal = _serverBase[index], Until = now + 35f,
                RequirePreparation = requirePreparation,
            });
            request = token;
            return true;
        }

        private void ShowHandInSyncHint(string message = "Cargo delivery is syncing. Move the cargo out and try again.")
        {
            float now = SafeRealtimeSinceStartup();
            if (now < _nextHandInSyncHintAt) return;
            _nextHandInSyncHintAt = now + 4f;
            NotificationUi.instance?.ShowNotification(message);
        }

        // Foreign cargo has no native mission on this leader. Only the actual
        // PortDude collider callback can attest arrival; do not invoke vanilla
        // or use another crew's slot to infer a mission here.
        internal bool WitnessReleasedCargo(Port port, ShipItem item)
        {
            if (!CrewPreparedDeliveryAvailable || !SessionGateway.IsBubbleLeader(_net) ||
                Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsReleasedMissionDelivery != true ||
                port == null || item == null || item.GetComponent<Good>() == null ||
                PostalExpansionCompat.IsLetter(item.GetComponent<SaveablePrefab>()) ||
                ItemSync.Instance == null || !ItemSync.Instance.TryReleasedCargoWitness(item, port.portIndex, out var witness))
                return false;
            if (ItemOwnership.TryMissionSlot(witness.InstanceId, out _, out bool local))
            {
                if (local) return false; // existing own-journal path, including legacy public cargo
            }
            else if (!_crossCrewCargo.ContainsKey(witness.InstanceId)) return false;
            SessionGateway.Send(_net, witness, LiteNetLib.DeliveryMethod.ReliableOrdered);
            return true;
        }

        // Called only for a native PortDude collider entry on the bubble leader.
        // Match the native destination before intercepting: it owns the other
        // notifications (e.g. wrong port), but not a negotiated hand-in payout.
        internal bool RequestLeaderDelivery(Port port, Good good)
        {
            if (!SessionGateway.IsDedicatedPlaying || !SessionGateway.IsBubbleLeader(_net) || port == null || good == null ||
                good.GetAssignedMission()?.destinationPort != port ||
                PostalExpansionCompat.IsLetter(good.GetComponent<SaveablePrefab>())) return false;
            if (FreightProjectionPending || !TryClassifyFreightGood(good, out bool bound))
            {
                ShowHandInSyncHint("Wait for your mission journal to sync.");
                return true;
            }
            var item = good.GetComponent<ShipItem>();
            var items = ItemSync.Instance;
            bool remoteHolder = false;
            int id = 0, prefab = 0;
            bool currentItem = items != null && items.TryDedicatedLeaderHandInIdentity(item, out id, out prefab, out remoteHolder);
            if (remoteHolder) return true; // A follower's own relay still owns its hand-in.
            if (!CrewPreparedDeliveryAvailable || !CanPrepareFreightRoute(good.GetAssignedMission()))
            {
                if (bound) ShowHandInSyncHint("This bound cargo needs a compatible route and crew leader.");
                return bound; // Only known ordinary cargo may use native delivery.
            }
            if (!currentItem)
            {
                ShowHandInSyncHint();
                return true;
            }
            if (ItemOwnership.IsExplicitPublicMissionCargo(id))
                return bound;
            float now = SafeRealtimeSinceStartup();
            if (id == _lastDeliverId && now - _lastDeliverAt < 1f) return true;
            _lastDeliverId = id;
            _lastDeliverAt = now;
            if (!TryArmDelivery(good, prefab, port.portIndex, out uint request, requireCurrentJournal: true,
                requirePreparation: true))
            {
                ShowHandInSyncHint();
                return true;
            }
            SessionGateway.Send(_net, new MissionDeliverMsg { InstanceId = id, PrefabIndex = prefab,
                PortIndex = port.portIndex, RequestId = request, PrepareOnly = true }, LiteNetLib.DeliveryMethod.ReliableOrdered);
            return true;
        }

        public void OnMissionDeliver(MissionDeliverMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (!SessionGateway.IsBubbleLeader(_net)) return;
            if (MissionPatches.RefuseNativeCreditMission()) return;
            if (msg.StagedCargo && (msg.PostalDropOff || (!SessionGateway.IsDedicatedPlaying && (_net.FeaturesOf(fromPeer) & ModFeatures.MissionRework) == 0))) return;
            if (!msg.PostalDropOff && msg.StagedCargo != MissionReworkCompat.HostUsesStaging) return;
            try
            {
                var ports = Port.ports;
                Port port = ports != null && msg.PortIndex >= 0 && msg.PortIndex < ports.Length ? ports[msg.PortIndex] : null;
                ShipItem item = ItemSync.Instance?.HostFindItem(msg.InstanceId, msg.PrefabIndex);
                Good good = item != null && item.CompareTag("Good") ? item.GetComponent<Good>() : null;
                if (!msg.PrepareOnly && !msg.PostalDropOff && BlocksNativeFreightDelivery(good))
                {
                    ReplyDelivery(fromPeer, msg, false, "Cargo cannot be handed in before the server journal is ready.");
                    return;
                }
                if (SessionGateway.IsDedicatedPlaying && !IsPeerInLeaderCrew(fromPeer))
                {
                    if (port == null || good == null)
                        return;
                    int goodSlot = -1;
                    if (_crossCrewCargo.TryGetValue(msg.InstanceId, out CrossCrewCargoEntry cargoInfo))
                    {
                        if (cargoInfo.DestinationPort != msg.PortIndex)
                        {
                            ReplyDelivery(fromPeer, msg, false, "You are at the wrong port!");
                            return;
                        }
                        goodSlot = cargoInfo.Slot;
                        if (!msg.PrepareOnly) _crossCrewCargo.Remove(msg.InstanceId);
                    }
                    else if (ItemOwnership.TryMissionSlot(msg.InstanceId, out int savedSlot, out bool local) && !local)
                    {
                        // WorldServer already checked the persisted owner, slot, prefab and destination.
                        goodSlot = savedSlot;
                    }
                    if (goodSlot < 0 || goodSlot >= Slots || msg.PostalDropOff)
                    {
                        ReplyDelivery(fromPeer, msg, false, "This cargo has no matching delivery record.");
                        return;
                    }
                    if (msg.PrepareOnly)
                    {
                        if (Runtime.CoopBehaviour.Instance?.Dedicated is Runtime.DedicatedClientSession d &&
                            d.HasMissionPortPolicy && (!CrewPreparedDeliveryAvailable ||
                                !d.CanPrepareMissionPorts(msg.PortIndex, msg.PortIndex)))
                        {
                            ReplyDelivery(fromPeer, msg, false, "The leader no longer has a qualified delivery route.");
                            return;
                        }
                        // This scene confirms the physical item only. Even a disconnect
                        // before settlement must leave the crate usable on the next try.
                        ReplyDelivery(fromPeer, msg, true, "SOLO_DELIVER:" + goodSlot + ":" + msg.PortIndex);
                        return;
                    }
                    good.gameObject.tag = "Untagged";
                    item.DestroyItem();
                    ItemSync.Instance?.HostRefreshNextTick();
                    ReplyDelivery(fromPeer, msg, true, "SOLO_DELIVER:" + goodSlot + ":" + msg.PortIndex);
                    Plugin.Logger.LogInfo("[MissionSync] in cross-crew deliver ok item=" + msg.InstanceId + " slot=" + goodSlot);
                    return;
                }
                Mission mission = good != null ? good.GetAssignedMission() : null;
                if (SessionGateway.IsDedicatedPlaying && msg.PrepareOnly)
                {
                    bool allowed = CrewPreparedDeliveryAvailable && !msg.PostalDropOff && !msg.StagedCargo &&
                        port != null && mission != null && mission.destinationPort == port &&
                        (Runtime.CoopBehaviour.Instance?.Dedicated?.HasMissionPortPolicy != true ||
                            CanPrepareFreightRoute(mission)) &&
                        mission.GetDeliveredCount() < mission.goodCount &&
                        !PostalExpansionCompat.IsLetter(item.GetComponent<SaveablePrefab>());
                    if (allowed)
                        ReplyDelivery(fromPeer, msg, true, "PREPARED_DELIVER:" + good.GetMissionIndex() + ":" + port.portIndex);
                    else
                        ReplyDelivery(fromPeer, msg, false, "Cargo delivery is not available here.");
                    return;
                }
                if (port == null || mission == null)
                {
                    // Duplicate request or not a mission good.
                    Plugin.Logger.LogInfo("[MissionSync] in deliver ignored item=" + msg.InstanceId + " port=" + msg.PortIndex);
                    if (msg.PostalDropOff) ReplyDelivery(fromPeer, msg, false, "This letter is no longer available for delivery.");
                    return;
                }

                // Same checks as vanilla PortDude.OnTriggerEnter.
                if (mission.destinationPort == port)
                {
                    bool letter = PostalExpansionCompat.IsLetter(item.GetComponent<SaveablePrefab>());
                    if (msg.PostalDropOff != letter || (letter && !SessionGateway.IsDedicatedPlaying &&
                        (_net.FeaturesOf(fromPeer) & ModFeatures.PostalExpansion) == 0))
                    {
                        if (msg.PostalDropOff) ReplyDelivery(fromPeer, msg, false, "This letter cannot be delivered here.");
                        return;
                    }
                    if (letter && !PostalExpansionCompat.HostMayDeliver(mission, out string refusal))
                    {
                        ReplyDelivery(fromPeer, msg, false, refusal);
                        return;
                    }
                    string text = "Delivered " + (PostalExpansionCompat.DisplayName(mission) ?? mission.goodPrefab.GetComponent<ShipItem>().name) +
                                  "\n( " + (mission.GetDeliveredCount() + 1) + " / " + mission.goodCount + " )";
                    good.Deliver();                          // reward reaches clients via PostDeliver
                    ItemSync.Instance?.HostRefreshNextTick(); // despawn on clients
                    ReplyDelivery(fromPeer, msg, true, text);
                    Plugin.Logger.LogInfo("[MissionSync] in deliver ok item=" + msg.InstanceId + " port=" + msg.PortIndex);
                }
                else if (msg.PostalDropOff || mission.originPort != port)
                    ReplyDelivery(fromPeer, msg, false, "You are at the wrong port!");
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning("[MissionSync] OnMissionDeliver: " + ex.Message);
                if (msg.PostalDropOff) ReplyDelivery(fromPeer, msg, false, "The host could not complete this delivery.");
            }
        }

        private void ReplyDelivery(LiteNetLib.NetPeer peer, MissionDeliverMsg request, bool delivered, string text)
            => SessionGateway.Send(_net, peer, new MissionDeliverResultMsg { Delivered = delivered, Text = text, RequestId = request.RequestId },
                          LiteNetLib.DeliveryMethod.ReliableOrdered);

        public void OnMissionDeliverResult(MissionDeliverResultMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            bool directLeader = SessionGateway.IsDedicatedPlaying && SessionGateway.IsBubbleLeader(_net) &&
                SessionGateway.IsServerPushInDedicated(_net, fromPeer);
            if ((!SessionGateway.IsBubbleMember(_net) && !directLeader) || SessionGateway.AtomicCargoCredit) return;
            try
            {
                var pending = _pendingDeliveries.Find(p => p.Request == msg.RequestId);
                if (pending != null) _pendingDeliveries.Remove(pending);
                if (directLeader && (pending == null || pending.Crew != _journalCrew || pending.Until <= SafeRealtimeSinceStartup() ||
                    msg.Text?.StartsWith("SOLO_DELIVER:", StringComparison.Ordinal) == true)) return;
                if (msg.Text != null && msg.Text.StartsWith("SOLO_DELIVER:", StringComparison.Ordinal))
                {
                    if (!msg.Delivered || !SessionGateway.IsDedicatedPlaying || pending == null ||
                        pending.Crew != _journalCrew || pending.Until <= SafeRealtimeSinceStartup() ||
                        Runtime.CoopBehaviour.Instance?.Dedicated?.LatestCrewRoster?.CrewId != pending.Crew) return;
                    MissionEntry expected = pending.Journal;
                    int slot = expected.MissionIndex;
                    if (pending.RequirePreparation || FreightProjectionPending || IsBoundFreightSlot(slot) ||
                        msg.Text != "SOLO_DELIVER:" + slot + ":" + expected.DestinationPort ||
                        PlayerMissions.missions == null || slot >= PlayerMissions.missions.Length) return;
                    var local = PlayerMissions.missions[slot];
                    if (local == null || local.GetDeliveredCount() >= local.goodCount) return;
                    var data = local.PrepareSaveData();
                    if (data.missionIndex != slot || data.originPort != expected.OriginPort ||
                        data.destinationPort != expected.DestinationPort || data.goodPrefabIndex != expected.GoodPrefabIndex ||
                        data.goodCount != expected.GoodCount || data.dueDay != expected.DueDay ||
                        data.totalPrice != expected.TotalPrice) return;

                    int count = local.GetDeliveredCount() + 1;
                    int total = local.goodCount;
                    // The native postfix measures the actual reward. Run the same server
                    // split as a leader, only during this particular confirmed delivery.
                    _forwardedSlot = slot;
                    _forwardedReward = false;
                    try { local.DeliverGood(); }
                    finally { _forwardedSlot = -1; }
                    if (!_forwardedReward)
                        SendCrewMissionSnapshot(CrewMissionOp.DeliverCargo, slot: (byte)slot,
                            deliveredInc: 1, completed: count >= total);
                    return;
                }
                if (pending == null && msg.RequestId != 0 &&
                    !PostalExpansionCompat.CompleteLetterDelivery(msg.RequestId, msg.Delivered)) return;
                if (!string.IsNullOrEmpty(msg.Text))
                {
                    NotificationUi nuiText = NotificationUi.instance;
                    if (nuiText != null) nuiText.ShowNotification(msg.Text);
                }
                if (msg.Delivered)
                {
                    UISoundPlayer sndOk = UISoundPlayer.instance;
                    if (sndOk != null) sndOk.PlayGoldSound();
                }
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] OnMissionDeliverResult: " + ex.Message); }
        }

        /// <summary>
        /// Host: a delivery just paid the whole reward into the host's wallet. It is divided equally
        /// between the players who are in the world: every guest's part leaves the host's wallet and
        /// goes to that guest's own. Reputation is not divided.
        /// </summary>
        public void ForwardReward(MissionRewardMsg reward) => ForwardReward(reward, false);

        internal void ForwardReward(MissionRewardMsg reward, bool confirmedClassicZero)
        {
            if (reward == null || reward.Region < 0 ||
                (reward.Amount <= 0 && !reward.PostalLetter &&
                 (!confirmedClassicZero || !SessionGateway.IsP2PHost(_net) || !reward.IsClassicZeroDelivery))) return;
            if (SessionGateway.IsDedicatedPlaying)
            {
                if (!SessionGateway.IsBubbleLeader(_net) && _forwardedSlot < 0) return;
                if (_forwardedSlot >= 0) _forwardedReward = true;
                SendCrewMissionSnapshot(
                    CrewMissionOp.DeliverCargo,
                    slot: (byte)Math.Max(0, _forwardedSlot),
                    deliveredInc: _forwardedSlot >= 0 ? 1 : 0,
                    rewardAmount: reward.Amount,
                    currencyRegion: (byte)Math.Max(0, reward.Region),
                    repRegion: (byte)Math.Max(0, reward.DestinationRegion >= 0 ? reward.DestinationRegion : reward.Region),
                    repAmount: reward.RepAmount);
                var coopDed = Runtime.CoopBehaviour.Instance;
                if (coopDed != null && coopDed.Dedicated != null)
                    coopDed.Dedicated.FlushCharacterState(force: true);

                // Remove the vanilla credit before flushing unrelated wallet changes.
                // WorldServer will credit the wallets together and send their balances.
                reward.Amount = Math.Max(0, reward.Amount);
                if (reward.Amount > 0 && PlayerGold.currency != null && reward.Region < PlayerGold.currency.Length)
                    PlayerGold.currency[reward.Region] -= reward.Amount;
                WalletSync.Instance?.FlushDedicatedDelta();
                SessionGateway.Send(_net, reward, LiteNetLib.DeliveryMethod.ReliableOrdered);
                return;
            }
            if (!SessionGateway.IsBubbleLeader(_net) || !SessionGateway.IsConnected(_net)) return;
            uint[] guests = _net.ReadyClientIds();
            if (guests.Length == 0) return;
            if (WalletSync.Instance != null && WalletSync.Instance.Shared)
            {
                // One wallet: the reward stays where the game put it. Guests still get the message
                // for reputation, the mission log and the notification; they add no money.
                foreach (uint guest in guests)
                    _net.SendToPlayer(guest, reward, LiteNetLib.DeliveryMethod.ReliableOrdered);
                Plugin.Logger.LogInfo("[MissionSync] out reward region=" + reward.Region + " total=" + reward.Amount +
                                      " shared wallet rep=" + reward.RepAmount);
                return;
            }
            int total = reward.Amount;
            int players = guests.Length + 1;
            int each = WalletShare.Each(total, players);
            int hostKeeps = WalletShare.HostKeeps(total, players);
            if (each > 0 && PlayerGold.currency != null && reward.Region < PlayerGold.currency.Length)
            {
                PlayerGold.currency[reward.Region] -= total - hostKeeps;
                // The game has just shown the whole reward; show what actually stays.
                try
                {
                    MoneyNotification mn = MoneyNotification.instance;
                    if (mn != null) mn.PlayNotif(hostKeeps, reward.Region);
                }
                catch { }
            }
            reward.Amount = each;
            reward.ExpectedReward = WalletShare.Each(reward.ExpectedReward, players);
            foreach (uint guest in guests)
                _net.SendToPlayer(guest, reward, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogInfo("[MissionSync] out reward region=" + reward.Region + " total=" + total +
                                  " players=" + players + " each=" + each + " hostKeeps=" + hostKeeps +
                                  " rep=" + reward.RepAmount);
        }

        public void OnMissionReward(MissionRewardMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            bool dedicated = SessionGateway.IsDedicatedPlaying;
            if (dedicated ? !SessionGateway.IsServerPushInDedicated(_net, fromPeer) : !SessionGateway.IsBubbleMember(_net)) return;
            try
            {
                if (dedicated && msg.Amount == 0 && msg.IsPreparedActorLog)
                {
                    RecordDeliveryLogs(msg);
                    return;
                }
                if (PlayerGold.currency != null && msg.Region >= 0 && msg.Region < PlayerGold.currency.Length &&
                    (msg.Amount > 0 || msg.PostalLetter || (!dedicated && msg.IsClassicZeroDelivery)))
                {
                    if (dedicated && msg.LocalDelivery)
                    {
                        MoneyNotification.instance?.PlayNotif(msg.Amount, msg.Region);
                        return;
                    }
                    // The dedicated server commits rewards before sending the wallet snapshot.
                    bool shared = WalletSync.Instance != null && WalletSync.Instance.Shared;
                    if (!dedicated && !shared && msg.Amount != 0)
                        PlayerGold.currency[msg.Region] += msg.Amount;
                    if (!dedicated && msg.PostalLetter)
                    {
                        if (msg.OriginRegion >= 0 && msg.PostalOriginRep != 0)
                            PlayerReputation.ChangeReputation(msg.PostalOriginRep, (PortRegion)msg.OriginRegion);
                        if (msg.DestinationRegion >= 0 && msg.PostalDestinationRep != 0)
                            PlayerReputation.ChangeReputation(msg.PostalDestinationRep, (PortRegion)msg.DestinationRegion);
                        if (msg.PostalOriginRep != 0 || msg.PostalDestinationRep != 0)
                        {
                            ReputationNotifUI repUi = ReputationNotifUI.instance;
                            if (repUi != null) repUi.ShowNotif();
                        }
                    }
                    else if (!dedicated && msg.RepAmount != 0)
                    {
                        if (msg.OriginRegion >= 0) PlayerReputation.ChangeReputation(msg.RepAmount, (PortRegion)msg.OriginRegion);
                        if (msg.DestinationRegion >= 0 && msg.DestinationRegion != msg.OriginRegion)
                            PlayerReputation.ChangeReputation(msg.RepAmount, (PortRegion)msg.DestinationRegion);
                        try
                        {
                            ReputationNotifUI repUi = ReputationNotifUI.instance;
                            if (repUi != null) repUi.ShowNotif();
                        }
                        catch { }
                    }
                    RecordDeliveryLogs(msg);
                    if (msg.Amount > 0)
                    {
                        try
                        {
                            MoneyNotification mn = MoneyNotification.instance;
                            if (mn != null) mn.PlayNotif(msg.Amount, msg.Region);
                        }
                        catch { }
                    }
                    Plugin.Logger.LogInfo("[MissionSync] in reward +" + msg.Amount + " region=" + msg.Region);
                    if (!dedicated) SaveGuestProfileNow("mission reward");
                }
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] OnMissionReward: " + ex.Message); }
        }

        private static void RecordDeliveryLogs(MissionRewardMsg msg)
        {
            if (msg.GoodPrefabIndex > 0)
            {
                try
                {
                    MissionLog.instance?.AddToLog(msg.GoodPrefabIndex, msg.DestinationName ?? "",
                        msg.Amount, msg.RepAmount, msg.Region);
                }
                catch { }
            }
            try
            {
                var logs = DayLogs.instance?.dayLogs;
                if (logs != null && msg.Region >= 0 && msg.Region < logs.Length)
                    logs[msg.Region]?.LogMissionDelivery(msg.ExpectedReward, msg.Amount);
            }
            catch { }
        }

        public void SaveGuestProfileNow(string reason)
        {
            try
            {
                if (!SessionGateway.IsDedicatedPlaying && _net.Role == Role.Client && SessionGateway.IsGameplayConnected(_net))
                {
                    CoopProfile.SaveFromGame();
                    Plugin.Logger.LogInfo("[MissionSync] client profile saved: " + reason);
                }
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[MissionSync] SaveGuestProfileNow: " + ex.Message); }
        }

        public void Clear()
        {
            ClearFreight();
            _journalCrew = Guid.Empty;
            _serverBase = _localBase = Array.Empty<MissionEntry>();
            _lastSig = null;
            _checkTimer = 0f;
            _lastDeliverId = 0;
            _suppressLocalPatch = false;
            _pendingDeliveries.Clear();
            _forwardedSlot = -1;
            _forwardedReward = false;
            _crossCrewCargo.Clear();
            _expectedForeignCargoSpawns.Clear();
            _foreignAcceptedCargoIds.Clear();
            MissionText = "—";
        }

        private void RegisterExpectedForeignCargoSpawn(int prefabIndex, int slot, int count)
        {
            if (prefabIndex <= 0 || slot < 0 || slot >= Slots || count <= 0)
                return;
            float now = SafeRealtimeSinceStartup();
            for (int i = _expectedForeignCargoSpawns.Count - 1; i >= 0; i--)
            {
                if (_expectedForeignCargoSpawns[i].ExpiresAtRealtime < now || _expectedForeignCargoSpawns[i].Remaining <= 0)
                    _expectedForeignCargoSpawns.RemoveAt(i);
            }
            _expectedForeignCargoSpawns.Add(new ExpectedForeignCargoSpawn
            {
                PrefabIndex = prefabIndex,
                Slot = slot,
                Remaining = count,
                ExpiresAtRealtime = now + 20f,
            });
        }

        internal bool ShouldAdoptForeignLeaderCargo(int instanceId, int prefabIndex, int missionIndex, Good good)
        {
            if (instanceId > 0 && _foreignAcceptedCargoIds.Contains(instanceId))
                return true;
            if (good != null && good.GetMissionIndex() == missionIndex && good.GetAssignedMission() != null)
                return true;

            float now = SafeRealtimeSinceStartup();
            for (int i = 0; i < _expectedForeignCargoSpawns.Count; i++)
            {
                ExpectedForeignCargoSpawn exp = _expectedForeignCargoSpawns[i];
                if (exp.ExpiresAtRealtime >= now && exp.Remaining > 0 &&
                    exp.PrefabIndex == prefabIndex && exp.Slot == missionIndex)
                {
                    exp.Remaining--;
                    if (instanceId > 0)
                        _foreignAcceptedCargoIds.Add(instanceId);
                    return true;
                }
            }
            return false;
        }

        private static float SafeRealtimeSinceStartup()
        {
            try { return Time.realtimeSinceStartup; }
            catch { return 0f; }
        }

        internal bool IsLeaderInSameCrew()
            => !SessionGateway.IsDedicatedPlaying || IsDedicatedSameCrewAsLeader();

        internal uint? CargoRequester(int instanceId)
            => _crossCrewCargo.TryGetValue(instanceId, out var entry) ? (uint?)entry.RequesterNetId : null;

        internal void OnMissionRegisterGood(Mission mission, GameObject goodObj)
        {
            if (mission == null || goodObj == null || !SessionGateway.IsBubbleLeader(_net)) return;
            if (!_crossCrewMissions.TryGetValue(mission, out CrossCrewCargoEntry entry))
            {
                TrackFreight(mission, goodObj);
                return;
            }
            SaveablePrefab sp = goodObj.GetComponent<SaveablePrefab>();
            if (sp != null && sp.instanceId > 0)
                _crossCrewCargo[sp.instanceId] = entry;
            // This cargo belongs to another crew's journal slot. Clear the leader's local
            // Good.missionIndex immediately so UpdateLookText/PortDude never read the leader's
            // own (or empty) slot, while _crossCrewCargo supplies AuthorRequester & MissionIndex.
            Good g = goodObj.GetComponent<Good>();
            if (g != null) g.RegisterAsMissionless();
            ShipItem item = goodObj.GetComponent<ShipItem>();
            if (item != null)
            {
                try { item.UpdateLookText(); } catch { }
            }
        }

        internal void ForgetCrossCrewCargo(int instanceId)
        {
            if (instanceId > 0) _crossCrewCargo.Remove(instanceId);
        }

        internal bool TryGetCrossCrewCargoSlot(int instanceId, out int slot)
        {
            if (instanceId > 0 && _crossCrewCargo.TryGetValue(instanceId, out CrossCrewCargoEntry entry))
            {
                slot = entry.Slot;
                return true;
            }
            slot = -1;
            return false;
        }

        private static bool IsDedicatedSameCrewAsLeader()
        {
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop != null ? coop.Dedicated : null;
            return ded == null || ded.IsLeaderInSameCrew();
        }

        private bool IsPeerInLeaderCrew(LiteNetLib.NetPeer fromPeer)
        {
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop != null ? coop.Dedicated : null;
            if (ded == null || !ded.IsActive) return true;
            var roster = ded.LatestCrewRoster;
            if (roster == null || roster.CrewMode == 1) return true;
            uint senderNetId = SessionGateway.SenderNetId(_net, fromPeer);
            if (senderNetId == 0u || roster.Members == null) return false;
            for (int i = 0; i < roster.Members.Length; i++)
            {
                var m = roster.Members[i];
                if (m != null && m.Online && m.OnlineNetId == senderNetId)
                    return true;
            }
            return false;
        }

        private void SendCrewMissionSnapshot(
            CrewMissionOp op,
            MissionEntry[] prebuilt = null,
            byte slot = 0,
            int deliveredInc = 0,
            int rewardAmount = 0,
            byte currencyRegion = 0,
            byte repRegion = 0,
            int repAmount = 0,
            bool completed = false,
            Guid freightId = default)
        {
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop != null ? coop.Dedicated : null;
            if (ded == null || ded.State != Runtime.DedicatedClientState.Playing)
                return;
            MissionEntry[] entries = prebuilt;
            string sig = null;
            if (entries == null)
                sig = BuildSignature(EconomyOverhaulCompat.Present && SessionGateway.HasRemoteModFeature(_net, ModFeatures.EconomyOverhaul), out entries);
            if (_journalCrew == Guid.Empty || ded.LatestCrewRoster?.CrewId != _journalCrew) return;
            // Keep the exact server representation for slots Unity did not change.
            // A missing prefab or local rounding must not erase a teammate's mission.
            var next = new List<MissionEntry>(Slots);
            for (int i = 0; i < Slots; i++)
            {
                int before = Array.FindIndex(_localBase, x => x.MissionIndex == i);
                int after = Array.FindIndex(entries, x => x.MissionIndex == i);
                if (before < 0 && after < 0 || before >= 0 && after >= 0 && _localBase[before].Equals(entries[after]))
                {
                    int original = Array.FindIndex(_serverBase, x => x.MissionIndex == i);
                    if (original >= 0) next.Add(_serverBase[original]);
                }
                else if (after >= 0) next.Add(entries[after]);
            }
            var outgoing = next.ToArray();
            ded.Send(new CrewMissionRequestMsg
            {
                SourceCrewId = _journalCrew,
                FreightId = freightId,
                BaseMissions = _serverBase,
                Op = op,
                Missions = outgoing,
                Slot = slot,
                DeliveredIncrement = deliveredInc,
                RewardAmount = rewardAmount,
                CurrencyRegion = currencyRegion,
                RepRegion = repRegion,
                RepAmount = repAmount,
                MissionCompleted = completed,
            }, LiteNetLib.DeliveryMethod.ReliableOrdered);
            _serverBase = outgoing;
            _localBase = entries;
            if (sig != null) _lastSig = sig;
        }
    }

    /// <summary>
    /// Harmony bridge: forward a mission delivery payout to the client. <c>Mission.DeliverGood</c> credits
    /// <c>PlayerGold.currency[destinationPort.region]</c>; we capture the wallet delta around it and send
    /// it. Host-gated inside <see cref="MissionSync.ForwardReward"/>.
    /// </summary>
    public static class MissionPatches
    {
        private sealed class DeliveryState
        {
            public int Region;
            public int CurrencyBefore;
            public int OriginRegion;
            public int DestinationRegion;
            public int OriginRepBefore;
            public int DestinationRepBefore;
            public int GoodPrefabIndex;
            public string DestinationName;
            public int ExpectedReward;
            public int DeliveredBefore, GoodCount;
            public bool PostalLetter;
        }

        internal static bool CreditMissionFenceReady { get; private set; }

        public static void Apply(Harmony harmony)
        {
            bool deliver = TryPatch(harmony, "DeliverGood", nameof(PreDeliver), nameof(PostDeliver));
            bool price = PatchDeadlineRead(harmony, "GetDeliveryPrice");
            bool rep = PatchDeadlineRead(harmony, "GetDeliveryRep");
            bool due = TryPatchMissionMethod(harmony, "GetDueText", Type.EmptyTypes, nameof(NoDueText));
            if (!price || !rep || !due) Plugin.Logger.LogWarning("[MissionPatches] NoDeadline hooks incomplete.");
            bool good = TryPatchCreditCargoDelivery(harmony);
            bool registerGood = TryPatchMissionMethod(harmony, "RegisterGood", new[] { typeof(GameObject) }, nameof(PostRegisterGood));
            // Accept/abandon are host-authoritative: a connected client forwards the request and skips the
            // local effect (which would spawn phantom goods and diverge the journal).
            bool accept = TryPatchStatic(harmony, "AcceptMission", new[] { AccessTools.TypeByName("Mission") }, nameof(PreAcceptMission));
            bool abandon = TryPatchStatic(harmony, "AbandonMission", new[] { typeof(int) }, nameof(PreAbandonMission));
            bool buyGood = TryPatchEconomy(harmony, "BuyGood", nameof(PostEconomyChanged));
            bool sellGood = TryPatchEconomy(harmony, "SellGood", nameof(PostEconomyChanged));
            bool receipt = TryPatchEconomy(harmony, "PrintReceipt", nameof(PostEconomyChanged));
            bool portDude = TryPatchPortDude(harmony);
            CreditMissionFenceReady = deliver && good && accept && portDude;
            BoundFreightReady = CreditMissionFenceReady && registerGood && abandon;
            bool journalUi = TryPatchJournalUi(harmony);
            Plugin.Logger.LogInfo("[MissionPatches] Mission patch: DeliverGood=" + deliver + ", RegisterGood=" + registerGood +
                                  ", Accept=" + accept + ", Abandon=" + abandon + ", BuyGood=" + buyGood +
                                  ", SellGood=" + sellGood + ", PrintReceipt=" + receipt +
                                  ", PortDudeTrigger=" + portDude + ", JournalUi=" + journalUi);
            SailwindCoop.Runtime.PatchHealth.Report("Missions",
                (deliver ? 1 : 0) + (registerGood ? 1 : 0) + (accept ? 1 : 0) + (abandon ? 1 : 0) +
                (buyGood ? 1 : 0) + (sellGood ? 1 : 0) + (receipt ? 1 : 0) +
                (portDude ? 1 : 0) + (journalUi ? 1 : 0), 9);
        }

        internal static bool BoundFreightReady { get; private set; }

        internal static bool RefuseNativeCreditMission()
        {
            if (!SessionGateway.AtomicCargoCredit) return false;
            if (Time.unscaledTime >= _nextCreditNoticeAt)
            {
                _nextCreditNoticeAt = Time.unscaledTime + 4f;
                NotificationUi.instance?.ShowNotification(
                    "Native missions are disabled in this cargo-credit world. Use server-authorized contracts.");
            }
            return true;
        }

        private static float _nextCreditNoticeAt;

        private static bool TryPatchCreditCargoDelivery(Harmony harmony)
        {
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(Good), "Deliver", Type.EmptyTypes);
                if (target == null) return false;
                var prefix = new HarmonyMethod(typeof(MissionPatches), nameof(PreCreditCargoDelivery)) { priority = Priority.First };
                harmony.Patch(target, prefix: prefix);
                return true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] Good.Deliver: " + e.Message); return false; }
        }

        // Good.Deliver clears the tag before invoking Mission.DeliverGood and then
        // destroys its ShipItem, even if a Mission.DeliverGood prefix skipped payout.
        private static bool PreCreditCargoDelivery(Good __instance)
        {
            try
            {
                return !RefuseNativeCreditMission() &&
                    MissionSync.Instance?.BlocksNativeFreightDelivery(__instance) != true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionPatches] PreCreditCargoDelivery: " + e.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
        }

        private static FieldInfo _fPortDudePort;

        private static bool TryPatchPortDude(Harmony harmony)
        {
            try
            {
                var mi = typeof(PortDude).GetMethod("OnTriggerEnter", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                                                    null, new[] { typeof(Collider) }, null);
                _fPortDudePort = typeof(PortDude).GetField("port", BindingFlags.NonPublic | BindingFlags.Instance);
                if (mi == null || _fPortDudePort == null) return false;
                var prefix = new HarmonyMethod(typeof(MissionPatches).GetMethod(nameof(PrePortDudeTrigger), BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(mi, prefix: prefix);
                return true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PortDude.OnTriggerEnter: " + e.Message); return false; }
        }

        private static float _nextStagingNoticeAt;

        // A connected client never runs vanilla delivery; its journal is a read-only mirror.
        private static bool PrePortDudeTrigger(PortDude __instance, Collider other)
        {
            var s = MissionSync.Instance;
            try
            {
                if (SessionGateway.AtomicCargoCredit && other != null && other.CompareTag("Good") &&
                    other.GetComponent<Good>()?.GetAssignedMission() != null && RefuseNativeCreditMission()) return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionPatches] PrePortDudeTrigger credit: " + e.Message);
                return false;
            }
            if (s != null && SessionGateway.IsDedicatedPlaying && !s.IsConnectedClient &&
                other != null && other.CompareTag("Good"))
            {
                try
                {
                    if (s.WitnessReleasedCargo(_fPortDudePort?.GetValue(__instance) as Port, other.GetComponent<ShipItem>()))
                        return false;
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("[MissionPatches] Released cargo: " + e.Message);
                    return false;
                }
            }
            try
            {
                if (other != null && !ItemOwnership.Allowed(other, delivery: true)) return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionPatches] PrePortDudeTrigger ownership: " + e.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
            if (s == null) return true;
            if (!s.IsConnectedClient)
            {
                if (!SessionGateway.IsDedicatedPlaying || other == null || !other.CompareTag("Good")) return true;
                try
                {
                    var port = _fPortDudePort?.GetValue(__instance) as Port;
                    return !s.RequestLeaderDelivery(port, other.GetComponent<Good>());
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("[MissionPatches] Leader hand-in: " + e.Message);
                    return false; // Never fall through to native destruction after a failed intent.
                }
            }
            try
            {
                if (other != null && !other.CompareTag("Player") && other.CompareTag("Good"))
                {
                    if (MissionReworkCompat.HostUsesStaging && !MissionReworkCompat.Ready)
                    {
                        if (Time.unscaledTime >= _nextStagingNoticeAt)
                        {
                            _nextStagingNoticeAt = Time.unscaledTime + 5f;
                            NotificationUi nuiStaging = NotificationUi.instance;
                            if (nuiStaging != null) nuiStaging.ShowNotification("The host uses Mission Rework to deliver cargo.");
                        }
                        return false;
                    }
                    if (!MissionReworkCompat.HostUsesStaging && !MissionReworkCompat.Ready)
                    {
                        var port = _fPortDudePort != null ? _fPortDudePort.GetValue(__instance) as Port : null;
                        var item = other.GetComponent<ShipItem>();
                        if (port != null && item != null && !PostalExpansionCompat.IsLetter(item.GetComponent<SaveablePrefab>()))
                            s.RequestDeliver(item, port.portIndex);
                    }
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PrePortDudeTrigger: " + e.Message); }
            return false;
        }

        private static bool TryPatch(Harmony harmony, string method, string prefixName, string postfixName)
        {
            try
            {
                var t = AccessTools.TypeByName("Mission");
                if (t == null) return false;
                var mi = t.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (mi == null) return false;
                var prefix = new HarmonyMethod(typeof(MissionPatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic));
                var postfix = new HarmonyMethod(typeof(MissionPatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(mi, prefix: prefix, postfix: postfix);
                return true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] " + method + ": " + e.Message); return false; }
        }

        private static bool TryPatchMissionMethod(Harmony harmony, string method, Type[] args, string postfixName)
        {
            try
            {
                var t = AccessTools.TypeByName("Mission");
                if (t == null) return false;
                var mi = t.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, args, null);
                if (mi == null) return false;
                var postfix = new HarmonyMethod(typeof(MissionPatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(mi, postfix: postfix);
                return true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] " + method + ": " + e.Message); return false; }
        }

        // Keep the accepted date intact for journal comparisons and later mode changes.
        private static bool IgnoreDeadline(Mission mission)
        {
            if (!SessionGateway.IsDedicatedPlaying || Runtime.CoopBehaviour.Instance?.Dedicated?.NoMissionDeadline != true ||
                mission == null || mission.goodCount <= 0) return false;
            PostalExpansionCompat.Describe(mission, out byte kind, out _);
            return kind == PostalExpansionCompat.KindNone;
        }

        // Change just the date used by vanilla's late fee. Leave the actual price,
        // rounding, reputation and other mods' reward adjustments alone.
        private static int RewardDueDay(Mission mission) =>
            IgnoreDeadline(mission) ? GameState.day : mission.dueDay;

        private static bool PatchDeadlineRead(Harmony harmony, string method)
        {
            try
            {
                var target = AccessTools.Method(typeof(Mission), method, Type.EmptyTypes);
                harmony.Patch(target, transpiler: new HarmonyMethod(typeof(MissionPatches), nameof(ReplaceDeadlineRead)));
                return true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] " + method + ": " + e.Message); return false; }
        }

        private static IEnumerable<CodeInstruction> ReplaceDeadlineRead(IEnumerable<CodeInstruction> instructions)
        {
            var field = AccessTools.Field(typeof(Mission), nameof(Mission.dueDay));
            var read = AccessTools.Method(typeof(MissionPatches), nameof(RewardDueDay));
            bool found = false;
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == System.Reflection.Emit.OpCodes.Ldfld && Equals(instruction.operand, field))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = read;
                    found = true;
                }
                yield return instruction;
            }
            if (!found) Plugin.Logger.LogWarning("[MissionPatches] Missing native mission deadline read.");
        }

        private static void NoDueText(Mission __instance, ref string __result)
        {
            try { if (IgnoreDeadline(__instance)) __result = "No deadline"; }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] NoDueText: " + e.Message); }
        }

        private static void PostRegisterGood(Mission __instance, GameObject __0)
        {
            try { MissionSync.Instance?.OnMissionRegisterGood(__instance, __0); }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PostRegisterGood: " + e.Message); }
        }

        private static bool TryPatchStatic(Harmony harmony, string method, Type[] args, string prefixName)
        {
            try
            {
                var t = AccessTools.TypeByName("PlayerMissions");
                if (t == null || args == null || args[0] == null) return false;
                var mi = t.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, args, null);
                if (mi == null) return false;
                var prefix = new HarmonyMethod(typeof(MissionPatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(mi, prefix: prefix);
                return true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] " + method + ": " + e.Message); return false; }
        }

        private static bool TryPatchEconomy(Harmony harmony, string method, string postfixName)
        {
            try
            {
                var mi = typeof(EconomyUI).GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (mi == null) return false;
                var postfix = new HarmonyMethod(typeof(MissionPatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(mi, postfix: postfix);
                return true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] EconomyUI." + method + ": " + e.Message); return false; }
        }

        // Return false to skip the local accept/abandon (forwarded to host). Host/offline runs vanilla.
        private static bool PreAcceptMission(Mission mission)
        {
            try
            {
                if (RefuseNativeCreditMission()) return false;
                var s = MissionSync.Instance;
                if (s != null && s.RequestAccept(mission)) return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionPatches] PreAcceptMission: " + e.Message);
                if (SessionGateway.IsDedicatedPlaying) return false;
            }
            return true;
        }

        private static bool PreAbandonMission(int missionIndex)
        {
            try { var s = MissionSync.Instance; if (s != null && s.RequestAbandon(missionIndex)) return false; }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PreAbandonMission: " + e.Message); if (SessionGateway.IsDedicatedPlaying) return false; }
            return true;
        }

        // Capture region + wallet before, so the postfix can forward the delta the payout added.
        private static bool PreDeliver(Mission __instance, out DeliveryState __state)
        {
            __state = null;
            try
            {
                if (RefuseNativeCreditMission() || MissionSync.Instance?.BlocksNativeFreightReward(__instance) == true) return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionPatches] PreDeliver guard: " + e.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
            try
            {
                if (__instance == null || __instance.destinationPort == null) return true;
                bool letter = PostalExpansionCompat.IsLetterMission(__instance);
                int region = letter ? (int)Currency.gold : (int)__instance.destinationPort.region;
                if (PlayerGold.currency == null || region < 0 || region >= PlayerGold.currency.Length) return true;
                var data = __instance.PrepareSaveData();
                int originRegion = __instance.originPort != null ? (int)__instance.originPort.region : -1;
                int destinationRegion = __instance.destinationPort != null ? (int)__instance.destinationPort.region : -1;
                __state = new DeliveryState
                {
                    Region = region,
                    CurrencyBefore = PlayerGold.currency[region],
                    OriginRegion = originRegion,
                    DestinationRegion = destinationRegion,
                    OriginRepBefore = originRegion >= 0 ? PlayerReputation.GetRep(originRegion) : 0,
                    DestinationRepBefore = destinationRegion >= 0 ? PlayerReputation.GetRep(destinationRegion) : 0,
                    GoodPrefabIndex = data.goodPrefabIndex,
                    DestinationName = __instance.destinationPort.GetPortName(),
                    ExpectedReward = data.goodCount > 0 ? data.totalPrice / data.goodCount : 0,
                    DeliveredBefore = __instance.GetDeliveredCount(), GoodCount = data.goodCount,
                    PostalLetter = letter,
                };
            }
            catch { __state = null; }
            return true;
        }

        private static void PostDeliver(Mission __instance, DeliveryState __state)
        {
            try
            {
                if (__state == null) return;
                int delta = PlayerGold.currency[__state.Region] - __state.CurrencyBefore;
                bool confirmedClassicZero = delta == 0 && !__state.PostalLetter && __instance != null &&
                    SessionGateway.IsP2PHost(Runtime.CoopBehaviour.Instance?.Net) &&
                    WalletShare.CompletedNativeDelivery(__state.DeliveredBefore, __instance.GetDeliveredCount(), __state.GoodCount);
                if (delta <= 0 && !__state.PostalLetter && !confirmedClassicZero) return;
                int origin = __state.OriginRegion >= 0 ? PlayerReputation.GetRep(__state.OriginRegion) - __state.OriginRepBefore : 0;
                int destination = __state.DestinationRegion >= 0 ? PlayerReputation.GetRep(__state.DestinationRegion) - __state.DestinationRepBefore : 0;
                MissionSync.Instance?.ForwardReward(new MissionRewardMsg
                {
                    Region = __state.Region,
                    Amount = delta,
                    OriginRegion = __state.OriginRegion,
                    DestinationRegion = __state.DestinationRegion,
                    RepAmount = __state.PostalLetter
                        ? (Math.Abs(origin) >= Math.Abs(destination) ? origin : destination)
                        : Math.Max(0, Math.Max(origin, destination)),
                    GoodPrefabIndex = __state.GoodPrefabIndex,
                    DestinationName = __state.DestinationName,
                    ExpectedReward = __state.ExpectedReward,
                    PostalLetter = __state.PostalLetter,
                    PostalOriginRep = __state.PostalLetter ? origin : 0,
                    PostalDestinationRep = __state.PostalLetter && __state.OriginRegion != __state.DestinationRegion ? destination : 0,
                }, confirmedClassicZero);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PostDeliver: " + e.Message); }
        }

        private static void PostEconomyChanged()
        {
            try { MissionSync.Instance?.SaveGuestProfileNow("economy"); }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PostEconomyChanged: " + e.Message); }
        }

        private static FieldInfo _fMissionUiActive, _fMissionBook, _fMissionList, _fMissionDetails, _fMissionButtons;
        private static FieldInfo _fDetailsUi, _fDetailsCurrentMission;
        private static MethodInfo _mDetailsUpdateTexts;

        private static bool TryPatchJournalUi(Harmony harmony)
        {
            try
            {
                var ml = typeof(MissionListUI);
                _fMissionUiActive = AccessTools.Field(ml, "UIActive");
                _fMissionBook = AccessTools.Field(ml, "book");
                _fMissionList = AccessTools.Field(ml, "list");
                _fMissionDetails = AccessTools.Field(ml, "details");
                _fMissionButtons = AccessTools.Field(ml, "missionButtons");

                var md = typeof(MissionDetailsUI);
                _fDetailsUi = AccessTools.Field(md, "UI");
                _fDetailsCurrentMission = AccessTools.Field(md, "currentMission");
                _mDetailsUpdateTexts = AccessTools.Method(md, "UpdateTexts");

                int patched = 0;
                var enablePort = AccessTools.Method(ml, nameof(MissionListUI.EnablePortMissionUI),
                    new[] { typeof(Mission[]), typeof(Transform), typeof(PortDude) });
                if (enablePort != null)
                {
                    harmony.Patch(enablePort, prefix: new HarmonyMethod(typeof(MissionPatches), nameof(PreEnablePortMissionUI)));
                    patched++;
                }
                var disablePort = AccessTools.Method(ml, nameof(MissionListUI.DisablePortMissionUI));
                if (disablePort != null)
                {
                    harmony.Patch(disablePort, postfix: new HarmonyMethod(typeof(MissionPatches), nameof(PostDisablePortMissionUI)));
                    patched++;
                }
                var setActive = AccessTools.Method(ml, nameof(MissionListUI.SetMenuActive), new[] { typeof(bool) });
                if (setActive != null)
                {
                    harmony.Patch(setActive, postfix: new HarmonyMethod(typeof(MissionPatches), nameof(PostSetMenuActive)));
                    patched++;
                }
                var switchMode = AccessTools.Method(ml, nameof(MissionListUI.SwitchMode), new[] { typeof(MissionListMode) });
                if (switchMode != null)
                {
                    harmony.Patch(switchMode, postfix: new HarmonyMethod(typeof(MissionPatches), nameof(PostSwitchMode)));
                    patched++;
                }
                var extraMenu = AccessTools.Method(typeof(GPButtonExtraMenus), nameof(GPButtonExtraMenus.OnActivate));
                if (extraMenu != null)
                {
                    harmony.Patch(extraMenu, prefix: new HarmonyMethod(typeof(MissionPatches), nameof(PreExtraMenuActivate)));
                    patched++;
                }
                var loadGame = AccessTools.Method(typeof(SaveLoadManager), nameof(SaveLoadManager.LoadGame), new[] { typeof(int) });
                if (loadGame != null)
                {
                    harmony.Patch(loadGame, postfix: new HarmonyMethod(typeof(MissionPatches), nameof(PostLoadGameNormalizeMissions)));
                    patched++;
                }
                return patched == 6;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionPatches] JournalUi: " + e.Message);
                return false;
            }
        }

        internal static void NormalizePlayerMissionArray()
        {
            var src = PlayerMissions.missions;
            if (src != null && src.Length == MissionSync.Slots) return;

            var fixedArr = new Mission[MissionSync.Slots];
            if (src != null)
            {
                int copyDirect = Math.Min(src.Length, MissionSync.Slots);
                for (int i = 0; i < copyDirect; i++)
                {
                    if (src[i] != null)
                    {
                        src[i].missionIndex = i;
                        fixedArr[i] = src[i];
                    }
                }
                for (int i = copyDirect; i < src.Length; i++)
                {
                    if (src[i] == null) continue;
                    for (int k = 0; k < fixedArr.Length; k++)
                    {
                        if (fixedArr[k] == null)
                        {
                            src[i].missionIndex = k;
                            fixedArr[k] = src[i];
                            break;
                        }
                    }
                }
            }
            PlayerMissions.missions = fixedArr;
        }

        internal static bool IsPersonalJournalOpen()
        {
            try
            {
                var ui = MissionListUI.instance;
                if (ui == null || GameState.inPortMissionList) return false;
                bool active = _fMissionUiActive != null && (bool)_fMissionUiActive.GetValue(ui);
                var book = _fMissionBook?.GetValue(ui) as GameObject;
                return active || (book != null && book.activeSelf);
            }
            catch { return false; }
        }

        private static bool SyncPersonalMissionButtons(MissionListUI ui)
        {
            if (ui == null) return false;
            NormalizePlayerMissionArray();
            if (PlayerMissions.missions == null ||
                !(_fMissionButtons?.GetValue(ui) is GPButtonListedMission[] buttons) ||
                PlayerMissions.missions.Length != buttons.Length)
                return false;

            for (int i = 0; i < buttons.Length; i++)
            {
                var btn = buttons[i];
                if (btn == null) continue;
                var m = PlayerMissions.missions[i];
                if (m != null)
                {
                    btn.mission = m;
                    if (btn.text != null) btn.text.text = m.missionName;
                    btn.gameObject.SetActive(true);
                }
                else
                {
                    btn.mission = null;
                    if (btn.text != null) btn.text.text = "";
                    btn.gameObject.SetActive(false);
                }
            }
            return true;
        }

        internal static void RefreshOpenPersonalJournal()
        {
            try
            {
                if (!IsPersonalJournalOpen()) return;
                var ui = MissionListUI.instance;
                if (!SyncPersonalMissionButtons(ui)) return;

                var md = MissionDetailsUI.instance;
                if (md == null) return;
                var detailsObj = _fDetailsUi?.GetValue(md) as GameObject;
                if (detailsObj == null || !detailsObj.activeSelf) return;

                if (_fDetailsCurrentMission?.GetValue(md) is Mission shown && shown.missionIndex >= 0)
                {
                    Mission current = shown.missionIndex < PlayerMissions.missions.Length
                        ? PlayerMissions.missions[shown.missionIndex]
                        : null;
                    if (!SameMissionContract(shown, current))
                    {
                        detailsObj.SetActive(false);
                    }
                    else if (!ReferenceEquals(current, shown))
                    {
                        _fDetailsCurrentMission.SetValue(md, current);
                        _mDetailsUpdateTexts?.Invoke(md, null);
                    }
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] RefreshOpenPersonalJournal: " + e.Message); }
        }

        private static bool SameMissionContract(Mission a, Mission b)
        {
            if (a == null || b == null) return false;
            if (ReferenceEquals(a, b)) return true;
            return a.missionIndex == b.missionIndex &&
                   a.totalPrice == b.totalPrice &&
                   a.goodCount == b.goodCount &&
                   a.originPort == b.originPort &&
                   a.destinationPort == b.destinationPort &&
                   string.Equals(a.missionName, b.missionName, StringComparison.Ordinal);
        }

        private static void ClearMissionButtons(MissionListUI ui)
        {
            if (_fMissionButtons?.GetValue(ui) is GPButtonListedMission[] buttons)
            {
                for (int i = 0; i < buttons.Length; i++)
                {
                    var btn = buttons[i];
                    if (btn == null) continue;
                    btn.mission = null;
                    if (btn.text != null) btn.text.text = "";
                    btn.gameObject.SetActive(false);
                }
            }
        }

        private static void PreEnablePortMissionUI()
        {
            try
            {
                if (PlayerNeedsUI.instance != null && PlayerNeedsUI.instance.IsActive())
                    PlayerNeedsUI.instance.CloseNeedsUI();
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PreEnablePortMissionUI: " + e.Message); }
        }

        private static void PostLoadGameNormalizeMissions()
        {
            try { NormalizePlayerMissionArray(); }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PostLoadGameNormalizeMissions: " + e.Message); }
        }

        private static void PostDisablePortMissionUI(MissionListUI __instance)
        {
            try
            {
                if (__instance == null || GameState.inPortMissionList) return;
                // Port table leaves stale missionButtons and UIActive=true on close; clear both so the personal journal never shows port offers.
                ClearMissionButtons(__instance);
                _fMissionUiActive?.SetValue(__instance, false);
                var book = _fMissionBook?.GetValue(__instance) as GameObject;
                if (book != null) book.SetActive(false);
                var details = _fMissionDetails?.GetValue(__instance) as GameObject;
                if (details != null) details.SetActive(false);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PostDisablePortMissionUI: " + e.Message); }
        }

        private static void PostSetMenuActive(MissionListUI __instance, bool newState)
        {
            try
            {
                if (__instance == null || newState || GameState.inPortMissionList) return;
                bool active = _fMissionUiActive != null && (bool)_fMissionUiActive.GetValue(__instance);
                var book = _fMissionBook?.GetValue(__instance) as GameObject;
                var list = _fMissionList?.GetValue(__instance) as GameObject;
                if (active || (book != null && book.activeSelf) || (list != null && list.activeSelf))
                    __instance.HideUI();
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PostSetMenuActive: " + e.Message); }
        }

        private static void PostSwitchMode(MissionListUI __instance, MissionListMode mode)
        {
            try
            {
                if (__instance == null || GameState.inPortMissionList || mode != MissionListMode.currentMissions) return;
                SyncPersonalMissionButtons(__instance);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionPatches] PostSwitchMode: " + e.Message); }
        }

        private static bool PreExtraMenuActivate(GPButtonExtraMenus __instance)
        {
            try
            {
                if (__instance == null || __instance.type != GPButtonExtraMenus.ExtraMenusType.openMissionList)
                    return true;
                if (!IsPersonalJournalOpen() || PlayerNeedsUI.instance == null)
                    return true;

                __instance.SwitchMaterial(false);
                if (__instance.otherButtons != null)
                {
                    for (int i = 0; i < __instance.otherButtons.Length; i++)
                    {
                        var other = __instance.otherButtons[i];
                        if (other != null)
                            other.SwitchMaterial(other.type == GPButtonExtraMenus.ExtraMenusType.openInventory);
                    }
                }
                PlayerNeedsUI.instance.SwitchToInventory();
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionPatches] PreExtraMenuActivate: " + e.Message);
                return true;
            }
        }
    }
}
