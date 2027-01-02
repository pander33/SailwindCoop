using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal static partial class HostedGuestCarryover
    {
        // Where a loose thing lies: on a boat (body-local) or in the world (real space).
        private struct Spot
        {
            internal Guid Vessel;
            internal Vector3 Pos;
            internal Quaternion Rot;
            internal string Scene;
        }

        private static int ModelOf(VesselRecord v) => v.PrefabIndex > 0 ? v.PrefabIndex : v.BoatIndex;

        // Rules 4 to 6.
        private static void CarryVessels(Work w)
        {
            var left = new HashSet<Guid>(w.LeftVessels);
            var slotBoats = new Dictionary<Guid, VesselRecord>(); // new boat -> the old one it was written from
            foreach (var old in w.Old.Vessels.Values)
            {
                if (left.Contains(old.VesselId)) continue;
                if (!w.Fresh.TryGetVesselByBoatIndex(old.BoatIndex, out var boat) || boat == null ||
                    boat.OwnerCrewId != w.Escrow || ModelOf(boat) != ModelOf(old)) continue;
                w.Boats[old.VesselId] = boat;
                w.BoatIndex[old.BoatIndex] = boat.BoatIndex;
                slotBoats[boat.VesselId] = old;
            }

            var carried = new List<VesselRecord>();
            foreach (Guid id in w.LeftVessels) carried.Add(w.Old.Vessels[id]);
            carried.Sort((a, b) => a.BoatIndex != b.BoatIndex ? a.BoatIndex.CompareTo(b.BoatIndex) : a.VesselId.CompareTo(b.VesselId));
            var resident = new List<VesselRecord>(w.Fresh.Vessels.Values);
            var crowded = new List<VesselRecord>();
            foreach (var old in carried)
            {
                if (w.Fresh.Vessels.ContainsKey(old.VesselId))
                    throw new InvalidDataException("A boat of the previous hosted world already exists in the new one: " + old.VesselId + ".");
                var boat = old.Clone();
                if (boat.PrefabIndex == 0) boat.PrefabIndex = old.BoatIndex;
                boat.BoatIndex = w.Fresh.AllocateClonedBoatIndex();
                if (boat.BoatIndex == 0) throw new InvalidDataException("The new world has no free number for a boat of the guests.");
                boat.LastPaidServiceOp = 0;
                boat.LastPaidServiceGeneration = 0;
                boat.SimState = VesselSimState.Parked;
                boat.AssignedBubbleId = 0u;
                boat.ActiveYardVisitId = Guid.Empty;
                boat.LinearVel = boat.AngularVel = Vector3.zero;
                boat.LastCheckpointTick = boat.SuppressPoseUpdatesUntilLogicMs = boat.ScopedStarterSetHoldUntilMs = 0L;
                boat.AdminOperation = "";
                AssignOwner(w, boat, old);

                w.Fresh.Vessels.Add(boat.VesselId, boat);
                w.Fresh.VesselByBoatIndex[boat.BoatIndex] = boat.VesselId;
                w.Boats[old.VesselId] = boat;
                w.BoatIndex[old.BoatIndex] = boat.BoatIndex;
                w.CarriedBoats.Add(boat.VesselId);
                w.Report.Vessels++;
                if (!boat.IsStored && resident.Exists(other => Overlaps(boat.RealPos, other) &&
                    !(slotBoats.TryGetValue(other.VesselId, out var before) && Overlaps(old.RealPos, before))))
                    crowded.Add(boat);
            }

            foreach (Guid id in w.CarriedBoats)
                w.Fresh.Vessels[id].Moorings.RemoveAll(link =>
                {
                    if (link == null || !link.IsVesselTarget) return link == null;
                    if (!w.BoatIndex.TryGetValue(link.TargetBoatIndex, out ushort index) ||
                        !w.CarriedBoats.Contains(w.Fresh.VesselByBoatIndex[index])) return true;
                    link.TargetBoatIndex = index;
                    return false;
                });
            foreach (var boat in crowded)
            {
                VesselSpawnService.ApplySpawnPlacement(boat,
                    VesselRecoveryPlanner.PlanAnchorage(w.Fresh, PortFor(w, boat.OriginalOwnerPlayerId), boat, null, null));
                foreach (Guid id in w.CarriedBoats)
                    w.Fresh.Vessels[id].Moorings.RemoveAll(link => VesselRecoveryPlanner.IsIncomingMooring(link, boat.BoatIndex));
                w.Report.MovedToDock++;
            }
        }

        private static bool Overlaps(Vector3 pos, VesselRecord other)
        {
            float dx = pos.x - other.RealPos.x, dz = pos.z - other.RealPos.z;
            return !other.IsStored &&
                dx * dx + dz * dz < VesselSpawnService.PierBerthOccupancyRadius * VesselSpawnService.PierBerthOccupancyRadius;
        }

        // The owner's boats wait for them like the rest of the import, see VanillaOwnerImport.ReleaseAssets.
        private static void AssignOwner(Work w, VesselRecord boat, VesselRecord old)
        {
            Guid title = old.OriginalOwnerPlayerId;
            if (w.Carried.Contains(title))
            {
                boat.OwnerCrewId = w.CrewOf(title);
                Tell(w, title);
            }
            else if (title == w.Owner || w.IsHostCrew(old.OwnerCrewId))
            {
                boat.OwnerCrewId = boat.OriginalOwnerPlayerId = w.Escrow;
                boat.PrivateControls = true;
            }
            else
            {
                boat.OriginalOwnerPlayerId = Guid.Empty;
                boat.OwnerCrewId = w.CarriedCrews.Contains(old.OwnerCrewId) ? old.OwnerCrewId : Guid.Empty;
            }
            if (boat.OwnerCrewId != Guid.Empty) w.Fresh.Crews[boat.OwnerCrewId].OwnedVesselIds.Add(boat.VesselId);
        }

        private static PlayerRecord PersonOrOwner(Work w, Guid player) =>
            w.Carried.Contains(player) ? w.Fresh.Players[player] : w.OldOwner;

        private static PortCatalogEntry PortFor(Work w, Guid player)
        {
            int port = PersonOrOwner(w, player)?.LastVisitedPort ?? -1;
            if (WorldPortCatalog.TryGetPort(port, out PortCatalogEntry entry)) return entry;
            WorldPortCatalog.TryGetPort(VesselSpawnService.GetStarterPortIndexForRegion(w.Fresh.StartRegion), out entry);
            return entry;
        }

        // Rule 10.
        private static void PlacePlayers(Work w)
        {
            foreach (Guid id in w.Carried)
            {
                var player = w.Fresh.Players[id];
                var spot = Stands(w, player);
                bool aboard = spot.Vessel != Guid.Empty;
                player.SupportKind = aboard ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore;
                player.SupportVesselId = spot.Vessel;
                player.SupportBoatIndex = aboard ? w.Fresh.Vessels[spot.Vessel].BoatIndex : (ushort)0;
                player.SupportPos = spot.Pos;
                player.SupportRot = spot.Rot;
                player.SupportSceneKey = spot.Scene;
            }
        }

        // The place of a player of the old world, expressed in the new one.
        private static Spot Stands(Work w, PlayerRecord player)
        {
            if (player == null) return Dock(w, null);
            if (player.SupportKind != SupportAnchorKind.Vessel)
                return WorldServerHost.IsReasonablePos(player.SupportPos)
                    ? new Spot { Pos = player.SupportPos, Rot = player.SupportRot, Scene = player.SupportSceneKey ?? "" }
                    : Dock(w, player);
            return w.Boats.TryGetValue(player.SupportVesselId, out var boat) && !boat.IsStored
                ? new Spot { Vessel = boat.VesselId, Pos = player.SupportPos, Rot = player.SupportRot, Scene = player.SupportSceneKey ?? "" }
                : Dock(w, player);
        }

        private static Spot Dock(Work w, PlayerRecord player)
        {
            OwnerExportView.ResolveOwnerDockPose(w.Fresh, player, out Vector3 pos, out Quaternion rot, out string scene);
            return new Spot { Pos = pos, Rot = rot, Scene = scene };
        }

        // Rules 7 and 9.
        private static void CarryItems(Work w)
        {
            var spots = new Dictionary<uint, Spot>(); // by old id, for things which have no parent in the new world
            foreach (uint id in w.LeftItems) w.ItemIds.Add(id, 0u);
            var ids = new List<uint>(w.LeftItems);
            ids.Sort();
            if (w.Fresh.PrefabAuthority != null)
                foreach (uint id in ids)
                    if (!w.Fresh.AllowsPrefab(w.Old.Items[id].PrefabIndex))
                        throw new InvalidDataException("A guest item requires unavailable prefab #" + w.Old.Items[id].PrefabIndex +
                            ". Restore its mod before transferring guests.");
            foreach (uint id in ids)
            {
                uint next = w.Fresh.AllocateItemId();
                if (next > int.MaxValue) throw new InvalidDataException("The new world has no free number for an item of the guests.");
                var item = w.Old.Items[id].Clone();
                item.ItemId = next;
                w.ItemIds[id] = next;
                w.Fresh.Items.Add(next, item);
                w.Report.Items++;
            }

            foreach (uint id in ids)
            {
                var old = w.Old.Items[id];
                var item = w.Fresh.Items[w.ItemIds[id]];
                ResetLiveState(item, w.Fresh.GameDay);
                CarryMissionAndAccess(w, old, item);
                Tell(w, old.OwnerPlayerId);

                if (InBelt(w, old))
                {
                    Tell(w, old.HolderPlayerId);
                    item.ParentItemId = 0u;
                    item.VesselId = Guid.Empty;
                    item.SceneKey = TranslateScene(w, old.SceneKey, stripParents: true);
                    spots[id] = Stands(w, w.Old.Players[old.HolderPlayerId]);
                    continue;
                }
                item.HolderPlayerId = Guid.Empty;
                if (HasCarriedParent(w, old))
                {
                    item.ParentItemId = w.ItemIds[old.ParentItemId];
                    continue;
                }
                item.ParentItemId = 0u;
                var root = RootOf(w.Old, old);
                spots[id] = PlaceLoose(w, item, old, root);
            }

            foreach (uint id in ids)
            {
                var old = w.Old.Items[id];
                var item = w.Fresh.Items[w.ItemIds[id]];
                var root = old;
                while (HasCarriedParent(w, root)) root = w.Old.Items[root.ParentItemId];
                if (item.ParentItemId != 0u)
                {
                    item.VesselId = w.Fresh.Items[w.ItemIds[root.ItemId]].VesselId;
                    item.SceneKey = TranslateScene(w, old.SceneKey, stripParents: item.VesselId != Guid.Empty);
                }
                CarryLastConfirmed(w, item, spots[root.ItemId]);
            }

            foreach (Guid id in w.Carried)
            {
                var belt = w.Fresh.Players[id].BeltItemIds;
                for (int slot = 0; slot < belt.Length; slot++)
                    belt[slot] = belt[slot] != 0u && w.ItemIds.TryGetValue(belt[slot], out uint next) &&
                        w.Fresh.Items[next].Placement == ItemPlacementKind.PlayerBelt && w.Fresh.Items[next].HolderPlayerId == id ? next : 0u;
            }
        }

        private static void ResetLiveState(ItemRecord item, int gameDay)
        {
            item.AtomicMissionFenceLifecycle = item.AtomicMissionFenceRevision = 0u;
            item.AtomicMissionRecoveryFence = false;
            item.NativeSocketReleaseRevision = item.NativeConsumeRevision = item.CargoStorageStayRevision = 0u;
            item.LastLoosePose = default;
            item.UnpaidPurchase = false;
            item.BeforeSale = null;
            // A hosted world has neither layout, see DedicatedWorldProfile.RequiredFeatures.
            item.NativeSocket = NativeSocketKind.None;
            item.NativeWall = null;
            // The owner may have loaded an older day; a day ahead of the calendar would stop the count.
            item.CargoStorageLastCountedDay = Math.Min(item.CargoStorageLastCountedDay, Math.Max(1, gameDay));
        }

        private static bool Nested(ItemRecord item) =>
            item.Placement == ItemPlacementKind.Container || item.Placement == ItemPlacementKind.Fixture;

        private static bool InBelt(Work w, ItemRecord old) =>
            old.Placement == ItemPlacementKind.PlayerBelt && w.Carried.Contains(old.HolderPlayerId) &&
            Array.IndexOf(w.Old.Players[old.HolderPlayerId].BeltItemIds, old.ItemId) >= 0;

        // Every link up to the root must be there, or the thing would stay inside something that does not exist.
        private static bool HasCarriedParent(Work w, ItemRecord old)
        {
            if (!Nested(old) || old.ParentItemId == 0u || !w.ItemIds.ContainsKey(old.ParentItemId)) return false;
            var seen = new HashSet<uint> { old.ItemId };
            for (var parent = w.Old.Items[old.ParentItemId]; ; parent = w.Old.Items[parent.ParentItemId])
            {
                if (!seen.Add(parent.ItemId)) return false;
                if (!Nested(parent) || parent.ParentItemId == 0u || !w.ItemIds.ContainsKey(parent.ParentItemId)) return true;
            }
        }

        // The outermost holder in the old world, or the thing itself when its parents form a ring.
        private static ItemRecord RootOf(WorldDatabase old, ItemRecord item)
        {
            var seen = new HashSet<uint>();
            var root = item;
            while (Nested(root) && root.ParentItemId != 0u)
            {
                if (!seen.Add(root.ItemId)) return item;
                if (!old.Items.TryGetValue(root.ParentItemId, out var parent) || parent == null ||
                    parent.Placement == ItemPlacementKind.Tombstone) break;
                root = parent;
            }
            return root;
        }

        private static Spot PlaceLoose(Work w, ItemRecord item, ItemRecord old, ItemRecord root)
        {
            bool moved = root != old; // taken out of something that was not carried
            Spot spot;
            if (root.Placement == ItemPlacementKind.PlayerBelt || root.Placement == ItemPlacementKind.PlayerHand)
            {
                moved = true;
                w.Old.Players.TryGetValue(root.HolderPlayerId, out var holder);
                spot = Stands(w, holder ?? w.OldOwner);
            }
            else if (root.VesselId == Guid.Empty || root.Placement == ItemPlacementKind.WorldShore)
                spot = new Spot { Pos = root.LocalPos, Rot = root.LocalRot, Scene = TranslateScene(w, root.SceneKey, stripParents: false) };
            else if (w.Boats.TryGetValue(root.VesselId, out var boat))
                spot = new Spot { Vessel = boat.VesselId, Pos = root.LocalPos, Rot = root.LocalRot,
                    Scene = TranslateScene(w, root.SceneKey, stripParents: true) };
            else
            {
                // Its boat went into the slot and the owner no longer has it: the thing stays where it lay in the world.
                moved = true;
                spot = InWorld(w, root) ?? Dock(w, PersonOrOwner(w, PersonOf(w, old)));
            }
            bool keepCart = !moved && WorldServerHost.CargoCarrierIndex(old) >= 0 &&
                (old.CargoCarrierOwnerPlayerId == Guid.Empty || w.Carried.Contains(old.CargoCarrierOwnerPlayerId));
            if (keepCart)
                Tell(w, old.CargoCarrierOwnerPlayerId);
            else
            {
                item.CargoCarrierOwnerPlayerId = Guid.Empty;
                // Removing a parent or losing the depositor must never create a shared cart.
                string scene = WithoutCartSlot(spot.Scene);
                if (scene != spot.Scene)
                {
                    moved = true;
                    if (WorldServerHost.TryGetCargoCarrierShoreAnchor(root, out Vector3 anchor))
                        spot.Pos = anchor;
                    else
                        spot = Dock(w, PersonOrOwner(w, PersonOf(w, old)));
                    spot.Scene = scene;
                    item.LastConfirmedKind = SupportAnchorKind.Shore;
                    item.LastConfirmedPos = spot.Pos;
                    item.LastConfirmedRot = spot.Rot;
                    item.LastConfirmedSceneKey = WithoutCartSlot(item.LastConfirmedSceneKey);
                    item.DaysInStorage = item.CargoStorageLastCountedDay = 0;
                }
            }
            if (moved || item.Placement == ItemPlacementKind.Container)
            {
                item.Placement = spot.Vessel != Guid.Empty ? ItemPlacementKind.VesselDeck : ItemPlacementKind.WorldShore;
                item.Nailed &= !moved;
                item.SlotKey = 0;
            }
            item.VesselId = spot.Vessel;
            item.LocalPos = spot.Pos;
            item.LocalRot = spot.Rot;
            item.SceneKey = spot.Scene;
            return spot;
        }

        private static string WithoutCartSlot(string scene)
        {
            if (string.IsNullOrEmpty(scene) || scene.IndexOf("inv:", StringComparison.Ordinal) < 0) return scene;
            return string.Join(";", Array.FindAll(scene.Split(';'), raw =>
            {
                string part = raw.Trim();
                return !part.StartsWith("inv:", StringComparison.Ordinal) ||
                    !int.TryParse(part.Substring(4), NumberStyles.None, CultureInfo.InvariantCulture, out int slot) || slot < 100;
            }));
        }

        // Null when the old world has no usable place of that boat.
        private static Spot? InWorld(Work w, ItemRecord item)
        {
            w.Old.Vessels.TryGetValue(item.VesselId, out var boat);
            if (!WorldServerHost.TryResolveVesselBodyLocalToWorldPos(boat, item.LocalPos, out Vector3 pos)) return null;
            Quaternion rot = WorldPortCatalog.NormalizeOrIdentity(boat.Rot) * WorldPortCatalog.NormalizeOrIdentity(item.LocalRot);
            return new Spot { Pos = pos, Rot = WorldPortCatalog.NormalizeOrIdentity(rot), Scene = "" };
        }

        private static Guid PersonOf(Work w, ItemRecord old)
        {
            if (w.Carried.Contains(old.OwnerPlayerId)) return old.OwnerPlayerId;
            if (w.Carried.Contains(old.HolderPlayerId)) return old.HolderPlayerId;
            if (w.Carried.Contains(old.CargoCarrierOwnerPlayerId)) return old.CargoCarrierOwnerPlayerId;
            return w.CarriedCrews.Contains(old.OwnerCrewId) ? w.Fresh.Crews[old.OwnerCrewId].LeaderPlayerId : Guid.Empty;
        }

        private static void CarryLastConfirmed(Work w, ItemRecord item, Spot now)
        {
            if (item.LastConfirmedKind == SupportAnchorKind.Vessel)
            {
                if (w.Boats.TryGetValue(item.LastConfirmedVesselId, out var boat))
                {
                    item.LastConfirmedVesselId = boat.VesselId;
                    item.LastConfirmedSceneKey = TranslateScene(w, item.LastConfirmedSceneKey, stripParents: true);
                    return;
                }
                item.LastConfirmedKind = now.Vessel != Guid.Empty ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore;
                item.LastConfirmedVesselId = now.Vessel;
                item.LastConfirmedPos = now.Pos;
                item.LastConfirmedRot = now.Rot;
                item.LastConfirmedSceneKey = now.Scene ?? "";
                return;
            }
            item.LastConfirmedVesselId = Guid.Empty;
            item.LastConfirmedSceneKey = TranslateScene(w, item.LastConfirmedSceneKey, stripParents: false);
        }

        // "parent:<boat index or scene object>". An index of a boat follows the boat, an unknown one is removed.
        private static string TranslateScene(Work w, string key, bool stripParents)
        {
            if (string.IsNullOrWhiteSpace(key) || key.IndexOf("parent:", StringComparison.Ordinal) < 0) return key ?? "";
            var kept = new List<string>();
            foreach (string raw in key.Split(';'))
            {
                string part = raw.Trim();
                if (part.Length == 0) continue;
                if (part.StartsWith("parent:", StringComparison.Ordinal))
                {
                    if (stripParents || !int.TryParse(part.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parent) ||
                        parent <= 0 || parent > ushort.MaxValue) continue;
                    if (w.BoatIndex.TryGetValue((ushort)parent, out ushort boat)) part = "parent:" + boat.ToString(CultureInfo.InvariantCulture);
                    else if (parent >= WorldDatabase.FirstClonedBoatIndex || w.Old.VesselByBoatIndex.ContainsKey((ushort)parent)) continue;
                }
                kept.Add(part);
            }
            return string.Join(";", kept.ToArray());
        }

        private static void CarryMissionAndAccess(Work w, ItemRecord old, ItemRecord item)
        {
            Guid crew = old.AccessMode == ItemAccessMode.Personal && w.Old.Players.TryGetValue(old.OwnerPlayerId, out var holder)
                ? holder.CrewId : old.OwnerCrewId;
            bool ofHostCrew = crew == Guid.Empty || w.IsHostCrew(crew);
            if (old.MissionIndex >= 0 && !KeepsMission(w, old, ofHostCrew ? w.OldHostCrew : crew, ofHostCrew)) item.MissionIndex = -1;

            // Things of the host crew are the owner's and get the access of everything else from the slot. Its mission crates too:
            // a personal one would be destroyed when its holder's solo crew closes on joining the host crew.
            if (item.MissionIndex >= 0 && ofHostCrew) ItemAccessPolicyEngine.SetAccess(item, ItemAccessMode.Public, Guid.Empty);
            else if (old.AccessMode == ItemAccessMode.Crew)
                ItemAccessPolicyEngine.SetAccess(item, w.CarriedCrews.Contains(old.OwnerCrewId) ? ItemAccessMode.Crew : ItemAccessMode.Public,
                    old.OwnerCrewId);
            else if (old.AccessMode == ItemAccessMode.Personal)
                ItemAccessPolicyEngine.SetAccess(item, w.Carried.Contains(old.OwnerPlayerId) ? ItemAccessMode.Personal : ItemAccessMode.Public,
                    old.OwnerPlayerId);
            else
            {
                if (!w.Carried.Contains(old.OwnerPlayerId)) item.OwnerPlayerId = Guid.Empty;
                if (!w.CarriedCrews.Contains(old.OwnerCrewId)) item.OwnerCrewId = Guid.Empty;
            }
        }

        private static bool KeepsMission(Work w, ItemRecord old, Guid crewId, bool ofHostCrew)
        {
            if (LegacyMissionCargoFence.Contains(w.Old, old.ItemId) || !w.Old.Crews.TryGetValue(crewId, out var crew) ||
                !ofHostCrew && !w.CarriedCrews.Contains(crewId)) return false;
            foreach (var mission in crew.SavedMissions)
            {
                if (mission.MissionIndex != old.MissionIndex || mission.GoodPrefabIndex != old.PrefabIndex ||
                    !EconomyEngine.MatchesFreight(w.Old, crewId, mission, old)) continue;
                if (!ofHostCrew) return true;
                foreach (var pending in w.Pending)
                    if (pending.MissionIndex == mission.MissionIndex && pending.GoodPrefabIndex == mission.GoodPrefabIndex &&
                        pending.OriginPort == mission.OriginPort && pending.DestinationPort == mission.DestinationPort &&
                        pending.TotalPrice == mission.TotalPrice && pending.DueDay == mission.DueDay) return true;
            }
            return false;
        }
    }
}
