using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// The mods this build knows by name: handled by an adapter or checked and listed in
    /// MOD_COMPATIBILITY.md. The list only decides whether a player's mod is reported as unknown.
    /// It never makes a mod required, compatible or allowed.
    /// </summary>
    internal static class KnownMods
    {
        /// <summary>
        /// Purely client-side mods (VR, UI/HUD, camera, audio, translators, performance, QoL)
        /// that are safe to admit on any server without requiring the server or other players to install them.
        /// </summary>
        private static readonly HashSet<string> ClientOnlyGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ModCapabilityMap.HelmVrGuid,
            "raicuparta.uuvr-legacy",
            "com.DogEggz.sailwind.freecameraandcollision",
            "com.keevi.performancetweaks",
            "com.raddude.betterlanternsandlights",
            "pr0skynesis.cookedinfo",
            "pr0skynesis.profitpercent",
            "pr0skynesis.sailinfo",
            "zzz.raddude.modversionchecker",
            "com.bepis.bepinex.configurationmanager",
            "gravydevsupreme.xunity.autotranslator",
            "gravydevsupreme.xunity.resourceredirector",
            "com.pander33.sailwind.returntomainmenu",
        };

        private static readonly HashSet<string> SharedKnownGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // Handled in Sync/ without a ModFeatures flag.
            "com.august.moresailwindsails",
            "com.hornmod.vikinghorn",
            "com.larsonlogistics.sailwind.navsuite",
            "com.nandbrew.anchorimprovements",
            "com.nandbrew.bettertables",
            "com.nandbrew.nandcommand",
            Sync.ModCatalog.NandFixesGuid,
            "com.nandbrew.simpletides",
            "com.nandbrew.towableboats",
            "com.nandbrew.Windicators",
            "com.raddude.radrefinements",
            "com.vikingdmike.musicmod",
            "DogEggz.Moorlinefix",
            "DogEggz.PowerfulOar",
            "fluffyjesus.sailwind.hanginghammock",
            "ISA_RainCollector",
            // Published by the maintainer of Sailwind Co-op.
            "com.pander33.sailwind.heraldchat",
            "com.pander33.sailwind.newyearfireworks",
            "com.pander33.sailwind.signalflares",
            // MOD_COMPATIBILITY.md, "Compatible Out of the Box".
            "com.app24.sailwindmoddinghelper",
            "com.nandbrew.furniturefix",
            "com.nandbrew.nandtweaks",
            "com.nandbrew.sailcollisionfix",
            "com.nandbrew.savecleaner",
            "com.raddude.modsavebackups",
            "com.raddude.radfixes",
        };

        internal static bool IsClientOnly(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid)) return false;
            string name = guid.Trim();
            return ClientOnlyGuids.Contains(name) || ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(name);
        }

        internal static bool Contains(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid)) return false;
            string name = guid.Trim();
            return ClientOnlyGuids.Contains(name) || SharedKnownGuids.Contains(name) ||
                ServerModCompatCoordinator.IsWorldCriticalOrFeatureMod(name) ||
                ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(name) ||
                ServerModCompatCoordinator.TryGetUnsupportedDedicatedModName(name, out _);
        }
    }
}
