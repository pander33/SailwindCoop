using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal static class AdminSpawnCatalog
    {
        // Measured from the locally installed Sailwind 1.0.7 Steam build 27660374
        // (Assembly-CSharp SHA-256 SailwindBuildProfile.Assembly107).
        // Existing Tools/export-vanilla-cargo-catalog.py Assets + item_value_offset/str_end,
        // UnityPy 1.25.4: level24 PrefabsDirectory pointer at 36+12*slot; one ShipItem*
        // and one SaveablePrefab on its GameObject; SaveablePrefab ID at byte 32;
        // Health/Amount float pair at str_end(payload,item_value_offset(payload)+4)+84.
        // 89 normalized slot|save-id|component|health|amount facts, LF-delimited, in
        // Tools/Fixtures/admin-native-spawn-defaults-27660374.txt. Native semantic survey
        // Tools/survey-native-core-assets.py --data <installed Sailwind_Data> verified
        // 33 domain/file records SHA256 44e7f68e52bd22300ed101de4f7b2949470a2d1b9118fc94a3435a04e8434053.
        // This supplements, never replaces, the live native contract gate. Slot 59
        // aliases saved prefab 56 and is intentionally not an exact spawn factory.
        internal const string NativeDefaultsPin107="bc92ec3dff30494dbcd516ee8341c63f531fb94b6c3ddbb778a9aa01cfd7c2ec";

        // The native gameplay contracts cover these exact template directory
        // slots (Runtime/NativeGameplayAssets.v1.txt); the transfer-only 1.0.3
        // table and the economic labels are not used to authorize creation.
        internal static AdminSpawnCatalogEntry[] Build(ItemCatalogService labels, WorldDatabase db,
            WorldContentCatalog content, bool nativeCaulk, bool nativeCharts, Func<uint,bool> admitted = null, bool nativeMeals = false, ModRegistrationRecord flarePin = null, bool flaresLive = false, bool flaresInstalled = false, bool kemyInstalled = false,
            IReadOnlyDictionary<int, ItemTemplate> vanilla = null,
            IReadOnlyList<KeyValuePair<ItemTemplate, string>> reported = null)
        {
            var rows = new List<AdminSpawnCatalogEntry>();
            bool vanillaSource = string.IsNullOrEmpty(labels.OverrideDigestHex);
            void Native(string key,string label,int prefab,string category,string proof,bool qualified,float health,float amount,string protectedReason=null)
            {
                rows.Add(new AdminSpawnCatalogEntry {
                    Key=key, Label=label, Category=category, NativeId=prefab, Kind=AdminSpawnKind.Item, Provider="vanilla",
                    Version="native-contract-v1", Proof=proof+":defaults27660374:"+NativeDefaultsPin107, Health=health, Amount=amount,
                    BlockedReason=protectedReason??(!vanillaSource ? "Catalog override requires a qualified spawn adapter." :
                        !qualified ? "Native template contract is not active for this world and peers." :
                        content != null && content.Prefabs.ContainsKey(prefab) ? "Native slot has a different pinned provider." : "")
                });
            }
            Native("vanilla:oakum","Oakum (200 units)",NativeCaulkCatalog.OakumPrefab,"repair",NativeCaulkCatalog.ContractDigest,nativeCaulk,0f,200f);
            for (int id=115;id<=119;id++)
                Native("vanilla:chart-"+id, "Native chart "+id,id,"navigation","native-domain:charts",nativeCharts,0f,0f);
            // Current native meals contracts independently bind all of these slots.
            // Use one explicit fresh raw serving, or an empty bottle; no arbitrary liquid/cooking values.
            for(int id=0;id<=384;id++)
            {
                if(NativeConsumptionRules.TryFood(id,out _))
                    Native("vanilla:raw-food-"+id,"Raw native food "+id,id,"food","native-domain:meals",nativeMeals,3f,0f);
                else if(NativeConsumptionRules.IsBottle(id))
                    Native("vanilla:empty-bottle-"+id,"Empty native bottle "+id,id,"drink","native-domain:meals",nativeMeals,0f,0f,
                        id==59?"Directory slot 59 aliases saved prefab 56; this identity is read-only.":null);
            }
            if (vanilla != null) AddVanillaItems(rows, vanilla, content, vanillaSource, nativeMeals);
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
                        !product.StarterBelt && !product.Mod.Offers.Values.Any(o=>o.Product==product) ? "No approved offer provides a qualified initial state." :
                        productUnit && product.Kind!=WorldContentCatalog.ProductKind.ConsumableBox ? "Unsupported secondary native template." :
                        product.Kind==WorldContentCatalog.ProductKind.SingleItem && product.Capacity!=1 ? "Single item state is not qualified." : "";
                    rows.Add(new AdminSpawnCatalogEntry {
                        Key=registration.ModGuid+":"+product.Key+":"+kind,
                        Label=product.Key+(productUnit ? " (unit)" : ""), Category=ShortText(product.Category,64),
                        Provider=registration.ModGuid, Version=registration.ModVersion,
                        Proof=IdentityCrypto.ToHex(content.Digest), Kind=AdminSpawnKind.Item, NativeId=id,
                        BlockedReason=reason, Health=1f, Amount=productUnit ? 1f : product.Capacity,
                    });
                }
            }
            if(flarePin!=null||flaresInstalled)
            {
                bool exact=ModConsumable.IsCompatible(flarePin)&&flaresLive;
                for(int id=ModConsumable.FirstBox;id<ModConsumable.FirstUnit+4;id++)
                {
                    bool box=id<ModConsumable.FirstUnit;
                    int variant=id-(box?ModConsumable.FirstBox:ModConsumable.FirstUnit);
                    rows.Add(new AdminSpawnCatalogEntry{
                        Key=ModConsumable.ModGuid+":"+(box?"box-":"unit-")+variant,
                        Label="Signal Flares "+(box?"box ":"unit ")+(variant+1),Category="consumable",
                        Provider=ModConsumable.ModGuid,Version=flarePin?.ModVersion??"",
                        Proof="flare-stock-schema-2:5ff05ff7", NativeId=id, Kind=AdminSpawnKind.Item,
                        Health=1f,Amount=box?ModConsumable.Capacity:1f,
                        BlockedReason=exact?"":"Pinned Signal Flares and matching live templates required on every peer."
                    });
                }
            }
            if(kemyInstalled)
                for(int id=KemyNavigationWire.FirstPrefab;id<=KemyNavigationWire.LastPrefab;id++)
                    rows.Add(new AdminSpawnCatalogEntry{
                        Key=KemyNavigationWire.Guid+":native-"+id,Label="Kemy navigation tool "+id,Category="navigation",
                        Provider=KemyNavigationWire.Guid,Version=KemyNavigationWire.Version,Proof=KemyNavigationWire.BundleSha256,
                        NativeId=id,Kind=AdminSpawnKind.Unsupported,
                        BlockedReason="Exact native map is not an initial-state factory; adapter not yet qualified."
                    });
            if (reported != null) AddReportedItems(rows, reported, content, vanillaSource);
            rows.Add(new AdminSpawnCatalogEntry { Key="unsupported:scene", Label="Scenery, NPCs and static port objects",
                Category="scene", Provider="native scene", Version="", Proof="", NativeId=-1, Kind=AdminSpawnKind.Unsupported,
                BlockedReason="No canonical persistent creation lifecycle; inspection only." });
            return rows.OrderBy(r=>r.Key,StringComparer.Ordinal).ToArray();
        }
        // Everything the unmodified game has. The rows above keep their keys and conditions and only get real names.
        // Provider "game" keeps these rows apart: the object editor expects at most one "vanilla" row for a prefab.
        private static void AddVanillaItems(List<AdminSpawnCatalogEntry> rows, IReadOnlyDictionary<int, ItemTemplate> vanilla,
            WorldContentCatalog content, bool vanillaSource, bool nativeMeals)
        {
            string proof = "vanilla107:" + VanillaItemCatalog.AssemblyHash.Substring(0, 16);
            var named = new HashSet<int>();
            foreach (var row in rows)
            {
                if (!vanilla.TryGetValue(row.NativeId, out var item)) continue;
                named.Add(row.NativeId);
                string name = ShortText(item.Name, 120);
                row.Label = NativeConsumptionRules.IsBottle(row.NativeId) ? "Empty native bottle (" + name + ")" : name;
                row.Category = item.Category;
                row.Footprint = item.Footprint;
            }
            foreach (var item in vanilla.Values.OrderBy(i => i.Prefab))
            {
                bool bottle = NativeConsumptionRules.IsBottle(item.Prefab);
                if (named.Contains(item.Prefab) && !(bottle && item.Health > 0f)) continue;
                rows.Add(new AdminSpawnCatalogEntry
                {
                    Key = (bottle ? "vanilla:full-bottle-" : "vanilla:item-") + item.Prefab, Label = ShortText(item.Name, 120),
                    Category = item.Category, NativeId = item.Prefab, Kind = AdminSpawnKind.Item, Provider = "game",
                    Version = "1.0.7", Proof = proof, Health = item.Health, Amount = item.Amount, Footprint = item.Footprint,
                    BlockedReason = !vanillaSource ? "Catalog override requires a qualified spawn adapter." :
                        content != null && content.Prefabs.ContainsKey(item.Prefab) ? "Native slot has a different pinned provider." :
                        item.SavedId != item.Prefab ? "The game saves this prefab as prefab " + item.SavedId + "." :
                        item.HasExtras ? "Start state is not known." :
                        bottle && !nativeMeals ? "Native template contract is not active for this world and peers." : ""
                });
            }
        }
        // Items the connected clients have and the unmodified game does not, or has with other values.
        private static void AddReportedItems(List<AdminSpawnCatalogEntry> rows,
            IReadOnlyList<KeyValuePair<ItemTemplate, string>> reported, WorldContentCatalog content, bool vanillaSource)
        {
            foreach (var pair in reported)
            {
                ItemTemplate item = pair.Key;
                // The server's own catalogs and native rules know these slots better than a client's prefab.
                if (content != null && content.Prefabs.ContainsKey(item.Prefab) || ModConsumable.IsPrefab(item.Prefab) ||
                    rows.Any(r => r.NativeId == item.Prefab && r.Provider == "vanilla")) continue;
                var row = rows.FirstOrDefault(r => r.NativeId == item.Prefab && (r.Provider == "game" || r.Provider == KemyNavigationWire.Guid));
                if (row != null && row.Provider == "game" && !vanillaSource) continue;
                if (row == null)
                {
                    rows.RemoveAll(r => r.NativeId == item.Prefab && r.Kind == AdminSpawnKind.Unsupported);
                    row = new AdminSpawnCatalogEntry
                    { Key = "mod:item-" + item.Prefab, Category = "mod", Provider = "reported", Version = "", NativeId = item.Prefab };
                    rows.Add(row);
                }
                string name = ShortText(item.Name, 120);
                row.Label = name.Length > 0 ? name : "Item " + item.Prefab;
                row.Kind = AdminSpawnKind.Item;
                row.Health = item.Health;
                row.Amount = item.Amount;
                row.Footprint = item.Footprint;
                row.BlockedReason = pair.Value;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    row.Proof = "reported:" + IdentityCrypto.ToHex(sha.ComputeHash(ItemTemplateWire.RowBytes(item))).Substring(0, 32);
            }
        }
        private static string ShortText(string value,int max)
        {
            if(string.IsNullOrEmpty(value))return "";
            var result=new StringBuilder();int bytes=0;
            foreach(char c in value)
            {
                if(char.IsControl(c)||char.IsSurrogate(c)||c=='<'||c=='>')continue;
                int next=c<=127?1:c<=2047?2:3;
                if(bytes+next>max)break;
                result.Append(c);bytes+=next;
            }
            return result.ToString();
        }
    }
}
