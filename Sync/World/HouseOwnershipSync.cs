using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class HouseOwnershipSync
    {
        private static readonly HashSet<ushort> _allOwnedHouses = new HashSet<ushort>();
        private static readonly HashSet<ushort> _crewOwnedHouses = new HashSet<ushort>();
        private static readonly Dictionary<ushort, Guid> _ownerCrewByHouse = new Dictionary<ushort, Guid>();
        // Keep previously applied scenes until disconnect so a sale or an empty snapshot clears them.
        private static readonly HashSet<ushort> _houseScenes = new HashSet<ushort>();
        private static bool _appliedToScene;
        private static readonly FieldInfo _fPurchaseUI =
            typeof(PurchasableBoat).GetField("purchaseUI", BindingFlags.Instance | BindingFlags.NonPublic);

        public static bool IsAnyCrewOwned(int sceneIndex) =>
            sceneIndex > 0 && sceneIndex <= ushort.MaxValue && _allOwnedHouses.Contains((ushort)sceneIndex);

        public static bool IsLocalCrewOwned(int sceneIndex) =>
            sceneIndex > 0 && sceneIndex <= ushort.MaxValue && _crewOwnedHouses.Contains((ushort)sceneIndex);

        public static void Clear(bool resetScene = false)
        {
            _allOwnedHouses.Clear();
            _crewOwnedHouses.Clear();
            _ownerCrewByHouse.Clear();
            if (resetScene && _appliedToScene)
                ApplySceneState(forceReset: true);
            else if (_appliedToScene)
                RestorePurchaseUiToLocalOwnership();
            else
                _appliedToScene = false;
            _houseScenes.Clear();
        }

        public static void ApplyFromBootstrap(JoinBootstrapData bootstrap, Guid localCrewId)
        {
            _allOwnedHouses.Clear();
            _crewOwnedHouses.Clear();
            _ownerCrewByHouse.Clear();
            if (bootstrap != null)
            {
                if (bootstrap.AllPurchasedHouses != null)
                {
                    bool hasCrews = bootstrap.AllPurchasedHouseCrewIds != null &&
                                    bootstrap.AllPurchasedHouseCrewIds.Length == bootstrap.AllPurchasedHouses.Length;
                    for (int i = 0; i < bootstrap.AllPurchasedHouses.Length; i++)
                    {
                        ushort h = bootstrap.AllPurchasedHouses[i];
                        _allOwnedHouses.Add(h);
                        if (hasCrews && bootstrap.AllPurchasedHouseCrewIds[i] != Guid.Empty)
                        {
                            Guid ownerCrew = bootstrap.AllPurchasedHouseCrewIds[i];
                            _ownerCrewByHouse[h] = ownerCrew;
                            if (localCrewId != Guid.Empty && ownerCrew == localCrewId)
                                _crewOwnedHouses.Add(h);
                        }
                    }
                }
                // Only legacy snapshots lack owners. A newer roster may already name another crew.
                if (_ownerCrewByHouse.Count == 0 && bootstrap.PlayerCrewHouses != null)
                {
                    for (int i = 0; i < bootstrap.PlayerCrewHouses.Length; i++)
                    {
                        ushort h = bootstrap.PlayerCrewHouses[i];
                        _allOwnedHouses.Add(h);
                        _crewOwnedHouses.Add(h);
                        if (localCrewId != Guid.Empty)
                            _ownerCrewByHouse[h] = localCrewId;
                    }
                }
            }
            ApplySceneState();
        }

        public static void ApplyFromLifecycle(VesselLifecycleStateMsg msg, Guid localCrewId)
        {
            if (msg == null || !msg.Succeeded || msg.HouseSceneIndices == null || msg.HouseOwnerCrewIds == null ||
                msg.HouseSceneIndices.Length != msg.HouseOwnerCrewIds.Length) return;
            _allOwnedHouses.Clear();
            _crewOwnedHouses.Clear();
            _ownerCrewByHouse.Clear();
            for (int i = 0; i < msg.HouseSceneIndices.Length; i++)
            {
                ushort houseIdx = msg.HouseSceneIndices[i];
                Guid ownerCrew = msg.HouseOwnerCrewIds[i];
                _allOwnedHouses.Add(houseIdx);
                _ownerCrewByHouse[houseIdx] = ownerCrew;
                if (localCrewId != Guid.Empty && ownerCrew == localCrewId)
                    _crewOwnedHouses.Add(houseIdx);
            }
            ApplySceneState();
        }

        public static void ApplyFromCrewRoster(Guid localCrewId)
        {
            if (_ownerCrewByHouse.Count == 0 && _allOwnedHouses.Count == 0)
                return;
            if (_ownerCrewByHouse.Count > 0)
            {
                _crewOwnedHouses.Clear();
                if (localCrewId != Guid.Empty)
                {
                    foreach (var kv in _ownerCrewByHouse)
                    {
                        if (kv.Value == localCrewId)
                            _crewOwnedHouses.Add(kv.Key);
                    }
                }
            }
            ApplySceneState();
        }

        public static void ApplySceneState(bool forceReset = false)
        {
            if (!forceReset && !SessionGateway.IsDedicatedActive) return;
            SaveLoadManager slm = SaveLoadManager.instance;
            if (slm == null) return;
            SaveableObject[] objs = slm.GetCurrentObjects();
            if (objs == null) return;

            foreach (var entry in VesselCatalogService.Default.GetAllVessels())
                if (entry.IsHouse) _houseScenes.Add((ushort)entry.SceneIndex);
            _houseScenes.UnionWith(_allOwnedHouses);
            foreach (ushort sceneIdx in _houseScenes)
            {
                if (sceneIdx == 0 || sceneIdx >= objs.Length) continue;
                SaveableObject so = objs[sceneIdx];
                if (so == null || so.sceneIndex != sceneIdx) continue;
                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                if (pb != null ? !pb.isHouse : !WorldPortCatalog.IsHouseSceneIndex(sceneIdx)) continue;
                bool ownedByUs = !forceReset && _crewOwnedHouses.Contains(sceneIdx);
                bool ownedByAny = !forceReset && (_allOwnedHouses.Contains(sceneIdx) || ownedByUs);
                so.extraSetting = ownedByUs;

                if (pb != null && pb.isHouse)
                {
                    try
                    {
                        GameObject ui = _fPurchaseUI?.GetValue(pb) as GameObject;
                        if (ui != null)
                            ui.SetActive(!ownedByAny);
                    }
                    catch { }
                }
            }
            _appliedToScene = !forceReset;
        }

        private static void RestorePurchaseUiToLocalOwnership()
        {
            _appliedToScene = false;
            SaveLoadManager slm = SaveLoadManager.instance;
            if (slm == null) return;
            SaveableObject[] objs = slm.GetCurrentObjects();
            if (objs == null) return;

            foreach (ushort sceneIdx in _houseScenes)
            {
                if (sceneIdx == 0 || sceneIdx >= objs.Length) continue;
                SaveableObject so = objs[sceneIdx];
                if (so == null || so.sceneIndex != sceneIdx) continue;
                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                if (pb != null && pb.isHouse)
                {
                    try
                    {
                        GameObject ui = _fPurchaseUI?.GetValue(pb) as GameObject;
                        if (ui != null)
                            ui.SetActive(!so.extraSetting);
                    }
                    catch { }
                }
            }
        }
    }
}
