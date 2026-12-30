using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

namespace SailwindCoop.WorldServer
{
    internal static class RadKnifeWoodCut
    {
        internal const DurableWorldFeatures Features = DurableWorldFeatures.RadKnifeWoodV1 | DurableWorldFeatures.ModWorldOperationsV1;
        internal const string PortableRefusal = "Portable JSON cannot preserve the container-cut operation. Use a full World Pack.";

        // The only request is "cut this container". Created rows name identical source-relative
        // placeholders for ABI compatibility. Neither the actor nor transported positions may
        // pick where the wood goes, what it contains, or who owns it.
        internal static bool Shape(Wire.Request q, ItemRecord source)
        {
            if (q == null || source == null || q.Consumed.Length != 1 || q.Consumed[0].Id != source.ItemId ||
                q.Updated.Length != 0 || q.States.Length != 0 || q.ChargeAmount != 0 || q.ChargeRegion != -1) return false;
            int n = RadKnifeWood.Count(source.PrefabIndex);
            return n > 0 && q.Created.Length == n && q.Created.All(s=>s.PrefabIndex == RadKnifeWood.Wood &&
                !s.BoatIndex.HasValue && s.Amount == 0f) &&
                Finite(source.LocalPos) && UnitRotation(source.LocalRot) &&
                !float.IsNaN(source.Health) && !float.IsInfinity(source.Health) && source.Health >= 0f &&
                !float.IsNaN(source.Amount) && !float.IsInfinity(source.Amount) && source.Amount >= 0f &&
                (RadKnifeWood.Bottle(source.PrefabIndex) ? source.Health == 0f : source.Amount == 0f);
        }

        private static bool Finite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);
        private static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);
        private static bool UnitRotation(Quaternion q)
        {
            float magnitude = q.x*q.x + q.y*q.y + q.z*q.z + q.w*q.w;
            return Finite(magnitude) && magnitude >= .95f && magnitude <= 1.05f;
        }

        internal static bool Permitted(WorldDatabase db, Guid actor, Wire.Request request, Func<ItemRecord,bool> witness)
        {
            if (request.Consumed.Length != 1 || !db.Items.TryGetValue(request.Consumed[0].Id,out var row) || !Shape(request,row) ||
                !db.Players.TryGetValue(actor,out var p) || !ItemAccessPolicyEngine.CanUse(p,row) || !row.IsSold ||
                row.UnpaidPurchase || row.Nailed || row.ParentItemId!=0 || row.HolderPlayerId!=Guid.Empty || row.MissionIndex>=0 ||
                (row.Placement!=ItemPlacementKind.WorldShore && row.Placement!=ItemPlacementKind.VesselDeck) ||
                ((row.Placement==ItemPlacementKind.WorldShore) != (row.VesselId==Guid.Empty)) || witness?.Invoke(row)!=true) return false;
            return db.Items.Values.Any(i=>i.HolderPlayerId==actor && i.Placement==ItemPlacementKind.PlayerHand &&
                i.IsSold && !i.UnpaidPurchase && i.MissionIndex<0 && RadKnifeWood.Knife(i.PrefabIndex) && ItemAccessPolicyEngine.CanUse(p,i));
        }

        // SourceAfter is the captured authoritative tombstone; it still has the original
        // transform, inventory access policy and (for this op only) the last confirmed frame.
        internal static void Apply(ItemRecord wood, ItemRecord source, Guid vessel, int count, int index)
        {
            var r=WorldPortCatalog.NormalizeOrIdentity(source.LocalRot);
            wood.Health=wood.Amount=0f; wood.IsSold=true;
            wood.LocalPos=source.LocalPos + (r * Vector3.right) * (-.01f * count + .02f * index);
            wood.LocalRot=WorldPortCatalog.NormalizeOrIdentity(r * new Quaternion(0f,.70710677f,0f,.70710677f));
            wood.LastConfirmedPos=wood.LocalPos; wood.LastConfirmedRot=wood.LocalRot;
            wood.LastConfirmedVesselId=vessel; wood.LastConfirmedSceneKey=wood.SceneKey="";
            wood.AccessMode=source.AccessMode; wood.OwnerCrewId=source.OwnerCrewId; wood.OwnerPlayerId=source.OwnerPlayerId;
        }
    }
}
