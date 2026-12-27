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
        private static readonly HashSet<string> Guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // Handled in Sync/ without a ModFeatures flag.
            "com.august.moresailwindsails",
            "com.DogEggz.sailwind.freecameraandcollision",
            "com.hornmod.vikinghorn",
            "com.larsonlogistics.sailwind.navsuite",
            "com.nandbrew.anchorimprovements",
            "com.nandbrew.bettertables",
            "com.nandbrew.nandcommand",
            "com.nandbrew.simpletides",
            "com.nandbrew.towableboats",
            "com.nandbrew.Windicators",
            "com.raddude.radrefinements",
            "com.vikingdmike.musicmod",
            "DogEggz.Moorlinefix",
            "DogEggz.PowerfulOar",
            "fluffyjesus.sailwind.hanginghammock",
            "ISA_RainCollector",
            ModCapabilityMap.HelmVrGuid,
            // Published by the maintainer of Sailwind Co-op.
            "com.pander33.sailwind.heraldchat",
            "com.pander33.sailwind.newyearfireworks",
            "com.pander33.sailwind.returntomainmenu",
            "com.pander33.sailwind.signalflares",
            // MOD_COMPATIBILITY.md, "Compatible Out of the Box".
            "com.app24.sailwindmoddinghelper",
            "com.keevi.performancetweaks",
            "com.nandbrew.furniturefix",
            "com.nandbrew.nandfixes",
            "com.nandbrew.nandtweaks",
            "com.nandbrew.savecleaner",
            "com.raddude.betterlanternsandlights",
            "com.raddude.modsavebackups",
            "com.raddude.radfixes",
            "pr0skynesis.cookedinfo",
            "pr0skynesis.profitpercent",
            "pr0skynesis.sailinfo",
            "zzz.raddude.modversionchecker",
            // A settings window that many players have; it changes nothing by itself.
            "com.bepis.bepinex.configurationmanager",
            // UI translators that ModSyncExclude names by default.
            "gravydevsupreme.xunity.autotranslator",
            "gravydevsupreme.xunity.resourceredirector",
        };

        internal static bool Contains(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid)) return false;
            string name = guid.Trim();
            return Guids.Contains(name) || ServerModCompatCoordinator.IsWorldCriticalOrFeatureMod(name) ||
                ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(name) ||
                ServerModCompatCoordinator.TryGetUnsupportedDedicatedModName(name, out _);
        }
    }
}
