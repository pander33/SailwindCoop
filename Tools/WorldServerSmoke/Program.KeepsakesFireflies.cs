using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestKeepsakesFireflyVisual(string root, bool qualifiedFirst = false)
    {
        var cfg = new ServerConfig { WorldId=qualifiedFirst?"keepsake-firefly-new-pin":"keepsake-firefly-route", Port=0, UseRealStarterWorld=false, ShareMods=false, PinFirstClientMods=true };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root,cfg.WorldId), transport, cfg);
        var shore = new Vector3(15,9,6);
        const ModFeatures baseFeature = ModFeatures.SailorsKeepsakes;
        const ModFeatures visual = ModFeatures.KeepsakesFireflyVisual;
        WorldClientSession Join(uint sid, Vector3 pos, bool qualified)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var player = host.Database.GetOrCreatePlayer(id.PlayerId,"Sailor","");
            player.SupportKind=SupportAnchorKind.Shore; player.SupportPos=pos;
            var caps=new[] { new ModCapabilityEntry { Guid="com.vikingdmike.adornosmod", Version="1.3.1", FeatureFlags=(ulong)(baseFeature | (qualified ? visual : 0)) } };
            AuthenticateModClient(host,transport,sid,id,"Sailor",Array.Empty<ModRegistrationRecord>(),out bool denied,caps,
                coreFeatures:HelloExtClientFeatures.CargoStorageAge,
                configureSignedHello: (h, _) => h.ClientPrefabGroups = new[] { new ClientPrefabGroup {
                    OwnerGuid = caps[0].Guid, PrefabIndices = new ushort[] { 23555 }, CatalogDigest = 1 } });
            Assert(!denied,"Pinned inventory must allow both legacy and qualified observers");
            var session=host.SessionsByIdInternal[sid];
            var pose=new PlayerStateMsg { NetId=session.NetId, Frame=CoordFrame.World, BoatIndex=ushort.MaxValue, Pos=pos,
                Rot=Quaternion.identity, PoseSequence=200, PoseEpoch=session.PlayerPoseEpoch };
            Assert(host.UpdatePlayerPoseFromStateExternal(session,pose)==WorldServerHost.PoseResult.Accepted,"shore pose accepted");
            var effective=transport.Sent.Last(p=>p.SessionId==sid && p.Msg is HelloExtAckMsg a && a.Mode==1).Msg as HelloExtAckMsg;
            Assert((effective.EffectiveModFeatures & (ulong)visual)!=0 == qualified,"Optional feature must be preserved only on qualified peer");
            return session;
        }
        WorldClientSession legacy, first;
        if (qualifiedFirst) { first=Join(65,shore+Vector3.right,true); legacy=Join(64,shore,false); }
        else { legacy=Join(64,shore,false); first=Join(65,shore+Vector3.right,true); }
        Assert((host.ModCompat.GetPinnedCapabilitiesSnapshot().Single().FeatureFlags & (ulong)visual)==0, "Observer readiness is never pinned in world metadata");
        var second=Join(66,shore+Vector3.right*2,true);
        var far=Join(67,shore+Vector3.right*100,true);
        var otherBubble=Join(68,shore+Vector3.right*6000,true);
        host.StepClustering(host.ClockMs+6000,true);
        Assert(first.Routing.BubbleId==second.Routing.BubbleId && first.Routing.BubbleId==far.Routing.BubbleId && first.Routing.BubbleId!=otherBubble.Routing.BubbleId,"near/far and other bubble scope");
        var leader=new[] { legacy,first,second,far }.Single(s=>s.Routing.IsBubbleLeader);
        var actor=first==leader?second:first;
        var observer=actor==first?second:first;
        int jar=(int)host.Database.AllocateItemId();
        SendModWireMsg(host,leader.SessionId,new SpawnObjectMsg{Kind=(byte)NetObjKind.Item,InstanceId=jar,PrefabIndex=23555,
            Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore,Rot=Quaternion.identity,Sold=true,Amount=219,Health=100,
            MissionIndex=-1,CargoPort=-1,InventorySlot=-1});
        var record=host.Database.Items[(uint)jar];
        ItemStateMsg Held(uint holder,float amount,uint revision,uint request=0) => new ItemStateMsg { InstanceId=jar,PrefabIndex=23555,
            Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore,Rot=Quaternion.identity,Tick=revision+100,
            Revision=revision,HolderNetId=holder,CargoPort=-1,InventorySlot=-1,Amount=amount,Health=100,Sold=true,
            Requester=request==0?0:holder,RequestId=request };
        void Publish(ItemStateMsg state) => SendModWireMsg(host,leader.SessionId,state);
        ModApiSmokeTransport.SentPacket[] Visuals() => transport.Sent.Where(p=>p.Msg is KeepsakeStateMsg k&&k.Kind==KeepsakeKind.FirefliesReleased).ToArray();
        Publish(Held(actor.NetId,219,2,1));
        Assert(record.Placement==ItemPlacementKind.PlayerHand&&record.HolderPlayerId==actor.PlayerId&&record.Amount==219,"canonical guest custody and packed amount");
        transport.Sent.Clear();
        Publish(Held(actor.NetId,0,3,2));
        Assert(record.Amount==0,"ordinary accepted release persists scalar");
        var sent=Visuals();
        Assert(sent.Length==1&&sent[0].SessionId==observer.SessionId&&sent[0].Channel==PeerExt.InteractiveChannel&&sent[0].Method==DeliveryMethod.ReliableOrdered,
            "exactly one qualified nearby observer sees committed release, never sender, legacy or far groups");
        var fx=(KeepsakeStateMsg)sent[0].Msg;
        Assert(KeepsakeFireflyVisualWire.TryRead(fx,out int packed,out ushort anchor,out uint generation)&&packed==219&&anchor==KeepsakeFireflyVisualWire.World&&generation==0&&fx.HolderInstanceId==jar&&fx.X==actor.Routing.RealPos.x&&fx.Y==actor.Routing.RealPos.y&&fx.Z==actor.Routing.RealPos.z,
            "visual originates from prior canonical packed value and authenticated actor position");
        Assert(!host.Database.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarKeepsakes),"No persistent visual history or baseline");
        transport.Sent.Clear(); Publish(Held(actor.NetId,0,3,2)); Assert(Visuals().Length==0,"Duplicate accepted state does not repeat effect");
        Publish(Held(actor.NetId,219,4,3)); transport.Sent.Clear();
        Publish(Held(actor.NetId,0,3,2)); Assert(record.Amount==219&&Visuals().Length==0,"Stale release cannot erase a newer catch");
        Publish(Held(actor.NetId,0,5)); Assert(record.Amount==0&&Visuals().Length==0,"Follower snapshot without correlated request cannot emit release visual");
        transport.Sent.Clear(); SendModWireMsg(host,actor.SessionId,fx); Assert(Visuals().Length==0,"Observer effect is server generated only");
        Publish(Held(actor.NetId,8,6,4)); transport.Sent.Clear(); Publish(Held(actor.NetId,0,7,5));
        Assert(Visuals().Length==0,"Invalid packed slots cannot create an observer visual");
        Publish(Held(actor.NetId,219,8,6)); transport.Sent.Clear(); Publish(Held(0,0,9));
        Assert(Visuals().Length==0,"Drop or holder change is not a release in current hand");
        // Separately prove the elected leader's own hand release is seen by a guest.
        if (qualifiedFirst) Assert((leader.ModFeatures & visual)!=0, "Qualified-first scenario must actually exercise leader-originated release");
        if ((leader.ModFeatures & visual)!=0)
        {
            Publish(Held(leader.NetId,219,10)); transport.Sent.Clear(); Publish(Held(leader.NetId,0,11));
            Assert(Visuals().Any(p=>p.SessionId==actor.SessionId),"Current leader's own release has no follower request ID");
        }
        var writer=new NetDataWriter(); fx.Serialize(writer); Assert(writer.Length==23,"Existing fixed-size wire body unchanged");
        var edge=KeepsakeFireflyVisualWire.Create(jar,16777215,0xA1B2,0xF1234567,1,2,3);
        var encoded=new NetDataWriter(); edge.Serialize(encoded); var decoded=new KeepsakeStateMsg(); decoded.Deserialize(new NetDataReader(encoded.CopyData()));
        Assert(encoded.Length==23 && KeepsakeFireflyVisualWire.TryRead(decoded,out packed,out anchor,out generation) &&
            packed==16777215 && anchor==0xA1B2 && generation==0xF1234567,"Packed colours and both signed hull bytes round trip without losing a high generation bit");
        var vessel=host.Database.AddStarterVessel(90,shore+Vector3.right*3); vessel.Generation=0xF1234567;
        host.StepClustering(host.ClockMs+500,true);
        Assert(host.Clusterer.CurrentBubbles[actor.Routing.BubbleId].SimulatedBoatIndices.Contains(vessel.BoatIndex),"Deck fixture is in the actor's current simulated bubble");
        var local = new Vector3(1,1,1);
        var pose=new PlayerStateMsg { NetId=actor.NetId,Frame=CoordFrame.Boat,BoatIndex=vessel.BoatIndex,Pos=local,
            Rot=Quaternion.identity,PoseSequence=201,PoseEpoch=actor.PlayerPoseEpoch };
        Assert(host.UpdatePlayerPoseFromStateExternal(actor,pose)==WorldServerHost.PoseResult.Accepted,"Exact accepted aboard support");
        ItemStateMsg Deck(float amount,uint rev,uint request)
        {
            var st=Held(actor.NetId,amount,rev,request); st.Frame=CoordFrame.Boat; st.BoatIndex=vessel.BoatIndex; st.Pos=local;return st;
        }
        Publish(Deck(219,20,7)); transport.Sent.Clear(); Publish(Deck(0,21,8));
        var deckFx=(KeepsakeStateMsg)Visuals().Single().Msg;
        Assert(KeepsakeFireflyVisualWire.TryRead(deckFx,out packed,out anchor,out generation)&&packed==219&&anchor==vessel.BoatIndex&&generation==vessel.Generation,
            "Current accepted aboard support must carry exact hull index and generation");
        // Missing/stale support proof (generation changed since last accepted pose) cannot bind the visual to a replacement hull.
        vessel.Generation++; Publish(Deck(219,22,9)); transport.Sent.Clear(); Publish(Deck(0,23,10));
        var staleFx=(KeepsakeStateMsg)Visuals().Single().Msg;
        Assert(KeepsakeFireflyVisualWire.TryRead(staleFx,out packed,out anchor,out generation)&&anchor==KeepsakeFireflyVisualWire.World&&generation==0,
            "Uncertain hull after reused slot generation must fall back to authenticated world anchor");
    }
}