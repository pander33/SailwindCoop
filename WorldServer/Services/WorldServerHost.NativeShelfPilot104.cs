using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Six native 1.0.4 / 1.0.5 merchant bindings, compiled separately from the
        // geometry-only spawner index. No prices or poses come from purchase intents.
        partial void ConfigureNativeShelfPilot()
        {
            QualifiedNativeShelfSites = VanillaShelfSites.NativeCheckoutSites;
            ResolveQualifiedNativeShelfOffer = ResolveShelfPilotOffer;
        }

        private NativeShelfOffer ResolveShelfPilotOffer(Guid buyerId, ushort site)
        {
            if (!NativeCompassShelfBindings104.TryGet(site, out var row) ||
                !VanillaShelfSites.TryGet(site, out int prefab, out var anchor) || prefab != row.Prefab ||
                !Database.Players.TryGetValue(buyerId, out var player) ||
                player.Reputation == null || row.Currency >= player.Reputation.Length ||
                ModCompat == null || !ModCompat.TryGetNativeShelfRate(row.Currency, out var rate) ||
                Ports == null || !Ports.FindNearestPort(anchor, out var nearest, out _) || nearest.PortIndex != row.Port)
                return null;
            return row.Resolve(anchor, player.Reputation[row.Currency], rate);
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
