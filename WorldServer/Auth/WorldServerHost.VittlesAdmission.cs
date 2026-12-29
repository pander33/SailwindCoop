using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private static bool DeclaresVittles(ModCapabilityEntry[] caps) => caps != null && Array.Exists(caps, c => c != null &&
            (string.Equals(c.Guid, "com.dixiecapt.sailwind.vittles", StringComparison.OrdinalIgnoreCase) ||
            (ModCapabilityMap.ClampClientFlags(c.Guid, c.FeatureFlags) & ModFeatures.VittlesSoup) != 0));
        private static bool HasVittlesBinding(NegotiatedModApiEntry[] rows) => rows != null && Array.Exists(rows, r => r != null &&
            r.ModId == GalleyScopedItem.ModId && r.SchemaVersion == 1 &&
            (r.NegotiatedFlags & ModScopeWire.ScopesNegotiated) != 0 && !ModWorldPolicy.IsInactive(rows, r.ModId));
        private bool TryAdmitVittlesBinding(WorldClientSession joining, HelloExtMsg hello, NegotiatedModApiEntry[] rows, out string problem)
        {
            problem = null;
            bool actual = DeclaresVittles(hello.Capabilities), bound = HasVittlesBinding(rows);
            bool recipes = (Database.RequiredDurableFeatures & DurableWorldFeatures.VittlesScopedItemsV1) != 0 ||
                (ModApi?.EnumerateKeys(GalleyScopedItem.ModId, ModStateScope.Item).Count ?? 0) != 0;
            if ((actual || recipes || bound) && !bound)
            { problem = "This world requires the updated Vittles item adapter. Update Sailwind Co-op and use the same Vittles mod profile."; return false; }
            if (bound && (!Database.IsDurableCommandWorld || (Database.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0))
            { problem = "The updated Vittles item adapter requires an ordinary durable world."; return false; }
            foreach (var existing in _sessionsByNetId.Values)
            {
                if (existing == joining || existing.PlayerId == Guid.Empty || existing.Stage == PeerJoinStage.CheckingMods) continue;
                // Every prospective simulator in a Vittles world must maintain the same item state. Never elect old or missing adapters.
                if (HasVittlesBinding(existing.EffectiveModApis) != bound)
                { problem = "All players must use the same updated Vittles item adapter before joining this world."; return false; }
            }
            return true;
        }
    }
}
