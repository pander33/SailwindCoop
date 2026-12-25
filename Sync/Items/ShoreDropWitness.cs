using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Bounded witnesses of actual native operations. A self stamp can select an original; it can
    // never supply values to the simulator. No game-object dependencies, timer callbacks or wire changes.
    internal sealed class ShoreDropWitness
    {
        private class Parts
        {
            internal ItemRequestMsg Withdrawal, Pickup;
            internal object Entry, Link;
            internal long Ticket;
            internal uint Actor, Bubble;
            internal float At;
        }
        private sealed class Pending : Parts
        {
            internal ItemRequestMsg Drop;
            internal uint Epoch, Revision;
            internal byte Stamped;
            internal bool InGap, Elected;
        }
        private readonly List<Pending> _drops = new List<Pending>(2);
        private readonly List<Parts> _starts = new List<Parts>(2);
        private const float MaxAge = 12f; // server waits ten seconds, plus the final network hop
        private static bool Shape(ItemRequestMsg m) => m != null && m.IsInteraction && m.RequestId != 0 &&
            m.InstanceId>0 && m.Sold && !m.Nailed && !m.Attached && m.CrateId==0 && m.CargoPort<0 &&
            m.InventorySlot==-1 && m.Frame==CoordFrame.World && (m.BoatIndex==0 || m.BoatIndex==ushort.MaxValue);
        private static uint Next(uint request) => request==uint.MaxValue ? 1u : request+1u;
        private static bool Exact(ItemRequestMsg a,ItemRequestMsg b) => a!=null && b!=null &&
            a.Action==b.Action && a.RequestId==b.RequestId && a.InstanceId==b.InstanceId && a.PrefabIndex==b.PrefabIndex &&
            a.Tick==b.Tick && a.KnownRevision==b.KnownRevision && a.Frame==b.Frame && a.BoatIndex==b.BoatIndex &&
            a.Pos.Equals(b.Pos) && a.Rot.Equals(b.Rot) && a.Vel.Equals(b.Vel);
        private static bool Same(Parts p,object entry,object link,long ticket,uint actor,uint bubble) =>
            ReferenceEquals(entry,p.Entry) && ReferenceEquals(link,p.Link) && ticket==p.Ticket && actor==p.Actor && bubble==p.Bubble;
        private static bool Fresh(Parts p,float now) => now>=p.At && now-p.At<MaxAge;

        internal void RememberPart(ItemRequestMsg m,object entry,object link,long ticket,uint actor,uint bubble,float now)
        {
            if (!Shape(m) || (m.Action!=ItemAction.Inventory && m.Action!=ItemAction.Pickup)) return;
            for (int i=_starts.Count-1;i>=0;--i)
            {
                var old=_starts[i];
                if (!Fresh(old,now)) { _starts.RemoveAt(i); continue; }
                if (old.Withdrawal.InstanceId!=m.InstanceId) continue;
                if (m.Action==ItemAction.Pickup && old.Pickup==null && Same(old,entry,link,ticket,actor,bubble) &&
                    old.Withdrawal.PrefabIndex==m.PrefabIndex && Next(old.Withdrawal.RequestId)==m.RequestId)
                { old.Pickup=m; return; }
                _starts.RemoveAt(i);
            }
            if (m.Action==ItemAction.Inventory && _starts.Count<4)
                _starts.Add(new Parts { Withdrawal=m,Entry=entry,Link=link,Ticket=ticket,Actor=actor,Bubble=bubble,At=now });
        }

        internal void Remember(ItemRequestMsg m, object nativeEntry, object connection, uint actor, uint bubble, uint epoch,
            bool noLeader, float now, long ticket=0, uint revision=0)
        {
            for (int i=_drops.Count-1;i>=0;--i)
                if (!Fresh(_drops[i],now) || _drops[i].Drop.InstanceId==m.InstanceId) _drops.RemoveAt(i);
            if (_drops.Count>=4 || !Shape(m) || m.Action!=ItemAction.Drop || nativeEntry==null ||
                connection==null || actor==0 || bubble==0 || epoch==0) return;
            var q=new Pending { Drop=m,Entry=nativeEntry,Link=connection,Ticket=ticket,Actor=actor,Bubble=bubble,
                Epoch=epoch,Revision=revision,InGap=noLeader,At=now };
            for (int i=_starts.Count-1;i>=0;--i)
            {
                var p=_starts[i];
                if (p.Withdrawal.InstanceId!=m.InstanceId) continue;
                _starts.RemoveAt(i);
                if (Fresh(p,now) && Same(p,nativeEntry,connection,ticket,actor,bubble) && p.Pickup!=null &&
                    p.Pickup.PrefabIndex==m.PrefabIndex && Next(p.Pickup.RequestId)==m.RequestId)
                { q.Withdrawal=p.Withdrawal; q.Pickup=p.Pickup; }
            }
            _drops.Add(q);
        }

        // All assignments are ReliableOrdered, including the first leaderless one when it crossed our Drop.
        internal void Assigned(uint bubble,uint epoch,uint leader)
        {
            for(int i=_drops.Count-1;i>=0;--i)
            {
                var q=_drops[i];
                if(q.Bubble==bubble && q.Epoch==epoch) continue;
                if(q.Bubble!=bubble || unchecked(q.Epoch+1u)!=epoch || q.Elected || (leader!=0 && (!q.InGap || leader!=q.Actor)))
                { _drops.RemoveAt(i); continue; }
                q.Epoch=epoch; q.InGap=leader==0; q.Elected=leader!=0;
            }
        }

        internal ItemRequestMsg Take(ItemRequestMsg ack,object entry,object link,uint actor,uint bubble,uint epoch,
            uint lastRequest,bool stillReleased,float now) =>
            TakeOriginals(ack,entry,link,0,actor,bubble,epoch,lastRequest,0,stillReleased,now,out _,out _);

        internal ItemRequestMsg TakeOriginals(ItemRequestMsg ack,object entry,object link,long ticket,uint actor,uint bubble,uint epoch,
            uint lastRequest,uint revision,bool stillReleased,float now,out ItemRequestMsg withdrawal,out ItemRequestMsg pickup)
        {
            withdrawal=pickup=null;
            if(ack==null || !ack.IsInteraction) return null;
            for(int i=_drops.Count-1;i>=0;--i)
            {
                var q=_drops[i];
                if(!Fresh(q,now)) { _drops.RemoveAt(i); continue; }
                if(!Same(q,entry,link,ticket,actor,bubble) || !q.Elected || q.Epoch!=epoch || !stillReleased ||
                    q.Revision!=revision || q.Drop.RequestId!=lastRequest || q.Drop.InstanceId!=ack.InstanceId) continue;
                if(ack.Action==ItemAction.Inventory || ack.Action==ItemAction.Pickup)
                {
                    if(q.Stamped==0 && Exact(q.Withdrawal,ack)) q.Stamped=1;
                    else if(q.Stamped==1 && Exact(q.Pickup,ack)) q.Stamped=2;
                    else _drops.RemoveAt(i);
                    return null; // No interim hand is shown while waiting for the whole native sequence.
                }
                if(ack.Action!=ItemAction.Drop || !Exact(q.Drop,ack) || q.Stamped==1) continue;
                _drops.RemoveAt(i);
                if(q.Stamped==2) { withdrawal=q.Withdrawal; pickup=q.Pickup; }
                return q.Drop;
            }
            return null;
        }
        internal void Clear() { _drops.Clear(); _starts.Clear(); }
    }
}
