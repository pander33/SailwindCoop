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
            // Debounced colour can arrive after sale. Stored hulls still have a vessel row.
            if (TryReadVesselKey(msg.Key, out Guid vessel) && !_db.Vessels.ContainsKey(vessel)) return false;
            if (!_boatColors.ContainsKey(msg.Key) && _boatColors.Count >= MaxEntriesPerMap)
                return false;

            _boatColors[msg.Key] = new[] { msg.R, msg.G, msg.B, msg.A };
            SaveBoatColors();
            Broadcast(transport, peers, sender.NetId, ModFeatures.BoatColors, msg);
            return true;
        }

        // Both vendor save keys have four numeric components. Only an unoccupied
        // allocated-clone slot proves this is late mail; scene and opaque legacy keys
        // have no such guarantee. Stored boats still have their durable record.
        private static bool TryReadCloneSailSlot(string key, out ushort slot)
        {
            if (!TryFindBoatNumber(key, out int start, out int end, out slot) || start != 0 || end >= key.Length ||
                slot < WorldDatabase.FirstClonedBoatIndex ||
                (slot - WorldDatabase.FirstClonedBoatIndex) % WorldDatabase.ClonedBoatIndexStride != 0)
                return false;
            char separator = key[end];
            if (separator != ':' && separator != '/') return false;
            for (int component = 1; component <= 3; component++)
            {
                if (end >= key.Length || key[end++] != separator) return false;
                if (end < key.Length && key[end] == '-') end++;
                int digits = end;
                while (end < key.Length && IsDigit(key[end])) end++;
                if (end == digits) return false;
            }
            return end == key.Length;
        }

        private bool IsVacantCloneSail(string key) =>
            TryReadCloneSailSlot(key, out ushort slot) && !_db.TryGetVesselByBoatIndex(slot, out _);

        private bool HandleSailPaint(SailPaintMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.SailCustomization) == 0 || msg.BaselineEnd)
                return false;
            if (string.IsNullOrEmpty(msg.Key) || msg.Key.Length > SailPaintMsg.MaxKeyLength ||
                msg.Paint == null || msg.Paint.Length > SailPaintMsg.MaxPaintLength)
                return false;
            if (IsVacantCloneSail(msg.Key)) return true;
            if (msg.Paint.Length == 0)
            {
                _sailPaint.Remove(msg.Key);
            }
            else
            {
                if (!_sailPaint.ContainsKey(msg.Key) && _sailPaint.Count >= MaxEntriesPerMap)
                    return false;
                _sailPaint[msg.Key] = msg.Paint;
            }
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
                    return HandleMjolnir(msg, sender, transport, peers);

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
            if ((sender.ModFeatures & ModFeatures.SailDamage) == 0 || msg.Entries == null ||
                (!sender.IsBubbleLeader && (msg.ReplaceAll || msg.RepairAck)))
                return false;
            if (msg.Entries.Length > MaxEntriesPerMap)
                return false;

            var entryKeys = new HashSet<string>(StringComparer.Ordinal);
            bool hasRetired = false;
            for (int i = 0; i < msg.Entries.Length; i++)
            {
                SailDamageEntry e = msg.Entries[i];
                if (e == null || string.IsNullOrEmpty(e.Key) || e.Key.Length > MaxStringChars ||
                    e.Values == null || e.Values.Length != SailDamageEntry.ValueCount)
                    return false;
                for (int j = 0; j < SailDamageEntry.ValueCount; j++)
                    if (!IsFinite(e.Values[j]) || e.Values[j] < 0f || e.Values[j] > 1f)
                        return false;
                if (IsVacantCloneSail(e.Key))
                {
                    hasRetired = true;
                    continue;
                }
                entryKeys.Add(e.Key);
            }
            if (hasRetired)
            {
                if (entryKeys.Count == 0)
                {
                    // The authoritative delta normally consumes its preceding unicast ack.
                    if (sender.IsBubbleLeader && !msg.ReplaceAll && !msg.RepairAck)
                        _lastSailRepairAckNetByBubble.Remove(sender.BubbleId);
                    return true;
                }
                msg = new SailDamageMsg { Entries = Array.FindAll(msg.Entries, e => entryKeys.Contains(e.Key)),
                    ReplaceAll = msg.ReplaceAll, RepairAck = msg.RepairAck };
            }

            if (!sender.IsBubbleLeader)
            {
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

        private bool HandleTarp(TarpStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.TentandPlank) == 0 || msg.Payload == null)
                return false;
            if (!TarpStateMsg.Fits(msg.Payload))
                return false;

            return ApplyStableTarps(msg, sender, transport, peers);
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


        internal void ForgetSoldVesselSails(ushort boat)
        {
            if (PruneStringKeyedMapByBoat(_sailPaint, boat, out _)) SaveSailPaint();
            if (PruneStringKeyedMapByBoat(_sailDamage, boat, out _)) SaveSailDamage();
            // An in-flight repair for the retired sail must not claim an acknowledgement
            // for a different sailor when this slot is bought again.
            for (int i = _sailRepairTargets.Count; i > 0; i--)
            {
                var target = _sailRepairTargets.Dequeue();
                if (target.Keys == null || target.Keys.RemoveWhere(key =>
                    TryReadCloneSailSlot(key, out ushort slot) && slot == boat) == 0 || target.Keys.Count != 0)
                    _sailRepairTargets.Enqueue(target);
            }
        }

        // The WAL sale must clear the same keys even if the process dies before the live
        // coordinator is notified, or if WAL replay later buys a different hull in this slot.
        internal static void ForgetPersistedSoldVesselSails(WorldDatabase db, ushort boat)
        {
            if (boat == 0) return;
            PruneSailSidecar(db, SidecarSailPaint, boat, true);
            PruneSailSidecar(db, SidecarSailDamage, boat, false);
        }

        private static void PruneSailSidecar(WorldDatabase db, string sidecar, ushort boat, bool paint)
        {
            if (!db.Sidecars.TryGetValue(sidecar, out byte[] blob) || blob == null) return;
            ReadSidecar(db, sidecar, r =>
            {
                int count = ReadBoundedCount(r, MaxEntriesPerMap);
                using var ms = new MemoryStream();
                using var w = new BinaryWriter(ms, Encoding.UTF8);
                w.Write(SidecarMagic);
                w.Write(count);
                int kept = 0;
                for (int i = 0; i < count; ++i)
                {
                    long start = r.BaseStream.Position;
                    string key = r.ReadString();
                    if (paint) r.ReadString();
                    else for (int j = 0; j < SailDamageEntry.ValueCount; ++j) r.ReadSingle();
                    if (TryFindBoatNumber(key, out _, out _, out ushort slot) && slot == boat) continue;
                    w.Write(blob, (int)start, (int)(r.BaseStream.Position - start));
                    ++kept;
                }
                // Never rewrite a partially read or unknown trailing format.
                if (kept == count || r.BaseStream.Position != r.BaseStream.Length) return;
                ms.Position = sizeof(uint);
                w.Write(kept);
                w.Flush();
                db.Sidecars[sidecar] = ms.ToArray();
            });
        }
        internal int ForgetVesselPaint(Guid vesselId)
        {
            if (vesselId == Guid.Empty) return 0;
            string key = "vessel:" + vesselId.ToString("N");
            int removed = 0;
            foreach (string part in new[] { " hull", " cabin", " trim" })
                if (_boatColors.Remove(key + part)) removed++;
            if (removed > 0) SaveBoatColors();
            return removed;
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
            bool pruned = false;
            for (int i = 0; i < count; i++)
            {
                string key = r.ReadString();
                float cr = r.ReadSingle(), cg = r.ReadSingle(), cb = r.ReadSingle(), ca = r.ReadSingle();
                if (TryReadVesselKey(key, out Guid vessel) && !_db.Vessels.ContainsKey(vessel))
                {
                    // The coordinator hydrates after WAL replay. A sold vessel no longer has a row,
                    // unlike a stored vessel. This also cleans old saves made before sale cleanup.
                    pruned = true;
                    continue;
                }
                if (!string.IsNullOrEmpty(key) && IsFinite(cr) && IsFinite(cg) && IsFinite(cb) && IsFinite(ca))
                    _boatColors[key] = new[] { cr, cg, cb, ca };
            }
            // Only rewrite after reading the complete sidecar.
            if (pruned) SaveBoatColors();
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
                // Older worlds hold cleared sails as empty values.
                if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(val)) _sailPaint[key] = val;
            }
            // An empty list is a baseline too: every sail was cleared, and a joiner must be told so.
            _hasSailPaintBaseline = true;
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
            _hasSailDamageBaseline = true; // An explicit empty sidecar also replaces stale local damage.
        });

        private void LoadPlayerHomes()
        {
            _hasPlayerHomeBaseline = PlayerHomeDeeds.ReadLegacy(_db, out var ids);
            _playerHomes.Clear();
            if (_hasPlayerHomeBaseline) _playerHomes.UnionWith(ids);
        }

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

        private void SaveCompatItemDetails()
        {
            if (!_db.Sidecars.ContainsKey(SidecarItemDetails) && !CheckpointWriter.HasSidecarRoom(_db,1)) return;
            WriteSidecar(SidecarItemDetails, w =>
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
        }

        private void LoadCompatItemDetails()
        {
            foreach (var row in ReadStoredItemDetails(_db))
                _compatItemDetails[row.Key] = row.Value;
        }

        // Old SMC1 records never carried a prefab or explicit unhang. Read the
        // same bounded checkpoint cut for rejoin and native export, without
        // touching the database or accepting half a corrupt legacy sidecar.
        internal static Dictionary<uint, PersistedCompatItemDetails> ReadStoredItemDetails(WorldDatabase db)
        {
            var result = new Dictionary<uint, PersistedCompatItemDetails>();
            ReadSidecar(db, SidecarItemDetails, r =>
            {
                int count = ReadBoundedCount(r, MaxEntriesPerMap);
                var rows = new Dictionary<uint, PersistedCompatItemDetails>(count);
                var seen = new HashSet<uint>();
                for (int i = 0; i < count; i++)
                {
                    uint id = r.ReadUInt32();
                    string hammock = r.ReadString();
                    byte oven = r.ReadByte();
                    if (!seen.Add(id)) return; // the original writer emitted exactly one row per instance
                    if (id == 0 || hammock.Length > ItemDetails.MaxHammockLength) continue;
                    if (oven > 2) oven = 0;
                    db.Items.TryGetValue(id, out var item);
                    if (item?.Placement == ItemPlacementKind.Tombstone) continue;
                    bool positive = id <= int.MaxValue && item?.ItemId == id && item.PrefabIndex > 0 && hammock.Length != 0;
                    if (positive || oven != 0)
                        rows[id] = new PersistedCompatItemDetails { Hammock = positive ? hammock : null,
                            LegacyHammockPrefab = positive ? item.PrefabIndex : 0, OvenDoor = oven };
                }
                if (r.BaseStream.Position == r.BaseStream.Length) result = rows;
            });
            return result;
        }


    }
}
