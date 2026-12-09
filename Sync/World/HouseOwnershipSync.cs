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
        private static bool _appliedToScene;
        private static readonly FieldInfo _fPurchaseUI =
            typeof(PurchasableBoat).GetField("purchaseUI", BindingFlags.Instance | BindingFlags.NonPublic);

        public static bool IsAnyCrewOwned(int sceneIndex) =>
            sceneIndex > 0 && _allOwnedHouses.Contains((ushort)sceneIndex);

        public static bool IsLocalCrewOwned(int sceneIndex) =>
            sceneIndex > 0 && _crewOwnedHouses.Contains((ushort)sceneIndex);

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
                if (bootstrap.PlayerCrewHouses != null)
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
            if (msg == null) return;
            _allOwnedHouses.Clear();
            _crewOwnedHouses.Clear();
            _ownerCrewByHouse.Clear();
            if (msg.HouseSceneIndices != null && msg.HouseOwnerCrewIds != null)
            {
                int len = Math.Min(msg.HouseSceneIndices.Length, msg.HouseOwnerCrewIds.Length);
                for (int i = 0; i < len; i++)
                {
                    ushort houseIdx = msg.HouseSceneIndices[i];
                    Guid ownerCrew = msg.HouseOwnerCrewIds[i];
                    if (houseIdx == 0 || ownerCrew == Guid.Empty) continue;
                    _allOwnedHouses.Add(houseIdx);
                    _ownerCrewByHouse[houseIdx] = ownerCrew;
                    if (localCrewId != Guid.Empty && ownerCrew == localCrewId)
                        _crewOwnedHouses.Add(houseIdx);
                }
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

            for (ushort sceneIdx = 201; sceneIdx <= 206 && sceneIdx < objs.Length; sceneIdx++)
            {
                SaveableObject so = objs[sceneIdx];
                if (so == null) continue;
                bool ownedByUs = !forceReset && _crewOwnedHouses.Contains(sceneIdx);
                bool ownedByAny = !forceReset && (_allOwnedHouses.Contains(sceneIdx) || ownedByUs);
                so.extraSetting = ownedByUs;

                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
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

            for (ushort sceneIdx = 201; sceneIdx <= 206 && sceneIdx < objs.Length; sceneIdx++)
            {
                SaveableObject so = objs[sceneIdx];
                if (so == null) continue;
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
