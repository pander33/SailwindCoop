using System;
using System.Collections.Generic;
using SailwindCoop.Sync;

// The resolver in ItemSync.GalleyHand.cs is source-linked, not duplicated. Stand-ins represent
// native pointer/placement and the existing read-only consumption identity probe, not the decision.
internal class ShipItemSoup : ShipItem { }
namespace SailwindCoop.Net
{
    internal static class NativeSoupSlice { internal static bool IsPot(int prefab) => prefab == 156 || prefab == 157; }
}
namespace SailwindCoop.Sync
{
    internal static class SessionGateway
    {
        internal static uint Actor;
        internal static uint LocalNetId() => Actor;
    }
    public sealed partial class ItemSync
    {
        private sealed class ItemEntry
        {
            internal ShipItem Item; internal uint HolderNetId;
            internal int InstanceId, PrefabIndex, InventorySlot = -1;
        }
        private readonly Dictionary<int,ItemEntry> _byInstanceId = new Dictionary<int,ItemEntry>();
        private readonly Dictionary<ShipItem,ItemEntry> _byItem = new Dictionary<ShipItem,ItemEntry>();
        private readonly HashSet<int> _hostIds = new HashSet<int>();
        private bool IsHostSession;
        private ShipItem InHand;
        private bool LocalHand(ShipItem item) => item == InHand;
        private uint NativeId = 1750, NativeRevision = 4;
        private bool Ready = true, PendingBelt;
        private int Crate, Belt = -1, Port = -1;
        private bool IsBeltProjectionPending(int id) => PendingBelt;
        private int CrateIdOf(ItemEntry e) => Crate;
        private int PersonalInventorySlotOf(ShipItem item) => Belt;
        private int CargoPortOf(ShipItem item) => Port;
        private bool TryNativeConsumptionIdentity(ShipItem item, out uint id, out uint revision, out string why, bool publishLeaderHand = true)
        {
            if (publishLeaderHand) throw new Exception("Reading a scope must not send a hand snapshot or recurse through recipe capture");
            id = NativeId; revision = NativeRevision; why = null; return Ready && item == InHand;
        }
        internal static void TestGalleyHandScope(Action<string,Action> test, Action<bool,string> check)
        {
            const int item = 1750;
            ItemSync Create(int prefab, out ItemEntry e, out ClientItemLedger ledger)
            {
                var s = new ItemSync { IsHostSession = true, InHand = new ShipItemSoup() };
                e = new ItemEntry { Item = s.InHand, InstanceId = item, PrefabIndex = prefab };
                s._byItem.Add(e.Item,e); s._byInstanceId.Add(item,e); s._hostIds.Add(item);
                ledger = new ClientItemLedger(); ledger.TryAcceptSnapshot(item,4,0,0,false);
                return s;
            }
            // Scope queries return a second bool: handled/false means deny rather than falling back to deck/shore.
            void Expect(ItemSync s, ClientItemLedger ledger, bool handled, bool own, string why)
            {
                bool got = s.TryGalleyHandAuthority(item, ledger, out bool me);
                check(got == handled && me == own, why + ": expected " + handled + "/" + own + ", got " + got + "/" + me);
            }
            test("Galley hand scope: lone leader with implicit hand owns both native pot sizes", () =>
            {
                SessionGateway.Actor=2;
                foreach(int prefab in new[]{156,157})
                {
                    var s=Create(prefab,out var e,out var l); Expect(s,l,true,true,"leader's native hand, registry holder zero");
                    check(e.HolderNetId == 0, "scope resolution changed shared custody");
                    s.InHand=null; Expect(s,l,false,false,"released pot is again a support/shore item");
                }
            });
            test("Galley hand scope: two peers preserve the holder and cannot take each other's pot", () =>
            {
                var s=Create(157,out var e,out var l);
                SessionGateway.Actor=2; Expect(s,l,true,true,"leader still owns own pot with a guest");
                e.HolderNetId=3; Expect(s,l,true,false,"guest's explicit holder beats leader's stale local hand");
                s.IsHostSession=false; SessionGateway.Actor=3; Expect(s,l,true,true,"guest owns own explicit hand");
                l.MarkTombstone(item,4); Expect(s,l,true,false,"retired explicit holder");
                e.HolderNetId=0; Expect(s,l,false,false,"follower cannot claim an unacknowledged hand");
            });
            test("Galley hand scope: retired, remapped or unready leader hand never falls through to deck authority", () =>
            {
                SessionGateway.Actor=2;
                var s=Create(157,out var e,out var l);
                l.MarkTombstone(item,4); Expect(s,l,true,false,"retired item");
                l.TryAcceptSnapshot(item,6,0,0,false,explicitRestore:true); Expect(s,l,true,false,"stale revision of restored item");
                s.NativeRevision=6; s.NativeId=1751; Expect(s,l,true,false,"rebinding named another item");
                s.NativeId=item; s.Ready=false; Expect(s,l,true,false,"gate, claim, handover or native key not ready");
                s.Ready=true; s._byItem.Remove(e.Item); Expect(s,l,true,false,"ID map outlived native registry entry");
                s._byItem.Add(e.Item,e); s.PendingBelt=true; Expect(s,l,true,false,"pending belt projection");
                s.PendingBelt=false; s.Belt=1; Expect(s,l,true,false,"personal inventory");
                s.Belt=-1; s.Crate=72; Expect(s,l,true,false,"crate placement");
                s.Crate=0; s.Port=5; Expect(s,l,true,false,"shore cargo placement");
                s.Port=-1; e.InventorySlot=2; Expect(s,l,true,false,"registered belt slot");
                e.InventorySlot=-1; Expect(s,null,true,false,"retired session");
                var empty=new ClientItemLedger(); s._hostIds.Clear(); Expect(s,empty,true,false,"unknown ID in new world");
                empty.TryUpdateOwnership(item,Guid.NewGuid(),0); Expect(s,empty,true,false,"ownership metadata is not a live item revision");
                s._hostIds.Add(item); Expect(s,empty,true,true,"newly authored live hand before first server echo");
                SessionGateway.Actor=0; Expect(s,l,true,false,"unassigned client");
            });
        }
    }
}
