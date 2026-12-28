using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminPlayerVesselMove(string root)
    {
        string world=Path.Combine(root,"admin-player-vessel-move");
        var cfg=new ServerConfig{WorldId=Guid.NewGuid().ToString("N"),Port=0,CrewMode="solo_teams"};
        Guid op=Guid.NewGuid(), ownerId=Guid.NewGuid(), passengerId=Guid.NewGuid(), hull=Guid.Empty;
        uint generation=0; Vector3 dest=Vector3.zero; ushort boat=0;
        var local=new Vector3(1,1,1);var local2=new Vector3(2,1,-1);
        var host=new WorldServerHost(world,new NullTransport(),cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true);
        try
        {
            var owner=host.Database.GetOrCreatePlayer(ownerId,"Move owner","");
            var passenger=host.Database.GetOrCreatePlayer(passengerId,"Move passenger","");
            var v=host.Database.AddStarterVessel(101,new Vector3(1500,0,1500));
            v.PrefabIndex=10; v.OwnerCrewId=owner.CrewId;v.OriginalOwnerPlayerId=ownerId;
            v.HullDamage=.4f;v.WaterLevel=.2f; hull=v.VesselId; boat=v.BoatIndex; generation=v.Generation;
            void Aboard(PlayerRecord p,Vector3 pos){p.SupportKind=SupportAnchorKind.Vessel;p.SupportVesselId=hull;p.SupportBoatIndex=boat;p.SupportPos=pos;p.SupportRot=Quaternion.identity;p.HasCompletedInitialSpawn=true;}
            Aboard(owner,local);Aboard(passenger,local2);
            var cargo=new ItemRecord{ItemId=8994,PrefabIndex=1,Placement=ItemPlacementKind.VesselDeck,VesselId=hull,
                OwnerPlayerId=passengerId,LocalPos=new Vector3(3,1,1)};
            host.Database.Items.Add(cargo.ItemId,cargo);
            int port=host.Ports.GetAllPorts().First(p=>host.Ports.HasSurveyedAnchorage(p.PortIndex)).PortIndex;
            var target=new AdminPlayerMoveTarget{PlayerId=ownerId,VesselId=hull,Generation=generation,Port=port};
            var round=AdminPlayerMoveWire.Decode(AdminPlayerMoveWire.Encode(target));
            Assert(round.PlayerId==ownerId&&round.VesselId==hull&&round.Generation==generation,"exact target wire");
            var p=host.PrepareAdminPlayerMove(target,op);
            Assert(p.Preview.Blocked.Length==0,"offline move preview: "+string.Join(",",p.Preview.Blocked));
            Assert(owner.SupportPos==local&&passenger.SupportPos==local2&&v.Generation==generation,"preview read only");
            passenger.SupportKind=SupportAnchorKind.Shore;passenger.SupportVesselId=Guid.Empty;passenger.SupportBoatIndex=0;
            Assert(!host.ApplyAdminPlayerMove(p).Applied&&v.Generation==generation,"changed passengers invalidate preview");
            Aboard(passenger,local2);
            p=host.PrepareAdminPlayerMove(target,op);
            Assert(host.ApplyAdminPlayerMove(p).Applied,"atomic move committed");
            dest=v.RealPos;
            Assert(v.Generation==generation+1&&v.HullDamage==.4f&&v.WaterLevel==.2f&&v.OriginalOwnerPlayerId==ownerId,"same identity and condition");
            Assert(owner.SupportVesselId==hull&&passenger.SupportVesselId==hull&&owner.SupportPos==local&&passenger.SupportPos==local2,"both passengers kept deck coordinates");
            Assert(cargo.VesselId==hull&&cargo.LocalPos==new Vector3(3,1,1)&&cargo.OwnerPlayerId==passengerId,"cargo unchanged");
            Assert(host.ApplyAdminPlayerMove(p).Applied&&v.Generation==generation+1,"lost ACK does not repeat");
        }
        finally{host.SimulateCrashDispose();}
        using var reopened=new WorldServerHost(world,new NullTransport(),cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true);
        var moved=reopened.Database.Vessels[hull];
        Assert(moved.RealPos==dest&&moved.Generation==generation+1&&reopened.Database.Players[ownerId].SupportVesselId==hull&&
            reopened.Database.Players[passengerId].SupportPos==local2&&reopened.Database.Items[8994].VesselId==hull&&
            EconomyEngine.FindAdminReceipt(reopened.Database,op.ToString("N"))!=null,"crash replay one complete relocation and receipt");
    }
}
