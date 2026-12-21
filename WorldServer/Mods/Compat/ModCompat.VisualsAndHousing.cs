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
        private bool HandleBoatColor(BoatColorStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.BoatColors) == 0 ||
                string.IsNullOrEmpty(msg.Key) || msg.Key.Length > MaxStringChars ||
                !IsFinite(msg.R) || !IsFinite(msg.G) || !IsFinite(msg.B) || !IsFinite(msg.A))
                return false;
            if (!_boatColors.ContainsKey(msg.Key) && _boatColors.Count >= MaxEntriesPerMap)
                return false;

            _boatColors[msg.Key] = new[] { msg.R, msg.G, msg.B, msg.A };
            SaveBoatColors();
            Broadcast(transport, peers, sender.NetId, ModFeatures.BoatColors, msg);
            return true;
        }

        private bool HandleSailPaint(SailPaintMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.SailCustomization) == 0 || msg.BaselineEnd)
                return false;
            if (string.IsNullOrEmpty(msg.Key) || msg.Key.Length > SailPaintMsg.MaxKeyLength ||
                msg.Paint == null || msg.Paint.Length > SailPaintMsg.MaxPaintLength)
                return false;
            if (!_sailPaint.ContainsKey(msg.Key) && _sailPaint.Count >= MaxEntriesPerMap)
                return false;

            _sailPaint[msg.Key] = msg.Paint;
            _hasSailPaintBaseline = true;
            SaveSailPaint();
            Broadcast(transport, peers, sender.NetId, ModFeatures.SailCustomization, msg);
            return true;
        }

        private bool HandleKeepsake(KeepsakeStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.SailorsKeepsakes) == 0) return false;
            if (!IsFinite(msg.X) || !IsFinite(msg.Y) || !IsFinite(msg.Z)) return false;

            switch (msg.Kind)
            {
                case KeepsakeKind.MjolnirStorm:
                {
                    string key = MjolnirKey(sender.BubbleId, msg.X, msg.Y, msg.Z);
                    if (!sender.IsBubbleLeader)
                    {
                        if (msg.Flag || msg.HolderInstanceId != 0)
                            return false;
                        if (!_mjolnirTargets.TryGetValue(key, out Queue<PendingRequester> q))
                        {
                            if (_mjolnirTargets.Count >= 64) _mjolnirTargets.Clear();
                            q = new Queue<PendingRequester>();
                            _mjolnirTargets[key] = q;
                        }
                        if (q.Count < 8)
                            q.Enqueue(new PendingRequester { BubbleId = sender.BubbleId, SessionId = sender.SessionId, NetId = sender.NetId });
                        ForwardToBubbleLeaderEnvelope(transport, peers, sender, msg);
                        return true;
                    }

                    if (msg.HolderInstanceId == 1)
                    {
                        PendingRequester target = DequeueMjolnirTarget(key, sender.BubbleId);
                        if (target != null)
                        {
                            ModCompatSenderContext targetPeer = FindPeerInBubble(peers, sender.BubbleId, target.NetId, ModFeatures.SailorsKeepsakes);
                            if (targetPeer != null)
                            {
                                if (msg.Flag) _mjolnirLastSummoner[key] = targetPeer.NetId;
                                transport?.SendToPeer(targetPeer.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
                            }
                        }
                        return true;
                    }

                    if (msg.HolderInstanceId == 0 && msg.Flag)
                    {
                        uint excludeSummoner = 0u;
                        if (_mjolnirLastSummoner.TryGetValue(key, out uint lastId))
                        {
                            excludeSummoner = lastId;
                            _mjolnirLastSummoner.Remove(key);
                        }
                        BroadcastInBubbleExcluding(transport, peers, sender, excludeSummoner, ModFeatures.SailorsKeepsakes, msg);
                        return true;
                    }
                    return false;
                }

                case KeepsakeKind.RackAttach:
                {
                    if (msg.HolderInstanceId == 0 || msg.ItemInstanceId == 0) return false;
                    long key = RackKey(msg.HolderInstanceId, msg.Slot);
                    if (!_keepsakeRacks.ContainsKey(key) && _keepsakeRacks.Count >= MaxEntriesPerMap) return false;
                    _keepsakeRacks[key] = new KeepsakeRackEntry
                    {
                        HolderId = msg.HolderInstanceId,
                        Slot = msg.Slot,
                        ItemId = msg.ItemInstanceId,
                        Flag = msg.Flag,
                    };
                    SaveKeepsakes();
                    Broadcast(transport, peers, sender.NetId, ModFeatures.SailorsKeepsakes, msg);
                    return true;
                }

                case KeepsakeKind.RackDetach:
                {
                    if (msg.HolderInstanceId == 0) return false;
                    long key = RackKey(msg.HolderInstanceId, msg.Slot);
                    _keepsakeRacks.Remove(key);
                    SaveKeepsakes();
                    Broadcast(transport, peers, sender.NetId, ModFeatures.SailorsKeepsakes, msg);
                    return true;
                }

                case KeepsakeKind.IncenseToggle:
                {
                    if (msg.HolderInstanceId == 0) return false;
                    if (!msg.Flag) _keepsakeIncense.Remove(msg.HolderInstanceId);
                    else
                    {
                        if (!_keepsakeIncense.ContainsKey(msg.HolderInstanceId) && _keepsakeIncense.Count >= MaxEntriesPerMap) return false;
                        _keepsakeIncense[msg.HolderInstanceId] = true;
                    }
                    SaveKeepsakes();
                    Broadcast(transport, peers, sender.NetId, ModFeatures.SailorsKeepsakes, msg);
                    return true;
                }

                case KeepsakeKind.TreasureTaken:
                {
                    string tKey = $"{msg.ItemInstanceId}:{Math.Round(msg.X, 1)}:{Math.Round(msg.Y, 1)}:{Math.Round(msg.Z, 1)}";
                    if (_keepsakeTreasureKeys.Contains(tKey)) return true;
                    if (_keepsakeTreasures.Count >= MaxEntriesPerMap) return false;
                    _keepsakeTreasureKeys.Add(tKey);
                    _keepsakeTreasures.Add(new KeepsakeTreasureEntry { Prefab = msg.ItemInstanceId, X = msg.X, Y = msg.Y, Z = msg.Z });
                    SaveKeepsakes();
                    Broadcast(transport, peers, sender.NetId, ModFeatures.SailorsKeepsakes, msg);
                    return true;
                }

                default:
                    return false;
            }
        }


        private bool HandleHookAttachment(HookAttachmentMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.HooksHangMore) == 0) return false;

            // ClearAll is a baseline marker, not a client request to delete every bubble's hooks.
            if (!ValidBond(msg)) return false;
            var displaced = new List<HookAttachmentMsg>(2);
            if (!ApplyHookBond(msg, displaced)) return false;
            SaveHooks();

            // One ReliableOrdered stream is the revision order. Include the actor, whose optimistic
            // local attachment may have been displaced by an intervening operation from another peer.
            foreach (var old in displaced)
                Broadcast(transport, peers, 0u, ModFeatures.HooksHangMore, old.CopyBond(false));
            Broadcast(transport, peers, 0u, ModFeatures.HooksHangMore, msg);
            return true;
        }

        private static bool ValidBond(HookAttachmentMsg msg) => msg.HookId != 0 &&
            (msg.Kind == HookAttachmentKind.Anchor || (msg.Kind == HookAttachmentKind.Item &&
                msg.ItemId != 0 && msg.ItemId != msg.HookId));

        private bool ApplyHookBond(HookAttachmentMsg msg, List<HookAttachmentMsg> displaced)
        {
            string key = msg.HookId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _hooks.TryGetValue(key, out var occupant);
            if (!msg.Attached)
            {
                // A delayed detach for the old occupant cannot cancel a later attachment.
                if (occupant != null && msg.SameBond(occupant)) _hooks.Remove(key);
                return true;
            }

            string previousKey = null;
            foreach (var kv in _hooks)
                if (kv.Key != key && msg.SameTarget(kv.Value))
                {
                    previousKey = kv.Key;
                    break;
                }
            if (occupant == null && previousKey == null && _hooks.Count >= MaxEntriesPerMap) return false;
            if (previousKey != null)
            {
                displaced?.Add(_hooks[previousKey]);
                _hooks.Remove(previousKey);
            }
            if (occupant != null && !msg.SameBond(occupant)) displaced?.Add(occupant);
            _hooks[key] = msg.CopyBond(true);
            return true;
        }

        private bool HandleBetterPortsDock(BetterPortsDockMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.BetterPorts) == 0) return false;

            bool changedSet = msg.Closed ? _betterPortsActors.Add(sender.NetId) : _betterPortsActors.Remove(sender.NetId);
            bool closed = _betterPortsActors.Count > 0;
            if (changedSet || closed != _betterPortsClosed)
            {
                _betterPortsClosed = closed;
                SaveBetterPorts();
            }
            Broadcast(transport, peers, 0u, ModFeatures.BetterPorts, new BetterPortsDockMsg { Closed = closed });
            return true;
        }

        private bool HandleSailDamage(SailDamageMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.SailDamage) == 0 || msg.Entries == null)
                return false;
            if (msg.Entries.Length > MaxEntriesPerMap)
                return false;

            var entryKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < msg.Entries.Length; i++)
            {
                SailDamageEntry e = msg.Entries[i];
                if (e == null || string.IsNullOrEmpty(e.Key) || e.Key.Length > MaxStringChars ||
                    e.Values == null || e.Values.Length != SailDamageEntry.ValueCount)
                    return false;
                for (int j = 0; j < SailDamageEntry.ValueCount; j++)
                    if (!IsFinite(e.Values[j]) || e.Values[j] < 0f || e.Values[j] > 1f)
                        return false;
                entryKeys.Add(e.Key);
            }

            if (!sender.IsBubbleLeader)
            {
                if (msg.ReplaceAll || msg.RepairAck) return false;
                if (_sailRepairTargets.Count >= 128) _sailRepairTargets.Dequeue();
                _sailRepairTargets.Enqueue(new SailRepairTarget
                {
                    BubbleId = sender.BubbleId,
                    SessionId = sender.SessionId,
                    NetId = sender.NetId,
                    Keys = entryKeys,
                });
                ForwardToBubbleLeaderEnvelope(transport, peers, sender, msg);
                return true;
            }

            if (msg.RepairAck)
            {
                SailRepairTarget target = DequeueSailRepairTarget(sender.BubbleId, entryKeys);
                if (target != null)
                {
                    ModCompatSenderContext targetPeer = FindPeerInBubble(peers, sender.BubbleId, target.NetId, ModFeatures.SailDamage);
                    if (targetPeer != null)
                    {
                        _lastSailRepairAckNetByBubble[sender.BubbleId] = targetPeer.NetId;
                        transport?.SendToPeer(targetPeer.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
                    }
                }
                return true;
            }

            if (msg.ReplaceAll)
                _sailDamage.Clear();

            for (int i = 0; i < msg.Entries.Length; i++)
            {
                SailDamageEntry e = msg.Entries[i];
                if (!_sailDamage.ContainsKey(e.Key) && _sailDamage.Count >= MaxEntriesPerMap) break;
                _sailDamage[e.Key] = (float[])e.Values.Clone();
            }
            _hasSailDamageBaseline = true;
            SaveSailDamage();
            uint extraExcept = 0u;
            if (!msg.ReplaceAll && _lastSailRepairAckNetByBubble.TryGetValue(sender.BubbleId, out uint ackNet))
            {
                extraExcept = ackNet;
                _lastSailRepairAckNetByBubble.Remove(sender.BubbleId);
            }
            BroadcastExcluding(transport, peers, sender.NetId, extraExcept, ModFeatures.SailDamage, msg);
            return true;
        }

        private bool HandlePlayerHome(PlayerHomeStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.PlayerHome) == 0 || msg.OwnedIds == null || msg.OwnedIds.Length > PlayerHomeStateMsg.MaxIds)
                return false;
            if (msg.ReplaceAll && !sender.IsBubbleLeader)
                return false;

            if (msg.ReplaceAll)
            {
                if (_hasPlayerHomeBaseline && _playerHomes.Count > 0) return false;
                _playerHomes.Clear();
                _hasPlayerHomeBaseline = true;
            }

            var added = new List<string>(msg.OwnedIds.Length);
            for (int i = 0; i < msg.OwnedIds.Length; i++)
            {
                string id = msg.OwnedIds[i];
                if (string.IsNullOrWhiteSpace(id) || id.Length > 128) continue;
                if (_playerHomes.Count < PlayerHomeStateMsg.MaxIds && _playerHomes.Add(id))
                    added.Add(id);
            }

            if (msg.ReplaceAll || added.Count > 0)
            {
                _hasPlayerHomeBaseline = true;
                SavePlayerHomes();
            }

            if (msg.ReplaceAll)
                Broadcast(transport, peers, sender.NetId, ModFeatures.PlayerHome, msg);
            else if (added.Count > 0)
                Broadcast(transport, peers, sender.NetId, ModFeatures.PlayerHome, new PlayerHomeStateMsg
                {
                    ReplaceAll = false,
                    OwnedIds = added.ToArray(),
                });
            return true;
        }

        private bool HandleTarp(TarpStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.TentandPlank) == 0 || msg.Payload == null)
                return false;
            if (!TarpStateMsg.Fits(msg.Payload))
                return false;

            uint bubbleKey = sender.BubbleId;
            _tarpPayloadByBubble.Remove(0u);
            _tarpPayloadByBubble[bubbleKey] = msg.Payload;
            _latestTarpBubbleId = bubbleKey;
            SaveTarps();
            if (bubbleKey != 0u)
                BroadcastInBubble(transport, peers, sender, ModFeatures.TentandPlank, msg);
            else
                Broadcast(transport, peers, sender.NetId, ModFeatures.TentandPlank, msg);
            return true;
        }

        private bool HandleAlarmClock(AlarmClockStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.AlarmClock) == 0 || msg.InstanceId <= 0 ||
                msg.Minute < 0 || msg.Minute >= 1440 || !IsFinite(msg.NextDue))
                return false;

            if (!sender.IsBubbleLeader)
            {
                if (msg.Action != AlarmClockAction.Setting &&
                    msg.Action != AlarmClockAction.Dismiss &&
                    msg.Action != AlarmClockAction.Wake)
                    return false;
                ForwardToBubbleLeaderEnvelope(transport, peers, sender, msg);
                return true;
            }

            switch (msg.Action)
            {
                case AlarmClockAction.Setting:
                    if (!_alarmClocks.ContainsKey(msg.InstanceId) && _alarmClocks.Count >= MaxEntriesPerMap) return false;
                    _alarmClocks[msg.InstanceId] = new AlarmClockStateMsg
                    {
                        Action = AlarmClockAction.Setting,
                        InstanceId = msg.InstanceId,
                        PrefabIndex = msg.PrefabIndex,
                        Minute = msg.Minute,
                        Enabled = msg.Enabled,
                        NextDue = msg.NextDue,
                        Cycle = msg.Cycle,
                    };
                    SaveAlarmClocks();
                    Broadcast(transport, peers, sender.NetId, ModFeatures.AlarmClock, msg);
                    return true;

                case AlarmClockAction.Dismiss:
                    if (_alarmClocks.TryGetValue(msg.InstanceId, out AlarmClockStateMsg existing))
                    {
                        existing.Enabled = false;
                        SaveAlarmClocks();
                    }
                    Broadcast(transport, peers, sender.NetId, ModFeatures.AlarmClock, msg);
                    return true;

                case AlarmClockAction.Wake:
                    BroadcastInBubble(transport, peers, sender, ModFeatures.AlarmClock, msg);
                    return true;

                default:
                    return false;
            }
        }

        private bool HandleClothesline(ClotheslineStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.Clothesline) == 0 || msg.Lines == null)
                return false;
            if (msg.Lines.Length > 2048) return false;
            int totalItems = 0;
            for (int i = 0; i < msg.Lines.Length; i++)
            {
                var line = msg.Lines[i];
                if (line?.Items == null) return false;
                totalItems += line.Items.Length;
                if (totalItems > 4096) return false;
                for (int j = 0; j < line.Items.Length; j++)
                    if (!IsFinite(line.Items[j].Along)) return false;
            }

            uint bubbleKey = sender.BubbleId;
            _clotheslineByBubble.Remove(0u);
            _clotheslineByBubble[bubbleKey] = CloneClothesline(msg);
            _latestClotheslineBubbleId = bubbleKey;
            SaveClothesline();
            BroadcastInBubble(transport, peers, sender, ModFeatures.Clothesline, msg);
            return true;
        }

        private bool HandleSoupMug(SoupMugStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & (ModFeatures.BetterStoves | ModFeatures.VittlesSoup)) == 0 || msg.InstanceId == 0)
                return false;
            if (!IsFinite(msg.FoodPerUnit) || !IsFinite(msg.VitPerUnit) || !IsFinite(msg.ProtPerUnit) ||
                !IsFinite(msg.Heat) || !IsFinite(msg.Spoil))
                return false;
            if (!_soupMugs.ContainsKey(msg.InstanceId) && _soupMugs.Count >= MaxEntriesPerMap)
                return false;

            _soupMugs[msg.InstanceId] = new SoupMugStateMsg
            {
                InstanceId = msg.InstanceId,
                FoodPerUnit = msg.FoodPerUnit,
                VitPerUnit = msg.VitPerUnit,
                ProtPerUnit = msg.ProtPerUnit,
                Heat = msg.Heat,
                Spoil = msg.Spoil,
            };
            SaveSoupMugs();
            BroadcastInBubble(transport, peers, sender, ModFeatures.BetterStoves | ModFeatures.VittlesSoup, msg);
            return true;
        }


        private void SaveBoatColors() => WriteSidecar(SidecarBoatColors, w =>
        {
            w.Write(_boatColors.Count);
            foreach (var kv in _boatColors)
            {
                w.Write(kv.Key);
                w.Write(kv.Value[0]);
                w.Write(kv.Value[1]);
                w.Write(kv.Value[2]);
                w.Write(kv.Value[3]);
            }
        });

        private void LoadBoatColors() => ReadSidecar(SidecarBoatColors, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                string key = r.ReadString();
                float cr = r.ReadSingle(), cg = r.ReadSingle(), cb = r.ReadSingle(), ca = r.ReadSingle();
                if (!string.IsNullOrEmpty(key) && IsFinite(cr) && IsFinite(cg) && IsFinite(cb) && IsFinite(ca))
                    _boatColors[key] = new[] { cr, cg, cb, ca };
            }
        });

        private void SaveSailPaint() => WriteSidecar(SidecarSailPaint, w =>
        {
            w.Write(_sailPaint.Count);
            foreach (var kv in _sailPaint)
            {
                w.Write(kv.Key);
                w.Write(kv.Value ?? "");
            }
        });

        private void LoadSailPaint() => ReadSidecar(SidecarSailPaint, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                string key = r.ReadString();
                string val = r.ReadString();
                if (!string.IsNullOrEmpty(key)) _sailPaint[key] = val;
            }
            if (_sailPaint.Count > 0) _hasSailPaintBaseline = true;
        });

        private void SaveKeepsakes() => WriteSidecar(SidecarKeepsakes, w =>
        {
            w.Write(_keepsakeRacks.Count);
            foreach (var rack in _keepsakeRacks.Values)
            {
                w.Write(rack.HolderId);
                w.Write(rack.Slot);
                w.Write(rack.ItemId);
                w.Write(rack.Flag);
            }
            w.Write(_keepsakeIncense.Count);
            foreach (var kv in _keepsakeIncense)
            {
                w.Write(kv.Key);
                w.Write(kv.Value);
            }
            w.Write(_keepsakeTreasures.Count);
            for (int i = 0; i < _keepsakeTreasures.Count; i++)
            {
                var tr = _keepsakeTreasures[i];
                w.Write(tr.Prefab);
                w.Write(tr.X); w.Write(tr.Y); w.Write(tr.Z);
            }
        });

        private void LoadKeepsakes() => ReadSidecar(SidecarKeepsakes, r =>
        {
            int racks = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < racks; i++)
            {
                var entry = new KeepsakeRackEntry
                {
                    HolderId = r.ReadInt32(),
                    Slot = r.ReadSByte(),
                    ItemId = r.ReadInt32(),
                    Flag = r.ReadBoolean(),
                };
                _keepsakeRacks[RackKey(entry.HolderId, entry.Slot)] = entry;
            }
            int incense = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < incense; i++)
                _keepsakeIncense[r.ReadInt32()] = r.ReadBoolean();
            int treasures = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < treasures; i++)
            {
                var tr = new KeepsakeTreasureEntry
                {
                    Prefab = r.ReadInt32(),
                    X = r.ReadSingle(),
                    Y = r.ReadSingle(),
                    Z = r.ReadSingle(),
                };
                string tKey = $"{tr.Prefab}:{Math.Round(tr.X, 1)}:{Math.Round(tr.Y, 1)}:{Math.Round(tr.Z, 1)}";
                if (_keepsakeTreasureKeys.Add(tKey))
                    _keepsakeTreasures.Add(tr);
            }
        });


        private void SaveHooks() => WriteSidecar(SidecarHooksHangMore, w =>
        {
            w.Write(_hooks.Count);
            foreach (var h in _hooks.Values)
            {
                w.Write((byte)h.Kind);
                w.Write(h.Attached);
                w.Write(h.BoatIndex);
                w.Write(h.HookId);
                w.Write(h.HookPrefab);
                w.Write(h.ItemId);
                w.Write(h.ItemPrefab);
            }
        });

        private void LoadHooks() => ReadSidecar(SidecarHooksHangMore, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                var h = new HookAttachmentMsg
                {
                    Kind = (HookAttachmentKind)r.ReadByte(),
                    Attached = r.ReadBoolean(),
                    BoatIndex = r.ReadUInt16(),
                    HookId = r.ReadInt32(),
                    HookPrefab = r.ReadInt32(),
                    ItemId = r.ReadInt32(),
                    ItemPrefab = r.ReadInt32(),
                };
                // Old sidecars may contain both directions of a conflict. Last serialized bond wins.
                if (ValidBond(h)) ApplyHookBond(h, null);
            }
            if (_hooks.Count != count) SaveHooks();
        });

        private void SaveBetterPorts() => WriteSidecar(SidecarBetterPorts, w =>
        {
            w.Write(_betterPortsClosed);
        });

        private void LoadBetterPorts() => ReadSidecar(SidecarBetterPorts, r =>
        {
            // Actor occupancy does not survive server restart; persisted dock closed resets safely to false.
            _ = r.ReadBoolean();
            _betterPortsClosed = false;
        });


        private void SaveSailDamage() => WriteSidecar(SidecarSailDamage, w =>
        {
            w.Write(_sailDamage.Count);
            foreach (var kv in _sailDamage)
            {
                w.Write(kv.Key);
                for (int i = 0; i < SailDamageEntry.ValueCount; i++) w.Write(kv.Value[i]);
            }
        });

        private void LoadSailDamage() => ReadSidecar(SidecarSailDamage, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                string key = r.ReadString();
                var vals = new float[SailDamageEntry.ValueCount];
                bool valid = !string.IsNullOrEmpty(key);
                for (int j = 0; j < SailDamageEntry.ValueCount; j++)
                {
                    vals[j] = r.ReadSingle();
                    if (!IsFinite(vals[j]) || vals[j] < 0f || vals[j] > 1f) valid = false;
                }
                if (valid) _sailDamage[key] = vals;
            }
            if (_sailDamage.Count > 0) _hasSailDamageBaseline = true;
        });

        private void SavePlayerHomes() => WriteSidecar(SidecarPlayerHome, w =>
        {
            w.Write(_hasPlayerHomeBaseline);
            w.Write(_playerHomes.Count);
            foreach (string id in _playerHomes) w.Write(id);
        });

        private void LoadPlayerHomes() => ReadSidecar(SidecarPlayerHome, r =>
        {
            _hasPlayerHomeBaseline = r.ReadBoolean();
            int count = ReadBoundedCount(r, PlayerHomeStateMsg.MaxIds);
            for (int i = 0; i < count; i++)
            {
                string id = r.ReadString();
                if (!string.IsNullOrEmpty(id)) _playerHomes.Add(id);
            }
        });

        private const string TarpSidecarV2Magic = "__TARP_V2__";

        private void SaveTarps() => WriteSidecar(SidecarTarps, w =>
        {
            w.Write(TarpSidecarV2Magic);
            w.Write(_tarpPayloadByBubble.Count);
            foreach (var kv in _tarpPayloadByBubble)
            {
                w.Write(kv.Key);
                w.Write(kv.Value ?? "");
            }
        });

        private void LoadTarps() => ReadSidecar(SidecarTarps, r =>
        {
            string first = r.ReadString();
            if (string.Equals(first, TarpSidecarV2Magic, StringComparison.Ordinal))
            {
                int count = ReadBoundedCount(r, 256);
                for (int i = 0; i < count; i++)
                {
                    uint bId = r.ReadUInt32();
                    string s = r.ReadString();
                    if (!string.IsNullOrEmpty(s) && TarpStateMsg.Fits(s))
                    {
                        _tarpPayloadByBubble[bId] = s;
                        if (bId != 0u) _latestTarpBubbleId = bId;
                    }
                }
            }
            else if (!string.IsNullOrEmpty(first) && TarpStateMsg.Fits(first))
            {
                _tarpPayloadByBubble[0u] = first;
            }
        });

        private void SaveAlarmClocks() => WriteSidecar(SidecarAlarmClock, w =>
        {
            w.Write(_alarmClocks.Count);
            foreach (var c in _alarmClocks.Values)
            {
                w.Write(c.InstanceId);
                w.Write(c.PrefabIndex);
                w.Write(c.Minute);
                w.Write(c.Enabled);
                w.Write(c.NextDue);
                w.Write(c.Cycle);
            }
        });

        private void LoadAlarmClocks() => ReadSidecar(SidecarAlarmClock, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                var c = new AlarmClockStateMsg
                {
                    Action = AlarmClockAction.Setting,
                    InstanceId = r.ReadInt32(),
                    PrefabIndex = r.ReadInt32(),
                    Minute = r.ReadInt32(),
                    Enabled = r.ReadBoolean(),
                    NextDue = r.ReadDouble(),
                    Cycle = r.ReadUInt32(),
                };
                if (c.InstanceId > 0 && IsFinite(c.NextDue))
                    _alarmClocks[c.InstanceId] = c;
            }
        });

        private void SaveClothesline() => WriteSidecar(SidecarClothesline, w =>
        {
            // Merge lines across all bubbles deduplicated by unordered (HookA, HookB) pair so
            // separate bubbles never clobber each other's clotheslines across checkpoints/restarts.
            var merged = new Dictionary<ulong, ClotheslineStateMsg.Line>();
            foreach (var kv in _clotheslineByBubble)
            {
                var lines = kv.Value?.Lines;
                if (lines == null) continue;
                for (int i = 0; i < lines.Length && merged.Count < 2048; i++)
                {
                    var line = lines[i];
                    if (line == null) continue;
                    uint a = unchecked((uint)Math.Min(line.HookA, line.HookB));
                    uint b = unchecked((uint)Math.Max(line.HookA, line.HookB));
                    ulong pairKey = ((ulong)a << 32) | b;
                    merged[pairKey] = line;
                }
            }
            var arr = new ClotheslineStateMsg.Line[merged.Count];
            merged.Values.CopyTo(arr, 0);
            var msg = new ClotheslineStateMsg { Lines = arr };
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            w.Write(writer.Length);
            w.Write(writer.Data, 0, writer.Length);
        });

        private void LoadClothesline() => ReadSidecar(SidecarClothesline, r =>
        {
            int len = ReadBoundedCount(r, 1024 * 1024);
            byte[] bytes = r.ReadBytes(len);
            var msg = new ClotheslineStateMsg();
            msg.Deserialize(new NetDataReader(bytes));
            _clotheslineByBubble[0u] = msg;
        });

        private void SaveSoupMugs() => WriteSidecar(SidecarSoupMug, w =>
        {
            w.Write(_soupMugs.Count);
            foreach (var m in _soupMugs.Values)
            {
                w.Write(m.InstanceId);
                w.Write(m.FoodPerUnit);
                w.Write(m.VitPerUnit);
                w.Write(m.ProtPerUnit);
                w.Write(m.Heat);
                w.Write(m.Spoil);
            }
        });

        private void LoadSoupMugs() => ReadSidecar(SidecarSoupMug, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                var m = new SoupMugStateMsg
                {
                    InstanceId = r.ReadInt32(),
                    FoodPerUnit = r.ReadSingle(),
                    VitPerUnit = r.ReadSingle(),
                    ProtPerUnit = r.ReadSingle(),
                    Heat = r.ReadSingle(),
                    Spoil = r.ReadSingle(),
                };
                if (m.InstanceId != 0 && IsFinite(m.FoodPerUnit) && IsFinite(m.VitPerUnit) &&
                    IsFinite(m.ProtPerUnit) && IsFinite(m.Heat) && IsFinite(m.Spoil))
                    _soupMugs[m.InstanceId] = m;
            }
        });

        private void SaveCompatItemDetails() => WriteSidecar(SidecarItemDetails, w =>
        {
            var live = new List<KeyValuePair<uint, PersistedCompatItemDetails>>(_compatItemDetails.Count);
            foreach (var kv in _compatItemDetails)
            {
                if (kv.Value == null || (string.IsNullOrEmpty(kv.Value.Hammock) && kv.Value.OvenDoor == 0))
                    continue;
                if (_db != null && _db.Items.TryGetValue(kv.Key, out ItemRecord rec) && rec.Placement == ItemPlacementKind.Tombstone)
                    continue;
                live.Add(kv);
            }
            w.Write(live.Count);
            for (int i = 0; i < live.Count; i++)
            {
                w.Write(live[i].Key);
                w.Write(live[i].Value.Hammock ?? "");
                w.Write(live[i].Value.OvenDoor);
            }
        });

        private void LoadCompatItemDetails() => ReadSidecar(SidecarItemDetails, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                uint itemId = r.ReadUInt32();
                string hammock = r.ReadString();
                byte ovenDoor = r.ReadByte();
                if (itemId == 0u) continue;
                if (hammock.Length > ItemDetails.MaxHammockLength) continue;
                if (ovenDoor > 2) ovenDoor = 0;
                if (string.IsNullOrEmpty(hammock) && ovenDoor == 0) continue;
                if (_db != null && _db.Items.TryGetValue(itemId, out ItemRecord rec) && rec.Placement == ItemPlacementKind.Tombstone)
                    continue;
                _compatItemDetails[itemId] = new PersistedCompatItemDetails
                {
                    Hammock = string.IsNullOrEmpty(hammock) ? null : hammock,
                    OvenDoor = ovenDoor,
                };
            }
        });


    }
}
