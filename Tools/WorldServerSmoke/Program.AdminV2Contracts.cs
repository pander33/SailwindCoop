using System;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestAdminV2Contracts()
    {
        Guid world = Guid.NewGuid(), vessel = Guid.NewGuid(), player = Guid.NewGuid();
        var item = new AdminTargetRef(AdminTargetKind.Item, world, 5, numericId: 121, prefabIndex: 166,
            boatIndex: 4, revision: 3, lifecycleRevision: 2, vesselId: vessel, generation: 7,
            bubbleId: 3, bubbleEpoch: 5, leaderNetId: 9);
        var playerTarget = new AdminTargetRef(AdminTargetKind.Player, world, 5, id: player, numericId: 8,
            bubbleId: 3, bubbleEpoch: 5, leaderNetId: 9, poseEpoch: 0);
        foreach (var target in new[]{item, playerTarget,
            new AdminTargetRef(AdminTargetKind.Vessel, world, 5, id: vessel, boatIndex: 4, generation: 7),
            new AdminTargetRef(AdminTargetKind.Bubble, world, 5, numericId: 3, bubbleId: 3, bubbleEpoch: 5)})
        {
            var bytes = target.Encode();
            Assert(bytes.Length == 96 && AdminTargetRef.TryRead(bytes, out var decoded) &&
                decoded.Encode().SequenceEqual(bytes), "target identity roundtrip");
            Assert(target.MatchesWorld(world.ToString("D"), 5) && !target.MatchesWorld(world.ToString("N"), 6) &&
                !target.MatchesWorld(Guid.NewGuid().ToString(), 5), "world/restore fence");
            for (int n = 0; n < bytes.Length; n++)
                Assert(!AdminTargetRef.TryRead(bytes.Take(n).ToArray(), out _), "all truncated targets reject");
            Assert(!AdminTargetRef.TryRead(bytes.Concat(new byte[]{1}).ToArray(), out _), "target trailing data rejects");
            bytes[0] = 2;
            Assert(!AdminTargetRef.TryRead(bytes, out _), "unknown target version rejects");
        }
        Assert(!default(AdminTargetRef).IsValid &&
            !new AdminTargetRef(AdminTargetKind.Item, world, 5, numericId: 121, prefabIndex: 166, vesselId: vessel).IsValid &&
            !new AdminTargetRef(AdminTargetKind.Item, world, 5, numericId: 0, prefabIndex: 166).IsValid &&
            !new AdminTargetRef(AdminTargetKind.Vessel, world, 5, id: vessel, boatIndex: 4).IsValid &&
            !new AdminTargetRef(AdminTargetKind.Player, world, 5, id: player, numericId: 1).IsValid,
            "invalid identity or missing vessel generation rejects; pose epoch zero accepted");
    }

    private static void TestAdminV2NativeReceipt()
    {
        var registry = new AdminWorkbenchRegistry();
        registry.AddRead("lab.only", (s, r) => new AdminWorkbenchReply(AdminWorkbenchCode.Ok), labOnly: true);
        int applied = 0;
        registry.AddWrite("test.native", true,
            (s,r) => new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared)),
            (s,r,o) => { applied++; return new AdminWorkbenchReply(AdminWorkbenchCode.Pending); },
            minRole: AdminWorkbenchRole.Tester, waitForNativeAck: true);
        var c = new AdminWorkbenchController(registry);
        var actor = new WorldClientSession { PlayerId = Guid.NewGuid(), IdentityPubKeyHex = new string('a',64), SessionId = 1 };
        var other = new WorldClientSession { PlayerId = actor.PlayerId, IdentityPubKeyHex = actor.IdentityPubKeyHex, SessionId = 2 };
        var discovery = new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=AdminWorkbenchPhase.Discover};
        Assert(c.Handle(actor,AdminWorkbenchRole.Operator,false,1,0,discovery).Actions.Length==0, "LAB read and mutation not offered in LIVE");
        var grant = c.Handle(actor,AdminWorkbenchRole.Tester,true,1,0,discovery);
        Assert(grant.Actions.SequenceEqual(new[]{"lab.only","test.native"}), "LAB exposes read and native write to tester");
        Guid operation=AdminWorkbenchWire.NewOperationId(grant.RunId);
        AdminWorkbenchRequest Request(AdminWorkbenchPhase phase, Guid preview = default) =>
            new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,ActionId="test.native",RunId=grant.RunId,OperationId=operation,PreviewId=preview};
        AdminWorkbenchReply Do(AdminWorkbenchRequest r,long now=1) => c.Handle(actor,AdminWorkbenchRole.Tester,true,1,now,r);
        var p=Do(Request(AdminWorkbenchPhase.Prepare));
        var apply=Request(AdminWorkbenchPhase.Apply,p.PreviewId);
        Assert(Do(apply).Code==AdminWorkbenchCode.Pending && Do(Request(AdminWorkbenchPhase.Status)).Code==AdminWorkbenchCode.Pending, "in-flight native result known as pending");
        var operations=(System.Collections.IDictionary)typeof(AdminWorkbenchController)
            .GetField("_operations",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).GetValue(c);
        object Field(string field) => operations[operation].GetType().GetField(field).GetValue(operations[operation]);
        Assert(Field("Session")==null,"pending native receipt never roots the complete session after Apply");
        var receipt=new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Confirmed",new byte[]{7});
        bool Resolve(WorldClientSession session,string action,long now,AdminWorkbenchRole role=AdminWorkbenchRole.Tester,
            bool lab=true,ulong acl=1) => c.TryResolvePending(grant.RunId,operation,session,action,now,role,lab,acl,receipt);
        Assert(!Resolve(other,"test.native",2), "old connection cannot resolve receipt");
        other.SessionId = actor.SessionId;
        Assert(!Resolve(other,"test.native",2), "reused numeric session ID cannot resolve receipt");
        Assert(!Resolve(actor,"other.action",2),"different action cannot resolve receipt");
        actor.SubscriptionId++;
        Assert(!Resolve(actor,"test.native",2),"changed route cannot resolve receipt");
        actor.SubscriptionId--;
        Assert(Resolve(actor,"test.native",3),"confirmed native effect finalizes receipt");
        receipt.Payload[0]=99;
        Assert(!Resolve(actor,"test.native",4) &&
            Do(Request(AdminWorkbenchPhase.Status)).Payload.SequenceEqual(new byte[]{7}) &&
            Do(apply).Code==AdminWorkbenchCode.Applied && applied==1,"lost ACK receipt is immutable and never re-applies");
        operation=AdminWorkbenchWire.NewOperationId(grant.RunId);
        p=Do(Request(AdminWorkbenchPhase.Prepare));Do(Request(AdminWorkbenchPhase.Apply,p.PreviewId));
        Do(discovery,31_001); // no mutation or status request after the native effect.
        Assert((long)Field("NativeDeadline")==0 && Field("Session")==null && Field("NativeSession")==null &&
            ((AdminWorkbenchReply)Field("Terminal")).Code==AdminWorkbenchCode.Unknown,
            "Discover expires pending acknowledgement without a mutation/status request");
        Assert(!Resolve(actor,"test.native",31_001) &&
            Do(Request(AdminWorkbenchPhase.Status),31_002).Code==AdminWorkbenchCode.Unknown && applied==2,"native receipt timeout is unknown, not success");

        void SubmitAt(long now)
        {
            operation=AdminWorkbenchWire.NewOperationId(grant.RunId);
            p=Do(Request(AdminWorkbenchPhase.Prepare),now);
            Assert(Do(Request(AdminWorkbenchPhase.Apply,p.PreviewId),now).Code==AdminWorkbenchCode.Pending,
                "start fresh pending native receipt");
        }
        SubmitAt(32_000);
        var query=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=AdminWorkbenchPhase.Query,
            RunId=grant.RunId,ActionId="lab.only"};
        Assert(Do(query,63_001).Code==AdminWorkbenchCode.Ok &&
            (long)Field("NativeDeadline")==0 && Field("NativeSession")==null,
            "Query alone expires pending ACK before a status request");

        SubmitAt(64_000);
        Assert(!Resolve(actor,"test.native",64_001,acl:3) &&
            !Resolve(actor,"test.native",64_002) && Do(Request(AdminWorkbenchPhase.Status),64_003).Code==AdminWorkbenchCode.Unknown,
            "revoked then regranted role with changed ACL cannot finalize or revive old receipt");
        SubmitAt(64_004);
        Assert(!Resolve(actor,"test.native",64_005,role:AdminWorkbenchRole.Operator) &&
            Do(Request(AdminWorkbenchPhase.Status),64_006).Code==AdminWorkbenchCode.Unknown,
            "different authorized role is not the frozen role");
        SubmitAt(64_007);
        Assert(!Resolve(actor,"test.native",64_008,lab:false) &&
            Do(Request(AdminWorkbenchPhase.Status),64_009).Code==AdminWorkbenchCode.Unknown && applied==6,
            "changed LAB mode cannot finalize; one effect per operation");
    }
    private static void TestAdminV2LongNativeReceipt()
    {
        var registry=new AdminWorkbenchRegistry();int applied=0;
        registry.AddWrite(AdminPlayerMoveWire.Action,false,
            (s,r)=>new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared)),
            (s,r,o)=>{applied++;return new AdminWorkbenchReply(AdminWorkbenchCode.Pending);},
            waitForNativeAck:true,receiptOnly:true,nativeAckLifetimeMs:90_000);
        var c=new AdminWorkbenchController(registry);
        var actor=new WorldClientSession{PlayerId=Guid.NewGuid(),IdentityPubKeyHex=new string('a',64),SessionId=1};
        var grant=c.Handle(actor,AdminWorkbenchRole.Operator,false,1,0,
            new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=AdminWorkbenchPhase.Discover});
        Guid operation=Guid.Empty;
        AdminWorkbenchRequest Request(AdminWorkbenchPhase phase,Guid preview=default)=>
            new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,ActionId=AdminPlayerMoveWire.Action,
                RunId=grant.RunId,OperationId=operation,PreviewId=preview};
        AdminWorkbenchReply Do(AdminWorkbenchRequest r,long now)=>c.Handle(actor,AdminWorkbenchRole.Operator,false,1,now,r);
        AdminWorkbenchRequest Begin(long now)
        {
            operation=AdminWorkbenchWire.NewOperationId(grant.RunId);var preview=Do(Request(AdminWorkbenchPhase.Prepare),now);
            Assert(preview.Code==AdminWorkbenchCode.Prepared,"exact move preview");
            var apply=Request(AdminWorkbenchPhase.Apply,preview.PreviewId);
            Assert(Do(apply,now+1).Code==AdminWorkbenchCode.Pending,"exact move remains pending");
            return apply;
        }
        var original=Begin(1);
        Assert(Do(Request(AdminWorkbenchPhase.Status),31_000).Code==AdminWorkbenchCode.Pending,
            "combined move stays pending beyond ordinary 30s native deadline");
        Assert(c.TryResolvePending(grant.RunId,operation,actor,AdminPlayerMoveWire.Action,89_000,
            AdminWorkbenchRole.Operator,false,1,new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Native arrival proved")),
            "same exact move actor may confirm the bounded longer native arrival");
        Assert(Do(Request(AdminWorkbenchPhase.Status),89_001).Code==AdminWorkbenchCode.Applied&&
            Do(original,89_002).Code==AdminWorkbenchCode.Applied&&applied==1,
            "late native ACK finalizes exact receipt without repeated relocation");
        var expired=Begin(100_000);
        Assert(Do(Request(AdminWorkbenchPhase.Status),190_001).Code==AdminWorkbenchCode.Unknown&&
            !c.TryResolvePending(grant.RunId,operation,actor,AdminPlayerMoveWire.Action,190_002,
                AdminWorkbenchRole.Operator,false,1,new AdminWorkbenchReply(AdminWorkbenchCode.Applied))&&
            Do(expired,190_003).Code==AdminWorkbenchCode.Unknown&&applied==2,
            "bounded move receipt expires at 90s, never replays or accepts a later ACK");
    }
}
