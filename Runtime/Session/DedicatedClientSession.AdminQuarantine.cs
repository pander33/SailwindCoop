using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private void ReceiveAdminQuarantineProjection(WorldAdminEnvelopeMsg msg,NetPeer peer)
        {
            if(!AdminQuarantineWire.ReadProjection(msg,out var p)||!ItemLedger.SetAdminProjection(p.Id,p.Revision,p.Hidden))return;
            if(!p.Hidden)return; // Only a scoped direct server baseline can materialize the restored body.
            if(ItemSync.Instance?.HasPendingQuarantineCustody((int)p.Id)==true)
            {
                // A local predicted pickup disagrees with the committed world. Never erase a belt item
                // or let the player keep playing with a private ghost; reload the authoritative world.
                EndLink("lab-item-rejoin","A LAB item changed while you were picking it up. Rejoin to reload the committed inventory.");
                return;
            }
            if(HasPublishedWorldSession)
                OnGameMessage?.Invoke(MsgType.DespawnObject,new DespawnObjectMsg{Kind=(byte)NetObjKind.Item,InstanceId=(int)p.Id},peer);
        }
    }
}
