using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private struct HorizonLamp
        {
            public Guid VesselId;
            public uint Generation, SourceBubble, Leader, Epoch, Revision;
            public long OffUntil;
            public Vector3 Pos;
            public bool IsOff;
        }

        // ItemState has the actual light state, but it is not durable in WST. This is intentionally
        // ephemeral presentation, scoped to the current elected source and known item placement.
        private int _horizonVisualPeerCount;
        private readonly Dictionary<uint, HorizonLamp> _horizonLamps = new Dictionary<uint, HorizonLamp>();
        private readonly List<uint> _horizonLampRemove = new List<uint>();
        private readonly List<uint> _horizonLampCandidates = new List<uint>(FarBoatVisualMsg.MaxPoints);
        private const int HorizonLampCacheLimit = 1024;
        private const long HorizonLampOffGraceMs = 3000;
        private long _expireHorizonLampsAt;

        private void ObserveHorizonLamp(ActiveBubble bubble, WorldClientSession leader, ItemStateMsg state)
        {
            uint id = unchecked((uint)state.InstanceId);
            if (!state.LightOn)
            {
                if (_horizonLamps.TryGetValue(id, out HorizonLamp off) && state.Revision >= off.Revision)
                {
                    off.Revision = state.Revision;
                    off.OffUntil = CurrentLogicMs() + HorizonLampOffGraceMs;
                    off.IsOff = true;
                    _horizonLamps[id] = off;
                }
                return;
            }
            if (_horizonLamps.TryGetValue(id, out HorizonLamp prior) && prior.Revision > state.Revision) return;
            if (!state.Sold || state.Frame != CoordFrame.Boat || state.Health <= 0f || !IsFinite(state.Health) ||
                state.HolderNetId != 0u || state.InventorySlot >= 0 || state.CrateId != 0 || state.CargoPort >= 0 ||
                !Database.TryGetVesselByBoatIndex(state.BoatIndex, out VesselRecord vessel) ||
                vessel.IsStored || !Database.Items.TryGetValue(id, out ItemRecord item) ||
                item.Placement != ItemPlacementKind.VesselDeck || item.VesselId != vessel.VesselId ||
                item.ItemRevision > state.Revision || !FarBoatVisualMsg.ValidPoint(item.LocalPos))
            {
                _horizonLamps.Remove(id);
                return;
            }
            long nowMs = CurrentLogicMs();
            ExpireHorizonLamps(nowMs);
            if (_horizonLamps.Count >= HorizonLampCacheLimit && !_horizonLamps.ContainsKey(id)) return;
            _horizonLamps[id] = new HorizonLamp
            {
                VesselId = vessel.VesselId,
                Generation = vessel.Generation,
                Leader = leader.NetId,
                Epoch = bubble.BubbleEpoch,
                Revision = state.Revision,
                SourceBubble = bubble.BubbleId,
                Pos = item.LocalPos,
            };
        }

        private void ExpireHorizonLamps(long nowMs)
        {
            if (nowMs < _expireHorizonLampsAt) return;
            _expireHorizonLampsAt = nowMs + 1000;
            _horizonLampRemove.Clear();
            foreach (var kv in _horizonLamps)
            {
                HorizonLamp lamp = kv.Value;
                if ((lamp.IsOff && nowMs > lamp.OffUntil) ||
                    (!lamp.IsOff && (!Database.Items.TryGetValue(kv.Key, out ItemRecord item) ||
                        item.Health <= 0f || item.Placement != ItemPlacementKind.VesselDeck || item.VesselId != lamp.VesselId)) ||
                    !Clusterer.CurrentBubbles.TryGetValue(lamp.SourceBubble, out ActiveBubble active) ||
                    active.BubbleEpoch != lamp.Epoch || active.LeaderNetId != lamp.Leader)
                    _horizonLampRemove.Add(kv.Key);
            }
            for (int i = 0; i < _horizonLampRemove.Count; i++) _horizonLamps.Remove(_horizonLampRemove[i]);
            _horizonLampRemove.Clear();
        }

        private void RelayHorizonVisual(ActiveBubble source, WorldClientSession sender, FarBoatStateMsg frame, VesselRecord vessel)
        {
            if (_horizonVisualPeerCount <= 0 || _horizonLamps.Count == 0 ||
                frame.Generation == 0u || frame.Tick <= 0 || vessel == null || vessel.Generation != frame.Generation ||
                source.LeaderNetId != sender.NetId) return;
            bool enabledViewer = false;
            foreach (ActiveBubble other in Clusterer.CurrentBubbles.Values)
            {
                if (other.BubbleId == source.BubbleId || !other.HorizonBoatIndices.Contains(frame.BoatIndex)) continue;
                foreach (uint netId in other.MemberNetIds)
                    if (_sessionsByNetId.TryGetValue(netId, out WorldClientSession member) &&
                        member.Stage == PeerJoinStage.Playing && member.Routing.BubbleId == other.BubbleId &&
                        member.SupportsHorizonVisual)
                    { enabledViewer = true; break; }
                if (enabledViewer) break;
            }
            if (!enabledViewer) return;
            long nowMs = CurrentLogicMs();
            ExpireHorizonLamps(nowMs);
            _horizonLampCandidates.Clear();
            bool emitEmpty = false;
            foreach (var kv in _horizonLamps)
            {
                HorizonLamp lamp = kv.Value;
                if (lamp.VesselId != vessel.VesselId || lamp.Generation != frame.Generation ||
                    lamp.Leader != sender.NetId || lamp.Epoch != source.BubbleEpoch ||
                    lamp.SourceBubble != source.BubbleId || (lamp.IsOff && nowMs > lamp.OffUntil)) continue;
                if (lamp.IsOff) { emitEmpty = true; continue; }
                if (!Database.Items.TryGetValue(kv.Key, out ItemRecord item) ||
                    item.Health <= 0f || item.Placement != ItemPlacementKind.VesselDeck || item.VesselId != vessel.VesselId)
                    continue;
                int at = _horizonLampCandidates.BinarySearch(kv.Key);
                if (at < 0) at = ~at;
                if (at >= FarBoatVisualMsg.MaxPoints) continue;
                if (_horizonLampCandidates.Count == FarBoatVisualMsg.MaxPoints)
                    _horizonLampCandidates.RemoveAt(FarBoatVisualMsg.MaxPoints - 1);
                _horizonLampCandidates.Insert(at, kv.Key);
            }

            // No new traffic for ships that emitted no lamp state. Send an explicit empty
            // state briefly after a confirmed off; missing/off-scope messages age out.
            if (_horizonLampCandidates.Count == 0 && !emitEmpty) return;
            var points = new Vector3[_horizonLampCandidates.Count];
            for (int i = 0; i < points.Length; i++) points[i] = _horizonLamps[_horizonLampCandidates[i]].Pos;

            foreach (ActiveBubble other in Clusterer.CurrentBubbles.Values)
            {
                if (other.BubbleId == source.BubbleId || !other.HorizonBoatIndices.Contains(frame.BoatIndex)) continue;
                WorldFanout fanout = default;
                bool created = false;
                foreach (uint netId in other.MemberNetIds)
                    if (_sessionsByNetId.TryGetValue(netId, out WorldClientSession member) &&
                        member.Stage == PeerJoinStage.Playing && member.Routing.BubbleId == other.BubbleId &&
                        member.SupportsHorizonVisual)
                    {
                        if (!created)
                        {
                            fanout = new WorldFanout(_transport, new FarBoatVisualMsg
                            {
                                BoatIndex = frame.BoatIndex, Generation = frame.Generation, Tick = frame.Tick,
                                ReceiverBubble = other.BubbleId, ReceiverEpoch = other.BubbleEpoch, LitPoints = points,
                            });
                            created = true;
                        }
                        fanout.Send(member.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.Unreliable);
                    }
            }
        }
    }
}
