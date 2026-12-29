using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class GalleyPotCompat
    {
        private static bool _installed, _qualified, _vittles;
        private static MethodInfo _drinks, _extra, _liquid, _provisions, _scale, _brine, _dough, _rice, _cold;
        private static Type _skillet;
        private static object _potMethod;
        private static float _nextReadWarning;
        internal static bool Installed => _installed;
        internal static bool Qualified => _qualified && ModApi.ModSyncOwnership.AdapterMayRun(BetterStovesCompat.Guid) &&
            (!_vittles || ModApi.ModSyncOwnership.AdapterMayRun(BetterStovesCompat.VittlesGuid));

        private static bool Active(string id, out BepInEx.PluginInfo info) =>
            Chainloader.PluginInfos.TryGetValue(id, out info) && info?.Instance != null && info.Instance.enabled;
        private static bool VersionIs(Version actual, int build) =>
            actual?.Major == 1 && actual.Minor == 0 && actual.Build == build && actual.Revision <= 0;

        internal static void Init()
        {
            _installed = _qualified = _vittles = false;
            bool stove = Active(BetterStovesCompat.Guid, out var st);
            _vittles = Active(BetterStovesCompat.VittlesGuid, out var vi);
            _installed = stove || _vittles;
            if (!stove || !VersionIs(st.Metadata.Version, 20)) return;
            try
            {
                if (st.Instance.GetType().Assembly.GetType("BetterStoves.SoupSpoilFix") == null) return;
                if (!_vittles) { _qualified = true; return; }
                if (!VersionIs(vi.Metadata.Version, 80)) return;
                var a = vi.Instance.GetType().Assembly;
                Type T(string name) => a.GetType(name, true);
                MethodInfo M(string name, string method, params Type[] args) =>
                    AccessTools.Method(T(name), method, args) ?? throw new MissingMethodException(name, method);
                _drinks = M("Vittles.MindVittles", "Drinks", typeof(Component));
                _scale = M("Vittles.MindVittles", "ScaleDrinks", typeof(Component), typeof(float));
                _liquid = M("Vittles.Pots", "LiquidIndexOf", typeof(string));
                _provisions = M("SailwindProvisions.Provisions", "PotState", typeof(ShipItemSoup));
                _skillet = T("Vittles.SkilletItem");
                _brine = M("Vittles.SaltMeat", "IsBrine", typeof(ShipItemSoup));
                _dough = M("Vittles.Dry", "IsDoughPot", typeof(ShipItemSoup));
                _rice = M("Vittles.Dry", "RiceDoughPot", typeof(ShipItemSoup));
                _cold = M("Vittles.ColdPot", "IsColdMix", typeof(ShipItemSoup));
                var kind = T("Vittles.Dishes+Method");
                _extra = M("Vittles.Dishes", "Extra", typeof(Component), kind, typeof(float));
                _potMethod = Enum.Parse(kind, "Pot");
                _qualified = true;
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Galley] Native pot contract unavailable: " + ex.Message); }
        }

        internal static bool Ordinary(ShipItemSoup pot)
        {
            if (!Qualified || pot == null) return false;
            if (!_vittles) return true;
            var args = new object[] { pot };
            return pot.GetComponent(_skillet) == null && !(bool)_brine.Invoke(null, args) &&
                !(bool)_dough.Invoke(null, args) && !(bool)_rice.Invoke(null, args) && !(bool)_cold.Invoke(null, args);
        }

        internal static bool TryRead(ShipItemSoup pot, out GalleyPotProfile profile)
        {
            if (!TryDescribe(pot, out profile)) return false;
            if (!_vittles) return true;
            try
            {
                if (!VittlesCompat.ConfirmedRecipe(pot, profile, out uint revision)) return false;
                profile = profile.WithRevision(revision); return true;
            }
            catch (Exception ex) { WarnRead(ex); return false; }
        }
        private static void WarnRead(Exception ex)
        {
            float now = Time.realtimeSinceStartup;
            if (now >= _nextReadWarning) { _nextReadWarning = now + 5f; Plugin.Logger?.LogWarning("[Galley] Could not read this serving: " + ex.Message); }
        }
        internal static bool TryDescribe(ShipItemSoup pot, out GalleyPotProfile profile)
        {
            profile = default;
            if (!Qualified || pot == null || pot.currentWater <= 0) return false;
            if (!_vittles) return true;
            try
            {
                if (!Ordinary(pot)) return false;
                var args = new object[] { pot };
                int provisions = (int)_provisions.Invoke(null, args);
                if (provisions > 0) { profile = new GalleyPotProfile(provisions > 1 ? (byte)3 : (byte)2, 0, 0, 0, 0, 0); return true; }
                float done = pot.GetCurrentCookedPercentage(), extra = (float)_extra.Invoke(null, new object[] { pot, _potMethod, done });
                float n = 0, alcohol = 0, water = 0;
                if (_drinks.Invoke(null, args) is Dictionary<string, float> values)
                    foreach (var kv in values)
                    {
                        int id = (int)_liquid.Invoke(null, new object[] { kv.Key });
                        if (id <= 0) continue;
                        n += kv.Value; alcohol += kv.Value * Liquids.GetLiquidAlcohol(id); water += kv.Value * Liquids.GetLiquidHydration(id);
                    }
                profile = new GalleyPotProfile(1, n / pot.currentWater, alcohol / pot.currentWater,
                    n > .01f ? water / n - Liquids.GetLiquidHydration(1) : 0f, extra, done);
                return profile.Valid;
            }
            catch (Exception ex)
            {
                WarnRead(ex);
                return false;
            }
        }

        internal static void ProjectDrinks(ShipItemSoup pot, float before)
        {
            if (!_vittles || !Qualified || before <= 0 || pot.currentWater >= before || pot.currentSalted >= 7700f) return;
            try { _scale.Invoke(null, new object[] { pot, pot.currentWater / before }); }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Galley] Could not update this recipe: " + ex.Message); }
        }
    }
}
