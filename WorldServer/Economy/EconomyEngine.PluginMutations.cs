using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        private sealed class MarketPriceModifierEntry
        {
            public string Id = "";
            public string OwnerKey = "";
            public Func<int, int, float, float> Fn;
            public Action<Exception> FaultHandler;
        }

        private readonly List<MarketPriceModifierEntry> _marketPriceModifiers = new List<MarketPriceModifierEntry>();

        public IDisposable RegisterMarketPriceModifier(string modifierId, Func<int, int, float, float> modifier, string ownerKey = "", Action<Exception> faultHandler = null)
        {
            if (string.IsNullOrWhiteSpace(modifierId)) throw new ArgumentException("Modifier id required.", nameof(modifierId));
            if (modifier == null) throw new ArgumentNullException(nameof(modifier));
            string cleanId = modifierId.Trim();
            lock (_txLock)
            {
                for (int i = _marketPriceModifiers.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_marketPriceModifiers[i].Id, cleanId, StringComparison.OrdinalIgnoreCase))
                        _marketPriceModifiers.RemoveAt(i);
                }
                _marketPriceModifiers.Add(new MarketPriceModifierEntry
                {
                    Id = cleanId,
                    OwnerKey = ownerKey ?? "",
                    Fn = modifier,
                    FaultHandler = faultHandler,
                });
            }
            return new MarketModifierDisposer(this, cleanId);
        }

        public void UnregisterMarketPriceModifier(string modifierId)
        {
            if (string.IsNullOrWhiteSpace(modifierId)) return;
            lock (_txLock)
            {
                for (int i = _marketPriceModifiers.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_marketPriceModifiers[i].Id, modifierId.Trim(), StringComparison.OrdinalIgnoreCase))
                        _marketPriceModifiers.RemoveAt(i);
                }
            }
        }

        public void UnregisterMarketPriceModifiersByOwner(string ownerKey)
        {
            if (string.IsNullOrWhiteSpace(ownerKey)) return;
            lock (_txLock)
            {
                for (int i = _marketPriceModifiers.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_marketPriceModifiers[i].OwnerKey, ownerKey, StringComparison.OrdinalIgnoreCase))
                        _marketPriceModifiers.RemoveAt(i);
                }
            }
        }

        public float ApplyMarketPriceModifiers(int portId, int goodIndex, float basePrice)
        {
            float price = basePrice;
            MarketPriceModifierEntry[] snapshot;
            lock (_txLock)
            {
                if (_marketPriceModifiers.Count == 0) return price;
                snapshot = _marketPriceModifiers.ToArray();
            }
            for (int i = 0; i < snapshot.Length; i++)
            {
                try
                {
                    float next = snapshot[i].Fn(portId, goodIndex, price);
                    if (!float.IsNaN(next) && !float.IsInfinity(next) && next >= 0f)
                        price = next;
                }
                catch (Exception ex)
                {
                    try { snapshot[i].FaultHandler?.Invoke(ex); } catch { }
                }
            }
            return price;
        }

        private static bool IsFiniteVec3(Vector3 v)
            => !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
               !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
               !float.IsNaN(v.z) && !float.IsInfinity(v.z);

        private static Quaternion NormalizeQuatOrIdentity(Quaternion q)
        {
            double lenSq = (double)q.x * q.x + (double)q.y * q.y + (double)q.z * q.z + (double)q.w * q.w;
            if (double.IsNaN(lenSq) || double.IsInfinity(lenSq) || lenSq < 1e-8)
                return Quaternion.identity;
            float inv = (float)(1.0 / Math.Sqrt(lenSq));
            return new Quaternion(q.x * inv, q.y * inv, q.z * inv, q.w * inv);
        }

        private sealed class MarketModifierDisposer : IDisposable
        {
            private readonly EconomyEngine _engine;
            private readonly string _id;
            private bool _disposed;
            public MarketModifierDisposer(EconomyEngine engine, string id) { _engine = engine; _id = id; }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _engine.UnregisterMarketPriceModifier(_id);
            }
        }

        public bool AdjustCrewTreasuryExplicit(Guid crewId, int currencyRegion, int delta, bool allowDebt, long nowUtcMs, out string error)
        {
            error = "";
            if (crewId == Guid.Empty || currencyRegion < 0 || currencyRegion >= 4)
            {
                error = "Invalid crew or currency region.";
                return false;
            }
            lock (_txLock)
            {
                if (!_db.Crews.TryGetValue(crewId, out CrewRecord crew) || crew == null)
                {
                    error = "Crew not found.";
                    return false;
                }
                int current = crew.Treasury != null && currencyRegion < crew.Treasury.Length ? crew.Treasury[currencyRegion] : 0;
                long next = (long)current + delta;
                if (!allowDebt && next < 0L)
                {
                    error = "Insufficient crew treasury funds.";
                    return false;
                }
                int clamped = next > int.MaxValue ? int.MaxValue : (next < int.MinValue ? int.MinValue : (int)next);
                int appliedDelta = clamped - current;
                ulong opId = CommitCrewMutation(Guid.Empty, CrewMutationSubOp.PluginAdjustTreasury, nowUtcMs, bw =>
                {
                    bw.Write(crewId.ToByteArray());
                    bw.Write(currencyRegion);
                    bw.Write(clamped);
                }, () => ApplyPluginAdjustTreasury(crewId, currencyRegion, clamped));
                NotifyCommittedCrewEconomyOp(opId, WalOpKind.WalletDelta, crew.LeaderPlayerId, -1, appliedDelta, currencyRegion, 0, nowUtcMs);
                return true;
            }
        }

        private void ApplyPluginAdjustTreasury(Guid crewId, int currencyRegion, int newValue)
        {
            if (_db.Crews.TryGetValue(crewId, out CrewRecord crew) && crew != null &&
                crew.Treasury != null && currencyRegion >= 0 && currencyRegion < crew.Treasury.Length)
            {
                crew.Treasury[currencyRegion] = newValue;
            }
        }

        public bool PluginCreateContract(
            int originPortId,
            int destinationPortId,
            int goodPrefabIndex,
            int goodCount,
            int totalPrice,
            int currencyIndex,
            int dueDay,
            Guid crewId,
            long nowUtcMs,
            out Guid contractId,
            out string error)
        {
            contractId = Guid.Empty;
            error = "";
            if (goodCount <= 0 || goodCount > 64 || currencyIndex < 0 || currencyIndex >= 4 || crewId == Guid.Empty)
            {
                error = "Invalid contract parameters.";
                return false;
            }
            lock (_txLock)
            {
                if (!_db.Crews.TryGetValue(crewId, out CrewRecord crew) || crew == null)
                {
                    error = "Crew not found.";
                    return false;
                }
                contractId = Guid.NewGuid();
                Guid cid = contractId;
                CommitCrewMutation(crew.LeaderPlayerId, CrewMutationSubOp.PluginCreateContract, nowUtcMs, bw =>
                {
                    bw.Write(cid.ToByteArray());
                    bw.Write(crewId.ToByteArray());
                    bw.Write(originPortId);
                    bw.Write(destinationPortId);
                    bw.Write(goodPrefabIndex);
                    bw.Write(goodCount);
                    bw.Write(totalPrice);
                    bw.Write(currencyIndex);
                    bw.Write(dueDay);
                }, () => ApplyPluginCreateContract(cid, crewId, originPortId, destinationPortId, goodPrefabIndex, goodCount, totalPrice, currencyIndex, dueDay));
                return true;
            }
        }

        private void ApplyPluginCreateContract(Guid contractId, Guid crewId, int originPortId, int destinationPortId, int goodPrefabIndex, int goodCount, int totalPrice, int currencyIndex, int dueDay)
        {
            var rec = new ContractRecord
            {
                ContractId = contractId,
                CrewId = crewId,
                OriginPortId = originPortId,
                DestinationPortId = destinationPortId,
                GoodPrefabIndex = goodPrefabIndex,
                GoodCount = goodCount,
                DeliveredCount = 0,
                TotalPrice = totalPrice,
                CurrencyIndex = currencyIndex,
                DueDay = dueDay,
                Completed = false,
                Abandoned = false,
            };
            _db.Contracts[contractId] = rec;
            if (_db.Crews.TryGetValue(crewId, out CrewRecord crew) && crew != null && !crew.ActiveContracts.Contains(contractId))
                crew.ActiveContracts.Add(contractId);
        }

        public bool PluginCompleteContract(Guid contractId, long nowUtcMs, out string error)
        {
            error = "";
            if (contractId == Guid.Empty)
            {
                error = "ContractId required.";
                return false;
            }
            lock (_txLock)
            {
                if (!_db.Contracts.TryGetValue(contractId, out ContractRecord contract) || contract == null)
                {
                    error = "Contract not found.";
                    return false;
                }
                if (contract.Completed)
                {
                    error = "Contract already completed.";
                    return false;
                }
                Guid crewId = contract.CrewId;
                int reward = contract.TotalPrice;
                int currency = contract.CurrencyIndex;
                Guid leaderId = _db.Crews.TryGetValue(crewId, out CrewRecord c) && c != null ? c.LeaderPlayerId : Guid.Empty;
                ulong opId = CommitCrewMutation(leaderId, CrewMutationSubOp.PluginCompleteContract, nowUtcMs, bw =>
                {
                    bw.Write(contractId.ToByteArray());
                }, () => ApplyPluginCompleteContract(contractId));
                NotifyCommittedCrewEconomyOp(opId, WalOpKind.MissionDeliver, leaderId, contract.DestinationPortId, reward, currency, 0, nowUtcMs);
                return true;
            }
        }

        private void ApplyPluginCompleteContract(Guid contractId)
        {
            if (!_db.Contracts.TryGetValue(contractId, out ContractRecord contract) || contract == null) return;
            contract.Completed = true;
            contract.DeliveredCount = contract.GoodCount;
            if (_db.Crews.TryGetValue(contract.CrewId, out CrewRecord crew) && crew != null)
            {
                crew.ActiveContracts.Remove(contractId);
                if (contract.TotalPrice > 0 && contract.CurrencyIndex >= 0 && contract.CurrencyIndex < 4)
                {
                    if (crew.UseSharedTreasury)
                    {
                        crew.Treasury[contract.CurrencyIndex] = SaturatingAdd(crew.Treasury[contract.CurrencyIndex], contract.TotalPrice);
                    }
                    else if (crew.LeaderPlayerId != Guid.Empty && _db.Players.TryGetValue(crew.LeaderPlayerId, out PlayerRecord leader) && leader != null)
                    {
                        leader.Currencies[contract.CurrencyIndex] = SaturatingAdd(leader.Currencies[contract.CurrencyIndex], contract.TotalPrice);
                    }
                }
            }
        }

        public bool PluginSpawnVessel(
            int prefabIndex,
            Guid ownerCrewId,
            Guid ownerPlayerId,
            VesselSpawnPlan spawnPlan,
            long nowUtcMs,
            out VesselRecord spawned,
            out string error)
        {
            spawned = null;
            error = "";
            if (prefabIndex <= 0)
            {
                error = "Invalid vessel prefab index.";
                return false;
            }
            if (!IsFiniteVec3(spawnPlan.RealPos))
            {
                error = "Invalid non-finite vessel position.";
                return false;
            }
            lock (_txLock)
            {
                if (ownerCrewId != Guid.Empty && !_db.Crews.ContainsKey(ownerCrewId))
                {
                    error = "Target owner crew not found.";
                    return false;
                }
                ushort boatIdx = _db.AllocateClonedBoatIndex();
                if (boatIdx < WorldDatabase.FirstClonedBoatIndex)
                {
                    error = "Maximum cloned vessel capacity reached.";
                    return false;
                }
                Guid vesselId = Guid.NewGuid();
                Vector3 pos = spawnPlan.RealPos;
                Quaternion rot = NormalizeQuatOrIdentity(spawnPlan.Rot);
                bool anchorSet = spawnPlan.AnchorSet;
                float anchorLen = spawnPlan.AnchorLength;
                bool needsMoor = spawnPlan.NeedsInitialDockMooring;

                CommitCrewMutation(ownerPlayerId, CrewMutationSubOp.PluginSpawnVessel, nowUtcMs, bw =>
                {
                    bw.Write(vesselId.ToByteArray());
                    bw.Write(boatIdx);
                    bw.Write(prefabIndex);
                    bw.Write(ownerCrewId.ToByteArray());
                    bw.Write(ownerPlayerId.ToByteArray());
                    bw.Write(pos.x); bw.Write(pos.y); bw.Write(pos.z);
                    bw.Write(rot.x); bw.Write(rot.y); bw.Write(rot.z); bw.Write(rot.w);
                    bw.Write(anchorSet);
                    bw.Write(anchorLen);
                    bw.Write(needsMoor);
                }, () => ApplyPluginSpawnVessel(vesselId, boatIdx, prefabIndex, ownerCrewId, ownerPlayerId, pos, rot, anchorSet, anchorLen, needsMoor));

                _db.Vessels.TryGetValue(vesselId, out spawned);
                return spawned != null;
            }
        }

        private void ApplyPluginSpawnVessel(Guid vesselId, ushort boatIdx, int prefabIndex, Guid ownerCrewId, Guid ownerPlayerId, Vector3 pos, Quaternion rot, bool anchorSet, float anchorLen, bool needsMoor)
        {
            var plan = new VesselSpawnPlan(pos, rot, anchorSet, anchorLen, needsMoor, usedPierBerth: needsMoor, portIndex: -1);
            VesselRecord vessel = VesselSpawnService.CreateVesselRecord(
                vesselId,
                boatIdx,
                1u,
                prefabIndex,
                ownerCrewId,
                ownerPlayerId,
                0,
                plan,
                isStarterVessel: false,
                starterRegion: 0);
            _db.Vessels[vesselId] = vessel;
            _db.VesselByBoatIndex[boatIdx] = vesselId;
            if (ownerCrewId != Guid.Empty && _db.Crews.TryGetValue(ownerCrewId, out CrewRecord crew) && crew != null && !crew.OwnedVesselIds.Contains(vesselId))
                crew.OwnedVesselIds.Add(vesselId);
        }

        public bool PluginSpawnItem(
            int prefabIndex,
            ItemPlacementKind placement,
            Guid vesselId,
            Vector3 pos,
            Quaternion rot,
            Guid ownerPlayerId,
            Guid ownerCrewId,
            long nowUtcMs,
            out ItemRecord spawned,
            out string error)
        {
            spawned = null;
            error = "";
            if (prefabIndex < 0)
            {
                error = "Invalid item prefab index.";
                return false;
            }
            // This API has no parent item or holder argument.
            if ((placement != ItemPlacementKind.WorldShore && placement != ItemPlacementKind.VesselDeck && placement != ItemPlacementKind.Fixture) ||
                (placement == ItemPlacementKind.WorldShore) != (vesselId == Guid.Empty))
            {
                error = "Invalid item placement.";
                return false;
            }
            if (!IsFiniteVec3(pos))
            {
                error = "Invalid non-finite item position.";
                return false;
            }
            rot = NormalizeQuatOrIdentity(rot);
            lock (_txLock)
            {
                if (vesselId != Guid.Empty && (!_db.Vessels.TryGetValue(vesselId, out var target) || target.IsStored))
                {
                    error = "Target vessel not found.";
                    return false;
                }
                uint itemId = PeekNextItemId();
                CommitCrewMutation(ownerPlayerId, CrewMutationSubOp.PluginItemMutation, nowUtcMs, bw =>
                {
                    bw.Write((byte)1); // spawn
                    bw.Write(itemId);
                    bw.Write(prefabIndex);
                    bw.Write((byte)placement);
                    bw.Write(vesselId.ToByteArray());
                    bw.Write(pos.x); bw.Write(pos.y); bw.Write(pos.z);
                    bw.Write(rot.x); bw.Write(rot.y); bw.Write(rot.z); bw.Write(rot.w);
                    bw.Write(ownerPlayerId.ToByteArray());
                    bw.Write(ownerCrewId.ToByteArray());
                }, () => ApplyPluginSpawnItem(itemId, prefabIndex, placement, vesselId, pos, rot, ownerPlayerId, ownerCrewId));

                _db.Items.TryGetValue(itemId, out spawned);
                return spawned != null;
            }
        }

        public bool PluginDespawnItem(uint itemId, long nowUtcMs, out string error)
        {
            error = "";
            if (itemId == 0u)
            {
                error = "Invalid item id.";
                return false;
            }
            lock (_txLock)
            {
                if (!_db.Items.TryGetValue(itemId, out ItemRecord item) || item == null || item.Placement == ItemPlacementKind.Tombstone)
                {
                    error = "Item not found.";
                    return false;
                }
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.PluginItemMutation, nowUtcMs, bw =>
                {
                    bw.Write((byte)2); // despawn
                    bw.Write(itemId);
                }, () => ApplyPluginDespawnItem(itemId));
                return true;
            }
        }

        public bool PluginSetItemOwner(uint itemId, Guid ownerPlayerId, Guid ownerCrewId, ItemAccessMode accessMode, long nowUtcMs, out string error)
        {
            error = "";
            if (itemId == 0u)
            {
                error = "Invalid item id.";
                return false;
            }
            lock (_txLock)
            {
                if (!_db.Items.TryGetValue(itemId, out ItemRecord item) || item == null || item.Placement == ItemPlacementKind.Tombstone)
                {
                    error = "Item not found.";
                    return false;
                }
                CommitCrewMutation(ownerPlayerId, CrewMutationSubOp.PluginItemMutation, nowUtcMs, bw =>
                {
                    bw.Write((byte)3); // set owner
                    bw.Write(itemId);
                    bw.Write(ownerPlayerId.ToByteArray());
                    bw.Write(ownerCrewId.ToByteArray());
                    bw.Write((byte)accessMode);
                }, () => ApplyPluginSetItemOwner(itemId, ownerPlayerId, ownerCrewId, accessMode));
                return true;
            }
        }

        private void ApplyPluginSpawnItem(uint itemId, int prefabIndex, ItemPlacementKind placement, Guid vesselId, Vector3 pos, Quaternion rot, Guid ownerPlayerId, Guid ownerCrewId)
        {
            var item = new ItemRecord
            {
                ItemId = itemId,
                PrefabIndex = prefabIndex,
                Placement = placement,
                VesselId = vesselId,
                LastConfirmedVesselId = vesselId,
                LocalPos = pos,
                LocalRot = rot,
                OwnerPlayerId = ownerPlayerId,
                OwnerCrewId = ownerCrewId,
                AccessMode = ownerCrewId != Guid.Empty ? ItemAccessMode.Crew : (ownerPlayerId != Guid.Empty ? ItemAccessMode.Personal : ItemAccessMode.Public),
                Health = 1f,
                Amount = 1f,
                ItemRevision = 1u,
                LifecycleRevision = 1u,
            };
            _db.Items[itemId] = item;
            if (itemId >= _db.NextItemId)
                _db.NextItemId = itemId + 1u;
        }

        private void ApplyPluginDespawnItem(uint itemId)
        {
            if (_db.Items.TryGetValue(itemId, out ItemRecord item) && item != null)
            {
                item.Placement = ItemPlacementKind.Tombstone;
                item.VesselId = Guid.Empty;
                item.ParentItemId = 0u;
                item.HolderPlayerId = Guid.Empty;
                item.LifecycleRevision++;
            }
        }

        private void ApplyPluginSetItemOwner(uint itemId, Guid ownerPlayerId, Guid ownerCrewId, ItemAccessMode accessMode)
        {
            if (_db.Items.TryGetValue(itemId, out ItemRecord item) && item != null)
            {
                item.OwnerPlayerId = ownerPlayerId;
                item.OwnerCrewId = ownerCrewId;
                item.AccessMode = accessMode;
                item.LifecycleRevision++;
            }
        }

        private void ApplyPluginMutationWal(CrewMutationSubOp sub, BinaryReader br)
        {
            Stream stream = br.BaseStream;
            switch (sub)
            {
                case CrewMutationSubOp.PluginAdjustTreasury:
                {
                    if (stream.Length - stream.Position < 16 + 4 + 4)
                        throw new InvalidDataException("Truncated PluginAdjustTreasury WAL record.");
                    Guid cid = new Guid(br.ReadBytes(16));
                    int cur = br.ReadInt32();
                    int val = br.ReadInt32();
                    ApplyPluginAdjustTreasury(cid, cur, val);
                    break;
                }
                case CrewMutationSubOp.PluginCreateContract:
                {
                    if (stream.Length - stream.Position < 16 + 16 + 7 * 4)
                        throw new InvalidDataException("Truncated PluginCreateContract WAL record.");
                    Guid contractId = new Guid(br.ReadBytes(16));
                    Guid crewId = new Guid(br.ReadBytes(16));
                    int origin = br.ReadInt32();
                    int dest = br.ReadInt32();
                    int prefab = br.ReadInt32();
                    int count = br.ReadInt32();
                    int totalPrice = br.ReadInt32();
                    int cur = br.ReadInt32();
                    int dueDay = br.ReadInt32();
                    ApplyPluginCreateContract(contractId, crewId, origin, dest, prefab, count, totalPrice, cur, dueDay);
                    break;
                }
                case CrewMutationSubOp.PluginCompleteContract:
                {
                    if (stream.Length - stream.Position < 16)
                        throw new InvalidDataException("Truncated PluginCompleteContract WAL record.");
                    Guid contractId = new Guid(br.ReadBytes(16));
                    ApplyPluginCompleteContract(contractId);
                    break;
                }
                case CrewMutationSubOp.PluginSpawnVessel:
                {
                    if (stream.Length - stream.Position < 16 + 2 + 4 + 16 + 16 + 12 + 16 + 1 + 4 + 1)
                        throw new InvalidDataException("Truncated PluginSpawnVessel WAL record.");
                    Guid vid = new Guid(br.ReadBytes(16));
                    ushort bIdx = br.ReadUInt16();
                    int prefab = br.ReadInt32();
                    Guid crewId = new Guid(br.ReadBytes(16));
                    Guid ownerPid = new Guid(br.ReadBytes(16));
                    var pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var rot = NormalizeQuatOrIdentity(new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle()));
                    bool anchorSet = br.ReadBoolean();
                    float anchorLen = br.ReadSingle();
                    bool needsMoor = br.ReadBoolean();
                    ApplyPluginSpawnVessel(vid, bIdx, prefab, crewId, ownerPid, pos, rot, anchorSet, anchorLen, needsMoor);
                    break;
                }
                case CrewMutationSubOp.PluginItemMutation:
                {
                    if (stream.Length - stream.Position < 1)
                        throw new InvalidDataException("Truncated PluginItemMutation WAL record.");
                    byte action = br.ReadByte();
                    if (action == 1)
                    {
                        if (stream.Length - stream.Position < 4 + 4 + 1 + 16 + 12 + 16 + 16 + 16)
                            throw new InvalidDataException("Truncated PluginSpawnItem WAL record.");
                        uint itemId = br.ReadUInt32();
                        int prefab = br.ReadInt32();
                        byte rawPlacement = br.ReadByte();
                        var placement = Enum.IsDefined(typeof(ItemPlacementKind), rawPlacement)
                            ? (ItemPlacementKind)rawPlacement
                            : ItemPlacementKind.WorldShore;
                        Guid vid = new Guid(br.ReadBytes(16));
                        var pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        var rot = NormalizeQuatOrIdentity(new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle()));
                        Guid ownerPid = new Guid(br.ReadBytes(16));
                        Guid ownerCid = new Guid(br.ReadBytes(16));
                        ApplyPluginSpawnItem(itemId, prefab, placement, vid, pos, rot, ownerPid, ownerCid);
                    }
                    else if (action == 2)
                    {
                        if (stream.Length - stream.Position < 4)
                            throw new InvalidDataException("Truncated PluginDespawnItem WAL record.");
                        uint itemId = br.ReadUInt32();
                        ApplyPluginDespawnItem(itemId);
                    }
                    else if (action == 3)
                    {
                        if (stream.Length - stream.Position < 4 + 16 + 16 + 1)
                            throw new InvalidDataException("Truncated PluginSetItemOwner WAL record.");
                        uint itemId = br.ReadUInt32();
                        Guid ownerPid = new Guid(br.ReadBytes(16));
                        Guid ownerCid = new Guid(br.ReadBytes(16));
                        byte rawMode = br.ReadByte();
                        var mode = Enum.IsDefined(typeof(ItemAccessMode), rawMode)
                            ? (ItemAccessMode)rawMode
                            : ItemAccessMode.Public;
                        ApplyPluginSetItemOwner(itemId, ownerPid, ownerCid, mode);
                    }
                    break;
                }
            }
        }
    }
}
