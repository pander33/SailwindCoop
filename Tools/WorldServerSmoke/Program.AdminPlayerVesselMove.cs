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
            Assert(p.Preview.Impact.Contains("Ship moored at pier.")&&
                string.Equals((string)p.Reply["resolvedPlacement"],"pier",StringComparison.Ordinal),
                "small hull move preview targets pier berth");
            Assert(host.ApplyAdminPlayerMove(p).Applied,"atomic move committed");
            dest=v.RealPos;
            Assert(v.Generation==generation+1&&v.HullDamage==.4f&&v.WaterLevel==.2f&&v.OriginalOwnerPlayerId==ownerId,"same identity and condition");
            Assert(v.NeedsInitialDockMooring&&!v.AnchorSet&&v.AnchorLength==0f&&
                VesselSpawnService.TryIdentifyPierBerth(v.RealPos,out var pierBerth)&&
                Math.Abs(Quaternion.Dot(v.Rot,pierBerth.BoatRot))>.999f,"small hull moored at pier with berth rotation");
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
        Assert(moved.RealPos==dest&&moved.Generation==generation+1&&moved.NeedsInitialDockMooring&&!moved.AnchorSet&&
            reopened.Database.Players[ownerId].SupportVesselId==hull&&
            reopened.Database.Players[passengerId].SupportPos==local2&&reopened.Database.Items[8994].VesselId==hull&&
            EconomyEngine.FindAdminReceipt(reopened.Database,op.ToString("N"))!=null,"crash replay one complete relocation and pier mooring state");
        // Large hull (Jong #70) falls back to anchorage while pier-only ports (Chronos #21) remain eligible for fitting hulls.
        var bigOwner=reopened.Database.GetOrCreatePlayer(Guid.NewGuid(),"Big owner","");
        bigOwner.HasCompletedInitialSpawn=true;bigOwner.SupportKind=SupportAnchorKind.Shore;bigOwner.SupportPos=new Vector3(1600,3,1600);
        var jong=reopened.Database.AddStarterVessel(103,new Vector3(1620,0,1600));jong.PrefabIndex=70;
        jong.OwnerCrewId=bigOwner.CrewId;jong.OriginalOwnerPlayerId=bigOwner.PlayerId;
        int anchoragePort=reopened.Ports.GetAllPorts().First(p=>reopened.Ports.HasSurveyedAnchorage(p.PortIndex)).PortIndex;
        var jongPlan=reopened.PrepareAdminPlayerMove(new AdminPlayerMoveTarget{PlayerId=bigOwner.PlayerId,VesselId=jong.VesselId,
            Generation=jong.Generation,Port=anchoragePort},Guid.NewGuid());
        Assert(jongPlan.Preview.Blocked.Length==0&&jongPlan.Preview.Impact.Contains("Ship anchored at destination.")&&
            string.Equals((string)jongPlan.Reply["resolvedPlacement"],"anchorage",StringComparison.Ordinal)&&
            reopened.ApplyAdminPlayerMove(jongPlan).Applied&&!jong.NeedsInitialDockMooring&&jong.AnchorSet,
            "Jong player+vessel move falls back to harbour anchorage");
        var chronosOwner=reopened.Database.GetOrCreatePlayer(Guid.NewGuid(),"Chronos owner","");
        chronosOwner.HasCompletedInitialSpawn=true;chronosOwner.SupportKind=SupportAnchorKind.Shore;chronosOwner.SupportPos=new Vector3(1700,3,1700);
        var chronosBoat=reopened.Database.AddStarterVessel(104,new Vector3(1720,0,1700));chronosBoat.PrefabIndex=40;
        chronosBoat.OwnerCrewId=chronosOwner.CrewId;chronosBoat.OriginalOwnerPlayerId=chronosOwner.PlayerId;
        var chronosPlan=reopened.PrepareAdminPlayerMove(new AdminPlayerMoveTarget{PlayerId=chronosOwner.PlayerId,VesselId=chronosBoat.VesselId,
            Generation=chronosBoat.Generation,Port=21},Guid.NewGuid());
        Assert(chronosPlan.Preview.Blocked.Length==0&&string.Equals((string)chronosPlan.Reply["resolvedPlacement"],"pier",StringComparison.Ordinal)&&
            reopened.ApplyAdminPlayerMove(chronosPlan).Applied&&chronosBoat.NeedsInitialDockMooring&&!chronosBoat.AnchorSet,
            "pier-only port (Chronos) is allowed for fitting hulls in player+vessel move");

        // NearPlayerId for a large Jong near pier-only Chronos (#21) must skip Chronos and pick nearest anchorage port.
        var nearChronos=reopened.Database.GetOrCreatePlayer(Guid.NewGuid(),"Near Chronos","");
        nearChronos.HasCompletedInitialSpawn=true;nearChronos.SupportKind=SupportAnchorKind.Shore;
        Assert(reopened.Ports.TryGetPort(21,out var chronosEntry),"Chronos entry exists");
        nearChronos.SupportPos=new Vector3(chronosEntry.X,2f,chronosEntry.Z);
        var jongNearChronos=reopened.PrepareAdminPlayerMove(new AdminPlayerMoveTarget{PlayerId=bigOwner.PlayerId,VesselId=jong.VesselId,
            Generation=jong.Generation,Port=-1,NearPlayerId=nearChronos.PlayerId},Guid.NewGuid());
        Assert(jongNearChronos.Preview.Blocked.Length==0&&jongNearChronos.Facts.Port!=21&&
            reopened.Ports.HasAnySurveyedAnchorage(jongNearChronos.Facts.Port)&&jongNearChronos.Facts.UsedPierBerth==false,
            "NearPlayerId for Jong near pier-only Chronos must pick nearest anchorage port");

        var nearTarget=new AdminPlayerMoveTarget{PlayerId=ownerId,VesselId=moved.VesselId,
            Generation=moved.Generation,Port=-1,NearPlayerId=nearChronos.PlayerId};
        var nearPlan=reopened.PrepareAdminPlayerMove(nearTarget,Guid.NewGuid());
        Assert(nearPlan.Preview.Blocked.Length==0&&nearPlan.Facts.Port==21&&nearPlan.Facts.UsedPierBerth==true,
            "NearPlayerId picks a free pier at Chronos for a small ship");
        foreach(var berth in reopened.Ports.GetAllBerthsForPort(21).Skip(1))
            reopened.Database.AddStarterVessel(40,berth.Pos);
        var nextPlan=reopened.PrepareAdminPlayerMove(nearTarget,Guid.NewGuid());
        Assert(nextPlan.Preview.Blocked.Length==0&&nextPlan.Facts.Port!=21,
            "NearPlayerId skips a full pier-only harbour");
        // All 25 rows and the fixed survey fallback lie within one parked Jong's clearance.
        var origin=new Vector3(chronosEntry.X+250f,0,chronosEntry.Z);
        reopened.Ports.RegisterCustomAnchorage(21,new VesselSpawnService.AnchorageSpec(
            origin,Vector3.right,Vector3.forward,-.6f,Quaternion.identity,1,28,1.2f));
        var blocker=reopened.Database.AddStarterVessel(105,origin+Vector3.right*18f);
        blocker.PrefabIndex=70;
        var fullPort=reopened.PrepareAdminPlayerMove(new AdminPlayerMoveTarget{PlayerId=ownerId,VesselId=moved.VesselId,
            Generation=moved.Generation,Port=21},Guid.NewGuid());
        Assert(fullPort.Preview.Blocked.Length!=0,"explicit full harbour must not silently change the destination");
        var alternate=reopened.PrepareAdminPlayerMove(nearTarget,Guid.NewGuid());
        Assert(alternate.Preview.Blocked.Length==0&&alternate.Facts.Port!=21,
            "NearPlayerId skips a full anchorage as well as a full pier");

        // Legacy APVM1 WAL records without the optional trailing pier byte remain readable alongside tagged records.
        byte[] EncodeFacts(bool? pierFlag)
        {
            var sample=new AdminPlayerVesselMoveFacts{Operation=Guid.NewGuid(),Fingerprint=Convert.ToBase64String(new byte[32]),
                Selected=bigOwner.PlayerId,Vessel=jong.VesselId,Generation=jong.Generation,Boat=jong.BoatIndex,Port=21,
                Scene="Aestrin",Berth=chronosBoat.RealPos,Shore=new Vector3(chronosEntry.X,2f,chronosEntry.Z),
                Rotation=Quaternion.identity,Riders=Array.Empty<Guid>(),UsedPierBerth=pierFlag};
            using var ms=new MemoryStream();
            using(var bw=new BinaryWriter(ms,System.Text.Encoding.UTF8,true))sample.Write(bw);
            return ms.ToArray();
        }
        using(var brLegacy=new BinaryReader(new MemoryStream(EncodeFacts(null))))
            Assert(AdminPlayerVesselMoveFacts.Read(brLegacy).UsedPierBerth==null,"legacy APVM1 facts decode with null UsedPierBerth");
        using(var brTagged=new BinaryReader(new MemoryStream(EncodeFacts(true))))
            Assert(AdminPlayerVesselMoveFacts.Read(brTagged).UsedPierBerth==true,"tagged APVM1 facts preserve UsedPierBerth=true");
        byte[] corruptTrailing=EncodeFacts(true);
        corruptTrailing[corruptTrailing.Length-1]=2;
        bool rejectedCorruptTrailing=false;
        try{using var brBad=new BinaryReader(new MemoryStream(corruptTrailing));AdminPlayerVesselMoveFacts.Read(brBad);}
        catch(InvalidDataException){rejectedCorruptTrailing=true;}
        Assert(rejectedCorruptTrailing,"APVM1 facts must reject non-boolean trailing byte (>1)");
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
