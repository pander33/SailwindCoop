using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        private uint AllocateSeaLifeServerId()
        {
            while (_nextSeaLifeServerId == 0u || _seaLife.ContainsKey(_nextSeaLifeServerId))
            {
                _nextSeaLifeServerId++;
                if (_nextSeaLifeServerId == 0u) _nextSeaLifeServerId = 1u;
            }
            uint id = _nextSeaLifeServerId++;
            if (_nextSeaLifeServerId == 0u) _nextSeaLifeServerId = 1u;
            return id;
        }

        private void DropSeaLifeSourceMappingsForOwner(uint ownerNetId)
        {
            if (_seaLifeIdBySource.Count == 0) return;
            var stale = new List<SeaLifeSourceKey>();
            foreach (var key in _seaLifeIdBySource.Keys)
                if (key.OwnerNetId == ownerNetId)
                    stale.Add(key);
            for (int i = 0; i < stale.Count; i++)
                _seaLifeIdBySource.Remove(stale[i]);
        }

        private static void EmitSeaLifeDespawnForBubble(
            uint serverId,
            uint bubbleId,
            uint excludeOwnerNetId,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers,
            IReadOnlyDictionary<uint, uint> prevBubbleByNetId)
        {
            if (serverId == 0u || bubbleId == 0u || transport == null || activePeers == null)
                return;
            var despawn = new SeaLifeMsg { Action = SeaLifeAction.Despawn, DespawnId = serverId };
            byte channel = PeerExt.ChannelFor(despawn.Type);
            for (int i = 0; i < activePeers.Count; i++)
            {
                ModCompatSenderContext p = activePeers[i];
                if (p == null || !p.IsPlaying || p.SessionId == 0u || p.NetId == excludeOwnerNetId)
                    continue;
                if ((p.ModFeatures & ModFeatures.SeaLife) == 0)
                    continue;
                bool inBubble = p.BubbleId == bubbleId;
                bool departedBubble = !inBubble && prevBubbleByNetId != null &&
                    prevBubbleByNetId.TryGetValue(p.NetId, out uint prevB) && prevB == bubbleId;
                if (inBubble || departedBubble)
                    transport.SendToPeer(p.SessionId, channel, DeliveryMethod.ReliableOrdered, despawn);
            }
        }

        private static void EmitSeaLifeSpawnForMigratedEntry(
            SeaLifeStoredEntry entry,
            uint oldBubbleId,
            uint newBubbleId,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers,
            IReadOnlyDictionary<uint, uint> prevBubbleByNetId)
        {
            if (entry == null || newBubbleId == 0u || transport == null || activePeers == null)
                return;
            var spawn = new SeaLifeMsg
            {
                Action = SeaLifeAction.Spawn,
                Tick = entry.Tick,
                Prefab = entry.Prefab,
                Scale = entry.Scale,
                Male = entry.Male,
                Spawn = entry.Pose,
            };
            byte channel = PeerExt.ChannelFor(spawn.Type);
            for (int i = 0; i < activePeers.Count; i++)
            {
                ModCompatSenderContext p = activePeers[i];
                if (p == null || !p.IsPlaying || p.SessionId == 0u || p.NetId == entry.OwnerNetId)
                    continue;
                if (p.BubbleId != newBubbleId || (p.ModFeatures & ModFeatures.SeaLife) == 0)
                    continue;
                bool wasInOldBubble = oldBubbleId != 0u && prevBubbleByNetId != null &&
                    prevBubbleByNetId.TryGetValue(p.NetId, out uint prevB) && prevB == oldBubbleId;
                if (!wasInOldBubble)
                    transport.SendToPeer(p.SessionId, channel, DeliveryMethod.ReliableOrdered, spawn);
            }
        }

        private bool RemoveSeaLifeEntry(uint serverId)
        {
            if (!_seaLife.TryGetValue(serverId, out SeaLifeStoredEntry entry))
                return false;
            _seaLife.Remove(serverId);
            var key = new SeaLifeSourceKey(entry.OwnerNetId, entry.RawId);
            if (entry != null && entry.OwnerNetId != 0u && entry.RawId != 0u &&
                _seaLifeIdBySource.TryGetValue(key, out uint mapped) &&
                mapped == serverId)
            {
                _seaLifeIdBySource.Remove(key);
            }
            return true;
        }

        private int CountSeaLifeInBubble(uint bubbleId)
        {
            int count = 0;
            foreach (var entry in _seaLife.Values)
                if (entry != null && entry.BubbleId == bubbleId)
                    count++;
            return count;
        }

        private bool HandleSeaLife(SeaLifeMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || sender.BubbleId == 0u || (sender.ModFeatures & ModFeatures.SeaLife) == 0)
                return false;

            switch (msg.Action)
            {
                case SeaLifeAction.Spawn:
                {
                    if (msg.Spawn.Id == 0u || string.IsNullOrEmpty(msg.Prefab) || msg.Prefab.Length > 64 ||
                        !IsFinite(msg.Scale) || !IsSeaLifePoseValid(msg.Spawn))
                        return false;
                    var sourceKey = new SeaLifeSourceKey(sender.NetId, msg.Spawn.Id);
                    if (!_seaLifeIdBySource.TryGetValue(sourceKey, out uint serverId) || serverId == 0u)
                    {
                        if (CountSeaLifeInBubble(sender.BubbleId) >= MaxSeaLifePerBubble || _seaLife.Count >= MaxSeaLifeGlobal)
                            return false;
                        serverId = AllocateSeaLifeServerId();
                        _seaLifeIdBySource[sourceKey] = serverId;
                    }
                    else if (_seaLife.TryGetValue(serverId, out var previous) && previous.BubbleId != sender.BubbleId)
                    {
                        // Only the topology callback can move an existing id and retire old observers.
                        return false;
                    }

                    SeaLifePose remappedPose = msg.Spawn;
                    remappedPose.Id = serverId;
                    _seaLife[serverId] = new SeaLifeStoredEntry
                    {
                        OwnerNetId = sender.NetId,
                        RawId = msg.Spawn.Id,
                        BubbleId = sender.BubbleId,
                        Tick = msg.Tick,
                        Prefab = msg.Prefab,
                        Scale = msg.Scale,
                        Male = msg.Male,
                        Pose = remappedPose,
                    };
                    SaveSeaLife();
                    BroadcastInBubble(transport, peers, sender, ModFeatures.SeaLife, new SeaLifeMsg
                    {
                        Action = SeaLifeAction.Spawn,
                        Tick = msg.Tick,
                        Prefab = msg.Prefab,
                        Scale = msg.Scale,
                        Male = msg.Male,
                        Spawn = remappedPose,
                    });
                    return true;
                }

                case SeaLifeAction.Poses:
                {
                    if (msg.Poses == null || msg.Poses.Length > SeaLifeMsg.PosesPerPacket) return false;
                    var remappedPoses = new List<SeaLifePose>(msg.Poses.Length);
                    for (int i = 0; i < msg.Poses.Length; i++)
                    {
                        SeaLifePose p = msg.Poses[i];
                        if (!IsSeaLifePoseValid(p)) return false;
                        if (_seaLifeIdBySource.TryGetValue(new SeaLifeSourceKey(sender.NetId, p.Id), out uint serverId) &&
                            _seaLife.TryGetValue(serverId, out SeaLifeStoredEntry existing) && existing.BubbleId == sender.BubbleId &&
                            msg.Tick >= existing.Tick)
                        {
                            p.Id = serverId;
                            existing.Tick = msg.Tick;
                            existing.Pose = p;
                            remappedPoses.Add(p);
                        }
                    }
                    if (remappedPoses.Count > 0)
                    {
                        BroadcastInBubble(transport, peers, sender, ModFeatures.SeaLife, new SeaLifeMsg
                        {
                            Action = SeaLifeAction.Poses,
                            Tick = msg.Tick,
                            Poses = remappedPoses.ToArray(),
                        }, DeliveryMethod.Unreliable);
                    }
                    return true;
                }

                case SeaLifeAction.Despawn:
                {
                    if (msg.DespawnId == 0u) return false;
                    var sourceKey = new SeaLifeSourceKey(sender.NetId, msg.DespawnId);
                    if (_seaLifeIdBySource.TryGetValue(sourceKey, out uint serverId))
                    {
                        _seaLifeIdBySource.Remove(sourceKey);
                        if (RemoveSeaLifeEntry(serverId))
                            SaveSeaLife();
                        BroadcastInBubble(transport, peers, sender, ModFeatures.SeaLife, new SeaLifeMsg
                        {
                            Action = SeaLifeAction.Despawn,
                            DespawnId = serverId,
                        });
                    }
                    return true;
                }

                default:
                    return false;
            }
        }


        private static LeopardStateMsg StampLeopardCutterOutput(LeopardShipState state, ModCompatSenderContext sender, LeopardStateMsg msg)
        {
            var output = CloneLeopard(msg);
            output.ReadyMask = LeopardCutterOrder.NextWireTick(sender.LeopardServerTick, ref state.CutterOutputTick);
            return output;
        }

        private bool HandleLeopard(LeopardStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.Leopard) == 0) return false;
            if (!IsFinite(msg.X) || !IsFinite(msg.Y) || !IsFinite(msg.Z) ||
                !IsFinite(msg.Rx) || !IsFinite(msg.Ry) || !IsFinite(msg.Rz) || !IsFinite(msg.Rw))
                return false;

            switch (msg.Kind)
            {
                case LeopardEventKind.Bell:
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;

                case LeopardEventKind.GunportToggle:
                case LeopardEventKind.CarriageReq:
                case LeopardEventKind.CannonFireReq:
                case LeopardEventKind.CannonFireAllReq:
                case LeopardEventKind.CutterLaunchReq:
                case LeopardEventKind.CutterHoistReq:
                case LeopardEventKind.OarInput:
                    if (sender.IsBubbleLeader) return true;
                    var leader = CurrentOptionalModLeader(peers, sender, ModFeatures.Leopard);
                    if (transport == null || leader == null) return false;
                    SendToResolvedLeader(transport, leader, sender, msg);
                    return true;

                case LeopardEventKind.GunportState:
                {
                    if (!sender.IsBubbleLeader) return false;
                    LeopardShipState state = GetOrCreateLeopardShipState(msg.BoatIndex);
                    state.Gunports[msg.Index] = msg.Flag;
                    SaveLeopard();
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;
                }

                case LeopardEventKind.CutterState:
                {
                    if (!sender.IsBubbleLeader) return false;
                    LeopardShipState state = GetOrCreateLeopardShipState(msg.BoatIndex);
                    if (msg.Index == 1 && msg.Flag)
                    {
                        if (state.Cutter == null || !state.Cutter.Flag) return false;
                        if (!state.SameCutterProducer(sender))
                        {
                            // A pre-stamp client can keep the same active cutter through a renewed grant
                            // on the same connection. It cannot infer a launch or inherit another producer.
                            if (state.Cutter.ReadyMask != 0 || !state.SameCutterConnection(sender)) return false;
                            state.CutterProducerTransfer = sender.LeopardLeaseTransfer;
                        }
                        if (!state.CutterOrder.AcceptPose(msg.ReadyMask)) return false;
                        // Update only the pose of the admitted active cutter, not its lifecycle.
                        state.Cutter.X = msg.X; state.Cutter.Y = msg.Y; state.Cutter.Z = msg.Z;
                        state.Cutter.Rx = msg.Rx; state.Cutter.Ry = msg.Ry; state.Cutter.Rz = msg.Rz; state.Cutter.Rw = msg.Rw;
                        BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard,
                            StampLeopardCutterOutput(state, sender, msg), DeliveryMethod.Unreliable);
                        return true;
                    }
                    if (msg.Index != 0 || msg.ReadyMask > long.MaxValue) return false;
                    state.ObserveCutterProducer(sender);
                    if (!state.CutterOrder.ApplyTransition(msg.Flag, msg.ReadyMask)) return false;
                    state.Cutter = CloneLeopard(msg);
                    SaveLeopard();
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, StampLeopardCutterOutput(state, sender, msg));
                    return true;
                }

                case LeopardEventKind.Snapshot:
                {
                    if (!sender.IsBubbleLeader) return false;
                    LeopardShipState state = GetOrCreateLeopardShipState(msg.BoatIndex);
                    state.ObserveCutterProducer(sender);
                    state.Snapshot = CloneLeopard(msg);
                    state.Gunports[0] = (msg.Index & 1) != 0;
                    state.Gunports[1] = (msg.Index & 2) != 0;
                    state.Gunports[2] = (msg.Index & 4) != 0;
                    bool changedCutter = state.CutterOrder.ApplySnapshot(msg.Flag) || state.Cutter == null;
                    if (changedCutter)
                    {
                        state.Cutter = new LeopardStateMsg
                        {
                            Kind = LeopardEventKind.CutterState,
                            Flag = msg.Flag,
                            X = msg.X,
                            Y = msg.Y,
                            Z = msg.Z,
                            Rx = msg.Rx,
                            Ry = msg.Ry,
                            Rz = msg.Rz,
                            Rw = msg.Rw,
                            BoatIndex = msg.BoatIndex,
                        };
                    }
                    SaveLeopard();
                    if (changedCutter)
                        BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, StampLeopardCutterOutput(state, sender, state.Cutter));
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;
                }

                case LeopardEventKind.CarriageMove:
                {
                    if (!sender.IsBubbleLeader) return false;
                    LeopardShipState state = GetOrCreateLeopardShipState(msg.BoatIndex);
                    if (state.Snapshot == null)
                        state.Snapshot = new LeopardStateMsg { Kind = LeopardEventKind.Snapshot, BoatIndex = msg.BoatIndex };
                    if (msg.Index < 64)
                    {
                        ulong bit = 1UL << msg.Index;
                        if (msg.Flag) state.Snapshot.ReadyMask |= bit;
                        else state.Snapshot.ReadyMask &= ~bit;
                    }
                    SaveLeopard();
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;
                }

                case LeopardEventKind.CannonFired:
                {
                    if (!sender.IsBubbleLeader) return false;
                    // HMS Leopard CannonController.Fire()/Recoil() leaves cannon.ready == true until
                    // CarriageController.Pull() stows it (CarriageMove with Flag = false).
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;
                }

                case LeopardEventKind.OarState:
                    if (!sender.IsBubbleLeader) return false;
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;

                default:
                    return false;
            }
        }

        private bool HandleClimate(ClimateStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (_primaryEconomyNetId == 0 || !IsEconomyAuthoritySender(sender) || (sender.ModFeatures & ModFeatures.Climate) == 0)
                return false;
            if (!(HasDormantClimate || _db.Sidecars.ContainsKey(ClimateRevisionSidecar) || StableSidecarRoom(SidecarClimate)) || msg.Day != _db.GameDay || msg.Day < 0 || msg.Tick < 0 || msg.Cells == null || msg.PressureSystems == null ||
                msg.Cells.Length > byte.MaxValue || msg.PressureSystems.Length > byte.MaxValue)
                return false;

            for (int i = 0; i < msg.Cells.Length; i++)
            {
                ClimateCellState c = msg.Cells[i];
                if (!IsFinite(c.Origin.x) || !IsFinite(c.Origin.y) ||
                    !IsFinite(c.Velocity.x) || !IsFinite(c.Velocity.y) ||
                    !IsFinite(c.Radius) || !IsFinite(c.Intensity) || !IsFinite(c.MoistureDelta))
                    return false;
            }
            for (int i = 0; i < msg.PressureSystems.Length; i++)
                if (!IsFinite(msg.PressureSystems[i])) return false;

            // Uptime orders observations only within this connection/authority tenure.
            // A re-elected simulator or restarted process is free to start its clock at zero.
            if (_climateRevision == long.MaxValue) return false;
            if ((sender.ModFeatures & ClimateStateMsg.LeaseFeature)==ClimateStateMsg.LeaseFeature)
            {
                if (msg.LeaseOp!=2 || _climateSession!=sender.SessionId || _climateEpoch!=_db.WorldEpoch ||
                    msg.WriterLease!=_climateLease || msg.WriterLease==0 || msg.Tick<=_climateWriterTick) return false;
                _climateWriterTick=msg.Tick;
            }
            else
            {
                // Older p149 clients do not echo a grant. They keep working, but cannot distinguish
                // an unseen old-tenure packet from a fresh one on the same socket and numbered day.
                if (msg.LeaseOp!=0 || msg.WriterLease!=0) return false;
                if (_legacyClimateTicks.TryGetValue(sender.NetId,out var last) && last.Session==sender.SessionId &&
                    last.World==_db.WorldEpoch && msg.Tick<=last.Tick) return false;
                _legacyClimateTicks[sender.NetId]=new ClimateWatermark { Session=sender.SessionId, World=_db.WorldEpoch, Tick=msg.Tick };
            }
            _climateState = CloneClimate(msg);
            _climateState.Tick = ++_climateRevision;
            SaveClimate(); // replace the retired marker in the same slot
            Broadcast(transport, peers, sender.NetId, ModFeatures.Climate, _climateState);
            return true;
        }


        private bool HandleEncounter(EncounterStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || sender.BubbleId == 0u || (sender.ModFeatures & ModFeatures.RandomEncounters) == 0)
                return false;
            if (!IsFinite(msg.FloatArg) || !IsFinite(msg.X) || !IsFinite(msg.Y) || !IsFinite(msg.Z) ||
                !IsFinite(msg.Rx) || !IsFinite(msg.Ry) || !IsFinite(msg.Rz) || !IsFinite(msg.Rw))
                return false;

            switch (msg.Kind)
            {
                case EncounterSyncKind.ClearAll:
                {
                    _encountersByBubble.Remove(sender.BubbleId);
                    _encounterSpawns.RemoveAll(e => e.BubbleId == sender.BubbleId);
                    break;
                }
                case EncounterSyncKind.DenseFog:
                {
                    EncounterBubbleState enc = GetOrCreateEncounterState(sender.BubbleId);
                    enc.Fog = msg.Flag ? CloneEncounter(msg) : null;
                    break;
                }
                case EncounterSyncKind.FishingBonanza:
                {
                    EncounterBubbleState enc = GetOrCreateEncounterState(sender.BubbleId);
                    enc.Bonanza = msg.Flag ? CloneEncounter(msg) : null;
                    break;
                }
                case EncounterSyncKind.IntenseStorm:
                {
                    if (msg.Index > 2) return false;
                    EncounterBubbleState enc = GetOrCreateEncounterState(sender.BubbleId);
                    enc.Storm = msg.Index > 0 ? CloneEncounter(msg) : null;
                    break;
                }
                case EncounterSyncKind.WreckageSpawn:
                    if (!GetOrCreateEncounterState(sender.BubbleId).Wreckage.Add(CloneEncounter(msg), 0, null)) return true;
                    break;
                case EncounterSyncKind.WhaleRetired:
                    _encounterSpawns.RemoveAll(e => e.BubbleId == sender.BubbleId && e.Msg.Index == msg.Index);
                    break;
                case EncounterSyncKind.WhaleSpawn:
                    // The whale entrance sound is an edge, not part of a late join snapshot.
                    if (msg.Flag && msg.Index == 255) break;
                    // Retain independently reused whale slots per bubble; one bubble cannot evict another's whales.
                    int bubbleWhales = 0;
                    int oldestInBubble = -1;
                    for (int i = 0; i < _encounterSpawns.Count; i++)
                    {
                        var entry = _encounterSpawns[i];
                        if (entry.BubbleId != sender.BubbleId) continue;
                        if (entry.Msg.Index == msg.Index)
                        {
                            _encounterSpawns.RemoveAt(i);
                            i--;
                            continue;
                        }
                        if (oldestInBubble < 0) oldestInBubble = i;
                        bubbleWhales++;
                    }
                    if (bubbleWhales >= MaxWhalesPerBubble && oldestInBubble >= 0)
                        _encounterSpawns.RemoveAt(oldestInBubble);
                    else if (_encounterSpawns.Count >= MaxWhalesGlobal)
                        _encounterSpawns.RemoveAt(0);
                    _encounterSpawns.Add(new EncounterStoredEntry { BubbleId = sender.BubbleId, Msg = CloneEncounter(msg) });
                    break;
                default:
                    return false;
            }

            BroadcastInBubble(transport, peers, sender, ModFeatures.RandomEncounters, msg);
            return true;
        }

        private bool HandleFishingBoats(FishingBoatStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.BetterNpcBoats) == 0 ||
                msg.Boats == null || msg.Boats.Length > FishingBoatStateMsg.MaxBoats)
                return false;

            for (int i = 0; i < msg.Boats.Length; i++)
            {
                FishingBoatEntry b = msg.Boats[i];
                if (b == null || !IsFinite(b.RealPos) || !IsFinite(b.RealVel) || !IsFinite(b.Rot))
                    return false;
            }

            if (sender.BubbleId != 0u)
                _fishingBoatsByBubble[sender.BubbleId] = CloneFishingBoats(msg);
            BroadcastInBubble(transport, peers, sender, ModFeatures.BetterNpcBoats, msg, DeliveryMethod.Unreliable);
            return true;
        }

        private bool HandlePetState(PetStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.FurstMate) == 0 ||
                msg.Data == null || msg.Data.Length == 0 || msg.Data.Length > PetMessage.MaxBytes)
                return false;

            // Byte 0 is PetMessage kind:
            //   1 = MsgWorld (bubble-scoped), 5 = Dog/Bird Reliable event, 6 = MsgDogPurchase (unicast), 7 = MsgDogPurchaseWorld (global)
            byte kind = msg.Data[0];
            if (kind == 6)
            {
                if (msg.Data.Length < 41 || !TryGetPetPurchaseReplyOwner(msg, sender, out var admission)) return false;
                var purchaseBytes = new byte[16];
                Buffer.BlockCopy(msg.Data, 25, purchaseBytes, 0, 16);
                var purchaseId = new Guid(purchaseBytes);
                string tKey = $"{sender.BubbleId}:{purchaseId:N}";
                if (_petPurchaseTargets.TryGetValue(tKey, out PendingRequester req))
                {
                    _petPurchaseTargets.Remove(tKey);
                    ModCompatSenderContext targetPeer = FindPeerInBubble(peers, sender.BubbleId, req.NetId, ModFeatures.FurstMate);
                    if (targetPeer != null && targetPeer.SessionId == req.SessionId &&
                        targetPeer.PlayerId == admission.Player)
                        transport?.SendToPeer(targetPeer.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
                }
                return true;
            }
            if (kind == 7)
            {
                if (!PurchaseWorldFrame(msg.Data)) return false;
                // The first validated token is the world's stable purchase identity.
                // Independent leaders must not replace it; send the canonical value
                // back even to the initial author (a new client waits for it).
                if (PurchaseWorldFrame(_petDogPurchaseWorldData))
                {
                    SendCanonicalPetPurchaseWorld(transport, sender.SessionId);
                    return true;
                }
                if (_petStoreBlocked || !StableSidecarRoom(StablePets)) return false;
                _petDogPurchaseWorldData = (byte[])msg.Data.Clone();
                SaveStablePets();
                SendCanonicalPetPurchaseWorld(transport, sender.SessionId);
                Broadcast(transport, peers, sender.NetId, ModFeatures.FurstMate, msg);
                return true;
            }
            bool persist = kind == 1;
            if (kind == 1)
            {
                if (ReadPetAnchor(msg.Data,out int ship) && ship >= 0 && _db.TryGetVesselByBoatIndex((ushort)ship,out var vessel) &&
                    !VesselVisible(vessel.VesselId,sender.BubbleId)) return false;
                RememberPetWorld(sender, msg.Data);
                if (ship<0 && ReadPetAnchor(msg.Data,out _) && TryStablePetBaseline(sender.BubbleId,out var current) &&
                    ReadPetAnchor(current,out int occupied) && occupied>=0)
                {
                    msg=new PetStateMsg {Data=(byte[])current.Clone()};
                    // The view tracker records what the author sees too. BroadcastInBubble
                    // excludes that author, so a canonical replacement must reach it directly.
                    transport?.SendToPeer(sender.SessionId,PeerExt.ChannelFor(msg.Type),DeliveryMethod.ReliableOrdered,msg);
                }
                MarkLivePetView(sender.BubbleId,msg.Data,peers);
            }
            BroadcastInBubble(transport, peers, sender, ModFeatures.FurstMate, msg,
                (persist || kind == 5) ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
            return true;
        }


        private bool HandleThrowingHookPull(ThrowingHookPullMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.ThrowingHooks) == 0 || sender.BubbleId == 0u)
                return false;
            if (msg.Kind == ThrowingHookPullKind.Update && (!IsFinite(msg.HandReal) || !IsFinite(msg.RopeLength) || msg.RopeLength < 0f))
                return false;

            if (!sender.IsBubbleLeader)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                if (msg.Kind == ThrowingHookPullKind.Update)
                {
                    if (TryHasForeignHookLease(sender.BubbleId, sender.NetId, msg.InstanceId, msg.PrefabIndex, nowTicks))
                    {
                        transport?.SendToPeer(
                            sender.SessionId,
                            PeerExt.ChannelFor(msg.Type),
                            DeliveryMethod.ReliableOrdered,
                            new ThrowingHookPullMsg
                            {
                                Kind = ThrowingHookPullKind.Release,
                                InstanceId = msg.InstanceId,
                                PrefabIndex = msg.PrefabIndex,
                            });
                        return true;
                    }
                    _throwingHookLeases[sender.NetId] = new HookLease
                    {
                        BubbleId = sender.BubbleId,
                        SessionId = sender.SessionId,
                        NetId = sender.NetId,
                        InstanceId = msg.InstanceId,
                        PrefabIndex = msg.PrefabIndex,
                        LastUpdateUtcTicks = nowTicks,
                    };
                }
                else
                {
                    if (_throwingHookLeases.TryGetValue(sender.NetId, out HookLease existing) &&
                        existing.InstanceId == msg.InstanceId && existing.PrefabIndex == msg.PrefabIndex)
                    {
                        _throwingHookLeases.Remove(sender.NetId);
                    }
                }
                ForwardToBubbleLeaderEnvelope(transport, peers, sender, msg);
                return true;
            }

            if (msg.Kind != ThrowingHookPullKind.Release)
                return false;

            List<uint> releasedActors = null;
            foreach (var kv in _throwingHookLeases)
            {
                HookLease lease = kv.Value;
                if (lease.BubbleId == sender.BubbleId &&
                    lease.InstanceId == msg.InstanceId &&
                    lease.PrefabIndex == msg.PrefabIndex)
                {
                    (releasedActors ?? (releasedActors = new List<uint>())).Add(kv.Key);
                    ModCompatSenderContext targetPeer = FindPeerInBubble(peers, sender.BubbleId, lease.NetId, ModFeatures.ThrowingHooks);
                    if (targetPeer != null)
                        transport?.SendToPeer(targetPeer.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
                }
            }
            if (releasedActors != null)
                for (int i = 0; i < releasedActors.Count; i++)
                    _throwingHookLeases.Remove(releasedActors[i]);
            return true;
        }

        private bool TryHasForeignHookLease(uint bubbleId, uint senderNetId, int instanceId, int prefabIndex, long nowTicks)
        {
            const long leaseStaleTicks = 1500L * TimeSpan.TicksPerMillisecond;
            List<uint> staleActors = null;
            bool heldByOther = false;
            foreach (var kv in _throwingHookLeases)
            {
                HookLease lease = kv.Value;
                if (lease.BubbleId == bubbleId &&
                    lease.InstanceId == instanceId &&
                    lease.PrefabIndex == prefabIndex &&
                    lease.NetId != senderNetId)
                {
                    if (nowTicks - lease.LastUpdateUtcTicks <= leaseStaleTicks)
                    {
                        heldByOther = true;
                        break;
                    }
                    (staleActors ?? (staleActors = new List<uint>())).Add(kv.Key);
                }
            }
            if (staleActors != null)
            {
                for (int i = 0; i < staleActors.Count; i++)
                    _throwingHookLeases.Remove(staleActors[i]);
            }
            return heldByOther;
        }


        private void SaveSeaLife()
        {
            // SeaLife entities are ephemeral per-bubble leader spawns; do not persist runtime phantoms across restarts.
            _db?.Sidecars.Remove(SidecarSeaLife);
        }

        private void LoadSeaLife()
        {
            // Clear any legacy/ephemeral SeaLife sidecar entries (BubbleId=0, OwnerNetId=0) on load so stale
            // phantom wildlife is never broadcast globally after server restart.
            _seaLife.Clear();
            _seaLifeIdBySource.Clear();
            _nextSeaLifeServerId = 1u;
            _db?.Sidecars.Remove(SidecarSeaLife);
        }


        private void SaveLeopard() => WriteSidecar(SidecarLeopard, w =>
        {
            var snapshots = new List<LeopardStateMsg>(_leopardShips.Count);
            foreach (var kv in _leopardShips)
                if (HasLeopardShipState(kv.Value))
                    snapshots.Add(BuildLeopardSnapshot(kv.Key, kv.Value));
            // Marker -1 denotes v2 multi-ship array; legacy single-snapshot blobs start with positive byte length.
            w.Write(-1);
            w.Write(snapshots.Count);
            for (int i = 0; i < snapshots.Count; i++)
            {
                var writer = new NetDataWriter();
                snapshots[i].Serialize(writer);
                w.Write(writer.Length);
                w.Write(writer.Data, 0, writer.Length);
            }
        });

        private void LoadLeopard() => ReadSidecar(SidecarLeopard, r =>
        {
            int first = r.ReadInt32();
            void ReadOne(int len)
            {
                if (len < 0 || len > 65536)
                    throw new InvalidDataException("Leopard sidecar snapshot length out of range.");
                byte[] bytes = r.ReadBytes(len);
                var snap = new LeopardStateMsg();
                snap.Deserialize(new NetDataReader(bytes));
                ushort key = NormalizeLeopardBoat(snap.BoatIndex);
                var ship = new LeopardShipState { Snapshot = snap };
                ship.Gunports[0] = (snap.Index & 1) != 0;
                ship.Gunports[1] = (snap.Index & 2) != 0;
                ship.Gunports[2] = (snap.Index & 4) != 0;
                ship.Cutter = new LeopardStateMsg
                {
                    Kind = LeopardEventKind.CutterState,
                    Flag = snap.Flag,
                    X = snap.X, Y = snap.Y, Z = snap.Z,
                    Rx = snap.Rx, Ry = snap.Ry, Rz = snap.Rz, Rw = snap.Rw,
                    BoatIndex = WireLeopardBoat(key),
                };
                _leopardShips[key] = ship;
            }
            if (first == -1)
            {
                int count = ReadBoundedCount(r, 1024);
                for (int i = 0; i < count; i++) ReadOne(r.ReadInt32());
            }
            else
            {
                ReadOne(first);
            }
        });

        private void SaveClimate() => ReplaceClimateSidecar(SidecarClimate, w =>
        {
            var msg = _climateState ?? new ClimateStateMsg();
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            w.Write(writer.Length);
            w.Write(writer.Data, 0, writer.Length);
        });

        private void ReplaceClimateSidecar(string key, Action<BinaryWriter> writeBody)
        {
            // Serialize before modifying storage. Never transiently consume two
            // slots while promoting/retiring/replacing the single weather record.
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8);
            writer.Write(SidecarMagic);
            writeBody(writer);
            writer.Flush();
            byte[] replacement = stream.ToArray();
            if (key != SidecarClimate) _db.Sidecars.Remove(SidecarClimate);
            if (key != ClimateRevisionSidecar) _db.Sidecars.Remove(ClimateRevisionSidecar);
            _db.Sidecars.Remove(ClimateSaveBaseline.ImportedSidecar);
            _db.Sidecars[key] = replacement;
        }

        private const string ClimateRevisionSidecar = ClimateSaveBaseline.RevisionSidecar;
        private long _climateRevision, _climateWriterTick = -1;
        private ulong _climateEpoch, _climateLease;
        private uint _climateSession;
        private struct ClimateWatermark { internal uint Session; internal ulong World; internal long Tick; }
        private readonly Dictionary<uint,ClimateWatermark> _legacyClimateTicks = new Dictionary<uint,ClimateWatermark>();

        private void RenewClimateWriter()
        {
            _climateSession=0; _climateWriterTick=-1; _climateEpoch=_db?.WorldEpoch ?? 0;
            if (++_climateLease==0) _climateLease++;
        }
        // Older checkpoints with the original field/revision marker have no proof
        // of dormancy. Keep their conservative active export fence.
        private bool HasDormantClimate => _db.Sidecars.ContainsKey(ClimateSaveBaseline.ImportedSidecar) &&
            !_db.Sidecars.ContainsKey(SidecarClimate) && !_db.Sidecars.ContainsKey(ClimateRevisionSidecar);

        private void ActivateImportedClimate()
        {
            if (!HasDormantClimate) return;
            // Reuse the reserved slot at the exact checkpoint cap. If the seed
            // was retired, persist the active gap before accepting a new writer.
            if (_climateState != null && _climateState.Day == _db.GameDay)
                SaveClimate();
            else
                ReplaceClimateSidecar(ClimateRevisionSidecar, w => w.Write(_climateRevision));
        }

        internal ClimateStateMsg ClimateWriterGrant(uint netId,uint sessionId,ModFeatures features)
        {
            if (_primaryEconomyNetId!=netId || netId==0 || sessionId==0 ||
                (features & ModFeatures.Climate)==0) return null;
            ActivateImportedClimate(); // even a plain p149 writer takes ownership
            if ((features & ClimateStateMsg.LeaseFeature)!=ClimateStateMsg.LeaseFeature) return null;
            if (_climateEpoch!=_db.WorldEpoch || _climateSession!=0 && _climateSession!=sessionId) RenewClimateWriter();
            _climateSession=sessionId;
            // A grant's Tick advertises the current calendar's minimum acceptable accepted
            // revision. It cannot be confused with the client's uptime in a publication.
            long floor=_climateState?.Day==_db.GameDay ? _climateState.Tick :
                (_climateRevision==long.MaxValue ? long.MaxValue : _climateRevision+1);
            return new ClimateStateMsg {Day=_db.GameDay,Tick=floor,LeaseOp=1,WriterLease=_climateLease};
        }

        internal void OnClimateCalendarChanged(int previousDay)
        {
            if (previousDay == _db.GameDay) return;
            RenewClimateWriter();
            if (_climateState == null) return;
            if (HasDormantClimate)
            {
                // Keep provenance and the original private native dictionary, but
                // never publish the retired import as pressure for a later day.
                _db.Sidecars[ClimateSaveBaseline.ImportedSidecar] = Array.Empty<byte>();
                _climateState = null;
                return;
            }
            // Do not resurrect the same numbered day after an admin rewind (even after a restart).
            // Preserve the revision independently; legacy clients also must not see the retired field.
            ReplaceClimateSidecar(ClimateRevisionSidecar, w => w.Write(_climateRevision));
            _climateState = null;
        }

        private void LoadClimate()
        {
            ReadSidecar(ClimateRevisionSidecar, r => _climateRevision = Math.Max(0, r.ReadInt64()));
            ReadSidecar(HasDormantClimate ? ClimateSaveBaseline.ImportedSidecar : SidecarClimate, r =>
            {
                int len = ReadBoundedCount(r,128 * 1024);
                if (len != r.BaseStream.Length-r.BaseStream.Position) return;
                var msg = new ClimateStateMsg();
                var input = new NetDataReader(r.ReadBytes(len));
                msg.Deserialize(input);
                if (!input.EndOfData || msg.Tick < 0 || msg.LeaseOp != 0) return;
                _climateRevision = Math.Max(_climateRevision,msg.Tick);
                _climateState = msg;
                if (msg.Day != _db.GameDay) OnClimateCalendarChanged(msg.Day);
            });
        }


        private void SaveFishingBoats()
        {
            // Fishing boats are live ephemeral per-bubble poses; do not write sidecars at 5 Hz or leak stale boats after restart.
            _db?.Sidecars.Remove(SidecarFishingBoats);
        }

        private void LoadFishingBoats()
        {
            _fishingBoatsByBubble.Clear();
            _db?.Sidecars.Remove(SidecarFishingBoats);
        }

    }
}
