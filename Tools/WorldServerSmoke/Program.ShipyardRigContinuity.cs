using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void SEAdmission()
    {
        const string guid = "com.nandbrew.shipyardexpansion";
        var cfg = new ServerConfig { PinFirstClientMods = false };
        var db = new WorldDatabase();
        var ship = db.AddStarterVessel(101, new Vector3(1, 0, 1));
        ship.HasCustomRig = true;
        var mods = new ServerModCompatCoordinator(db, cfg);
        bool May(params ModCapabilityEntry[] caps) => mods.EvaluateCapabilities(
            new HelloExtMsg { Capabilities = caps }, cfg, out _, out _, out _, commitPins:false);
        Assert(May(), "Native refits without SE data must remain playable without the mod");
        ship.IsStored = true;
        ship.ModRig = "|0.13.1";
        Assert(!May(), "Stored SE hull must retain its dependency after removing explicit requirements or first-client pins");
        var cap = new ModCapabilityEntry { Guid = guid, Version = "0.13.1" };
        Assert(!May(cap), "Installed plugin without active SE adapter cannot apply the stored rig");
        cap.FeatureFlags = (ulong)ModFeatures.ShipyardExpansion;
        Assert(May(cap), "The matching live adapter can still enter the world");
        cfg.PinFirstClientMods = true;
        Assert(mods.EvaluateCapabilities(new HelloExtMsg { Capabilities = new[] { cap } }, cfg, out _, out _, out var pins)
            && pins.Any(p => p.Guid == guid), "fixture acquired an actual first-client pin");
        cfg.PinFirstClientMods = false;
        Assert(mods.ReleasePinnedMod(guid) == ServerModCompatCoordinator.ModReleaseResult.Released && !May() && May(cap),
            "releasing policy pins must not erase the actual stored data dependency");
        Assert(mods.BuildWorldStatuses(new[] { cap }, null, null, cfg).Any(r => r.Key == guid && r.Value == ModWorldStatus.Required),
            "effective mod requirements must match actual admission");
    }

    private static void SERefitStorage(string root)
    {
        var cfg = new ServerConfig { WorldId = "se-refit-store", Port=0, CheckpointIntervalSeconds=3600 };
        string dir=Path.Combine(root, cfg.WorldId);
        ushort idx; uint gen;
        var host = new WorldServerHost(dir, new CapturingTransport(),cfg);
        try
        {
            var v=host.Database.AddStarterVessel(101,new Vector3(1,0,1));
            idx=v.BoatIndex; gen=v.Generation;
            v.HasCustomRig=true; v.ModRig="0|0.13.1";
            v.PartLayout=new[]{3}; v.Sails=new[]{new NetSailConfiguration{Prefab=1,Mast=2,Health=37}};
            host.ExecuteAdminCommand("save");
            var r=new RefitStateMsg{BoatIndex=idx,Parts=new[]{3},Repair=true,
                Sails=VesselRecord.CloneSails(v.Sails),Outcome=RefitOutcome.Applied};
            r.Sails[0].Health=100;
            Assert(!host.Economy.ApplyVesselRefit(Guid.Empty,r,1), "missing capture must not clear known SE rig");
            r.ModRig=new string('x',RefitBody.MaxModRigChars+1);
            Assert(!host.Economy.ApplyVesselRefit(Guid.Empty,r,2), "oversized capture must never become empty");
            Assert(v.Generation==gen && v.ModRig=="0|0.13.1" && v.Sails[0].Health==37,"rejected snapshots must not touch the vessel");
            r.ModRig=v.ModRig;
            Assert(host.Economy.ApplyVesselRefit(Guid.Empty,r,3) && v.Sails[0].Health==37,
                "unchanged SE sail repair reporting the native hard-coded 100 must retain recorded sail health");
        }
        finally { host.SimulateCrashDispose(); }
        using var reopen = new WorldServerHost(dir,new CapturingTransport(),cfg);
        Assert(reopen.Database.TryGetVesselByBoatIndex(idx,out var saved) && saved.Generation==gen+1 &&
            saved.ModRig=="0|0.13.1" && saved.Sails[0].Health==37,"cold WAL replay must preserve the only successful rig and sail health");
        var replacement=new RefitStateMsg{BoatIndex=idx,Parts=new[]{3},Repair=true,ModRig=saved.ModRig,
            Sails=new[]{new NetSailConfiguration{Prefab=2,Mast=2,Health=100}}};
        Assert(reopen.Economy.ApplyVesselRefit(Guid.Empty,replacement,4) && saved.Sails[0].Health==100,
            "a replacement sail must not inherit somebody else's damage");
        Assert(reopen.Economy.ApplyVesselRefit(Guid.Empty,new RefitStateMsg{BoatIndex=idx,ModRig="|0.13.1"},5) &&
            saved.Sails.Length==0 && saved.ModRig=="|0.13.1","the vendor's explicit bare-hull capture remains valid");
    }

    private static void SEInSessionHandover(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId="se-first-rig-scope", Port=0, RequireScopedAuthorityV1=true,
            AtomicNativeShipyard=false, CheckpointIntervalSeconds=3600 };
        using var host = new WorldServerHost(Path.Combine(root,cfg.WorldId),wire,cfg);
        host.Database.Vessels.Clear();
        var hull=host.Database.AddStarterVessel(101,new Vector3(12,0,12));
        var vanilla=ScopedBegin(host,cfg,wire,130,hull.RealPos,hull);
        ScopedSceneReady(host,vanilla);
        ScopedSend(host,130,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,ScopedFence(wire,vanilla)));
        long now=host.ClockMs+500;host.Tick(now);
        for(int i=0;i<10&&ScopedSent(wire,130,ScopedAuthorityOp.LeasePrepare).Length==0;i++)host.Tick(now+=250);
        Assert(ScopedAuthorityWire.TryLease(ScopedSent(wire,130,ScopedAuthorityOp.LeasePrepare).Last(),out var old),
            "initially the vanilla holder is eligible for a plain hull");
        hull.HasCustomRig=true;hull.ModRig="|0.13.1";
        ScopedSend(host,130,ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady,old));
        Assert(!host.CanPublishScopedVessel(host.Sessions.ById[130],hull.BoatIndex),
            "an outstanding vanilla prepare must not become authority after an SE rig appears");
        var cap=new ModCapabilityEntry{Guid="com.nandbrew.shipyardexpansion",Version="0.13.1",FeatureFlags=(ulong)ModFeatures.ShipyardExpansion};
        var qualified=ScopedBegin(host,cfg,wire,131,hull.RealPos+new Vector3(3,0,0),hull,capabilities:new[]{cap});
        ScopedSceneReady(host,qualified);
        ScopedSend(host,131,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,ScopedFence(wire,qualified)));
        for(int i=0;i<20&&ScopedSent(wire,131,ScopedAuthorityOp.LeasePrepare).Length==0;i++)host.Tick(now+=250);
        var offers=ScopedSent(wire,131,ScopedAuthorityOp.LeasePrepare);
        Assert(offers.Length!=0,"the qualified nearby candidate must be chosen for the SE hull");
        Assert(ScopedAuthorityWire.TryLease(offers.Last(),out var next),
            "the qualified nearby candidate must receive the SE hull rather than parking it");
        ScopedSend(host,131,ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady,next));
        Assert(host.CanPublishScopedVessel(host.Sessions.ById[131],hull.BoatIndex) &&
            host.Sessions.ById[130].Stage==PeerJoinStage.Playing,"the compatible skipper leads; the existing vanilla peer remains an observer");
    }

    private static void SERefitStorageMigration(string root)
    {
        var cfg = new ServerConfig { WorldId="se-legacy-stock", Port=0, CheckpointIntervalSeconds=3600 };
        using var host = new WorldServerHost(Path.Combine(root,cfg.WorldId),new CapturingTransport(),cfg);
        host.Database.Vessels.Clear();
        var a=host.Database.AddStarterVessel(20,new Vector3(20,0,20));
        var b=host.Database.AddStarterVessel(70,new Vector3(70,0,70));
        a.HasCustomRig=b.HasCustomRig=true;
        a.ModRig="a|0.12.2"; b.ModRig="b|0.12.2";
        uint gen=a.Generation; ulong op=host.Database.LastOperationId;
        var current = new RefitStateMsg { BoatIndex=a.BoatIndex, Parts=new[]{1}, ModRig="a|0.13.1" };
        Assert(!host.Economy.ApplyVesselRefit(Guid.Empty,current,1) && host.Database.LastOperationId==op &&
            a.Generation==gen && a.ModRig=="a|0.12.2" && b.ModRig=="b|0.12.2",
            "two actual legacy stock hulls must not become an unrepresentable mixed native save");
        b.ModRig="b|0.13.1";
        Assert(host.Economy.ApplyVesselRefit(Guid.Empty,current,2) && a.ModRig=="a|0.13.1" && a.Generation==gen+1,
            "last remaining legacy stock can safely move to the common current generation");
    }

    private static void SERefitAfterBubbleChange(string root, bool fail)
    {
        var wire = new CapturingTransport { CaptureEnvelopePayload = true };
        var cfg = new ServerConfig { WorldId = "se-refit-move-" + fail, Port=0, RequireScopedAuthorityV1=true,
            AtomicNativeShipyard=false, CheckpointIntervalSeconds=3600 };
        using var host = new WorldServerHost(Path.Combine(root,cfg.WorldId),wire,cfg);
        host.Database.Vessels.Clear();
        var boat = host.Database.AddStarterVessel(101,new Vector3(10,0,10));
        var lead = ScopedBegin(host,cfg,wire,130,boat.RealPos,boat);
        ScopedSceneReady(host,lead);
        ScopedSend(host,130,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,ScopedFence(wire,lead)));
        long now=host.ClockMs+500;host.Tick(now);
        for(int i=0;i<10&&ScopedSent(wire,130,ScopedAuthorityOp.LeasePrepare).Length==0;i++)host.Tick(now+=250);
        Assert(ScopedAuthorityWire.TryLease(ScopedSent(wire,130,ScopedAuthorityOp.LeasePrepare).Last(),out var lease),"holder");
        ScopedSend(host,130,ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady,lease));
        var away=new Vector3(42000,0,17000);
        for(uint sid=131; sid<=133; sid++)
        {
            var key=ScopedBegin(host,cfg,wire,sid,sid==133 ? away : boat.RealPos + new Vector3(3,0,0));
            ScopedSceneReady(host,key);
            ScopedSend(host,sid,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,ScopedFence(wire,key)));
        }
        var payer=host.Sessions.ById[131]; var holder=host.Sessions.ById[130];
        host.Tick(now+=500);
        Assert(payer.Routing.BubbleId==holder.Routing.BubbleId && host.CanPublishScopedVessel(holder,boat.BoatIndex),
            "order starts with same-bubble qualified holder");
        uint id=25,gen=boat.Generation;
        wire.Sent.Clear();
        ScopedSend(host,131,new RefitRequestMsg{BoatIndex=boat.BoatIndex,Requester=payer.NetId,RequestId=id,Generation=gen});
        Assert(wire.Sent.Any(p=>p.SessionId==130 && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType==MsgType.RefitRequest),
            "actual authorized order reached the holder");
        payer.Routing.RealPos=away;
        host.Database.Players[payer.PlayerId].SupportPos=away;
        // The real clusterer deliberately retains same-bubble links for ten seconds after separation.
        for(int i=0;i<52 && payer.Routing.BubbleId==holder.Routing.BubbleId;i++)
        {
            host.Tick(now+=250);
            if ((i&3)==0) ScopedSend(host,130,new TimeSyncMsg{ClientSendTick=now},PeerExt.InteractiveChannel);
        }
        Assert(payer.Routing.BubbleId!=holder.Routing.BubbleId && host.CanPublishScopedVessel(holder,boat.BoatIndex) &&
            payer.SessionId==131 && payer.Stage==PeerJoinStage.Playing, "same paying session now plays outside holder's bubble");
        wire.Sent.Clear();
        ScopedSend(host,130,new RefitStateMsg{BoatIndex=boat.BoatIndex,Requester=payer.NetId,RequestId=id,Generation=gen+1,
            Outcome=fail?RefitOutcome.PartialFault:RefitOutcome.Applied,Parts=new[]{2}});
        RefitStateMsg[] Outputs(uint sid) => wire.Sent.Where(p=>p.SessionId==sid).Select(p=>
            p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType==MsgType.RefitState ?
                Protocol.ReadBody(e.InnerMsgType,new NetDataReader(e.InnerPayload)) as RefitStateMsg : p.Msg as RefitStateMsg)
            .Where(s=>s!=null && !s.Baseline && s.Requester==payer.NetId && s.RequestId==id).ToArray();
        uint expected = fail ? 0u : gen+1;
        Assert(boat.Generation==(fail?gen:gen+1) && Outputs(131).Length==1 && Outputs(131)[0].Generation==expected,
            "departed requester receives exactly one direct result for the correct order");
        Assert(Outputs(130).Length==1 && Outputs(130)[0].Generation==expected,"holder also receives exactly one definitive result");
        Assert(Outputs(132).Length==(fail?0:1) && Outputs(133).Length==0,
            "only a committed layout fans out; no result leaks to other players at the requester's new location");
    }

    private static void SERefitRouting(string root)
    {
        var wire=new CapturingTransport{CaptureEnvelopePayload=true};
        var cfg=new ServerConfig{WorldId="se-fault-relay",Port=0,RequireScopedAuthorityV1=true,AtomicNativeShipyard=false,CheckpointIntervalSeconds=3600};
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),wire,cfg);
        host.Database.Vessels.Clear();
        var v=host.Database.AddStarterVessel(101,new Vector3(10,0,10));
        for(uint sid=130;sid<=131;sid++)
        {
            var key=ScopedBegin(host,cfg,wire,sid,v.RealPos+new Vector3((sid-130)*3,0,0),v);
            ScopedSceneReady(host,key);
            ScopedSend(host,sid,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,ScopedFence(wire,key)));
        }
        long now=host.ClockMs+500; host.Tick(now);
        var bubble=host.Clusterer.CurrentBubbles.Values.Single();
        uint lead=host.Sessions.ById[130].NetId==bubble.LeaderNetId?130u:131u, mate=lead==130?131u:130u;
        uint requester=host.Sessions.ById[mate].NetId;
        for(int i=0;i<10 && ScopedSent(wire,lead,ScopedAuthorityOp.LeasePrepare).Length==0;i++)host.Tick(now+=250);
        Assert(ScopedAuthorityWire.TryLease(ScopedSent(wire,lead,ScopedAuthorityOp.LeasePrepare).Last(),out var lease),"scope fixture lease");
        ScopedSend(host,lead,ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady,lease));
        uint original=v.Generation;
        ScopedSend(host,lead,new RefitStateMsg{BoatIndex=v.BoatIndex,Generation=original+1,ModRig="|0.13.1"});
        Assert(v.Generation==original && string.IsNullOrEmpty(v.ModRig),"a modless holder cannot introduce an unobserved SE dependency");
        host.Sessions.ById[mate].ModFeatures |= ModFeatures.ShipyardExpansion;
        host.Sessions.ById[lead].ModFeatures |= ModFeatures.ShipyardExpansion;
        RefitStateMsg Response(uint id) => wire.Sent.Where(p=>p.SessionId==mate).Select(p=>p.Msg is RelayStampedEnvelopeMsg e &&
            e.InnerMsgType==MsgType.RefitState ? Protocol.ReadBody(e.InnerMsgType,new NetDataReader(e.InnerPayload)) as RefitStateMsg :
            p.Msg as RefitStateMsg).LastOrDefault(r=>r?.RequestId==id);
        wire.Sent.Clear();
        ScopedSend(host,mate,new RefitRequestMsg{BoatIndex=v.BoatIndex,Requester=requester,RequestId=8,Generation=original});
        Assert(Response(8)?.Generation==0 && !v.HasCustomRig,"an admitted SE adapter must capture even its first refit");
        var otherStock=host.Database.AddStarterVessel(70,new Vector3(80000,0,80000));
        otherStock.HasCustomRig=true;otherStock.ModRig="b|0.12.2";
        v.HasCustomRig=true;v.ModRig="a|0.12.2";
        ScopedSend(host,mate,new RefitRequestMsg{BoatIndex=v.BoatIndex,Requester=requester,RequestId=26,
            Generation=original,ModRig="a|0.13.1"});
        Assert(Response(26)?.Generation==0 && !wire.Sent.Any(p=>p.SessionId==lead && p.Msg is RelayStampedEnvelopeMsg e &&
            e.InnerMsgType==MsgType.RefitRequest),"an incompatible global generation must not reach the native holder");
        otherStock.ModRig="b|0.13.1";v.ModRig="0|0.13.1";
        ScopedSend(host,mate,new RefitRequestMsg{BoatIndex=v.BoatIndex,Requester=requester,RequestId=9,Baseline=true});
        Assert(Response(9) is RefitStateMsg b && b.Baseline && b.Generation==original && b.ModRig==v.ModRig,
            "read-only baseline comes from the current canonical layout without granting a native order");
        ScopedSend(host,mate,new RefitRequestMsg{BoatIndex=v.BoatIndex,Requester=requester,RequestId=10,Generation=original});
        Assert(!wire.Sent.Any(p=>p.SessionId==lead && (p.Msg is RefitRequestMsg || p.Msg is RelayStampedEnvelopeMsg a &&
            a.InnerMsgType==MsgType.RefitRequest)) && Response(10)?.Generation==0,"missing capture must cancel before reaching native order");
        void Order(uint id,uint generation) => ScopedSend(host,mate,new RefitRequestMsg{BoatIndex=v.BoatIndex,
            Requester=requester,RequestId=id,Generation=generation,ModRig=v.ModRig});
        Order(21,original+7);
        Assert(Response(21)?.Generation==0,"a stale order must cancel the correct player's pending request");
        ScopedSend(host,mate,new RefitRequestMsg{BoatIndex=v.BoatIndex,Requester=requester,RequestId=22,
            Generation=original,ModRig=v.ModRig,Parts=new int[VesselManifestDto.MaxParts+1]});
        Assert(Response(22)?.Generation==0,"a layout that cannot be persisted must be refused before native application");
        Order(11,original);
        ScopedSend(host,lead,new RefitStateMsg{BoatIndex=v.BoatIndex,Requester=requester,RequestId=99,
            Generation=original+1,Outcome=RefitOutcome.PartialFault});
        Assert(Response(99)==null,"an unrelated result must not cancel another player's order");
        ScopedSend(host,lead,new RefitStateMsg{BoatIndex=v.BoatIndex,Requester=requester,RequestId=11,Generation=original+1,
            Outcome=RefitOutcome.PartialFault,ModRig="guessed",Parts=new[]{99}});
        var failure=Response(11);
        Assert(failure!=null && failure.Generation==0 && failure.Parts.Length==0 && failure.ModRig=="" && v.Generation==original,
            "partial native failure must cancel without relaying a guessed layout or advancing any generation");
        Order(12,original);
        ScopedSend(host,lead,new RefitStateMsg{BoatIndex=v.BoatIndex,Requester=requester,RequestId=12,Generation=original+1,
            Outcome=RefitOutcome.Applied,Parts=new[]{99}});
        Assert(v.Generation==original && v.ModRig=="0|0.13.1" && Response(12)?.Generation==0,
            "an older holder's empty applied state must not overwrite the canonical rig");
        Order(24,original);
        host.Tick(now+=16000);
        Assert(Response(24)?.Generation==0,"an abandoned delegation must release its requester's pending order");
        var holderReplies = wire.Sent.Where(p=>p.SessionId==lead).Select(p=>p.Msg).OfType<RefitStateMsg>()
            .Where(s=>s.RequestId==24 && s.Requester==requester).ToArray();
        Assert(holderReplies.Length==2 && !holderReplies[0].Baseline && holderReplies[0].Generation==0 &&
            holderReplies[1].Baseline && holderReplies[1].Generation==original && holderReplies[1].ModRig==v.ModRig,
            "a holder queued during preview must receive cancellation followed by the actual canonical baseline");
        var valid=new RefitStateMsg{BoatIndex=v.BoatIndex,Generation=original+1,Outcome=RefitOutcome.Applied,ModRig="|0.13.1"};
        ScopedSend(host,lead,valid);
        ScopedSend(host,lead,valid);
        Assert(v.Generation==original+1 && v.ModRig==valid.ModRig,"redelivery must not advance generation twice");
        var before = new NetDataWriter();
        bool refused=false;
        try { new RefitRequestMsg{ModRig=new string('x',RefitBody.MaxModRigChars+1)}.Serialize(before); }
        catch(InvalidDataException) { refused=true; }
        Assert(refused,"serialization must not silently convert oversized local captures into vanilla empty data");
    }
}
