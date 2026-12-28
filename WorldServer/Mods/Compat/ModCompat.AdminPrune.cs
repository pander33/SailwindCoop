using System;
using System.Collections.Generic;
using System.Globalization;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        /// <summary>
        /// Prunes entity-keyed persisted compat sidecar records for deleted vessels and/or items.
        /// Used by administrative hard-delete operations (Stage 3c &amp; Stage 5).
        /// </summary>
        public int PruneDeletedEntities(ushort deletedBoatIndex, IReadOnlyCollection<uint> deletedItemIds)
            => PruneDeletedEntities(deletedBoatIndex, deletedItemIds, Guid.Empty, Guid.Empty, null, null);

        public int PruneDeletedEntities(ushort deletedBoatIndex, IReadOnlyCollection<uint> deletedItemIds,
            Guid deletedVesselId, Guid deletedPlayerId = default(Guid),
            IWorldServerTransport transport = null, IReadOnlyList<ModCompatSenderContext> peers = null)
        {
            int removed = 0;
            bool loansChanged = false;
            bool financedChanged = false;
            List<uint> changedClotheslineBubbles = null;
            HashSet<int> itemSet = null;
            if (deletedItemIds != null && deletedItemIds.Count > 0)
            {
                itemSet = new HashSet<int>();
                foreach (uint id in deletedItemIds)
                {
                    if (id != 0u) itemSet.Add(unchecked((int)id));
                }
            }

            if (deletedBoatIndex != 0)
            {
                if (PruneStringKeyedMapByBoat(_boatColors, deletedBoatIndex, out int n))
                {
                    removed += n;
                    SaveBoatColors();
                }
                if (PruneStringKeyedMapByBoat(_sailPaint, deletedBoatIndex, out n))
                {
                    removed += n;
                    SaveSailPaint();
                }
                if (PruneStringKeyedMapByBoat(_sailDamage, deletedBoatIndex, out n))
                {
                    removed += n;
                    SaveSailDamage();
                }
            }

            if (deletedVesselId != Guid.Empty)
            {
                if (!_petStoreBlocked && (_vesselPets.Remove(deletedVesselId) | _petScenes.Remove(deletedVesselId)))
                {
                    removed++;
                    SaveStablePets();
                }
                if (!_tarpStoreBlocked)
                {
                    int tarpRemoved = RemoveMatchingTarps(_tarpRecords, deletedVesselId);
                    if (tarpRemoved > 0)
                    {
                        removed += tarpRemoved;
                        SaveStableTarps();
                    }
                    int tarpTombRemoved = RemoveMatchingTarps(_tarpTombstones, deletedVesselId);
                    if (tarpTombRemoved > 0)
                    {
                        removed += tarpTombRemoved;
                        SaveTarpStore(StableTarpTombstones, _tarpTombstones);
                    }
                }
            }

            if (deletedBoatIndex != 0 || (itemSet != null && itemSet.Count > 0))
            {
                var hookRemove = new List<string>();
                foreach (var kv in _hooks)
                {
                    HookAttachmentMsg h = kv.Value;
                    if (h == null) { hookRemove.Add(kv.Key); continue; }
                    if ((deletedBoatIndex != 0 && h.BoatIndex == deletedBoatIndex) ||
                        (itemSet != null && (itemSet.Contains(h.HookId) || itemSet.Contains(h.ItemId))))
                    {
                        hookRemove.Add(kv.Key);
                    }
                }
                if (hookRemove.Count > 0)
                {
                    for (int i = 0; i < hookRemove.Count; i++) _hooks.Remove(hookRemove[i]);
                    removed += hookRemove.Count;
                    SaveHooks();
                }
            }

            if (_config.OwnerBoundFinancedCargo && ((itemSet != null && itemSet.Count > 0) || deletedPlayerId != Guid.Empty))
            {
                int loansRemoved = PruneLoanBook(itemSet, deletedPlayerId);
                if (loansRemoved > 0)
                {
                    removed += loansRemoved;
                    loansChanged = true;
                }
            }

            if (itemSet != null && itemSet.Count > 0)
            {
                bool keepsakesChanged = false;
                var rackRemove = new List<long>();
                foreach (var kv in _keepsakeRacks)
                {
                    if (kv.Value == null || itemSet.Contains(kv.Value.HolderId) || itemSet.Contains(kv.Value.ItemId))
                        rackRemove.Add(kv.Key);
                }
                for (int i = 0; i < rackRemove.Count; i++)
                {
                    _keepsakeRacks.Remove(rackRemove[i]);
                    removed++;
                    keepsakesChanged = true;
                }

                var incenseRemove = new List<int>();
                foreach (int holderId in _keepsakeIncense.Keys)
                {
                    if (itemSet.Contains(holderId))
                        incenseRemove.Add(holderId);
                }
                for (int i = 0; i < incenseRemove.Count; i++)
                {
                    _keepsakeIncense.Remove(incenseRemove[i]);
                    removed++;
                    keepsakesChanged = true;
                }
                if (keepsakesChanged)
                    SaveKeepsakes();

                if (_hasFinancedCargo && _financedInstanceIds != null && _financedInstanceIds.Length > 0)
                {
                    var kept = new List<int>(_financedInstanceIds.Length);
                    int dropped = 0;
                    for (int i = 0; i < _financedInstanceIds.Length; i++)
                    {
                        int id = _financedInstanceIds[i];
                        if (itemSet.Contains(id)) dropped++;
                        else kept.Add(id);
                    }
                    if (dropped > 0)
                    {
                        _financedInstanceIds = kept.ToArray();
                        removed += dropped;
                        financedChanged = true;
                        SaveFinancedCargo();
                    }
                }

                int clocksRemoved = RemoveMatchingIntKeys(_alarmClocks, itemSet);
                if (clocksRemoved > 0)
                {
                    removed += clocksRemoved;
                    SaveAlarmClocks();
                }

                int mugsRemoved = RemoveMatchingIntKeys(_soupMugs, itemSet);
                if (mugsRemoved > 0)
                {
                    removed += mugsRemoved;
                    SaveSoupMugs();
                }

                int paintingsRemoved = RemoveMatchingIntKeys(_paintings, itemSet);
                if (paintingsRemoved > 0)
                {
                    removed += paintingsRemoved;
                    SavePaintings();
                }

                int clothesRemoved = PruneClotheslineByItems(itemSet, out changedClotheslineBubbles);
                if (clothesRemoved > 0)
                {
                    removed += clothesRemoved;
                    SaveClothesline();
                }

                int detailsRemoved = RemoveMatchingUIntKeys(_compatItemDetails, deletedItemIds);
                if (detailsRemoved > 0)
                {
                    removed += detailsRemoved;
                    SaveCompatItemDetails();
                }

                int hammocksRemoved = RemoveMatchingUIntKeys(_hammockSave, deletedItemIds);
                if (hammocksRemoved > 0)
                {
                    removed += hammocksRemoved;
                    HammockSaveLedger.Write(_db, _hammockSave);
                }
            }

            if (transport != null && peers != null && peers.Count > 0)
            {
                if (loansChanged)
                {
                    for (int i = 0; i < peers.Count; i++)
                    {
                        var peer = peers[i];
                        if (peer != null && peer.IsPlaying && peer.SessionId != 0 &&
                            (peer.ModFeatures & LoanFeatures) == LoanFeatures)
                            transport.SendToPeer(peer.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, LoanView(peer.PlayerId));
                    }
                }
                else if (financedChanged)
                {
                    Broadcast(transport, peers, 0u, ModFeatures.EconomyOverhaul, new FinancedCargoMsg
                    {
                        Enabled = _financedEnabled,
                        InstanceIds = (int[])(_financedInstanceIds ?? Array.Empty<int>()).Clone(),
                    });
                }

                if (changedClotheslineBubbles != null && changedClotheslineBubbles.Count > 0)
                {
                    for (int bi = 0; bi < changedClotheslineBubbles.Count; bi++)
                    {
                        uint bubbleId = changedClotheslineBubbles[bi];
                        if (!_clotheslineByBubble.TryGetValue(bubbleId, out ClotheslineStateMsg lineMsg) || lineMsg == null) continue;
                        var cloned = CloneClothesline(lineMsg);
                        for (int pi = 0; pi < peers.Count; pi++)
                        {
                            var peer = peers[pi];
                            if (peer != null && peer.IsPlaying && peer.SessionId != 0 &&
                                (peer.ModFeatures & ModFeatures.Clothesline) != 0 &&
                                (bubbleId == 0u || peer.BubbleId == bubbleId))
                                transport.SendToPeer(peer.SessionId, PeerExt.ChannelFor(MsgType.ClotheslineState), DeliveryMethod.ReliableOrdered, cloned);
                        }
                    }
                }
            }

            return removed;
        }

        private static int RemoveMatchingTarps(SortedDictionary<string, AnchoredTarp> store, Guid deletedVesselId)
        {
            if (store == null || store.Count == 0 || deletedVesselId == Guid.Empty) return 0;
            List<string> dead = null;
            foreach (var kv in store)
            {
                if (kv.Value == null || kv.Value.Vessel == deletedVesselId)
                    (dead ?? (dead = new List<string>())).Add(kv.Key);
            }
            if (dead == null) return 0;
            for (int i = 0; i < dead.Count; i++)
                store.Remove(dead[i]);
            return dead.Count;
        }

        private int PruneClotheslineByItems(HashSet<int> itemSet, out List<uint> changedBubbles)
        {
            changedBubbles = null;
            if (_clotheslineByBubble == null || _clotheslineByBubble.Count == 0 || itemSet == null || itemSet.Count == 0)
                return 0;
            int removed = 0;
            foreach (var kv in _clotheslineByBubble)
            {
                var msg = kv.Value;
                if (msg?.Lines == null || msg.Lines.Length == 0) continue;
                bool changed = false;
                var keptLines = new List<ClotheslineStateMsg.Line>(msg.Lines.Length);
                for (int i = 0; i < msg.Lines.Length; i++)
                {
                    var line = msg.Lines[i];
                    if (line == null || itemSet.Contains(line.HookA) || itemSet.Contains(line.HookB))
                    {
                        removed++;
                        changed = true;
                        continue;
                    }
                    if (line.Items != null && line.Items.Length > 0)
                    {
                        var keptHung = new List<ClotheslineStateMsg.Hung>(line.Items.Length);
                        bool hungChanged = false;
                        for (int h = 0; h < line.Items.Length; h++)
                        {
                            if (itemSet.Contains(line.Items[h].Item))
                            {
                                removed++;
                                hungChanged = true;
                            }
                            else
                            {
                                keptHung.Add(line.Items[h]);
                            }
                        }
                        if (hungChanged)
                        {
                            line.Items = keptHung.ToArray();
                            changed = true;
                        }
                    }
                    keptLines.Add(line);
                }
                if (changed)
                {
                    msg.Lines = keptLines.ToArray();
                    (changedBubbles ?? (changedBubbles = new List<uint>())).Add(kv.Key);
                }
            }
            return removed;
        }

        private static int RemoveMatchingUIntKeys<T>(Dictionary<uint, T> map, IReadOnlyCollection<uint> targets)
        {
            if (map == null || map.Count == 0 || targets == null || targets.Count == 0) return 0;
            int removed = 0;
            foreach (uint id in targets)
            {
                if (id != 0u && map.Remove(id))
                    removed++;
            }
            return removed;
        }

        private static int RemoveMatchingIntKeys<T>(Dictionary<int, T> map, HashSet<int> targets)
        {
            if (map == null || map.Count == 0 || targets == null || targets.Count == 0) return 0;
            List<int> dead = null;
            foreach (int key in map.Keys)
            {
                if (targets.Contains(key))
                    (dead ?? (dead = new List<int>())).Add(key);
            }
            if (dead == null) return 0;
            for (int i = 0; i < dead.Count; i++)
                map.Remove(dead[i]);
            return dead.Count;
        }

        private static bool PruneStringKeyedMapByBoat<T>(Dictionary<string, T> map, ushort boatIndex, out int removedCount)
        {
            removedCount = 0;
            if (map == null || map.Count == 0 || boatIndex == 0) return false;
            string token = boatIndex.ToString(CultureInfo.InvariantCulture);
            List<string> dead = null;
            foreach (string key in map.Keys)
            {
                if (KeyReferencesBoatIndex(key, token))
                    (dead ?? (dead = new List<string>())).Add(key);
            }
            if (dead == null) return false;
            for (int i = 0; i < dead.Count; i++)
                map.Remove(dead[i]);
            removedCount = dead.Count;
            return true;
        }

        private static bool KeyReferencesBoatIndex(string key, string boatToken)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(boatToken)) return false;
            int idx = 0;
            while (idx <= key.Length - boatToken.Length)
            {
                int found = key.IndexOf(boatToken, idx, StringComparison.Ordinal);
                if (found < 0) return false;
                bool leftOk = found == 0 || !char.IsDigit(key[found - 1]);
                int end = found + boatToken.Length;
                bool rightOk = end == key.Length || !char.IsDigit(key[end]);
                if (leftOk && rightOk)
                {
                    // Require standard prefix/delimiter context (start of key, ':', '_', '#', '(', '|', '/')
                    if (found == 0 || key[found - 1] == ':' || key[found - 1] == '_' ||
                        key[found - 1] == '#' || key[found - 1] == '(' || key[found - 1] == '|' ||
                        key[found - 1] == '/' || key[found - 1] == ' ')
                        return true;
                }
                idx = found + 1;
            }
            return false;
        }
    }
}
