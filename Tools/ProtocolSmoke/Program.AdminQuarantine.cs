using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static void TestAdminQuarantineProjection(List<string> failures)
        {
            var l=new ClientItemLedger();const uint id=77;
            l.TryAcceptSnapshot(id,1,0,0,false);
            if(!l.SetAdminProjection(id,2,true)||!l.IsTombstoned(id)||l.IsLive(id)||
               l.TryAcceptSnapshot(id,1,0,0,true,true)||l.TryAcceptSnapshot(id,99,0,0,true,true)||
               l.ClearTombstoneOnRestore(id,10)||l.TryUpdateOwnership(id,Guid.Empty,0))
                failures.Add("AQH: hidden item was resurrected by an old or generic explicit restore.");
            l.BeginBootstrap();
            if(!l.IsTombstoned(id)||!l.BlocksAdminProjection(id,2)||l.SetAdminProjection(id,2,false))
                failures.Add("AQH: same-link refresh or equal floor removed hidden identity.");
            if(!l.SetAdminProjection(id,3,false)||l.TryAcceptSnapshot(id,0,0,0,true,true)||
                l.SetAdminProjection(id,2,true)||!l.TryAcceptSnapshot(id,3,0,0,true,true)||!l.IsLive(id))
                failures.Add("AQH: fresh authorized baseline failed after release or retired generations escaped.");
            l.Clear();
            if(l.BlocksAdminProjection(id,1)||!l.TryAcceptSnapshot(id,1,0,0,true,true))failures.Add("AQH: stale floor crossed a fresh link.");
            byte[] Bytes(HelloExtAckMsg m){var w=new NetDataWriter();m.Serialize(w);return w.CopyData();}
            var ack=new HelloExtAckMsg{Mode=0,AdminWorkbenchV1=true,StampedBoatState=true};var common=Bytes(ack);
            ack.AdminQuarantineV1=true;var combined=Bytes(ack);
            var decoded=new HelloExtAckMsg();decoded.Deserialize(new NetDataReader(combined));
            if(!decoded.AdminWorkbenchV1||!decoded.AdminQuarantineV1||!decoded.StampedBoatState||
                common.Length!=combined.Length||!common.Take(common.Length-2).SequenceEqual(combined.Take(combined.Length-2))||
                BitConverter.ToUInt16(common,common.Length-2)!=27||BitConverter.ToUInt16(combined,combined.Length-2)!=28)
                failures.Add("AQH: LAB capability was added instead of substituted, or stamped boats were lost.");
        }
    }
}
