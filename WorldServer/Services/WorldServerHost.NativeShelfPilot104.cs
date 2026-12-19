using System;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Sailwind 1.0.4 (Steam build 27491577), compiled separately from the
        // geometry-only spawner index. No prices or poses come from purchase intents.
        private static readonly ushort[] ShelfPilotSites = { 355, 1082, 1107, 1482, 1589, 1754 };

        partial void ConfigureNativeShelfPilot()
        {
            QualifiedNativeShelfSites = Array.AsReadOnly(ShelfPilotSites);
            ResolveQualifiedNativeShelfOffer = ResolveShelfPilotOffer;
        }

        private NativeShelfOffer ResolveShelfPilotOffer(Guid buyerId, ushort site)
        {
            if (!TryShelfPilotSpec(site, out int port, out int expectedPrefab, out int currency, out var rot, out var scene) ||
                !VanillaShelfSites.TryGet(site, out int prefab, out var anchor) || prefab != expectedPrefab ||
                !Database.Players.TryGetValue(buyerId, out var player) ||
                player.Reputation == null || currency >= player.Reputation.Length ||
                ModCompat == null || !ModCompat.TryGetNativeShelfRate(currency, out var rate) ||
                Ports == null || !Ports.FindNearestPort(anchor, out var nearest, out _) || nearest.PortIndex != port ||
                !NativeShelfVanillaPrice104.TryPrice(120, 1f, player.Reputation[currency], rate, out int coins) || coins <= 0)
                return null;

            // Both compass prefabs have native condition/amount 0 and use the exact spawner world rotation.
            return new NativeShelfOffer(site, port, prefab, currency, coins, anchor, rot, scene, 0f, 0f, dayOnly: true);
        }

        internal static bool TryShelfPilotSpec(ushort site, out int port, out int prefab, out int currency,
            out Quaternion rotation, out string scene)
        {
            switch (site)
            {
                case 355:
                    port = 2; prefab = 80; currency = 0;
                    rotation = new Quaternion(0f, -.707107347f, 0f, .707106215f);
                    scene = "island 3 A Neverdin";
                    return true;
                case 1082:
                case 1107:
                    port = 15; prefab = 82; currency = 2;
                    rotation = new Quaternion(0f, .716550485f, 0f, .697535234f);
                    scene = "island 15 M (Fort)";
                    return true;
                case 1482:
                    port = 6; prefab = 80; currency = 0;
                    rotation = new Quaternion(.082293298f, -.784394645f, -.064933111f, .611339958f);
                    scene = "island 20 A (Oasis)";
                    return true;
                case 1589:
                    port = 18; prefab = 82; currency = 2;
                    rotation = new Quaternion(-1.83290e-7f, -.919858271f, 3.80129e-7f, .392250892f);
                    scene = "island 21 M (siren song)";
                    return true;
                case 1754:
                    port = 21; prefab = 82; currency = 2;
                    rotation = new Quaternion(-4.84210e-7f, -.707803782f, 4.85166e-7f, .706409093f);
                    scene = "island 25 (chronos)";
                    return true;
                default:
                    port = prefab = currency = -1;
                    rotation = default;
                    scene = null;
                    return false;
            }
        }
    }

    public sealed partial class ServerModCompatCoordinator
    {
        internal bool TryGetNativeShelfRate(int currency, out float rate)
        {
            rate = 0f;
            if (currency < 0 || currency >= 4 || !_hasMarket || !_marketVanillaStock ||
                !_marketHasFx || _marketHasDemand || CargoPriceGridActive || RequiresEconomyOverhaulAdapter(_config) ||
                _eoFleetInvalid || _eoFleet != null || _marketContinuation != null ||
                _marketRevision == 0 || !IsValidPositiveRates(_marketRates))
                return false;
            rate = (float)_marketRates[currency];
            return true;
        }
    }
}
