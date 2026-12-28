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
        string old=Environment.GetEnvironmentVariable("SAILWIND_APVM_BASELINE_DLL");
        if(!string.IsNullOrEmpty(old))
        {
            var before=M4FileSnapshot(world);
            Assert(RunOldServer(old,out var output,"--inspect-world-json",world,"--no-pause")!=0&&
                ChangedFiles(world,before).Length==0,"older reader refuses promoted APVM1 world without writing: "+output);
            Console.WriteLine("Old reader APVM1 refusal verified.");
        }
        using var reopened=new WorldServerHost(world,new NullTransport(),cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true);
        var moved=reopened.Database.Vessels[hull];
        Assert(moved.RealPos==dest&&moved.Generation==generation+1&&reopened.Database.Players[ownerId].SupportVesselId==hull&&
            reopened.Database.Players[passengerId].SupportPos==local2&&reopened.Database.Items[8994].VesselId==hull&&
            EconomyEngine.FindAdminReceipt(reopened.Database,op.ToString("N"))!=null,"crash replay one complete relocation and receipt");
        var away=reopened.Database.GetOrCreatePlayer(Guid.NewGuid(),"Away owner","");
        away.HasCompletedInitialSpawn=true;away.SupportKind=SupportAnchorKind.Shore;away.SupportPos=new Vector3(1500,3,1500);
        var other=reopened.Database.AddStarterVessel(102,new Vector3(1530,0,1500));other.PrefabIndex=10;
        other.OwnerCrewId=away.CrewId;other.OriginalOwnerPlayerId=away.PlayerId;
        int otherPort=reopened.Ports.GetAllPorts().First(p=>reopened.Ports.HasSurveyedAnchorage(p.PortIndex)).PortIndex;
        var awayOp=Guid.NewGuid();
        var awayPlan=reopened.PrepareAdminPlayerMove(new AdminPlayerMoveTarget{PlayerId=away.PlayerId,VesselId=other.VesselId,
            Generation=other.Generation,Port=otherPort},awayOp);
        Assert(awayPlan.Preview.Blocked.Length==0&&!awayPlan.Facts.Riders.Contains(away.PlayerId)&&
            reopened.ApplyAdminPlayerMove(awayPlan).Applied,"explicit owned away-ship and player shore relocate atomically");
        Assert(away.SupportKind==SupportAnchorKind.Shore&&away.SupportVesselId==Guid.Empty&&away.SupportPos==awayPlan.Facts.Shore&&
            other.RealPos==awayPlan.Facts.Berth&&moved.RealPos==dest&&moved.Generation==generation+1,"explicit selected ship only; no inferred vessel");
        var state=new System.Collections.Generic.Dictionary<string,object>{["mode"]="operation",["entity"]="player",
            ["action"]="move.with.vessel",["operationId"]=awayOp.ToString("N"),["fingerprint"]=awayPlan.Facts.Fingerprint,
            ["world"]=reopened.Database.WorldId,["worldEpoch"]=reopened.Database.WorldEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)};
        Assert(SimpleJson.GetBool(reopened.RunPanelRpc(state),"applied",false),"exact web status retained technical receipt");
        state["fingerprint"]=Convert.ToBase64String(new byte[32]);
        Assert(reopened.RunPanelRpc(state).ContainsKey("error"),"wrong web fingerprint cannot match receipt");
    }

    private static void TestAdminPlayerVesselMoveCrash(string root)
    {
        string world=Path.Combine(root,"admin-player-vessel-move-crash");
        var cfg=new ServerConfig{WorldId=Guid.NewGuid().ToString("N"),Port=0,CrewMode="solo_teams"};
        Guid id=Guid.NewGuid(),op=Guid.NewGuid(),hull=Guid.Empty;uint generation=0;Vector3 berth=default;
        var local=new Vector3(1,1,1);
        var host=new WorldServerHost(world,new NullTransport(),cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true);
        try
        {
            var player=host.Database.GetOrCreatePlayer(id,"Crash owner","");
            var vessel=host.Database.AddStarterVessel(101,new Vector3(1500,0,1500));vessel.PrefabIndex=10;
            vessel.OwnerCrewId=player.CrewId;vessel.OriginalOwnerPlayerId=id;hull=vessel.VesselId;generation=vessel.Generation;
            player.HasCompletedInitialSpawn=true;player.SupportKind=SupportAnchorKind.Vessel;player.SupportVesselId=hull;
            player.SupportBoatIndex=vessel.BoatIndex;player.SupportPos=local;player.SupportRot=Quaternion.identity;
            int port=host.Ports.GetAllPorts().First(p=>host.Ports.HasSurveyedAnchorage(p.PortIndex)).PortIndex;
            var plan=host.PrepareAdminPlayerMove(new AdminPlayerMoveTarget{PlayerId=id,VesselId=hull,Generation=generation,Port=port},op);
            Assert(plan.Preview.Blocked.Length==0,"crash fixture preview");berth=plan.Facts.Berth;
            host.Wal.AfterFrameFlushForTest=()=>throw new IOException("injected crash after exact WAL flush");
            bool failed=false;try{host.ApplyAdminPlayerMove(plan);}catch{failed=true;}
            Assert(failed&&host.RequiresStorageRecovery&&vessel.Generation==generation&&
                EconomyEngine.FindAdminReceipt(host.Database,op.ToString("N"))==null,"no partial world before reducer on uncertain flush");
        }
        finally{host.SimulateCrashDispose();}
        using var recovered=new WorldServerHost(world,new NullTransport(),cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true);
        Assert(recovered.Database.Vessels[hull].Generation==generation+1&&recovered.Database.Vessels[hull].RealPos==berth&&
            recovered.Database.Players[id].SupportVesselId==hull&&recovered.Database.Players[id].SupportPos==local&&
            EconomyEngine.FindAdminReceipt(recovered.Database,op.ToString("N"))!=null,"one complete atomic move replayed after flush-before-reducer");
    }
}
