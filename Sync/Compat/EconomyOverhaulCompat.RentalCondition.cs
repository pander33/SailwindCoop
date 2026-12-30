using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static bool? _rentalBasisBinary;
        private const BindingFlags RentalMembers = BindingFlags.Static | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static bool ExactRentalBasisRelease()
        {
            if (!Resolve() || NativeSailwindBuild.ObservedExactProfile?.AssemblySha256 != SailwindBuildProfile.Assembly107) return false;
            if (!_rentalBasisBinary.HasValue)
            {
                string digest = Sha256File(_assembly.Location);
                var mvid = _assembly.ManifestModule.ModuleVersionId;
                _rentalBasisBinary = (digest == CargoPriceGridProvider.ReleasedEoDigest &&
                    mvid == new System.Guid("359c7d49-177e-43a8-bdae-156bedff053d")) ||
                    (digest == ModCatalog.EconomyOverhaul133Digest && mvid == new System.Guid("b982f7c4-922a-4ad1-94be-f5fa4b716fdd"));
            }
            return _rentalBasisBinary.Value;
        }

        // Qualification/authority capture only, on demand on Unity's main thread. The caller must
        // supply the exact native instance from its admitted mapping; never search for the closest ship.
        // No wallet, private Bottomry state, panel-cached cleanliness or local rental state is consulted.
        // A successful sample does NOT mean that the ship is eligible to return.
        internal static bool TryReadNativeRentalCondition(PurchasableBoat boat, int nativeSlot, int authoredScene,
            uint generation, int currency, out RentalReturnBasis result)
        {
            result = null;
            try
            {
                if (!boat || boat.isHouse || generation == 0 || currency < 0 || currency > 2 || !ExactRentalBasisRelease()) return false;
                var save = boat.GetComponent<SaveableObject>();
                if (!save || save.sceneIndex != nativeSlot || boat.price <= 0 ||
                    boat.price != RentalTariff124.ReferencePrice107(authoredScene)) return false;
                var rental = T("Rentals");
                object Read(Type type, string name, params object[] args) => type.GetMethod(name,RentalMembers).Invoke(null,args);

                var port = (Port)Read(rental,"HomePort",boat);
                if (!port || (int)Read(rental,"Currency",(int)Read(rental,"HomeRegion",boat)) != currency) return false;

                // Do not turn a missing/unreadable texture into "clean". Native CleanShare
                // gives 1 for null/empty as a display fallback, which is not an authoritative sample.
                double least = 1d; long pixelBudget = 16L * 1024 * 1024;
                int surfaces = 0;
                foreach (var surface in (IEnumerable<CleanableObject>)Read(rental,"Cleanables",boat))
                {
                    if (!surface || ++surfaces > 64) return false;
                    var texture = surface.GetCurrentDirtTex();
                    if (!texture || texture.width <= 0 || texture.height <= 0) return false;
                    long n = (long)texture.width * texture.height;
                    if (n > pixelBudget) return false;
                    pixelBudget -= n;
                    var pixels = (Color32[])Read(T("RentalDirt"),"Pixels",texture);
                    if (pixels == null || pixels.LongLength != n) return false;
                    int clean = 0;
                    foreach(var pixel in pixels) if (pixel.a <= 13) clean++;
                    least = Math.Min(least, (double)clean / pixels.Length);
                }
                bool dirtable = (bool)Read(rental,"Dirtable",boat);
                if (dirtable && surfaces == 0) return false;
                var damage = boat.GetComponent<BoatDamage>();
                float rate = (float)Read(rental,"Rate",currency);
                var rateSource = CurrencyMarket.instance ? RentalRateSource.NativeCurrencyMarket : RentalRateSource.AbsentMarketFallback;
                var adapter = T("SailDamageCompatibility");
                bool present = (bool)Read(adapter,"get_Present");
                if (present != Chainloader.PluginInfos.ContainsKey("kap.saildamage")) return false;
                var rows = Array.Empty<RentalSailCondition>();
                float share = 0f;
                if (present)
                {
                    var model = Read(adapter,"Model"); var warned = adapter.GetField("warned",RentalMembers);
                    if (model == null || (bool)warned.GetValue(null)) return false;
                    // EO's display adapter normalizes a missing array to empty. Request
                    // the underlying result so an unavailable census cannot become a free repair.
                    var listSails = (MethodInfo)adapter.GetField("boatSails",RentalMembers).GetValue(null);
                    var candidates = (Sail[])listSails.Invoke(null,new object[]{boat.transform});
                    if (candidates == null || candidates.Length > 256) return false;
                    var installed = new List<Sail>();
                    foreach (var sail in candidates)
                    {
                        if (!sail) return false;
                        if (sail.IsInstalled()) installed.Add(sail);
                    }
                    if (installed.Count > RentalReturnBasis.MaxSails) return false;
                    var holes = (MethodInfo)adapter.GetField("holeArea",RentalMembers).GetValue(null);
                    var full = (MethodInfo)adapter.GetField("fullArea",RentalMembers).GetValue(null);
                    var config = (FieldInfo)adapter.GetField("share",RentalMembers).GetValue(null);
                    share = ((ConfigEntry<float>)config.GetValue(null)).Value;
                    rows = new RentalSailCondition[installed.Count];
                    for(int i=0;i<rows.Length;i++)
                    {
                        var sail = installed[i];
                        if (!sail) return false;
                        var args = new object[]{sail};
                        rows[i] = new RentalSailCondition(sail.GetSailPrice(),(float)holes.Invoke(model,args),
                            sail.sailArea,(float)full.Invoke(null,args));
                    }
                    if ((bool)warned.GetValue(null)) return false;
                }
                var basis = new RentalReturnBasis(generation,rateSource,rate,damage ? damage.hullDamage : 0f,
                    damage ? damage.waterUnitsCapacity : 0f,dirtable,least,
                    present ? RentalSailSource.Measured : RentalSailSource.ConfirmedNotInstalled,share,rows);
                if (!basis.TryFees(boat.price,out _)) return false;
                result = basis;
                return true;
            }
            catch(Exception e) { Fault("read rental hull condition",e); return false; }
        }
    }
}
