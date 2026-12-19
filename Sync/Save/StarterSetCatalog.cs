using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class StarterSetCatalog
    {
        private static readonly Dictionary<int, List<StarterItemTemplate>> _capturedRegions =
            new Dictionary<int, List<StarterItemTemplate>>();

        public static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(StarterSet), "Update", Type.EmptyTypes, target =>
                harmony.Patch(
                    target,
                    prefix: new HarmonyMethod(typeof(StarterSetCatalog), nameof(PreUpdate))
                    {
                        priority = Priority.First,
                    }));
            PatchHealth.Report("Starter sets", hooks);
        }

        private static bool PreUpdate(StarterSet __instance)
        {
            try
            {
                CaptureSet(__instance);
                if (SessionGateway.IsDedicatedActive)
                {
                    return false;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[StarterSetCatalog] PreUpdate: " + e.Message);
            }
            return true;
        }

        public static void CaptureAllSceneSets()
        {
            try
            {
                StarterSet[] sets = UnityEngine.Object.FindObjectsOfType<StarterSet>();
                if (sets == null) return;
                for (int i = 0; i < sets.Length; i++)
                    CaptureSet(sets[i]);
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[StarterSetCatalog] CaptureAllSceneSets: " + e.Message);
            }
        }

        private static void CaptureSet(StarterSet set)
        {
            if (set == null) return;
            int region = (int)set.region;
            if (region < 0 || region > 2 || _capturedRegions.ContainsKey(region))
                return;

            Transform root = set.transform;
            if (root == null || root.childCount == 0)
                return;

            WorldDatabase.GetRegionStarterSpec(
                region,
                out _,
                out Vector3 specBoatPos,
                out Quaternion specBoatRot,
                out _,
                out _,
                out _,
                out _,
                out _,
                out _,
                out _);

            Vector3 foOffset = FloatingOriginManager.instance != null
                ? FloatingOriginManager.instance.outCurrentOffset
                : Vector3.zero;

            Vector3 refPos = specBoatPos;
            Quaternion refRot = specBoatRot;
            if (set.starterBoat != null)
            {
                Vector3 liveRealPos = set.starterBoat.position - foOffset;
                if ((liveRealPos - specBoatPos).sqrMagnitude < 4f)
                {
                    refPos = liveRealPos;
                    refRot = set.starterBoat.rotation;
                }
            }

            Quaternion invRefRot = Quaternion.Inverse(refRot);
            var list = new List<StarterItemTemplate>(root.childCount);
            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (child == null) continue;
                SaveablePrefab sav = child.GetComponent<SaveablePrefab>();
                if (sav == null || sav.prefabIndex <= 0) continue;
                ShipItem si = child.GetComponent<ShipItem>();

                Vector3 realWorldAtDrop = (child.position - foOffset) + new Vector3(0f, -15f, 0f);
                list.Add(new StarterItemTemplate
                {
                    PrefabIndex = sav.prefabIndex,
                    BoatLocalPos = invRefRot * (realWorldAtDrop - refPos),
                    BoatLocalRot = invRefRot * child.rotation,
                    Amount = si != null ? si.amount : 1f,
                    Health = si != null ? si.health : 100f,
                });
            }

            if (list.Count > 0)
            {
                _capturedRegions[region] = list;
                Plugin.Logger?.LogInfo("[StarterSetCatalog] Captured " + list.Count + " starter items for region " + region);
            }
        }

        internal static bool TryGetTemplates(int region, out StarterItemTemplate[] templates)
        {
            templates = null;
            if (!_capturedRegions.TryGetValue(region, out var existing) || existing == null || existing.Count == 0)
                CaptureAllSceneSets();
            if (!_capturedRegions.TryGetValue(region, out var list) || list.Count == 0 ||
                list.Count > StarterItemTemplate.MaxCount) return false;
            var directory = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.directory : null;
            if (directory == null) return false;
            foreach (var t in list)
            {
                if (t.PrefabIndex >= directory.Length) return false;
                var prefab = directory[t.PrefabIndex];
                if (prefab == null || prefab.GetComponent<ShipItem>() == null ||
                    prefab.GetComponent<SaveablePrefab>() == null) return false;
            }
            templates = list.ToArray();
            return true;
        }

        public static void SpawnStarterSetOnVessel(ushort boatIndex, byte starterRegion)
        {
            if (boatIndex == 0 || !GameState.playing || GameState.currentlyLoading)
                return;

            int region = starterRegion <= 2 ? starterRegion : 0;
            if (!_capturedRegions.ContainsKey(region))
                CaptureAllSceneSets();
            if (!_capturedRegions.TryGetValue(region, out List<StarterItemTemplate> templates) ||
                templates == null ||
                templates.Count == 0)
            {
                Plugin.Logger?.LogWarning("[StarterSetCatalog] No templates captured for region=" + region + " boat=" + boatIndex);
                return;
            }

            Transform hull = BoatLocator.FindByIndex(boatIndex);
            Transform body = BoatSync.ResolveSaveableBody(hull);
            if (hull == null || body == null)
            {
                Plugin.Logger?.LogWarning("[StarterSetCatalog] Target vessel hull missing for boat=" + boatIndex);
                return;
            }

            GameObject[] directory = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.directory : null;
            if (directory == null)
            {
                Plugin.Logger?.LogWarning("[StarterSetCatalog] PrefabsDirectory unavailable for boat=" + boatIndex);
                return;
            }

            var coop = CoopBehaviour.Instance;
            ItemSync items = coop != null ? coop.Items : null;
            int spawned = 0;
            for (int i = 0; i < templates.Count; i++)
            {
                StarterItemTemplate tmpl = templates[i];
                if (tmpl.PrefabIndex <= 0 || tmpl.PrefabIndex >= directory.Length || directory[tmpl.PrefabIndex] == null)
                    continue;

                Vector3 worldPos = body.TransformPoint(tmpl.BoatLocalPos);
                Quaternion worldRot = body.rotation * tmpl.BoatLocalRot;
                GameObject go = UnityEngine.Object.Instantiate(directory[tmpl.PrefabIndex], worldPos, worldRot);
                if (go == null) continue;

                ShipItem shipItem = go.GetComponent<ShipItem>();
                SaveablePrefab saveable = go.GetComponent<SaveablePrefab>();
                if (shipItem == null || saveable == null)
                {
                    UnityEngine.Object.Destroy(go);
                    continue;
                }

                saveable.prefabIndex = tmpl.PrefabIndex;
                shipItem.sold = true;
                ItemOwnership.MarkPurchase(shipItem, starter: true);
                shipItem.amount = tmpl.Amount;
                shipItem.health = tmpl.Health;
                // Fresh Good prefabs default to missionIndex=0 (first mission slot, null in a new world),
                // which throws NullReferenceException in UpdateLookText() and aborts ItemSync drops.
                shipItem.GetComponent<Good>()?.RegisterAsMissionless();
                if (items != null)
                    items.RegisterLocalBoatItem(shipItem, boatIndex);
                else if (saveable.instanceId == 0)
                    saveable.RegisterToSave();
                spawned++;
            }

            Plugin.Logger?.LogInfo("[StarterSetCatalog] Spawned " + spawned + " starter items on boat=" + boatIndex + " region=" + region);
        }
    }
}
