using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static partial class PortableWorldTransferCli
    {
        // This is a private single-player projection, never a migration of the server
        // or a way of selecting the first visitor. Config and explicit UUID must agree.
        private sealed class OwnerSelection
        {
            private readonly WorldDatabase _db;
            private readonly PlayerRecord _owner;
            private readonly CrewRecord _crew;

            internal OwnerSelection(WorldDatabase db, Guid id)
            {
                _db = db;
                if (!db.Players.TryGetValue(id, out _owner) || _owner.PlayerId != id ||
                    _owner.CrewId == Guid.Empty || !db.Crews.TryGetValue(_owner.CrewId, out _crew) ||
                    _crew.CrewId != _owner.CrewId || _crew.MemberPlayerIds.Count != 1 ||
                    _crew.MemberPlayerIds[0] != id || _crew.UseSharedTreasury ||
                    db.Players.Values.Any(p => p.PlayerId != id && p.CrewId == _crew.CrewId))
                    throw new InvalidDataException("Owner copy requires an existing solo crew and a personal wallet.");
                if (VanillaOwnerImport.HasPending(db) || _crew.ActiveContracts.Count != 0 ||
                    _crew.SavedMissions.Any(m => m.PostalKind != 0 || m.ModFlags != 0 || m.ModModifiers != 0 ||
                        m.ModOffered != 0 || !string.IsNullOrEmpty(m.PostalLetterId)))
                    throw new InvalidDataException("Claim pending imports and finish contracts or non-vanilla missions first.");
                if (_owner.Currencies?.Length != 4 || _owner.PersonalReserve?.Length != 4 ||
                    _owner.Reputation?.Length != 8 || _owner.BeltItemIds?.Length != 5)
                    throw new InvalidDataException("Unsupported owner account shape.");
            }

            internal bool IncludeVessel(VesselRecord vessel)
            {
                if (vessel.OwnerCrewId != Guid.Empty && vessel.OwnerCrewId != _crew.CrewId) return false;
                if (vessel.OriginalOwnerPlayerId != Guid.Empty && vessel.OriginalOwnerPlayerId != _owner.PlayerId)
                    return false;
                if (vessel.PrivateControls && vessel.OriginalOwnerPlayerId != _owner.PlayerId) return false;
                return true; // Unique clones map to native scenes. Duplicate scenes fail validation.
            }

            internal bool IsOurs(ItemRecord item) =>
                (item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId == _owner.PlayerId) ||
                (item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId == _crew.CrewId);

            internal ItemRecord[] SelectItems(HashSet<Guid> ships)
            {
                foreach (var vessel in _db.Vessels.Values)
                {
                    bool belongsToCrew = vessel.OwnerCrewId == _crew.CrewId;
                    // Restoring a hull does not change the private export rules. Use the same
                    // ownership decision as the active vessel selection, before suggesting a restore.
                    if (belongsToCrew && !IncludeVessel(vessel))
                        throw new InvalidDataException("A crew vessel is not eligible for this player's Solo copy. " +
                            "Crew ownership alone does not grant personal export rights. For a whole-world transfer, use World Pack.");
                    if (vessel.IsStored)
                    {
                        // Solo has no vessel storage. A stored hull belongs to its current
                        // crew, or (only while unassigned) its recorded personal owner.
                        if (belongsToCrew ||
                            (vessel.OwnerCrewId == Guid.Empty && vessel.OriginalOwnerPlayerId == _owner.PlayerId))
                            throw new InvalidDataException("A vessel belonging to the selected player or crew is in storage. " +
                                "Ask the server operator to restore the vessel, then stop the world and retry the export.");
                        continue;
                    }
                    if ((belongsToCrew || vessel.OriginalOwnerPlayerId == _owner.PlayerId) &&
                        !ships.Contains(vessel.VesselId))
                        throw new InvalidDataException("An owned vessel has no supported vanilla mapping.");
                }
                var selected = new List<ItemRecord>();
                foreach (var item in _db.Items.Values.OrderBy(i => i.ItemId))
                {
                    if (item.Placement == ItemPlacementKind.Tombstone) continue;
                    if (SailwindCoop.Net.CoopGuideScrollPolicy.IsGuide(item.PrefabIndex, item.Amount)) continue;
                    bool own = IsOurs(item);
                    bool held = item.HolderPlayerId == _owner.PlayerId;
                    bool neutral = item.AccessMode == ItemAccessMode.Public &&
                        item.OwnerPlayerId == Guid.Empty && item.OwnerCrewId == Guid.Empty;
                    if (!own && !neutral && !held) continue;
                    if (item.Placement == ItemPlacementKind.PlayerBelt && held)
                    {
                        if ((!own && !neutral) || item.SlotKey >= 5 || PortableItemCatalog103.ItemType(item.PrefabIndex) == null ||
                            _owner.BeltItemIds[item.SlotKey] != item.ItemId || IsPinned(item, _db) ||
                            item.ParentItemId != 0 || item.Nailed || !item.IsSold || item.MissionIndex >= 0)
                            throw new InvalidDataException("An owner belt slot is borrowed, unsupported or inconsistent.");
                        // Never export stale world/vessel coordinates from before pickup.
                        var belt = item.Clone();
                        belt.VesselId = Guid.Empty;
                        belt.LocalPos = UnityEngine.Vector3.zero;
                        belt.LocalRot = UnityEngine.Quaternion.identity;
                        selected.Add(belt);
                        continue;
                    }
                    if (IsWorldItem(item, _db, ships, this)) selected.Add(item);
                    else if (own || held)
                        throw new InvalidDataException("An owned item or its parent has unsupported custody, fixture, carrier or scene data. Stow it first.");
                }
                return selected.ToArray();
            }

            internal object BuildMetadata(ItemRecord[] items)
            {
                var balances = new int[4];
                for (int c = 0; c < balances.Length; c++)
                {
                    long sum = (long)_owner.Currencies[c] + _owner.PersonalReserve[c];
                    if (sum > int.MaxValue || sum < 0 || _owner.PersonalReserve[c] < 0 || _owner.Currencies[c] < 0)
                        throw new InvalidDataException("Personal wallet cannot fit in a vanilla slot.");
                    balances[c] = (int)sum;
                }
                var beltItemIds = (uint[])_owner.BeltItemIds.Clone();
                for (int s = 0; s < beltItemIds.Length; s++)
                {
                    if (beltItemIds[s] != 0 && _db.Items.TryGetValue(beltItemIds[s], out var bi) && bi != null &&
                        SailwindCoop.Net.CoopGuideScrollPolicy.IsGuide(bi.PrefabIndex, bi.Amount))
                        beltItemIds[s] = 0;
                }
                return new
                {
                    binding = PortableTransferReader.OwnerBinding(_db.WorldId, _owner.PlayerId),
                    balances, _owner.CurrentCurrency, _owner.Reputation,
                    _owner.Food, _owner.FoodDebt, _owner.Water, _owner.Sleep, _owner.SleepDebt,
                    _owner.Vitamins, _owner.Protein, _owner.Alcohol, _owner.Tobacco, _owner.TobaccoGreen,
                    _owner.TobaccoBlack, _owner.TobaccoBrown, _owner.LastVisitedPort,
                    _owner.SupportKind, _owner.SupportVesselId, _owner.SupportBoatIndex,
                    position = V(_owner.SupportPos), orientation = Q(_owner.SupportRot),
                    BeltItemIds = beltItemIds,
                    houses = _db.OwnedHouses.Where(kv => kv.Value == _crew.CrewId &&
                        (!_db.OwnedHouseOriginalBuyers.TryGetValue(kv.Key, out Guid buyer) || buyer == _owner.PlayerId))
                        .Select(kv => kv.Key).OrderBy(h => h),
                    missions = _crew.SavedMissions.OrderBy(m => m.MissionIndex).Select(m => new
                    {
                        m.MissionIndex, m.OriginPort, m.DestinationPort, m.GoodPrefabIndex,
                        m.GoodCount, m.TotalPrice, m.InsuranceLevel, m.Distance, m.DeliveredGoods, m.DueDay,
                    }),
                    details = items.Select(i => new
                    {
                        i.ItemId, slot = i.Placement == ItemPlacementKind.PlayerBelt ? (int)i.SlotKey : -1,
                        i.MissionIndex, i.ExtraValues,
                    }),
                };
            }
        }
    }
}
