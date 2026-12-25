using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Client Harmony hooks for the built-in Co-op Guide scroll (prefab 91, reserved amount 100):
    /// - Supplies rendered pages before ShipItemScroll.OnLoad indexes past the vanilla directory.
    /// - Repairs LODGroup bounds when reconstructed hidden on a belt (scale 0).
    /// - Marks the guide opened on local pickup to dismiss the one-time belt notice.
    /// - Rolls/unrolls the held scroll on right-click and opens the full guide URL on middle-click.
    /// - Prevents selling/destroying the zero-value guide at shopkeepers (vanilla and Economy Overhaul).
    /// </summary>
    internal static class CoopGuideScrollPatches
    {
        private static readonly FieldInfo FPages = AccessTools.Field(typeof(ShipItemScroll), "pages");
        private static readonly FieldInfo FPageCount = AccessTools.Field(typeof(ShipItemScroll), "pageCount");
        private static readonly FieldInfo FCurrentPage = AccessTools.Field(typeof(ShipItemScroll), "currentPage");
        private static readonly FieldInfo FTutorial = AccessTools.Field(typeof(ShipItemScroll), "tutorialScroll");
        private static readonly FieldInfo FFilter = AccessTools.Field(typeof(ShipItemScroll), "filter");
        private static readonly FieldInfo FOpenMesh = AccessTools.Field(typeof(ShipItemScroll), "openMesh");
        private static readonly FieldInfo FClosedMesh = AccessTools.Field(typeof(ShipItemScroll), "closedMesh");
        private static readonly FieldInfo FPageRenderer = AccessTools.Field(typeof(ShipItemScroll), "page");
        private static readonly FieldInfo FArrowUp = AccessTools.Field(typeof(ShipItemScroll), "arrowUp");
        private static readonly FieldInfo FArrowDown = AccessTools.Field(typeof(ShipItemScroll), "arrowDown");

        // Tracks both active and inactive guide scrolls (e.g., stored in crates) so
        // texture rebuilds on keybind changes never leave an inactive scroll with destroyed textures.
        private static readonly List<ShipItemScroll> TrackedGuides = new List<ShipItemScroll>();

        private const float OpenUrlCooldownSec = 1.5f;
        private static float _lastOpenUrlAt = -10f;

        internal static bool IsGuide(ShipItem item)
        {
            if (!(item is ShipItemScroll) || item == null) return false;
            if (!CoopGuideScrollPolicy.IsGuide(CoopGuideScrollPolicy.PrefabIndex, item.amount)) return false;
            var save = item.GetComponent<SaveablePrefab>();
            return save != null && save.prefabIndex == CoopGuideScrollPolicy.PrefabIndex;
        }

        internal static void Apply(Harmony harmony)
        {
            if (harmony == null) return;
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(ShipItemScroll), "OnLoad", Type.EmptyTypes,
                m => harmony.Patch(m, prefix: new HarmonyMethod(typeof(CoopGuideScrollPatches), nameof(PreScrollLoad))));
            hooks.Install(typeof(ShipItem), "AddLODGroup", Type.EmptyTypes,
                m => harmony.Patch(m, postfix: new HarmonyMethod(typeof(CoopGuideScrollPatches), nameof(PostAddLodGroup))));
            hooks.Install(typeof(ShipItemScroll), "OnPickup", Type.EmptyTypes,
                m => harmony.Patch(m, postfix: new HarmonyMethod(typeof(CoopGuideScrollPatches), nameof(PostScrollPickup))));
            hooks.Install(typeof(ShipItemScroll), "OnScroll", new[] { typeof(float) },
                m => harmony.Patch(m, prefix: new HarmonyMethod(typeof(CoopGuideScrollPatches), nameof(PreScrollWheel))));
            hooks.Install(typeof(ShipItem), "OnAltActivate", Type.EmptyTypes,
                m => harmony.Patch(m, prefix: new HarmonyMethod(typeof(CoopGuideScrollPatches), nameof(PreAltActivate))));
            hooks.Install(typeof(Shopkeeper), "OnTriggerEnter", new[] { typeof(Collider) },
                m => harmony.Patch(m, prefix: new HarmonyMethod(typeof(CoopGuideScrollPatches), nameof(PreShopTriggerEnter))));
            hooks.Install(typeof(Shopkeeper), "TryToBuyItem", new[] { typeof(ShipItem) },
                m => harmony.Patch(m, prefix: new HarmonyMethod(typeof(CoopGuideScrollPatches), nameof(PreShopTryBuy)) { priority = Priority.First }));
            hooks.Install(typeof(BuyItemUI), "ActivateUI", new[] { typeof(ShipItem), typeof(Shopkeeper), typeof(string), typeof(bool) },
                m => harmony.Patch(m, prefix: new HarmonyMethod(typeof(CoopGuideScrollPatches), nameof(PreBuyItemUiActivate))));
            PatchHealth.Report("Co-op Guide", hooks);
        }

        internal static void RefreshTrackedGuides(Texture2D[] textures)
        {
            if (textures == null || textures.Length == 0) return;
            for (int i = TrackedGuides.Count - 1; i >= 0; i--)
            {
                var scroll = TrackedGuides[i];
                if (scroll == null)
                {
                    TrackedGuides.RemoveAt(i);
                    continue;
                }
                if (!IsGuide(scroll)) continue;
                BindTexturesToScroll(scroll, textures);
            }
        }

        internal static void ClearTrackedGuides() => TrackedGuides.Clear();

        private static void TrackGuide(ShipItemScroll scroll)
        {
            if (scroll == null) return;
            for (int i = TrackedGuides.Count - 1; i >= 0; i--)
            {
                if (TrackedGuides[i] == null) TrackedGuides.RemoveAt(i);
                else if (ReferenceEquals(TrackedGuides[i], scroll)) return;
            }
            TrackedGuides.Add(scroll);
        }

        private static void BindTexturesToScroll(ShipItemScroll scroll, Texture[] textures)
        {
            FPages?.SetValue(scroll, textures);
            FPageCount?.SetValue(scroll, textures.Length);
            int pageIndex = 0;
            if (FCurrentPage?.GetValue(scroll) is int cur && cur >= 0 && cur < textures.Length)
                pageIndex = cur;
            else
                FCurrentPage?.SetValue(scroll, 0);

            var renderer = FPageRenderer?.GetValue(scroll) as Renderer;
            if (renderer != null && renderer.material != null)
                renderer.material.mainTexture = textures[pageIndex];
        }

        private static bool PreScrollLoad(ShipItemScroll __instance)
        {
            try
            {
                if (!IsGuide(__instance)) return true;

                Texture[] pages = CoopGuideScrollRenderer.GetPages();
                if (pages == null || pages.Length == 0)
                {
                    Plugin.Logger?.LogWarning("[CoopGuide] Guide page textures unavailable on load.");
                    return false;
                }

                MeshFilter filter = __instance.GetComponent<MeshFilter>();
                Mesh openMesh = FOpenMesh?.GetValue(__instance) as Mesh;
                FFilter?.SetValue(__instance, filter);
                if (FClosedMesh != null && FClosedMesh.GetValue(__instance) == null && filter != null)
                {
                    if (filter.sharedMesh != null && !ReferenceEquals(filter.sharedMesh, openMesh))
                        FClosedMesh.SetValue(__instance, filter.sharedMesh);
                }

                FPages?.SetValue(__instance, pages);
                FPageCount?.SetValue(__instance, pages.Length);
                FCurrentPage?.SetValue(__instance, 0);
                FTutorial?.SetValue(__instance, false);

                __instance.name = CoopGuideContent.Title;
                __instance.description = "RMB: roll up. Middle-click: open full guide.";
                __instance.value = 0;

                bool held = __instance.held != null;
                if (held && filter != null && openMesh != null)
                    filter.sharedMesh = openMesh;
                var page = FPageRenderer?.GetValue(__instance) as Renderer;
                if (page != null)
                {
                    Material mat = page.material;
                    if (mat != null)
                    {
                        mat.mainTexture = pages[0];
                        MakeMatteParchment(mat);
                    }
                    page.enabled = held;
                }
                if (FArrowUp?.GetValue(__instance) is GameObject up) up.SetActive(false);
                if (FArrowDown?.GetValue(__instance) is GameObject down) down.SetActive(held && pages.Length > 1);

                try { __instance.UpdateLookText(); } catch { }
                TrackGuide(__instance);
                // Replay any remote open/page state that arrived before OnLoad ran.
                ItemComponents.CompleteScrollLoad(__instance);
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[CoopGuide] PreScrollLoad failed: " + e.Message);
                return false;
            }
        }

        private static void PostAddLodGroup(ShipItem __instance)
        {
            try
            {
                if (!IsGuide(__instance)) return;
                var lod = __instance.GetComponent<LODGroup>();
                if (lod == null) return;
                if (lod.size > 0f && !float.IsInfinity(lod.size) && !float.IsNaN(lod.size)) return;

                Mesh mesh = FClosedMesh?.GetValue(__instance) as Mesh ?? __instance.GetComponent<MeshFilter>()?.sharedMesh;
                if (mesh == null) return;
                Bounds bounds = mesh.bounds;
                Vector3 sz = bounds.size;
                Vector3 c = bounds.center;
                float localSize = Math.Max(sz.x, Math.Max(sz.y, sz.z));
                if (localSize > 0f && !float.IsNaN(localSize) && !float.IsInfinity(localSize) &&
                    !float.IsNaN(c.x) && !float.IsNaN(c.y) && !float.IsNaN(c.z))
                {
                    lod.localReferencePoint = c;
                    lod.size = localSize;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[CoopGuide] PostAddLodGroup failed: " + e.Message);
            }
        }

        private static void PostScrollPickup(ShipItemScroll __instance)
        {
            try
            {
                if (!IsGuide(__instance)) return;
                TrackGuide(__instance);
                Texture[] latest = CoopGuideScrollRenderer.GetPages();
                if (latest != null && latest.Length > 0 && !ReferenceEquals(FPages?.GetValue(__instance), latest))
                    BindTexturesToScroll(__instance, latest);

                if (__instance.held != null && __instance.held.GetHeldItem() == __instance)
                    CoopBehaviour.Instance?.NotifyCoopGuideOpened();
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[CoopGuide] PostScrollPickup failed: " + e.Message);
            }
        }

        private static bool PreScrollWheel(ShipItemScroll __instance)
        {
            try
            {
                if (!IsGuide(__instance)) return true;
                if (FPageRenderer?.GetValue(__instance) is Renderer page && !page.enabled)
                    return false;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[CoopGuide] PreScrollWheel failed: " + e.Message);
            }
            return true;
        }

        private static bool PreAltActivate(ShipItem __instance)
        {
            try
            {
                if (InteractionContext.Suppressed) return true;
                if (!IsGuide(__instance)) return true;
                if (!__instance.sold || __instance.held == null || __instance.held.GetHeldItem() != __instance)
                    return true;

                var scroll = (ShipItemScroll)__instance;
                var page = FPageRenderer?.GetValue(scroll) as Renderer;
                var filter = FFilter?.GetValue(scroll) as MeshFilter ?? scroll.GetComponent<MeshFilter>();
                var openMesh = FOpenMesh?.GetValue(scroll) as Mesh;
                var closedMesh = FClosedMesh?.GetValue(scroll) as Mesh;

                bool currentlyOpen = page != null && page.enabled;
                if (currentlyOpen)
                {
                    page.enabled = false;
                    if (filter != null && closedMesh != null) filter.sharedMesh = closedMesh;
                    if (FArrowUp?.GetValue(scroll) is GameObject up) up.SetActive(false);
                    if (FArrowDown?.GetValue(scroll) is GameObject down) down.SetActive(false);
                    try { UISoundPlayer.instance?.PlayCloseSound(); } catch { }
                }
                else
                {
                    if (page != null) page.enabled = true;
                    if (filter != null && openMesh != null) filter.sharedMesh = openMesh;
                    int cur = FCurrentPage?.GetValue(scroll) is int c ? c : 0;
                    int count = FPageCount?.GetValue(scroll) is int n ? n : 0;
                    if (FArrowUp?.GetValue(scroll) is GameObject up) up.SetActive(cur > 0);
                    if (FArrowDown?.GetValue(scroll) is GameObject down) down.SetActive(cur < count - 1);
                    try { UISoundPlayer.instance?.PlayOpenSound(); } catch { }
                }

                ItemSync.Instance?.NotifyItemStateChanged(scroll, currentlyOpen ? "guide-roll" : "guide-unroll");
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[CoopGuide] PreAltActivate failed: " + e.Message);
                return true;
            }
        }

        internal static void TickHeldGuideInput(bool inputAllowed)
        {
            if (!inputAllowed || InteractionContext.Suppressed) return;
            if (!GameState.playing || GameState.currentlyLoading || GameState.inCursorMenu || GameState.inBed != null)
                return;
            if (!Input.GetMouseButtonDown(2)) return;

            ShipItem held = ItemSync.Instance?.LocalHeldItem;
            if (!(held is ShipItemScroll scroll) || !IsGuide(scroll) ||
                !scroll.sold || scroll.held == null || scroll.held.GetHeldItem() != scroll)
                return;

            // Only open the browser while the scroll is unrolled for reading.
            if (FPageRenderer?.GetValue(scroll) is Renderer page && !page.enabled)
                return;

            float now = Time.unscaledTime;
            if (now - _lastOpenUrlAt < OpenUrlCooldownSec) return;
            _lastOpenUrlAt = now;
            try { UISoundPlayer.instance?.PlayUISound(UISounds.buttonClick, 1f, 1f); } catch { }
            Application.OpenURL(CoopGuideContent.GuideUrl);
        }

        private static ShipItem ResolveColliderItem(Collider other)
        {
            if (other == null) return null;
            var direct = other.GetComponent<ShipItem>();
            if (direct != null) return direct;
            var proxy = other.GetComponent<ItemRigidbody>() ?? other.GetComponentInParent<ItemRigidbody>();
            if (proxy != null) return proxy.GetShipItem();
            return other.GetComponentInParent<ShipItem>();
        }

        private static void MakeMatteParchment(Material mat)
        {
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0f);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0f);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
            if (mat.HasProperty("_SpecularHighlights"))
            {
                mat.SetFloat("_SpecularHighlights", 0f);
                mat.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
            }
            if (mat.HasProperty("_GlossyReflections"))
            {
                mat.SetFloat("_GlossyReflections", 0f);
                mat.EnableKeyword("_GLOSSYREFLECTIONS_OFF");
            }
        }

        private static bool PreShopTriggerEnter(Collider other)
        {
            try
            {
                var item = ResolveColliderItem(other);
                if (item != null && IsGuide(item))
                    return false;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[CoopGuide] PreShopTriggerEnter failed: " + e.Message);
            }
            return true;
        }

        private static bool PreShopTryBuy(ref ShipItem item)
        {
            try
            {
                if (item != null && IsGuide(item))
                {
                    item = null;
                    return false;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[CoopGuide] PreShopTryBuy failed: " + e.Message);
            }
            return true;
        }

        private static bool PreBuyItemUiActivate(ShipItem item)
        {
            try
            {
                if (item != null && IsGuide(item))
                    return false;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[CoopGuide] PreBuyItemUiActivate failed: " + e.Message);
            }
            return true;
        }
    }
}
