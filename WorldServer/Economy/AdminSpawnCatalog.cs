using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal static class AdminSpawnCatalog
    {
        // The native gameplay contracts cover these exact template directory
        // slots (Runtime/NativeGameplayAssets.v1.txt); the transfer-only 1.0.3
        // table and the economic labels are not used to authorize creation.
        internal static AdminSpawnCatalogEntry[] Build(ItemCatalogService labels, WorldDatabase db,
            WorldContentCatalog content, bool nativeCaulk, bool nativeCharts, Func<uint,bool> admitted = null, bool nativeMeals = false)
        {
            var rows = new List<AdminSpawnCatalogEntry>();
            bool vanillaSource = string.IsNullOrEmpty(labels.OverrideDigestHex);
            void Native(string key,string label,int prefab,string category,string proof,bool qualified,float health,float amount)
            {
                rows.Add(new AdminSpawnCatalogEntry {
                    Key=key, Label=label, Category=category, NativeId=prefab, Kind=AdminSpawnKind.Item, Provider="vanilla",
                    Version="native-contract-v1", Proof=proof, Health=health, Amount=amount,
                    BlockedReason=!vanillaSource ? "Catalog override requires a qualified spawn adapter." :
                        !qualified ? "Native template contract is not active for this world and peers." :
                        content != null && content.Prefabs.ContainsKey(prefab) ? "Native slot has a different pinned provider." : ""
                });
            }
            Native("vanilla:oakum","Oakum",NativeCaulkCatalog.OakumPrefab,"repair",NativeCaulkCatalog.ContractDigest,nativeCaulk,100f,10f);
            for (int id=115;id<=119;id++)
                Native("vanilla:chart-"+id, "Native chart "+id,id,"navigation","native-domain:charts",nativeCharts,0f,0f);
            // Current native meals contracts independently bind all of these slots.
            // Use one explicit fresh raw serving, or an empty bottle; no arbitrary liquid/cooking values.
            for(int id=0;id<=384;id++)
            {
                if(NativeConsumptionRules.TryFood(id,out _))
                    Native("vanilla:raw-food-"+id,"Raw native food "+id,id,"food","native-domain:meals",nativeMeals,100f,0f);
                else if(NativeConsumptionRules.IsBottle(id))
                    Native("vanilla:empty-bottle-"+id,"Empty native bottle "+id,id,"drink","native-domain:meals",nativeMeals,0f,0f);
            }
            var known = new HashSet<int>(rows.Select(e=>e.NativeId));
            foreach(int id in labels.GetKnownPrefabIndices().OrderBy(i=>i))
            {
                if (known.Contains(id) || content != null && content.Prefabs.ContainsKey(id)) continue;
                labels.TryGetItem(id, out var item);
                rows.Add(new AdminSpawnCatalogEntry {
                    Key="inspect:prefab-"+id, Label=ShortText(item.Name, 120), Category=ShortText(item.Category,64),
                    NativeId=id, Kind=AdminSpawnKind.Unsupported, Provider="descriptive catalog", Version="", Proof="",
                    BlockedReason=item.IsContainer ? "Container/contents adapter is not qualified." : "No qualified spawn adapter."
                });
            }
            if (content != null)
            {
                bool pinned=WorldContentStarterBeltLedger.MatchesPin(db,content);
                foreach(var pair in content.Prefabs.OrderBy(kv=>kv.Key))
                {
                    int id=pair.Key; var product=pair.Value; var registration=product.Mod.Registration;
                    bool productUnit=id==product.Unit && id!=product.Box;
                    string kind=productUnit ? "unit" : "product";
                    string reason = !pinned ? "World content is not pinned." :
                        admitted == null || !admitted(registration.ModId) ? "Exact provider registration is not admitted for every current peer." :
                        product.StarterBelt ? "Starter entitlement cannot be bypassed." :
                        !product.Mod.Offers.Values.Any(o=>o.Product==product) ? "No approved offer provides a qualified initial state." :
                        productUnit && product.Kind!=WorldContentCatalog.ProductKind.ConsumableBox ? "Unsupported secondary native template." :
                        product.Kind==WorldContentCatalog.ProductKind.SingleItem && product.Capacity!=1 ? "Single item state is not qualified." : "";
                    rows.Add(new AdminSpawnCatalogEntry {
                        Key=registration.ModGuid+":"+product.Key+":"+kind,
                        Label=product.Key+(productUnit ? " (unit)" : ""), Category=product.Category,
                        Provider=registration.ModGuid, Version=registration.ModVersion,
                        Proof=IdentityCrypto.ToHex(content.Digest), Kind=AdminSpawnKind.Item, NativeId=id,
                        BlockedReason=reason, Health=1f, Amount=productUnit ? 1f : product.Capacity,
                    });
                }
            }
            rows.Add(new AdminSpawnCatalogEntry { Key="unsupported:scene", Label="Scenery, NPCs and static port objects",
                Category="scene", Provider="native scene", Version="", Proof="", NativeId=-1, Kind=AdminSpawnKind.Unsupported,
                BlockedReason="No canonical persistent creation lifecycle; inspection only." });
            return rows.OrderBy(r=>r.Key,StringComparer.Ordinal).ToArray();
        }
        private static string ShortText(string value,int max)
            => string.IsNullOrEmpty(value) ? "" : value.Length <= max ? value : value.Substring(0,max);
    }
}
