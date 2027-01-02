using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Builds a detached single-player export projection of a shared world for its owner,
    /// leaving guests' vessels, items, houses, crews and non-vanilla hulls out of the
    /// owner's save while recording left-behind vessel and item ids without mutating the source.
    /// </summary>
    internal sealed class OwnerExportView
    {
        private const string FreightPrefix = "freight:v1:";
        private const string LegacyFreightFenceKey = "legacy-native-freight-detached:v1";
        private const string NativeMushroomKey = "native-mushroom:1";
        private const string LegacyAcceptFloorPrefix = "mission-accept-fence:v1:";
        private const string LegacyPreparedHistoryPrefix = "mission-history:v1:";

        internal WorldDatabase Database { get; }
        private bool _homeFileUnchanged;
        internal void RequireHostedExportable() => RequireSoloExportableCore(Database, _homeFileUnchanged);
        internal IReadOnlyList<Guid> LeftVessels { get; }
        internal IReadOnlyList<uint> LeftItems { get; }

        private OwnerExportView(WorldDatabase database, Guid[] leftVessels, uint[] leftItems)
        {
            Database = database;
            LeftVessels = Array.AsReadOnly(leftVessels);
            LeftItems = Array.AsReadOnly(leftItems);
        }

        // All Solo export paths share these restrictions, including world-only
        // readers that intentionally select no owner's filtered inventory.
        internal static void RequireSoloExportable(WorldDatabase source) => RequireSoloExportableCore(source, false);

        private static void RequireSoloExportableCore(WorldDatabase source, bool homeFileUnchanged, bool scopedCut=false)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            AdminLabFence.RequireOrdinary(source.RequiredDurableFeatures);
            if (scopedCut) VittlesNativeSave.RequireScopedCut(source);
            else VittlesNativeSave.RequireExportable(source);
            if (!homeFileUnchanged && (source.RequiredDurableFeatures & DurableWorldFeatures.PlayerHomeDeedsV1) != 0)
                throw new InvalidDataException("Player Home deeds cannot be written into this solo slot. Your save was not overwritten. Keep the co-op world or transfer it as a full World Pack.");
            if ((source.RequiredDurableFeatures & RentalWal.Feature) != 0)
                throw new InvalidDataException("A solo save cannot preserve server rental contracts, their vessels or payments. Keep the complete WorldPack.");
            DurableWorldLayout.RequireRepresentableCrew(source.RequiredDurableFeatures);
            if (AdminQuarantineVault.Active(source))
                throw new InvalidDataException("Restore quarantined items before Save and stop or Solo export. Keep the complete stopped LAB backup.");
        }

        internal static void RequireCarryoverExportable(WorldDatabase old, WorldDatabase fresh, Guid owner) =>
            RequireSoloExportableCore(old, PlayerHomeDeeds.SameSeededSoloTitles(old, fresh, owner), scopedCut:true);

        internal static OwnerExportView Create(WorldDatabase source, Guid owner) => CreateCore(source, owner, false);

        internal static OwnerExportView CreateForUnchangedHomeFile(WorldDatabase source, Guid owner, string[] titles)
        {
            if (!PlayerHomeDeeds.MatchesSoloTitles(source, owner, titles))
                throw new InvalidDataException("Player Home deeds no longer match the selected solo house file. Your save was not overwritten. Keep the world or use a full World Pack.");
            var view = CreateCore(source, owner, true);
            view._homeFileUnchanged = true;
            return view;
        }

        private static OwnerExportView CreateCore(WorldDatabase source, Guid owner, bool homeFileUnchanged)
        {
            RequireSoloExportableCore(source, homeFileUnchanged, scopedCut:true);
            WorldDatabase db = source.CloneSnapshot();

            // Rule 1: settle host-crew money first; without host_crew, keep only owner's own Currencies + PersonalReserve.
            HostCrewRecord hostMark = HostCrewRecord.Read(db);
            HostCrewMoney.Settle(db);

            db.Players.TryGetValue(owner, out PlayerRecord ownerPlayer);
            if (ownerPlayer != null)
                HostCrewMoney.Restore(ownerPlayer);

            Guid ownerCrewId = ownerPlayer != null ? ownerPlayer.CrewId : Guid.Empty;
            Guid hostCrewId = hostMark != null && hostMark.OwnerPlayerId == owner
                ? (hostMark.CrewId != Guid.Empty ? hostMark.CrewId : ownerCrewId)
                : Guid.Empty;

            // Rule 7: determine which crew's missions belong to the owner.
            Guid keptMissionCrewId = ResolveKeptMissionCrewId(db, owner, ownerPlayer, hostMark);

            // Capture player->crew membership before pruning guests so Rule 5 can identify
            // personal-access mission cargo accepted by a host-crew mate.
            var playerCrewBeforePrune = new Dictionary<Guid, Guid>(db.Players.Count);
            foreach (var kv in db.Players)
                if (kv.Value != null)
                    playerCrewBeforePrune[kv.Key] = kv.Value.CrewId;

            // Rule 2 & Rule 3: select vanilla-representable boats owned by the owner.
            var keptVesselIds = new HashSet<Guid>();
            var leftVesselIdSet = new HashSet<Guid>();
            var leftBoatIndices = new HashSet<ushort>();
            var keptModels = new HashSet<int>();

            var orderedVessels = new List<VesselRecord>(db.Vessels.Values);
            orderedVessels.Sort((a, b) =>
            {
                bool aCanonical = a != null && a.PrefabIndex > 0 && a.BoatIndex == a.PrefabIndex;
                bool bCanonical = b != null && b.PrefabIndex > 0 && b.BoatIndex == b.PrefabIndex;
                int cmp = bCanonical.CompareTo(aCanonical);
                if (cmp != 0) return cmp;
                cmp = (a?.BoatIndex ?? 0).CompareTo(b?.BoatIndex ?? 0);
                if (cmp != 0) return cmp;
                return (a?.VesselId ?? Guid.Empty).CompareTo(b?.VesselId ?? Guid.Empty);
            });

            for (int i = 0; i < orderedVessels.Count; i++)
            {
                VesselRecord v = orderedVessels[i];
                if (v == null) continue;
                int modelKey = v.PrefabIndex > 0 ? v.PrefabIndex : v.BoatIndex;
                bool keep = owner != Guid.Empty &&
                            v.OriginalOwnerPlayerId == owner &&
                            !v.IsStored &&
                            v.BoatIndex > 0 &&
                            !v.IsDynamicClone &&
                            keptModels.Add(modelKey);
                if (keep)
                {
                    keptVesselIds.Add(v.VesselId);
                }
                else
                {
                    leftVesselIdSet.Add(v.VesselId);
                    if (v.BoatIndex != 0)
                        leftBoatIndices.Add(v.BoatIndex);
                }
            }

            foreach (Guid leftId in leftVesselIdSet)
                db.Vessels.Remove(leftId);

            db.VesselByBoatIndex.Clear();
            foreach (var v in db.Vessels.Values)
                if (v != null)
                    db.VesselByBoatIndex[v.BoatIndex] = v.VesselId;
            leftBoatIndices.ExceptWith(db.VesselByBoatIndex.Keys);

            // Rule 2: houses belong to the owner solely by OwnedHouseOriginalBuyers.
            var leftHouses = new HashSet<ushort>();
            var houseKeys = new List<ushort>(db.OwnedHouses.Keys);
            for (int i = 0; i < houseKeys.Count; i++)
            {
                ushort houseIdx = houseKeys[i];
                bool keepHouse = owner != Guid.Empty &&
                                 ownerPlayer != null &&
                                 db.OwnedHouseOriginalBuyers.TryGetValue(houseIdx, out Guid buyer) &&
                                 buyer == owner;
                if (!keepHouse)
                {
                    db.OwnedHouses.Remove(houseIdx);
                    db.OwnedHouseOriginalBuyers.Remove(houseIdx);
                    leftHouses.Add(houseIdx);
                }
            }
            var buyerKeys = new List<ushort>(db.OwnedHouseOriginalBuyers.Keys);
            for (int i = 0; i < buyerKeys.Count; i++)
            {
                ushort houseIdx = buyerKeys[i];
                if (!db.OwnedHouses.ContainsKey(houseIdx))
                    db.OwnedHouseOriginalBuyers.Remove(houseIdx);
            }

            // Collect active contract cargo ids of the kept mission crew (Rule 5 & Rule 7).
            var keptContractCargoIds = new HashSet<uint>();
            var keptContractIds = new HashSet<Guid>();
            if (keptMissionCrewId != Guid.Empty)
            {
                foreach (var kv in db.Contracts)
                {
                    ContractRecord c = kv.Value;
                    if (c == null) continue;
                    bool keepContract = c.CrewId == keptMissionCrewId ||
                                        (c.CrewId == Guid.Empty && c.OwnerPlayerId == owner);
                    if (!keepContract) continue;
                    keptContractIds.Add(kv.Key);
                    if (!c.Completed && c.CargoItemIds != null)
                    {
                        for (int i = 0; i < c.CargoItemIds.Count; i++)
                            keptContractCargoIds.Add(c.CargoItemIds[i]);
                    }
                }
            }

            // Rules 4, 5, 6, 9: classify items (tombstones & owner's Co-op Guide omitted; left items recorded).
            var liveItems = new Dictionary<uint, ItemRecord>(db.Items.Count);
            var tombstoneIds = new List<uint>();
            foreach (var kv in db.Items)
            {
                if (kv.Value == null || kv.Value.Placement == ItemPlacementKind.Tombstone)
                    tombstoneIds.Add(kv.Key);
                else
                    liveItems[kv.Key] = kv.Value;
            }

            var omittedIds = new HashSet<uint>();
            var leftItemIdSet = new HashSet<uint>();
            var activeHostMissionItemIds = new HashSet<uint>();

            // Pass 1: identify owner's own Co-op Guide scrolls (Rule 9) and intrinsic left items (Rules 3, 4, 5).
            foreach (var kv in liveItems)
            {
                ItemRecord item = kv.Value;
                bool isGuide = CoopGuideScrollPolicy.IsGuide(item.PrefabIndex, item.Amount);
                if (isGuide)
                {
                    bool isHeldPlacement = item.Placement == ItemPlacementKind.PlayerBelt ||
                                           item.Placement == ItemPlacementKind.PlayerHand;
                    bool heldByOther = isHeldPlacement && item.HolderPlayerId != Guid.Empty && item.HolderPlayerId != owner;
                    bool heldByOwner = isHeldPlacement && owner != Guid.Empty && item.HolderPlayerId == owner;
                    bool ownedByOther = item.OwnerPlayerId != Guid.Empty && item.OwnerPlayerId != owner;
                    bool otherCrew = item.OwnerCrewId != Guid.Empty &&
                                     item.OwnerCrewId != ownerCrewId &&
                                     (hostCrewId == Guid.Empty || item.OwnerCrewId != hostCrewId);
                    if (heldByOther || ownedByOther || otherCrew)
                    {
                        leftItemIdSet.Add(item.ItemId);
                        continue;
                    }
                    if (owner != Guid.Empty && (item.OwnerPlayerId == owner || heldByOwner))
                    {
                        omittedIds.Add(item.ItemId);
                        continue;
                    }
                }

                if (IsIntrinsicallyLeft(
                    db, item, owner, ownerCrewId, hostCrewId, keptMissionCrewId, playerCrewBeforePrune,
                    keptVesselIds, leftBoatIndices, leftHouses, keptContractCargoIds, liveItems, out bool isHostMissionCargo))
                {
                    leftItemIdSet.Add(item.ItemId);
                }
                else if (isHostMissionCargo)
                {
                    activeHostMissionItemIds.Add(item.ItemId);
                }
            }

            // Single pass before propagation: mark corrupt cyclic Container/Fixture parent graphs as left.
            foreach (var kv in liveItems)
            {
                uint id = kv.Key;
                if (omittedIds.Contains(id) || leftItemIdSet.Contains(id)) continue;
                ItemRecord item = kv.Value;
                if (IsNestedPlacement(item.Placement) && item.ParentItemId != 0u && IsInParentCycle(id, liveItems))
                    leftItemIdSet.Add(id);
            }

            // Pass 2: fixed-point propagation through Container/Fixture parents (Rule 6: if container is left, everything in it is left).
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var kv in liveItems)
                {
                    uint id = kv.Key;
                    if (omittedIds.Contains(id) || leftItemIdSet.Contains(id)) continue;
                    ItemRecord item = kv.Value;
                    if (!IsNestedPlacement(item.Placement) || item.ParentItemId == 0u) continue;
                    if (leftItemIdSet.Contains(item.ParentItemId))
                    {
                        leftItemIdSet.Add(id);
                        changed = true;
                    }
                }
            }

            // Unowned Co-op Guide scrolls that survived Pass 2 (not inside a left container/vessel)
            // are omitted so no Co-op Guide scroll is written into a vanilla save.
            foreach (var kv in liveItems)
            {
                uint id = kv.Key;
                if (omittedIds.Contains(id) || leftItemIdSet.Contains(id)) continue;
                ItemRecord item = kv.Value;
                if (CoopGuideScrollPolicy.IsGuide(item.PrefabIndex, item.Amount))
                    omittedIds.Add(id);
            }

            // Remove tombstones, omitted owner guides, and left items from exportDb.Items.
            for (int i = 0; i < tombstoneIds.Count; i++)
                db.Items.Remove(tombstoneIds[i]);
            foreach (uint omitted in omittedIds)
                db.Items.Remove(omitted);
            foreach (uint leftId in leftItemIdSet)
                db.Items.Remove(leftId);

            // Rule 8: prune players to owner only and move owner to last visited port dock if standing on a left boat.
            var playerKeys = new List<Guid>(db.Players.Keys);
            for (int i = 0; i < playerKeys.Count; i++)
            {
                Guid pid = playerKeys[i];
                if (pid != owner)
                    db.Players.Remove(pid);
            }

            var doseKeys = new List<Guid>(db.MushroomDoses.Keys);
            for (int i = 0; i < doseKeys.Count; i++)
            {
                Guid pid = doseKeys[i];
                if (!db.Players.ContainsKey(pid))
                    db.MushroomDoses.Remove(pid);
            }

            ResolveOwnerDockPose(db, ownerPlayer, out Vector3 dockPos, out Quaternion dockRot, out string dockSceneKey);

            if (ownerPlayer != null)
            {
                if (ownerPlayer.SupportKind == SupportAnchorKind.Vessel)
                {
                    bool validSupportVessel = ownerPlayer.SupportVesselId != Guid.Empty &&
                                              keptVesselIds.Contains(ownerPlayer.SupportVesselId);
                    bool conflictingBoatIndex = ownerPlayer.SupportBoatIndex != 0 &&
                                                (!db.VesselByBoatIndex.TryGetValue(ownerPlayer.SupportBoatIndex, out Guid byIdx) ||
                                                 !keptVesselIds.Contains(byIdx));
                    if (!validSupportVessel || conflictingBoatIndex)
                    {
                        ownerPlayer.SupportKind = SupportAnchorKind.Shore;
                        ownerPlayer.SupportVesselId = Guid.Empty;
                        ownerPlayer.SupportBoatIndex = 0;
                        ownerPlayer.SupportPos = dockPos;
                        ownerPlayer.SupportRot = dockRot;
                        ownerPlayer.SupportSceneKey = dockSceneKey;
                    }
                    else
                    {
                        ownerPlayer.SupportBoatIndex = db.Vessels[ownerPlayer.SupportVesselId].BoatIndex;
                    }
                }
                else
                {
                    ownerPlayer.SupportVesselId = Guid.Empty;
                    ownerPlayer.SupportBoatIndex = 0;
                }

                if (ownerPlayer.BeltItemIds != null)
                {
                    for (int s = 0; s < ownerPlayer.BeltItemIds.Length; s++)
                    {
                        uint beltId = ownerPlayer.BeltItemIds[s];
                        if (beltId != 0u && !db.Items.ContainsKey(beltId))
                            ownerPlayer.BeltItemIds[s] = 0u;
                    }
                }
            }

            // Rule 7 & Rule 8: keep only owner's crew, clean its member/vessel/contract/mission references.
            Guid keptCrewId = ownerPlayer != null && ownerPlayer.CrewId != Guid.Empty && db.Crews.ContainsKey(ownerPlayer.CrewId)
                ? ownerPlayer.CrewId
                : Guid.Empty;
            if (ownerPlayer != null && keptCrewId == Guid.Empty)
            {
                if (db.OwnedHouses.Count > 0)
                {
                    var soloCrew = new CrewRecord
                    {
                        CrewId = Guid.NewGuid(),
                        Name = (string.IsNullOrEmpty(ownerPlayer.Name) ? "Sailor" : ownerPlayer.Name) + "'s Crew",
                        LeaderPlayerId = owner,
                        UseSharedTreasury = false,
                        IsExplicitTeam = false,
                    };
                    soloCrew.MemberPlayerIds.Add(owner);
                    db.Crews[soloCrew.CrewId] = soloCrew;
                    keptCrewId = soloCrew.CrewId;
                    ownerPlayer.CrewId = keptCrewId;
                }
                else
                {
                    ownerPlayer.CrewId = Guid.Empty;
                }
            }

            var crewKeys = new List<Guid>(db.Crews.Keys);
            for (int i = 0; i < crewKeys.Count; i++)
            {
                Guid cid = crewKeys[i];
                if (cid != keptCrewId)
                    db.Crews.Remove(cid);
            }

            var contractKeys = new List<Guid>(db.Contracts.Keys);
            for (int i = 0; i < contractKeys.Count; i++)
            {
                Guid ctid = contractKeys[i];
                if (!keptContractIds.Contains(ctid))
                    db.Contracts.Remove(ctid);
            }

            foreach (var contract in db.Contracts.Values)
            {
                if (contract == null) continue;
                if (contract.OwnerPlayerId != Guid.Empty && contract.OwnerPlayerId != owner)
                    contract.OwnerPlayerId = owner;
                if (contract.CrewId != Guid.Empty && !db.Crews.ContainsKey(contract.CrewId))
                    contract.CrewId = keptCrewId;
                contract.CargoItemIds?.RemoveAll(id => !db.Items.ContainsKey(id));
            }

            CrewRecord ownerCrew = null;
            if (keptCrewId != Guid.Empty && db.Crews.TryGetValue(keptCrewId, out ownerCrew) && ownerCrew != null)
            {
                ownerCrew.UseSharedTreasury = false;
                ownerCrew.Treasury = new int[4];
                ownerCrew.LeaderPlayerId = owner;
                ownerCrew.MemberPlayerIds.Clear();
                if (ownerPlayer != null)
                    ownerCrew.MemberPlayerIds.Add(owner);
                ownerCrew.PendingJoinRequests.Clear();
                ownerCrew.OwnedVesselIds.RemoveAll(vid => !keptVesselIds.Contains(vid));
                ownerCrew.ActiveContracts.RemoveAll(ctid => !db.Contracts.ContainsKey(ctid));
                if (keptMissionCrewId != keptCrewId)
                    ownerCrew.SavedMissions.Clear();
            }

            // Rule 8: clean kept vessels (crew ref & boat-to-boat moorings to left vessels).
            foreach (var v in db.Vessels.Values)
            {
                if (v == null) continue;
                if (v.OwnerCrewId != Guid.Empty && !db.Crews.ContainsKey(v.OwnerCrewId))
                    v.OwnerCrewId = keptCrewId;
                if (ownerCrew != null && v.OwnerCrewId == keptCrewId && !ownerCrew.OwnedVesselIds.Contains(v.VesselId))
                    ownerCrew.OwnedVesselIds.Add(v.VesselId);
                if (v.Moorings != null)
                    v.Moorings.RemoveAll(m => m != null && m.IsVesselTarget && !db.VesselByBoatIndex.ContainsKey(m.TargetBoatIndex));
            }

            // Rule 8: point kept houses to kept crew (or clear if no kept crew exists) and refresh sidecar.
            if (keptCrewId != Guid.Empty)
            {
                var keptHouseKeys = new List<ushort>(db.OwnedHouses.Keys);
                for (int i = 0; i < keptHouseKeys.Count; i++)
                    db.OwnedHouses[keptHouseKeys[i]] = keptCrewId;
            }
            else
            {
                db.OwnedHouses.Clear();
                db.OwnedHouseOriginalBuyers.Clear();
            }
            db.PersistHousesSidecar();

            // Rule 8: normalize every reference on kept items.
            foreach (var item in db.Items.Values)
            {
                if (item == null) continue;

                if (!IsNestedPlacement(item.Placement))
                {
                    item.ParentItemId = 0u;
                }
                else if (item.ParentItemId != 0u && !db.Items.ContainsKey(item.ParentItemId))
                {
                    item.ParentItemId = 0u;
                    if (item.Placement == ItemPlacementKind.Container)
                    {
                        item.Placement = item.VesselId != Guid.Empty && keptVesselIds.Contains(item.VesselId)
                            ? ItemPlacementKind.VesselDeck
                            : ItemPlacementKind.WorldShore;
                    }
                }

                if (IsNestedPlacement(item.Placement) && item.ParentItemId != 0u)
                {
                    ItemRecord root = ResolveRootItem(item, db.Items);
                    if (item.VesselId != Guid.Empty && !keptVesselIds.Contains(item.VesselId))
                        item.VesselId = root != null && keptVesselIds.Contains(root.VesselId) ? root.VesselId : Guid.Empty;
                }
                else if (item.VesselId != Guid.Empty && !keptVesselIds.Contains(item.VesselId))
                {
                    item.VesselId = Guid.Empty;
                }

                bool stripAllSceneParents = item.Placement == ItemPlacementKind.PlayerBelt ||
                                            item.Placement == ItemPlacementKind.PlayerHand ||
                                            (item.VesselId != Guid.Empty && keptVesselIds.Contains(item.VesselId));
                item.SceneKey = SanitizeSceneKey(item.SceneKey, stripAllSceneParents, leftBoatIndices, leftHouses);

                bool invalidLastVessel = (item.LastConfirmedKind == SupportAnchorKind.Vessel &&
                                          !keptVesselIds.Contains(item.LastConfirmedVesselId)) ||
                                         (item.LastConfirmedVesselId != Guid.Empty &&
                                          !keptVesselIds.Contains(item.LastConfirmedVesselId));
                bool invalidLastScene = HasLeftParentObject(item.LastConfirmedSceneKey, leftBoatIndices, leftHouses);
                if (invalidLastVessel || invalidLastScene)
                {
                    if (item.VesselId != Guid.Empty && keptVesselIds.Contains(item.VesselId))
                    {
                        item.LastConfirmedKind = SupportAnchorKind.Vessel;
                        item.LastConfirmedVesselId = item.VesselId;
                        item.LastConfirmedSceneKey = "";
                        item.LastConfirmedPos = item.LocalPos;
                        item.LastConfirmedRot = item.LocalRot;
                    }
                    else if (ownerPlayer != null && ownerPlayer.SupportKind == SupportAnchorKind.Vessel &&
                             keptVesselIds.Contains(ownerPlayer.SupportVesselId))
                    {
                        item.LastConfirmedKind = SupportAnchorKind.Vessel;
                        item.LastConfirmedVesselId = ownerPlayer.SupportVesselId;
                        item.LastConfirmedSceneKey = "";
                        item.LastConfirmedPos = ownerPlayer.SupportPos;
                        item.LastConfirmedRot = ownerPlayer.SupportRot;
                    }
                    else
                    {
                        item.LastConfirmedKind = SupportAnchorKind.Shore;
                        item.LastConfirmedVesselId = Guid.Empty;
                        item.LastConfirmedSceneKey = "";
                        item.LastConfirmedPos = ownerPlayer != null && ownerPlayer.SupportKind == SupportAnchorKind.Shore
                            ? ownerPlayer.SupportPos : dockPos;
                        item.LastConfirmedRot = ownerPlayer != null && ownerPlayer.SupportKind == SupportAnchorKind.Shore
                            ? ownerPlayer.SupportRot : dockRot;
                    }
                }
                else
                {
                    item.LastConfirmedSceneKey = SanitizeSceneKey(
                        item.LastConfirmedSceneKey,
                        item.LastConfirmedKind == SupportAnchorKind.Vessel,
                        leftBoatIndices,
                        leftHouses);
                }

                if ((item.Placement != ItemPlacementKind.PlayerBelt && item.Placement != ItemPlacementKind.PlayerHand) ||
                    item.HolderPlayerId != owner)
                    item.HolderPlayerId = Guid.Empty;

                if (item.OwnerPlayerId != Guid.Empty && item.OwnerPlayerId != owner)
                    item.OwnerPlayerId = item.AccessMode == ItemAccessMode.Crew ? Guid.Empty : owner;

                if (item.OwnerCrewId != Guid.Empty && !db.Crews.ContainsKey(item.OwnerCrewId))
                {
                    item.OwnerCrewId = keptCrewId;
                    if (item.OwnerCrewId == Guid.Empty && item.AccessMode == ItemAccessMode.Crew)
                        item.AccessMode = ItemAccessMode.Public;
                }

                if (item.MissionIndex >= 0 && !activeHostMissionItemIds.Contains(item.ItemId))
                    item.MissionIndex = -1;
            }

            // Rule 8: validate WST8 NativeWall & NativeLampSocket marks before restoring socket ownership.
            ValidateAndRestoreNativeFittings(db, keptVesselIds);

            // Rule 8: clear market boat listing references to left vessels.
            foreach (var market in db.Markets.Values)
            {
                if (market?.BoatListings == null) continue;
                for (int i = 0; i < market.BoatListings.Count; i++)
                {
                    BoatListingRecord listing = market.BoatListings[i];
                    if (listing != null && listing.VesselId != Guid.Empty && !keptVesselIds.Contains(listing.VesselId))
                    {
                        listing.VesselId = Guid.Empty;
                        listing.Purchased = false;
                    }
                }
            }

            // Rule 8: clean sidecars referencing removed players, crews, or items.
            SwapLureWal.ProjectNativeRodSlots(db); // only surviving rods in the detached native projection
            CleanSidecars(db, owner, keptMissionCrewId);
            // The native projection must still reject any kept unrepresentable details.
            // Left guest rows are untouched in the source and carried under VIT1.
            VittlesNativeSave.RequireExportable(db);

            var leftVessels = new Guid[leftVesselIdSet.Count];
            leftVesselIdSet.CopyTo(leftVessels);
            Array.Sort(leftVessels);

            var leftItems = new uint[leftItemIdSet.Count];
            leftItemIdSet.CopyTo(leftItems);
            Array.Sort(leftItems);

            return new OwnerExportView(db, leftVessels, leftItems);
        }

        private static bool IsNestedPlacement(ItemPlacementKind placement)
            => placement == ItemPlacementKind.Container || placement == ItemPlacementKind.Fixture;

        private static Guid ResolveKeptMissionCrewId(WorldDatabase db, Guid owner, PlayerRecord ownerPlayer, HostCrewRecord hostMark)
        {
            if (owner == Guid.Empty || ownerPlayer == null || ownerPlayer.CrewId == Guid.Empty)
                return Guid.Empty;

            if (hostMark != null)
            {
                if (hostMark.OwnerPlayerId != owner)
                    return Guid.Empty;
                Guid hostCrewId = hostMark.CrewId != Guid.Empty ? hostMark.CrewId : ownerPlayer.CrewId;
                return ownerPlayer.CrewId == hostCrewId && db.Crews.ContainsKey(hostCrewId)
                    ? hostCrewId
                    : Guid.Empty;
            }

            if (!db.Crews.TryGetValue(ownerPlayer.CrewId, out CrewRecord crew) || crew == null)
                return Guid.Empty;

            bool isSoloOwnerCrew = !crew.IsGlobalSingleCrew &&
                                   !crew.IsExplicitTeam &&
                                   (crew.LeaderPlayerId == Guid.Empty || crew.LeaderPlayerId == owner) &&
                                   (crew.MemberPlayerIds.Count == 0 ||
                                    (crew.MemberPlayerIds.Count == 1 && crew.MemberPlayerIds[0] == owner));
            return isSoloOwnerCrew ? crew.CrewId : Guid.Empty;
        }

        private static bool IsIntrinsicallyLeft(
            WorldDatabase db,
            ItemRecord item,
            Guid owner,
            Guid ownerCrewId,
            Guid hostCrewId,
            Guid keptMissionCrewId,
            Dictionary<Guid, Guid> playerCrewBeforePrune,
            HashSet<Guid> keptVesselIds,
            HashSet<ushort> leftBoatIndices,
            HashSet<ushort> leftHouses,
            HashSet<uint> keptContractCargoIds,
            Dictionary<uint, ItemRecord> liveItems,
            out bool isHostMissionCargo)
        {
            isHostMissionCargo = false;

            // Rule 5: held by or in the belt of another player.
            if ((item.Placement == ItemPlacementKind.PlayerBelt || item.Placement == ItemPlacementKind.PlayerHand) &&
                item.HolderPlayerId != Guid.Empty && item.HolderPlayerId != owner)
                return true;

            // Rule 5: stored in another player's personal port cart.
            if (WorldServerHost.CargoCarrierIndex(item) >= 0 &&
                item.CargoCarrierOwnerPlayerId != Guid.Empty && item.CargoCarrierOwnerPlayerId != owner)
                return true;

            // Rule 5: host crew mission cargo is the owner's (unless held/belted by another player, checked above,
            // or sitting on a left vessel / inside a left container, checked below).
            isHostMissionCargo = IsHostCrewMissionCargo(db, item, keptMissionCrewId, playerCrewBeforePrune, keptContractCargoIds);

            if (!isHostMissionCargo)
            {
                // Rule 5 & Rule 6: owned by another player (even on owner's boat or inside owner's crate).
                if (item.OwnerPlayerId != Guid.Empty && item.OwnerPlayerId != owner)
                    return true;

                if (item.MissionIndex >= 0)
                {
                    // Mission cargo of a foreign crew (closed/fenced host-crew crates stay with the owner and clear MissionIndex).
                    if (item.OwnerCrewId != Guid.Empty && item.OwnerCrewId != keptMissionCrewId)
                        return true;
                }
                else
                {
                    // Non-mission Crew item: belongs to a foreign crew only when it is neither owner's crew nor host crew.
                    if (item.OwnerCrewId != Guid.Empty &&
                        item.OwnerCrewId != ownerCrewId &&
                        (hostCrewId == Guid.Empty || item.OwnerCrewId != hostCrewId))
                        return true;
                }
            }

            // Placement anchored to a left vessel, clone scene object, or left house.
            // Nested items inherit their vessel/house anchor from their root container (Rule 6),
            // because a child's cached VesselId can predate moving its container.
            bool hasLiveParent = IsNestedPlacement(item.Placement) &&
                                 item.ParentItemId != 0u &&
                                 liveItems.ContainsKey(item.ParentItemId);
            if (!hasLiveParent)
            {
                if (item.Placement == ItemPlacementKind.VesselDeck ||
                    item.Placement == ItemPlacementKind.Fixture ||
                    item.Placement == ItemPlacementKind.Container)
                {
                    if (item.VesselId != Guid.Empty && !keptVesselIds.Contains(item.VesselId))
                        return true;
                }

                bool anchoredToOwnerBodyOrKeptBoat =
                    item.Placement == ItemPlacementKind.PlayerBelt ||
                    item.Placement == ItemPlacementKind.PlayerHand ||
                    (item.VesselId != Guid.Empty && keptVesselIds.Contains(item.VesselId));
                if (!anchoredToOwnerBodyOrKeptBoat && HasLeftParentObject(item.SceneKey, leftBoatIndices, leftHouses))
                    return true;
            }

            return false;
        }

        private static bool IsHostCrewMissionCargo(
            WorldDatabase db,
            ItemRecord item,
            Guid keptMissionCrewId,
            Dictionary<Guid, Guid> playerCrewBeforePrune,
            HashSet<uint> keptContractCargoIds)
        {
            if (keptMissionCrewId == Guid.Empty)
                return false;
            if (keptContractCargoIds.Contains(item.ItemId))
                return true;
            if (item.MissionIndex < 0)
                return false;
            if (LegacyMissionCargoFence.Contains(db, item.ItemId))
                return false;
            if (!db.Crews.TryGetValue(keptMissionCrewId, out CrewRecord crew) || crew?.SavedMissions == null)
                return false;

            bool matchesActiveMission = false;
            for (int i = 0; i < crew.SavedMissions.Count; i++)
            {
                MissionEntry m = crew.SavedMissions[i];
                if (m.MissionIndex == item.MissionIndex &&
                    m.GoodPrefabIndex == item.PrefabIndex &&
                    EconomyEngine.MatchesFreight(db, keptMissionCrewId, m, item))
                {
                    matchesActiveMission = true;
                    break;
                }
            }
            if (!matchesActiveMission)
                return false;

            if (item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId == keptMissionCrewId)
                return true;
            if (item.AccessMode == ItemAccessMode.Public && item.OwnerPlayerId == Guid.Empty && item.OwnerCrewId == Guid.Empty)
                return true;
            if (item.AccessMode == ItemAccessMode.Personal &&
                item.OwnerPlayerId != Guid.Empty &&
                playerCrewBeforePrune.TryGetValue(item.OwnerPlayerId, out Guid itemOwnerCrew) &&
                itemOwnerCrew == keptMissionCrewId)
                return true;
            return false;
        }

        private static bool IsInParentCycle(uint startId, Dictionary<uint, ItemRecord> liveItems)
        {
            var seen = new HashSet<uint>();
            uint cur = startId;
            while (cur != 0u && liveItems.TryGetValue(cur, out ItemRecord rec) && rec != null)
            {
                if (!seen.Add(cur))
                    return true;
                if (!IsNestedPlacement(rec.Placement))
                    return false;
                cur = rec.ParentItemId;
            }
            return false;
        }

        private static ItemRecord ResolveRootItem(ItemRecord item, Dictionary<uint, ItemRecord> items)
        {
            ItemRecord cur = item;
            var seen = new HashSet<uint>();
            while (cur != null && IsNestedPlacement(cur.Placement) && cur.ParentItemId != 0u &&
                   seen.Add(cur.ItemId) && items.TryGetValue(cur.ParentItemId, out ItemRecord parent) && parent != null)
            {
                cur = parent;
            }
            return cur;
        }

        private static void ValidateAndRestoreNativeFittings(WorldDatabase db, HashSet<Guid> keptVesselIds)
        {
            var orderedItems = new List<ItemRecord>(db.Items.Count);
            foreach (var item in db.Items.Values)
                if (item != null)
                    orderedItems.Add(item);
            orderedItems.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));

            bool wallLayout = db.IsDurableCommandWorld && db.RequiresNativeWalls;
            for (int i = 0; i < orderedItems.Count; i++)
            {
                ItemRecord item = orderedItems[i];
                if (!item.NativeWall.HasValue) continue;
                NativeWallMountMark mark = item.NativeWall.Value;
                bool validWall = wallLayout &&
                                 item.ItemId <= int.MaxValue &&
                                 mark.MountedLifecycle >= 2 &&
                                 item.ItemRevision >= 2 &&
                                 keptVesselIds.Contains(mark.Vessel) &&
                                 NativeWallPlacementPlanner.TryResolveMount(db, item.ItemId, mark, out _);
                if (!validWall)
                    item.NativeWall = null;
            }

            bool socketLayout = db.IsDurableCommandWorld && db.RequiresNativeLampSockets;
            var hookOccupants = new Dictionary<uint, uint>();
            var validLamps = new HashSet<uint>();
            for (int i = 0; i < orderedItems.Count; i++)
            {
                ItemRecord item = orderedItems[i];
                if (item.NativeSocket == NativeSocketKind.None) continue;
                bool validSocket = socketLayout &&
                                   item.NativeSocket == NativeSocketKind.VanillaLamp &&
                                   item.ItemId <= int.MaxValue &&
                                   item.PrefabIndex > 0 &&
                                   item.ItemRevision >= 2 &&
                                   item.LifecycleRevision >= 2 &&
                                   item.ParentItemId != 0u &&
                                   db.Items.TryGetValue(item.ParentItemId, out ItemRecord hook) &&
                                   hook != null &&
                                   hook.ItemId <= int.MaxValue &&
                                   hook.PrefabIndex > 0 &&
                                   keptVesselIds.Contains(hook.VesselId) &&
                                   db.Vessels.TryGetValue(hook.VesselId, out VesselRecord vessel) &&
                                   vessel != null && !vessel.IsStored && vessel.Generation > 0 &&
                                   NativeLampSocketPlacement.MatchesAttached(item, hook) &&
                                   !hookOccupants.ContainsKey(hook.ItemId);
                if (validSocket)
                {
                    hookOccupants[item.ParentItemId] = item.ItemId;
                    validLamps.Add(item.ItemId);
                }
                else
                {
                    item.NativeSocket = NativeSocketKind.None;
                }
            }

            // Ensure no item has an overlapping ParentItemId on a NativeWall mount, an occupied hook, or a mounted lamp.
            for (int i = 0; i < orderedItems.Count; i++)
            {
                ItemRecord item = orderedItems[i];
                if (item.ParentItemId == 0u) continue;
                bool invalidWallChild = db.Items.TryGetValue(item.ParentItemId, out ItemRecord parent) &&
                                        parent?.NativeWall != null &&
                                        (item.NativeSocket != NativeSocketKind.VanillaLamp ||
                                         !NativeLampSocketPlacement.MatchesAttached(item, parent));
                bool overlapsLampOrHook = validLamps.Contains(item.ParentItemId) ||
                                          (hookOccupants.TryGetValue(item.ParentItemId, out uint occupant) &&
                                           occupant != item.ItemId);
                if (invalidWallChild || overlapsLampOrHook)
                {
                    item.ParentItemId = 0u;
                    if (item.Placement == ItemPlacementKind.Container)
                        item.Placement = keptVesselIds.Contains(item.VesselId) ? ItemPlacementKind.VesselDeck : ItemPlacementKind.WorldShore;
                }
            }

            if (db.RequiresNativeLampSockets || db.RequiresNativeWalls)
                db.NativeLampSocketOwnership.Restore(db.Items.Values);
        }

        private static bool IsLeftParentObjectId(int parentObj, HashSet<ushort> leftBoatIndices, HashSet<ushort> leftHouses)
        {
            if (parentObj >= WorldDatabase.FirstClonedBoatIndex)
                return true;
            return parentObj > 0 && parentObj <= ushort.MaxValue &&
                   (leftHouses.Contains((ushort)parentObj) || leftBoatIndices.Contains((ushort)parentObj));
        }

        private static bool HasLeftParentObject(string sceneKey, HashSet<ushort> leftBoatIndices, HashSet<ushort> leftHouses)
        {
            int parentObj = DecodeParentObject(sceneKey);
            return parentObj > 0 && IsLeftParentObjectId(parentObj, leftBoatIndices, leftHouses);
        }

        private static string SanitizeSceneKey(
            string sceneKey,
            bool stripAllParents,
            HashSet<ushort> leftBoatIndices,
            HashSet<ushort> leftHouses)
        {
            if (string.IsNullOrWhiteSpace(sceneKey))
                return sceneKey ?? "";
            string[] parts = sceneKey.Split(';');
            var kept = new List<string>(parts.Length);
            bool modified = false;
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part.Length == 0)
                {
                    modified = true;
                    continue;
                }
                if (part.StartsWith("parent:", StringComparison.Ordinal))
                {
                    bool parsed = int.TryParse(part.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p);
                    if (stripAllParents || !parsed || p <= 0 || IsLeftParentObjectId(p, leftBoatIndices, leftHouses))
                    {
                        modified = true;
                        continue;
                    }
                }
                kept.Add(part);
            }
            if (!modified)
                return sceneKey;
            return kept.Count == 0 ? "" : string.Join(";", kept.ToArray());
        }

        private static int DecodeParentObject(string sceneKey)
        {
            if (string.IsNullOrWhiteSpace(sceneKey))
                return 0;
            string[] parts = sceneKey.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part.StartsWith("parent:", StringComparison.Ordinal) &&
                    int.TryParse(part.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) &&
                    p > 0)
                {
                    return p;
                }
            }
            return 0;
        }

        internal static void ResolveOwnerDockPose(
            WorldDatabase db,
            PlayerRecord ownerPlayer,
            out Vector3 pos,
            out Quaternion rot,
            out string sceneKey)
        {
            int portIdx = ownerPlayer != null ? ownerPlayer.LastVisitedPort : -1;
            if (portIdx >= 0)
            {
                if (NativeRecoveryCatalog.TryKnown(portIdx, out NativeRecoveryCatalog.Site site))
                {
                    pos = site.RealPos;
                    rot = WorldPortCatalog.NormalizeOrIdentity(site.Rotation);
                    sceneKey = RegionSceneKey(site.Port.Region);
                    return;
                }

                WorldDatabase.StarterPierBerth[] berths = VesselSpawnService.GetPortPierBerths(portIdx);
                if (berths != null && berths.Length > 0)
                {
                    pos = berths[0].PlayerDockPos;
                    rot = WorldPortCatalog.NormalizeOrIdentity(berths[0].PlayerDockRot);
                    int region = WorldPortCatalog.TryGetPort(portIdx, out PortCatalogEntry berthPort)
                        ? berthPort.Region
                        : db.StartRegion;
                    sceneKey = RegionSceneKey(region);
                    return;
                }

                if (WorldPortCatalog.TryGetPort(portIdx, out PortCatalogEntry port))
                {
                    pos = new Vector3(port.X, 1.5f, port.Z);
                    rot = Quaternion.identity;
                    sceneKey = RegionSceneKey(port.Region);
                    return;
                }
            }

            WorldDatabase.GetRegionStarterSpec(
                db.StartRegion,
                out _,
                out _,
                out _,
                out pos,
                out rot,
                out _,
                out sceneKey,
                out _,
                out _,
                out _);
            rot = WorldPortCatalog.NormalizeOrIdentity(rot);
        }

        private static string RegionSceneKey(int region)
            => region == 1 ? "Emerald" : region == 2 ? "Aestrin" : "AlAnkh";

        private static void CleanSidecars(WorldDatabase db, Guid owner, Guid keptMissionCrewId)
        {
            string keptFreightPrefix = keptMissionCrewId != Guid.Empty
                ? FreightPrefix + keptMissionCrewId.ToString("N") + ":"
                : null;
            string ownerHex = owner != Guid.Empty ? owner.ToString("N") : null;

            HostCrewRecord remainingHostMark = HostCrewRecord.Read(db);
            bool hostCrewValid = remainingHostMark != null &&
                                 db.Players.ContainsKey(remainingHostMark.OwnerPlayerId) &&
                                 (remainingHostMark.CrewId == Guid.Empty || db.Crews.ContainsKey(remainingHostMark.CrewId));

            var toRemove = new List<string>();
            var keptFreightKeys = new List<string>();
            foreach (string key in db.Sidecars.Keys)
            {
                if (CoopGuideScrollPolicy.IsReservedSidecar(key) || WorldPrefabAuthority.IsReserved(key) || AdminItemTrash.IsReserved(key) ||
                    string.Equals(key, HostLeftBehind.SidecarKey, StringComparison.Ordinal))
                {
                    toRemove.Add(key);
                }
                else if (string.Equals(key, HostCrewRecord.Key, StringComparison.Ordinal))
                {
                    if (!hostCrewValid)
                        toRemove.Add(key);
                }
                else if (key.StartsWith(LegacyAcceptFloorPrefix, StringComparison.Ordinal))
                {
                    string suffix = key.Substring(LegacyAcceptFloorPrefix.Length);
                    if (ownerHex == null || !string.Equals(suffix, ownerHex, StringComparison.OrdinalIgnoreCase))
                        toRemove.Add(key);
                }
                else if (key.StartsWith(LegacyPreparedHistoryPrefix, StringComparison.Ordinal))
                {
                    string suffix = key.Substring(LegacyPreparedHistoryPrefix.Length);
                    if (ownerHex == null || !string.Equals(suffix, ownerHex, StringComparison.OrdinalIgnoreCase))
                        toRemove.Add(key);
                }
                else if (key.StartsWith(FreightPrefix, StringComparison.Ordinal))
                {
                    if (keptFreightPrefix == null || !key.StartsWith(keptFreightPrefix, StringComparison.Ordinal))
                        toRemove.Add(key);
                    else
                        keptFreightKeys.Add(key);
                }
            }
            for (int i = 0; i < toRemove.Count; i++)
                db.Sidecars.Remove(toRemove[i]);

            for (int i = 0; i < keptFreightKeys.Count; i++)
            {
                string key = keptFreightKeys[i];
                if (!TryPruneFreightSidecar(db.Sidecars[key], db.Items, out byte[] pruned))
                    db.Sidecars.Remove(key);
                else if (pruned != null)
                    db.Sidecars[key] = pruned;
            }

            if (db.Sidecars.TryGetValue(LegacyFreightFenceKey, out byte[] fenceBytes) &&
                fenceBytes != null && fenceBytes.Length > 0 && fenceBytes.Length % sizeof(uint) == 0)
            {
                var keptFence = new List<uint>(fenceBytes.Length / sizeof(uint));
                for (int i = 0; i < fenceBytes.Length; i += sizeof(uint))
                {
                    uint id = fenceBytes[i] |
                              ((uint)fenceBytes[i + 1] << 8) |
                              ((uint)fenceBytes[i + 2] << 16) |
                              ((uint)fenceBytes[i + 3] << 24);
                    if (db.Items.ContainsKey(id))
                        keptFence.Add(id);
                }
                if (keptFence.Count == 0)
                {
                    db.Sidecars.Remove(LegacyFreightFenceKey);
                }
                else if (keptFence.Count * sizeof(uint) != fenceBytes.Length)
                {
                    using (var ms = new MemoryStream(keptFence.Count * sizeof(uint)))
                    using (var bw = new BinaryWriter(ms))
                    {
                        for (int i = 0; i < keptFence.Count; i++)
                            bw.Write(keptFence[i]);
                        db.Sidecars[LegacyFreightFenceKey] = ms.ToArray();
                    }
                }
            }

            SyncMushroomSidecar(db);
            CargoStorageCalendar.Save(db);
            CargoCarrierOwnership.Save(db);
            db.Sidecars.Remove(EoCargoConditions.SidecarKey);
            db.PersistSpawnSidecar();
        }

        private static void SyncMushroomSidecar(WorldDatabase db)
        {
            if (!db.RequiresMushroomDelivery)
            {
                db.MushroomDoses.Clear();
                db.Sidecars.Remove(NativeMushroomKey);
                return;
            }
            if (db.MushroomDoses.Count == 0)
            {
                db.Sidecars.Remove(NativeMushroomKey);
                return;
            }
            var players = new List<Guid>(db.MushroomDoses.Keys);
            players.RemoveAll(id => !db.Players.ContainsKey(id));
            if (players.Count == 0)
            {
                db.Sidecars.Remove(NativeMushroomKey);
                return;
            }
            players.Sort();
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(players.Count);
                for (int i = 0; i < players.Count; i++)
                {
                    Guid pid = players[i];
                    bw.Write(pid.ToByteArray());
                    db.MushroomDoses[pid].Write(bw);
                }
                db.Sidecars[NativeMushroomKey] = ms.ToArray();
            }
        }

        private static bool TryPruneFreightSidecar(byte[] raw, Dictionary<uint, ItemRecord> keptItems, out byte[] pruned)
        {
            pruned = null;
            if (raw == null || raw.Length < 16)
                return false;
            try
            {
                using (var ms = new MemoryStream(raw, writable: false))
                using (var br = new BinaryReader(ms))
                {
                    byte[] idBytes = br.ReadBytes(16);
                    if (idBytes.Length != 16) return false;
                    var id = new Guid(idBytes);
                    MissionEntry accepted = WorldDatabase.ReadSavedMission(br);
                    int count = br.ReadInt32();
                    if (count < 0 || count > 256 || ms.Position + (long)count * 4 != ms.Length)
                        return false;
                    var kept = new List<uint>(count);
                    bool changed = false;
                    for (int i = 0; i < count; i++)
                    {
                        uint itemId = br.ReadUInt32();
                        if (keptItems.ContainsKey(itemId))
                            kept.Add(itemId);
                        else
                            changed = true;
                    }
                    if (!changed)
                        return true;
                    using (var outMs = new MemoryStream(raw.Length))
                    using (var bw = new BinaryWriter(outMs))
                    {
                        bw.Write(id.ToByteArray());
                        WorldDatabase.WriteSavedMission(bw, accepted);
                        bw.Write(kept.Count);
                        for (int i = 0; i < kept.Count; i++)
                            bw.Write(kept[i]);
                        pruned = outMs.ToArray();
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Encodes and reads the "host_left_behind" sidecar holding the vessel and item ids
    /// left behind in the hosted world when exporting the owner's vanilla save. It also says what the save got, so
    /// that things which appear in the world afterwards can be told from both.
    /// </summary>
    internal static class HostLeftBehind
    {
        internal const string SidecarKey = "host_left_behind";
        private const uint Magic = 0x424C4853u; // "SHLB"
        private const byte Version = 2; // 1 had no part about the save
        private const int MaxVessels = 65536;
        private const int MaxItems = 1000000;
        private const int MinPayloadBytes = 4 + 1 + 4 + 4 + 4; // magic + version + vesselCount + itemCount + crc32

        internal static void Store(WorldDatabase db, OwnerExportView view)
        {
            if (db == null) throw new ArgumentNullException(nameof(db));
            if (view == null) throw new ArgumentNullException(nameof(view));

            IReadOnlyList<Guid> vessels = view.LeftVessels ?? Array.Empty<Guid>();
            IReadOnlyList<uint> items = view.LeftItems ?? Array.Empty<uint>();
            if (vessels.Count > MaxVessels || items.Count > MaxItems)
                throw new InvalidDataException("Left-behind id list exceeds bounds.");

            var saved = new List<Guid>(view.Database.Vessels.Keys);
            saved.Sort();
            uint nextItem = view.Database.NextItemId;
            foreach (uint id in items) nextItem = After(nextItem, id);
            foreach (uint id in view.Database.Items.Keys) nextItem = After(nextItem, id);
            if (saved.Count > MaxVessels) throw new InvalidDataException("Left-behind id list exceeds bounds.");

            int bodyLen = 4 + 1 + 4 + vessels.Count * 16 + 4 + items.Count * 4 + 4 + saved.Count * 16 + 4;
            byte[] buffer = new byte[bodyLen + 4];
            using (var ms = new MemoryStream(buffer, writable: true))
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(Magic);
                bw.Write(Version);
                bw.Write(vessels.Count);
                for (int i = 0; i < vessels.Count; i++)
                {
                    Guid vid = vessels[i];
                    if (vid == Guid.Empty)
                        throw new InvalidDataException("Left-behind vessel id must not be empty.");
                    bw.Write(vid.ToByteArray());
                }
                bw.Write(items.Count);
                for (int i = 0; i < items.Count; i++)
                {
                    uint iid = items[i];
                    if (iid == 0u)
                        throw new InvalidDataException("Left-behind item id must not be zero.");
                    bw.Write(iid);
                }
                bw.Write(saved.Count);
                foreach (Guid id in saved) bw.Write(id.ToByteArray());
                bw.Write(nextItem);
                uint crc = Crc32.Compute(buffer, 0, bodyLen);
                bw.Write(crc);
            }
            db.Sidecars[SidecarKey] = buffer;
        }

        private static uint After(uint next, uint id) => id >= next && id <= int.MaxValue ? id + 1u : next;

        internal static bool TryRead(WorldDatabase db, out Guid[] vessels, out uint[] items) =>
            TryReadAll(db, out vessels, out items, out _, out _);

        /// <summary>
        /// Also the boats that the save got and the first item number not in use at that time. savedVessels is null
        /// for a list of an earlier build, which does not know them.
        /// </summary>
        internal static bool TryReadAll(WorldDatabase db, out Guid[] vessels, out uint[] items, out Guid[] savedVessels, out uint nextItem)
        {
            vessels = Array.Empty<Guid>();
            items = Array.Empty<uint>();
            savedVessels = null;
            nextItem = 0u;
            if (db == null || !db.Sidecars.TryGetValue(SidecarKey, out byte[] bytes) ||
                bytes == null || bytes.Length < MinPayloadBytes)
                return false;

            int bodyLen = bytes.Length - 4;
            uint expectedCrc = (uint)(bytes[bodyLen] |
                                      (bytes[bodyLen + 1] << 8) |
                                      (bytes[bodyLen + 2] << 16) |
                                      (bytes[bodyLen + 3] << 24));
            if (Crc32.Compute(bytes, 0, bodyLen) != expectedCrc)
                return false;

            try
            {
                using (var ms = new MemoryStream(bytes, 0, bodyLen, writable: false))
                using (var br = new BinaryReader(ms))
                {
                    if (br.ReadUInt32() != Magic) return false;
                    byte version = br.ReadByte();
                    if (version != 1 && version != Version) return false;

                    int vCount = br.ReadInt32();
                    if (vCount < 0 || vCount > MaxVessels || (long)vCount * 16 + 4 > bodyLen - ms.Position)
                        return false;

                    var vOut = vCount == 0 ? Array.Empty<Guid>() : new Guid[vCount];
                    var seenVessels = new HashSet<Guid>();
                    for (int i = 0; i < vCount; i++)
                    {
                        byte[] gb = br.ReadBytes(16);
                        if (gb.Length != 16) return false;
                        var vid = new Guid(gb);
                        if (vid == Guid.Empty || !seenVessels.Add(vid))
                            return false;
                        vOut[i] = vid;
                    }

                    int iCount = br.ReadInt32();
                    long afterItems = ms.Position + (long)iCount * 4;
                    if (iCount < 0 || iCount > MaxItems || (version == 1 ? afterItems != bodyLen : afterItems + 8 > bodyLen))
                        return false;

                    var iOut = iCount == 0 ? Array.Empty<uint>() : new uint[iCount];
                    var seenItems = new HashSet<uint>();
                    for (int i = 0; i < iCount; i++)
                    {
                        uint iid = br.ReadUInt32();
                        if (iid == 0u || !seenItems.Add(iid))
                            return false;
                        iOut[i] = iid;
                    }

                    if (version != 1)
                    {
                        int sCount = br.ReadInt32();
                        if (sCount < 0 || sCount > MaxVessels || ms.Position + (long)sCount * 16 + 4 != bodyLen)
                            return false;
                        var sOut = new Guid[sCount];
                        for (int i = 0; i < sCount; i++)
                        {
                            sOut[i] = new Guid(br.ReadBytes(16));
                            if (sOut[i] == Guid.Empty || !seenVessels.Add(sOut[i])) return false;
                        }
                        uint next = br.ReadUInt32();
                        if (next == 0u) return false;
                        savedVessels = sOut;
                        nextItem = next;
                    }

                    vessels = vOut;
                    items = iOut;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
