using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>A playing player as responsibility sees them: where they are and who simulates for their group.</summary>
    internal struct ModScopePlayer
    {
        internal uint NetId;
        internal uint LeaderNetId;
        internal Vector3 RealPos;
        internal ModRegistrationRecord[] Mods;
    }

    internal struct ModScopeChange
    {
        internal uint NetId;
        internal uint ModId;
        internal ModStateScope Scope;
        internal string SceneKey;
        internal bool Granted;
    }

    /// <summary>
    /// Names one responsible player for each mod's world state, places and loose items. Groups far apart are
    /// responsible for different places at the same time; nobody leads the whole world.
    /// </summary>
    internal sealed class ModScopeAuthority
    {
        internal const int MaxScenesPerPlayer = 64;

        private struct SceneId : IEquatable<SceneId>
        {
            internal uint ModId;
            internal string Key;

            public bool Equals(SceneId other) => ModId == other.ModId && string.Equals(Key, other.Key, StringComparison.Ordinal);
            public override bool Equals(object obj) => obj is SceneId other && Equals(other);
            public override int GetHashCode() => unchecked(((int)ModId * 397) ^ StringComparer.Ordinal.GetHashCode(Key));
        }

        private sealed class Place
        {
            internal Vector3 RealPos;
            internal uint Owner;
            internal readonly HashSet<uint> Visitors = new HashSet<uint>();
        }

        private sealed class Executor
        {
            internal uint Owner;
            internal readonly HashSet<uint> Ready = new HashSet<uint>();
        }

        private readonly Dictionary<uint, Executor> _executors = new Dictionary<uint, Executor>();
        private readonly Dictionary<SceneId, Place> _places = new Dictionary<SceneId, Place>();
        private readonly Dictionary<uint, ModScopePlayer> _players = new Dictionary<uint, ModScopePlayer>();

        internal void SetExecutorReady(uint modId, uint netId, bool ready)
        {
            if (modId == 0u || netId == 0u) return;
            if (!_executors.TryGetValue(modId, out Executor e))
            {
                if (!ready) return;
                _executors[modId] = e = new Executor();
            }
            if (ready) e.Ready.Add(netId); else e.Ready.Remove(netId);
        }

        internal bool RequestScene(uint modId, uint netId, string sceneKey, Vector3 realPos, bool acquire)
        {
            string key = ModIdHasher.SanitizeSceneKey(sceneKey);
            if (modId == 0u || netId == 0u || key.Length == 0) return false;
            var id = new SceneId { ModId = modId, Key = key };
            _places.TryGetValue(id, out Place place);
            if (!acquire) return place != null && place.Visitors.Remove(netId);
            if (place != null && place.Visitors.Contains(netId)) return true;
            int held = 0;
            foreach (Place p in _places.Values)
                if (p.Visitors.Contains(netId)) held++;
            if (held >= MaxScenesPerPlayer) return false;
            // The first visitor names the position. It stays the same until the last one leaves.
            if (place == null) _places[id] = place = new Place { RealPos = realPos };
            else if (place.Visitors.Count == 0) place.RealPos = realPos;
            place.Visitors.Add(netId);
            return true;
        }

        /// <summary>The responsible NetId, or 0 for nobody. The position matters only for a loose item.</summary>
        internal uint AuthorityFor(uint modId, ModStateScope scope, string sceneKey, Vector3 itemRealPos)
        {
            switch (scope)
            {
                case ModStateScope.Global:
                    return _executors.TryGetValue(modId, out Executor e) ? e.Owner : 0u;
                case ModStateScope.Scene:
                    return _places.TryGetValue(new SceneId { ModId = modId, Key = ModIdHasher.SanitizeSceneKey(sceneKey) }, out Place p) ? p.Owner : 0u;
                case ModStateScope.Item:
                    return NearestLeader(modId, itemRealPos);
                default:
                    return 0u;
            }
        }

        internal readonly ModItemScopeSubscriptions Items = new ModItemScopeSubscriptions();

        internal void RemovePeer(uint netId)
        {
            Items.RemovePeer(netId);
            foreach (Executor e in _executors.Values)
            {
                e.Ready.Remove(netId);
                if (e.Owner == netId) e.Owner = 0u;
            }
            foreach (Place p in _places.Values)
            {
                p.Visitors.Remove(netId);
                if (p.Owner == netId) p.Owner = 0u;
            }
            _players.Remove(netId);
        }

        /// <summary>Reassigns after the groups were recalculated. The returned list revokes before it grants.</summary>
        internal List<ModScopeChange> Step(List<ModScopePlayer> players)
        {
            _players.Clear();
            foreach (ModScopePlayer p in players) _players[p.NetId] = p;
            var changes = new List<ModScopeChange>();

            foreach (KeyValuePair<uint, Executor> kv in _executors)
            {
                Executor e = kv.Value;
                uint next = e.Ready.Contains(e.Owner) && Runs(e.Owner, kv.Key) ? e.Owner : 0u;
                if (next == 0u)
                    foreach (uint netId in e.Ready)
                        if ((next == 0u || netId < next) && Runs(netId, kv.Key)) next = netId;
                Change(changes, kv.Key, ModStateScope.Global, "", ref e.Owner, next);
            }

            List<SceneId> empty = null;
            foreach (KeyValuePair<SceneId, Place> kv in _places)
            {
                Place p = kv.Value;
                uint next = 0u;
                if (p.Visitors.Count > 0)
                {
                    next = LeaderOfGroupStillNear(kv.Key.ModId, p);
                    if (next == 0u) next = NearestLeader(kv.Key.ModId, p.RealPos);
                }
                else (empty ?? (empty = new List<SceneId>())).Add(kv.Key);
                Change(changes, kv.Key.ModId, ModStateScope.Scene, kv.Key.Key, ref p.Owner, next);
            }
            if (empty != null)
                foreach (SceneId id in empty) _places.Remove(id);
            return changes;
        }

        private static void Change(List<ModScopeChange> changes, uint modId, ModStateScope scope, string sceneKey, ref uint owner, uint next)
        {
            if (owner == next) return;
            if (owner != 0u) changes.Add(new ModScopeChange { NetId = owner, ModId = modId, Scope = scope, SceneKey = sceneKey });
            if (next != 0u) changes.Add(new ModScopeChange { NetId = next, ModId = modId, Scope = scope, SceneKey = sceneKey, Granted = true });
            owner = next;
        }

        private bool Runs(uint netId, uint modId) =>
            _players.TryGetValue(netId, out ModScopePlayer p) && ModScopeWire.IsScopeAware(p.Mods, modId);

        private uint LeaderOfGroupStillNear(uint modId, Place place)
        {
            if (!_players.TryGetValue(place.Owner, out ModScopePlayer owner) || !Runs(owner.LeaderNetId, modId)) return 0u;
            foreach (ModScopePlayer p in _players.Values)
                if (p.LeaderNetId == owner.LeaderNetId && Distance2(p.RealPos, place.RealPos) <= RangeSquared) return owner.LeaderNetId;
            return 0u;
        }

        private uint NearestLeader(uint modId, Vector3 realPos)
        {
            uint best = 0u;
            float bestDistance = RangeSquared;
            foreach (ModScopePlayer p in _players.Values)
            {
                float d = Distance2(p.RealPos, realPos);
                if ((d < bestDistance || d == bestDistance && (best == 0u || p.LeaderNetId < best)) && Runs(p.LeaderNetId, modId))
                {
                    best = p.LeaderNetId;
                    bestDistance = d;
                }
            }
            return best;
        }

        private const float RangeSquared = BubbleClusterer.SplitMeters * BubbleClusterer.SplitMeters;

        private static float Distance2(Vector3 a, Vector3 b)
        {
            float x = a.x - b.x, z = a.z - b.z;
            return x * x + z * z;
        }
    }

    public sealed partial class WorldServerHost
    {
        private readonly ModScopeAuthority _modScopes = new ModScopeAuthority();

        /// <summary>Handles subtypes 103 and 104. Returns false for every other envelope.</summary>
        private bool TryHandleModScopeEnvelope(WorldClientSession session, BubbleControlEnvelopeMsg env)
        {
            if (env.SubType == (ushort)ModBubbleControlSubType.SceneAuthorityRequest)
            {
                if (session == null || session.Stage != PeerJoinStage.Playing) return true;
                if (ModItemScopeFrame.TryRead(env.Payload, true, out var item))
                {
                    if (item.View.Actor == session.NetId && item.View.Join.Equals(session.ScopedJoin))
                        _modScopes.Items.Receive(item, _modItemClock.ElapsedMilliseconds, TryReadModItemLife, SendModItemProof);
                    return true;
                }
                if (ModScopeWire.TryReadSceneRequest(env.Payload, out uint modId, out string key, out float x, out float y, out float z, out bool acquire) &&
                    HasModId(session.ModApis, modId))
                    _modScopes.RequestScene(modId, session.NetId, key, new Vector3(x, y, z), acquire);
                return true;
            }
            if (env.SubType == (ushort)ModBubbleControlSubType.WorldExecutorReady)
            {
                if (session == null || session.Stage != PeerJoinStage.Playing) return true;
                if (ModScopeWire.TryReadExecutorReady(env.Payload, out uint modId, out bool ready) && HasModId(session.ModApis, modId))
                    _modScopes.SetExecutorReady(modId, session.NetId, ready);
                return true;
            }
            return false;
        }

        // Runs with clustering, so responsibility never outlives the group it came from.
        private void StepModScopes()
        {
            var players = new List<ModScopePlayer>(_sessionsByNetId.Count);
            foreach (WorldClientSession s in _sessionsByNetId.Values)
                if (s.Stage == PeerJoinStage.Playing && s.NetId != 0u && Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId, out ActiveBubble bubble))
                    players.Add(new ModScopePlayer { NetId = s.NetId, LeaderNetId = bubble.LeaderNetId, RealPos = s.Routing.RealPos, Mods = s.ModApis });
            foreach (ModScopeChange change in _modScopes.Step(players))
                if (_sessionsByNetId.TryGetValue(change.NetId, out WorldClientSession target))
                    _transport.SendToPeer(target.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                        ModScopeWire.WriteAuthorityChanged(change.ModId, change.Scope, change.SceneKey, change.Granted));
            _modScopes.Items.Step(_modItemClock.ElapsedMilliseconds, TryReadModItemLife, SendModItemProof);
        }

        /// <summary>The player responsible for a key right now, or 0 for nobody.</summary>
        internal uint ModAuthorityFor(ModStateKey key)
        {
            switch (key.Scope)
            {
                case ModStateScope.Player:
                    return _onlineSessionByPlayerId.TryGetValue(key.EntityGuid, out uint sid) &&
                        _sessionsById.TryGetValue(sid, out WorldClientSession self) ? self.NetId : 0u;
                case ModStateScope.Vessel:
                    return Database.Vessels.TryGetValue(key.EntityGuid, out VesselRecord vessel) ? SimulatingLeader(vessel.BoatIndex) : 0u;
                case ModStateScope.Item:
                    return ItemAuthority(key.ModId, key.EntityUInt);
                default:
                    return _modScopes.AuthorityFor(key.ModId, key.Scope, key.EntitySceneKey, Vector3.zero);
            }
        }

        private uint SimulatingLeader(ushort boatIndex)
        {
            if (boatIndex != 0)
                foreach (ActiveBubble b in Clusterer.CurrentBubbles.Values)
                    if (b.SimulatedBoatIndices.Contains(boatIndex)) return b.LeaderNetId;
            return 0u;
        }

        private uint ItemAuthority(uint modId, uint itemId, bool shoreOnly = false)
        {
            if (ModApi == null || !ModApi.TryResolveItemContext(itemId, out _, out ushort boatIndex, out Guid holder)) return 0u;
            if (shoreOnly && (holder != Guid.Empty || boatIndex != 0)) return 0u;
            if (holder != Guid.Empty && modId == GalleyScopedItem.ModId && Database.Items.TryGetValue(itemId, out var direct) &&
                (direct.Placement == ItemPlacementKind.PlayerHand || direct.Placement == ItemPlacementKind.PlayerBelt))
                return _onlineSessionByPlayerId.TryGetValue(holder, out uint ownId) && _sessionsById.TryGetValue(ownId, out var owner) && owner.Stage == PeerJoinStage.Playing ? owner.NetId : 0u;
            if (holder != Guid.Empty)
                return _onlineSessionByPlayerId.TryGetValue(holder, out uint sid) && _sessionsById.TryGetValue(sid, out WorldClientSession s) &&
                    Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId, out ActiveBubble group) ? group.LeaderNetId : 0u;
            if (boatIndex != 0) return SimulatingLeader(boatIndex);
            ItemRecord root = Database.Items[itemId];
            for (int depth = 0; depth < 16 && root.ParentItemId != 0u && root.Placement != ItemPlacementKind.WorldShore; depth++)
                if (!Database.Items.TryGetValue(root.ParentItemId, out root)) return 0u;
            return TryGetCargoCarrierShoreAnchor(root, out Vector3 at) ? _modScopes.AuthorityFor(modId, ModStateScope.Item, "", at) : 0u;
        }
    }
}
